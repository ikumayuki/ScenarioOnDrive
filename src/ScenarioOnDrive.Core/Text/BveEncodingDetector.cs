using System;
using System.Text;
using System.Text.RegularExpressions;

namespace ScenarioOnDrive.Core.Text
{
    public sealed class DecodedText
    {
        public DecodedText(string text, string encodingName)
        {
            Text = text ?? string.Empty;
            EncodingName = encodingName ?? "utf-8";
        }

        public string Text { get; }
        public string EncodingName { get; }
    }

    /// <summary>
    /// 3-stage encoding detection for BVE text files:
    /// 1) BOM detection (UTF-8 / UTF-16 LE / UTF-16 BE / UTF-32)
    /// 2) BVE header encoding directive (e.g. "BveTs Scenario 2.00:shift_jis")
    /// 3) Strict UTF-8 validation with CP932 (Shift-JIS) fallback
    /// </summary>
    public static class BveEncodingDetector
    {
        private static readonly Regex HeaderEncodingRegex = new Regex(
            @"^\s*BveTs\s+[^:\r\n]+:\s*([A-Za-z0-9_\-]+)(?:[,\s#;].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static DecodedText Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return new DecodedText(string.Empty, "utf-8");
            }

            // Stage 1: BOM detection
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return new DecodedText(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), "utf-8-bom");
            }
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            {
                return new DecodedText(Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4), "utf-32le");
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return new DecodedText(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "utf-16le");
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return new DecodedText(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "utf-16be");
            }

            // Stage 2: Inspect ASCII-safe first line for BVE encoding directive
            string firstLine = ExtractAsciiFirstLine(bytes);
            if (!string.IsNullOrEmpty(firstLine))
            {
                Match match = HeaderEncodingRegex.Match(firstLine);
                if (match.Success)
                {
                    string declared = match.Groups[1].Value.Trim();
                    Encoding resolved = TryResolveEncoding(declared);
                    if (resolved != null)
                    {
                        return new DecodedText(resolved.GetString(bytes), resolved.WebName);
                    }
                }
            }

            // Stage 3: Strict UTF-8 check, otherwise fallback to Shift-JIS (CP932)
            try
            {
                string utf8 = StrictUtf8.GetString(bytes);
                return new DecodedText(utf8, "utf-8");
            }
            catch (DecoderFallbackException)
            {
                Encoding sjis = TryGetShiftJis();
                if (sjis != null)
                {
                    return new DecodedText(sjis.GetString(bytes), "shift_jis");
                }

                // Last-resort lossy UTF-8 if CP932 provider wasn't registered in current host.
                return new DecodedText(Encoding.UTF8.GetString(bytes), "utf-8-lossy");
            }
        }

        private static string ExtractAsciiFirstLine(byte[] bytes)
        {
            int limit = Math.Min(bytes.Length, 256);
            int end = 0;
            while (end < limit && bytes[end] != (byte)'\n' && bytes[end] != (byte)'\r')
            {
                if (bytes[end] == 0)
                {
                    return null;
                }
                end++;
            }
            return Encoding.ASCII.GetString(bytes, 0, end);
        }

        private static Encoding TryResolveEncoding(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            string key = name.Trim().ToLowerInvariant();
            if (key == "shift_jis" || key == "shift-jis" || key == "sjis" || key == "ms932" || key == "cp932" || key == "windows-31j")
            {
                return TryGetShiftJis();
            }
            if (key == "utf-8" || key == "utf8")
            {
                return StrictUtf8;
            }
            if (key == "utf-16" || key == "utf16" || key == "utf-16le" || key == "unicode")
            {
                return Encoding.Unicode;
            }
            if (key == "utf-16be")
            {
                return Encoding.BigEndianUnicode;
            }
            if (key == "ascii" || key == "us-ascii")
            {
                return Encoding.ASCII;
            }

            try
            {
                return Encoding.GetEncoding(name);
            }
            catch
            {
                return null;
            }
        }

        public static Encoding TryGetShiftJis()
        {
            try
            {
                return Encoding.GetEncoding(932);
            }
            catch
            {
                try
                {
                    return Encoding.GetEncoding("shift_jis");
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
