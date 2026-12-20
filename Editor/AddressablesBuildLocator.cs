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
        public static string ProjectFolder => Directory.GetParent(Application.dataPath).FullName;

        public static string ServerDataFolder => Path.GetFullPath(Path.Combine(ProjectFolder, "ServerData"));

        public static string ActivePlatform => EditorUserBuildSettings.activeBuildTarget.ToString();

        /// <summary>True when the path is strictly inside the folder. Both must be absolute.</summary>
        public static bool IsInside(string path, string folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder))
                return false;

            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;

            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Splits a folder inside the builds folder into its version and platform folder names, e.g.
        /// &lt;builds&gt;/1.2.0/Android/Extra gives 1.2.0, Android and the relative path 1.2.0/Android/Extra.
        /// False when the folder is not at least &lt;version&gt;/&lt;platform&gt; deep inside the builds folder.
        /// </summary>
        public static bool TryGetVersionAndPlatform(string buildsFolder, string folder,
            out string version, out string platform, out string relativePath)
        {
            version = null;
            platform = null;
            relativePath = null;

            if (!IsInside(folder, buildsFolder))
                return false;

            var parts = Path.GetRelativePath(Path.GetFullPath(buildsFolder), Path.GetFullPath(folder))
                .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2)
                return false;

            version = parts[0];
            platform = parts[1];
            relativePath = string.Join("/", parts);
            return true;
        }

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

            if (!IsInside(candidate, serverData))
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
