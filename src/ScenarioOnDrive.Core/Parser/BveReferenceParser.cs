using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ScenarioOnDrive.Core.Paths;

namespace ScenarioOnDrive.Core.Parser
{
    public sealed class ParsedReference
    {
        public ParsedReference(string rawPath, string kind, bool isDynamic = false)
        {
            RawPath = rawPath ?? string.Empty;
            Kind = kind ?? string.Empty;
            IsDynamic = isDynamic;
        }

        public string RawPath { get; }
        public string Kind { get; }
        public bool IsDynamic { get; }
    }

    public sealed class ParsedScenarioFile
    {
        public string Title { get; set; } = string.Empty;
        public string RouteTitle { get; set; } = string.Empty;
        public string VehicleTitle { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public List<string> Routes { get; set; } = new List<string>();
        public List<string> Vehicles { get; set; } = new List<string>();
        public List<string> Images { get; set; } = new List<string>();
    }

    public sealed class ScenarioHeaderInfo
    {
        public bool IsScenario { get; set; }
        public string Title { get; set; } = string.Empty;
        public string RouteTitle { get; set; } = string.Empty;
        public string VehicleTitle { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public string ImagePath { get; set; } = string.Empty;
    }

    public sealed class ParsedVehicleFile
    {
        public List<string> PerformanceCurves { get; set; } = new List<string>();
        public List<string> Parameters { get; set; } = new List<string>();
        public List<string> Panels { get; set; } = new List<string>();
        public List<string> Sounds { get; set; } = new List<string>();
        public List<string> AtsAny { get; set; } = new List<string>();
        public List<string> Ats32 { get; set; } = new List<string>();
        public List<string> Ats64 { get; set; } = new List<string>();
    }

    public sealed class ParsedXModelResult
    {
        public bool IsBinary { get; set; }
        public List<string> TexturePaths { get; set; } = new List<string>();
    }

    /// <summary>
    /// Stateless parser for BVE Trainsim 5/6 scenario, map, vehicle, list, panel, sound,
    /// DirectX .x, CSV/B3D model, detailmodules, and BveEX XML files.
    /// </summary>
    public static class BveReferenceParser
    {
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".bmp", ".jpg", ".jpeg", ".dds", ".tga", ".gif", ".tif", ".tiff"
        };

        private static readonly HashSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".wav", ".ogg", ".mp3", ".flac", ".wma"
        };

        private static readonly Regex VarAssignRegex = new Regex(
            @"^\s*\$([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+?)\s*;?\s*$",
            RegexOptions.Compiled);

        private static readonly Regex IncludeRegex = new Regex(
            @"\binclude\s*(?:\(\s*([^)]+)\s*\)|('(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*""|[^;\r\n]+))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MapCallRegex = new Regex(
            @"\b(Structure\.Load|Sound\.Load|Sound3D\.Load|Station\.Load|Signal\.Load|Beacon\.Load|BveEx\.MapPlugin\.Load|BveEx\.MapPlugin\.LoadAssembly|AtsEx\.MapPlugin\.Load|AtsEx\.MapPlugin\.LoadAssembly)\s*\(\s*([^)]+?)\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TrainAddRegex = new Regex(
            @"\bTrain\.Add\s*\(\s*([^)]+?)\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TrainLoadRegex = new Regex(
            @"\bTrain\s*\[[^\]]+\]\.Load\s*\(\s*([^)]+?)\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TextXTextureRegex = new Regex(
            @"TextureFilename\s*\{\s*""([^""]+)""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BinaryTextureScanRegex = new Regex(
            @"[A-Za-z0-9_\-\./\\\u3000-\u9FFF\uFF00-\uFFEF]{1,200}\.(?:png|bmp|jpe?g|dds|tga|gif|tiff?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CsvB3dTextureRegex = new Regex(
            @"\b(?:LoadTexture|SetTexture)\s*[,\s]\s*([^,\r\n#;]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex KeyValueRegex = new Regex(
            @"^\s*([A-Za-z0-9_\.\[\]]+)\s*=\s*(.+?)\s*$",
            RegexOptions.Compiled);

        public static ParsedScenarioFile ParseScenario(string text)
        {
            var result = new ParsedScenarioFile();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: false, allowSemicolon: true).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                Match m = KeyValueRegex.Match(line);
                if (!m.Success) continue;

                string key = m.Groups[1].Value.Trim().ToLowerInvariant();
                string rawValue = m.Groups[2].Value.Trim();

                switch (key)
                {
                    case "title":
                        result.Title = Unquote(rawValue);
                        break;
                    case "routetitle":
                        result.RouteTitle = Unquote(rawValue);
                        break;
                    case "vehicletitle":
                        result.VehicleTitle = Unquote(rawValue);
                        break;
                    case "author":
                        result.Author = Unquote(rawValue);
                        break;
                    case "comment":
                        result.Comment = Unquote(rawValue);
                        break;
                    case "route":
                        foreach (string alt in SplitWeightedAlternatives(rawValue))
                            result.Routes.Add(alt);
                        break;
                    case "vehicle":
                        foreach (string alt in SplitWeightedAlternatives(rawValue))
                            result.Vehicles.Add(alt);
                        break;
                    case "image":
                        string img = Unquote(rawValue);
                        if (!string.IsNullOrWhiteSpace(img)) result.Images.Add(img);
                        break;
                }
            }
            return result;
        }

        public static ScenarioHeaderInfo InspectScenarioHeader(byte[] bytes, bool isTruncated = false)
        {
            var info = new ScenarioHeaderInfo();
            if (bytes == null || bytes.Length == 0)
            {
                return info;
            }

            byte[] safeBytes = isTruncated ? TrimIncompleteTrailingLine(bytes) : bytes;
            Text.DecodedText decoded = Text.BveEncodingDetector.Decode(safeBytes);
            if (string.IsNullOrEmpty(decoded?.Text))
            {
                return info;
            }

            string firstLine = null;
            foreach (string rawLine in SplitLines(decoded.Text))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length > 0)
                {
                    firstLine = trimmed;
                    break;
                }
            }

            if (string.IsNullOrEmpty(firstLine) || !IsBveScenarioHeaderLine(firstLine))
            {
                return info;
            }

            info.IsScenario = true;
            ParsedScenarioFile parsed = ParseScenario(decoded.Text);
            info.Title = parsed.Title ?? string.Empty;
            info.RouteTitle = parsed.RouteTitle ?? string.Empty;
            info.VehicleTitle = parsed.VehicleTitle ?? string.Empty;
            info.Author = parsed.Author ?? string.Empty;
            info.Comment = parsed.Comment ?? string.Empty;
            info.ImagePath = parsed.Images.Count > 0 ? parsed.Images[0] : string.Empty;
            return info;
        }

        private static bool IsBveScenarioHeaderLine(string trimmedFirstLine)
        {
            const string header = "BveTs Scenario";
            if (!trimmedFirstLine.StartsWith(header, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (trimmedFirstLine.Length == header.Length)
            {
                return true;
            }
            char next = trimmedFirstLine[header.Length];
            return char.IsWhiteSpace(next) || next == ':';
        }

        private static byte[] TrimIncompleteTrailingLine(byte[] bytes)
        {
            // Avoid splitting a multi-byte UTF-8 / Shift-JIS / UTF-16 character at a Range byte boundary.
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                for (int i = bytes.Length - 2; i >= 2; i -= 2)
                {
                    if (bytes[i] == 0x0A && bytes[i + 1] == 0x00)
                    {
                        var trimmed = new byte[i + 2];
                        Buffer.BlockCopy(bytes, 0, trimmed, 0, trimmed.Length);
                        return trimmed;
                    }
                }
                return bytes;
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                for (int i = bytes.Length - 2; i >= 2; i -= 2)
                {
                    if (bytes[i] == 0x00 && bytes[i + 1] == 0x0A)
                    {
                        var trimmed = new byte[i + 2];
                        Buffer.BlockCopy(bytes, 0, trimmed, 0, trimmed.Length);
                        return trimmed;
                    }
                }
                return bytes;
            }

            int lastLf = Array.LastIndexOf(bytes, (byte)0x0A);
            if (lastLf > 0 && lastLf < bytes.Length - 1)
            {
                var trimmed = new byte[lastLf + 1];
                Buffer.BlockCopy(bytes, 0, trimmed, 0, trimmed.Length);
                return trimmed;
            }
            return bytes;
        }

        public static ParsedVehicleFile ParseVehicle(string text)
        {
            var result = new ParsedVehicleFile();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: false, allowSemicolon: true).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                Match m = KeyValueRegex.Match(line);
                if (!m.Success) continue;

                string key = m.Groups[1].Value.Trim().ToLowerInvariant();
                string value = Unquote(m.Groups[2].Value.Trim());
                if (string.IsNullOrWhiteSpace(value)) continue;

                switch (key)
                {
                    case "performancecurve":
                        result.PerformanceCurves.Add(value);
                        break;
                    case "parameters":
                        result.Parameters.Add(value);
                        break;
                    case "panel":
                        result.Panels.Add(value);
                        break;
                    case "sound":
                        result.Sounds.Add(value);
                        break;
                    case "ats":
                        result.AtsAny.Add(value);
                        break;
                    case "ats32":
                        result.Ats32.Add(value);
                        break;
                    case "ats64":
                        result.Ats64.Add(value);
                        break;
                }
            }
            return result;
        }

        public static IList<ParsedReference> ParseMap(string text)
        {
            var refs = new List<ParsedReference>();
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: false).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Simple variable assignment: $var = 'path';
                Match varMatch = VarAssignRegex.Match(line);
                if (varMatch.Success)
                {
                    string varName = varMatch.Groups[1].Value;
                    string expr = varMatch.Groups[2].Value.Trim();
                    string evaluated;
                    if (TryEvaluatePathExpression(expr, variables, out evaluated))
                    {
                        variables[varName] = evaluated;
                    }
                    else
                    {
                        variables.Remove(varName);
                    }
                    continue;
                }

                foreach (Match inc in IncludeRegex.Matches(line))
                {
                    string expr = (inc.Groups[1].Success ? inc.Groups[1].Value : inc.Groups[2].Value).Trim();
                    AddEvaluatedRef(refs, expr, variables, "include");
                }

                foreach (Match call in MapCallRegex.Matches(line))
                {
                    string kind = call.Groups[1].Value;
                    string args = call.Groups[2].Value;
                    List<string> argList = SplitArguments(args);
                    if (argList.Count >= 1)
                    {
                        AddEvaluatedRef(refs, argList[0], variables, kind);
                    }
                }

                foreach (Match ta in TrainAddRegex.Matches(line))
                {
                    List<string> argList = SplitArguments(ta.Groups[1].Value);
                    if (argList.Count >= 2)
                    {
                        AddEvaluatedRef(refs, argList[1], variables, "Train.Add");
                    }
                }

                foreach (Match tl in TrainLoadRegex.Matches(line))
                {
                    List<string> argList = SplitArguments(tl.Groups[1].Value);
                    if (argList.Count >= 1)
                    {
                        AddEvaluatedRef(refs, argList[0], variables, "Train.Load");
                    }
                }
            }

            return refs;
        }

        public static IList<string> ParseKeyPathList(string text)
        {
            var paths = new List<string>();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: true).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<string> cols = SplitArguments(line);
                if (cols.Count >= 2)
                {
                    string candidate = Unquote(cols[1].Trim());
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        paths.Add(candidate);
                    }
                }
            }
            return paths;
        }

        public static IList<string> ParsePanelConfig(string text)
        {
            var paths = new List<string>();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: false, allowSemicolon: true).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase) || line.StartsWith("["))
                {
                    continue;
                }

                Match m = KeyValueRegex.Match(line);
                if (!m.Success) continue;

                string key = m.Groups[1].Value.Trim().ToLowerInvariant();
                string value = Unquote(m.Groups[2].Value.Trim());
                if (string.IsNullOrWhiteSpace(value)) continue;

                if (key == "image" || key == "daytimeimage" || key == "nighttimeimage" ||
                    key == "background" || key == "backgroundimage" || key == "font" ||
                    ImageExtensions.Contains(BvePathNormalizer.GetExtension(value)))
                {
                    paths.Add(value);
                }
            }
            return paths;
        }

        public static IList<string> ParseVehicleSoundConfig(string text)
        {
            var paths = new List<string>();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: false, allowSemicolon: true).Trim();
                if (line.Length == 0 || line.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase) || line.StartsWith("["))
                {
                    continue;
                }

                Match m = KeyValueRegex.Match(line);
                if (!m.Success) continue;

                string value = Unquote(m.Groups[2].Value.Trim());
                if (string.IsNullOrWhiteSpace(value)) continue;

                if (AudioExtensions.Contains(BvePathNormalizer.GetExtension(value)) || value.Contains("\\") || value.Contains("/"))
                {
                    paths.Add(value);
                }
            }
            return paths;
        }

        public static ParsedXModelResult ParseXModel(byte[] bytes)
        {
            var result = new ParsedXModelResult();
            if (bytes == null || bytes.Length < 16)
            {
                return result;
            }

            string header = Encoding.ASCII.GetString(bytes, 0, Math.Min(16, bytes.Length));
            bool isText = header.StartsWith("xof ", StringComparison.OrdinalIgnoreCase) &&
                          header.IndexOf("txt", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isText)
            {
                result.IsBinary = false;
                string text = Encoding.UTF8.GetString(bytes);
                foreach (Match m in TextXTextureRegex.Matches(text))
                {
                    string tex = m.Groups[1].Value.Trim().Replace("\\\\", "\\");
                    if (!string.IsNullOrEmpty(tex))
                    {
                        result.TexturePaths.Add(tex);
                    }
                }
                return result;
            }

            result.IsBinary = true;
            // Fast linear scan for uncompressed binary .x files (avoids ISO-8859-1 string copy and regex overhead on large models).
            result.TexturePaths.AddRange(ScanBinaryXTextureNames(bytes));
            return result;
        }

        private static readonly string[] BinaryTextureExts =
        {
            ".png", ".bmp", ".jpg", ".jpeg", ".dds", ".tga", ".gif", ".tif", ".tiff"
        };

        private static List<string> ScanBinaryXTextureNames(byte[] bytes)
        {
            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int len = bytes.Length;

            for (int i = 1; i < len - 3; i++)
            {
                if (bytes[i] != (byte)'.')
                {
                    continue;
                }

                string matchedExt = MatchBinaryTextureExt(bytes, i);
                if (matchedExt == null)
                {
                    continue;
                }

                int start = i;
                int minStart = Math.Max(0, i - 200);
                while (start > minStart && IsBinaryPathByte(bytes[start - 1]))
                {
                    start--;
                }

                if (start < i)
                {
                    string stem = Encoding.ASCII.GetString(bytes, start, i - start).Trim();
                    if (stem.Length > 0)
                    {
                        string tex = stem + matchedExt;
                        if (seen.Add(tex))
                        {
                            results.Add(tex);
                        }
                    }
                }

                i += matchedExt.Length - 1;
            }

            return results;
        }

        private static string MatchBinaryTextureExt(byte[] bytes, int dotIndex)
        {
            int remaining = bytes.Length - dotIndex;
            for (int e = 0; e < BinaryTextureExts.Length; e++)
            {
                string ext = BinaryTextureExts[e];
                if (remaining < ext.Length)
                {
                    continue;
                }
                bool match = true;
                for (int k = 1; k < ext.Length; k++)
                {
                    byte b = bytes[dotIndex + k];
                    if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                    if (b != (byte)ext[k])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    int after = dotIndex + ext.Length;
                    if (after < bytes.Length && IsBinaryPathByte(bytes[after]))
                    {
                        continue;
                    }
                    return ext;
                }
            }
            return null;
        }

        private static bool IsBinaryPathByte(byte b)
        {
            return (b >= (byte)'A' && b <= (byte)'Z') ||
                   (b >= (byte)'a' && b <= (byte)'z') ||
                   (b >= (byte)'0' && b <= (byte)'9') ||
                   b == (byte)'_' || b == (byte)'-' || b == (byte)'.' || b == (byte)'/' || b == (byte)'\\';
        }

        public static IList<string> ParseCsvOrB3dModel(string text)
        {
            var paths = new List<string>();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: true).Trim();
                if (line.Length == 0) continue;

                foreach (Match m in CsvB3dTextureRegex.Matches(line))
                {
                    string value = Unquote(m.Groups[1].Value.Trim());
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        paths.Add(value);
                    }
                }
            }
            return paths;
        }

        public static IList<string> ParseDetailModules(string text)
        {
            var paths = new List<string>();
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: true).Trim();
                if (line.Length == 0) continue;
                string candidate = Unquote(line);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    paths.Add(candidate);
                }
            }
            return paths;
        }

        /// <summary>
        /// Parses BveEX plugin XML files (MapPluginUsing.xml / VehiclePluginUsing.xml) and
        /// RichLoad XML files safely with DTD processing prohibited to block XXE.
        /// </summary>
        public static IList<string> ParseBveExXmlPaths(string xmlText, bool includeImages)
        {
            var paths = new List<string>();
            if (string.IsNullOrWhiteSpace(xmlText))
            {
                return paths;
            }

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            try
            {
                using (var stringReader = new StringReader(xmlText))
                using (var xmlReader = XmlReader.Create(stringReader, settings))
                {
                    XDocument doc = XDocument.Load(xmlReader);
                    foreach (XElement el in doc.Descendants())
                    {
                        foreach (XAttribute attr in el.Attributes())
                        {
                            string attrName = attr.Name.LocalName.ToLowerInvariant();
                            string val = (attr.Value ?? string.Empty).Trim();
                            if (val.Length == 0) continue;

                            if (attrName == "path" || attrName == "assembly" || attrName == "file" || attrName == "src" ||
                                (includeImages && (attrName == "image" || attrName == "background" || attrName == "thumbnail")))
                            {
                                paths.Add(val);
                            }
                            else if (LooksLikeRelevantXmlAssetPath(val, includeImages))
                            {
                                paths.Add(val);
                            }
                        }

                        if (!el.HasElements)
                        {
                            string elName = el.Name.LocalName.ToLowerInvariant();
                            string val = (el.Value ?? string.Empty).Trim();
                            if (val.Length == 0) continue;

                            if (elName == "path" || elName == "assembly" || elName == "file" ||
                                (includeImages && (elName == "image" || elName == "background" || elName == "thumbnail")))
                            {
                                paths.Add(val);
                            }
                            else if (LooksLikeRelevantXmlAssetPath(val, includeImages))
                            {
                                paths.Add(val);
                            }
                        }
                    }
                }
            }
            catch (XmlException)
            {
                // Malformed XML is surfaced by caller via unresolved warnings if needed.
            }

            return paths;
        }

        private static bool LooksLikeRelevantXmlAssetPath(string value, bool includeImages)
        {
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string ext = BvePathNormalizer.GetExtension(value);
            if (ext == ".dll" || ext == ".xml" || ext == ".ini" || ext == ".json")
            {
                return true;
            }
            return includeImages && ImageExtensions.Contains(ext);
        }

        private static void AddEvaluatedRef(List<ParsedReference> refs, string expr, Dictionary<string, string> vars, string kind)
        {
            string evaluated;
            if (TryEvaluatePathExpression(expr, vars, out evaluated))
            {
                if (!string.IsNullOrWhiteSpace(evaluated))
                {
                    refs.Add(new ParsedReference(evaluated, kind, isDynamic: false));
                }
            }
            else
            {
                refs.Add(new ParsedReference(expr, kind, isDynamic: true));
            }
        }

        private static bool TryEvaluatePathExpression(string expr, Dictionary<string, string> vars, out string value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(expr))
            {
                return false;
            }

            string trimmed = expr.Trim().TrimEnd(';').Trim();
            List<string> tokens = SplitConcatenation(trimmed);
            var sb = new StringBuilder();

            foreach (string token in tokens)
            {
                string part = token.Trim();
                if (part.Length == 0) continue;

                if ((part.StartsWith("'") && part.EndsWith("'") && part.Length >= 2) ||
                    (part.StartsWith("\"") && part.EndsWith("\"") && part.Length >= 2))
                {
                    sb.Append(Unquote(part));
                }
                else if (part.StartsWith("$"))
                {
                    string varName = part.Substring(1).Trim();
                    string varVal;
                    if (!vars.TryGetValue(varName, out varVal))
                    {
                        return false;
                    }
                    sb.Append(varVal);
                }
                else if (part.Contains("(") || part.Contains(")"))
                {
                    // Dynamic expression / function call.
                    return false;
                }
                else if (tokens.Count == 1)
                {
                    // Bare unquoted path token.
                    sb.Append(part);
                }
                else
                {
                    return false;
                }
            }

            value = sb.ToString();
            return value.Length > 0;
        }

        private static List<string> SplitConcatenation(string expr)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            char quote = '\0';

            for (int i = 0; i < expr.Length; i++)
            {
                char c = expr[i];
                if (quote != '\0')
                {
                    current.Append(c);
                    if (c == '\\' && i + 1 < expr.Length && quote == '"')
                    {
                        current.Append(expr[++i]);
                    }
                    else if (c == quote)
                    {
                        quote = '\0';
                    }
                }
                else
                {
                    if (c == '\'' || c == '"')
                    {
                        quote = c;
                        current.Append(c);
                    }
                    else if (c == '+')
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
            }
            parts.Add(current.ToString());
            return parts;
        }

        private static List<string> SplitArguments(string input)
        {
            var args = new List<string>();
            var current = new StringBuilder();
            char quote = '\0';

            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (quote != '\0')
                {
                    current.Append(c);
                    if (c == '\\' && i + 1 < input.Length && quote == '"')
                    {
                        current.Append(input[++i]);
                    }
                    else if (c == quote)
                    {
                        quote = '\0';
                    }
                }
                else
                {
                    if (c == '\'' || c == '"')
                    {
                        quote = c;
                        current.Append(c);
                    }
                    else if (c == ',')
                    {
                        args.Add(current.ToString().Trim());
                        current.Clear();
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
            }
            args.Add(current.ToString().Trim());
            return args;
        }

        private static string StripLineComment(string line, bool allowDoubleSlash, bool allowSemicolon)
        {
            if (string.IsNullOrEmpty(line))
            {
                return string.Empty;
            }
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < line.Length && quote == '"')
                    {
                        i++;
                    }
                    else if (c == quote)
                    {
                        quote = '\0';
                    }
                }
                else
                {
                    if (c == '\'' || c == '"')
                    {
                        quote = c;
                    }
                    else if (c == '#')
                    {
                        return line.Substring(0, i);
                    }
                    else if (allowSemicolon && c == ';')
                    {
                        return line.Substring(0, i);
                    }
                    else if (allowDoubleSlash && c == '/' && i + 1 < line.Length && line[i + 1] == '/')
                    {
                        return line.Substring(0, i);
                    }
                }
            }
            return line;
        }

        private static IEnumerable<string> SplitWeightedAlternatives(string value)
        {
            // BVE Scenario Route/Vehicle syntax: path1 * weight1 | path2 * weight2
            foreach (string part in (value ?? string.Empty).Split('|'))
            {
                string trimmed = part.Trim();
                int star = trimmed.IndexOf('*');
                if (star >= 0) trimmed = trimmed.Substring(0, star).Trim();
                string unquoted = Unquote(trimmed);
                if (!string.IsNullOrWhiteSpace(unquoted))
                {
                    yield return unquoted;
                }
            }
        }

        private static string Unquote(string value)
        {
            string s = (value ?? string.Empty).Trim();
            if (s.Length >= 2 && ((s[0] == '\'' && s[s.Length - 1] == '\'') || (s[0] == '"' && s[s.Length - 1] == '"')))
            {
                s = s.Substring(1, s.Length - 2);
                s = s.Replace("\\\\", "\\");
            }
            return s.Trim();
        }

        private static IEnumerable<string> SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                yield break;
            }
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    yield return line;
                }
            }
        }
    }
}
