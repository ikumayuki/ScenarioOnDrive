using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Parser;

namespace ScenarioOnDrive.Core.Storage
{
    [DataContract]
    public sealed class ScenarioHeaderCacheEntry
    {
        [DataMember(Name = "fileId")]
        public string FileId { get; set; } = string.Empty;

        [DataMember(Name = "modifiedTimeUtc")]
        public string ModifiedTimeUtc { get; set; } = string.Empty;

        [DataMember(Name = "md5Checksum")]
        public string Md5Checksum { get; set; } = string.Empty;

        [DataMember(Name = "size")]
        public long Size { get; set; }

        [DataMember(Name = "isScenario")]
        public bool IsScenario { get; set; }

        [DataMember(Name = "title")]
        public string Title { get; set; } = string.Empty;

        [DataMember(Name = "routeTitle")]
        public string RouteTitle { get; set; } = string.Empty;

        [DataMember(Name = "vehicleTitle")]
        public string VehicleTitle { get; set; } = string.Empty;

        [DataMember(Name = "author")]
        public string Author { get; set; } = string.Empty;

        [DataMember(Name = "comment")]
        public string Comment { get; set; } = string.Empty;

        [DataMember(Name = "imagePath")]
        public string ImagePath { get; set; } = string.Empty;

        [DataMember(Name = "schemaVersion")]
        public int SchemaVersion { get; set; }
    }

    [DataContract]
    public sealed class ScenarioHeaderCacheDatabase
    {
        [DataMember(Name = "entries")]
        public List<ScenarioHeaderCacheEntry> Entries { get; set; } = new List<ScenarioHeaderCacheEntry>();
    }

    /// <summary>
    /// Persists BveTs Scenario header verification results keyed by Drive file fingerprint
    /// so non-scenario .txt files are eliminated without re-downloading headers.
    /// </summary>
    public sealed class ScenarioHeaderStore
    {
        public const int CurrentSchemaVersion = 2;

        private readonly string _filePath;
        private readonly object _sync = new object();
        private readonly Dictionary<string, ScenarioHeaderCacheEntry> _byFileId =
            new Dictionary<string, ScenarioHeaderCacheEntry>(StringComparer.OrdinalIgnoreCase);

        public ScenarioHeaderStore(string filePath)
        {
            _filePath = filePath;
            ScenarioHeaderCacheDatabase db = JsonFileStore.LoadOrDefault(filePath, () => new ScenarioHeaderCacheDatabase());
            if (db.Entries != null)
            {
                for (int i = 0; i < db.Entries.Count; i++)
                {
                    ScenarioHeaderCacheEntry entry = db.Entries[i];
                    if (entry != null && !string.IsNullOrEmpty(entry.FileId))
                    {
                        _byFileId[entry.FileId] = entry;
                    }
                }
            }
        }

        public static bool HasFullMetadata(ScenarioHeaderCacheEntry entry)
        {
            return entry != null && entry.SchemaVersion >= CurrentSchemaVersion;
        }

        public bool TryGetValid(DriveIndexEntry indexEntry, out ScenarioHeaderCacheEntry cached)
        {
            cached = null;
            if (indexEntry == null || string.IsNullOrEmpty(indexEntry.EffectiveFileId))
            {
                return false;
            }

            lock (_sync)
            {
                ScenarioHeaderCacheEntry existing;
                if (!_byFileId.TryGetValue(indexEntry.EffectiveFileId, out existing))
                {
                    return false;
                }
                if (!MatchesFingerprint(existing, indexEntry))
                {
                    return false;
                }
                cached = existing;
                return true;
            }
        }

        public bool TryGetValidFull(DriveIndexEntry indexEntry, out ScenarioHeaderCacheEntry cached)
        {
            if (TryGetValid(indexEntry, out cached) && HasFullMetadata(cached))
            {
                return true;
            }
            cached = null;
            return false;
        }

        public void Upsert(DriveIndexEntry indexEntry, ScenarioHeaderInfo info)
        {
            if (indexEntry == null || string.IsNullOrEmpty(indexEntry.EffectiveFileId) || info == null)
            {
                return;
            }

            lock (_sync)
            {
                _byFileId[indexEntry.EffectiveFileId] = new ScenarioHeaderCacheEntry
                {
                    FileId = indexEntry.EffectiveFileId,
                    ModifiedTimeUtc = indexEntry.ModifiedTimeUtc ?? string.Empty,
                    Md5Checksum = indexEntry.Md5Checksum ?? string.Empty,
                    Size = indexEntry.Size,
                    IsScenario = info.IsScenario,
                    Title = info.Title ?? string.Empty,
                    RouteTitle = info.RouteTitle ?? string.Empty,
                    VehicleTitle = info.VehicleTitle ?? string.Empty,
                    Author = info.Author ?? string.Empty,
                    Comment = info.Comment ?? string.Empty,
                    ImagePath = info.ImagePath ?? string.Empty,
                    SchemaVersion = CurrentSchemaVersion
                };
            }
        }

        public List<DriveIndexEntry> GetVerifiedScenarios(DriveIndex index)
        {
            var result = new List<DriveIndexEntry>();
            if (index == null)
            {
                return result;
            }

            lock (_sync)
            {
                foreach (DriveIndexEntry entry in index.AllFiles)
                {
                    ScenarioHeaderCacheEntry cached;
                    if (_byFileId.TryGetValue(entry.EffectiveFileId, out cached) &&
                        cached.IsScenario &&
                        MatchesFingerprint(cached, entry))
                    {
                        result.Add(entry);
                    }
                }
            }
            result.Sort((a, b) => string.Compare(a.VirtualPath, b.VirtualPath, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        public int CountVerifiedScenarios(DriveIndex index)
        {
            if (index == null)
            {
                return 0;
            }

            int count = 0;
            lock (_sync)
            {
                foreach (DriveIndexEntry entry in index.AllFiles)
                {
                    ScenarioHeaderCacheEntry cached;
                    if (_byFileId.TryGetValue(entry.EffectiveFileId, out cached) &&
                        cached.IsScenario &&
                        MatchesFingerprint(cached, entry))
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        public void Save()
        {
            ScenarioHeaderCacheDatabase db;
            lock (_sync)
            {
                db = new ScenarioHeaderCacheDatabase
                {
                    Entries = new List<ScenarioHeaderCacheEntry>(_byFileId.Values)
                };
            }
            JsonFileStore.SaveAtomic(_filePath, db);
        }

        private static bool MatchesFingerprint(ScenarioHeaderCacheEntry cached, DriveIndexEntry indexEntry)
        {
            return cached.Size == indexEntry.Size &&
                   string.Equals(cached.ModifiedTimeUtc ?? string.Empty, indexEntry.ModifiedTimeUtc ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(cached.Md5Checksum ?? string.Empty, indexEntry.Md5Checksum ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }
}
