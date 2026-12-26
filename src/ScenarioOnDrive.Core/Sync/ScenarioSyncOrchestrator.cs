using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScenarioOnDrive.Core.Cache;
using ScenarioOnDrive.Core.Drive;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Parser;
using ScenarioOnDrive.Core.Paths;
using ScenarioOnDrive.Core.Security;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Sync
{
    public interface IFileDownloader
    {
        Task DownloadFileToPathAsync(
            DriveIndexEntry entry,
            string destinationPath,
            bool acknowledgeAbuse,
            CancellationToken cancellationToken);
    }

    public sealed class DriveFileDownloaderAdapter : IFileDownloader
    {
        private readonly GoogleDriveApiClient _client;
        public DriveFileDownloaderAdapter(GoogleDriveApiClient client) { _client = client; }
        public Task DownloadFileToPathAsync(
            DriveIndexEntry entry,
            string destinationPath,
            bool acknowledgeAbuse,
            CancellationToken cancellationToken)
        {
            return _client.DownloadFileToPathAsync(entry, destinationPath, acknowledgeAbuse, cancellationToken);
        }
    }

    public sealed class DownloadProgress
    {
        public int CompletedFiles { get; set; }
        public int TotalFiles { get; set; }
        public long CompletedBytes { get; set; }
        public long TotalBytes { get; set; }
        public string CurrentFile { get; set; } = string.Empty;
    }

    public sealed class ScenarioSyncPlan
    {
        public DependencyResolutionResult Resolution { get; set; }
        public string SessionDirectory { get; set; } = string.Empty;
        public string ScenarioLocalPath { get; set; } = string.Empty;
        public List<ExecutableFinding> ExecutableFindings { get; set; } = new List<ExecutableFinding>();
        public List<string> MaxPathWarnings { get; set; } = new List<string>();
        public bool HasUpdatesSinceLastPlay { get; set; }
        public int UpdatedFileCount { get; set; }
        public long RequiredBytes { get; set; }
        public long AvailableDiskBytes { get; set; }
        public bool HasSufficientDiskSpace { get; set; } = true;

        public bool RequiresSecurityPrompt =>
            ExecutableFindings.Any(f => f.Status == BinaryTrustStatus.New || f.Status == BinaryTrustStatus.Modified);
    }

    public sealed class ScenarioSyncResult
    {
        public string SessionDirectory { get; set; } = string.Empty;
        public string ScenarioLocalPath { get; set; } = string.Empty;
        public int DownloadedCount { get; set; }
        public int ReusedPrefetchCount { get; set; }
        public long TotalBytes { get; set; }
    }

    public sealed class ScenarioSyncOrchestrator
    {
        private readonly AppConfig _config;
        private readonly DriveIndex _index;
        private readonly IDriveContentReader _reader;
        private readonly IFileDownloader _downloader;
        private readonly RuleStore _ruleStore;
        private readonly TrustStore _trustStore;
        private readonly PlayHistoryStore _historyStore;
        private readonly SessionCacheManager _cacheManager;
        private readonly ILogger _logger;
        private readonly Action<string> _zoneCleaner;

        public ScenarioSyncOrchestrator(
            AppConfig config,
            DriveIndex index,
            IDriveContentReader reader,
            IFileDownloader downloader,
            RuleStore ruleStore,
            TrustStore trustStore,
            PlayHistoryStore historyStore,
            SessionCacheManager cacheManager,
            ILogger logger = null,
            Action<string> zoneCleaner = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _index = index ?? throw new ArgumentNullException(nameof(index));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
            _ruleStore = ruleStore;
            _trustStore = trustStore;
            _historyStore = historyStore;
            _cacheManager = cacheManager ?? throw new ArgumentNullException(nameof(cacheManager));
            _logger = logger ?? NullLogger.Instance;
            _zoneCleaner = zoneCleaner;
        }

        public async Task<ScenarioSyncPlan> PlanAsync(
            DriveIndexEntry scenarioEntry,
            string sessionDirectory,
            bool is64BitTarget,
            bool forceWholeVehicleFolders = false,
            bool forceWholeRouteFolder = false,
            CancellationToken cancellationToken = default(CancellationToken),
            IProgress<DependencyResolveProgress> resolveProgress = null)
        {
            var resolver = new DependencyResolver(_index, _reader, _ruleStore);
            var options = new DependencyResolverOptions
            {
                Is64BitTarget = is64BitTarget,
                DownloadBothPluginArchitectures = _config.DownloadBothPluginArchitectures,
                MaxAutoSyncFolderFiles = _config.MaxAutoSyncFolderFiles,
                MaxAutoSyncFolderBytes = _config.MaxAutoSyncFolderBytes,
                MaxConcurrentReads = Math.Max(10, Math.Min(16, _config.MaxConcurrentDownloads)),
                ForceWholeVehicleFolders = forceWholeVehicleFolders,
                ForceWholeRouteFolder = forceWholeRouteFolder
            };

            DependencyResolutionResult resolution = await resolver.ResolveAsync(scenarioEntry, options, cancellationToken, resolveProgress).ConfigureAwait(false);
            string localScenarioPath = BvePathNormalizer.MapToLocalPath(sessionDirectory, scenarioEntry.VirtualPath);

            var plan = new ScenarioSyncPlan
            {
                Resolution = resolution,
                SessionDirectory = sessionDirectory,
                ScenarioLocalPath = localScenarioPath,
                RequiredBytes = resolution.TotalPlannedBytes,
                ExecutableFindings = DllInspector.InspectEntries(resolution.PlannedFiles, _trustStore).ToList()
            };

            // Check Windows MAX_PATH risk across all planned files.
            foreach (DriveIndexEntry file in resolution.PlannedFiles)
            {
                string dest = BvePathNormalizer.MapToLocalPath(sessionDirectory, file.VirtualPath);
                if (BvePathNormalizer.IsLikelyMaxPathRisk(dest))
                {
                    plan.MaxPathWarnings.Add($"MAX_PATH risk ({dest.Length} chars): {file.VirtualPath}");
                }
            }

            // Disk space check
            long avail;
            plan.HasSufficientDiskSpace = SessionCacheManager.HasSufficientDiskSpace(
                sessionDirectory,
                plan.RequiredBytes,
                _config.FreeSpaceMarginBytes,
                out avail);
            plan.AvailableDiskBytes = avail;

            // Compare against last played history to surface updates even in delete-after-play mode.
            if (_historyStore != null)
            {
                ScenarioPlayHistoryEntry prev = _historyStore.Find(scenarioEntry.VirtualPath);
                if (prev != null && prev.Files != null)
                {
                    var prevMap = prev.Files.ToDictionary(f => f.VirtualPath, StringComparer.OrdinalIgnoreCase);
                    int updated = 0;
                    foreach (DriveIndexEntry file in resolution.PlannedFiles)
                    {
                        PlayHistoryFileFingerprint oldFp;
                        if (!prevMap.TryGetValue(file.VirtualPath, out oldFp) ||
                            !string.Equals(oldFp.Md5Checksum, file.Md5Checksum, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(oldFp.ModifiedTimeUtc, file.ModifiedTimeUtc, StringComparison.OrdinalIgnoreCase) ||
                            oldFp.Size != file.Size)
                        {
                            updated++;
                        }
                    }
                    plan.UpdatedFileCount = updated;
                    plan.HasUpdatesSinceLastPlay = updated > 0;
                }
            }

            return plan;
        }

        public async Task<ScenarioSyncResult> DownloadPlanAsync(
            ScenarioSyncPlan plan,
            bool acknowledgeAbuse = false,
            IProgress<DownloadProgress> progress = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (!plan.HasSufficientDiskSpace)
            {
                throw new IOException(
                    $"Insufficient disk space. Required: {plan.RequiredBytes + _config.FreeSpaceMarginBytes} bytes, Available: {plan.AvailableDiskBytes} bytes.");
            }

            int totalFiles = plan.Resolution.PlannedFiles.Count;
            long totalBytes = plan.RequiredBytes;
            int completedFiles = 0;
            long completedBytes = 0;
            int downloadedCount = 0;
            int reusedCount = 0;

            int maxConcurrency = Math.Max(1, Math.Min(16, _config.MaxConcurrentDownloads));
            using (var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency))
            {
                var tasks = plan.Resolution.PlannedFiles.Select(async file =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string dest = BvePathNormalizer.MapToLocalPath(plan.SessionDirectory, file.VirtualPath);

                        byte[] prefetched;
                        if (plan.Resolution.PrefetchedTextBytes.TryGetValue(file.VirtualPath, out prefetched))
                        {
                            string dir = Path.GetDirectoryName(dest);
                            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                            {
                                Directory.CreateDirectory(dir);
                            }
                            string part = dest + ".part";
                            File.WriteAllBytes(part, prefetched);
                            if (File.Exists(dest)) File.Delete(dest);
                            File.Move(part, dest);
                            Interlocked.Increment(ref reusedCount);
                        }
                        else
                        {
                            await _downloader.DownloadFileToPathAsync(file, dest, acknowledgeAbuse, cancellationToken).ConfigureAwait(false);
                            Interlocked.Increment(ref downloadedCount);
                        }

                        if (!_config.SkipZoneIdentifierCleanup && _zoneCleaner != null && DllInspector.IsExecutableExtension(file.VirtualPath))
                        {
                            try { _zoneCleaner(dest); } catch (Exception ex) { _logger.Warn("Zone cleanup failed: " + ex.Message); }
                        }

                        int done = Interlocked.Increment(ref completedFiles);
                        long bytesDone = Interlocked.Add(ref completedBytes, Math.Max(0L, file.Size));
                        progress?.Report(new DownloadProgress
                        {
                            CompletedFiles = done,
                            TotalFiles = totalFiles,
                            CompletedBytes = bytesDone,
                            TotalBytes = totalBytes,
                            CurrentFile = file.VirtualPath
                        });
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            _cacheManager.TouchSession(plan.SessionDirectory);

            if (_historyStore != null)
            {
                var fps = plan.Resolution.PlannedFiles.Select(f => new PlayHistoryFileFingerprint
                {
                    VirtualPath = f.VirtualPath,
                    FileId = f.EffectiveFileId,
                    Md5Checksum = f.Md5Checksum,
                    ModifiedTimeUtc = f.ModifiedTimeUtc,
                    Size = f.Size
                }).ToList();
                _historyStore.RecordPlay(plan.Resolution.ScenarioEntry.EffectiveFileId, plan.Resolution.ScenarioEntry.VirtualPath, fps);
            }

            return new ScenarioSyncResult
            {
                SessionDirectory = plan.SessionDirectory,
                ScenarioLocalPath = plan.ScenarioLocalPath,
                DownloadedCount = downloadedCount,
                ReusedPrefetchCount = reusedCount,
                TotalBytes = totalBytes
            };
        }

        public void TrustFindings(IEnumerable<ExecutableFinding> findings)
        {
            if (_trustStore == null || findings == null) return;
            foreach (ExecutableFinding f in findings)
            {
                if (!string.IsNullOrEmpty(f.Md5Checksum))
                {
                    _trustStore.Trust(f.VirtualPath, "MD5", f.Md5Checksum, f.Size);
                }
            }
        }
    }
}
