using System;
using System.IO;
using System.Runtime.Serialization;

namespace ScenarioOnDrive.Core.Storage
{
    public enum CacheRetentionMode
    {
        DeleteAfterPlay = 0,
        KeepUpToMaxBytes = 1
    }

    public enum DriveRootMode
    {
        ScenariosFolder = 0,
        BveTsParentFolder = 1
    }

    [DataContract]
    public sealed class AppConfig
    {
        [DataMember(Name = "credentialsFilePath")]
        public string CredentialsFilePath { get; set; } = string.Empty;

        [DataMember(Name = "tokenFilePath")]
        public string TokenFilePath { get; set; } = string.Empty;

        [DataMember(Name = "driveRootFolderId")]
        public string DriveRootFolderId { get; set; } = string.Empty;

        [DataMember(Name = "driveRootMode")]
        public DriveRootMode DriveRootMode { get; set; } = DriveRootMode.ScenariosFolder;

        [DataMember(Name = "cacheRootPath")]
        public string CacheRootPath { get; set; } = GetDefaultCacheDirectory();

        [DataMember(Name = "retentionMode")]
        public CacheRetentionMode RetentionMode { get; set; } = CacheRetentionMode.DeleteAfterPlay;

        [DataMember(Name = "maxCacheBytes")]
        public long MaxCacheBytes { get; set; } = 10L * 1024 * 1024 * 1024; // 10 GiB

        [DataMember(Name = "maxConcurrentDownloads")]
        public int MaxConcurrentDownloads { get; set; } = 6;

        [DataMember(Name = "maxAutoSyncFolderFiles")]
        public int MaxAutoSyncFolderFiles { get; set; } = 500;

        [DataMember(Name = "maxAutoSyncFolderBytes")]
        public long MaxAutoSyncFolderBytes { get; set; } = 256L * 1024 * 1024; // 256 MiB

        [DataMember(Name = "downloadBothPluginArchitectures")]
        public bool DownloadBothPluginArchitectures { get; set; } = false;

        [DataMember(Name = "warnOnExecutableFiles")]
        public bool WarnOnExecutableFiles { get; set; } = true;

        [DataMember(Name = "freeSpaceMarginBytes")]
        public long FreeSpaceMarginBytes { get; set; } = 256L * 1024 * 1024; // 256 MiB

        [DataMember(Name = "helperExecutablePath")]
        public string HelperExecutablePath { get; set; } = string.Empty;

        [DataMember(Name = "skipZoneIdentifierCleanup")]
        public bool SkipZoneIdentifierCleanup { get; set; } = false;

        public static string GetDefaultDataDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "ScenarioOnDrive");
            }
            return Path.Combine(Path.GetTempPath(), "ScenarioOnDrive");
        }

        public static string GetDefaultCacheDirectory()
        {
            if (Path.DirectorySeparatorChar == '\\')
            {
                // Short root path mitigates Windows MAX_PATH (260) failures in BVE and native ATS DLLs.
                return @"C:\BveSoD\c";
            }
            return Path.Combine(Path.GetTempPath(), "bvesod_c");
        }

        public string GetEffectiveTokenPath(string dataDir)
        {
            if (!string.IsNullOrWhiteSpace(TokenFilePath))
            {
                return TokenFilePath;
            }
            return Path.Combine(dataDir, "token.dat");
        }

        public void ClampDefaults()
        {
            if (MaxConcurrentDownloads < 1) MaxConcurrentDownloads = 1;
            if (MaxConcurrentDownloads > 16) MaxConcurrentDownloads = 16;
            if (MaxAutoSyncFolderFiles < 1) MaxAutoSyncFolderFiles = 1;
            if (MaxAutoSyncFolderBytes < 1024 * 1024) MaxAutoSyncFolderBytes = 1024 * 1024;
            if (MaxCacheBytes < 100L * 1024 * 1024) MaxCacheBytes = 100L * 1024 * 1024;
            if (FreeSpaceMarginBytes < 0) FreeSpaceMarginBytes = 0;
            if (string.IsNullOrWhiteSpace(CacheRootPath))
            {
                CacheRootPath = GetDefaultCacheDirectory();
            }
        }
    }

    public sealed class AppPaths
    {
        public AppPaths(string dataDirectory)
        {
            DataDirectory = dataDirectory;
            ConfigFile = Path.Combine(dataDirectory, "config.json");
            IndexFile = Path.Combine(dataDirectory, "index.json");
            IndexBinaryFile = Path.Combine(dataDirectory, "index.bin");
            ScenarioHeadersFile = Path.Combine(dataDirectory, "scenario-headers.json");
            RulesFile = Path.Combine(dataDirectory, "rules.json");
            TrustFile = Path.Combine(dataDirectory, "trust.json");
            HistoryFile = Path.Combine(dataDirectory, "history.json");
            PendingDeleteFile = Path.Combine(dataDirectory, "pending-delete.json");
            LogsDirectory = Path.Combine(dataDirectory, "logs");
            IpcDirectory = Path.Combine(dataDirectory, "ipc");
        }

        public string DataDirectory { get; }
        public string ConfigFile { get; }
        public string IndexFile { get; }
        public string IndexBinaryFile { get; }
        public string ScenarioHeadersFile { get; }
        public string RulesFile { get; }
        public string TrustFile { get; }
        public string HistoryFile { get; }
        public string PendingDeleteFile { get; }
        public string LogsDirectory { get; }
        public string IpcDirectory { get; }
    }
}
