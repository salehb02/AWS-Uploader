using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// Uploads from CI or a build script:
    /// <c>-executeMethod DevDude.AddressablesUploader.CommandLineUploader.Upload</c>. Keys come from the
    /// environment variables named by <see cref="SecretStore.EnvironmentVariable"/>. In batch mode the editor
    /// exits with code 1 when anything fails. The options are listed in the README.
    /// </summary>
    public static class CommandLineUploader
    {
        private const string LogPrefix = "[Addressables Uploader] ";

        /// <summary>Entry point for -executeMethod. Reads the options from the command line.</summary>
        public static void Upload()
        {
            try
            {
                Run(Environment.GetCommandLineArgs());
            }
            catch (Exception exception)
            {
                Debug.LogError(LogPrefix + exception.Message);

                if (Application.isBatchMode)
                    EditorApplication.Exit(1);
            }
        }

        /// <summary>
        /// Builds (with -uploadBuild), compares and uploads, with command-line style options.
        /// Throws when anything fails. Blocks until the upload is done.
        /// </summary>
        public static void Run(IReadOnlyList<string> args)
        {
            var settings = FindSettings(Option(args, "-uploadSettings"));
            var profileId = FindProfile(Option(args, "-uploadProfile"));
            string builtVersion = null;
            string builtPlatform = null;

            if (HasFlag(args, "-uploadBuild"))
                Build(settings, profileId, out builtVersion, out builtPlatform);

            if (!AddressablesBuildLocator.TryGetBuildsFolder(settings.buildFolder, out var buildsFolder, out var error))
                throw new InvalidOperationException(error);

            var version = Option(args, "-uploadVersion") ?? builtVersion ??
                          AddressablesBuildLocator.GetVersions(buildsFolder).FirstOrDefault() ??
                          throw new InvalidOperationException(
                              $"No builds in {AddressablesProfile.DisplayPath(buildsFolder)}. Build Addressables first, or pass -uploadBuild.");

            // The active build target, not the first folder found: CI sets it with -buildTarget.
            var platform = Option(args, "-uploadPlatform") ?? builtPlatform ?? AddressablesBuildLocator.ActivePlatform;
            var localFolder = Path.Combine(buildsFolder, version, platform);

            if (!Directory.Exists(localFolder))
            {
                throw new DirectoryNotFoundException(
                    $"No build in {AddressablesProfile.DisplayPath(localFolder)}. Check -uploadVersion and -uploadPlatform.");
            }

            CheckProfile(args, settings, profileId, buildsFolder);
            CheckSettings(settings);

            var options = settings.CreateUploadOptions(localFolder, version, platform, includeCdnPurger: true);

            // Nobody confirms in CI, so deleting needs the flag; the asset's setting is for the window.
            options.DeleteRemoteOnlyFiles = HasFlag(args, "-uploadDeleteRemoteOnly");

            Debug.Log($"{LogPrefix}Uploading {AddressablesProfile.DisplayPath(localFolder)} to {settings.bucket}/{options.RemotePath}.");

            using var uploader = new S3Uploader(options);

            // On a worker thread, so the uploader's awaits never wait for this blocked main thread.
            Task.Run(async () =>
            {
                var plan = await uploader.CreatePlanAsync();

                if (!plan.HasChanges)
                {
                    Debug.Log($"{LogPrefix}Up to date: {plan.Unchanged.Count} file(s) already in the bucket" +
                              (plan.RemoteOnly.Count > 0 ? $", {plan.RemoteOnly.Count} remote-only file(s) kept." : "."));
                    return;
                }

                await uploader.UploadAsync(plan);
            }).GetAwaiter().GetResult();
        }

        private static UploaderSettings FindSettings(string path)
        {
            if (path != null)
            {
                var settings = AssetDatabase.LoadAssetAtPath<UploaderSettings>(path);
                return settings != null ? settings : throw new ArgumentException($"No uploader settings asset at {path}.");
            }

            var paths = AssetDatabase.FindAssets("t:" + nameof(UploaderSettings))
                .Select(AssetDatabase.GUIDToAssetPath)
                .ToList();

            if (paths.Count == 1)
                return AssetDatabase.LoadAssetAtPath<UploaderSettings>(paths[0]);

            throw new InvalidOperationException(paths.Count == 0
                ? "This project has no uploader settings asset."
                : $"This project has {paths.Count} uploader settings assets. Choose one with -uploadSettings:\n  " +
                  string.Join("\n  ", paths));
        }

        /// <summary>The named profile, or the active one. Null without Addressables settings.</summary>
        private static string FindProfile(string name)
        {
            if (name == null)
                return AddressablesProfile.ActiveProfileId;

            if (!AddressablesProfile.IsAvailable)
                throw new InvalidOperationException("-uploadProfile needs Addressables settings in the project.");

            var profileId = AddressablesProfile.GetProfileId(name);

            return string.IsNullOrEmpty(profileId)
                ? throw new ArgumentException($"There is no Addressables profile named '{name}'.")
                : profileId;
        }

        private static void Build(UploaderSettings settings, string profileId, out string version, out string platform)
        {
            if (!AddressablesProfile.IsAvailable)
                throw new InvalidOperationException("-uploadBuild needs Addressables settings in the project.");

            var paths = AddressablesProfile.GetRemotePaths(profileId);

            Debug.Log($"{LogPrefix}Building Addressables content " +
                      $"({AddressablesProfile.GetProfileName(profileId)}, {AddressablesBuildLocator.ActivePlatform}).");

            if (!AddressablesProfile.BuildContent(profileId, AddressablesProfile.GetFoldersToClean(paths), out var error))
                throw new InvalidOperationException("Content build failed: " + error);

            version = null;
            platform = null;

            if (AddressablesBuildLocator.TryGetBuildsFolder(settings.buildFolder, out var buildsFolder, out _))
                AddressablesProfile.TryGetBuiltVersion(paths, buildsFolder, out version, out platform);
        }

        /// <summary>Fails when the profile loads from somewhere else, unless -uploadSkipProfileCheck.</summary>
        private static void CheckProfile(IReadOnlyList<string> args, UploaderSettings settings, string profileId, string buildsFolder)
        {
            if (!AddressablesProfile.IsAvailable)
                return;

            var paths = AddressablesProfile.GetRemotePaths(profileId);

            if (paths.Count == 0)
            {
                Debug.LogWarning($"{LogPrefix}Profile '{AddressablesProfile.GetProfileName(profileId)}' has no remote groups.");
                return;
            }

            var problems = AddressablesProfile.FindLoadPathProblems(paths, buildsFolder, settings.remoteFolder);

            if (problems.Count == 0)
                return;

            var message = "The Addressables profile doesn't match the upload path:\n  " + string.Join("\n  ", problems);

            if (!HasFlag(args, "-uploadSkipProfileCheck"))
                throw new InvalidOperationException(message + "\nFix it, or pass -uploadSkipProfileCheck to upload anyway.");

            Debug.LogWarning(LogPrefix + message);
        }

        private static void CheckSettings(UploaderSettings settings)
        {
            var problems = settings.GetProblems();

            if (problems.Count == 0)
                return;

            var keys = new List<SecretKind> { SecretKind.S3AccessKey, SecretKind.S3SecretKey };

            if (settings.UsesArvanCdn)
                keys.Add(SecretKind.ArvanApiKey);

            var missing = keys
                .Where(kind => !SecretStore.Has(settings, kind))
                .Select(SecretStore.EnvironmentVariable)
                .ToList();

            throw new InvalidOperationException(
                $"{AssetDatabase.GetAssetPath(settings)} is incomplete:\n  " + string.Join("\n  ", problems) +
                (missing.Count > 0 ? "\nSet the keys with these environment variables: " + string.Join(", ", missing) + "." : ""));
        }

        /// <summary>The value after the option, or null when the option is absent.</summary>
        private static string Option(IReadOnlyList<string> args, string name)
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (i + 1 >= args.Count || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    throw new ArgumentException($"{name} needs a value.");

                return args[i + 1];
            }

            return null;
        }

        private static bool HasFlag(IReadOnlyList<string> args, string name)
        {
            return args.Any(arg => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
