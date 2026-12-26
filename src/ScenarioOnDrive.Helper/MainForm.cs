using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScenarioOnDrive.Core.Cache;
using ScenarioOnDrive.Core.Drive;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Ipc;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Parser;
using ScenarioOnDrive.Core.Security;
using ScenarioOnDrive.Core.Storage;
using ScenarioOnDrive.Core.Sync;

namespace ScenarioOnDrive.Helper
{
    internal sealed class MainForm : Form
    {
        private readonly HelperCommandArgs _args;
        private readonly AppPaths _paths;
        private readonly FileLogger _logger;
        private readonly AppConfig _config;
        private readonly DriveIndexStore _indexStore;
        private readonly ScenarioHeaderStore _headerStore;
        private readonly RuleStore _ruleStore;
        private readonly TrustStore _trustStore;
        private readonly PlayHistoryStore _historyStore;
        private readonly SessionCacheManager _cacheManager;
        private readonly DpapiTokenProtector _tokenProtector = new DpapiTokenProtector();

        private DriveIndex _index;
        private GoogleOAuthClient _oauthClient;
        private GoogleDriveApiClient _driveClient;
        private CancellationTokenSource _activeCts;
        private CancellationTokenSource _previewCts;
        private CancellationTokenSource _gridThumbCts;
        private readonly Dictionary<string, Image> _thumbnailCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _thumbnailLru = new LinkedList<string>();
        private const int MaxCachedThumbnails = 24;
        private readonly Dictionary<string, Image> _gridThumbnailCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _gridThumbnailLru = new LinkedList<string>();
        private readonly HashSet<string> _gridThumbnailFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _gridThumbnailLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const int MaxGridThumbnails = 600;
        private const int TileThumbWidth = 112;
        private const int TileThumbHeight = 70;
        private bool _isThumbnailView;
        private Font _tileTitleFont;
        private Font _tileSubFont;
        private bool _headerCacheDirty;
        private bool _resultWritten;

        // UI controls - Scenarios tab
        private TextBox _searchBox;
        private ListView _scenarioListView;
        private PictureBox _previewImageBox;
        private Label _detailTitleLabel;
        private Label _detailCommentLabel;
        private Label _detailMetaLabel;
        private TextBox _directUrlBox;
        private CheckBox _saveRuleCheck;
        private Button _refreshIndexBtn;
        private Button _verifyHeadersBtn;
        private CheckBox _fullScanCheck;
        private CheckBox _thumbnailViewCheck;
        private ComboBox _displayModeCombo;
        private Button _playBtn;
        private Button _syncVehicleBtn;
        private Button _syncRouteBtn;
        private Button _cancelBtn;
        private ProgressBar _progressBar;
        private Label _statusLabel;

        // UI controls - Settings tab
        private TextBox _credPathBox;
        private Label _authStatusLabel;
        private TextBox _driveRootBox;
        private ComboBox _driveRootModeCombo;
        private TextBox _cacheRootBox;
        private ComboBox _retentionCombo;
        private NumericUpDown _maxCacheGbNum;
        private NumericUpDown _concurrencyNum;
        private NumericUpDown _autoSyncFilesNum;
        private NumericUpDown _autoSyncMbNum;
        private CheckBox _bothArchCheck;
        private CheckBox _warnExeCheck;

        // UI controls - Diagnostics & Rules tab
        private ListView _rulesListView;
        private TextBox _diagBox;

        public MainForm(HelperCommandArgs args)
        {
            _args = args ?? new HelperCommandArgs();
            string dataDir = !string.IsNullOrWhiteSpace(_args.DataDirectory)
                ? _args.DataDirectory
                : AppConfig.GetDefaultDataDirectory();

            _paths = new AppPaths(dataDir);
            Directory.CreateDirectory(_paths.DataDirectory);
            _logger = new FileLogger(Path.Combine(_paths.LogsDirectory, "helper.log"));

            _config = JsonFileStore.LoadOrDefault(_paths.ConfigFile, () => new AppConfig());
            _config.ClampDefaults();

            _indexStore = new DriveIndexStore(_paths.IndexBinaryFile, _paths.IndexFile, _logger);
            _index = _indexStore.Load();
            _headerStore = new ScenarioHeaderStore(_paths.ScenarioHeadersFile);
            _ruleStore = new RuleStore(_paths.RulesFile);
            _trustStore = new TrustStore(_paths.TrustFile);
            _historyStore = new PlayHistoryStore(_paths.HistoryFile);
            _cacheManager = new SessionCacheManager(_config.CacheRootPath, _paths.PendingDeleteFile, _logger);

            InitializeUi();
            TryInitializeDriveClients();
            PopulateScenarioList();
            PopulateRulesList();
            PopulateDiagnostics(null);

            Shown += OnMainFormShown;
            FormClosing += OnMainFormClosing;
        }

        private void InitializeUi()
        {
            string archText = _args.Is64BitTarget ? "BVE6 (x64)" : "BVE5.8 (x86)";
            Text = $"ScenarioOnDrive ランチャー - {archText}";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1060, 720);
            MinimumSize = new Size(920, 620);

            var tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(BuildScenariosTab());
            tabs.TabPages.Add(BuildSettingsTab());
            tabs.TabPages.Add(BuildDiagnosticsTab());

            var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 58, Padding = new Padding(10, 6, 10, 6) };
            _progressBar = new ProgressBar { Dock = DockStyle.Top, Height = 18, Style = ProgressBarStyle.Continuous };
            _statusLabel = new Label
            {
                Dock = DockStyle.Left,
                AutoSize = false,
                Width = 760,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "準備完了"
            };
            _cancelBtn = new Button { Dock = DockStyle.Right, Width = 100, Text = "キャンセル", Enabled = false };
            _cancelBtn.Click += (s, e) => _activeCts?.Cancel();

            var statusRow = new Panel { Dock = DockStyle.Fill };
            statusRow.Controls.Add(_statusLabel);
            statusRow.Controls.Add(_cancelBtn);
            bottomPanel.Controls.Add(statusRow);
            bottomPanel.Controls.Add(_progressBar);

            Controls.Add(tabs);
            Controls.Add(bottomPanel);
        }

        private TabPage BuildScenariosTab()
        {
            var page = new TabPage("シナリオ");

            var topBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(6, 6, 6, 2),
                WrapContents = false
            };

            topBar.Controls.Add(new Label { Text = "検索:", AutoSize = true, Padding = new Padding(0, 5, 2, 0) });
            _searchBox = new TextBox { Width = 155 };
            _searchBox.TextChanged += (s, e) => PopulateScenarioList();
            topBar.Controls.Add(_searchBox);

            topBar.Controls.Add(new Label { Text = "表示:", AutoSize = true, Padding = new Padding(6, 5, 2, 0) });
            _displayModeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 158 };
            _displayModeCombo.Items.Add("ルート直下 (BVE標準)");
            _displayModeCombo.Items.Add("検証済みシナリオのみ");
            _displayModeCombo.Items.Add("候補 (サブフォルダ含む)");
            _displayModeCombo.Items.Add("全 .txt 表示");
            _displayModeCombo.SelectedIndex = _headerStore.CountVerifiedScenarios(_index) > 0 ? 1 : 0;
            _displayModeCombo.SelectedIndexChanged += (s, e) =>
            {
                PopulateScenarioList();
                _statusLabel.Text = $"表示件数: {_scenarioListView.Items.Count:N0} 件 ({_displayModeCombo.SelectedItem})";
            };
            topBar.Controls.Add(_displayModeCombo);

            _thumbnailViewCheck = new CheckBox
            {
                Text = "サムネ表示",
                Appearance = Appearance.Button,
                TextAlign = ContentAlignment.MiddleCenter,
                Width = 84,
                Height = 26,
                Margin = new Padding(6, 1, 2, 0)
            };
            _thumbnailViewCheck.CheckedChanged += (s, e) => ToggleThumbnailView(_thumbnailViewCheck.Checked);
            topBar.Controls.Add(_thumbnailViewCheck);

            _verifyHeadersBtn = new Button { Text = "ヘッダー検証", Width = 96, Height = 26 };
            _verifyHeadersBtn.Click += async (s, e) => await VerifyScenarioHeadersAsync();
            topBar.Controls.Add(_verifyHeadersBtn);

            _fullScanCheck = new CheckBox { Text = "全体再スキャン", AutoSize = true, Padding = new Padding(4, 3, 2, 0) };
            topBar.Controls.Add(_fullScanCheck);

            _refreshIndexBtn = new Button { Text = "インデックス更新", Width = 118, Height = 26 };
            _refreshIndexBtn.Click += async (s, e) => await RefreshIndexAsync();
            topBar.Controls.Add(_refreshIndexBtn);

            _tileTitleFont = new Font(Font.FontFamily, 9f, FontStyle.Bold);
            _tileSubFont = new Font(Font.FontFamily, 8.25f, FontStyle.Regular);

            _scenarioListView = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                MultiSelect = false,
                ShowGroups = true,
                HideSelection = false,
                TileSize = new Size(336, 82)
            };
            _scenarioListView.Columns.Add("タイトル", 260);
            _scenarioListView.Columns.Add("路線名", 160);
            _scenarioListView.Columns.Add("車両名", 160);
            _scenarioListView.Columns.Add("作者", 120);
            _scenarioListView.Columns.Add("更新", 68);
            _scenarioListView.Columns.Add("ファイル", 230);
            _scenarioListView.DrawColumnHeader += (s, e) => e.DrawDefault = true;
            _scenarioListView.DrawItem += OnScenarioListViewDrawItem;
            _scenarioListView.SelectedIndexChanged += async (s, e) => await UpdateSelectedScenarioDetailAsync();
            _scenarioListView.DoubleClick += async (s, e) => await LaunchSelectedScenarioAsync(false, false);

            var detailPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 122,
                BackColor = Color.FromArgb(242, 244, 247),
                Padding = new Padding(10, 8, 10, 8)
            };
            detailPanel.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(210, 214, 220)))
                {
                    e.Graphics.DrawLine(pen, 0, 0, detailPanel.Width, 0);
                }
            };

            _previewImageBox = new PictureBox
            {
                Dock = DockStyle.Left,
                Width = 160,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            var detailTextPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(12, 0, 0, 0)
            };

            _detailTitleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 23,
                Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(20, 20, 20),
                AutoEllipsis = true,
                Text = "シナリオを選択すると詳細が表示されます"
            };
            _detailCommentLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 36,
                ForeColor = Color.FromArgb(45, 45, 45),
                AutoEllipsis = true,
                Text = string.Empty
            };
            _detailMetaLabel = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.FromArgb(80, 80, 80),
                AutoEllipsis = true,
                Text = "「ヘッダー検証」を実行すると、路線・車両・作者・説明・サムネイル情報が一覧に反映されます。"
            };

            detailTextPanel.Controls.Add(_detailMetaLabel);
            detailTextPanel.Controls.Add(_detailCommentLabel);
            detailTextPanel.Controls.Add(_detailTitleLabel);

            detailPanel.Controls.Add(detailTextPanel);
            detailPanel.Controls.Add(_previewImageBox);

            var actionPanel = new Panel { Dock = DockStyle.Bottom, Height = 84, Padding = new Padding(6) };

            var directRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, WrapContents = false };
            directRow.Controls.Add(new Label { Text = "URL / ファイルID 直接指定:", AutoSize = true, Padding = new Padding(0, 5, 4, 0) });
            _directUrlBox = new TextBox { Width = 460 };
            directRow.Controls.Add(_directUrlBox);
            var directOpenBtn = new Button { Text = "直接開く", Width = 96, Height = 25 };
            directOpenBtn.Click += async (s, e) => await LaunchDirectIdAsync();
            directRow.Controls.Add(directOpenBtn);

            var btnRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, WrapContents = false };
            _playBtn = new Button { Text = "プレイ（必要分だけ取得）", Width = 185, Height = 30 };
            _playBtn.Click += async (s, e) => await LaunchSelectedScenarioAsync(false, false);

            _syncVehicleBtn = new Button { Text = "車両フォルダ丸ごと同期して開く", Width = 215, Height = 30 };
            _syncVehicleBtn.Click += async (s, e) => await LaunchSelectedScenarioAsync(true, false);

            _syncRouteBtn = new Button { Text = "路線フォルダ丸ごと同期して開く", Width = 215, Height = 30 };
            _syncRouteBtn.Click += async (s, e) => await LaunchSelectedScenarioAsync(false, true);

            _saveRuleCheck = new CheckBox { Text = "次回用に丸ごと同期ルールを保存", AutoSize = true, Checked = true, Padding = new Padding(8, 6, 0, 0) };

            btnRow.Controls.Add(_playBtn);
            btnRow.Controls.Add(_syncVehicleBtn);
            btnRow.Controls.Add(_syncRouteBtn);
            btnRow.Controls.Add(_saveRuleCheck);

            actionPanel.Controls.Add(btnRow);
            actionPanel.Controls.Add(directRow);

            page.Controls.Add(_scenarioListView);
            page.Controls.Add(detailPanel);
            page.Controls.Add(topBar);
            page.Controls.Add(actionPanel);
            return page;
        }

        private TabPage BuildSettingsTab()
        {
            var page = new TabPage("設定") { AutoScroll = true, Padding = new Padding(12) };
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                Padding = new Padding(6)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 470));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));

            int row = 0;

            _credPathBox = new TextBox { Dock = DockStyle.Fill, Text = _config.CredentialsFilePath };
            var credBrowseBtn = new Button { Text = "参照...", Width = 90 };
            credBrowseBtn.Click += (s, e) =>
            {
                using (var dlg = new OpenFileDialog { Filter = "JSON ファイル (*.json)|*.json|すべてのファイル (*.*)|*.*" })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK) _credPathBox.Text = dlg.FileName;
                }
            };
            AddSettingRow(layout, ref row, "credentials.json (BYOC)", _credPathBox, credBrowseBtn);

            _authStatusLabel = new Label { AutoSize = true, Text = "未確認", Padding = new Padding(0, 5, 0, 0) };
            var authPanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            var signInBtn = new Button { Text = "Google ログイン", Width = 120 };
            signInBtn.Click += async (s, e) => await SignInAsync();
            var signOutBtn = new Button { Text = "ログアウト", Width = 90 };
            signOutBtn.Click += (s, e) => SignOut();
            authPanel.Controls.Add(signInBtn);
            authPanel.Controls.Add(signOutBtn);
            authPanel.Controls.Add(_authStatusLabel);
            AddSettingRow(layout, ref row, "Google アカウント認証", authPanel, new Label());

            _driveRootBox = new TextBox { Dock = DockStyle.Fill, Text = _config.DriveRootFolderId };
            AddSettingRow(layout, ref row, "Drive ルートフォルダ URL/ID", _driveRootBox, new Label());

            _driveRootModeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
            _driveRootModeCombo.Items.Add("Scenarios フォルダ自体を指定");
            _driveRootModeCombo.Items.Add("1つ上 (BveTs 等) を指定");
            _driveRootModeCombo.SelectedIndex = (int)_config.DriveRootMode;
            AddSettingRow(layout, ref row, "ルート階層の解釈", _driveRootModeCombo, new Label());

            _cacheRootBox = new TextBox { Dock = DockStyle.Fill, Text = _config.CacheRootPath };
            var cacheBrowseBtn = new Button { Text = "参照...", Width = 90 };
            cacheBrowseBtn.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog { SelectedPath = _cacheRootBox.Text })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK) _cacheRootBox.Text = dlg.SelectedPath;
                }
            };
            AddSettingRow(layout, ref row, "キャッシュ先 (短いパス推奨)", _cacheRootBox, cacheBrowseBtn);

            _retentionCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
            _retentionCombo.Items.Add("プレイ後毎回削除（推奨）");
            _retentionCombo.Items.Add("容量上限まで保持 (LRU)");
            _retentionCombo.SelectedIndex = (int)_config.RetentionMode;
            AddSettingRow(layout, ref row, "キャッシュ保持方針", _retentionCombo, new Label());

            _maxCacheGbNum = new NumericUpDown { Minimum = 1, Maximum = 500, Value = ClampDecimal(_config.MaxCacheBytes / (1024L * 1024 * 1024), 1, 500), Width = 100 };
            AddSettingRow(layout, ref row, "保持モード時上限 (GB)", _maxCacheGbNum, new Label());

            _concurrencyNum = new NumericUpDown { Minimum = 1, Maximum = 16, Value = ClampDecimal(_config.MaxConcurrentDownloads, 1, 16), Width = 100 };
            AddSettingRow(layout, ref row, "並列ダウンロード数", _concurrencyNum, new Label());

            _autoSyncFilesNum = new NumericUpDown { Minimum = 10, Maximum = 10000, Value = ClampDecimal(_config.MaxAutoSyncFolderFiles, 10, 10000), Width = 100 };
            AddSettingRow(layout, ref row, "プラグイン自動同期 上限ファイル数", _autoSyncFilesNum, new Label());

            _autoSyncMbNum = new NumericUpDown { Minimum = 1, Maximum = 4096, Value = ClampDecimal(_config.MaxAutoSyncFolderBytes / (1024L * 1024), 1, 4096), Width = 100 };
            AddSettingRow(layout, ref row, "プラグイン自動同期 上限 (MB)", _autoSyncMbNum, new Label());

            _bothArchCheck = new CheckBox { Text = "Ats32 / Ats64 を両方取得する", AutoSize = true, Checked = _config.DownloadBothPluginArchitectures };
            AddSettingRow(layout, ref row, "アーキテクチャ", _bothArchCheck, new Label());

            _warnExeCheck = new CheckBox { Text = "新規・変更された DLL/EXE を検出したら警告する", AutoSize = true, Checked = _config.WarnOnExecutableFiles };
            AddSettingRow(layout, ref row, "セキュリティ警告", _warnExeCheck, new Label());

            var saveBtn = new Button { Text = "設定を保存", Width = 140, Height = 32 };
            saveBtn.Click += (s, e) => SaveSettings();
            AddSettingRow(layout, ref row, string.Empty, saveBtn, new Label());

            page.Controls.Add(layout);
            return page;
        }

        private TabPage BuildDiagnosticsTab()
        {
            var page = new TabPage("診断・学習ルール") { Padding = new Padding(8) };

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 210 };

            var rulesHeader = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32 };
            rulesHeader.Controls.Add(new Label { Text = "保存済みの追加同期ルール（実ファイル削除後も保持）", AutoSize = true, Padding = new Padding(0, 6, 12, 0) });
            var deleteRuleBtn = new Button { Text = "選択ルールを削除", Width = 130, Height = 24 };
            deleteRuleBtn.Click += (s, e) =>
            {
                if (_rulesListView.SelectedItems.Count == 0) return;
                string id = _rulesListView.SelectedItems[0].Tag as string;
                if (_ruleStore.RemoveRule(id))
                {
                    PopulateRulesList();
                }
            };
            rulesHeader.Controls.Add(deleteRuleBtn);

            _rulesListView = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
            _rulesListView.Columns.Add("対象種別", 120);
            _rulesListView.Columns.Add("対象パス", 380);
            _rulesListView.Columns.Add("内容", 200);
            _rulesListView.Columns.Add("更新日時", 160);

            split.Panel1.Controls.Add(_rulesListView);
            split.Panel1.Controls.Add(rulesHeader);

            _diagBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                Font = new Font(FontFamily.GenericMonospace, 9f)
            };
            split.Panel2.Controls.Add(_diagBox);

            page.Controls.Add(split);
            return page;
        }

        private static decimal ClampDecimal(long value, long min, long max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static void AddSettingRow(TableLayoutPanel layout, ref int row, string label, Control control, Control trailing)
        {
            layout.RowCount = row + 1;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 6, 8, 4) }, 0, row);
            layout.Controls.Add(control, 1, row);
            layout.Controls.Add(trailing, 2, row);
            row++;
        }

        private async void OnMainFormShown(object sender, EventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_args.ResyncScenarioPath))
            {
                DriveIndexEntry entry;
                if (_index.TryGetByPath(_args.ResyncScenarioPath, out entry))
                {
                    bool wholeVeh = string.Equals(_args.ResyncMode, "vehicle", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(_args.ResyncMode, "both", StringComparison.OrdinalIgnoreCase);
                    bool wholeRoute = string.Equals(_args.ResyncMode, "route", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(_args.ResyncMode, "both", StringComparison.OrdinalIgnoreCase);
                    await LaunchScenarioEntryAsync(entry, wholeVeh, wholeRoute);
                }
            }
        }

        private void OnMainFormClosing(object sender, FormClosingEventArgs e)
        {
            _activeCts?.Cancel();
            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = null;
            _gridThumbCts?.Cancel();
            _gridThumbCts?.Dispose();
            _gridThumbCts = null;

            if (_previewImageBox != null)
            {
                _previewImageBox.Image = null;
            }
            foreach (Image img in _thumbnailCache.Values)
            {
                img.Dispose();
            }
            _thumbnailCache.Clear();
            _thumbnailLru.Clear();

            foreach (Image img in _gridThumbnailCache.Values)
            {
                img.Dispose();
            }
            _gridThumbnailCache.Clear();
            _gridThumbnailLru.Clear();
            _gridThumbnailFailed.Clear();
            _gridThumbnailLoading.Clear();

            _tileTitleFont?.Dispose();
            _tileTitleFont = null;
            _tileSubFont?.Dispose();
            _tileSubFont = null;

            if (_headerCacheDirty)
            {
                try { _headerStore.Save(); } catch { }
                _headerCacheDirty = false;
            }

            if (!_resultWritten)
            {
                WriteResult(new HelperResultMessage { Status = HelperResultStatus.Cancelled });
            }
        }

        private void TryInitializeDriveClients()
        {
            _oauthClient = null;
            _driveClient = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(_config.CredentialsFilePath) && File.Exists(_config.CredentialsFilePath))
                {
                    OAuthClientCredentials creds = GoogleOAuthClient.LoadCredentialsFromFile(_config.CredentialsFilePath);
                    _oauthClient = new GoogleOAuthClient(creds, _config.GetEffectiveTokenPath(_paths.DataDirectory), _tokenProtector);
                    _driveClient = new GoogleDriveApiClient(new OAuthTokenProviderAdapter(_oauthClient), logger: _logger);
                    _authStatusLabel.Text = _oauthClient.HasSavedToken() ? "ログイン済み" : "未ログイン";
                }
                else
                {
                    _authStatusLabel.Text = "credentials.json 未設定";
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to initialize OAuth/Drive client.", ex);
                _authStatusLabel.Text = "設定エラー: " + ex.Message;
            }
        }

        private void SaveSettings()
        {
            _config.CredentialsFilePath = _credPathBox.Text.Trim();
            string rawRoot = _driveRootBox.Text.Trim();
            string extracted;
            _config.DriveRootFolderId = DriveUrlParser.TryExtractId(rawRoot, out extracted) ? extracted : rawRoot;
            _config.DriveRootMode = (DriveRootMode)_driveRootModeCombo.SelectedIndex;
            _config.CacheRootPath = _cacheRootBox.Text.Trim();
            _config.RetentionMode = (CacheRetentionMode)_retentionCombo.SelectedIndex;
            _config.MaxCacheBytes = (long)_maxCacheGbNum.Value * 1024L * 1024 * 1024;
            _config.MaxConcurrentDownloads = (int)_concurrencyNum.Value;
            _config.MaxAutoSyncFolderFiles = (int)_autoSyncFilesNum.Value;
            _config.MaxAutoSyncFolderBytes = (long)_autoSyncMbNum.Value * 1024L * 1024;
            _config.DownloadBothPluginArchitectures = _bothArchCheck.Checked;
            _config.WarnOnExecutableFiles = _warnExeCheck.Checked;
            _config.ClampDefaults();

            JsonFileStore.SaveAtomic(_paths.ConfigFile, _config);
            TryInitializeDriveClients();
            _statusLabel.Text = "設定を保存しました。";
        }

        private async Task SignInAsync()
        {
            SaveSettings();
            if (_oauthClient == null)
            {
                MessageBox.Show(this, "先に有効な credentials.json を指定してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "ブラウザで Google ログインを待機しています...");
            try
            {
                await _oauthClient.AuthorizeInteractiveAsync(null, forceConsent: true, cancellationToken: _activeCts.Token);
                _authStatusLabel.Text = "ログイン済み";
                _statusLabel.Text = "Google アカウント認証が完了しました。";
            }
            catch (Exception ex)
            {
                _logger.Error("Sign-in failed.", ex);
                MessageBox.Show(this, "ログインに失敗しました:\r\n" + ex.Message, "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, _statusLabel.Text);
            }
        }

        private void SignOut()
        {
            _oauthClient?.SignOut();
            _authStatusLabel.Text = "未ログイン";
            _statusLabel.Text = "トークンを削除しました。";
        }

        private async Task RefreshIndexAsync()
        {
            if (_driveClient == null || string.IsNullOrWhiteSpace(_config.DriveRootFolderId))
            {
                MessageBox.Show(this, "先に「設定」タブで credentials.json・ログイン・Drive ルートフォルダ ID を設定してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "Drive インデックスを更新中...");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<IndexProgress>(p =>
            {
                _progressBar.Style = ProgressBarStyle.Marquee;
                string elapsed = FormatElapsed(stopwatch.Elapsed);
                if (p.PagesFetched > 0 && string.Equals(p.Phase, "メタデータ一括取得中", StringComparison.Ordinal))
                {
                    _statusLabel.Text = $"一括取得中: {p.PagesFetched:N0} ページ / {p.TotalItemsSeen:N0} 項目 (経過 {elapsed})";
                }
                else if (!string.IsNullOrEmpty(p.Phase))
                {
                    _statusLabel.Text = $"{p.Phase}: {p.FoldersScanned:N0} フォルダ / {p.ItemsIndexed:N0} 項目 (経過 {elapsed}) - {p.CurrentFolderPath}";
                }
                else
                {
                    _statusLabel.Text = $"スキャン中: {p.FoldersScanned:N0} フォルダ / {p.ItemsIndexed:N0} 項目 (経過 {elapsed}) - {p.CurrentFolderPath}";
                }
            });

            try
            {
                bool forceFull = _fullScanCheck.Checked ||
                                 string.IsNullOrWhiteSpace(_index.StartPageToken) ||
                                 !string.Equals(_index.RootFolderId, _config.DriveRootFolderId, StringComparison.OrdinalIgnoreCase);

                DriveIndex newIndex = forceFull
                    ? await _driveClient.BuildFullIndexAsync(_config.DriveRootFolderId, progress, _activeCts.Token)
                    : await _driveClient.UpdateIndexIncrementalAsync(_index, progress, _activeCts.Token);

                _statusLabel.Text = $"インデックス保存中... ({newIndex.FileCount:N0} ファイル)";
                await Task.Run(() => _indexStore.Save(newIndex));
                _index = newIndex;

                PopulateScenarioList();
                PopulateDiagnostics(null);
                stopwatch.Stop();
                _statusLabel.Text = $"インデックス更新完了（{_index.FileCount:N0} ファイル / 重複警告 {_index.DuplicateWarnings.Count} 件 / 経過 {FormatElapsed(stopwatch.Elapsed)}）";
            }
            catch (OAuthReauthRequiredException ex)
            {
                HandleReauthRequired(ex);
            }
            catch (OperationCanceledException)
            {
                _statusLabel.Text = "インデックス更新をキャンセルしました。";
            }
            catch (Exception ex)
            {
                _logger.Error("Index refresh failed.", ex);
                MessageBox.Show(this, "インデックス更新に失敗しました:\r\n" + ex.Message, "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                SetBusy(false, _statusLabel.Text);
            }
        }

        private static string FormatElapsed(TimeSpan elapsed)
        {
            return elapsed.TotalHours >= 1
                ? elapsed.ToString(@"h\:mm\:ss")
                : elapsed.ToString(@"mm\:ss");
        }

        private async Task LaunchDirectIdAsync()
        {
            string fileId;
            if (!DriveUrlParser.TryExtractId(_directUrlBox.Text, out fileId))
            {
                MessageBox.Show(this, "有効な Google ドライブ共有 URL またはファイル ID を入力してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DriveIndexEntry entry;
            if (!_index.TryGetById(fileId, out entry) || entry.IsFolder)
            {
                entry = _index.AllFiles.FirstOrDefault(f =>
                    string.Equals(f.EffectiveFileId, fileId, StringComparison.OrdinalIgnoreCase));
            }

            if (entry == null)
            {
                MessageBox.Show(this, "指定された ID が現在のインデックスに見つかりません。\r\n先にインデックス更新を実行してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await LaunchScenarioEntryAsync(entry, false, false);
        }

        private async Task LaunchSelectedScenarioAsync(bool forceWholeVehicle, bool forceWholeRoute)
        {
            if (_scenarioListView.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "シナリオを選択してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DriveIndexEntry entry = _scenarioListView.SelectedItems[0].Tag as DriveIndexEntry;
            if (entry == null) return;
            await LaunchScenarioEntryAsync(entry, forceWholeVehicle, forceWholeRoute);
        }

        private async Task LaunchScenarioEntryAsync(DriveIndexEntry entry, bool forceWholeVehicle, bool forceWholeRoute)
        {
            if (_driveClient == null)
            {
                MessageBox.Show(this, "Google ドライブの認証設定が完了していません。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true, "依存関係を解析中: " + entry.VirtualPath);
            _progressBar.Style = ProgressBarStyle.Marquee;
            var resolveSw = System.Diagnostics.Stopwatch.StartNew();
            string sessionDir = null;

            try
            {
                _cacheManager.CleanupStaleSessions();

                int ownerPid = _args.OwnerPid > 0 ? _args.OwnerPid : System.Diagnostics.Process.GetCurrentProcess().Id;
                sessionDir = _cacheManager.CreateSessionDirectory(ownerPid, _args.SessionId);

                var orchestrator = new ScenarioSyncOrchestrator(
                    _config,
                    _index,
                    _driveClient,
                    new DriveFileDownloaderAdapter(_driveClient),
                    _ruleStore,
                    _trustStore,
                    _historyStore,
                    _cacheManager,
                    _logger,
                    NativeZoneIdentifier.RemoveZoneIdentifier);

                var resolveProgress = new Progress<DependencyResolveProgress>(p =>
                {
                    if (p.DiscoveredReads > 0)
                    {
                        _progressBar.Style = ProgressBarStyle.Continuous;
                        _progressBar.Value = Math.Min(100, p.CompletedReads * 100 / p.DiscoveredReads);
                    }
                    string elapsed = FormatElapsed(resolveSw.Elapsed);
                    _statusLabel.Text = $"依存関係を解析中 ({p.CompletedReads:N0}/{p.DiscoveredReads:N0} 件・必要候補 {p.PlannedFiles:N0}・経過 {elapsed}): {p.CurrentFile}";
                });

                ScenarioSyncPlan plan = await orchestrator.PlanAsync(
                    entry,
                    sessionDir,
                    _args.Is64BitTarget,
                    forceWholeVehicle,
                    forceWholeRoute,
                    _activeCts.Token,
                    resolveProgress);

                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = 0;
                PopulateDiagnostics(plan);

                if (!plan.HasSufficientDiskSpace)
                {
                    MessageBox.Show(
                        this,
                        $"キャッシュ先ドライブの空き容量が不足しています。\r\n必要目安: {(plan.RequiredBytes + _config.FreeSpaceMarginBytes) / (1024 * 1024)} MB\r\n空き容量: {plan.AvailableDiskBytes / (1024 * 1024)} MB",
                        "ScenarioOnDrive",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    _cacheManager.DeleteSessionDirectory(sessionDir);
                    return;
                }

                if (plan.MaxPathWarnings.Count > 0)
                {
                    DialogResult dr = MessageBox.Show(
                        this,
                        $"Windows パス長制限（260文字）に近いファイルが {plan.MaxPathWarnings.Count} 件あります。\r\nキャッシュ先をより短いパスに変更することを推奨します。\r\nこのまま続行しますか？",
                        "ScenarioOnDrive - MAX_PATH 警告",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (dr != DialogResult.Yes)
                    {
                        _cacheManager.DeleteSessionDirectory(sessionDir);
                        return;
                    }
                }

                if (_config.WarnOnExecutableFiles && plan.RequiresSecurityPrompt)
                {
                    using (var dlg = new SecurityWarningForm(plan.Resolution.ScenarioTitle, plan.ExecutableFindings))
                    {
                        dlg.ShowDialog(this);
                        if (dlg.Decision == SecurityPromptDecision.Cancel)
                        {
                            _cacheManager.DeleteSessionDirectory(sessionDir);
                            return;
                        }
                        if (dlg.Decision == SecurityPromptDecision.TrustAndAllow)
                        {
                            orchestrator.TrustFindings(plan.ExecutableFindings);
                        }
                    }
                }

                // Persist learned whole-folder rules if requested.
                if (_saveRuleCheck.Checked)
                {
                    if (forceWholeVehicle)
                    {
                        foreach (string vehDir in plan.Resolution.VehicleFolderPaths)
                        {
                            _ruleStore.UpsertWholeFolderRule(SyncRuleScope.VehicleFolder, vehDir, "手動丸ごと同期から学習");
                        }
                    }
                    if (forceWholeRoute && !string.IsNullOrEmpty(plan.Resolution.RouteFolderPath))
                    {
                        _ruleStore.UpsertWholeFolderRule(SyncRuleScope.RouteFolder, plan.Resolution.RouteFolderPath, "手動丸ごと同期から学習");
                    }
                    PopulateRulesList();
                }

                bool ackAbuse = false;
                var progress = new Progress<DownloadProgress>(p =>
                {
                    int pct = p.TotalFiles > 0 ? Math.Min(100, (int)(p.CompletedFiles * 100L / p.TotalFiles)) : 0;
                    _progressBar.Value = pct;
                    _statusLabel.Text = $"ダウンロード中 ({p.CompletedFiles}/{p.TotalFiles}): {p.CurrentFile}";
                });

                try
                {
                    await orchestrator.DownloadPlanAsync(plan, ackAbuse, progress, _activeCts.Token);
                }
                catch (AbusiveFileBlockedException abuseEx)
                {
                    DialogResult retry = MessageBox.Show(
                        this,
                        abuseEx.Message + "\r\n\r\n自分が所有者のファイルであれば acknowledgeAbuse=true で再試行できます。続行しますか？",
                        "ScenarioOnDrive - ダウンロード警告",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (retry != DialogResult.Yes)
                    {
                        _cacheManager.DeleteSessionDirectory(sessionDir);
                        return;
                    }
                    await orchestrator.DownloadPlanAsync(plan, true, progress, _activeCts.Token);
                }

                if (_config.RetentionMode == CacheRetentionMode.KeepUpToMaxBytes)
                {
                    _cacheManager.EnforceLruLimit(_config.MaxCacheBytes, sessionDir);
                }

                WriteResult(new HelperResultMessage
                {
                    Status = HelperResultStatus.OpenScenario,
                    ScenarioLocalPath = plan.ScenarioLocalPath,
                    SessionDirectory = sessionDir,
                    ScenarioDriveFileId = entry.EffectiveFileId,
                    ScenarioDrivePath = entry.VirtualPath,
                    RouteFolderPath = plan.Resolution.RouteFolderPath,
                    VehicleFolderPaths = plan.Resolution.VehicleFolderPaths
                });

                Close();
            }
            catch (OAuthReauthRequiredException ex)
            {
                if (!string.IsNullOrEmpty(sessionDir)) _cacheManager.DeleteSessionDirectory(sessionDir);
                HandleReauthRequired(ex);
            }
            catch (DriveQuotaExceededException ex)
            {
                if (!string.IsNullOrEmpty(sessionDir)) _cacheManager.DeleteSessionDirectory(sessionDir);
                MessageBox.Show(this, ex.Message, "ScenarioOnDrive - クォータ上限", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (OperationCanceledException)
            {
                if (!string.IsNullOrEmpty(sessionDir)) _cacheManager.DeleteSessionDirectory(sessionDir);
                _statusLabel.Text = "キャンセルしました。";
            }
            catch (Exception ex)
            {
                _logger.Error("Scenario sync failed.", ex);
                if (!string.IsNullOrEmpty(sessionDir)) _cacheManager.DeleteSessionDirectory(sessionDir);
                MessageBox.Show(
                    this,
                    "シナリオの取得に失敗しました:\r\n" + ex.Message + "\r\n\r\n※DLL が見つからない場合は Windows Defender 等のセキュリティソフトによる隔離も確認してください。",
                    "ScenarioOnDrive",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, _statusLabel.Text);
            }
        }

        private void HandleReauthRequired(OAuthReauthRequiredException ex)
        {
            _logger.Warn("OAuth reauth required: " + ex.Message);
            MessageBox.Show(
                this,
                "Google ログインの有効期限が切れているか、取り消されています。\r\n「設定」タブから再度ログインしてください。\r\n\r\n詳細: " + ex.Message,
                "ScenarioOnDrive - 再ログインが必要",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        private string GetScenariosBaseFolder()
        {
            if (_config.DriveRootMode == DriveRootMode.BveTsParentFolder)
            {
                if (_index.FolderExists("Scenarios"))
                {
                    return "Scenarios";
                }
            }
            return string.Empty;
        }

        private async Task VerifyScenarioHeadersAsync()
        {
            if (_driveClient == null)
            {
                MessageBox.Show(this, "先に「設定」タブで credentials.json と Google ログインを完了してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_index.FileCount == 0)
            {
                MessageBox.Show(this, "先に「インデックス更新」を実行してください。", "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SetBusy(true, "ルート直下の BveTs Scenario ヘッダーを確認中...");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                string baseFolder = GetScenariosBaseFolder();
                IList<DriveIndexEntry> rootTxtFiles = _index.FindDirectScenarioCandidates(baseFolder, filterKnownNonScenarios: false);
                var uncachedRoot = new List<DriveIndexEntry>();
                ScenarioHeaderCacheEntry dummy;
                for (int i = 0; i < rootTxtFiles.Count; i++)
                {
                    if (!_headerStore.TryGetValidFull(rootTxtFiles[i], out dummy))
                    {
                        uncachedRoot.Add(rootTxtFiles[i]);
                    }
                }

                if (uncachedRoot.Count > 0)
                {
                    await VerifyEntriesBatchAsync(uncachedRoot, "ルート直下を検証中", stopwatch, _activeCts.Token);
                }

                int verifiedAfterRoot = _headerStore.CountVerifiedScenarios(_index);
                if (verifiedAfterRoot > 0 && _displayModeCombo.SelectedIndex != 1)
                {
                    _displayModeCombo.SelectedIndex = 1;
                }
                PopulateScenarioList();
                PopulateDiagnostics(null);

                DialogResult searchSubs = MessageBox.Show(
                    this,
                    $"ルート直下の検証が完了しました（検証済みシナリオ {verifiedAfterRoot:N0} 件 / 経過 {FormatElapsed(stopwatch.Elapsed)}）。\r\nサブフォルダ内のシナリオも検索しますか？（Google Drive 全文検索を使用）\r\n（通常の BVE 構成なら「いいえ」で完了です）",
                    "ScenarioOnDrive - ヘッダー検証",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    verifiedAfterRoot > 0 ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1);

                if (searchSubs == DialogResult.Yes)
                {
                    _progressBar.Style = ProgressBarStyle.Marquee;
                    _statusLabel.Text = "サブフォルダ内の BveTs Scenario を高速検索中...";

                    var fullTextTargets = new List<DriveIndexEntry>();
                    try
                    {
                        HashSet<string> hitIds = await _driveClient.FindFileIdsByFullTextAsync("BveTs Scenario", _activeCts.Token);
                        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (DriveIndexEntry entry in _index.AllFiles)
                        {
                            if (!string.Equals(ScenarioOnDrive.Core.Paths.BvePathNormalizer.GetExtension(entry.VirtualPath), ".txt", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            if ((hitIds.Contains(entry.FileId) || hitIds.Contains(entry.EffectiveFileId)) &&
                                seenPaths.Add(entry.VirtualPath) &&
                                !_headerStore.TryGetValidFull(entry, out dummy))
                            {
                                fullTextTargets.Add(entry);
                            }
                        }
                    }
                    catch (OAuthReauthRequiredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn("fullText search failed: " + ex.Message);
                    }

                    if (fullTextTargets.Count > 0)
                    {
                        await VerifyEntriesBatchAsync(fullTextTargets, "サブフォルダ検索ヒット検証中", stopwatch, _activeCts.Token);
                    }
                }

                int finalVerified = _headerStore.CountVerifiedScenarios(_index);
                if (finalVerified > 0 && _displayModeCombo.SelectedIndex != 1)
                {
                    _displayModeCombo.SelectedIndex = 1;
                }
                PopulateScenarioList();
                PopulateDiagnostics(null);
                stopwatch.Stop();
                _statusLabel.Text = $"ヘッダー検証完了（検証済みシナリオ {finalVerified:N0} 件 / 経過 {FormatElapsed(stopwatch.Elapsed)}）";
            }
            catch (OAuthReauthRequiredException ex)
            {
                HandleReauthRequired(ex);
            }
            catch (OperationCanceledException)
            {
                _headerStore.Save();
                PopulateScenarioList();
                PopulateDiagnostics(null);
                _statusLabel.Text = $"ヘッダー検証をキャンセルしました（検証済み {_headerStore.CountVerifiedScenarios(_index):N0} 件を保存）。";
            }
            catch (Exception ex)
            {
                _logger.Error("Header verification failed.", ex);
                MessageBox.Show(this, "ヘッダー検証に失敗しました:\r\n" + ex.Message, "ScenarioOnDrive", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = 0;
                SetBusy(false, _statusLabel.Text);
            }
        }

        private async Task VerifyEntriesBatchAsync(
            IList<DriveIndexEntry> entries,
            string phaseLabel,
            System.Diagnostics.Stopwatch stopwatch,
            CancellationToken cancellationToken)
        {
            int total = entries.Count;
            if (total == 0)
            {
                return;
            }

            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;

            int processed = 0;
            int found = 0;
            int errorCount = 0;
            int lastSaved = 0;
            OAuthReauthRequiredException reauthError = null;

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var gate = new SemaphoreSlim(8, 8))
            {
                var progress = new Progress<Tuple<int, int, int>>(t =>
                {
                    int pct = Math.Min(100, t.Item1 * 100 / total);
                    _progressBar.Value = pct;
                    _statusLabel.Text = $"{phaseLabel}: {t.Item1:N0}/{total:N0} (シナリオ {t.Item2:N0} 件 / エラー {t.Item3:N0} 件 / 経過 {FormatElapsed(stopwatch.Elapsed)})";
                });
                IProgress<Tuple<int, int, int>> reporter = progress;

                var tasks = new List<Task>(total);
                try
                {
                    for (int i = 0; i < total; i++)
                    {
                        DriveIndexEntry entry = entries[i];
                        await gate.WaitAsync(linkedCts.Token);
                        tasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                HeaderReadResult header = await _driveClient.ReadHeaderBytesAsync(entry, 4096, linkedCts.Token).ConfigureAwait(false);
                                ScenarioHeaderInfo info = BveReferenceParser.InspectScenarioHeader(header.Bytes, header.IsTruncated);
                                _headerStore.Upsert(entry, info);
                                if (info.IsScenario)
                                {
                                    Interlocked.Increment(ref found);
                                }
                            }
                            catch (OAuthReauthRequiredException ex)
                            {
                                Interlocked.CompareExchange(ref reauthError, ex, null);
                                linkedCts.Cancel();
                            }
                            catch (OperationCanceledException)
                            {
                                // Propagated via outer token check.
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Increment(ref errorCount);
                                _logger.Warn($"Header check skipped for '{entry.VirtualPath}': {ex.Message}");
                            }
                            finally
                            {
                                int cur = Interlocked.Increment(ref processed);
                                if (cur == 1 || cur == total || cur % 10 == 0)
                                {
                                    reporter.Report(Tuple.Create(cur, Volatile.Read(ref found), Volatile.Read(ref errorCount)));
                                }
                                if (cur - Volatile.Read(ref lastSaved) >= 100)
                                {
                                    lock (_headerStore)
                                    {
                                        if (cur - lastSaved >= 100)
                                        {
                                            lastSaved = cur;
                                            _headerStore.Save();
                                        }
                                    }
                                }
                                gate.Release();
                            }
                        }));
                    }
                }
                catch (OperationCanceledException)
                {
                    // Drain already-started tasks before leaving the SemaphoreSlim scope.
                }
                finally
                {
                    try
                    {
                        await Task.WhenAll(tasks);
                    }
                    finally
                    {
                        _headerStore.Save();
                    }
                }
            }

            if (reauthError != null)
            {
                throw reauthError;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private void PopulateScenarioList()
        {
            _scenarioListView.BeginUpdate();
            try
            {
                _scenarioListView.Items.Clear();
                _scenarioListView.Groups.Clear();
                string filter = (_searchBox.Text ?? string.Empty).Trim();
                int mode = _displayModeCombo != null ? _displayModeCombo.SelectedIndex : 0;

                var historyByPath = new Dictionary<string, ScenarioPlayHistoryEntry>(_historyStore.Entries.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _historyStore.Entries.Count; i++)
                {
                    ScenarioPlayHistoryEntry h = _historyStore.Entries[i];
                    if (h != null && !string.IsNullOrEmpty(h.ScenarioVirtualPath))
                    {
                        historyByPath[h.ScenarioVirtualPath] = h;
                    }
                }

                IList<DriveIndexEntry> sourceEntries;
                if (mode == 0)
                {
                    IList<DriveIndexEntry> rootTxt = _index.FindDirectScenarioCandidates(GetScenariosBaseFolder(), filterKnownNonScenarios: false);
                    var filtered = new List<DriveIndexEntry>(rootTxt.Count);
                    for (int i = 0; i < rootTxt.Count; i++)
                    {
                        DriveIndexEntry e = rootTxt[i];
                        ScenarioHeaderCacheEntry cached;
                        if (_headerStore.TryGetValid(e, out cached))
                        {
                            if (cached.IsScenario)
                            {
                                filtered.Add(e);
                            }
                            continue;
                        }
                        if (DriveIndex.IsLikelyScenarioCandidate(e.VirtualPath))
                        {
                            filtered.Add(e);
                        }
                    }
                    sourceEntries = filtered;
                }
                else if (mode == 1)
                {
                    sourceEntries = _headerStore.GetVerifiedScenarios(_index);
                }
                else if (mode == 2)
                {
                    IList<DriveIndexEntry> allTxt = _index.FindScenarioCandidates(filterKnownNonScenarios: false);
                    var filtered = new List<DriveIndexEntry>();
                    for (int i = 0; i < allTxt.Count; i++)
                    {
                        DriveIndexEntry e = allTxt[i];
                        ScenarioHeaderCacheEntry cached;
                        if (_headerStore.TryGetValid(e, out cached))
                        {
                            if (cached.IsScenario)
                            {
                                filtered.Add(e);
                            }
                            continue;
                        }
                        if (DriveIndex.IsLikelyScenarioCandidate(e.VirtualPath))
                        {
                            filtered.Add(e);
                        }
                    }
                    sourceEntries = filtered;
                }
                else
                {
                    sourceEntries = _index.FindScenarioCandidates(filterKnownNonScenarios: false);
                }

                var pendingRows = new List<Tuple<DriveIndexEntry, ScenarioHeaderCacheEntry, string>>(sourceEntries.Count);
                bool hasAnyRouteTitle = false;

                for (int i = 0; i < sourceEntries.Count; i++)
                {
                    DriveIndexEntry entry = sourceEntries[i];
                    ScenarioHeaderCacheEntry header;
                    _headerStore.TryGetValid(entry, out header);

                    if (!string.IsNullOrEmpty(filter) && !MatchesSearchFilter(entry, header, filter))
                    {
                        continue;
                    }

                    if (header != null && !string.IsNullOrEmpty(header.RouteTitle))
                    {
                        hasAnyRouteTitle = true;
                    }

                    string updateBadge = ComputeUpdateBadge(entry, historyByPath);
                    pendingRows.Add(Tuple.Create(entry, header, updateBadge));
                }

                var groupMap = new Dictionary<string, ListViewGroup>(StringComparer.OrdinalIgnoreCase);
                if (hasAnyRouteTitle)
                {
                    var groupNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < pendingRows.Count; i++)
                    {
                        ScenarioHeaderCacheEntry h = pendingRows[i].Item2;
                        string gName = (h != null && !string.IsNullOrWhiteSpace(h.RouteTitle)) ? h.RouteTitle.Trim() : "（路線名未取得）";
                        groupNames.Add(gName);
                    }
                    foreach (string gName in groupNames)
                    {
                        var group = new ListViewGroup(gName, HorizontalAlignment.Left);
                        groupMap[gName] = group;
                        _scenarioListView.Groups.Add(group);
                    }
                }

                var items = new List<ListViewItem>(pendingRows.Count);
                for (int i = 0; i < pendingRows.Count; i++)
                {
                    DriveIndexEntry entry = pendingRows[i].Item1;
                    ScenarioHeaderCacheEntry h = pendingRows[i].Item2;
                    string updateBadge = pendingRows[i].Item3;

                    string displayTitle = (h != null && !string.IsNullOrWhiteSpace(h.Title))
                        ? h.Title
                        : ScenarioOnDrive.Core.Paths.BvePathNormalizer.GetFileName(entry.VirtualPath);
                    string routeTitle = h?.RouteTitle ?? string.Empty;
                    string vehicleTitle = h?.VehicleTitle ?? string.Empty;
                    string author = h?.Author ?? string.Empty;

                    var item = new ListViewItem(displayTitle) { Tag = entry };
                    item.SubItems.Add(routeTitle);
                    item.SubItems.Add(vehicleTitle);
                    item.SubItems.Add(author);
                    item.SubItems.Add(updateBadge);
                    item.SubItems.Add(entry.VirtualPath);

                    if (hasAnyRouteTitle)
                    {
                        string gName = !string.IsNullOrWhiteSpace(routeTitle) ? routeTitle.Trim() : "（路線名未取得）";
                        ListViewGroup grp;
                        if (groupMap.TryGetValue(gName, out grp))
                        {
                            item.Group = grp;
                        }
                    }
                    items.Add(item);
                }

                if (items.Count > 0)
                {
                    _scenarioListView.Items.AddRange(items.ToArray());
                }
            }
            finally
            {
                _scenarioListView.EndUpdate();
            }

            if (_scenarioListView.SelectedItems.Count == 0)
            {
                RenderDetailPanel(null, null, string.Empty);
            }

            if (_isThumbnailView)
            {
                StartGridThumbnailLoading();
            }
        }

        private static bool MatchesSearchFilter(DriveIndexEntry entry, ScenarioHeaderCacheEntry header, string filter)
        {
            if (entry.VirtualPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (header == null) return false;
            if (!string.IsNullOrEmpty(header.Title) && header.Title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(header.RouteTitle) && header.RouteTitle.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(header.VehicleTitle) && header.VehicleTitle.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(header.Author) && header.Author.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(header.Comment) && header.Comment.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string ComputeUpdateBadge(DriveIndexEntry entry, Dictionary<string, ScenarioPlayHistoryEntry> historyByPath)
        {
            ScenarioPlayHistoryEntry history;
            historyByPath.TryGetValue(entry.VirtualPath, out history);
            string updateBadge = history == null ? "未プレイ" : "履歴あり";
            if (history != null && history.Files != null)
            {
                PlayHistoryFileFingerprint prevScenario = history.Files.FirstOrDefault(f =>
                    string.Equals(f.VirtualPath, entry.VirtualPath, StringComparison.OrdinalIgnoreCase));
                if (prevScenario != null &&
                    (!string.Equals(prevScenario.Md5Checksum, entry.Md5Checksum, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(prevScenario.ModifiedTimeUtc, entry.ModifiedTimeUtc, StringComparison.OrdinalIgnoreCase)))
                {
                    updateBadge = "更新あり";
                }
            }
            return updateBadge;
        }

        private async Task UpdateSelectedScenarioDetailAsync()
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = new CancellationTokenSource();
            CancellationToken ct = _previewCts.Token;

            if (_scenarioListView.SelectedItems.Count == 0)
            {
                RenderDetailPanel(null, null, string.Empty);
                return;
            }

            ListViewItem selectedItem = _scenarioListView.SelectedItems[0];
            DriveIndexEntry entry = selectedItem.Tag as DriveIndexEntry;
            if (entry == null)
            {
                RenderDetailPanel(null, null, string.Empty);
                return;
            }

            string updateBadge = selectedItem.SubItems.Count > 4 ? selectedItem.SubItems[4].Text : string.Empty;
            ScenarioHeaderCacheEntry header;
            bool hasAny = _headerStore.TryGetValid(entry, out header);
            bool hasFull = hasAny && ScenarioHeaderStore.HasFullMetadata(header);
            RenderDetailPanel(entry, header, updateBadge);

            if (!hasFull && _driveClient != null)
            {
                try
                {
                    HeaderReadResult read = await _driveClient.ReadHeaderBytesAsync(entry, 4096, ct);
                    if (ct.IsCancellationRequested || IsDisposed) return;

                    ScenarioHeaderInfo info = BveReferenceParser.InspectScenarioHeader(read.Bytes, read.IsTruncated);
                    _headerStore.Upsert(entry, info);
                    _headerCacheDirty = true;
                    _headerStore.TryGetValid(entry, out header);

                    if (header != null && !IsDisposed)
                    {
                        if (!string.IsNullOrWhiteSpace(header.Title))
                        {
                            selectedItem.Text = header.Title;
                        }
                        if (selectedItem.SubItems.Count >= 4)
                        {
                            selectedItem.SubItems[1].Text = header.RouteTitle ?? string.Empty;
                            selectedItem.SubItems[2].Text = header.VehicleTitle ?? string.Empty;
                            selectedItem.SubItems[3].Text = header.Author ?? string.Empty;
                        }
                        RenderDetailPanel(entry, header, updateBadge);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Lazy header preview failed for '{entry.VirtualPath}': {ex.Message}");
                }
            }

            if (ct.IsCancellationRequested || IsDisposed || header == null || !header.IsScenario || string.IsNullOrWhiteSpace(header.ImagePath) || _driveClient == null)
            {
                return;
            }

            string resolvedImgPath;
            if (!ScenarioOnDrive.Core.Paths.BvePathNormalizer.TryResolveRelative(entry.VirtualPath, header.ImagePath, out resolvedImgPath))
            {
                return;
            }

            DriveIndexEntry imgEntry;
            if (!_index.TryGetByPath(resolvedImgPath, out imgEntry) || imgEntry.IsFolder || imgEntry.Size <= 0 || imgEntry.Size > 5L * 1024 * 1024)
            {
                return;
            }

            string cacheKey = imgEntry.EffectiveFileId + ":" + imgEntry.Md5Checksum;
            Image cachedImg = GetCachedThumbnail(cacheKey);
            if (cachedImg != null)
            {
                _previewImageBox.Image = cachedImg;
                return;
            }

            try
            {
                byte[] imgBytes = await _driveClient.ReadBytesAsync(imgEntry, ct);
                if (ct.IsCancellationRequested || IsDisposed) return;

                Image decoded = DecodeThumbnailImage(imgBytes);
                if (decoded == null) return;

                StoreCachedThumbnail(cacheKey, decoded);
                if (!_gridThumbnailCache.ContainsKey(cacheKey))
                {
                    Image tile = RenderTileThumbnailFromImage(decoded);
                    if (tile != null)
                    {
                        StoreCachedGridThumbnail(cacheKey, tile);
                        if (_isThumbnailView && _scenarioListView.IsHandleCreated)
                        {
                            _scenarioListView.Invalidate();
                        }
                    }
                }
                if (!ct.IsCancellationRequested && !IsDisposed &&
                    _scenarioListView.SelectedItems.Count > 0 &&
                    ReferenceEquals(_scenarioListView.SelectedItems[0].Tag, entry))
                {
                    _previewImageBox.Image = decoded;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.Warn($"Thumbnail preview failed for '{resolvedImgPath}': {ex.Message}");
            }
        }

        private void RenderDetailPanel(DriveIndexEntry entry, ScenarioHeaderCacheEntry header, string updateBadge)
        {
            if (_detailTitleLabel == null || IsDisposed) return;

            if (entry == null)
            {
                _previewImageBox.Image = null;
                _detailTitleLabel.Text = "シナリオを選択すると詳細が表示されます";
                _detailCommentLabel.Text = string.Empty;
                _detailMetaLabel.Text = "「ヘッダー検証」を実行すると、路線・車両・作者・説明・サムネイル情報が一覧に反映されます。";
                return;
            }

            if (header != null && !header.IsScenario)
            {
                _previewImageBox.Image = null;
                _detailTitleLabel.Text = ScenarioOnDrive.Core.Paths.BvePathNormalizer.GetFileName(entry.VirtualPath) + "（非シナリオ）";
                _detailCommentLabel.Text = "このファイルは BveTs Scenario ヘッダーで始まっていません。";
                _detailMetaLabel.Text = $"ファイル: {entry.VirtualPath}";
                return;
            }

            _previewImageBox.Image = null;
            if (header != null && !string.IsNullOrWhiteSpace(header.ImagePath))
            {
                string resolvedImgPath;
                DriveIndexEntry imgEntry;
                if (ScenarioOnDrive.Core.Paths.BvePathNormalizer.TryResolveRelative(entry.VirtualPath, header.ImagePath, out resolvedImgPath) &&
                    _index.TryGetByPath(resolvedImgPath, out imgEntry))
                {
                    Image cached = GetCachedThumbnail(imgEntry.EffectiveFileId + ":" + imgEntry.Md5Checksum);
                    if (cached != null) _previewImageBox.Image = cached;
                }
            }

            string title = (header != null && !string.IsNullOrWhiteSpace(header.Title))
                ? header.Title
                : ScenarioOnDrive.Core.Paths.BvePathNormalizer.GetFileName(entry.VirtualPath);
            string route = (header != null && !string.IsNullOrWhiteSpace(header.RouteTitle)) ? header.RouteTitle : "-";
            string vehicle = (header != null && !string.IsNullOrWhiteSpace(header.VehicleTitle)) ? header.VehicleTitle : "-";
            string author = (header != null && !string.IsNullOrWhiteSpace(header.Author)) ? header.Author : "-";
            string comment = header?.Comment ?? string.Empty;
            string sizeText = entry.Size < 1024 ? entry.Size + " B" : (entry.Size / 1024.0).ToString("0.0") + " KB";

            _detailTitleLabel.Text = title;
            _detailCommentLabel.Text = !string.IsNullOrWhiteSpace(comment)
                ? comment
                : (header == null ? "詳細を読み込み中...（「ヘッダー検証」で全件を一括取得できます）" : "（説明なし）");
            _detailMetaLabel.Text =
                $"路線: {route}    車両: {vehicle}\r\n" +
                $"作者: {author}    状態: {updateBadge}    サイズ: {sizeText}\r\n" +
                $"ファイル: {entry.VirtualPath}";
        }

        private Image GetCachedThumbnail(string key)
        {
            Image img;
            if (!_thumbnailCache.TryGetValue(key, out img))
            {
                return null;
            }
            _thumbnailLru.Remove(key);
            _thumbnailLru.AddLast(key);
            return img;
        }

        private void StoreCachedThumbnail(string key, Image img)
        {
            Image existing;
            if (_thumbnailCache.TryGetValue(key, out existing))
            {
                _thumbnailLru.Remove(key);
                _thumbnailLru.AddLast(key);
                img.Dispose();
                return;
            }

            _thumbnailCache[key] = img;
            _thumbnailLru.AddLast(key);

            while (_thumbnailLru.Count > MaxCachedThumbnails)
            {
                string oldestKey = _thumbnailLru.First.Value;
                _thumbnailLru.RemoveFirst();
                Image oldImg;
                if (_thumbnailCache.TryGetValue(oldestKey, out oldImg))
                {
                    if (ReferenceEquals(_previewImageBox.Image, oldImg))
                    {
                        _previewImageBox.Image = null;
                    }
                    oldImg.Dispose();
                    _thumbnailCache.Remove(oldestKey);
                }
            }
        }

        private static Image DecodeThumbnailImage(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }
            try
            {
                using (var ms = new MemoryStream(bytes, writable: false))
                using (Image raw = Image.FromStream(ms))
                {
                    return new Bitmap(raw);
                }
            }
            catch
            {
                return null;
            }
        }

        private void PopulateRulesList()
        {
            _rulesListView.BeginUpdate();
            try
            {
                _rulesListView.Items.Clear();
                foreach (SyncOverrideRule r in _ruleStore.Rules)
                {
                    string desc = r.SyncWholeTargetFolder ? "フォルダ丸ごと同期" : $"追加フォルダ {r.ExtraFolders.Count} / ファイル {r.ExtraFiles.Count}";
                    var item = new ListViewItem(r.Scope.ToString()) { Tag = r.Id };
                    item.SubItems.Add(r.TargetKey);
                    item.SubItems.Add(desc);
                    item.SubItems.Add(r.UpdatedUtc);
                    _rulesListView.Items.Add(item);
                }
            }
            finally
            {
                _rulesListView.EndUpdate();
            }
        }

        private void PopulateDiagnostics(ScenarioSyncPlan plan)
        {
            var lines = new List<string>();
            lines.Add($"インデックス最終更新: {_index.LastSyncedUtc}");
            lines.Add($"インデックスファイル数: {_index.FileCount:N0}");
            lines.Add($"検証済みシナリオ数: {_headerStore.CountVerifiedScenarios(_index):N0}");
            lines.Add($"Drive 同名重複警告: {_index.DuplicateWarnings.Count} 件");
            foreach (DriveDuplicateWarning dup in _index.DuplicateWarnings.Take(50))
            {
                lines.Add($"  [重複] {dup.VirtualPath} (採用: {dup.SelectedFileId} / 除外: {dup.ShadowedFileId})");
            }

            if (plan != null)
            {
                lines.Add(string.Empty);
                lines.Add($"=== 直近の解析結果: {plan.Resolution.ScenarioEntry.VirtualPath} ===");
                lines.Add($"取得予定ファイル: {plan.Resolution.PlannedFiles.Count} 件 / 合計 {plan.RequiredBytes / (1024.0 * 1024.0):0.00} MB");
                lines.Add($"前回プレイからの変更ファイル数: {plan.UpdatedFileCount}");
                lines.Add($"MAX_PATH 警告: {plan.MaxPathWarnings.Count} 件");
                foreach (string w in plan.MaxPathWarnings.Take(50))
                {
                    lines.Add("  [MAX_PATH] " + w);
                }
                lines.Add($"警告: {plan.Resolution.Warnings.Count} 件");
                foreach (string w in plan.Resolution.Warnings.Take(50))
                {
                    lines.Add("  [WARN] " + w);
                }
                lines.Add($"未解決参照: {plan.Resolution.UnresolvedReferences.Count} 件");
                foreach (var u in plan.Resolution.UnresolvedReferences.Take(100))
                {
                    lines.Add($"  [未解決] {u.SourceFile} -> {u.RawReference} ({u.Reason})");
                }
            }

            _diagBox.Text = string.Join(Environment.NewLine, lines);
        }

        private void SetBusy(bool busy, string status)
        {
            if (busy)
            {
                _gridThumbCts?.Cancel();
                _activeCts?.Dispose();
                _activeCts = new CancellationTokenSource();
            }
            _refreshIndexBtn.Enabled = !busy;
            if (_verifyHeadersBtn != null) _verifyHeadersBtn.Enabled = !busy;
            if (_displayModeCombo != null) _displayModeCombo.Enabled = !busy;
            _playBtn.Enabled = !busy;
            _syncVehicleBtn.Enabled = !busy;
            _syncRouteBtn.Enabled = !busy;
            _cancelBtn.Enabled = busy;
            if (!busy && _progressBar != null)
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = 0;
            }
            _statusLabel.Text = status ?? string.Empty;
        }

        private void ToggleThumbnailView(bool enabled)
        {
            _isThumbnailView = enabled;
            if (!enabled)
            {
                _gridThumbCts?.Cancel();
            }

            _scenarioListView.BeginUpdate();
            try
            {
                if (enabled)
                {
                    _scenarioListView.OwnerDraw = true;
                    _scenarioListView.GridLines = false;
                    _scenarioListView.TileSize = new Size(336, 82);
                    _scenarioListView.View = View.Tile;
                }
                else
                {
                    _scenarioListView.OwnerDraw = false;
                    _scenarioListView.View = View.Details;
                    _scenarioListView.GridLines = true;
                }
            }
            finally
            {
                _scenarioListView.EndUpdate();
            }

            if (_scenarioListView.IsHandleCreated)
            {
                _scenarioListView.Invalidate();
            }

            if (enabled)
            {
                StartGridThumbnailLoading();
            }
        }

        private void OnScenarioListViewDrawItem(object sender, DrawListViewItemEventArgs e)
        {
            if (!_isThumbnailView || e.Bounds.Width <= 0 || e.Bounds.Height <= 0)
            {
                e.DrawDefault = true;
                return;
            }

            Graphics g = e.Graphics;
            Rectangle bounds = e.Bounds;
            bool selected = e.Item.Selected;

            using (var bgBrush = new SolidBrush(selected ? SystemColors.Highlight : Color.White))
            {
                g.FillRectangle(bgBrush, bounds);
            }

            var imgRect = new Rectangle(bounds.X + 6, bounds.Y + 6, TileThumbWidth, TileThumbHeight);
            g.FillRectangle(Brushes.White, imgRect);

            Image thumb = null;
            string cacheKey = null;
            DriveIndexEntry entry = e.Item.Tag as DriveIndexEntry;
            DriveIndexEntry imgEntry;
            if (entry != null && TryResolveThumbnailEntry(entry, out imgEntry))
            {
                cacheKey = imgEntry.EffectiveFileId + ":" + imgEntry.Md5Checksum;
                thumb = GetCachedGridThumbnail(cacheKey);
            }

            if (thumb != null)
            {
                g.DrawImage(thumb, imgRect);
            }
            else
            {
                using (var phBrush = new SolidBrush(Color.FromArgb(240, 242, 245)))
                {
                    g.FillRectangle(phBrush, imgRect);
                }
                string placeholder = (cacheKey != null && _gridThumbnailLoading.Contains(cacheKey)) ? "読込中..." : "No Image";
                TextRenderer.DrawText(
                    g,
                    placeholder,
                    _tileSubFont ?? Font,
                    imgRect,
                    Color.FromArgb(145, 150, 160),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            using (var borderPen = new Pen(selected ? Color.FromArgb(220, 232, 250) : Color.FromArgb(215, 219, 224)))
            {
                g.DrawRectangle(borderPen, imgRect.X, imgRect.Y, imgRect.Width - 1, imgRect.Height - 1);
            }

            int textX = bounds.X + TileThumbWidth + 14;
            int textW = Math.Max(40, bounds.Width - TileThumbWidth - 20);
            Color titleColor = selected ? Color.White : Color.FromArgb(20, 20, 20);
            Color subColor = selected ? Color.FromArgb(228, 238, 255) : Color.FromArgb(95, 95, 95);
            TextFormatFlags flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

            Font titleFont = _tileTitleFont ?? Font;
            Font subFont = _tileSubFont ?? Font;

            TextRenderer.DrawText(g, e.Item.Text, titleFont, new Rectangle(textX, bounds.Y + 6, textW, 18), titleColor, flags);
            if (e.Item.SubItems.Count > 1 && !string.IsNullOrEmpty(e.Item.SubItems[1].Text))
            {
                TextRenderer.DrawText(g, e.Item.SubItems[1].Text, subFont, new Rectangle(textX, bounds.Y + 25, textW, 16), subColor, flags);
            }
            if (e.Item.SubItems.Count > 2 && !string.IsNullOrEmpty(e.Item.SubItems[2].Text))
            {
                TextRenderer.DrawText(g, e.Item.SubItems[2].Text, subFont, new Rectangle(textX, bounds.Y + 42, textW, 16), subColor, flags);
            }
            if (e.Item.SubItems.Count > 3 && !string.IsNullOrEmpty(e.Item.SubItems[3].Text))
            {
                TextRenderer.DrawText(g, e.Item.SubItems[3].Text, subFont, new Rectangle(textX, bounds.Y + 59, textW, 16), subColor, flags);
            }
        }

        private async void StartGridThumbnailLoading()
        {
            if (!_isThumbnailView || _driveClient == null || IsDisposed || _activeCts != null && !_refreshIndexBtn.Enabled)
            {
                return;
            }

            _gridThumbCts?.Cancel();
            _gridThumbCts?.Dispose();
            var localCts = new CancellationTokenSource();
            _gridThumbCts = localCts;
            CancellationToken ct = localCts.Token;

            var uniqueEntries = new Dictionary<string, DriveIndexEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _scenarioListView.Items.Count; i++)
            {
                DriveIndexEntry entry = _scenarioListView.Items[i].Tag as DriveIndexEntry;
                if (entry == null) continue;
                DriveIndexEntry imgEntry;
                if (!TryResolveThumbnailEntry(entry, out imgEntry)) continue;
                string key = imgEntry.EffectiveFileId + ":" + imgEntry.Md5Checksum;
                if (_gridThumbnailCache.ContainsKey(key) || _gridThumbnailFailed.Contains(key)) continue;
                if (!uniqueEntries.ContainsKey(key))
                {
                    uniqueEntries[key] = imgEntry;
                    _gridThumbnailLoading.Add(key);
                }
            }

            if (uniqueEntries.Count == 0)
            {
                return;
            }

            if (_scenarioListView.IsHandleCreated)
            {
                _scenarioListView.Invalidate();
            }

            var workList = uniqueEntries.ToList();
            int total = workList.Count;
            int completed = 0;

            using (var gate = new SemaphoreSlim(6, 6))
            {
                var tasks = new List<Task>(total);
                try
                {
                    for (int i = 0; i < total; i++)
                    {
                        KeyValuePair<string, DriveIndexEntry> kv = workList[i];
                        await gate.WaitAsync(ct);
                        tasks.Add(Task.Run(async () =>
                        {
                            Image tile = null;
                            try
                            {
                                byte[] bytes = await _driveClient.ReadBytesAsync(kv.Value, ct).ConfigureAwait(false);
                                tile = RenderTileThumbnailFromBytes(bytes);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }
                            catch (Exception ex)
                            {
                                _logger.Warn($"Grid thumbnail failed for '{kv.Value.VirtualPath}': {ex.Message}");
                            }
                            finally
                            {
                                gate.Release();
                            }

                            int cur = Interlocked.Increment(ref completed);
                            try
                            {
                                if (IsDisposed || !IsHandleCreated || ct.IsCancellationRequested)
                                {
                                    tile?.Dispose();
                                    return;
                                }
                                BeginInvoke(new Action(() =>
                                {
                                    if (ReferenceEquals(_gridThumbCts, localCts))
                                    {
                                        _gridThumbnailLoading.Remove(kv.Key);
                                    }
                                    if (ct.IsCancellationRequested || IsDisposed || !_isThumbnailView)
                                    {
                                        tile?.Dispose();
                                        return;
                                    }

                                    if (tile != null)
                                    {
                                        StoreCachedGridThumbnail(kv.Key, tile);
                                    }
                                    else
                                    {
                                        _gridThumbnailFailed.Add(kv.Key);
                                    }

                                    if (_scenarioListView.IsHandleCreated)
                                    {
                                        _scenarioListView.Invalidate();
                                    }
                                    if (_refreshIndexBtn.Enabled)
                                    {
                                        _statusLabel.Text = cur < total
                                            ? $"サムネイル読込中: {cur:N0}/{total:N0}"
                                            : $"サムネイル読込完了 ({total:N0} 件)";
                                    }
                                }));
                            }
                            catch
                            {
                                tile?.Dispose();
                            }
                        }));
                    }
                }
                catch (OperationCanceledException)
                {
                    // Drain in-flight thumbnail workers before disposing SemaphoreSlim.
                }
                finally
                {
                    await Task.WhenAll(tasks);
                    if (!IsDisposed && ReferenceEquals(_gridThumbCts, localCts))
                    {
                        foreach (var kv in workList)
                        {
                            _gridThumbnailLoading.Remove(kv.Key);
                        }
                    }
                }
            }
        }

        private bool TryResolveThumbnailEntry(DriveIndexEntry scenarioEntry, out DriveIndexEntry imgEntry)
        {
            imgEntry = null;
            ScenarioHeaderCacheEntry header;
            if (!_headerStore.TryGetValid(scenarioEntry, out header) || !header.IsScenario || string.IsNullOrWhiteSpace(header.ImagePath))
            {
                return false;
            }
            string resolvedImgPath;
            if (!ScenarioOnDrive.Core.Paths.BvePathNormalizer.TryResolveRelative(scenarioEntry.VirtualPath, header.ImagePath, out resolvedImgPath))
            {
                return false;
            }
            if (!_index.TryGetByPath(resolvedImgPath, out imgEntry) || imgEntry.IsFolder || imgEntry.Size <= 0 || imgEntry.Size > 5L * 1024 * 1024)
            {
                imgEntry = null;
                return false;
            }
            return true;
        }

        private Image GetCachedGridThumbnail(string key)
        {
            Image img;
            if (!_gridThumbnailCache.TryGetValue(key, out img))
            {
                return null;
            }
            _gridThumbnailLru.Remove(key);
            _gridThumbnailLru.AddLast(key);
            return img;
        }

        private void StoreCachedGridThumbnail(string key, Image img)
        {
            Image existing;
            if (_gridThumbnailCache.TryGetValue(key, out existing))
            {
                _gridThumbnailLru.Remove(key);
                _gridThumbnailLru.AddLast(key);
                img.Dispose();
                return;
            }

            _gridThumbnailCache[key] = img;
            _gridThumbnailLru.AddLast(key);

            while (_gridThumbnailLru.Count > MaxGridThumbnails)
            {
                string oldestKey = _gridThumbnailLru.First.Value;
                _gridThumbnailLru.RemoveFirst();
                Image oldImg;
                if (_gridThumbnailCache.TryGetValue(oldestKey, out oldImg))
                {
                    oldImg.Dispose();
                    _gridThumbnailCache.Remove(oldestKey);
                }
            }
        }

        private static Image RenderTileThumbnailFromBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }
            try
            {
                using (var ms = new MemoryStream(bytes, writable: false))
                using (Image raw = Image.FromStream(ms))
                {
                    return RenderTileThumbnailFromImage(raw);
                }
            }
            catch
            {
                return null;
            }
        }

        private static Image RenderTileThumbnailFromImage(Image raw)
        {
            if (raw == null || raw.Width <= 0 || raw.Height <= 0)
            {
                return null;
            }
            try
            {
                var canvas = new Bitmap(TileThumbWidth, TileThumbHeight);
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;

                    double scale = Math.Min((double)TileThumbWidth / raw.Width, (double)TileThumbHeight / raw.Height);
                    int drawW = Math.Max(1, (int)Math.Round(raw.Width * scale));
                    int drawH = Math.Max(1, (int)Math.Round(raw.Height * scale));
                    int drawX = (TileThumbWidth - drawW) / 2;
                    int drawY = (TileThumbHeight - drawH) / 2;
                    g.DrawImage(raw, drawX, drawY, drawW, drawH);
                }
                return canvas;
            }
            catch
            {
                return null;
            }
        }

        private sealed class DoubleBufferedListView : ListView
        {
            public DoubleBufferedListView()
            {
                DoubleBuffered = true;
            }
        }

        private void WriteResult(HelperResultMessage result)
        {
            if (_resultWritten || string.IsNullOrWhiteSpace(_args.ResultFilePath))
            {
                return;
            }
            try
            {
                JsonFileStore.SaveAtomic(_args.ResultFilePath, result);
                _resultWritten = true;
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to write IPC result file.", ex);
            }
        }
    }
}
