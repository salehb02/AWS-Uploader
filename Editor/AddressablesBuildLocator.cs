using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// Finds Addressables builds laid out as ServerData/&lt;buildFolder&gt;/&lt;version&gt;/&lt;platform&gt;.
    /// </summary>
    public static class AddressablesBuildLocator
    {
        public static string ServerDataFolder =>
            Path.GetFullPath(Path.Combine(Directory.GetParent(Application.dataPath).FullName, "ServerData"));

        public static string ActivePlatform => EditorUserBuildSettings.activeBuildTarget.ToString();

        /// <summary>Resolves ServerData/&lt;buildFolder&gt;, the folder that holds version folders.</summary>
        public static bool TryGetBuildsFolder(string buildFolder, out string root, out string error)
        {
            root = null;
            error = null;

            if (string.IsNullOrWhiteSpace(buildFolder))
            {
                error = "Build folder is not set. Choose the folder inside ServerData that holds your version folders.";
                return false;
            }

            var serverData = ServerDataFolder;
            var candidate = Path.GetFullPath(Path.Combine(serverData, buildFolder));

            if (!candidate.StartsWith(serverData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Build folder must be inside the project's ServerData folder.";
                return false;
            }

            if (!Directory.Exists(candidate))
            {
                error = $"Folder not found: {candidate}\nBuild Addressables first, or check the build folder setting.";
                return false;
            }

            root = candidate;
            return true;
        }

        /// <summary>Version folder names, newest first.</summary>
        public static string[] GetVersions(string buildsFolder)
        {
            if (string.IsNullOrEmpty(buildsFolder) || !Directory.Exists(buildsFolder))
                return Array.Empty<string>();

            return Directory.GetDirectories(buildsFolder)
                .OrderByDescending(path => ParseVersion(Path.GetFileName(path)))
                .ThenByDescending(Directory.GetLastWriteTimeUtc)
                .Select(Path.GetFileName)
                .ToArray();
        }

        /// <summary>Platform folder names inside a version folder, with the active build target first.</summary>
        public static string[] GetPlatforms(string buildsFolder, string version)
        {
            if (string.IsNullOrEmpty(version))
                return Array.Empty<string>();

            var versionFolder = Path.Combine(buildsFolder, version);

            if (!Directory.Exists(versionFolder))
                return Array.Empty<string>();

            var active = ActivePlatform;

            return Directory.GetDirectories(versionFolder)
                .Select(Path.GetFileName)
                .OrderBy(name => string.Equals(name, active, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>Converts an absolute folder to a path relative to ServerData.</summary>
        public static bool TryMakeRelativeToServerData(string absoluteFolder, out string relative)
        {
            relative = null;

            if (string.IsNullOrEmpty(absoluteFolder))
                return false;

            var serverData = ServerDataFolder;
            var full = Path.GetFullPath(absoluteFolder);

            if (!full.StartsWith(serverData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            relative = Path.GetRelativePath(serverData, full).Replace("\\", "/");
            return true;
        }

        private static Version ParseVersion(string name)
        {
            if (Version.TryParse(name, out var version))
                return version;

            return int.TryParse(name, out var major) && major >= 0 ? new Version(major, 0) : new Version(0, 0);
        }
    }
}
