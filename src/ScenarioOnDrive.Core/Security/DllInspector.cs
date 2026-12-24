using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Paths;

namespace ScenarioOnDrive.Core.Security
{
    public enum BinaryTrustStatus
    {
        Trusted = 0,
        New = 1,
        Modified = 2
    }

    public sealed class ExecutableFinding
    {
        public string VirtualPath { get; set; } = string.Empty;
        public string FileId { get; set; } = string.Empty;
        public long Size { get; set; }
        public string Md5Checksum { get; set; } = string.Empty;
        public BinaryTrustStatus Status { get; set; }
        public string PreviousHash { get; set; } = string.Empty;
    }

    public static class DllInspector
    {
        private static readonly HashSet<string> ExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".dll", ".exe", ".ocx", ".bat", ".cmd", ".ps1", ".vbs", ".scr", ".com"
        };

        public static bool IsExecutableExtension(string virtualPath)
        {
            return ExecutableExtensions.Contains(BvePathNormalizer.GetExtension(virtualPath));
        }

        public static IList<ExecutableFinding> InspectEntries(IEnumerable<DriveIndexEntry> plannedFiles, TrustStore trustStore)
        {
            var findings = new List<ExecutableFinding>();
            foreach (DriveIndexEntry entry in plannedFiles)
            {
                if (entry == null || entry.IsFolder || !IsExecutableExtension(entry.VirtualPath))
                {
                    continue;
                }

                string hash = (entry.Md5Checksum ?? string.Empty).ToLowerInvariant();
                TrustedBinaryRecord record = trustStore?.FindByPath(entry.VirtualPath);

                BinaryTrustStatus status;
                string prevHash = string.Empty;
                if (record == null)
                {
                    status = BinaryTrustStatus.New;
                }
                else if (string.IsNullOrEmpty(hash) ||
                         !string.Equals(record.HashValue, hash, StringComparison.OrdinalIgnoreCase) ||
                         record.Size != entry.Size)
                {
                    // Unknown hash or changed hash/size must always force a re-warning.
                    status = BinaryTrustStatus.Modified;
                    prevHash = record.HashValue;
                }
                else
                {
                    status = BinaryTrustStatus.Trusted;
                }

                findings.Add(new ExecutableFinding
                {
                    VirtualPath = entry.VirtualPath,
                    FileId = entry.EffectiveFileId,
                    Size = entry.Size,
                    Md5Checksum = hash,
                    Status = status,
                    PreviousHash = prevHash
                });
            }
            return findings;
        }

        public static string ComputeFileSha256Hex(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                byte[] digest = sha.ComputeHash(stream);
                return ToLowerHex(digest);
            }
        }

        public static string ComputeFileMd5Hex(string filePath)
        {
            using (var md5 = MD5.Create())
            using (var stream = File.OpenRead(filePath))
            {
                byte[] digest = md5.ComputeHash(stream);
                return ToLowerHex(digest);
            }
        }

        private static string ToLowerHex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = hex[bytes[i] >> 4];
                chars[i * 2 + 1] = hex[bytes[i] & 0x0F];
            }
            return new string(chars);
        }
    }
}
