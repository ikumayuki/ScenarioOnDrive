using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using ScenarioOnDrive.Core.Paths;

namespace ScenarioOnDrive.Core.Index
{
    public static class DriveMimeTypes
    {
        public const string Folder = "application/vnd.google-apps.folder";
        public const string Shortcut = "application/vnd.google-apps.shortcut";
    }

    [DataContract]
    public sealed class DriveIndexEntry
    {
        [DataMember(Name = "fileId")]
        public string FileId { get; set; } = string.Empty;

        [DataMember(Name = "name")]
        public string Name { get; set; } = string.Empty;

        [DataMember(Name = "parentId")]
        public string ParentId { get; set; } = string.Empty;

        [DataMember(Name = "virtualPath")]
        public string VirtualPath { get; set; } = string.Empty;

        [DataMember(Name = "mimeType")]
        public string MimeType { get; set; } = string.Empty;

        [DataMember(Name = "size")]
        public long Size { get; set; }

        [DataMember(Name = "modifiedTimeUtc")]
        public string ModifiedTimeUtc { get; set; } = string.Empty;

        [DataMember(Name = "md5Checksum")]
        public string Md5Checksum { get; set; } = string.Empty;

        [DataMember(Name = "shortcutTargetId")]
        public string ShortcutTargetId { get; set; } = string.Empty;

        [DataMember(Name = "shortcutTargetMimeType")]
        public string ShortcutTargetMimeType { get; set; } = string.Empty;

        [DataMember(Name = "resourceKey")]
        public string ResourceKey { get; set; } = string.Empty;

        public bool IsFolder =>
            string.Equals(MimeType, DriveMimeTypes.Folder, StringComparison.OrdinalIgnoreCase) ||
            (IsShortcut && string.Equals(ShortcutTargetMimeType, DriveMimeTypes.Folder, StringComparison.OrdinalIgnoreCase));

        public bool IsShortcut =>
            string.Equals(MimeType, DriveMimeTypes.Shortcut, StringComparison.OrdinalIgnoreCase);

        public string EffectiveFileId =>
            IsShortcut && !string.IsNullOrEmpty(ShortcutTargetId) ? ShortcutTargetId : FileId;
    }

    [DataContract]
    public sealed class DriveDuplicateWarning
    {
        [DataMember(Name = "virtualPath")]
        public string VirtualPath { get; set; } = string.Empty;

        [DataMember(Name = "selectedFileId")]
        public string SelectedFileId { get; set; } = string.Empty;

        [DataMember(Name = "shadowedFileId")]
        public string ShadowedFileId { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class DriveIndexData
    {
        [DataMember(Name = "rootFolderId")]
        public string RootFolderId { get; set; } = string.Empty;

        [DataMember(Name = "startPageToken")]
        public string StartPageToken { get; set; } = string.Empty;

        [DataMember(Name = "lastSyncedUtc")]
        public string LastSyncedUtc { get; set; } = string.Empty;

        [DataMember(Name = "entries")]
        public List<DriveIndexEntry> Entries { get; set; } = new List<DriveIndexEntry>();

        [DataMember(Name = "duplicateWarnings")]
        public List<DriveDuplicateWarning> DuplicateWarnings { get; set; } = new List<DriveDuplicateWarning>();
    }

    /// <summary>
    /// Fast in-memory case-insensitive virtual filesystem index over Google Drive metadata.
    /// Resolves Drive duplicate names (newest modifiedTime wins) and Drive shortcuts with cycle detection.
    /// </summary>
    public sealed class DriveIndex
    {
        private readonly DriveIndexData _data;
        private Dictionary<string, DriveIndexEntry> _byPath;
        private Dictionary<string, DriveIndexEntry> _byPathNfc;
        private Dictionary<string, DriveIndexEntry> _byId;
        private Dictionary<string, List<DriveIndexEntry>> _childrenByFolder;
        private Dictionary<string, List<string>> _subfoldersByFolder;
        private int _fileCount;

        public DriveIndex(DriveIndexData data)
        {
            _data = data ?? new DriveIndexData();
            if (_data.Entries == null) _data.Entries = new List<DriveIndexEntry>();
            if (_data.DuplicateWarnings == null) _data.DuplicateWarnings = new List<DriveDuplicateWarning>();
            RebuildLookup();
        }

        public DriveIndexData Data => _data;
        public string RootFolderId => _data.RootFolderId;
        public string StartPageToken => _data.StartPageToken;
        public string LastSyncedUtc => _data.LastSyncedUtc;
        public int FileCount => _fileCount;
        public IReadOnlyList<DriveDuplicateWarning> DuplicateWarnings => _data.DuplicateWarnings;

        public IEnumerable<DriveIndexEntry> AllFiles =>
            _byPath.Values.Where(e => !e.IsFolder);

        public IEnumerable<DriveIndexEntry> AllEntries => _byPath.Values;

        public void RebuildLookup()
        {
            int count = _data.Entries.Count;
            int folderCap = Math.Max(16, count / 16);
            _byPath = new Dictionary<string, DriveIndexEntry>(count, StringComparer.OrdinalIgnoreCase);
            _byPathNfc = new Dictionary<string, DriveIndexEntry>(StringComparer.OrdinalIgnoreCase);
            _byId = new Dictionary<string, DriveIndexEntry>(count, StringComparer.OrdinalIgnoreCase);
            _childrenByFolder = new Dictionary<string, List<DriveIndexEntry>>(folderCap, StringComparer.OrdinalIgnoreCase);
            _subfoldersByFolder = new Dictionary<string, List<string>>(folderCap, StringComparer.OrdinalIgnoreCase);
            _data.DuplicateWarnings.Clear();
            _fileCount = 0;

            for (int i = 0; i < count; i++)
            {
                DriveIndexEntry entry = _data.Entries[i];
                if (entry == null || string.IsNullOrEmpty(entry.FileId))
                {
                    continue;
                }
                _byId[entry.FileId] = entry;

                string normalized = BvePathNormalizer.NormalizeRelativePath(entry.VirtualPath);
                if (string.IsNullOrEmpty(normalized))
                {
                    continue;
                }
                entry.VirtualPath = normalized;

                DriveIndexEntry winner = entry;
                DriveIndexEntry existing;
                if (_byPath.TryGetValue(normalized, out existing))
                {
                    if (CompareModifiedTime(entry.ModifiedTimeUtc, existing.ModifiedTimeUtc) >= 0)
                    {
                        _data.DuplicateWarnings.Add(new DriveDuplicateWarning
                        {
                            VirtualPath = normalized,
                            SelectedFileId = entry.FileId,
                            ShadowedFileId = existing.FileId
                        });
                        _byPath[normalized] = entry;
                    }
                    else
                    {
                        _data.DuplicateWarnings.Add(new DriveDuplicateWarning
                        {
                            VirtualPath = normalized,
                            SelectedFileId = existing.FileId,
                            ShadowedFileId = entry.FileId
                        });
                        winner = existing;
                    }
                }
                else
                {
                    _byPath[normalized] = entry;
                }

                // Keep a lightweight NFC fallback map only for entries whose Drive path uses NFD (e.g. macOS uploads).
                if (!normalized.IsNormalized(NormalizationForm.FormC))
                {
                    string nfc = normalized.Normalize(NormalizationForm.FormC);
                    DriveIndexEntry existingNfc;
                    if (!_byPathNfc.TryGetValue(nfc, out existingNfc) ||
                        CompareModifiedTime(winner.ModifiedTimeUtc, existingNfc.ModifiedTimeUtc) >= 0)
                    {
                        _byPathNfc[nfc] = winner;
                    }
                }
            }

            foreach (DriveIndexEntry entry in _byPath.Values)
            {
                if (!entry.IsFolder)
                {
                    _fileCount++;
                }

                string parentDir = BvePathNormalizer.GetDirectoryName(entry.VirtualPath);
                List<DriveIndexEntry> list;
                if (!_childrenByFolder.TryGetValue(parentDir, out list))
                {
                    list = new List<DriveIndexEntry>();
                    _childrenByFolder[parentDir] = list;
                }
                list.Add(entry);
            }

            // Build subfolder tree from all populated directory keys so recursive BFS works
            // even when explicit folder entries are absent (e.g. synthetic test indexes).
            var registeredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            registeredDirs.Add(string.Empty);
            foreach (string dir in _childrenByFolder.Keys)
            {
                string current = dir;
                while (!string.IsNullOrEmpty(current) && registeredDirs.Add(current))
                {
                    string parent = BvePathNormalizer.GetDirectoryName(current);
                    List<string> subs;
                    if (!_subfoldersByFolder.TryGetValue(parent, out subs))
                    {
                        subs = new List<string>();
                        _subfoldersByFolder[parent] = subs;
                    }
                    subs.Add(current);
                    current = parent;
                }
            }
        }

        public bool TryGetByPath(string virtualPath, out DriveIndexEntry entry)
        {
            entry = null;
            string normalized = BvePathNormalizer.NormalizeRelativePath(virtualPath);
            if (string.IsNullOrEmpty(normalized))
            {
                return false;
            }
            if (_byPath.TryGetValue(normalized, out entry))
            {
                return true;
            }

            string nfc = normalized.IsNormalized(NormalizationForm.FormC)
                ? normalized
                : normalized.Normalize(NormalizationForm.FormC);
            if (!string.Equals(nfc, normalized, StringComparison.Ordinal) && _byPath.TryGetValue(nfc, out entry))
            {
                return true;
            }
            if (_byPathNfc.Count > 0 && _byPathNfc.TryGetValue(nfc, out entry))
            {
                return true;
            }
            return false;
        }

        public bool TryGetById(string fileId, out DriveIndexEntry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(fileId))
            {
                return false;
            }
            return _byId.TryGetValue(fileId, out entry);
        }

        /// <summary>
        /// Follows shortcut chains with cycle protection.
        /// Returns the target entry if known in the index, otherwise the entry itself (with EffectiveFileId still usable).
        /// </summary>
        public DriveIndexEntry ResolveShortcut(DriveIndexEntry entry)
        {
            if (entry == null)
            {
                return null;
            }
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DriveIndexEntry current = entry;
            while (current.IsShortcut && !string.IsNullOrEmpty(current.ShortcutTargetId))
            {
                if (!visited.Add(current.FileId))
                {
                    // Cycle detected.
                    return null;
                }
                DriveIndexEntry target;
                if (_byId.TryGetValue(current.ShortcutTargetId, out target))
                {
                    current = target;
                }
                else
                {
                    // Target lives outside indexed subtree; caller can still fetch by EffectiveFileId.
                    return current;
                }
            }
            return current;
        }

        public bool FolderExists(string virtualFolderPath)
        {
            string normalized = (virtualFolderPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            if (normalized.Length == 0)
            {
                return _byPath.Count > 0;
            }
            DriveIndexEntry entry;
            if (_byPath.TryGetValue(normalized, out entry) && entry.IsFolder)
            {
                return true;
            }
            return _childrenByFolder.ContainsKey(normalized) || _subfoldersByFolder.ContainsKey(normalized);
        }

        public IList<DriveIndexEntry> GetDirectChildren(string virtualFolderPath)
        {
            string normalized = (virtualFolderPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            List<DriveIndexEntry> list;
            if (_childrenByFolder.TryGetValue(normalized, out list))
            {
                return list;
            }
            return new List<DriveIndexEntry>();
        }

        public IList<DriveIndexEntry> GetFilesUnderFolder(string virtualFolderPath, bool recursive = true)
        {
            string normalized = (virtualFolderPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            var result = new List<DriveIndexEntry>();

            if (!recursive)
            {
                foreach (DriveIndexEntry child in GetDirectChildren(normalized))
                {
                    if (!child.IsFolder)
                    {
                        result.Add(child);
                    }
                }
                return result;
            }

            if (string.IsNullOrEmpty(normalized))
            {
                foreach (DriveIndexEntry entry in _byPath.Values)
                {
                    if (!entry.IsFolder)
                    {
                        result.Add(entry);
                    }
                }
                return result;
            }

            var queue = new Queue<string>();
            queue.Enqueue(normalized);
            while (queue.Count > 0)
            {
                string dir = queue.Dequeue();
                List<DriveIndexEntry> children;
                if (_childrenByFolder.TryGetValue(dir, out children))
                {
                    for (int i = 0; i < children.Count; i++)
                    {
                        if (!children[i].IsFolder)
                        {
                            result.Add(children[i]);
                        }
                    }
                }

                List<string> subs;
                if (_subfoldersByFolder.TryGetValue(dir, out subs))
                {
                    for (int i = 0; i < subs.Count; i++)
                    {
                        queue.Enqueue(subs[i]);
                    }
                }
            }
            return result;
        }

        private static readonly string[] KnownNonScenarioPrefixes =
        {
            "vehicle", "panel", "parameters", "parameter", "notch", "map", "mapd", "train",
            "sound", "sounds", "sounds3d", "sound3d",
            "structure", "structures", "station", "stations",
            "signal", "signals", "beacon", "beacons",
            "readme", "read_me", "license", "changelog", "history", "manual",
            "detailmodules", "atsmotorconfig", "performance", "perf",
            "credit", "credits", "copyright", "eula", "howto", "how_to",
            "update", "memo",
            "はじめに", "初め", "必読", "説明", "取扱", "導入", "注意",
            "更新履歴", "利用規約", "ライセンス", "マニュアル", "クレジット",
            "覚書", "メモ", "編成表"
        };

        private static readonly string[] KnownNonScenarioSubstrings =
        {
            "readme", "read_me", "license", "changelog", "はじめに", "必読"
        };

        private static readonly HashSet<string> KnownAssetFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ats", "ats32", "ats64", "plugin", "plugins", "bveexplugins", "atsexplugins",
            "mapplugin", "mapplugins", "vehicleplugin", "vehicleplugins", "detailmanager",
            "sounds", "sound", "sounds3d", "sound3d", "audio", "voice", "bgm", "se",
            "announcement", "announcements",
            "structures", "structure", "textures", "texture", "models", "model",
            "panel", "panels", "cab", "cabs", "images", "image", "img",
            "bveex.richload", "richload",
            "notch", "parameters", "parameter", "performance", "motor", "brake",
            "manual", "manuals", "doc", "docs", "document", "documents",
            "readme", "license", "licenses", "info", "help", "update", "updater",
            "maps", "include", "includes", "submap", "common", "shared",
            "config", "cfg", "settings", "log", "logs", "backup", "old",
            "source", "src", "tool", "tools", "script", "scripts",
            "font", "fonts", "shader", "shaders", "lib", "libs",
            "timetable", "diagram",
            "説明書", "資料", "マニュアル", "ドキュメント", "旧版", "バックアップ", "素材", "音声", "画像"
        };

        public IList<DriveIndexEntry> FindScenarioCandidates(bool filterKnownNonScenarios = false)
        {
            return _byPath.Values
                .Where(e => !e.IsFolder &&
                            string.Equals(BvePathNormalizer.GetExtension(e.VirtualPath), ".txt", StringComparison.OrdinalIgnoreCase) &&
                            (!filterKnownNonScenarios || IsLikelyScenarioCandidate(e.VirtualPath)))
                .OrderBy(e => e.VirtualPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IList<DriveIndexEntry> FindDirectScenarioCandidates(string folderVirtualPath = "", bool filterKnownNonScenarios = true)
        {
            string normalized = (folderVirtualPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            List<DriveIndexEntry> children;
            if (!_childrenByFolder.TryGetValue(normalized, out children))
            {
                return new List<DriveIndexEntry>();
            }

            return children
                .Where(e => !e.IsFolder &&
                            string.Equals(BvePathNormalizer.GetExtension(e.VirtualPath), ".txt", StringComparison.OrdinalIgnoreCase) &&
                            (!filterKnownNonScenarios || IsLikelyScenarioCandidate(e.VirtualPath)))
                .OrderBy(e => e.VirtualPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static bool IsLikelyScenarioCandidate(string virtualPath)
        {
            string fileName = BvePathNormalizer.GetFileName(virtualPath);
            string baseName = BvePathNormalizer.GetFileNameWithoutExtension(fileName);
            if (HasNonScenarioPrefix(baseName) || HasNonScenarioSubstring(baseName))
            {
                return false;
            }

            string dir = BvePathNormalizer.GetDirectoryName(virtualPath);
            if (!string.IsNullOrEmpty(dir))
            {
                int start = 0;
                while (start < dir.Length)
                {
                    int slash = dir.IndexOf('\\', start);
                    string seg = slash < 0 ? dir.Substring(start) : dir.Substring(start, slash - start);
                    if (KnownAssetFolderNames.Contains(seg))
                    {
                        return false;
                    }
                    if (slash < 0) break;
                    start = slash + 1;
                }
            }
            return true;
        }

        private static bool HasNonScenarioSubstring(string baseName)
        {
            if (string.IsNullOrEmpty(baseName))
            {
                return true;
            }
            for (int i = 0; i < KnownNonScenarioSubstrings.Length; i++)
            {
                if (baseName.IndexOf(KnownNonScenarioSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasNonScenarioPrefix(string baseName)
        {
            if (string.IsNullOrEmpty(baseName))
            {
                return true;
            }
            for (int i = 0; i < KnownNonScenarioPrefixes.Length; i++)
            {
                string prefix = KnownNonScenarioPrefixes[i];
                if (!baseName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (baseName.Length == prefix.Length)
                {
                    return true;
                }
                // For non-ASCII Japanese prefixes (e.g. "はじめに", "更新履歴"), prefix match is sufficient.
                if (prefix[0] > 127)
                {
                    return true;
                }
                // For ASCII prefixes (e.g. "vehicle", "panel", "map"), require boundary or digit
                // so names like "Maple.txt" or "Special.txt" are kept while "vehicle_a_4.txt",
                // "panel5000_122H.txt", "parameters5000_8.txt", "notch5000.txt" are excluded.
                char next = baseName[prefix.Length];
                if (char.IsDigit(next) || !char.IsLetter(next))
                {
                    return true;
                }
            }
            return false;
        }

        public static int CompareModifiedTime(string leftIso, string rightIso)
        {
            DateTimeOffset leftDt;
            DateTimeOffset rightDt;
            bool hasLeft = DateTimeOffset.TryParse(leftIso ?? string.Empty, out leftDt);
            bool hasRight = DateTimeOffset.TryParse(rightIso ?? string.Empty, out rightDt);
            if (hasLeft && hasRight) return leftDt.CompareTo(rightDt);
            if (hasLeft) return 1;
            if (hasRight) return -1;
            return string.Compare(leftIso, rightIso, StringComparison.Ordinal);
        }
    }
}
