using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ScenarioOnDrive.Setup
{
    internal sealed class SetupActionResult
    {
        public List<string> Logs { get; } = new List<string>();
    }

    internal static class SetupEngine
    {
        public const string PluginResourceName = "Payload.ScenarioOnDrive.Plugin.dll";
        public const string HelperExeResourceName = "Payload.Helper.ScenarioOnDrive.Helper.exe";
        public const string CoreDllResourceName = "Payload.Helper.ScenarioOnDrive.Core.dll";
        public const string HelperConfigResourceName = "Payload.Helper.ScenarioOnDrive.Helper.exe.config";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteFileW(string lpFileName);

        public static string GetProductVersion()
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                object[] attrs = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                if (attrs != null && attrs.Length > 0)
                {
                    string info = ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion;
                    if (!string.IsNullOrWhiteSpace(info))
                    {
                        int plusIdx = info.IndexOf('+');
                        return plusIdx > 0 ? info.Substring(0, plusIdx) : info;
                    }
                }
                Version v = asm.GetName().Version;
                if (v != null)
                {
                    return v.ToString(3);
                }
            }
            catch
            {
            }
            return "0.1.0";
        }

        public static string GetDefaultDataDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? string.Empty
                : Path.Combine(localAppData, "ScenarioOnDrive");
        }

        public static bool AreTargetProcessesRunning(out string runningProcessNames)
        {
            var names = new List<string>();
            string[] watchList = { "BveTs", "ScenarioOnDrive.Helper" };
            for (int i = 0; i < watchList.Length; i++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(watchList[i]);
                    if (procs != null && procs.Length > 0)
                    {
                        names.Add(watchList[i] + ".exe");
                    }
                    if (procs != null)
                    {
                        for (int j = 0; j < procs.Length; j++)
                        {
                            procs[j].Dispose();
                        }
                    }
                }
                catch
                {
                }
            }
            runningProcessNames = string.Join(", ", names.ToArray());
            return names.Count > 0;
        }

        public static List<string> FindBveExExtensionsDirs(bool includeLegacyIfInstalled)
        {
            var rootCandidates = new List<string>();
            string commonDocs = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);

            string[] callerTxtPaths =
            {
                @"C:\Program Files\mackoy\BveTs6\Input Devices\BveEx.Caller.InputDevice.txt",
                @"C:\Program Files (x86)\mackoy\BveTs5\Input Devices\BveEx.Caller.InputDevice.txt",
                Path.Combine(commonDocs, @"mackoy\BveTs6\Input Devices\BveEx.Caller.InputDevice.txt"),
                Path.Combine(commonDocs, @"mackoy\BveTs5\Input Devices\BveEx.Caller.InputDevice.txt")
            };

            for (int i = 0; i < callerTxtPaths.Length; i++)
            {
                try
                {
                    if (File.Exists(callerTxtPaths[i]))
                    {
                        string raw = File.ReadAllText(callerTxtPaths[i]);
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            string target = raw.Trim();
                            if (Directory.Exists(target))
                            {
                                rootCandidates.Add(target);
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            string[] fallbackRoots =
            {
                Path.Combine(commonDocs, "BveEx"),
                @"C:\Program Files\mackoy\BveTs6\Input Devices\BveEx",
                @"C:\Program Files (x86)\mackoy\BveTs5\Input Devices\BveEx",
                Path.Combine(commonDocs, @"mackoy\BveTs6\Input Devices\BveEx"),
                Path.Combine(commonDocs, @"mackoy\BveTs5\Input Devices\BveEx")
            };

            for (int i = 0; i < fallbackRoots.Length; i++)
            {
                if (Directory.Exists(fallbackRoots[i]))
                {
                    rootCandidates.Add(fallbackRoots[i]);
                }
            }

            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new List<string>();

            for (int i = 0; i < rootCandidates.Count; i++)
            {
                string root = rootCandidates[i].TrimEnd('\\', '/');
                if (!seenRoots.Add(root)) continue;

                var dirs = new List<string>();
                CollectExtensionsDirs(root, 0, 2, dirs);

                for (int j = 0; j < dirs.Count; j++)
                {
                    string full = dirs[j];
                    if (includeLegacyIfInstalled)
                    {
                        if (IsInstalledInDir(full) && seenDirs.Add(full))
                        {
                            found.Add(full);
                        }
                        continue;
                    }

                    if (IsLegacyPath(full)) continue;
                    string coreExt = Path.Combine(full, "BveEx.CoreExtensions.dll");
                    if (File.Exists(coreExt) && seenDirs.Add(full))
                    {
                        found.Add(full);
                    }
                }
            }

            found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(b, a));
            return found;
        }

        private static void CollectExtensionsDirs(string currentDir, int depth, int maxDepth, List<string> results)
        {
            if (depth > maxDepth) return;
            try
            {
                string[] subDirs = Directory.GetDirectories(currentDir);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    string sub = subDirs[i];
                    string name = Path.GetFileName(sub);
                    if (string.Equals(name, "Extensions", StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(sub);
                    }
                    if (depth < maxDepth)
                    {
                        CollectExtensionsDirs(sub, depth + 1, maxDepth, results);
                    }
                }
            }
            catch
            {
            }
        }

        public static bool IsLegacyPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string normalized = path.Replace('/', '\\');
            return normalized.IndexOf(@"\Legacy\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   normalized.EndsWith(@"\Legacy", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsInstalledInDir(string extDir)
        {
            if (string.IsNullOrWhiteSpace(extDir)) return false;
            return File.Exists(Path.Combine(extDir, "ScenarioOnDrive.Plugin.dll")) ||
                   File.Exists(Path.Combine(extDir, "Helper", "ScenarioOnDrive.Helper.exe"));
        }

        public static string GetInstalledVersion(string extDir)
        {
            try
            {
                string pluginPath = Path.Combine(extDir, "ScenarioOnDrive.Plugin.dll");
                if (!File.Exists(pluginPath)) return null;
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(pluginPath);
                if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                {
                    int plusIdx = info.ProductVersion.IndexOf('+');
                    return plusIdx > 0 ? info.ProductVersion.Substring(0, plusIdx) : info.ProductVersion;
                }
                if (!string.IsNullOrWhiteSpace(info.FileVersion))
                {
                    return info.FileVersion;
                }
            }
            catch
            {
            }
            return "不明";
        }

        public static SetupActionResult Install(string extDir)
        {
            if (string.IsNullOrWhiteSpace(extDir))
            {
                throw new ArgumentException("配置先フォルダを指定してください。");
            }

            string normalizedDir = extDir.Trim().TrimEnd('\\', '/');
            if (!Directory.Exists(normalizedDir))
            {
                throw new DirectoryNotFoundException("指定されたフォルダが見つかりません: " + normalizedDir);
            }

            string helperDir = Path.Combine(normalizedDir, "Helper");
            Directory.CreateDirectory(helperDir);

            Assembly asm = Assembly.GetExecutingAssembly();
            var result = new SetupActionResult();

            ExtractResource(asm, PluginResourceName, Path.Combine(normalizedDir, "ScenarioOnDrive.Plugin.dll"), required: true, result: result);
            ExtractResource(asm, HelperExeResourceName, Path.Combine(helperDir, "ScenarioOnDrive.Helper.exe"), required: true, result: result);
            ExtractResource(asm, CoreDllResourceName, Path.Combine(helperDir, "ScenarioOnDrive.Core.dll"), required: true, result: result);
            ExtractResource(asm, HelperConfigResourceName, Path.Combine(helperDir, "ScenarioOnDrive.Helper.exe.config"), required: false, result: result);

            return result;
        }

        public static SetupActionResult Uninstall(string extDir, bool removeUserData)
        {
            var result = new SetupActionResult();
            if (!string.IsNullOrWhiteSpace(extDir))
            {
                string normalizedDir = extDir.Trim().TrimEnd('\\', '/');
                string helperDir = Path.Combine(normalizedDir, "Helper");
                string[] files =
                {
                    Path.Combine(normalizedDir, "ScenarioOnDrive.Plugin.dll"),
                    Path.Combine(helperDir, "ScenarioOnDrive.Helper.exe"),
                    Path.Combine(helperDir, "ScenarioOnDrive.Core.dll"),
                    Path.Combine(helperDir, "ScenarioOnDrive.Helper.exe.config")
                };

                for (int i = 0; i < files.Length; i++)
                {
                    if (File.Exists(files[i]))
                    {
                        File.Delete(files[i]);
                        result.Logs.Add("削除: " + files[i]);
                    }
                }

                if (Directory.Exists(helperDir) &&
                    Directory.GetFileSystemEntries(helperDir).Length == 0)
                {
                    Directory.Delete(helperDir);
                    result.Logs.Add("削除 (空フォルダ): " + helperDir);
                }
            }

            if (removeUserData)
            {
                string dataDir = GetDefaultDataDirectory();
                if (!string.IsNullOrEmpty(dataDir) &&
                    string.Equals(Path.GetFileName(dataDir), "ScenarioOnDrive", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(dataDir))
                {
                    Directory.Delete(dataDir, true);
                    result.Logs.Add("削除 (ユーザーデータ): " + dataDir);
                }
            }

            return result;
        }

        private static void ExtractResource(Assembly asm, string resourceName, string destinationPath, bool required, SetupActionResult result)
        {
            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    if (required)
                    {
                        throw new InvalidOperationException("内蔵リソースが見つかりません: " + resourceName);
                    }
                    return;
                }

                string tempPath = destinationPath + ".tmp";
                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.CopyTo(fs);
                    }

                    if (File.Exists(destinationPath))
                    {
                        File.Delete(destinationPath);
                    }
                    File.Move(tempPath, destinationPath);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch
                    {
                    }
                    throw;
                }
                TryRemoveZoneIdentifier(destinationPath);
                result.Logs.Add("配置: " + destinationPath);
            }
        }

        private static void TryRemoveZoneIdentifier(string filePath)
        {
            try
            {
                DeleteFileW(filePath + ":Zone.Identifier");
            }
            catch
            {
            }
        }
    }
}
