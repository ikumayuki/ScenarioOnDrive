using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace ScenarioOnDrive.Core.Storage
{
    [DataContract]
    public sealed class PlayHistoryFileFingerprint
    {
        [DataMember(Name = "virtualPath")]
        public string VirtualPath { get; set; } = string.Empty;

        [DataMember(Name = "fileId")]
        public string FileId { get; set; } = string.Empty;

        [DataMember(Name = "md5Checksum")]
        public string Md5Checksum { get; set; } = string.Empty;

        [DataMember(Name = "modifiedTimeUtc")]
        public string ModifiedTimeUtc { get; set; } = string.Empty;

        [DataMember(Name = "size")]
        public long Size { get; set; }
    }

    [DataContract]
    public sealed class ScenarioPlayHistoryEntry
    {
        [DataMember(Name = "scenarioDriveFileId")]
        public string ScenarioDriveFileId { get; set; } = string.Empty;

        [DataMember(Name = "scenarioVirtualPath")]
        public string ScenarioVirtualPath { get; set; } = string.Empty;

        [DataMember(Name = "lastPlayedUtc")]
        public string LastPlayedUtc { get; set; } = string.Empty;

        [DataMember(Name = "files")]
        public List<PlayHistoryFileFingerprint> Files { get; set; } = new List<PlayHistoryFileFingerprint>();
    }

    [DataContract]
    public sealed class PlayHistoryDatabase
    {
        [DataMember(Name = "entries")]
        public List<ScenarioPlayHistoryEntry> Entries { get; set; } = new List<ScenarioPlayHistoryEntry>();
    }

    public sealed class PlayHistoryStore
    {
        private readonly string _filePath;
        private PlayHistoryDatabase _db;

        public PlayHistoryStore(string filePath)
        {
            _filePath = filePath;
            _db = JsonFileStore.LoadOrDefault(filePath, () => new PlayHistoryDatabase());
            if (_db.Entries == null)
            {
                _db.Entries = new List<ScenarioPlayHistoryEntry>();
            }
        }

        public IReadOnlyList<ScenarioPlayHistoryEntry> Entries => _db.Entries;

        public ScenarioPlayHistoryEntry Find(string scenarioVirtualPath)
        {
            return _db.Entries.FirstOrDefault(e =>
                string.Equals(e.ScenarioVirtualPath, scenarioVirtualPath, StringComparison.OrdinalIgnoreCase));
        }

        public void RecordPlay(string scenarioFileId, string scenarioVirtualPath, IEnumerable<PlayHistoryFileFingerprint> files)
        {
            ScenarioPlayHistoryEntry entry = Find(scenarioVirtualPath);
            if (entry == null)
            {
                entry = new ScenarioPlayHistoryEntry();
                _db.Entries.Add(entry);
            }

            entry.ScenarioDriveFileId = scenarioFileId ?? string.Empty;
            entry.ScenarioVirtualPath = scenarioVirtualPath ?? string.Empty;
            entry.LastPlayedUtc = DateTimeOffset.UtcNow.ToString("o");
            entry.Files = (files ?? Enumerable.Empty<PlayHistoryFileFingerprint>()).ToList();

            JsonFileStore.SaveAtomic(_filePath, _db);
        }
    }
}
