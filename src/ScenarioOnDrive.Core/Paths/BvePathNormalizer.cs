using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ScenarioOnDrive.Core.Paths
{
    public static class BvePathNormalizer
    {
        public const int MaxPathWarningThreshold = 240;
        public const int WindowsMaxPath = 260;

        private static readonly char[] PathSplitChars = { '\\' };
        private static readonly char[] InvalidSegmentChars = { '\0', ':', '*', '?', '"', '<', '>', '|' };
        private static readonly char[] InvalidFileNameChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

        /// <summary>
        /// Normalizes a virtual Drive path using backslashes without leading/trailing slashes.
        /// Returns null if the path escapes above root or is rooted/absolute.
        /// </summary>
        public static string NormalizeRelativePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            if (IsAlreadyNormalizedRelativePath(path))
            {
                return path;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string candidate = path.Trim().Replace('/', '\\');

            // Reject Windows drive letters, UNC paths, and rooted paths.
            if (candidate.StartsWith("\\") ||
                (candidate.Length >= 2 && char.IsLetter(candidate[0]) && candidate[1] == ':'))
            {
                return null;
            }

            string[] rawParts = candidate.Split(PathSplitChars, StringSplitOptions.RemoveEmptyEntries);
            var stack = new List<string>(rawParts.Length);
            foreach (string raw in rawParts)
            {
                string part = raw.TrimEnd(' ');
                if (part.Length == 0 || part == ".")
                {
                    continue;
                }
                if (part == "..")
                {
                    if (stack.Count == 0)
                    {
                        // Escapes above virtual root.
                        return null;
                    }
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                // Win32 strips trailing spaces and dots from file/folder names (e.g. "prs_low.png." -> "prs_low.png").
                part = part.TrimEnd('.', ' ');
                if (part.Length == 0)
                {
                    continue;
                }
                if (ContainsInvalidSegmentChars(part))
                {
                    return null;
                }
                stack.Add(part);
            }

            return stack.Count == 0 ? string.Empty : string.Join("\\", stack);
        }

        private static bool IsAlreadyNormalizedRelativePath(string path)
        {
            int len = path.Length;
            if (char.IsWhiteSpace(path[0]) || char.IsWhiteSpace(path[len - 1]))
            {
                return false;
            }
            if (path[0] == '\\' || path[len - 1] == '\\')
            {
                return false;
            }

            int segStart = 0;
            for (int i = 0; i <= len; i++)
            {
                char c = i < len ? path[i] : '\\';
                if (c == '\\')
                {
                    int segLen = i - segStart;
                    if (segLen == 0)
                    {
                        return false; // double backslash
                    }
                    if (path[i - 1] == ' ' || path[i - 1] == '.')
                    {
                        return false; // trailing space or dot in segment
                    }
                    if (segLen == 1 && path[segStart] == '.')
                    {
                        return false;
                    }
                    if (segLen == 2 && path[segStart] == '.' && path[segStart + 1] == '.')
                    {
                        return false;
                    }
                    segStart = i + 1;
                    continue;
                }
                if (c == '/' || c < 32 || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Resolves a relative reference path against the directory containing a referencing virtual file.
        /// Returns false if the reference is invalid, absolute, or escapes above the virtual root.
        /// </summary>
        public static bool TryResolveRelative(string baseFileVirtualPath, string referencePath, out string resolvedPath)
        {
            resolvedPath = null;
            if (string.IsNullOrWhiteSpace(referencePath))
            {
                return false;
            }

            string baseDir = GetDirectoryName(baseFileVirtualPath);
            string trimmedRef = referencePath.Trim().Replace('/', '\\');
            if (trimmedRef.StartsWith("\\") ||
                (trimmedRef.Length >= 2 && char.IsLetter(trimmedRef[0]) && trimmedRef[1] == ':'))
            {
                return false;
            }

            string combined = string.IsNullOrEmpty(baseDir) ? trimmedRef : baseDir + "\\" + trimmedRef;
            string normalized = NormalizeRelativePath(combined);
            if (string.IsNullOrEmpty(normalized))
            {
                return false;
            }

            resolvedPath = normalized;
            return true;
        }

        public static string Combine(string left, string right)
        {
            if (string.IsNullOrEmpty(left))
            {
                return NormalizeRelativePath(right) ?? string.Empty;
            }
            if (string.IsNullOrEmpty(right))
            {
                return NormalizeRelativePath(left) ?? string.Empty;
            }
            return NormalizeRelativePath(left.Replace('/', '\\') + "\\" + right.Replace('/', '\\'));
        }

        public static string GetDirectoryName(string virtualPath)
        {
            if (string.IsNullOrEmpty(virtualPath))
            {
                return string.Empty;
            }
            string normalized = (virtualPath.IndexOf('/') >= 0 || virtualPath[0] == '\\' || virtualPath[virtualPath.Length - 1] == '\\')
                ? virtualPath.Replace('/', '\\').Trim('\\')
                : virtualPath;
            int idx = normalized.LastIndexOf('\\');
            return idx < 0 ? string.Empty : normalized.Substring(0, idx);
        }

        public static string GetFileName(string virtualPath)
        {
            if (string.IsNullOrEmpty(virtualPath))
            {
                return string.Empty;
            }
            string normalized = (virtualPath.IndexOf('/') >= 0 || virtualPath[0] == '\\' || virtualPath[virtualPath.Length - 1] == '\\')
                ? virtualPath.Replace('/', '\\').Trim('\\')
                : virtualPath;
            int idx = normalized.LastIndexOf('\\');
            return idx < 0 ? normalized : normalized.Substring(idx + 1);
        }

        public static string GetFileNameWithoutExtension(string virtualPath)
        {
            string fileName = GetFileName(virtualPath);
            int dot = fileName.LastIndexOf('.');
            return dot <= 0 ? fileName : fileName.Substring(0, dot);
        }

        public static string GetExtension(string virtualPath)
        {
            string fileName = GetFileName(virtualPath);
            if (fileName != "." && fileName != "..")
            {
                fileName = fileName.TrimEnd('.', ' ');
            }
            int dot = fileName.LastIndexOf('.');
            return dot < 0 ? string.Empty : fileName.Substring(dot).ToLowerInvariant();
        }

        public static bool IsSubPathOf(string candidatePath, string parentFolderPath)
        {
            if (string.IsNullOrEmpty(candidatePath))
            {
                return false;
            }
            string normCandidate = candidatePath.Replace('/', '\\').Trim('\\');
            if (string.IsNullOrEmpty(parentFolderPath))
            {
                return true;
            }
            string normParent = parentFolderPath.Replace('/', '\\').Trim('\\');
            if (string.Equals(normCandidate, normParent, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return normCandidate.StartsWith(normParent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Safely maps a normalized virtual Drive path under a local root directory,
        /// guaranteeing the result never escapes localRoot.
        /// </summary>
        public static string MapToLocalPath(string localRoot, string virtualPath)
        {
            if (string.IsNullOrWhiteSpace(localRoot))
            {
                throw new ArgumentException("Local root must not be empty.", nameof(localRoot));
            }
            string normalized = NormalizeRelativePath(virtualPath);
            if (string.IsNullOrEmpty(normalized))
            {
                throw new InvalidOperationException("Invalid or escaping virtual path: " + virtualPath);
            }

            string fullRoot = Path.GetFullPath(localRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string osRelative = normalized.Replace('\\', Path.DirectorySeparatorChar);
            string combined = Path.GetFullPath(Path.Combine(fullRoot, osRelative));

            string rootPrefix = fullRoot + Path.DirectorySeparatorChar;
            if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Resolved local path escapes cache root: " + virtualPath);
            }

            return combined;
        }

        public static string SanitizeSegmentForWindows(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "_";
            }

            string result = name;
            if (name.IndexOfAny(InvalidFileNameChars) >= 0)
            {
                char[] chars = name.ToCharArray();
                for (int i = 0; i < chars.Length; i++)
                {
                    char c = chars[i];
                    if (c == '<' || c == '>' || c == ':' || c == '"' || c == '/' || c == '\\' || c == '|' || c == '?' || c == '*')
                    {
                        chars[i] = '_';
                    }
                }
                result = new string(chars);
            }

            char last = result[result.Length - 1];
            if (last == '.' || last == ' ')
            {
                result = result.TrimEnd('.', ' ');
            }
            return result.Length == 0 ? "_" : result;
        }

        public static bool IsLikelyMaxPathRisk(string localFullPath)
        {
            return !string.IsNullOrEmpty(localFullPath) && localFullPath.Length >= MaxPathWarningThreshold;
        }

        private static bool ContainsInvalidSegmentChars(string segment)
        {
            if (segment.IndexOfAny(InvalidSegmentChars) >= 0)
            {
                return true;
            }
            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] < 32)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
