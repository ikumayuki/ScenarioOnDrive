using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using ScenarioOnDrive.Core.Cache;
using ScenarioOnDrive.Core.Ipc;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Helper
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] rawArgs)
        {
            // .NET Framework 4.8 defaults DefaultConnectionLimit to 2 per host, which throttles parallel Drive API requests.
            System.Net.ServicePointManager.DefaultConnectionLimit = 32;
            System.Net.ServicePointManager.Expect100Continue = false;

            HelperCommandArgs args = HelperCommandArgs.Parse(rawArgs);

            if (args.IsCleanupWatchdog)
            {
                return RunCleanupWatchdog(args);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
            return 0;
        }

        /// <summary>
        /// Waits until the owning BveTs.exe exits so OS-locked ATS/BveEX DLLs are released,
        /// then deletes the session directory and cleans up any stale or pending-delete paths.
        /// </summary>
        private static int RunCleanupWatchdog(HelperCommandArgs args)
        {
            string dataDir = !string.IsNullOrWhiteSpace(args.DataDirectory)
                ? args.DataDirectory
                : AppConfig.GetDefaultDataDirectory();
            var paths = new AppPaths(dataDir);
            var logger = new FileLogger(Path.Combine(paths.LogsDirectory, "cleanup.log"));

            try
            {
                if (args.OwnerPid > 0)
                {
                    try
                    {
                        Process proc = Process.GetProcessById(args.OwnerPid);
                        proc.WaitForExit();
                    }
                    catch (ArgumentException)
                    {
                        // Process already exited.
                    }
                }

                // Allow OS file handles to fully unwind after process termination.
                Thread.Sleep(750);

                AppConfig config = JsonFileStore.LoadOrDefault(paths.ConfigFile, () => new AppConfig());
                var cache = new SessionCacheManager(config.CacheRootPath, paths.PendingDeleteFile, logger);

                if (!string.IsNullOrWhiteSpace(args.SessionDirectory))
                {
                    cache.DeleteSessionDirectory(args.SessionDirectory);
                }

                cache.CleanupStaleSessions();
                return 0;
            }
            catch (Exception ex)
            {
                logger.Error("Cleanup watchdog failed.", ex);
                return 1;
            }
        }
    }
}
