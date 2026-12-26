using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Index
{
    public sealed class DriveIndexStore
    {
        private static readonly byte[] MagicBytes = { (byte)'S', (byte)'O', (byte)'D', (byte)'I' };
        private const int FormatVersion = 1;
        private const int IoBufferBytes = 1024 * 1024;

        private const byte FlagHasName = 1 << 0;
        private const byte FlagHasParentId = 1 << 1;
        private const byte FlagHasModifiedTime = 1 << 2;
        private const byte FlagHasMd5 = 1 << 3;
        private const byte FlagHasShortcutTargetId = 1 << 4;
        private const byte FlagHasShortcutTargetMime = 1 << 5;
        private const byte FlagHasResourceKey = 1 << 6;

        private readonly string _binaryFilePath;
        private readonly string _jsonFilePath;
        private readonly ILogger _logger;

        public DriveIndexStore(string jsonFilePath)
        {
            _jsonFilePath = jsonFilePath;
            _binaryFilePath = null;
            _logger = NullLogger.Instance;
        }

        public DriveIndexStore(string binaryFilePath, string legacyJsonFilePath, ILogger logger = null)
        {
            _binaryFilePath = binaryFilePath;
            _jsonFilePath = legacyJsonFilePath;
            _logger = logger ?? NullLogger.Instance;
        }

        public DriveIndex Load()
        {
            if (!string.IsNullOrEmpty(_binaryFilePath) && File.Exists(_binaryFilePath))
            {
                try
                {
                    DriveIndexData binData = LoadBinary(_binaryFilePath);
                    return new DriveIndex(binData);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Failed to load binary index '" + _binaryFilePath + "', falling back to JSON/empty: " + ex.Message);
                }
            }

            if (!string.IsNullOrEmpty(_jsonFilePath) && File.Exists(_jsonFilePath))
            {
                DriveIndexData jsonData = JsonFileStore.LoadOrDefault(_jsonFilePath, () => new DriveIndexData());
                return new DriveIndex(jsonData);
            }

            return new DriveIndex(new DriveIndexData());
        }

        public void Save(DriveIndex index)
        {
            if (!string.IsNullOrEmpty(_binaryFilePath))
            {
                SaveBinaryAtomic(_binaryFilePath, index.Data);
                return;
            }
            JsonFileStore.SaveAtomic(_jsonFilePath, index.Data);
        }

        private static DriveIndexData LoadBinary(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, IoBufferBytes))
            using (var bs = new BufferedStream(fs, IoBufferBytes))
            using (var reader = new BinaryReader(bs, Encoding.UTF8, leaveOpen: false))
            {
                byte[] magic = reader.ReadBytes(4);
                if (magic.Length != 4 ||
                    magic[0] != MagicBytes[0] || magic[1] != MagicBytes[1] ||
                    magic[2] != MagicBytes[2] || magic[3] != MagicBytes[3])
                {
                    throw new InvalidDataException("Invalid Drive index binary magic header.");
                }

                int version = reader.ReadInt32();
                if (version != FormatVersion)
                {
                    throw new InvalidDataException("Unsupported Drive index binary version: " + version);
                }

                var data = new DriveIndexData
                {
                    RootFolderId = reader.ReadString(),
                    StartPageToken = reader.ReadString(),
                    LastSyncedUtc = reader.ReadString()
                };

                int mimeCount = reader.ReadInt32();
                if (mimeCount < 0)
                {
                    throw new InvalidDataException("Invalid MIME table count.");
                }
                string[] mimeTable = new string[mimeCount];
                for (int i = 0; i < mimeCount; i++)
                {
                    mimeTable[i] = reader.ReadString();
                }

                int entryCount = reader.ReadInt32();
                if (entryCount < 0)
                {
                    throw new InvalidDataException("Invalid entry count.");
                }
                data.Entries = new List<DriveIndexEntry>(entryCount);
                for (int i = 0; i < entryCount; i++)
                {
                    byte flags = reader.ReadByte();
                    var entry = new DriveIndexEntry
                    {
                        FileId = reader.ReadString(),
                        VirtualPath = reader.ReadString(),
                        Size = reader.ReadInt64()
                    };

                    int mimeIdx = reader.ReadInt32();
                    if (mimeIdx >= 0 && mimeIdx < mimeCount)
                    {
                        entry.MimeType = mimeTable[mimeIdx];
                    }

                    if ((flags & FlagHasName) != 0) entry.Name = reader.ReadString();
                    if ((flags & FlagHasParentId) != 0) entry.ParentId = reader.ReadString();
                    if ((flags & FlagHasModifiedTime) != 0) entry.ModifiedTimeUtc = reader.ReadString();
                    if ((flags & FlagHasMd5) != 0) entry.Md5Checksum = reader.ReadString();
                    if ((flags & FlagHasShortcutTargetId) != 0) entry.ShortcutTargetId = reader.ReadString();
                    if ((flags & FlagHasShortcutTargetMime) != 0)
                    {
                        int targetMimeIdx = reader.ReadInt32();
                        if (targetMimeIdx >= 0 && targetMimeIdx < mimeCount)
                        {
                            entry.ShortcutTargetMimeType = mimeTable[targetMimeIdx];
                        }
                    }
                    if ((flags & FlagHasResourceKey) != 0) entry.ResourceKey = reader.ReadString();

                    data.Entries.Add(entry);
                }

                int warningCount = reader.ReadInt32();
                if (warningCount < 0)
                {
                    throw new InvalidDataException("Invalid duplicate warning count.");
                }
                data.DuplicateWarnings = new List<DriveDuplicateWarning>(warningCount);
                for (int i = 0; i < warningCount; i++)
                {
                    data.DuplicateWarnings.Add(new DriveDuplicateWarning
                    {
                        VirtualPath = reader.ReadString(),
                        SelectedFileId = reader.ReadString(),
                        ShadowedFileId = reader.ReadString()
                    });
                }

                return data;
            }
        }

        private static void SaveBinaryAtomic(string filePath, DriveIndexData data)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = filePath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                var mimeMap = new Dictionary<string, int>(StringComparer.Ordinal);
                var mimeList = new List<string>();
                List<DriveIndexEntry> entries = data.Entries ?? new List<DriveIndexEntry>();

                for (int i = 0; i < entries.Count; i++)
                {
                    DriveIndexEntry e = entries[i];
                    if (e == null) continue;
                    RegisterMime(e.MimeType, mimeMap, mimeList);
                    RegisterMime(e.ShortcutTargetMimeType, mimeMap, mimeList);
                }

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, IoBufferBytes))
                using (var bs = new BufferedStream(fs, IoBufferBytes))
                using (var writer = new BinaryWriter(bs, new UTF8Encoding(false), leaveOpen: false))
                {
                    writer.Write(MagicBytes);
                    writer.Write(FormatVersion);
                    writer.Write(data.RootFolderId ?? string.Empty);
                    writer.Write(data.StartPageToken ?? string.Empty);
                    writer.Write(data.LastSyncedUtc ?? string.Empty);

                    writer.Write(mimeList.Count);
                    for (int i = 0; i < mimeList.Count; i++)
                    {
                        writer.Write(mimeList[i]);
                    }

                    int validCount = 0;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i] != null) validCount++;
                    }
                    writer.Write(validCount);

                    for (int i = 0; i < entries.Count; i++)
                    {
                        DriveIndexEntry e = entries[i];
                        if (e == null) continue;

                        byte flags = 0;
                        if (!string.IsNullOrEmpty(e.Name)) flags |= FlagHasName;
                        if (!string.IsNullOrEmpty(e.ParentId)) flags |= FlagHasParentId;
                        if (!string.IsNullOrEmpty(e.ModifiedTimeUtc)) flags |= FlagHasModifiedTime;
                        if (!string.IsNullOrEmpty(e.Md5Checksum)) flags |= FlagHasMd5;
                        if (!string.IsNullOrEmpty(e.ShortcutTargetId)) flags |= FlagHasShortcutTargetId;
                        if (!string.IsNullOrEmpty(e.ShortcutTargetMimeType)) flags |= FlagHasShortcutTargetMime;
                        if (!string.IsNullOrEmpty(e.ResourceKey)) flags |= FlagHasResourceKey;

                        writer.Write(flags);
                        writer.Write(e.FileId ?? string.Empty);
                        writer.Write(e.VirtualPath ?? string.Empty);
                        writer.Write(e.Size);
                        writer.Write(LookupMime(e.MimeType, mimeMap));

                        if ((flags & FlagHasName) != 0) writer.Write(e.Name);
                        if ((flags & FlagHasParentId) != 0) writer.Write(e.ParentId);
                        if ((flags & FlagHasModifiedTime) != 0) writer.Write(e.ModifiedTimeUtc);
                        if ((flags & FlagHasMd5) != 0) writer.Write(e.Md5Checksum);
                        if ((flags & FlagHasShortcutTargetId) != 0) writer.Write(e.ShortcutTargetId);
                        if ((flags & FlagHasShortcutTargetMime) != 0) writer.Write(LookupMime(e.ShortcutTargetMimeType, mimeMap));
                        if ((flags & FlagHasResourceKey) != 0) writer.Write(e.ResourceKey);
                    }

                    List<DriveDuplicateWarning> warnings = data.DuplicateWarnings ?? new List<DriveDuplicateWarning>();
                    writer.Write(warnings.Count);
                    for (int i = 0; i < warnings.Count; i++)
                    {
                        DriveDuplicateWarning w = warnings[i];
                        writer.Write(w?.VirtualPath ?? string.Empty);
                        writer.Write(w?.SelectedFileId ?? string.Empty);
                        writer.Write(w?.ShadowedFileId ?? string.Empty);
                    }

                    writer.Flush();
                }

                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                File.Move(tempPath, filePath);
            }
            catch
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
                throw;
            }
        }

        private static void RegisterMime(string mime, Dictionary<string, int> map, List<string> list)
        {
            if (string.IsNullOrEmpty(mime) || map.ContainsKey(mime))
            {
                return;
            }
            map[mime] = list.Count;
            list.Add(mime);
        }

        private static int LookupMime(string mime, Dictionary<string, int> map)
        {
            if (string.IsNullOrEmpty(mime))
            {
                return -1;
            }
            int idx;
            return map.TryGetValue(mime, out idx) ? idx : -1;
        }
    }
}
