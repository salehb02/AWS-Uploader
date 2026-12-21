using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if DEVDUDE_ADDRESSABLES
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
#endif

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// A remote content folder of an Addressables profile: where the build writes it and where the game
    /// loads it from.
    /// </summary>
    public sealed class RemoteContentPath
    {
        /// <summary>The remote catalog or group(s) that use this path, for messages.</summary>
        public string Owner;

        /// <summary>Absolute local folder.</summary>
        public string BuildPath;

        /// <summary>Load path as the editor evaluates it. Runtime variables in braces stay as they are.</summary>
        public string LoadPath;
    }

    /// <summary>
    /// Reads the project's Addressables profiles, checks them against the upload path, and builds content.
    /// Needs the Addressables package (1.21 or newer); without it <see cref="IsAvailable"/> is false.
    /// </summary>
    public static class AddressablesProfile
    {
        /// <summary>Content update builds need this file, so a clean build keeps it.</summary>
        public const string ContentStateFileName = "addressables_content_state.bin";

        /// <summary>
        /// Checks that files built to each remote path upload to the key the game loads them from. A build
        /// path of &lt;builds&gt;/1.2.0/Android uploads to &lt;remote folder&gt;/1.2.0/Android, so its load
        /// path must end with that. Returns one sentence per problem.
        /// </summary>
        public static List<string> FindLoadPathProblems(
            IEnumerable<RemoteContentPath> paths, string buildsFolder, string remoteFolder)
        {
            var problems = new List<string>();

            foreach (var path in paths)
            {
                if (!AddressablesBuildLocator.TryGetVersionAndPlatform(buildsFolder, path.BuildPath, out _, out _, out var relative))
                {
                    problems.Add($"{path.Owner} builds to {DisplayPath(path.BuildPath)}, not to a <version>/<platform> " +
                                 "folder inside the Build Folder, so it is not uploaded.");
                    continue;
                }

                var key = S3Uploader.CombineKey(remoteFolder, relative);

                if (!LoadPathEndsWith(path.LoadPath, key))
                    problems.Add($"{path.Owner} loads from {path.LoadPath}, but its files upload to {key}.");
            }

            return problems;
        }

        /// <summary>
        /// The version and platform folders the profile's remote content builds to: the first remote path
        /// that is a &lt;version&gt;/&lt;platform&gt; folder inside the builds folder.
        /// </summary>
        public static bool TryGetBuiltVersion(IEnumerable<RemoteContentPath> paths, string buildsFolder,
            out string version, out string platform)
        {
            foreach (var path in paths)
            {
                if (AddressablesBuildLocator.TryGetVersionAndPlatform(buildsFolder, path.BuildPath, out version, out platform, out _))
                    return true;
            }

            version = null;
            platform = null;
            return false;
        }

        /// <summary>The remote build folders inside ServerData, the only ones a clean build empties.</summary>
        public static List<string> GetFoldersToClean(IEnumerable<RemoteContentPath> paths)
        {
            var serverData = AddressablesBuildLocator.ServerDataFolder;

            return paths
                .Select(path => path.BuildPath)
                .Where(folder => AddressablesBuildLocator.IsInside(folder, serverData))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>A path relative to the project folder when it is inside it, for messages.</summary>
        public static string DisplayPath(string path)
        {
            var project = AddressablesBuildLocator.ProjectFolder;

            return AddressablesBuildLocator.IsInside(path, project)
                ? Path.GetRelativePath(project, path).Replace("\\", "/")
                : path;
        }

        private static bool LoadPathEndsWith(string loadPath, string key)
        {
            if (string.IsNullOrEmpty(key))
                return true;

            var path = loadPath ?? "";
            var query = path.IndexOfAny(new[] { '?', '#' });

            if (query >= 0)
                path = path.Substring(0, query);

            path = Uri.UnescapeDataString(path).Replace('\\', '/').TrimEnd('/');

            return path == key || path.EndsWith("/" + key, StringComparison.Ordinal);
        }

        private static bool TryGetFullPath(string path, out string fullPath)
        {
            fullPath = null;

            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                fullPath = Path.GetFullPath(Path.Combine(AddressablesBuildLocator.ProjectFolder, path));
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException ||
                                              exception is PathTooLongException)
            {
                // A path with characters left over from an unknown profile variable.
                return false;
            }
        }

#if DEVDUDE_ADDRESSABLES
        private static AddressableAssetSettings Settings => AddressableAssetSettingsDefaultObject.Settings;

        /// <summary>The project has Addressables settings.</summary>
        public static bool IsAvailable => Settings != null;

        public static string ActiveProfileId
        {
            get
            {
                var settings = Settings;
                return settings == null ? null : settings.activeProfileId;
            }
        }

        public static string[] GetProfileNames()
        {
            var settings = Settings;
            return settings == null ? Array.Empty<string>() : settings.profileSettings.GetAllProfileNames().ToArray();
        }

        public static string GetProfileId(string name)
        {
            var settings = Settings;
            return settings == null || string.IsNullOrEmpty(name) ? null : settings.profileSettings.GetProfileId(name);
        }

        public static string GetProfileName(string profileId)
        {
            var settings = Settings;
            return settings == null || string.IsNullOrEmpty(profileId) ? null : settings.profileSettings.GetProfileName(profileId);
        }

        /// <summary>
        /// The remote catalog and remote groups of a profile: those that build into ServerData or load
        /// from http(s). Paths are evaluated for the active build target.
        /// </summary>
        public static List<RemoteContentPath> GetRemotePaths(string profileId)
        {
            var settings = Settings;

            if (settings == null || string.IsNullOrEmpty(profileId))
                return new List<RemoteContentPath>();

            var profiles = settings.profileSettings;
            var found = new List<(string Owner, string Build, string Load)>();

            if (settings.BuildRemoteCatalog)
            {
                found.Add(("The remote catalog",
                    Evaluate(profiles, profileId, settings.RemoteCatalogBuildPath),
                    Evaluate(profiles, profileId, settings.RemoteCatalogLoadPath)));
            }

            foreach (var group in settings.groups)
            {
                var schema = group != null ? group.GetSchema<BundledAssetGroupSchema>() : null;

                if (schema != null && schema.IncludeInBuild)
                {
                    found.Add(($"Group '{group.Name}'",
                        Evaluate(profiles, profileId, schema.BuildPath),
                        Evaluate(profiles, profileId, schema.LoadPath)));
                }
            }

            var serverData = AddressablesBuildLocator.ServerDataFolder;
            var paths = new List<RemoteContentPath>();

            foreach (var same in found
                         .Where(item => !string.IsNullOrEmpty(item.Load))
                         .Select(item => (item.Owner, Build: TryGetFullPath(item.Build, out var full) ? full : null, item.Load))
                         .Where(item => item.Build != null &&
                                        (AddressablesBuildLocator.IsInside(item.Build, serverData) || IsWebUrl(item.Load)))
                         .GroupBy(item => (Build: item.Build.ToLowerInvariant(), item.Load)))
            {
                var first = same.First();
                var count = same.Count();

                paths.Add(new RemoteContentPath
                {
                    Owner = count == 1 ? first.Owner : $"{first.Owner} and {count - 1} more",
                    BuildPath = first.Build,
                    LoadPath = first.Load
                });
            }

            return paths;
        }

        /// <summary>
        /// Clean build: deletes the files in the given folders that are inside ServerData (keeping
        /// <see cref="ContentStateFileName"/>), then builds the profile's Addressables content for the
        /// active build target. The previously active profile is restored afterwards.
        /// </summary>
        public static bool BuildContent(string profileId, IEnumerable<string> foldersToEmpty, out string error)
        {
            var settings = Settings;

            if (settings == null)
            {
                error = "This project has no Addressables settings.";
                return false;
            }

            var serverData = AddressablesBuildLocator.ServerDataFolder;

            foreach (var folder in foldersToEmpty)
            {
                // Only inside ServerData, so an odd build path can never delete anything else.
                if (!AddressablesBuildLocator.IsInside(folder, serverData) || !Directory.Exists(folder))
                    continue;

                foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    if (!string.Equals(Path.GetFileName(file), ContentStateFileName, StringComparison.OrdinalIgnoreCase))
                        File.Delete(file);
                }
            }

            var active = settings.activeProfileId;

            try
            {
                if (!string.IsNullOrEmpty(profileId) && profileId != active)
                    settings.activeProfileId = profileId;

                AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult result);
                error = result?.Error;
                return string.IsNullOrEmpty(error);
            }
            finally
            {
                if (settings.activeProfileId != active)
                    settings.activeProfileId = active;
            }
        }

        // ProfileValueReference.GetValue(profileSettings, profileId) is not public in every Addressables
        // version, so this does the same with public calls: the id is a variable's GUID or a custom value.
        private static string Evaluate(AddressableAssetProfileSettings profiles, string profileId, ProfileValueReference reference)
        {
            var value = reference?.Id;

            if (string.IsNullOrEmpty(value))
                return null;

            if (Guid.TryParse(value, out _))
                value = profiles.GetValueById(profileId, value);

            return value == null ? null : profiles.EvaluateString(profileId, value);
        }

        private static bool IsWebUrl(string path)
        {
            return path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }
#else
        public static bool IsAvailable => false;

        public static string ActiveProfileId => null;

        public static string[] GetProfileNames() => Array.Empty<string>();

        public static string GetProfileId(string name) => null;

        public static string GetProfileName(string profileId) => null;

        public static List<RemoteContentPath> GetRemotePaths(string profileId) => new List<RemoteContentPath>();

        public static bool BuildContent(string profileId, IEnumerable<string> foldersToEmpty, out string error)
        {
            error = "The Addressables package is not installed.";
            return false;
        }
#endif
    }
}
