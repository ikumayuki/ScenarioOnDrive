using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace ScenarioOnDrive.Setup
{
    internal sealed class SetupForm : Form
    {
        private readonly ComboBox _targetDirCombo;
        private readonly Label _statusLabel;
        private readonly Label _installedVersionLabel;
        private readonly CheckBox _removeUserDataCheck;
        private readonly TextBox _logBox;
        private readonly Button _installButton;
        private readonly Button _uninstallButton;

        public SetupForm()
        {
            string version = SetupEngine.GetProductVersion();
            Text = "ScenarioOnDrive セットアップ v" + version;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(640, 480);
            MinimumSize = new Size(580, 430);
            MaximizeBox = false;
            Font = SystemFonts.MessageBoxFont;

            var headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 68,
                BackColor = Color.FromArgb(24, 64, 112),
                Padding = new Padding(18, 12, 18, 10)
            };
            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 26,
                ForeColor = Color.White,
                Font = new Font(Font.FontFamily, 13f, FontStyle.Bold),
                Text = "ScenarioOnDrive セットアップ"
            };
            var subtitleLabel = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.FromArgb(220, 232, 248),
                Text = "BVE Trainsim 5.8 / 6 用 Google ドライブシナリオランチャー (v" + version + ")"
            };
            headerPanel.Controls.Add(subtitleLabel);
            headerPanel.Controls.Add(titleLabel);

            var bodyPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 1,
                Padding = new Padding(18, 14, 18, 6)
            };
            bodyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            _statusLabel = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4),
                Text = "BveEX の Extensions フォルダを検索しています..."
            };
            bodyPanel.Controls.Add(_statusLabel);

            _installedVersionLabel = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 10),
                ForeColor = Color.FromArgb(60, 60, 60),
                Text = string.Empty
            };
            bodyPanel.Controls.Add(_installedVersionLabel);

            var dirLabel = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4),
                Font = new Font(Font, FontStyle.Bold),
                Text = "配置先（BveEX 通常版 2.0\\Extensions フォルダ）"
            };
            bodyPanel.Controls.Add(dirLabel);

            var dirRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Height = 32,
                ColumnCount = 3,
                Margin = new Padding(0, 0, 0, 4)
            };
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _targetDirCombo = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDown,
                Margin = new Padding(0, 2, 6, 0)
            };
            _targetDirCombo.TextChanged += (s, e) => UpdateInstalledStatus();

            var browseButton = new Button
            {
                Text = "参照...",
                Width = 76,
                Height = 25,
                Margin = new Padding(0, 1, 6, 0)
            };
            browseButton.Click += OnBrowseClicked;

            var rescanButton = new Button
            {
                Text = "再検出",
                Width = 70,
                Height = 25,
                Margin = new Padding(0, 1, 0, 0)
            };
            rescanButton.Click += (s, e) => DetectExtensionsDirs();

            dirRow.Controls.Add(_targetDirCombo, 0, 0);
            dirRow.Controls.Add(browseButton, 1, 0);
            dirRow.Controls.Add(rescanButton, 2, 0);
            bodyPanel.Controls.Add(dirRow);

            var noteLabel = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(580, 0),
                ForeColor = Color.FromArgb(90, 90, 90),
                Margin = new Padding(0, 2, 0, 10),
                Text = "※ Legacy\\Extensions（旧 AtsEX 互換用）ではなく、BveEx.CoreExtensions.dll がある 2.0\\Extensions を指定してください。BVE5.8 / BVE6 で共通です。"
            };
            bodyPanel.Controls.Add(noteLabel);

            _removeUserDataCheck = new CheckBox
            {
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4),
                Text = "アンインストール時に設定・インデックス・学習ルール（%LOCALAPPDATA%\\ScenarioOnDrive）も削除する"
            };
            bodyPanel.Controls.Add(_removeUserDataCheck);

            var logContainer = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(18, 4, 18, 8)
            };
            var logHeader = new Label
            {
                Dock = DockStyle.Top,
                Height = 20,
                Text = "実行ログ"
            };
            _logBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                Font = new Font(FontFamily.GenericMonospace, 8.75f)
            };
            logContainer.Controls.Add(_logBox);
            logContainer.Controls.Add(logHeader);

            var footerPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 54,
                BackColor = Color.FromArgb(242, 244, 247),
                Padding = new Padding(18, 10, 18, 10)
            };
            footerPanel.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(212, 216, 222)))
                {
                    e.Graphics.DrawLine(pen, 0, 0, footerPanel.Width, 0);
                }
            };

            var buttonFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false
            };

            var closeButton = new Button
            {
                Text = "閉じる",
                Width = 90,
                Height = 30,
                Margin = new Padding(6, 0, 0, 0)
            };
            closeButton.Click += (s, e) => Close();

            _uninstallButton = new Button
            {
                Text = "アンインストール",
                Width = 122,
                Height = 30,
                Margin = new Padding(6, 0, 0, 0)
            };
            _uninstallButton.Click += OnUninstallClicked;

            _installButton = new Button
            {
                Text = "インストール / 更新",
                Width = 152,
                Height = 30,
                Font = new Font(Font, FontStyle.Bold),
                Margin = new Padding(0)
            };
            _installButton.Click += OnInstallClicked;

            buttonFlow.Controls.Add(closeButton);
            buttonFlow.Controls.Add(_uninstallButton);
            buttonFlow.Controls.Add(_installButton);
            footerPanel.Controls.Add(buttonFlow);

            AcceptButton = _installButton;
            CancelButton = closeButton;

            Controls.Add(logContainer);
            Controls.Add(bodyPanel);
            Controls.Add(headerPanel);
            Controls.Add(footerPanel);

            DetectExtensionsDirs();
        }

        private void DetectExtensionsDirs()
        {
            _targetDirCombo.Items.Clear();
            List<string> candidates = SetupEngine.FindBveExExtensionsDirs(includeLegacyIfInstalled: false);
            for (int i = 0; i < candidates.Count; i++)
            {
                _targetDirCombo.Items.Add(candidates[i]);
            }

            if (candidates.Count > 0)
            {
                _targetDirCombo.SelectedIndex = 0;
                _statusLabel.ForeColor = Color.FromArgb(20, 110, 45);
                _statusLabel.Text = candidates.Count == 1
                    ? "BveEX 通常版 Extensions フォルダを自動検出しました。"
                    : "BveEX 通常版 Extensions フォルダを " + candidates.Count + " 件検出しました。";
                AppendLog("自動検出: " + candidates[0]);
            }
            else
            {
                string defaultGuess = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
                    @"BveEx\2.0\Extensions");
                _targetDirCombo.Text = defaultGuess;
                _statusLabel.ForeColor = Color.FromArgb(165, 85, 0);
                _statusLabel.Text = "BveEX の通常版 Extensions フォルダを自動検出できませんでした。「参照...」で指定してください。";
                AppendLog("未検出: 先に BveEX 本体が導入されているか確認してください。");
            }

            UpdateInstalledStatus();
        }

        private void UpdateInstalledStatus()
        {
            string dir = _targetDirCombo.Text.Trim();
            if (SetupEngine.IsInstalledInDir(dir))
            {
                string ver = SetupEngine.GetInstalledVersion(dir);
                _installedVersionLabel.Text = "現在の状態: 導入済み (v" + ver + ") — 上書き更新またはアンインストールできます。";
                _uninstallButton.Enabled = true;
            }
            else
            {
                _installedVersionLabel.Text = "現在の状態: 未インストール";
                _uninstallButton.Enabled = false;
            }
        }

        private void OnBrowseClicked(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "BveEX 通常版（2.0\\Extensions）フォルダを選択してください。";
                string current = _targetDirCombo.Text.Trim();
                if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
                {
                    dlg.SelectedPath = current;
                }
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _targetDirCombo.Text = dlg.SelectedPath;
                }
            }
        }

        private bool EnsureProcessesClosed()
        {
            string running;
            if (SetupEngine.AreTargetProcessesRunning(out running))
            {
                MessageBox.Show(
                    this,
                    running + " が起動中です。\r\nDLL がロックされるため、終了してからやり直してください。",
                    "ScenarioOnDrive セットアップ",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        private void OnInstallClicked(object sender, EventArgs e)
        {
            if (!EnsureProcessesClosed()) return;

            string targetDir = _targetDirCombo.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                MessageBox.Show(this, "配置先フォルダを指定してください。", "ScenarioOnDrive セットアップ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (SetupEngine.IsLegacyPath(targetDir))
            {
                DialogResult legacyConfirm = MessageBox.Show(
                    this,
                    "選択されたフォルダは Legacy（旧 AtsEX 互換用）の可能性があります:\r\n" + targetDir +
                    "\r\n\r\n通常は 2.0\\Extensions（BveEx.CoreExtensions.dll があるフォルダ）へ配置する必要があります。\r\nそれでも続行しますか？",
                    "ScenarioOnDrive セットアップ",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (legacyConfirm != DialogResult.Yes) return;
            }
            else if (Directory.Exists(targetDir) && !File.Exists(Path.Combine(targetDir, "BveEx.CoreExtensions.dll")))
            {
                DialogResult missingCoreConfirm = MessageBox.Show(
                    this,
                    "選択されたフォルダ内に BveEx.CoreExtensions.dll が見つかりません:\r\n" + targetDir +
                    "\r\n\r\n正しい BveEX 通常版 Extensions フォルダか確認してください。\r\n続行しますか？",
                    "ScenarioOnDrive セットアップ",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);
                if (missingCoreConfirm != DialogResult.Yes) return;
            }

            SetBusy(true);
            try
            {
                AppendLog("--- インストール開始 ---");
                SetupActionResult result = SetupEngine.Install(targetDir);
                for (int i = 0; i < result.Logs.Count; i++)
                {
                    AppendLog(result.Logs[i]);
                }
                AppendLog("インストールが完了しました。");
                AppendLog("BVE を起動し、右クリック →「ScenarioOnDrive: ドライブからシナリオを開く...」を選んでください。");
                UpdateInstalledStatus();

                MessageBox.Show(
                    this,
                    "ScenarioOnDrive のインストール（更新）が完了しました。\r\n\r\n" +
                    "BVE を起動し、画面を右クリックして\r\n「ScenarioOnDrive: ドライブからシナリオを開く...」を選択してください。",
                    "ScenarioOnDrive セットアップ",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (UnauthorizedAccessException ex)
            {
                HandleError("フォルダへの書き込み権限がありません。\r\nSetup.exe を右クリックし「管理者として実行」をお試しください。", ex);
            }
            catch (Exception ex)
            {
                HandleError("インストールに失敗しました。", ex);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void OnUninstallClicked(object sender, EventArgs e)
        {
            if (!EnsureProcessesClosed()) return;

            string targetDir = _targetDirCombo.Text.Trim();
            bool removeUserData = _removeUserDataCheck.Checked;

            string confirmMsg = "ScenarioOnDrive の本体ファイルを削除しますか？\r\n対象: " + targetDir;
            if (removeUserData)
            {
                confirmMsg += "\r\n\r\n※ 設定・インデックス・学習ルール（%LOCALAPPDATA%\\ScenarioOnDrive）も削除されます。";
            }

            if (MessageBox.Show(
                this,
                confirmMsg,
                "ScenarioOnDrive アンインストール",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            SetBusy(true);
            try
            {
                AppendLog("--- アンインストール開始 ---");
                SetupActionResult result = SetupEngine.Uninstall(targetDir, removeUserData);
                if (result.Logs.Count == 0)
                {
                    AppendLog("削除対象のファイルはありませんでした。");
                }
                else
                {
                    for (int i = 0; i < result.Logs.Count; i++)
                    {
                        AppendLog(result.Logs[i]);
                    }
                }
                AppendLog("アンインストールが完了しました。");
                UpdateInstalledStatus();

                MessageBox.Show(
                    this,
                    "アンインストールが完了しました。",
                    "ScenarioOnDrive セットアップ",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (UnauthorizedAccessException ex)
            {
                HandleError("フォルダからの削除権限がありません。\r\nSetup.exe を右クリックし「管理者として実行」をお試しください。", ex);
            }
            catch (Exception ex)
            {
                HandleError("アンインストールに失敗しました。", ex);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void HandleError(string headline, Exception ex)
        {
            AppendLog("ERROR: " + headline + " " + ex.Message);
            MessageBox.Show(
                this,
                headline + "\r\n\r\n" + ex.Message,
                "ScenarioOnDrive セットアップ",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        private void SetBusy(bool busy)
        {
            _installButton.Enabled = !busy;
            _uninstallButton.Enabled = !busy && SetupEngine.IsInstalledInDir(_targetDirCombo.Text.Trim());
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        private void AppendLog(string line)
        {
            if (_logBox.TextLength > 0)
            {
                _logBox.AppendText(Environment.NewLine);
            }
            _logBox.AppendText(line);
        }
    }
}
