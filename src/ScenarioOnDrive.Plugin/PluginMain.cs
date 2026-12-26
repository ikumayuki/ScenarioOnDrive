using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using BveEx.Extensions.ContextMenuHacker;
using BveEx.PluginHost;
using BveEx.PluginHost.Plugins;
using BveEx.PluginHost.Plugins.Extensions;

namespace ScenarioOnDrive.Plugin
{
    /// <summary>
    /// Ultra-lightweight BveEX Extension DLL with zero third-party dependencies.
    /// Delegates all Google Drive I/O, OAuth, parsing, security dialogs, and post-exit
    /// cache cleanup to ScenarioOnDrive.Helper.exe to eliminate Assembly Hell inside BveTs.exe.
    /// </summary>
    [Plugin(PluginType.Extension)]
    internal sealed class PluginMain : AssemblyPluginBase, IExtension
    {
        private ToolStripMenuItem _openLauncherMenuItem;
        private ToolStripMenuItem _resyncMenuItem;
        private readonly string _dataDirectory;
        private readonly string _ipcDirectory;
        private readonly string _logFilePath;
        private readonly object _logSync = new object();

        private bool _helperRunning;
        private string _activeSessionDirectory = string.Empty;
        private string _activeScenarioDrivePath = string.Empty;

        public PluginMain(PluginBuilder builder) : base(builder)
        {
            _dataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScenarioOnDrive");
            _ipcDirectory = Path.Combine(_dataDirectory, "ipc");
            _logFilePath = Path.Combine(_dataDirectory, "logs", "plugin.log");

            try
            {
                // Extensions.GetExtension cannot be called inside an Extension constructor;
                // wait until BveEX finishes loading all extensions.
                Extensions.AllExtensionsLoaded += OnAllExtensionsLoaded;
                BveHacker.ScenarioCreated += OnScenarioCreated;
                LogInfo("ScenarioOnDrive.Plugin initialized (waiting for AllExtensionsLoaded). Is64Bit=" + Environment.Is64BitProcess);

                // Clean up leftover sessions from any previously crashed BVE process in the background.
                SpawnCleanupWatchdog(ownerPid: 0, sessionDir: string.Empty);
            }
            catch (Exception ex)
            {
                LogError("Initialization failed.", ex);
            }
        }

        private void OnAllExtensionsLoaded(object sender, EventArgs e)
        {
            try
            {
                IContextMenuHacker menuHacker = Extensions.GetExtension<IContextMenuHacker>();
                _openLauncherMenuItem = menuHacker.AddClickableMenuItem(
                    "ScenarioOnDrive: ドライブからシナリオを開く...",
                    OnOpenLauncherClicked,
                    ContextMenuItemType.Plugins);
                _resyncMenuItem = menuHacker.AddClickableMenuItem(
                    "ScenarioOnDrive: 現在のシナリオを丸ごと再同期...",
                    OnResyncClicked,
                    ContextMenuItemType.Plugins);
                LogInfo("Context menu items registered.");
            }
            catch (Exception ex)
            {
                LogError("Failed to register context menu items in OnAllExtensionsLoaded.", ex);
            }
        }

        public override void Dispose()
        {
            try
            {
                Extensions.AllExtensionsLoaded -= OnAllExtensionsLoaded;
                BveHacker.ScenarioCreated -= OnScenarioCreated;
                if (_openLauncherMenuItem != null) _openLauncherMenuItem.Dispose();
                if (_resyncMenuItem != null) _resyncMenuItem.Dispose();

                PluginConfigSnapshot cfg = LoadConfigSnapshot();
                if (cfg.RetentionMode == 0 && !string.IsNullOrEmpty(_activeSessionDirectory))
                {
                    // Spawn detached watchdog that waits for BveTs.exe to exit so OS-locked ATS DLLs are deleted.
                    SpawnCleanupWatchdog(Process.GetCurrentProcess().Id, _activeSessionDirectory);
                }
            }
            catch (Exception ex)
            {
                LogError("Dispose failed.", ex);
            }
        }

        public override void Tick(TimeSpan elapsed)
        {
            // Intentionally empty: MainForm.OpenScenario must NEVER be called from Tick().
        }

        private void OnScenarioCreated(ScenarioCreatedEventArgs e)
        {
            LogInfo("ScenarioCreated fired. IsScenarioCreated=" + BveHacker.IsScenarioCreated);
        }

        private void OnOpenLauncherClicked(object sender, EventArgs e)
        {
            LaunchHelper(resyncScenarioPath: null, resyncMode: null);
        }

        private void OnResyncClicked(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(_activeScenarioDrivePath))
            {
                ShowMessageBox(
                    "現在 ScenarioOnDrive から開いているシナリオがありません。\r\n先に「ドライブからシナリオを開く...」で起動してください。",
                    MessageBoxIcon.Information);
                return;
            }

            DialogResult dr = MessageBox.Show(
                BveHacker.MainFormSource,
                $"シナリオ「{_activeScenarioDrivePath}」の車両フォルダを丸ごと再同期して開き直しますか？\r\n" +
                "（「いいえ」を選ぶと路線＋車両の両方を丸ごと再同期します）",
                "ScenarioOnDrive - 丸ごと再同期",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);

            if (dr == DialogResult.Cancel) return;
            string mode = dr == DialogResult.Yes ? "vehicle" : "both";
            LaunchHelper(_activeScenarioDrivePath, mode);
        }

        private void LaunchHelper(string resyncScenarioPath, string resyncMode)
        {
            if (_helperRunning)
            {
                ShowMessageBox("ScenarioOnDrive ランチャーは既に起動しています。", MessageBoxIcon.Information);
                return;
            }

            string helperExe = ResolveHelperPath();
            if (string.IsNullOrEmpty(helperExe) || !File.Exists(helperExe))
            {
                ShowMessageBox(
                    "ScenarioOnDrive.Helper.exe が見つかりません。\r\nプラグインフォルダ内の Helper\\ScenarioOnDrive.Helper.exe、または config.json の helperExecutablePath を確認してください。",
                    MessageBoxIcon.Error);
                return;
            }

            Directory.CreateDirectory(_ipcDirectory);
            int ownerPid = Process.GetCurrentProcess().Id;
            string sessionId = ownerPid + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string resultFile = Path.Combine(_ipcDirectory, sessionId + "-result.json");

            var args = new StringBuilder();
            args.Append("--owner-pid ").Append(ownerPid);
            args.Append(" --session-id ").Append(QuoteArg(sessionId));
            args.Append(" --is64 ").Append(Environment.Is64BitProcess ? "true" : "false");
            args.Append(" --result-file ").Append(QuoteArg(resultFile));
            args.Append(" --data-dir ").Append(QuoteArg(_dataDirectory));

            if (!string.IsNullOrEmpty(resyncScenarioPath))
            {
                args.Append(" --resync-scenario-path ").Append(QuoteArg(resyncScenarioPath));
                args.Append(" --resync-mode ").Append(QuoteArg(resyncMode ?? "vehicle"));
            }

            try
            {
                _helperRunning = true;
                var psi = new ProcessStartInfo
                {
                    FileName = helperExe,
                    Arguments = args.ToString(),
                    WorkingDirectory = Path.GetDirectoryName(helperExe),
                    UseShellExecute = false
                };

                Process proc = Process.Start(psi);
                Task.Run(() => WaitForHelperAndOpenScenario(proc, resultFile));
            }
            catch (Exception ex)
            {
                _helperRunning = false;
                LogError("Failed to launch Helper.", ex);
                ShowMessageBox("ランチャー起動に失敗しました:\r\n" + ex.Message, MessageBoxIcon.Error);
            }
        }

        private void WaitForHelperAndOpenScenario(Process proc, string resultFile)
        {
            try
            {
                proc?.WaitForExit();
                if (!File.Exists(resultFile))
                {
                    return;
                }

                string json = File.ReadAllText(resultFile, Encoding.UTF8);
                try { File.Delete(resultFile); } catch { }

                HelperResultSnapshot result = DeserializeJson<HelperResultSnapshot>(json);
                if (result == null || !string.Equals(result.Status, "openScenario", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (string.IsNullOrEmpty(result.ScenarioLocalPath) || !File.Exists(result.ScenarioLocalPath))
                {
                    LogError("Helper returned missing scenario path: " + (result?.ScenarioLocalPath ?? string.Empty), null);
                    return;
                }

                PluginConfigSnapshot cfg = LoadConfigSnapshot();
                string previousSessionDir = _activeSessionDirectory;
                _activeSessionDirectory = result.SessionDirectory ?? string.Empty;
                _activeScenarioDrivePath = result.ScenarioDrivePath ?? string.Empty;

                // Clean up previous session immediately when switching scenarios (locked DLLs defer to pending-delete).
                if (cfg.RetentionMode == 0 &&
                    !string.IsNullOrEmpty(previousSessionDir) &&
                    !string.Equals(previousSessionDir, _activeSessionDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    SpawnCleanupWatchdog(ownerPid: 0, sessionDir: previousSessionDir);
                }

                // Marshal OpenScenario strictly onto the WinForms UI thread (never inside Tick).
                Form mainFormSource = BveHacker.MainFormSource;
                if (mainFormSource != null && mainFormSource.IsHandleCreated)
                {
                    mainFormSource.BeginInvoke(new Action(() => InvokeOpenScenarioOnUiThread(result.ScenarioLocalPath)));
                }
                else
                {
                    LogError("MainFormSource handle unavailable; cannot invoke OpenScenario.", null);
                }
            }
            catch (Exception ex)
            {
                LogError("Error processing Helper result.", ex);
            }
            finally
            {
                _helperRunning = false;
            }
        }

        private void InvokeOpenScenarioOnUiThread(string scenarioLocalPath)
        {
            try
            {
                object mainForm = BveHacker.MainForm;
                if (mainForm == null)
                {
                    ShowMessageBox("BVE MainForm の参照を取得できませんでした。", MessageBoxIcon.Error);
                    return;
                }

                // Reflective dispatch handles minor BveEX v2.0 / v2.1 OpenScenario overload variations.
                Type formType = mainForm.GetType();
                MethodInfo[] methods = formType.GetMethods(BindingFlags.Instance | BindingFlags.Public);
                foreach (MethodInfo method in methods)
                {
                    if (!string.Equals(method.Name, "OpenScenario", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    ParameterInfo[] parameters = method.GetParameters();
                    if (parameters.Length == 1 && parameters[0].ParameterType == typeof(string))
                    {
                        method.Invoke(mainForm, new object[] { scenarioLocalPath });
                        LogInfo("Opened scenario via OpenScenario(string): " + scenarioLocalPath);
                        return;
                    }
                    if (parameters.Length == 1 && string.Equals(parameters[0].ParameterType.Name, "ScenarioInfo", StringComparison.Ordinal))
                    {
                        object scenarioInfo = TryCreateScenarioInfo(parameters[0].ParameterType, scenarioLocalPath);
                        if (scenarioInfo != null)
                        {
                            method.Invoke(mainForm, new object[] { scenarioInfo });
                            LogInfo("Opened scenario via OpenScenario(ScenarioInfo): " + scenarioLocalPath);
                            return;
                        }
                    }
                }

                string msg =
                    "対応する MainForm.OpenScenario メソッドが見つかりませんでした。\r\n" +
                    "導入されている BveEX のバージョン互換性を確認してください。\r\n\r\n" +
                    "取得済みシナリオパス:\r\n" + scenarioLocalPath;
                LogError(msg, null);
                ShowMessageBox(msg, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                LogError("OpenScenario failed.", ex);
                ShowMessageBox(
                    "シナリオの読込開始に失敗しました:\r\n" + ex.Message +
                    "\r\n\r\n※ファイル不足が疑われる場合は右クリックメニューから「現在のシナリオを丸ごと再同期...」を試してください。",
                    MessageBoxIcon.Error);
            }
        }

        private static object TryCreateScenarioInfo(Type scenarioInfoType, string scenarioLocalPath)
        {
            MethodInfo fromFile = scenarioInfoType.GetMethod("FromFile", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null)
                                  ?? scenarioInfoType.GetMethod("FromPath", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
            if (fromFile != null)
            {
                return fromFile.Invoke(null, new object[] { scenarioLocalPath });
            }
            ConstructorInfo ctor = scenarioInfoType.GetConstructor(new[] { typeof(string) });
            if (ctor != null)
            {
                return ctor.Invoke(new object[] { scenarioLocalPath });
            }
            return null;
        }

        private void SpawnCleanupWatchdog(int ownerPid, string sessionDir)
        {
            try
            {
                string helperExe = ResolveHelperPath();
                if (string.IsNullOrEmpty(helperExe) || !File.Exists(helperExe))
                {
                    return;
                }

                var args = new StringBuilder();
                args.Append("--cleanup-after-pid ").Append(ownerPid);
                args.Append(" --data-dir ").Append(QuoteArg(_dataDirectory));
                if (!string.IsNullOrEmpty(sessionDir))
                {
                    args.Append(" --session-dir ").Append(QuoteArg(sessionDir));
                }

                var psi = new ProcessStartInfo
                {
                    FileName = helperExe,
                    Arguments = args.ToString(),
                    WorkingDirectory = Path.GetDirectoryName(helperExe),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogError("Failed to spawn cleanup watchdog.", ex);
            }
        }

        private string ResolveHelperPath()
        {
            PluginConfigSnapshot cfg = LoadConfigSnapshot();
            if (!string.IsNullOrWhiteSpace(cfg.HelperExecutablePath) && File.Exists(cfg.HelperExecutablePath))
            {
                return cfg.HelperExecutablePath;
            }

            string pluginDir = Path.GetDirectoryName(typeof(PluginMain).Assembly.Location) ?? string.Empty;
            string[] candidates =
            {
                Path.Combine(pluginDir, "Helper", "ScenarioOnDrive.Helper.exe"),
                Path.Combine(pluginDir, "ScenarioOnDrive.Helper.exe")
            };
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            return candidates[0];
        }

        private PluginConfigSnapshot LoadConfigSnapshot()
        {
            string configFile = Path.Combine(_dataDirectory, "config.json");
            if (!File.Exists(configFile))
            {
                return new PluginConfigSnapshot();
            }
            try
            {
                string json = File.ReadAllText(configFile, Encoding.UTF8);
                return DeserializeJson<PluginConfigSnapshot>(json) ?? new PluginConfigSnapshot();
            }
            catch
            {
                return new PluginConfigSnapshot();
            }
        }

        private static T DeserializeJson<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true
            });
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var ms = new MemoryStream(bytes))
            {
                return (T)serializer.ReadObject(ms);
            }
        }

        private static string QuoteArg(string value)
        {
            string s = value ?? string.Empty;
            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in s)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }
            sb.Append('"');
            return sb.ToString();
        }

        private void ShowMessageBox(string text, MessageBoxIcon icon)
        {
            Form owner = BveHacker.MainFormSource;
            if (owner != null && owner.IsHandleCreated && owner.InvokeRequired)
            {
                owner.BeginInvoke(new Action(() => MessageBox.Show(owner, text, "ScenarioOnDrive", MessageBoxButtons.OK, icon)));
            }
            else
            {
                MessageBox.Show(owner, text, "ScenarioOnDrive", MessageBoxButtons.OK, icon);
            }
        }

        private void LogInfo(string msg) => WriteLog("INFO", msg, null);
        private void LogError(string msg, Exception ex) => WriteLog("ERROR", msg, ex);

        private void WriteLog(string level, string msg, Exception ex)
        {
            try
            {
                string dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")).Append(" [").Append(level).Append("] ").Append(msg);
                if (ex != null) sb.AppendLine().Append(ex);
                sb.AppendLine();
                lock (_logSync)
                {
                    File.AppendAllText(_logFilePath, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch { }
        }

        [DataContract]
        private sealed class PluginConfigSnapshot
        {
            [DataMember(Name = "retentionMode")]
            public int RetentionMode { get; set; }

            [DataMember(Name = "helperExecutablePath")]
            public string HelperExecutablePath { get; set; } = string.Empty;
        }

        [DataContract]
        private sealed class HelperResultSnapshot
        {
            [DataMember(Name = "status")]
            public string Status { get; set; } = string.Empty;

            [DataMember(Name = "scenarioLocalPath")]
            public string ScenarioLocalPath { get; set; } = string.Empty;

            [DataMember(Name = "sessionDirectory")]
            public string SessionDirectory { get; set; } = string.Empty;

            [DataMember(Name = "scenarioDrivePath")]
            public string ScenarioDrivePath { get; set; } = string.Empty;
        }
    }
}
