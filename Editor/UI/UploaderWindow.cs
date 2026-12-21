using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// Tools > DevDude > Addressables Uploader: pick a build, compare it with the bucket, upload the changes.
    /// </summary>
    public class UploaderWindow : EditorWindow
    {
        // Kept from earlier versions so the selected settings survive the rename.
        private const string SettingsPrefKey = "AWSUploader.Settings";
        private const int MaxLogLength = 30000;
        private const int MaxListedFiles = 300;
        private const int MaxListedLoadPaths = 5;

        private enum FileAction
        {
            Upload,
            Delete,
            Keep
        }

        [SerializeField] private UploaderSettings _settings;
        [SerializeField] private string _version;
        [SerializeField] private string _platform;
        [SerializeField] private string _profileId;
        [SerializeField] private bool _showLog;

        // Builds found in ServerData
        [NonSerialized] private string _buildFolderSetting;
        [NonSerialized] private string _buildsFolder;
        [NonSerialized] private string _buildError;
        [NonSerialized] private string[] _versions = Array.Empty<string>();
        [NonSerialized] private string[] _platforms = Array.Empty<string>();

        // Addressables profile check
        [NonSerialized] private string _profileCheckKey;
        [NonSerialized] private List<RemoteContentPath> _remotePaths = new();
        [NonSerialized] private List<string> _loadPathProblems = new();

        // Comparison
        [NonSerialized] private UploadPlan _plan;
        [NonSerialized] private string _planFingerprint;
        [NonSerialized] private Dictionary<string, string> _planCacheControls = new();

        // Last result
        [NonSerialized] private string _resultMessage;
        [NonSerialized] private MessageType _resultType;
        [NonSerialized] private IReadOnlyList<string> _filesToPurge;
        [NonSerialized] private string _filesToPurgeFingerprint;

        // Running operation
        [NonSerialized] private CancellationTokenSource _cancellation;
        [NonSerialized] private string _busyLabel;
        [NonSerialized] private volatile float _progress;
        [NonSerialized] private volatile string _progressText;

        private readonly StringBuilder _log = new();
        private readonly ConcurrentQueue<string> _pendingLog = new();

        [NonSerialized] private Vector2 _scroll;
        [NonSerialized] private Vector2 _listScroll;
        [NonSerialized] private Vector2 _logScroll;

        private bool IsBusy => !string.IsNullOrEmpty(_busyLabel);

        private string LocalBuildFolder =>
            string.IsNullOrEmpty(_buildsFolder) || string.IsNullOrEmpty(_version) || string.IsNullOrEmpty(_platform)
                ? null
                : Path.Combine(_buildsFolder, _version, _platform);

        private string CurrentFingerprint =>
            _settings == null ? null : $"{_settings.GetPlanFingerprint()}|{_version}|{_platform}";

        private bool IsPlanCurrent => _plan != null && _planFingerprint == CurrentFingerprint;

        /// <summary>The selected Addressables profile, or the active one. Null without Addressables settings.</summary>
        private string ProfileId
        {
            get
            {
                if (!AddressablesProfile.IsAvailable)
                    return null;

                return string.IsNullOrEmpty(AddressablesProfile.GetProfileName(_profileId))
                    ? AddressablesProfile.ActiveProfileId
                    : _profileId;
            }
        }

        [MenuItem("Tools/DevDude/Addressables Uploader")]
        public static void Open()
        {
            var window = GetWindow<UploaderWindow>();
            window.titleContent = new GUIContent("Addressables Uploader", $"v{S3Uploader.Version}");
            window.minSize = new Vector2(380, 360);
        }

        public static void Open(UploaderSettings settings)
        {
            Open();
            var window = GetWindow<UploaderWindow>();

            if (settings != null && window._settings != settings && !window.IsBusy)
                window.SetSettings(settings);
        }

        private void OnEnable()
        {
            if (_settings == null)
            {
                var path = EditorPrefs.GetString(SettingsPrefKey, "");

                if (!string.IsNullOrEmpty(path))
                    _settings = AssetDatabase.LoadAssetAtPath<UploaderSettings>(path);
            }

            if (_settings == null)
            {
                // Use the project's only settings asset automatically.
                var guids = AssetDatabase.FindAssets("t:" + nameof(UploaderSettings));

                if (guids.Length == 1)
                    _settings = AssetDatabase.LoadAssetAtPath<UploaderSettings>(AssetDatabase.GUIDToAssetPath(guids[0]));
            }

            RefreshBuilds();
        }

        private void OnDisable()
        {
            // Closing the window or a domain reload must not leave an orphaned upload running.
            _cancellation?.Cancel();
        }

        private void OnFocus()
        {
            if (!IsBusy)
                RefreshBuilds();
        }

        private void Update()
        {
            var changed = false;

            while (_pendingLog.TryDequeue(out var line))
            {
                _log.Append('[').Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ").AppendLine(line);
                changed = true;
            }

            if (_log.Length > MaxLogLength)
                _log.Remove(0, _log.Length - MaxLogLength);

            if (changed)
                _logScroll.y = float.MaxValue;

            if (changed || IsBusy)
                Repaint();
        }

        private void OnGUI()
        {
            if (_settings != null && _buildFolderSetting != _settings.buildFolder && !IsBusy)
                RefreshBuilds();

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.Space(4);

            DrawSettings();

            if (_settings != null)
            {
                var problems = _settings.GetProblems();

                if (problems.Count > 0)
                    DrawProblems(problems);

                using (new EditorGUI.DisabledScope(IsBusy))
                    DrawBuild();

                DrawChanges(problems.Count == 0);
                DrawLog();
            }

            EditorGUILayout.EndScrollView();
        }

        #region Settings

        private void DrawSettings()
        {
            using (new EditorGUI.DisabledScope(IsBusy))
            using (new EditorGUILayout.HorizontalScope())
            {
                var selected = (UploaderSettings)EditorGUILayout.ObjectField(
                    "Settings", _settings, typeof(UploaderSettings), false);

                if (selected != _settings)
                    SetSettings(selected);

                if (_settings != null && GUILayout.Button("Edit", EditorStyles.miniButton, GUILayout.Width(40)))
                    Selection.activeObject = _settings;
            }

            if (_settings != null)
                return;

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField(
                "Create a settings asset once per project. It describes where your Addressables builds are " +
                "and which bucket receives them.", UploaderGUI.Hint);
            EditorGUILayout.Space(4);

            if (UploaderGUI.PrimaryButton("Create Settings"))
                RunOutsideGUI(CreateSettingsAsset);
        }

        private void SetSettings(UploaderSettings settings)
        {
            _settings = settings;
            EditorPrefs.SetString(SettingsPrefKey, settings != null ? AssetDatabase.GetAssetPath(settings) : "");
            _resultMessage = null;
            _filesToPurge = null;
            ClearPlan();
            RefreshBuilds();
        }

        private void CreateSettingsAsset()
        {
            var path = EditorUtility.SaveFilePanelInProject(
                "Create Uploader Settings", "UploaderSettings", "asset", "Choose where to save the uploader settings.");

            if (string.IsNullOrEmpty(path))
                return;

            var settings = CreateInstance<UploaderSettings>();
            var serverData = AddressablesBuildLocator.ServerDataFolder;
            var folders = Directory.Exists(serverData) ? Directory.GetDirectories(serverData) : Array.Empty<string>();

            // A single folder in ServerData is almost certainly the build folder.
            if (folders.Length == 1)
                settings.buildFolder = Path.GetFileName(folders[0]);

            AssetDatabase.CreateAsset(settings, path);
            AssetDatabase.SaveAssets();

            SetSettings(settings);
            Selection.activeObject = settings;
        }

        private void DrawProblems(List<string> problems)
        {
            using (UploaderGUI.Card("Finish Setup"))
            {
                foreach (var problem in problems)
                    UploaderGUI.StatusRow(StatusKind.Error, problem);

                EditorGUILayout.Space(2);

                if (GUILayout.Button("Open Settings"))
                    Selection.activeObject = _settings;
            }
        }

        #endregion

        #region Build

        private void DrawBuild()
        {
            using (UploaderGUI.Card("Build"))
            {
                DrawProfile();

                if (_buildError != null)
                {
                    UploaderGUI.StatusRow(StatusKind.Error, _buildError);

                    if (GUILayout.Button("Choose Build Folder..."))
                        RunOutsideGUI(ChooseBuildFolder);

                    return;
                }

                if (_versions.Length == 0)
                {
                    UploaderGUI.StatusRow(StatusKind.Warning, $"No builds in {_buildsFolder} yet. Build Addressables first.");
                    return;
                }

                var versionIndex = Math.Max(0, Array.IndexOf(_versions, _version));
                var versionLabels = _versions.Select((v, i) => i == 0 ? $"{v}  (latest)" : v).ToArray();
                var newVersionIndex = EditorGUILayout.Popup("Version", versionIndex, versionLabels);

                if (_versions[newVersionIndex] != _version)
                {
                    _version = _versions[newVersionIndex];
                    _platform = null;
                    RefreshPlatforms();
                }

                if (_platforms.Length == 0)
                {
                    UploaderGUI.StatusRow(StatusKind.Warning, $"Version {_version} has no platform folders.");
                    return;
                }

                var active = AddressablesBuildLocator.ActivePlatform;
                var platformIndex = Math.Max(0, Array.IndexOf(_platforms, _platform));
                var platformLabels = _platforms
                    .Select(p => string.Equals(p, active, StringComparison.OrdinalIgnoreCase) ? $"{p}  (active)" : p)
                    .ToArray();
                var newPlatformIndex = EditorGUILayout.Popup("Platform", platformIndex, platformLabels);

                if (_platforms[newPlatformIndex] != _platform)
                    _platform = _platforms[newPlatformIndex];

                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField(
                    $"Uploads to {_settings.bucket}/{_settings.GetRemotePath(_version, _platform)}", UploaderGUI.Hint);
            }
        }

        private void DrawProfile()
        {
            if (!AddressablesProfile.IsAvailable)
                return;

            var names = AddressablesProfile.GetProfileNames();

            if (names.Length == 0)
                return;

            var activeName = AddressablesProfile.GetProfileName(AddressablesProfile.ActiveProfileId);
            var index = Math.Max(0, Array.IndexOf(names, AddressablesProfile.GetProfileName(ProfileId)));
            var labels = names.Select(name => name == activeName ? $"{name}  (active)" : name).ToArray();

            using (new EditorGUILayout.HorizontalScope())
            {
                var newIndex = EditorGUILayout.Popup("Profile", index, labels);

                if (newIndex != index)
                    _profileId = AddressablesProfile.GetProfileId(names[newIndex]);

                var tooltip = "Deletes this profile's previous remote build in ServerData, then builds its " +
                              $"Addressables content for {AddressablesBuildLocator.ActivePlatform}.";

                if (GUILayout.Button(new GUIContent("Build Content", tooltip), EditorStyles.miniButton, GUILayout.Width(95)))
                    RunOutsideGUI(ConfirmAndBuildContent);
            }

            RefreshProfileCheck();

            // Without a builds folder there is no upload path to check against yet.
            if (_buildsFolder != null)
            {
                if (_remotePaths.Count == 0)
                {
                    UploaderGUI.StatusRow(StatusKind.Info, "This profile has no remote groups, so it has nothing to upload.");
                }
                else if (_loadPathProblems.Count == 0)
                {
                    UploaderGUI.StatusRow(StatusKind.Ok, "The profile's load paths match the upload path.");
                }
                else
                {
                    foreach (var problem in _loadPathProblems.Take(3))
                        UploaderGUI.StatusRow(StatusKind.Warning, problem);

                    if (_loadPathProblems.Count > 3)
                        EditorGUILayout.LabelField($"... and {_loadPathProblems.Count - 3} more", UploaderGUI.Hint);
                }
            }

            DrawLoadPaths();
            EditorGUILayout.Space(4);
        }

        /// <summary>Where the game loads the profile's remote content from. Hover a URL for the groups using it.</summary>
        private void DrawLoadPaths()
        {
            var loadPaths = _remotePaths
                .GroupBy(path => path.LoadPath)
                .Select(same => new GUIContent(same.Key, string.Join("\n", same.Select(path => path.Owner))))
                .ToList();

            if (loadPaths.Count == 0)
                return;

            EditorGUILayout.LabelField($"Loads from ({AddressablesBuildLocator.ActivePlatform}):", UploaderGUI.Hint);

            using (new EditorGUI.IndentLevelScope())
            {
                foreach (var loadPath in loadPaths.Take(MaxListedLoadPaths))
                    EditorGUILayout.LabelField(loadPath, UploaderGUI.Hint);

                if (loadPaths.Count > MaxListedLoadPaths)
                    EditorGUILayout.LabelField($"... and {loadPaths.Count - MaxListedLoadPaths} more", UploaderGUI.Hint);
            }
        }

        /// <summary>
        /// Checks the profile's remote paths against the upload path. Cached until the profile, builds folder
        /// or remote folder changes, or the window regains focus (groups may have changed elsewhere).
        /// </summary>
        private void RefreshProfileCheck()
        {
            var profileId = ProfileId;
            var key = $"{profileId}|{_buildsFolder}|{(_settings != null ? _settings.remoteFolder : null)}";

            if (key == _profileCheckKey)
                return;

            _profileCheckKey = key;

            try
            {
                _remotePaths = AddressablesProfile.GetRemotePaths(profileId);
                _loadPathProblems = _buildsFolder == null || _settings == null
                    ? new List<string>()
                    : AddressablesProfile.FindLoadPathProblems(_remotePaths, _buildsFolder, _settings.remoteFolder);
            }
            catch (Exception exception)
            {
                _remotePaths = new List<RemoteContentPath>();
                _loadPathProblems = new List<string> { "Couldn't read the Addressables profile: " + exception.Message };
            }
        }

        /// <summary>Asks for confirmation, then runs a clean content build. Runs outside OnGUI.</summary>
        private void ConfirmAndBuildContent()
        {
            if (IsBusy || !AddressablesProfile.IsAvailable)
                return;

            var profileId = ProfileId;
            var profileName = AddressablesProfile.GetProfileName(profileId);
            var platform = AddressablesBuildLocator.ActivePlatform;
            var paths = AddressablesProfile.GetRemotePaths(profileId);
            var folders = AddressablesProfile.GetFoldersToClean(paths)
                .Where(folder => Directory.Exists(folder) &&
                                 Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
                .ToList();

            var message = new StringBuilder()
                .AppendLine($"Build Addressables content with profile '{profileName}' for {platform}.");

            if (folders.Count > 0)
            {
                message.AppendLine()
                    .AppendLine("The previous build is deleted first, so these folders hold only this build:")
                    .AppendLine(string.Join("\n", folders.Select(AddressablesProfile.DisplayPath)));
            }

            if (!EditorUtility.DisplayDialog("Build Content", message.ToString(), "Build", "Cancel"))
                return;

            ClearPlan();
            _resultMessage = null;
            _filesToPurge = null;
            AppendLog($"Building Addressables content ({profileName}, {platform})...");

            try
            {
                if (!AddressablesProfile.BuildContent(profileId, folders, out var error))
                {
                    SetResult("Content build failed: " + error, MessageType.Error);
                    return;
                }

                RefreshBuilds();
                SelectBuild(paths);
                SetResult($"Built content for {platform} with profile '{profileName}'. Compare with the bucket next.",
                    MessageType.Info);
            }
            catch (Exception exception)
            {
                SetResult("Content build failed: " + exception.Message, MessageType.Error);
                Debug.LogException(exception);
            }
        }

        /// <summary>Selects the version and platform a build wrote to, when it is inside the builds folder.</summary>
        private void SelectBuild(IEnumerable<RemoteContentPath> paths)
        {
            if (!AddressablesProfile.TryGetBuiltVersion(paths, _buildsFolder, out var version, out var platform) ||
                !_versions.Contains(version))
                return;

            _version = version;
            RefreshPlatforms();

            if (_platforms.Contains(platform))
                _platform = platform;
        }

        private void RefreshBuilds()
        {
            _profileCheckKey = null;
            _buildFolderSetting = _settings != null ? _settings.buildFolder : null;
            _buildsFolder = null;
            _buildError = null;
            _versions = Array.Empty<string>();
            _platforms = Array.Empty<string>();

            if (_settings == null ||
                !AddressablesBuildLocator.TryGetBuildsFolder(_settings.buildFolder, out _buildsFolder, out _buildError))
                return;

            _versions = AddressablesBuildLocator.GetVersions(_buildsFolder);

            if (!_versions.Contains(_version))
                _version = _versions.FirstOrDefault();

            RefreshPlatforms();
        }

        private void RefreshPlatforms()
        {
            _platforms = AddressablesBuildLocator.GetPlatforms(_buildsFolder, _version);

            if (!_platforms.Contains(_platform))
                _platform = _platforms.FirstOrDefault();
        }

        private void ChooseBuildFolder()
        {
            var serverData = AddressablesBuildLocator.ServerDataFolder;
            var start = Directory.Exists(serverData) ? serverData : Directory.GetParent(Application.dataPath).FullName;
            var folder = EditorUtility.OpenFolderPanel("Choose the folder that holds version folders", start, "");

            if (string.IsNullOrEmpty(folder))
                return;

            if (!AddressablesBuildLocator.TryMakeRelativeToServerData(folder, out var relative))
            {
                EditorUtility.DisplayDialog("Addressables Uploader", "Choose a folder inside the project's ServerData folder.", "OK");
                return;
            }

            Undo.RecordObject(_settings, "Change Build Folder");
            _settings.buildFolder = relative;
            EditorUtility.SetDirty(_settings);
            RefreshBuilds();
        }

        #endregion

        #region Changes

        private void DrawChanges(bool settingsReady)
        {
            using (UploaderGUI.Card("Changes"))
            {
                if (IsBusy)
                {
                    DrawProgress();
                    return;
                }

                if (IsPlanCurrent)
                {
                    DrawPlan();
                }
                else
                {
                    if (_plan != null)
                        UploaderGUI.StatusRow(StatusKind.Warning, "Settings or build changed. Compare again.");

                    using (new EditorGUI.DisabledScope(!settingsReady || LocalBuildFolder == null))
                    {
                        if (UploaderGUI.PrimaryButton("Compare with Bucket"))
                            _ = CompareAsync();
                    }

                    EditorGUILayout.LabelField("Lists what would be uploaded or deleted. Nothing changes yet.", UploaderGUI.Hint);
                }

                DrawResult();
            }
        }

        private void DrawProgress()
        {
            var rect = EditorGUILayout.GetControlRect(false, 22);
            EditorGUI.ProgressBar(rect, _progress, _progressText ?? _busyLabel);

            using (new EditorGUI.DisabledScope(_cancellation == null || _cancellation.IsCancellationRequested))
            {
                if (GUILayout.Button("Cancel"))
                    _cancellation?.Cancel();
            }
        }

        private void DrawPlan()
        {
            var toDelete = _plan.ToDelete.Count;

            if (!_plan.HasChanges)
            {
                UploaderGUI.StatusRow(StatusKind.Ok, $"Up to date. {_plan.Unchanged.Count} files already in the bucket.");
            }
            else
            {
                var summary = $"{_plan.ToUpload.Count} to upload ({EditorUtility.FormatBytes(_plan.UploadSize)})";

                if (toDelete > 0)
                    summary += $", {toDelete} to delete";

                summary += $", {_plan.Unchanged.Count} unchanged";
                EditorGUILayout.LabelField(summary, EditorStyles.boldLabel);
            }

            DrawFileList();

            if (!_plan.DeletesRemoteOnly && _plan.RemoteOnly.Count > 0)
            {
                EditorGUILayout.LabelField(
                    $"{_plan.RemoteOnly.Count} remote file(s) not in this build are kept. Players on an older catalog " +
                    "may need them. To delete them, turn on Delete Remote-Only Files and compare again.", UploaderGUI.Hint);
            }

            EditorGUILayout.Space(4);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!_plan.HasChanges))
                {
                    var label = _plan.ToUpload.Count > 0
                        ? $"Upload {_plan.ToUpload.Count} File{(_plan.ToUpload.Count == 1 ? "" : "s")}"
                        : $"Delete {toDelete} File{(toDelete == 1 ? "" : "s")}";

                    if (UploaderGUI.PrimaryButton(label))
                        RunOutsideGUI(ConfirmAndUpload);
                }

                if (GUILayout.Button("Compare Again", GUILayout.Height(30), GUILayout.Width(110)))
                    _ = CompareAsync();
            }
        }

        /// <summary>Files to upload, files to delete, and remote-only files that are kept.</summary>
        private void DrawFileList()
        {
            var rows = GetFileRows(_plan);

            if (rows.Count == 0)
                return;

            var rowHeight = EditorGUIUtility.singleLineHeight + 2;
            var height = Mathf.Clamp(Math.Min(rows.Count, MaxListedFiles) * rowHeight + 8, 30, 200);

            _listScroll = EditorGUILayout.BeginScrollView(_listScroll, EditorStyles.helpBox, GUILayout.Height(height));

            var previousColor = GUI.contentColor;

            foreach (var row in rows.Take(MaxListedFiles))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent(row.File, DescribeCacheControl(row)), GUILayout.MinWidth(50));
                    GUILayout.FlexibleSpace();

                    GUI.contentColor = row.Action switch
                    {
                        FileAction.Upload => UploaderGUI.AddColor,
                        FileAction.Delete => UploaderGUI.DeleteColor,
                        _ => previousColor
                    };

                    var label = row.Action switch
                    {
                        FileAction.Upload => DescribeUpload(row.File),
                        FileAction.Delete => $"delete  {RemoteSize(row.File)}",
                        _ => $"kept  {RemoteSize(row.File)}"
                    };

                    GUILayout.Label(label, EditorStyles.miniLabel, GUILayout.ExpandWidth(false));
                    GUI.contentColor = previousColor;
                }
            }

            if (rows.Count > MaxListedFiles)
                EditorGUILayout.LabelField($"... and {rows.Count - MaxListedFiles} more (see Log)", EditorStyles.miniLabel);

            EditorGUILayout.EndScrollView();
        }

        private static List<(string File, FileAction Action)> GetFileRows(UploadPlan plan)
        {
            var kept = plan.DeletesRemoteOnly ? new List<string>() : plan.RemoteOnly;

            return plan.ToUpload.Select(file => (file, FileAction.Upload))
                .Concat(plan.ToDelete.Select(file => (file, FileAction.Delete)))
                .Concat(kept.Select(file => (file, FileAction.Keep)))
                .ToList();
        }

        /// <summary>Tooltip for a file to upload: the Cache-Control it is uploaded with.</summary>
        private string DescribeCacheControl((string File, FileAction Action) row)
        {
            if (row.Action != FileAction.Upload || !_planCacheControls.TryGetValue(row.File, out var cacheControl))
                return null;

            return string.IsNullOrWhiteSpace(cacheControl)
                ? "Cache-Control: none (the CDN's default)"
                : "Cache-Control: " + cacheControl;
        }

        private string RemoteSize(string file)
        {
            return _plan.RemoteFiles.TryGetValue(file, out var remote) ? EditorUtility.FormatBytes(remote.Size) : "";
        }

        private string DescribeUpload(string file)
        {
            var reason = _plan.Reasons.TryGetValue(file, out var value) ? value : UploadReason.New;
            var size = _plan.LocalFiles.TryGetValue(file, out var info) ? EditorUtility.FormatBytes(info.Size) : "";

            var label = reason switch
            {
                UploadReason.New => "new",
                UploadReason.Changed => "changed",
                UploadReason.CannotCompare => "can't compare",
                _ => "forced"
            };

            return $"{label}  {size}";
        }

        private void DrawResult()
        {
            if (string.IsNullOrEmpty(_resultMessage))
                return;

            EditorGUILayout.Space(4);
            EditorGUILayout.HelpBox(_resultMessage, _resultType);

            if (_filesToPurge != null && _filesToPurgeFingerprint == CurrentFingerprint &&
                GUILayout.Button($"Retry CDN Purge ({_filesToPurge.Count} files)"))
            {
                _ = RetryPurgeAsync();
            }
        }

        #endregion

        #region Operations

        private async Task CompareAsync()
        {
            ClearPlan();
            _resultMessage = null;
            _filesToPurge = null;
            BeginOperation("Comparing with bucket...");

            var fingerprint = CurrentFingerprint;

            // Read with the fingerprint, so the values shown match what an upload of this plan sends.
            var cacheControlFor = _settings.CreateCacheControlResolver();

            try
            {
                // Comparing never purges the CDN, so it needs neither the purger nor its key.
                using var uploader = CreateUploader(includeCdnPurger: false);

                // Listing the bucket starts once every local file is hashed.
                uploader.ProgressChanged += (hashed, total) =>
                {
                    _progress = (float)hashed / total;
                    _progressText = hashed < total ? $"Hashing {hashed} / {total}" : "Listing remote files...";
                };

                var plan = await uploader.CreatePlanAsync(_cancellation.Token);

                _plan = plan;
                _planFingerprint = fingerprint;
                _planCacheControls = plan.ToUpload.ToDictionary(file => file, cacheControlFor, StringComparer.Ordinal);
                _listScroll = Vector2.zero;

                AppendLog(plan.HasChanges
                    ? $"Compared: {plan.ToUpload.Count} to upload, {plan.ToDelete.Count} to delete, {plan.Unchanged.Count} unchanged."
                    : "Compared: up to date.");

                // The window lists only the first files; the log has all of them.
                if (GetFileRows(plan).Count > MaxListedFiles)
                {
                    if (plan.ToUpload.Count > 0)
                        AppendLog("Files to upload:\n  " + string.Join("\n  ", plan.ToUpload));

                    if (plan.ToDelete.Count > 0)
                        AppendLog("Files to delete:\n  " + string.Join("\n  ", plan.ToDelete));

                    if (!plan.DeletesRemoteOnly && plan.RemoteOnly.Count > 0)
                        AppendLog("Remote files kept:\n  " + string.Join("\n  ", plan.RemoteOnly));
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("Comparison cancelled.");
            }
            catch (Exception exception)
            {
                SetResult("Comparison failed: " + exception.Message, MessageType.Error);
                Debug.LogException(exception);
            }
            finally
            {
                EndOperation();
            }
        }

        /// <summary>Asks for confirmation, then uploads. Runs outside OnGUI.</summary>
        private void ConfirmAndUpload()
        {
            var plan = _plan;

            if (plan == null || IsBusy || !IsPlanCurrent || !plan.HasChanges)
                return;

            var message = new StringBuilder()
                .AppendLine($"{_settings.bucket}/{plan.RemotePath}")
                .AppendLine()
                .AppendLine($"Upload: {plan.ToUpload.Count} file(s), {EditorUtility.FormatBytes(plan.UploadSize)}");

            if (plan.ToDelete.Count > 0)
                message.AppendLine($"Delete: {plan.ToDelete.Count} remote file(s)");

            if (_settings.UsesArvanCdn)
                message.AppendLine("Then purge the ArvanCloud CDN cache");

            RefreshProfileCheck();

            if (_loadPathProblems.Count > 0)
            {
                message.AppendLine()
                    .AppendLine("Warning: the Addressables profile loads from a different path, so players " +
                                "may not get these files. See the Build section.");
            }

            var confirmLabel = plan.ToDelete.Count > 0 ? "Upload and Delete" : "Upload";

            if (EditorUtility.DisplayDialog("Upload Addressables", message.ToString(), confirmLabel, "Cancel"))
                _ = UploadAsync(plan);
        }

        private async Task UploadAsync(UploadPlan plan)
        {
            var fingerprint = _planFingerprint;

            _resultMessage = null;
            _filesToPurge = null;
            BeginOperation("Uploading...");

            try
            {
                using var uploader = CreateUploader(includeCdnPurger: true);

                uploader.ProgressChanged += (completed, total) =>
                {
                    _progress = (float)completed / total;
                    _progressText = $"Uploading {completed} / {total}";
                };

                await uploader.UploadAsync(plan, _cancellation.Token);

                SetResult($"Done at {DateTime.Now:HH:mm}: uploaded {plan.ToUpload.Count}" +
                          (plan.ToDelete.Count > 0 ? $", deleted {plan.ToDelete.Count}." : "."), MessageType.Info);

                // The bucket changed, so the comparison no longer reflects it.
                ClearPlan();
            }
            catch (CdnPurgeException exception)
            {
                _filesToPurge = exception.Files;
                _filesToPurgeFingerprint = fingerprint;
                SetResult(exception.Message, MessageType.Warning);
                Debug.LogException(exception);
                ClearPlan();
            }
            catch (OperationCanceledException)
            {
                SetResult("Upload cancelled. Compare again to upload the rest.", MessageType.Warning);
            }
            catch (Exception exception)
            {
                SetResult("Upload failed: " + exception.Message +
                          "\nCatalogs and .hash files upload only after every bundle, so players keep the previous catalog. " +
                          "Compare again to retry.", MessageType.Error);
                Debug.LogException(exception);
            }
            finally
            {
                EndOperation();
            }
        }

        private async Task RetryPurgeAsync()
        {
            var files = _filesToPurge;
            BeginOperation("Purging CDN...");

            try
            {
                using var uploader = CreateUploader(includeCdnPurger: true);
                await uploader.PurgeCdnAsync(files, _cancellation.Token);

                _filesToPurge = null;
                SetResult($"CDN purged for {files.Count} file(s).", MessageType.Info);
            }
            catch (OperationCanceledException)
            {
                AppendLog("CDN purge cancelled.");
            }
            catch (Exception exception)
            {
                SetResult("CDN purge failed again: " + exception.Message, MessageType.Warning);
            }
            finally
            {
                EndOperation();
            }
        }

        private S3Uploader CreateUploader(bool includeCdnPurger)
        {
            var options = _settings.CreateUploadOptions(LocalBuildFolder, _version, _platform, includeCdnPurger);
            var uploader = new S3Uploader(options);

            uploader.LogReceived += (type, message) =>
                _pendingLog.Enqueue(type == LogType.Log ? message : $"{type.ToString().ToUpperInvariant()}: {message}");

            return uploader;
        }

        private void ClearPlan()
        {
            _plan = null;
            _planFingerprint = null;
        }

        private void SetResult(string message, MessageType type)
        {
            _resultMessage = message;
            _resultType = type;
            AppendLog(message);
        }

        private void BeginOperation(string label)
        {
            _busyLabel = label;
            _progress = 0;
            _progressText = null;
            _cancellation = new CancellationTokenSource();
            AppendLog(label);
        }

        private void EndOperation()
        {
            _busyLabel = null;
            _cancellation?.Dispose();
            _cancellation = null;

            // The window may have been closed while the operation was running.
            if (this != null)
                Repaint();
        }

        /// <summary>
        /// Runs an action that opens a dialog or file panel after the current OnGUI pass.
        /// Opening them inside a layout group breaks IMGUI layout.
        /// </summary>
        private void RunOutsideGUI(Action action)
        {
            EditorApplication.delayCall += () =>
            {
                if (this == null)
                    return;

                action();
                Repaint();
            };
        }

        #endregion

        #region Log

        private void DrawLog()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                _showLog = EditorGUILayout.Foldout(_showLog, "Log", true);
                GUILayout.FlexibleSpace();

                if (_showLog && _log.Length > 0)
                {
                    if (GUILayout.Button("Copy", EditorStyles.miniButtonLeft, GUILayout.Width(45)))
                        EditorGUIUtility.systemCopyBuffer = _log.ToString();

                    if (GUILayout.Button("Clear", EditorStyles.miniButtonRight, GUILayout.Width(45)))
                        _log.Clear();
                }
            }

            if (!_showLog)
                return;

            _logScroll = EditorGUILayout.BeginScrollView(_logScroll, EditorStyles.helpBox, GUILayout.Height(160));
            GUILayout.Label(_log.Length == 0 ? "No messages yet." : _log.ToString(), UploaderGUI.Hint);
            EditorGUILayout.EndScrollView();
        }

        private void AppendLog(string message)
        {
            _pendingLog.Enqueue(message);
        }

        #endregion
    }
}
