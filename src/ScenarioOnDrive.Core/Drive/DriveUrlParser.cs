using System;
using System.Text.RegularExpressions;

namespace ScenarioOnDrive.Core.Drive
{
    public static class DriveUrlParser
    {
        private static readonly Regex FolderUrlRegex = new Regex(
            @"/folders/([A-Za-z0-9_\-]{10,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex FileUrlRegex = new Regex(
            @"/file/d/([A-Za-z0-9_\-]{10,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex GenericDUrlRegex = new Regex(
            @"/d/([A-Za-z0-9_\-]{10,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex QueryIdRegex = new Regex(
            @"[?&]id=([A-Za-z0-9_\-]{10,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RawIdRegex = new Regex(
            @"^[A-Za-z0-9_\-]{10,200}$",
            RegexOptions.Compiled);

        public static bool TryExtractId(string input, out string fileOrFolderId)
        {
            fileOrFolderId = null;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            string trimmed = input.Trim();

            Match m = FolderUrlRegex.Match(trimmed);
            if (m.Success)
            {
                fileOrFolderId = m.Groups[1].Value;
                return true;
            }

            m = FileUrlRegex.Match(trimmed);
            if (m.Success)
            {
                fileOrFolderId = m.Groups[1].Value;
                return true;
            }

            m = QueryIdRegex.Match(trimmed);
            if (m.Success)
            {
                fileOrFolderId = m.Groups[1].Value;
                return true;
            }

            m = GenericDUrlRegex.Match(trimmed);
            if (m.Success)
            {
                fileOrFolderId = m.Groups[1].Value;
                return true;
            }

            if (RawIdRegex.IsMatch(trimmed))
            {
                fileOrFolderId = trimmed;
                return true;
            }

            return false;
        }
    }
}
