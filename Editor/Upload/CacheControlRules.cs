using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    /// <summary>A Cache-Control for files whose name matches <see cref="file"/>, instead of the defaults.</summary>
    [Serializable]
    public class CacheControlOverride
    {
        [Tooltip("File name, with * for any text, e.g. settings.json, *.json or ui_main_*.bundle. Case is ignored.")]
        public string file;

        [Tooltip("Cache-Control for matching files. Empty sends no Cache-Control header.")]
        public string cacheControl;

        public CacheControlOverride()
        {
        }

        public CacheControlOverride(string file, string cacheControl)
        {
            this.file = file;
            this.cacheControl = cacheControl;
        }
    }

    /// <summary>
    /// Chooses each file's Cache-Control: the first matching <see cref="CacheControlOverride"/>, otherwise the
    /// default for its kind (long for content-hashed bundles, the catalog value for everything else).
    /// </summary>
    public static class CacheControlRules
    {
        // Bundle Naming Mode "Append Hash": name_<content hash>.bundle
        private static readonly Regex ContentHash = new("_[0-9a-f]{32}(?=\\.)", RegexOptions.CultureInvariant);
        private static readonly Regex MaxAge = new("(?:max-age|s-maxage)\\s*=\\s*(\\d+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        // Names a catalog or its hash can have, to warn about overrides that would match them.
        private static readonly string[] CatalogNames =
        {
            "catalog.json", "catalog.hash", "catalog.bin",
            "catalog_1.0.0.json", "catalog_1.0.0.hash", "catalog_1.0.0.bin"
        };

        /// <summary>True when the file name matches the pattern: * matches any text, and case is ignored.</summary>
        public static bool Matches(string pattern, string path)
        {
            return !string.IsNullOrWhiteSpace(pattern) && ToRegex(pattern).IsMatch(Path.GetFileName(path ?? ""));
        }

        /// <summary>
        /// A function that gives each file's Cache-Control. The overrides are read once, so later edits to
        /// them don't change it.
        /// </summary>
        public static Func<string, string> CreateResolver(
            IEnumerable<CacheControlOverride> overrides, string catalogCacheControl, string contentCacheControl)
        {
            var rules = (overrides ?? Enumerable.Empty<CacheControlOverride>())
                .Where(rule => rule != null && !string.IsNullOrWhiteSpace(rule.file))
                .Select(rule => (Pattern: ToRegex(rule.file), CacheControl: rule.cacheControl?.Trim() ?? ""))
                .ToList();

            return path =>
            {
                var name = Path.GetFileName(path ?? "");

                foreach (var rule in rules)
                {
                    if (rule.Pattern.IsMatch(name))
                        return rule.CacheControl;
                }

                return GetDefault(path, catalogCacheControl, contentCacheControl);
            };
        }

        /// <summary>The Cache-Control a file gets without overrides.</summary>
        public static string GetDefault(string path, string catalogCacheControl, string contentCacheControl)
        {
            return S3Uploader.IsContentHashedFile(path) ? contentCacheControl : catalogCacheControl;
        }

        /// <summary>
        /// An override pattern for a file picked from a build. A content hash or a catalog's version becomes *,
        /// so the pattern still matches after the next build changes them:
        /// ui_main_&lt;hash&gt;.bundle gives ui_main_*.bundle, and catalog_1.2.0.json gives catalog_*.json.
        /// </summary>
        public static string ToPattern(string fileName)
        {
            var name = Path.GetFileName(fileName ?? "");

            if (S3Uploader.IsCatalogFile(name) && name.StartsWith("catalog_", StringComparison.OrdinalIgnoreCase))
                return "catalog_*" + Path.GetExtension(name);

            return ContentHash.Replace(name, "_*");
        }

        /// <summary>True when the pattern would match a catalog or .hash file.</summary>
        public static bool MatchesCatalogs(string pattern)
        {
            return !string.IsNullOrWhiteSpace(pattern) && CatalogNames.Any(name => Matches(pattern, name));
        }

        /// <summary>
        /// True when the value lets caches keep a file for more than 5 minutes: immutable, or a max-age or
        /// s-maxage above 300 seconds, without no-cache or no-store.
        /// </summary>
        public static bool IsLongCache(string cacheControl)
        {
            if (string.IsNullOrWhiteSpace(cacheControl))
                return false;

            var value = cacheControl.ToLowerInvariant();

            if (value.Contains("no-cache") || value.Contains("no-store"))
                return false;

            return value.Contains("immutable") ||
                   MaxAge.Matches(value).Cast<Match>().Any(match => long.TryParse(match.Groups[1].Value, out var seconds) && seconds > 300);
        }

        private static Regex ToRegex(string pattern)
        {
            var body = Regex.Escape(pattern.Trim()).Replace("\\*", ".*");
            return new Regex("^" + body + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        }
    }
}
