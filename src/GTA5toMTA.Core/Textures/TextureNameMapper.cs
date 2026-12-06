using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GTA5toMTA.Core.Textures
{
    public sealed class TextureNameMapper
    {
        public const int MaxTextureNameLength = 31;

        private readonly Dictionary<string, string> _originalToNormalized =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _usedNames =
            new HashSet<string>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, string> Mappings => _originalToNormalized;

        public string RegisterOrGet(string rawName, out bool wasRenamed)
        {
            string key = (rawName ?? string.Empty).Trim();
            if (_originalToNormalized.TryGetValue(key, out string existing))
            {
                wasRenamed = !string.Equals(key, existing, StringComparison.Ordinal);
                return existing;
            }

            string sanitized = SanitizeBaseName(key);
            string candidate = Truncate(sanitized, MaxTextureNameLength);

            int suffixIndex = 1;
            while (!_usedNames.Add(candidate))
            {
                string suffix = $"_{suffixIndex++}";
                int maxBase = Math.Max(1, MaxTextureNameLength - suffix.Length);
                candidate = Truncate(sanitized, maxBase) + suffix;
            }

            _originalToNormalized[key] = candidate;
            wasRenamed = !string.Equals(key, candidate, StringComparison.Ordinal);
            return candidate;
        }

        public string ResolveForDff(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
            string key = rawName.Trim();
            if (_originalToNormalized.TryGetValue(key, out string mapped))
                return mapped;

            // Even if not present in the TXD, enforce lowercase <= 31-char rule consistently
            return Truncate(SanitizeBaseName(key), MaxTextureNameLength);
        }

        public static string SanitizeBaseName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "tex";
            string noExt = Path.GetFileNameWithoutExtension(raw.Trim());
            if (string.IsNullOrWhiteSpace(noExt)) noExt = raw.Trim();

            var sb = new StringBuilder(noExt.Length);
            foreach (char ch in noExt.ToLowerInvariant())
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-')
                    sb.Append(ch);
                else
                    sb.Append('_');
            }
            string s = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(s) ? "tex" : s;
        }

        private static string Truncate(string s, int maxLen) =>
            s.Length <= maxLen ? s : s.Substring(0, maxLen);

        public static string NormalizeName(string raw) =>
            Truncate(SanitizeBaseName(raw), MaxTextureNameLength);
    }
}
