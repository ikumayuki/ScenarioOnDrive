using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Security
{
    [DataContract]
    public sealed class TrustedBinaryRecord
    {
        [DataMember(Name = "virtualPath")]
        public string VirtualPath { get; set; } = string.Empty;

        [DataMember(Name = "hashAlgorithm")]
        public string HashAlgorithm { get; set; } = "MD5";

        [DataMember(Name = "hashValue")]
        public string HashValue { get; set; } = string.Empty;

        [DataMember(Name = "size")]
        public long Size { get; set; }

        [DataMember(Name = "trustedUtc")]
        public string TrustedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("o");
    }

    [DataContract]
    public sealed class TrustDatabase
    {
        [DataMember(Name = "entries")]
        public List<TrustedBinaryRecord> Entries { get; set; } = new List<TrustedBinaryRecord>();
    }

    public sealed class TrustStore
    {
        private readonly string _filePath;
        private TrustDatabase _db;

        public TrustStore(string filePath)
        {
            _filePath = filePath;
            _db = JsonFileStore.LoadOrDefault(filePath, () => new TrustDatabase());
            if (_db.Entries == null)
            {
                _db.Entries = new List<TrustedBinaryRecord>();
            }
        }

        public IReadOnlyList<TrustedBinaryRecord> Entries => _db.Entries;

        public TrustedBinaryRecord FindByPath(string virtualPath)
        {
            string norm = (virtualPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            return _db.Entries.FirstOrDefault(e =>
                string.Equals(e.VirtualPath, norm, StringComparison.OrdinalIgnoreCase));
        }

        public void Trust(string virtualPath, string hashAlgorithm, string hashValue, long size)
        {
            string norm = (virtualPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            TrustedBinaryRecord existing = FindByPath(norm);
            if (existing == null)
            {
                existing = new TrustedBinaryRecord { VirtualPath = norm };
                _db.Entries.Add(existing);
            }

            existing.HashAlgorithm = hashAlgorithm ?? "MD5";
            existing.HashValue = (hashValue ?? string.Empty).ToLowerInvariant();
            existing.Size = size;
            existing.TrustedUtc = DateTimeOffset.UtcNow.ToString("o");

            JsonFileStore.SaveAtomic(_filePath, _db);
        }

        public bool Remove(string virtualPath)
        {
            string norm = (virtualPath ?? string.Empty).Replace('/', '\\').Trim('\\');
            int removed = _db.Entries.RemoveAll(e =>
                string.Equals(e.VirtualPath, norm, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                JsonFileStore.SaveAtomic(_filePath, _db);
                return true;
            }
            return false;
        }
    }
}
