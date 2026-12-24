using System;

namespace ScenarioOnDrive.Core.Drive
{
    public sealed class OAuthReauthRequiredException : Exception
    {
        public OAuthReauthRequiredException(string message, Exception inner = null)
            : base(message, inner)
        {
        }
    }

    public sealed class AbusiveFileBlockedException : Exception
    {
        public AbusiveFileBlockedException(string fileId, string fileName, string message)
            : base(message)
        {
            FileId = fileId;
            FileName = fileName;
        }

        public string FileId { get; }
        public string FileName { get; }
    }

    public sealed class DriveQuotaExceededException : Exception
    {
        public DriveQuotaExceededException(string message)
            : base(message)
        {
        }
    }

    public sealed class DriveApiException : Exception
    {
        public DriveApiException(int statusCode, string reason, string message, Exception inner = null)
            : base(message, inner)
        {
            StatusCode = statusCode;
            Reason = reason ?? string.Empty;
        }

        public int StatusCode { get; }
        public string Reason { get; }
    }
}
