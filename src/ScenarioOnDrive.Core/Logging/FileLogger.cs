using System;
using System.IO;
using System.Text;

namespace ScenarioOnDrive.Core.Logging
{
    public interface ILogger
    {
        void Info(string message);
        void Warn(string message);
        void Error(string message, Exception ex = null);
    }

    public sealed class FileLogger : ILogger
    {
        private readonly string _logFilePath;
        private readonly object _sync = new object();

        public FileLogger(string logFilePath)
        {
            if (string.IsNullOrWhiteSpace(logFilePath))
            {
                throw new ArgumentException("Log file path must not be empty.", nameof(logFilePath));
            }
            _logFilePath = logFilePath;
        }

        public string LogFilePath => _logFilePath;

        public void Info(string message) => Write("INFO", message, null);
        public void Warn(string message) => Write("WARN", message, null);
        public void Error(string message, Exception ex = null) => Write("ERROR", message, ex);

        private void Write(string level, string message, Exception ex)
        {
            try
            {
                string dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var sb = new StringBuilder();
                sb.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
                sb.Append(" [").Append(level).Append("] ");
                sb.Append(message ?? string.Empty);
                if (ex != null)
                {
                    sb.AppendLine();
                    sb.Append(ex.ToString());
                }
                sb.AppendLine();

                lock (_sync)
                {
                    File.AppendAllText(_logFilePath, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch
            {
                // Logging must never crash BVE or helper operations.
            }
        }
    }

    public sealed class NullLogger : ILogger
    {
        public static readonly NullLogger Instance = new NullLogger();
        private NullLogger() { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception ex = null) { }
    }
}
