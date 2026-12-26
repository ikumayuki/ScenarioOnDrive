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
        public List<string> MotorNoise { get; set; } = new List<string>();
        public List<string> AtsAny { get; set; } = new List<string>();
        public List<string> Ats32 { get; set; } = new List<string>();
        public List<string> Ats64 { get; set; } = new List<string>();
    }

    public sealed class ParsedMapStatement
    {
        public bool IsVariableAssignment { get; set; }
        public string VariableName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Expression { get; set; } = string.Empty;
    }

    public sealed class ParsedXModelResult
    {
        public bool IsBinary { get; set; }
        public bool IsCompressed { get; set; }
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

        private static readonly Dictionary<string, string> KnownMapCallKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Structure.Load", "Structure.Load" },
            { "Sound.Load", "Sound.Load" },
            { "Sound3D.Load", "Sound3D.Load" },
            { "Station.Load", "Station.Load" },
            { "Signal.Load", "Signal.Load" },
            { "Beacon.Load", "Beacon.Load" },
            { "BveEx.MapPlugin.Load", "BveEx.MapPlugin.Load" },
            { "BveEx.MapPlugin.LoadAssembly", "BveEx.MapPlugin.LoadAssembly" },
            { "AtsEx.MapPlugin.Load", "AtsEx.MapPlugin.Load" },
            { "AtsEx.MapPlugin.LoadAssembly", "AtsEx.MapPlugin.LoadAssembly" }
        };

        private static readonly Regex TextXTextureRegex = new Regex(
            @"TextureFilename\s*\{\s*""([^""]+)""",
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
                    case "motornoise":
                        result.MotorNoise.Add(value);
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

        public static IList<string> ParseMotorNoiseConfig(string text)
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

                if (key == "volume" || key == "frequency")
                {
                    paths.Add(value);
                }
            }
            return paths;
        }

        public static IList<string> ParsePerformanceCurveConfig(string text)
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

                if (key == "params" || key == "force" || key == "maxforce" ||
                    key == "current" || key == "maxcurrent" || key == "noloadcurrent" ||
                    BvePathNormalizer.GetExtension(value) == ".csv" ||
                    value.Contains("\\") || value.Contains("/"))
                {
                    paths.Add(value);
                }
            }
            return paths;
        }

        public static IList<ParsedReference> ParseMap(string text)
        {
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return ParseMap(text, variables);
        }

        public static IList<ParsedReference> ParseMap(string text, IDictionary<string, string> variables)
        {
            var refs = new List<ParsedReference>();
            if (variables == null)
            {
                variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            foreach (ParsedMapStatement stmt in ParseMapStatements(text))
            {
                if (stmt.IsVariableAssignment)
                {
                    string evaluated;
                    if (TryEvaluatePathExpression(stmt.Expression, variables, out evaluated))
                    {
                        variables[stmt.VariableName] = evaluated;
                    }
                    else
                    {
                        variables.Remove(stmt.VariableName);
                    }
                }
                else
                {
                    AddEvaluatedRef(refs, stmt.Expression, variables, stmt.Kind);
                }
            }

            return refs;
        }

        public static IList<ParsedMapStatement> ParseMapStatements(string text)
        {
            var statements = new List<ParsedMapStatement>();
            foreach (string rawStmt in SplitMapStatements(text))
            {
                string stmt = rawStmt.Trim();
                if (stmt.Length == 0 || stmt.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Match varMatch = VarAssignRegex.Match(stmt);
                if (varMatch.Success)
                {
                    statements.Add(new ParsedMapStatement
                    {
                        IsVariableAssignment = true,
                        VariableName = varMatch.Groups[1].Value,
                        Expression = varMatch.Groups[2].Value.Trim()
                    });
                    continue;
                }

                ScanMapStatementCalls(stmt, statements);
            }

            return statements;
        }

        public static bool TryEvaluateMapExpression(string expr, IDictionary<string, string> variables, out string value)
        {
            return TryEvaluatePathExpression(
                expr,
                variables ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                out value);
        }

        private static List<string> SplitMapStatements(string text)
        {
            var result = new List<string>();
            var current = new StringBuilder();

            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: false);
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                if (current.Length == 0 && trimmed.StartsWith("BveTs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                char quote = '\0';
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (quote != '\0')
                    {
                        current.Append(c);
                        if (c == '\\' && i + 1 < line.Length && quote == '"')
                        {
                            current.Append(line[++i]);
                        }
                        else if (c == quote)
                        {
                            quote = '\0';
                        }
                    }
                    else
                    {
                        if ((c == '\'' || c == '"') && CanStartQuote(current))
                        {
                            quote = c;
                            current.Append(c);
                        }
                        else if (c == ';')
                        {
                            string emitted = current.ToString().Trim();
                            if (emitted.Length > 0)
                            {
                                result.Add(emitted);
                            }
                            current.Clear();
                        }
                        else
                        {
                            current.Append(c);
                        }
                    }
                }

                if (current.Length > 0 && current[current.Length - 1] != ' ')
                {
                    current.Append(' ');
                }
            }

            string tail = current.ToString().Trim();
            if (tail.Length > 0)
            {
                result.Add(tail);
            }

            return result;
        }

        private static void ScanMapStatementCalls(string stmt, List<ParsedMapStatement> output)
        {
            char quote = '\0';
            int len = stmt.Length;

            for (int i = 0; i < len; i++)
            {
                char c = stmt[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < len && quote == '"')
                    {
                        i++;
                    }
                    else if (c == quote)
                    {
                        quote = '\0';
                    }
                    continue;
                }

                if ((c == '\'' || c == '"') && (i == 0 || IsQuoteStartBoundary(stmt[i - 1])))
                {
                    quote = c;
                    continue;
                }

                if (!char.IsLetter(c))
                {
                    continue;
                }
                if (i > 0 && (char.IsLetterOrDigit(stmt[i - 1]) || stmt[i - 1] == '_' || stmt[i - 1] == '.'))
                {
                    continue;
                }

                // include directive: include 'file'; | include('file'); | include $dir + '\file';
                if (MatchKeywordAt(stmt, i, "include"))
                {
                    int pos = SkipWhitespace(stmt, i + 7);
                    if (pos < len)
                    {
                        char next = stmt[pos];
                        if (next == '(')
                        {
                            string content;
                            int endPos;
                            if (TryExtractBalancedGroup(stmt, pos, '(', ')', out content, out endPos))
                            {
                                output.Add(new ParsedMapStatement
                                {
                                    Kind = "include",
                                    Expression = content.Trim()
                                });
                                i = endPos;
                                continue;
                            }
                        }
                        else if (next == '\'' || next == '"' || next == '$' || char.IsLetterOrDigit(next) || next == '_')
                        {
                            output.Add(new ParsedMapStatement
                            {
                                Kind = "include",
                                Expression = stmt.Substring(pos).Trim()
                            });
                            break;
                        }
                    }
                }

                // Train[trainKey].Load(filePath, trackKey, direction)
                if (MatchKeywordAt(stmt, i, "Train"))
                {
                    int pos = SkipWhitespace(stmt, i + 5);
                    if (pos < len && stmt[pos] == '[')
                    {
                        string keyContent;
                        int bracketEnd;
                        if (TryExtractBalancedGroup(stmt, pos, '[', ']', out keyContent, out bracketEnd))
                        {
                            pos = SkipWhitespace(stmt, bracketEnd + 1);
                            if (pos < len && stmt[pos] == '.')
                            {
                                pos = SkipWhitespace(stmt, pos + 1);
                                if (MatchKeywordAt(stmt, pos, "Load"))
                                {
                                    pos = SkipWhitespace(stmt, pos + 4);
                                    string argsContent;
                                    int parenEnd;
                                    if (pos < len && stmt[pos] == '(' &&
                                        TryExtractBalancedGroup(stmt, pos, '(', ')', out argsContent, out parenEnd))
                                    {
                                        List<string> argList = SplitArguments(argsContent);
                                        if (argList.Count >= 1)
                                        {
                                            output.Add(new ParsedMapStatement
                                            {
                                                Kind = "Train.Load",
                                                Expression = argList[0]
                                            });
                                        }
                                        i = parenEnd;
                                        continue;
                                    }
                                }
                            }
                        }
                    }
                }

                // Dotted calls: Train.Add(...), Structure.Load(...), Sound.Load(...), BveEx.MapPlugin.Load(...), etc.
                string dottedName;
                int afterName;
                if (TryReadDottedIdentifier(stmt, i, out dottedName, out afterName))
                {
                    int openPos = SkipWhitespace(stmt, afterName);
                    if (openPos < len && stmt[openPos] == '(')
                    {
                        if (string.Equals(dottedName, "Train.Add", StringComparison.OrdinalIgnoreCase))
                        {
                            string argsContent;
                            int parenEnd;
                            if (TryExtractBalancedGroup(stmt, openPos, '(', ')', out argsContent, out parenEnd))
                            {
                                List<string> argList = SplitArguments(argsContent);
                                if (argList.Count >= 2)
                                {
                                    output.Add(new ParsedMapStatement
                                    {
                                        Kind = "Train.Add",
                                        Expression = argList[1]
                                    });
                                }
                                i = parenEnd;
                                continue;
                            }
                        }
                        else
                        {
                            string canonicalKind;
                            if (KnownMapCallKinds.TryGetValue(dottedName, out canonicalKind))
                            {
                                string argsContent;
                                int parenEnd;
                                if (TryExtractBalancedGroup(stmt, openPos, '(', ')', out argsContent, out parenEnd))
                                {
                                    List<string> argList = SplitArguments(argsContent);
                                    if (argList.Count >= 1)
                                    {
                                        output.Add(new ParsedMapStatement
                                        {
                                            Kind = canonicalKind,
                                            Expression = argList[0]
                                        });
                                    }
                                    i = parenEnd;
                                    continue;
                                }
                            }
                        }
                    }

                    i = Math.Max(i, afterName - 1);
                }
            }
        }

        private static bool MatchKeywordAt(string text, int startIndex, string keyword)
        {
            if (startIndex < 0 || startIndex + keyword.Length > text.Length)
            {
                return false;
            }
            if (string.Compare(text, startIndex, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
            {
                return false;
            }
            int after = startIndex + keyword.Length;
            if (after < text.Length && (char.IsLetterOrDigit(text[after]) || text[after] == '_'))
            {
                return false;
            }
            return true;
        }

        private static bool TryReadDottedIdentifier(string text, int startIndex, out string normalized, out int endIndex)
        {
            normalized = null;
            endIndex = startIndex;
            var sb = new StringBuilder();
            int pos = startIndex;
            int len = text.Length;

            while (pos < len)
            {
                int segStart = pos;
                while (pos < len && (char.IsLetterOrDigit(text[pos]) || text[pos] == '_'))
                {
                    pos++;
                }
                if (pos == segStart)
                {
                    break;
                }
                if (sb.Length > 0)
                {
                    sb.Append('.');
                }
                sb.Append(text, segStart, pos - segStart);
                endIndex = pos;

                int wsEnd = SkipWhitespace(text, pos);
                if (wsEnd < len && text[wsEnd] == '.')
                {
                    pos = SkipWhitespace(text, wsEnd + 1);
                    continue;
                }
                break;
            }

            if (sb.Length == 0)
            {
                return false;
            }
            normalized = sb.ToString();
            return true;
        }

        private static int SkipWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }
            return index;
        }

        private static bool TryExtractBalancedGroup(
            string text,
            int openIndex,
            char openChar,
            char closeChar,
            out string content,
            out int closeIndex)
        {
            content = null;
            closeIndex = -1;
            if (openIndex < 0 || openIndex >= text.Length || text[openIndex] != openChar)
            {
                return false;
            }

            int depth = 1;
            char quote = '\0';
            for (int i = openIndex + 1; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < text.Length && quote == '"')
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
                    if ((c == '\'' || c == '"') && (i == openIndex + 1 || IsQuoteStartBoundary(text[i - 1])))
                    {
                        quote = c;
                    }
                    else if (c == openChar)
                    {
                        depth++;
                    }
                    else if (c == closeChar)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            content = text.Substring(openIndex + 1, i - openIndex - 1);
                            closeIndex = i;
                            return true;
                        }
                    }
                }
            }
            return false;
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
                    ImageExtensions.Contains(BvePathNormalizer.GetExtension(value.TrimEnd('.', ' '))))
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

                // BVE Vehicle Sound keys frequently contain spaces (e.g. "BC Release High", "Open Left", "Close Right").
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string value = Unquote(line.Substring(eq + 1).Trim());
                if (string.IsNullOrWhiteSpace(value)) continue;

                string ext = BvePathNormalizer.GetExtension(value.TrimEnd('.', ' '));
                if (AudioExtensions.Contains(ext) || value.Contains("\\") || value.Contains("/"))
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
                // Text .x files from Japanese BVE addons are often Shift-JIS rather than UTF-8.
                string text = Text.BveEncodingDetector.Decode(bytes).Text;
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

            if (header.StartsWith("xof ", StringComparison.OrdinalIgnoreCase) &&
                (header.IndexOf("bzip", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 header.IndexOf("tzip", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                result.IsBinary = true;
                result.IsCompressed = true;
                return result;
            }

            result.IsBinary = true;
            // First scan length-prefixed DirectX TOKEN_STRING records (handles UTF-8/Shift-JIS, spaces, parens, apostrophes),
            // then run the fast ASCII linear fallback for any non-tokenized strings outside already-matched ranges.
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
            var coveredRanges = new List<Tuple<int, int>>();
            int len = bytes.Length;

            // Pass 1: DirectX binary TOKEN_STRING (0x02, 0x00) + uint32 little-endian length + bytes
            for (int i = 0; i <= len - 10; i++)
            {
                if (bytes[i] != 0x02 || bytes[i + 1] != 0x00)
                {
                    continue;
                }

                uint strLen = (uint)bytes[i + 2] |
                              ((uint)bytes[i + 3] << 8) |
                              ((uint)bytes[i + 4] << 16) |
                              ((uint)bytes[i + 5] << 24);
                if (strLen < 5 || strLen > 260)
                {
                    continue;
                }

                int payloadStart = i + 6;
                int payloadEnd = payloadStart + (int)strLen;
                if (payloadEnd > len)
                {
                    continue;
                }

                if (!IsValidBinaryStringTexturePayload(bytes, payloadStart, payloadEnd))
                {
                    continue;
                }

                var slice = new byte[strLen];
                Buffer.BlockCopy(bytes, payloadStart, slice, 0, (int)strLen);
                string decoded = Text.BveEncodingDetector.Decode(slice).Text.Trim().Replace("\\\\", "\\");
                if (decoded.Length > 0 && ImageExtensions.Contains(BvePathNormalizer.GetExtension(decoded)))
                {
                    if (seen.Add(decoded))
                    {
                        results.Add(decoded);
                    }
                    coveredRanges.Add(Tuple.Create(payloadStart, payloadEnd));
                    i = payloadEnd - 1;
                }
            }

            // Pass 2: Fallback linear ASCII scan (for null-terminated/raw blobs not using TOKEN_STRING)
            for (int i = 1; i < len - 3; i++)
            {
                if (bytes[i] != (byte)'.')
                {
                    continue;
                }

                if (IsOffsetInsideRanges(i, coveredRanges))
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

        private static bool IsValidBinaryStringTexturePayload(byte[] bytes, int start, int end)
        {
            // Must end with a known image extension (ASCII) and contain no control chars or forbidden Windows path chars.
            bool hasExt = false;
            for (int e = 0; e < BinaryTextureExts.Length; e++)
            {
                string ext = BinaryTextureExts[e];
                int extStart = end - ext.Length;
                if (extStart <= start) continue;
                bool match = true;
                for (int k = 0; k < ext.Length; k++)
                {
                    byte b = bytes[extStart + k];
                    if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                    if (b != (byte)ext[k])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    hasExt = true;
                    break;
                }
            }
            if (!hasExt)
            {
                return false;
            }

            for (int p = start; p < end; p++)
            {
                byte b = bytes[p];
                if (b < 0x20 || b == (byte)':' || b == (byte)'*' || b == (byte)'?' ||
                    b == (byte)'"' || b == (byte)'<' || b == (byte)'>' || b == (byte)'|')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsOffsetInsideRanges(int offset, List<Tuple<int, int>> ranges)
        {
            for (int i = 0; i < ranges.Count; i++)
            {
                if (offset >= ranges[i].Item1 && offset < ranges[i].Item2)
                {
                    return true;
                }
            }
            return false;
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
                   b == (byte)'_' || b == (byte)'-' || b == (byte)'.' ||
                   b == (byte)'/' || b == (byte)'\\' || b == (byte)'\'' ||
                   b == (byte)'(' || b == (byte)')';
        }

        public static IList<string> ParseCsvOrB3dModel(string text)
        {
            var paths = new List<string>();
            bool inB3dTextureSection = false;
            foreach (string rawLine in SplitLines(text))
            {
                string line = StripLineComment(rawLine, allowDoubleSlash: true, allowSemicolon: true).Trim();
                if (line.Length == 0) continue;

                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    inB3dTextureSection = string.Equals(line, "[Texture]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                string argsText = null;
                bool requireImageExt = false;
                if (TryStripModelTextureCommand(line, "LoadTexture", out argsText) ||
                    TryStripModelTextureCommand(line, "SetTexture", out argsText))
                {
                    requireImageExt = false;
                }
                else if (inB3dTextureSection && TryStripModelTextureCommand(line, "Load", out argsText))
                {
                    requireImageExt = true;
                }
                else
                {
                    continue;
                }

                // CSV/B3D LoadTexture, SetTexture, and B3D [Texture] Load accept up to 2 textures: DaytimeTexture, NighttimeTexture.
                List<string> args = SplitArguments(argsText);
                int maxArgs = Math.Min(2, args.Count);
                for (int i = 0; i < maxArgs; i++)
                {
                    string value = Unquote(args[i]);
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (requireImageExt && !ImageExtensions.Contains(BvePathNormalizer.GetExtension(value))) continue;
                    paths.Add(value);
                }
            }
            return paths;
        }

        private static bool TryStripModelTextureCommand(string line, string command, out string argsText)
        {
            argsText = null;
            if (line.Length <= command.Length ||
                string.Compare(line, 0, command, 0, command.Length, StringComparison.OrdinalIgnoreCase) != 0)
            {
                return false;
            }
            int pos = command.Length;
            char sep = line[pos];
            if (sep != ',' && !char.IsWhiteSpace(sep))
            {
                return false;
            }
            while (pos < line.Length && char.IsWhiteSpace(line[pos]))
            {
                pos++;
            }
            if (pos < line.Length && line[pos] == ',')
            {
                pos++;
            }
            argsText = line.Substring(pos).Trim();
            return argsText.Length > 0;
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

        private static void AddEvaluatedRef(List<ParsedReference> refs, string expr, IDictionary<string, string> vars, string kind)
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

        private static bool TryEvaluatePathExpression(string expr, IDictionary<string, string> vars, out string value)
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
                    if ((c == '\'' || c == '"') && IsOnlyWhitespace(current))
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
                    if ((c == '\'' || c == '"') && IsOnlyWhitespace(current))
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
                    if ((c == '\'' || c == '"') && (i == 0 || IsQuoteStartBoundary(line[i - 1])))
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

        private static bool CanStartQuote(StringBuilder current)
        {
            return current.Length == 0 || IsQuoteStartBoundary(current[current.Length - 1]);
        }

        private static bool IsOnlyWhitespace(StringBuilder sb)
        {
            for (int i = 0; i < sb.Length; i++)
            {
                if (!char.IsWhiteSpace(sb[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsQuoteStartBoundary(char prev)
        {
            return char.IsWhiteSpace(prev) ||
                   prev == ',' || prev == '(' || prev == '[' ||
                   prev == '=' || prev == '+' || prev == '|' ||
                   prev == ':' || prev == ';';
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
