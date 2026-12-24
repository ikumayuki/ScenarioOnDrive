using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Cache
{
    [DataContract]
    public sealed class SessionLockInfo
    {
        [DataMember(Name = "pid")]
        public int Pid { get; set; }

        [DataMember(Name = "sessionId")]
        public string SessionId { get; set; } = string.Empty;

        [DataMember(Name = "createdUtc")]
        public string CreatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("o");

        [DataMember(Name = "lastAccessedUtc")]
        public string LastAccessedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("o");
    }

    [DataContract]
    public sealed class PendingDeleteList
    {
        [DataMember(Name = "paths")]
        public List<string> Paths { get; set; } = new List<string>();
    }

    public sealed class CleanupReport
    {
        public int DeletedSessions { get; set; }
        public int DeletedPendingPaths { get; set; }
        public int RemainingPendingPaths { get; set; }
        public int SkippedActiveSessions { get; set; }
    }

    /// <summary>
    /// Manages process-isolated session cache folders, PID lock protection for simultaneous BVE5/BVE6
    /// instances, pending-delete retries for OS-locked DLLs, disk-space preflight checks, and optional LRU eviction.
    /// </summary>
    public sealed class SessionCacheManager
    {
        public const string LockFileName = "session.lock";

        private readonly string _cacheRoot;
        private readonly string _pendingDeleteFile;
        private readonly ILogger _logger;

        public SessionCacheManager(string cacheRoot, string pendingDeleteFile, ILogger logger = null)
        {
            if (string.IsNullOrWhiteSpace(cacheRoot))
            {
                throw new ArgumentException("Cache root must not be empty.", nameof(cacheRoot));
            }
            _cacheRoot = cacheRoot;
            _pendingDeleteFile = pendingDeleteFile;
            _logger = logger ?? NullLogger.Instance;
        }

        public string CacheRoot => _cacheRoot;

        public string CreateSessionDirectory(int ownerPid, string sessionId = null)
        {
            if (!Directory.Exists(_cacheRoot))
            {
                Directory.CreateDirectory(_cacheRoot);
            }

            string id = string.IsNullOrWhiteSpace(sessionId)
                ? ownerPid + "_" + Guid.NewGuid().ToString("N").Substring(0, 8)
                : sessionId;

            string sessionDir = Path.Combine(_cacheRoot, id);
            Directory.CreateDirectory(sessionDir);

            var lockInfo = new SessionLockInfo
            {
                Pid = ownerPid,
                SessionId = id,
                CreatedUtc = DateTimeOffset.UtcNow.ToString("o"),
                LastAccessedUtc = DateTimeOffset.UtcNow.ToString("o")
            };
            JsonFileStore.SaveAtomic(Path.Combine(sessionDir, LockFileName), lockInfo);
            return sessionDir;
        }

        public void TouchSession(string sessionDir)
        {
            string lockPath = Path.Combine(sessionDir, LockFileName);
            if (!File.Exists(lockPath))
            {
                return;
            }
            try
            {
                SessionLockInfo info = JsonFileStore.LoadOrDefault(lockPath, () => new SessionLockInfo());
                info.LastAccessedUtc = DateTimeOffset.UtcNow.ToString("o");
                JsonFileStore.SaveAtomic(lockPath, info);
            }
            catch (Exception ex)
            {
                _logger.Warn("Failed to touch session lock: " + ex.Message);
            }
        }

        public bool DeleteSessionDirectory(string sessionDir)
        {
            if (string.IsNullOrWhiteSpace(sessionDir) || !Directory.Exists(sessionDir))
            {
                return true;
            }

            var failedPaths = new List<string>();
            DeleteDirectoryBestEffort(sessionDir, failedPaths);

            if (failedPaths.Count > 0)
            {
                AddPendingDeletes(failedPaths);
                _logger.Warn($"Deferred deletion for {failedPaths.Count} locked item(s) under {sessionDir}.");
                return false;
            }

            return true;
        }

        public CleanupReport CleanupStaleSessions(Func<int, bool> isPidAlive = null, string currentSessionDir = null)
        {
            var report = new CleanupReport();
            Func<int, bool> aliveCheck = isPidAlive ?? DefaultIsPidAlive;

            // Step 1: Retry previously locked files/directories.
            if (!string.IsNullOrEmpty(_pendingDeleteFile) && File.Exists(_pendingDeleteFile))
            {
                PendingDeleteList pending = JsonFileStore.LoadOrDefault(_pendingDeleteFile, () => new PendingDeleteList());
                var stillFailed = new List<string>();
                foreach (string target in pending.Paths ?? new List<string>())
                {
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        continue;
                    }
                    if (!File.Exists(target) && !Directory.Exists(target))
                    {
                        continue;
                    }
                    if (TryDeletePath(target))
                    {
                        report.DeletedPendingPaths++;
                    }
                    else
                    {
                        stillFailed.Add(target);
                    }
                }
                pending.Paths = stillFailed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                JsonFileStore.SaveAtomic(_pendingDeleteFile, pending);
                report.RemainingPendingPaths = pending.Paths.Count;
            }

            // Step 2: Sweep dead-PID session folders.
            if (!Directory.Exists(_cacheRoot))
            {
                return report;
            }

            string normalizedCurrent = string.IsNullOrEmpty(currentSessionDir)
                ? null
                : Path.GetFullPath(currentSessionDir).TrimEnd(Path.DirectorySeparatorChar);

            foreach (string dir in Directory.GetDirectories(_cacheRoot))
            {
                string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                if (normalizedCurrent != null && string.Equals(fullDir, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    report.SkippedActiveSessions++;
                    continue;
                }

                string lockPath = Path.Combine(dir, LockFileName);
                if (File.Exists(lockPath))
                {
                    SessionLockInfo lockInfo = null;
                    try
                    {
                        lockInfo = JsonFileStore.LoadOrDefault<SessionLockInfo>(lockPath, () => null);
                    }
                    catch
                    {
                        lockInfo = null;
                    }

                    if (lockInfo != null && lockInfo.Pid > 0 && aliveCheck(lockInfo.Pid))
                    {
                        report.SkippedActiveSessions++;
                        continue;
                    }
                }

                if (DeleteSessionDirectory(dir))
                {
                    report.DeletedSessions++;
                }
            }

            return report;
        }

        public int EnforceLruLimit(long maxBytes, string activeSessionDir, Func<int, bool> isPidAlive = null)
        {
            if (!Directory.Exists(_cacheRoot))
            {
                return 0;
            }

            Func<int, bool> aliveCheck = isPidAlive ?? DefaultIsPidAlive;
            string normalizedActive = string.IsNullOrEmpty(activeSessionDir)
                ? null
                : Path.GetFullPath(activeSessionDir).TrimEnd(Path.DirectorySeparatorChar);

            var candidates = new List<Tuple<string, long, DateTimeOffset, bool>>();
            long totalBytes = 0;

            foreach (string dir in Directory.GetDirectories(_cacheRoot))
            {
                long size = GetDirectorySize(dir);
                totalBytes += size;

                string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                bool isProtected = normalizedActive != null &&
                                   string.Equals(fullDir, normalizedActive, StringComparison.OrdinalIgnoreCase);

                DateTimeOffset lastAccess = Directory.GetLastWriteTimeUtc(dir);
                string lockPath = Path.Combine(dir, LockFileName);
                if (File.Exists(lockPath))
                {
                    try
                    {
                        SessionLockInfo info = JsonFileStore.LoadOrDefault<SessionLockInfo>(lockPath, () => null);
                        if (info != null)
                        {
                            if (info.Pid > 0 && aliveCheck(info.Pid))
                            {
                                isProtected = true;
                            }
                            DateTimeOffset parsed;
                            if (DateTimeOffset.TryParse(info.LastAccessedUtc, out parsed))
                            {
                                lastAccess = parsed;
                            }
                        }
                    }
                    catch { }
                }

                candidates.Add(Tuple.Create(dir, size, lastAccess, isProtected));
            }

            int evicted = 0;
            foreach (var item in candidates.Where(c => !c.Item4).OrderBy(c => c.Item3))
            {
                if (totalBytes <= maxBytes)
                {
                    break;
                }
                if (DeleteSessionDirectory(item.Item1))
                {
                    totalBytes -= item.Item2;
                    evicted++;
                }
            }

            return evicted;
        }

        public static bool HasSufficientDiskSpace(string path, long requiredBytes, long marginBytes, out long availableBytes)
        {
            availableBytes = -1;
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root))
                {
                    return true;
                }
                var drive = new DriveInfo(root);
                availableBytes = drive.AvailableFreeSpace;
                return availableBytes >= (requiredBytes + marginBytes);
            }
            catch
            {
                // If DriveInfo isn't available for unusual mount points, don't hard-block.
                return true;
            }
        }

        public static long GetDirectorySize(string directory)
        {
            long sum = 0;
            if (!Directory.Exists(directory))
            {
                return 0;
            }
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    sum += new FileInfo(file).Length;
                }
                catch { }
            }
            return sum;
        }

        public static bool DefaultIsPidAlive(int pid)
        {
            try
            {
                Process proc = Process.GetProcessById(pid);
                return !proc.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private void AddPendingDeletes(IEnumerable<string> paths)
        {
            if (string.IsNullOrEmpty(_pendingDeleteFile))
            {
                return;
            }
            PendingDeleteList pending = JsonFileStore.LoadOrDefault(_pendingDeleteFile, () => new PendingDeleteList());
            var set = new HashSet<string>(pending.Paths ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                set.Add(path);
            }
            pending.Paths = set.ToList();
            JsonFileStore.SaveAtomic(_pendingDeleteFile, pending);
        }

        private void DeleteDirectoryBestEffort(string dir, List<string> failedPaths)
        {
            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    if (!TryDeleteFile(file))
                    {
                        failedPaths.Add(file);
                    }
                }

                foreach (string subDir in Directory.GetDirectories(dir))
                {
                    DeleteDirectoryBestEffort(subDir, failedPaths);
                }

                Directory.Delete(dir, false);
            }
            catch (IOException)
            {
                failedPaths.Add(dir);
            }
            catch (UnauthorizedAccessException)
            {
                failedPaths.Add(dir);
            }
        }

        private static bool TryDeletePath(string path)
        {
            if (File.Exists(path))
            {
                return TryDeleteFile(path);
            }
            if (Directory.Exists(path))
            {
                try
                {
                    Directory.Delete(path, true);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
                File.Delete(path);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
