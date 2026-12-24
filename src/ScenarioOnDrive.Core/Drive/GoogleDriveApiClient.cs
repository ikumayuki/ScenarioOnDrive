using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Logging;
using ScenarioOnDrive.Core.Parser;
using ScenarioOnDrive.Core.Paths;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Drive
{
    public interface IAccessTokenProvider
    {
        Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken);
    }

    public sealed class OAuthTokenProviderAdapter : IAccessTokenProvider
    {
        private readonly GoogleOAuthClient _client;
        public OAuthTokenProviderAdapter(GoogleOAuthClient client) { _client = client; }
        public Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken) =>
            _client.GetValidAccessTokenAsync(cancellationToken);
    }

    public sealed class IndexProgress
    {
        public int FoldersScanned { get; set; }
        public int ItemsIndexed { get; set; }
        public string CurrentFolderPath { get; set; } = string.Empty;
    }

    /// <summary>
    /// Lightweight Google Drive API v3 client using pure BCL HttpClient and DataContractJsonSerializer.
    /// Includes shared-drive flags, trashed=false filtering, pagination, shortcut tracking,
    /// incremental changes.list sync, bounded retry with exponential backoff + jitter,
    /// abuse-warning detection, quota detection, and atomic .part file downloads with MD5 verification.
    /// </summary>
    public sealed class GoogleDriveApiClient : IDriveContentReader
    {
        private const string BaseApiUrl = "https://www.googleapis.com/drive/v3";
        private const string ListFields = "nextPageToken,files(id,name,mimeType,parents,size,modifiedTime,md5Checksum,trashed,resourceKey,shortcutDetails(targetId,targetMimeType))";
        private const string SingleFileFields = "id,name,mimeType,parents,size,modifiedTime,md5Checksum,trashed,resourceKey,shortcutDetails(targetId,targetMimeType)";
        private const string ChangesFields = "nextPageToken,newStartPageToken,changes(fileId,removed,file(id,name,mimeType,parents,size,modifiedTime,md5Checksum,trashed,resourceKey,shortcutDetails(targetId,targetMimeType)))";

        private readonly HttpClient _http;
        private readonly IAccessTokenProvider _tokenProvider;
        private readonly ILogger _logger;
        private readonly int _maxRetries;
        private readonly TimeSpan _baseRetryDelay;
        private readonly Random _rng = new Random();

        public GoogleDriveApiClient(
            IAccessTokenProvider tokenProvider,
            HttpClient httpClient = null,
            ILogger logger = null,
            int maxRetries = 5,
            TimeSpan? baseRetryDelay = null)
        {
            _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
            _http = httpClient ?? new HttpClient();
            _logger = logger ?? NullLogger.Instance;
            _maxRetries = Math.Max(0, maxRetries);
            _baseRetryDelay = baseRetryDelay ?? TimeSpan.FromMilliseconds(400);
        }

        public async Task<DriveFileDto> GetFileMetadataAsync(
            string fileId,
            string resourceKey = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            string url = $"{BaseApiUrl}/files/{Uri.EscapeDataString(fileId)}?fields={Uri.EscapeDataString(SingleFileFields)}&supportsAllDrives=true";
            string json = await SendGetStringWithRetryAsync(url, BuildResourceKeyHeader(fileId, resourceKey), cancellationToken).ConfigureAwait(false);
            return JsonFileStore.Deserialize<DriveFileDto>(json);
        }

        public async Task<string> GetStartPageTokenAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            string url = $"{BaseApiUrl}/changes/startPageToken?supportsAllDrives=true";
            string json = await SendGetStringWithRetryAsync(url, null, cancellationToken).ConfigureAwait(false);
            DriveStartPageTokenResponse resp = JsonFileStore.Deserialize<DriveStartPageTokenResponse>(json);
            return resp?.StartPageToken ?? string.Empty;
        }

        public async Task<DriveIndex> BuildFullIndexAsync(
            string rootFolderId,
            IProgress<IndexProgress> progress = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(rootFolderId))
            {
                throw new ArgumentException("Root folder ID must not be empty.", nameof(rootFolderId));
            }

            string startPageToken = await GetStartPageTokenAsync(cancellationToken).ConfigureAwait(false);
            var entries = new List<DriveIndexEntry>();
            var queue = new Queue<Tuple<string, string, string>>(); // (folderId, virtualPath, resourceKey)
            var visitedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            queue.Enqueue(Tuple.Create(rootFolderId, string.Empty, (string)null));
            visitedFolders.Add(rootFolderId);

            int foldersScanned = 0;

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Tuple<string, string, string> current = queue.Dequeue();
                string folderId = current.Item1;
                string folderVirtualPath = current.Item2;
                foldersScanned++;

                progress?.Report(new IndexProgress
                {
                    FoldersScanned = foldersScanned,
                    ItemsIndexed = entries.Count,
                    CurrentFolderPath = folderVirtualPath
                });

                IList<DriveFileDto> children = await ListChildrenAsync(folderId, cancellationToken).ConfigureAwait(false);
                foreach (DriveFileDto dto in children)
                {
                    if (dto == null || dto.Trashed || string.IsNullOrEmpty(dto.Id))
                    {
                        continue;
                    }

                    string safeName = BvePathNormalizer.SanitizeSegmentForWindows(dto.Name);
                    string childPath = string.IsNullOrEmpty(folderVirtualPath)
                        ? safeName
                        : folderVirtualPath + "\\" + safeName;

                    DriveIndexEntry entry = ToIndexEntry(dto, folderId, childPath);
                    entries.Add(entry);

                    if (entry.IsFolder)
                    {
                        string nextFolderId = entry.EffectiveFileId;
                        if (visitedFolders.Add(nextFolderId))
                        {
                            queue.Enqueue(Tuple.Create(nextFolderId, childPath, entry.ResourceKey));
                        }
                        else
                        {
                            _logger.Warn("Skipping circular folder/shortcut reference: " + childPath);
                        }
                    }
                }
            }

            var data = new DriveIndexData
            {
                RootFolderId = rootFolderId,
                StartPageToken = startPageToken,
                LastSyncedUtc = DateTimeOffset.UtcNow.ToString("o"),
                Entries = entries
            };
            return new DriveIndex(data);
        }

        public async Task<DriveIndex> UpdateIndexIncrementalAsync(
            DriveIndex existingIndex,
            IProgress<IndexProgress> progress = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (existingIndex == null ||
                string.IsNullOrWhiteSpace(existingIndex.RootFolderId) ||
                string.IsNullOrWhiteSpace(existingIndex.StartPageToken))
            {
                return await BuildFullIndexAsync(existingIndex?.RootFolderId ?? string.Empty, progress, cancellationToken).ConfigureAwait(false);
            }

            string pageToken = existingIndex.StartPageToken;
            string newStartPageToken = pageToken;
            var changes = new List<DriveChangeDto>();

            try
            {
                while (!string.IsNullOrEmpty(pageToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string url = $"{BaseApiUrl}/changes?pageToken={Uri.EscapeDataString(pageToken)}&pageSize=1000&fields={Uri.EscapeDataString(ChangesFields)}&supportsAllDrives=true&includeItemsFromAllDrives=true";
                    string json = await SendGetStringWithRetryAsync(url, null, cancellationToken).ConfigureAwait(false);
                    DriveChangesListResponse resp = JsonFileStore.Deserialize<DriveChangesListResponse>(json);
                    if (resp?.Changes != null)
                    {
                        changes.AddRange(resp.Changes);
                    }
                    if (!string.IsNullOrEmpty(resp?.NewStartPageToken))
                    {
                        newStartPageToken = resp.NewStartPageToken;
                    }
                    pageToken = resp?.NextPageToken;
                }
            }
            catch (DriveApiException ex) when (ex.StatusCode == 410)
            {
                _logger.Warn("Drive changes token expired (410 Gone); falling back to full index scan.");
                return await BuildFullIndexAsync(existingIndex.RootFolderId, progress, cancellationToken).ConfigureAwait(false);
            }

            var byId = new Dictionary<string, DriveIndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (DriveIndexEntry entry in existingIndex.Data.Entries)
            {
                byId[entry.FileId] = entry;
            }

            var newlyAddedFolders = new List<string>();
            foreach (DriveChangeDto change in changes)
            {
                if (change == null || string.IsNullOrEmpty(change.FileId)) continue;

                if (change.Removed || change.File == null || change.File.Trashed)
                {
                    byId.Remove(change.FileId);
                    continue;
                }

                DriveFileDto f = change.File;
                string parentId = (f.Parents != null && f.Parents.Count > 0) ? f.Parents[0] : string.Empty;
                DriveIndexEntry existing;
                if (byId.TryGetValue(f.Id, out existing))
                {
                    existing.Name = f.Name;
                    existing.ParentId = parentId;
                    existing.MimeType = f.MimeType;
                    existing.Size = ParseSize(f.Size);
                    existing.ModifiedTimeUtc = f.ModifiedTime ?? string.Empty;
                    existing.Md5Checksum = f.Md5Checksum ?? string.Empty;
                    existing.ResourceKey = f.ResourceKey ?? string.Empty;
                    existing.ShortcutTargetId = f.ShortcutDetails?.TargetId ?? string.Empty;
                    existing.ShortcutTargetMimeType = f.ShortcutDetails?.TargetMimeType ?? string.Empty;
                }
                else
                {
                    DriveIndexEntry added = ToIndexEntry(f, parentId, string.Empty);
                    byId[f.Id] = added;
                    if (added.IsFolder)
                    {
                        newlyAddedFolders.Add(added.EffectiveFileId);
                    }
                }
            }

            // Alias shortcut target folder IDs to shortcut entries so children listed under targetId stay connected.
            var parentLookup = new Dictionary<string, DriveIndexEntry>(byId, StringComparer.OrdinalIgnoreCase);
            foreach (DriveIndexEntry entry in byId.Values)
            {
                if (entry.IsShortcut && entry.IsFolder &&
                    !string.IsNullOrEmpty(entry.ShortcutTargetId) &&
                    !parentLookup.ContainsKey(entry.ShortcutTargetId))
                {
                    parentLookup[entry.ShortcutTargetId] = entry;
                }
            }

            // Recompute virtual paths anchored at RootFolderId; drop orphaned items outside root.
            var kept = new List<DriveIndexEntry>();
            string rootId = existingIndex.RootFolderId;
            var pathCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            pathCache[rootId] = string.Empty;

            foreach (DriveIndexEntry entry in byId.Values)
            {
                var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string resolvedPath;
                if (TryBuildPathFromParents(entry.FileId, parentLookup, pathCache, visiting, out resolvedPath) && !string.IsNullOrEmpty(resolvedPath))
                {
                    entry.VirtualPath = resolvedPath;
                    kept.Add(entry);
                }
            }

            // If a folder moved into the root from outside, recursively crawl its subtree via BFS.
            var knownIds = new HashSet<string>(kept.Select(e => e.FileId), StringComparer.OrdinalIgnoreCase);
            var folderQueue = new Queue<Tuple<string, string>>();
            var visitedCrawl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string movedFolderId in newlyAddedFolders)
            {
                DriveIndexEntry folderEntry;
                if (!parentLookup.TryGetValue(movedFolderId, out folderEntry)) continue;
                string folderPath;
                if (!pathCache.TryGetValue(folderEntry.FileId, out folderPath) || string.IsNullOrEmpty(folderPath)) continue;
                if (visitedCrawl.Add(movedFolderId))
                {
                    folderQueue.Enqueue(Tuple.Create(movedFolderId, folderPath));
                }
            }

            while (folderQueue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Tuple<string, string> cur = folderQueue.Dequeue();
                IList<DriveFileDto> children = await ListChildrenAsync(cur.Item1, cancellationToken).ConfigureAwait(false);
                foreach (DriveFileDto child in children)
                {
                    if (child == null || child.Trashed || string.IsNullOrEmpty(child.Id)) continue;
                    string childPath = cur.Item2 + "\\" + BvePathNormalizer.SanitizeSegmentForWindows(child.Name);
                    DriveIndexEntry childEntry = ToIndexEntry(child, cur.Item1, childPath);
                    if (knownIds.Add(child.Id))
                    {
                        kept.Add(childEntry);
                    }
                    if (childEntry.IsFolder && visitedCrawl.Add(childEntry.EffectiveFileId))
                    {
                        folderQueue.Enqueue(Tuple.Create(childEntry.EffectiveFileId, childPath));
                    }
                }
            }

            var updatedData = new DriveIndexData
            {
                RootFolderId = rootId,
                StartPageToken = newStartPageToken,
                LastSyncedUtc = DateTimeOffset.UtcNow.ToString("o"),
                Entries = kept
            };
            return new DriveIndex(updatedData);
        }

        public async Task<IList<DriveFileDto>> ListChildrenAsync(string folderId, CancellationToken cancellationToken = default(CancellationToken))
        {
            var results = new List<DriveFileDto>();
            string pageToken = null;
            string q = $"'{EscapeDriveQueryValue(folderId)}' in parents and trashed = false";

            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = new StringBuilder();
                url.Append(BaseApiUrl).Append("/files?q=").Append(Uri.EscapeDataString(q));
                url.Append("&pageSize=1000");
                url.Append("&fields=").Append(Uri.EscapeDataString(ListFields));
                url.Append("&supportsAllDrives=true&includeItemsFromAllDrives=true");
                if (!string.IsNullOrEmpty(pageToken))
                {
                    url.Append("&pageToken=").Append(Uri.EscapeDataString(pageToken));
                }

                string json = await SendGetStringWithRetryAsync(url.ToString(), null, cancellationToken).ConfigureAwait(false);
                DriveFileListResponse resp = JsonFileStore.Deserialize<DriveFileListResponse>(json);
                if (resp?.Files != null)
                {
                    results.AddRange(resp.Files);
                }
                pageToken = resp?.NextPageToken;
            }
            while (!string.IsNullOrEmpty(pageToken));

            return results;
        }

        public async Task<byte[]> ReadBytesAsync(DriveIndexEntry entry, CancellationToken cancellationToken = default(CancellationToken))
        {
            using (var ms = new MemoryStream())
            {
                await DownloadToStreamAsync(entry, ms, acknowledgeAbuse: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                return ms.ToArray();
            }
        }

        public async Task DownloadFileToPathAsync(
            DriveIndexEntry entry,
            string destinationPath,
            bool acknowledgeAbuse = false,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string partPath = destinationPath + ".part";
            try
            {
                string computedMd5;
                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    computedMd5 = await DownloadToStreamAsync(entry, fs, acknowledgeAbuse, cancellationToken).ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(entry.Md5Checksum) &&
                    !string.Equals(entry.Md5Checksum, computedMd5, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"MD5 mismatch for '{entry.VirtualPath}': expected {entry.Md5Checksum}, got {computedMd5}.");
                }

                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                }
                File.Move(partPath, destinationPath);
            }
            catch
            {
                if (File.Exists(partPath))
                {
                    try { File.Delete(partPath); } catch { }
                }
                throw;
            }
        }

        private async Task<string> DownloadToStreamAsync(
            DriveIndexEntry entry,
            Stream target,
            bool acknowledgeAbuse,
            CancellationToken cancellationToken)
        {
            string effectiveId = entry.EffectiveFileId;
            string url = $"{BaseApiUrl}/files/{Uri.EscapeDataString(effectiveId)}?alt=media&supportsAllDrives=true";
            if (acknowledgeAbuse)
            {
                url += "&acknowledgeAbuse=true";
            }

            string resourceKeyHeader = BuildResourceKeyHeader(effectiveId, entry.ResourceKey);

            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string token = await _tokenProvider.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                long startPosition = target.CanSeek ? target.Position : 0;

                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        if (!string.IsNullOrEmpty(resourceKeyHeader))
                        {
                            request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", resourceKeyHeader);
                        }

                        using (HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                        {
                            if (response.IsSuccessStatusCode)
                            {
                                using (Stream netStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                using (MD5 md5 = MD5.Create())
                                {
                                    byte[] buffer = new byte[81920];
                                    int read;
                                    while ((read = await netStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                                    {
                                        md5.TransformBlock(buffer, 0, read, null, 0);
                                        await target.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                                    }
                                    md5.TransformFinalBlock(new byte[0], 0, 0);
                                    return ToLowerHex(md5.Hash);
                                }
                            }

                            string errBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            DriveApiException apiEx = ParseError((int)response.StatusCode, errBody, entry);
                            if (!ShouldRetry(apiEx.StatusCode, apiEx.Reason) || attempt >= _maxRetries)
                            {
                                ThrowTypedException(apiEx, entry);
                            }
                        }
                    }
                }
                catch (HttpRequestException ex)
                {
                    if (attempt >= _maxRetries)
                    {
                        throw new DriveApiException(0, "network_error", $"Network error downloading '{entry.VirtualPath}': {ex.Message}", ex);
                    }
                }
                catch (TaskCanceledException ex)
                {
                    if (cancellationToken.IsCancellationRequested || attempt >= _maxRetries)
                    {
                        throw;
                    }
                    _logger.Warn($"Timeout downloading '{entry.VirtualPath}', retrying ({attempt + 1}/{_maxRetries}): {ex.Message}");
                }

                if (target.CanSeek)
                {
                    target.SetLength(startPosition);
                    target.Position = startPosition;
                }
                await DelayBackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<string> SendGetStringWithRetryAsync(string url, string resourceKeyHeader, CancellationToken cancellationToken)
        {
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string token = await _tokenProvider.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        if (!string.IsNullOrEmpty(resourceKeyHeader))
                        {
                            request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", resourceKeyHeader);
                        }

                        using (HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
                        {
                            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (response.IsSuccessStatusCode)
                            {
                                return body;
                            }

                            DriveApiException apiEx = ParseError((int)response.StatusCode, body, null);
                            if (!ShouldRetry(apiEx.StatusCode, apiEx.Reason) || attempt >= _maxRetries)
                            {
                                ThrowTypedException(apiEx, null);
                            }
                        }
                    }
                }
                catch (HttpRequestException ex)
                {
                    if (attempt >= _maxRetries)
                    {
                        throw new DriveApiException(0, "network_error", "Network error calling Drive API: " + ex.Message, ex);
                    }
                }

                await DelayBackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        private static bool ShouldRetry(int statusCode, string reason)
        {
            if (statusCode == 429 || statusCode == 500 || statusCode == 502 || statusCode == 503 || statusCode == 504)
            {
                return true;
            }
            if (statusCode == 403 &&
                (string.Equals(reason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(reason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return false;
        }

        private static void ThrowTypedException(DriveApiException ex, DriveIndexEntry entry)
        {
            if (string.Equals(ex.Reason, "cannotDownloadAbusiveFile", StringComparison.OrdinalIgnoreCase))
            {
                throw new AbusiveFileBlockedException(
                    entry?.EffectiveFileId ?? string.Empty,
                    entry?.Name ?? string.Empty,
                    $"Google Drive blocked '{entry?.VirtualPath}' as potentially abusive/malware (cannotDownloadAbusiveFile).");
            }
            if (string.Equals(ex.Reason, "downloadQuotaExceeded", StringComparison.OrdinalIgnoreCase))
            {
                throw new DriveQuotaExceededException(
                    "Google Drive download quota exceeded. Consider switching to LRU cache retention mode temporarily.");
            }
            throw ex;
        }

        private static DriveApiException ParseError(int statusCode, string body, DriveIndexEntry entry)
        {
            string reason = string.Empty;
            string msg = body;
            try
            {
                DriveErrorResponse parsed = JsonFileStore.Deserialize<DriveErrorResponse>(body);
                if (parsed?.Error != null)
                {
                    msg = parsed.Error.Message;
                    DriveErrorDetail first = parsed.Error.Errors?.FirstOrDefault();
                    if (first != null && !string.IsNullOrEmpty(first.Reason))
                    {
                        reason = first.Reason;
                    }
                }
            }
            catch { }

            string prefix = entry != null ? $"Drive API error ({statusCode}) for '{entry.VirtualPath}': " : $"Drive API error ({statusCode}): ";
            return new DriveApiException(statusCode, reason, prefix + msg);
        }

        private Task DelayBackoffAsync(int attempt, CancellationToken cancellationToken)
        {
            double factor = Math.Pow(2, Math.Min(attempt, 6));
            double jitter;
            lock (_rng)
            {
                jitter = 0.7 + (_rng.NextDouble() * 0.6);
            }
            int ms = (int)Math.Min(15000, _baseRetryDelay.TotalMilliseconds * factor * jitter);
            return Task.Delay(ms, cancellationToken);
        }

        private static DriveIndexEntry ToIndexEntry(DriveFileDto dto, string parentId, string virtualPath)
        {
            return new DriveIndexEntry
            {
                FileId = dto.Id,
                Name = dto.Name ?? string.Empty,
                ParentId = parentId ?? string.Empty,
                VirtualPath = virtualPath ?? string.Empty,
                MimeType = dto.MimeType ?? string.Empty,
                Size = ParseSize(dto.Size),
                ModifiedTimeUtc = dto.ModifiedTime ?? string.Empty,
                Md5Checksum = dto.Md5Checksum ?? string.Empty,
                ResourceKey = dto.ResourceKey ?? string.Empty,
                ShortcutTargetId = dto.ShortcutDetails?.TargetId ?? string.Empty,
                ShortcutTargetMimeType = dto.ShortcutDetails?.TargetMimeType ?? string.Empty
            };
        }

        private static bool TryBuildPathFromParents(
            string fileId,
            Dictionary<string, DriveIndexEntry> byId,
            Dictionary<string, string> pathCache,
            HashSet<string> visiting,
            out string path)
        {
            if (pathCache.TryGetValue(fileId, out path))
            {
                return true;
            }
            if (!visiting.Add(fileId))
            {
                path = null;
                return false;
            }

            DriveIndexEntry entry;
            if (!byId.TryGetValue(fileId, out entry) || string.IsNullOrEmpty(entry.ParentId))
            {
                path = null;
                return false;
            }

            string parentPath;
            if (!TryBuildPathFromParents(entry.ParentId, byId, pathCache, visiting, out parentPath))
            {
                path = null;
                return false;
            }

            string safeName = BvePathNormalizer.SanitizeSegmentForWindows(entry.Name);
            path = string.IsNullOrEmpty(parentPath) ? safeName : parentPath + "\\" + safeName;
            pathCache[fileId] = path;
            return true;
        }

        private static string BuildResourceKeyHeader(string fileId, string resourceKey)
        {
            if (string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(resourceKey))
            {
                return null;
            }
            return fileId + "/" + resourceKey;
        }

        private static string EscapeDriveQueryValue(string value)
        {
            return (value ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'");
        }

        private static long ParseSize(string sizeStr)
        {
            long val;
            return long.TryParse(sizeStr, out val) ? val : 0L;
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
