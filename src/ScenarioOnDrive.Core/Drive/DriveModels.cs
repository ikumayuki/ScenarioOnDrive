using System.Collections.Generic;
using System.Runtime.Serialization;

namespace ScenarioOnDrive.Core.Drive
{
    [DataContract]
    public sealed class OAuthClientCredentialsWrapper
    {
        [DataMember(Name = "installed")]
        public OAuthClientCredentials Installed { get; set; }

        [DataMember(Name = "web")]
        public OAuthClientCredentials Web { get; set; }
    }

    [DataContract]
    public sealed class OAuthClientCredentials
    {
        [DataMember(Name = "client_id")]
        public string ClientId { get; set; } = string.Empty;

        [DataMember(Name = "client_secret")]
        public string ClientSecret { get; set; } = string.Empty;

        [DataMember(Name = "auth_uri")]
        public string AuthUri { get; set; } = "https://accounts.google.com/o/oauth2/v2/auth";

        [DataMember(Name = "token_uri")]
        public string TokenUri { get; set; } = "https://oauth2.googleapis.com/token";
    }

    [DataContract]
    public sealed class OAuthTokenResponse
    {
        [DataMember(Name = "access_token")]
        public string AccessToken { get; set; } = string.Empty;

        [DataMember(Name = "refresh_token")]
        public string RefreshToken { get; set; } = string.Empty;

        [DataMember(Name = "expires_in")]
        public int ExpiresInSeconds { get; set; }

        [DataMember(Name = "token_type")]
        public string TokenType { get; set; } = string.Empty;

        [DataMember(Name = "scope")]
        public string Scope { get; set; } = string.Empty;

        [DataMember(Name = "error")]
        public string Error { get; set; } = string.Empty;

        [DataMember(Name = "error_description")]
        public string ErrorDescription { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class StoredOAuthToken
    {
        [DataMember(Name = "accessToken")]
        public string AccessToken { get; set; } = string.Empty;

        [DataMember(Name = "refreshToken")]
        public string RefreshToken { get; set; } = string.Empty;

        [DataMember(Name = "expiresAtUtc")]
        public string ExpiresAtUtc { get; set; } = string.Empty;

        [DataMember(Name = "scope")]
        public string Scope { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class DriveShortcutDetails
    {
        [DataMember(Name = "targetId")]
        public string TargetId { get; set; } = string.Empty;

        [DataMember(Name = "targetMimeType")]
        public string TargetMimeType { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class DriveFileDto
    {
        [DataMember(Name = "id")]
        public string Id { get; set; } = string.Empty;

        [DataMember(Name = "name")]
        public string Name { get; set; } = string.Empty;

        [DataMember(Name = "mimeType")]
        public string MimeType { get; set; } = string.Empty;

        [DataMember(Name = "parents")]
        public List<string> Parents { get; set; }

        [DataMember(Name = "size")]
        public string Size { get; set; }

        [DataMember(Name = "modifiedTime")]
        public string ModifiedTime { get; set; } = string.Empty;

        [DataMember(Name = "md5Checksum")]
        public string Md5Checksum { get; set; } = string.Empty;

        [DataMember(Name = "trashed")]
        public bool Trashed { get; set; }

        [DataMember(Name = "resourceKey")]
        public string ResourceKey { get; set; } = string.Empty;

        [DataMember(Name = "shortcutDetails")]
        public DriveShortcutDetails ShortcutDetails { get; set; }
    }

    [DataContract]
    public sealed class DriveFileListResponse
    {
        [DataMember(Name = "nextPageToken")]
        public string NextPageToken { get; set; }

        [DataMember(Name = "incompleteSearch")]
        public bool IncompleteSearch { get; set; }

        [DataMember(Name = "files")]
        public List<DriveFileDto> Files { get; set; }
    }

    [DataContract]
    public sealed class DriveStartPageTokenResponse
    {
        [DataMember(Name = "startPageToken")]
        public string StartPageToken { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed class DriveChangeDto
    {
        [DataMember(Name = "fileId")]
        public string FileId { get; set; } = string.Empty;

        [DataMember(Name = "removed")]
        public bool Removed { get; set; }

        [DataMember(Name = "file")]
        public DriveFileDto File { get; set; }
    }

    [DataContract]
    public sealed class DriveChangesListResponse
    {
        [DataMember(Name = "nextPageToken")]
        public string NextPageToken { get; set; }

        [DataMember(Name = "newStartPageToken")]
        public string NewStartPageToken { get; set; }

        [DataMember(Name = "changes")]
        public List<DriveChangeDto> Changes { get; set; }
    }

    [DataContract]
    public sealed class DriveErrorResponse
    {
        [DataMember(Name = "error")]
        public DriveErrorBody Error { get; set; }
    }

    [DataContract]
    public sealed class DriveErrorBody
    {
        [DataMember(Name = "code")]
        public int Code { get; set; }

        [DataMember(Name = "message")]
        public string Message { get; set; } = string.Empty;

        [DataMember(Name = "errors")]
        public List<DriveErrorDetail> Errors { get; set; }
    }

    [DataContract]
    public sealed class DriveErrorDetail
    {
        [DataMember(Name = "reason")]
        public string Reason { get; set; } = string.Empty;

        [DataMember(Name = "message")]
        public string Message { get; set; } = string.Empty;
    }
}
