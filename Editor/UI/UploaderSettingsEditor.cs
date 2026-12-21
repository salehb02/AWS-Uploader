using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DevDude.AddressablesUploader.Cdn;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    [CustomEditor(typeof(UploaderSettings))]
    public class UploaderSettingsEditor : Editor
    {
        private SerializedProperty _endpoint;
        private SerializedProperty _bucket;
        private SerializedProperty _region;
        private SerializedProperty _forcePathStyle;
        private SerializedProperty _buildFolder;
        private SerializedProperty _remoteFolder;
        private SerializedProperty _skipUnchangedFiles;
        private SerializedProperty _deleteRemoteOnlyFiles;
        private SerializedProperty _publicRead;
        private SerializedProperty _parallelUploads;
        private SerializedProperty _maxAttempts;
        private SerializedProperty _catalogCacheControl;
        private SerializedProperty _contentCacheControl;
        private SerializedProperty _cacheControlOverrides;
        private SerializedProperty _cdnProvider;
        private SerializedProperty _cdnDomain;
        private SerializedProperty _arvanApiUrl;

        private ReorderableList _overridesList;

        private bool _testing;
        private string _testMessage;
        private StatusKind _testStatus;

        private UploaderSettings Settings => (UploaderSettings)target;

        private void OnEnable()
        {
            // Before serializedObject reads the asset, so it never writes the old value back.
            if (target is UploaderSettings settings)
                settings.MoveLegacyAccessKey();

            _endpoint = Find(nameof(UploaderSettings.endpoint));
            _bucket = Find(nameof(UploaderSettings.bucket));
            _region = Find(nameof(UploaderSettings.region));
            _forcePathStyle = Find(nameof(UploaderSettings.forcePathStyle));
            _buildFolder = Find(nameof(UploaderSettings.buildFolder));
            _remoteFolder = Find(nameof(UploaderSettings.remoteFolder));
            _skipUnchangedFiles = Find(nameof(UploaderSettings.skipUnchangedFiles));
            _deleteRemoteOnlyFiles = Find(nameof(UploaderSettings.deleteRemoteOnlyFiles));
            _publicRead = Find(nameof(UploaderSettings.publicRead));
            _parallelUploads = Find(nameof(UploaderSettings.parallelUploads));
            _maxAttempts = Find(nameof(UploaderSettings.maxAttempts));
            _catalogCacheControl = Find(nameof(UploaderSettings.catalogCacheControl));
            _contentCacheControl = Find(nameof(UploaderSettings.contentCacheControl));
            _cacheControlOverrides = Find(nameof(UploaderSettings.cacheControlOverrides));
            _cdnProvider = Find(nameof(UploaderSettings.cdnProvider));
            _cdnDomain = Find(nameof(UploaderSettings.cdnDomain));
            _arvanApiUrl = Find(nameof(UploaderSettings.arvanApiUrl));

            _overridesList = new ReorderableList(serializedObject, _cacheControlOverrides, true, true, true, true)
            {
                drawHeaderCallback = DrawOverridesHeader,
                drawElementCallback = (rect, index, active, focused) => DrawOverride(rect, index),
                elementHeightCallback = GetOverrideHeight,
                onAddCallback = list =>
                {
                    InsertOverride("", UploaderSettings.DefaultCatalogCacheControl);
                    list.index = _cacheControlOverrides.arraySize - 1;
                }
            };
        }

        private SerializedProperty Find(string name)
        {
            return serializedObject.FindProperty(name);
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.Space(4);

            if (UploaderGUI.PrimaryButton("Open Uploader"))
                UploaderWindow.Open(Settings);

            var problems = Settings.GetProblems();

            if (problems.Count > 0)
                EditorGUILayout.HelpBox("To finish setup:\n• " + string.Join("\n• ", problems), MessageType.Warning);

            DrawStorage();
            DrawFolders();
            DrawUpload();
            DrawCacheControl();
            DrawCdn();

            serializedObject.ApplyModifiedProperties();
        }

        private void DrawStorage()
        {
            using (UploaderGUI.Card("Storage", DrawPresetButton))
            {
                Field(_endpoint);
                Field(_bucket);
                UploaderGUI.SecretField(Settings, SecretKind.S3AccessKey,
                    new GUIContent("Access Key ID", "Stored on this computer (EditorPrefs), never in this asset."),
                    masked: false);
                UploaderGUI.SecretField(Settings, SecretKind.S3SecretKey,
                    new GUIContent("Secret Key", "Stored on this computer (EditorPrefs), never in this asset."));

                if (UploaderGUI.Foldout("StorageAdvanced", "Advanced"))
                {
                    using (new EditorGUI.IndentLevelScope())
                    {
                        Field(_region, "Region");
                        Field(_forcePathStyle, "Path-Style URLs");
                    }
                }

                EditorGUILayout.Space(2);

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();

                    var canTest = !_testing && Settings.GetProblems().Count == 0;

                    using (new EditorGUI.DisabledScope(!canTest))
                    {
                        if (GUILayout.Button(_testing ? "Testing..." : "Test Connection", GUILayout.Width(120)))
                            _ = TestConnectionAsync();
                    }
                }

                if (!string.IsNullOrEmpty(_testMessage))
                    UploaderGUI.StatusRow(_testStatus, _testMessage);
            }
        }

        private void DrawPresetButton()
        {
            if (!EditorGUILayout.DropdownButton(new GUIContent("Presets"), FocusType.Keyboard, EditorStyles.miniPullDown))
                return;

            var menu = new GenericMenu();
            AddPreset(menu, "ArvanCloud", "https://s3.ir-thr-at1.arvanstorage.ir", true, "");
            AddPreset(menu, "AWS S3", "https://s3.us-east-1.amazonaws.com", false, "us-east-1");
            AddPreset(menu, "Cloudflare R2", "https://ACCOUNT_ID.r2.cloudflarestorage.com", true, "auto");
            AddPreset(menu, "Backblaze B2", "https://s3.us-west-004.backblazeb2.com", true, "us-west-004");
            AddPreset(menu, "MinIO (local)", "http://localhost:9000", true, "");
            menu.ShowAsContext();
        }

        private void AddPreset(GenericMenu menu, string name, string endpoint, bool pathStyle, string region)
        {
            menu.AddItem(new GUIContent(name), false, () =>
            {
                serializedObject.Update();
                _endpoint.stringValue = endpoint;
                _forcePathStyle.boolValue = pathStyle;
                _region.stringValue = region;
                serializedObject.ApplyModifiedProperties();

                _testMessage = endpoint.Contains("ACCOUNT_ID") || endpoint.Contains("us-")
                    ? "Preset applied. Replace the account ID or region in the endpoint with yours."
                    : "Preset applied.";
                _testStatus = StatusKind.Info;
            });
        }

        private async Task TestConnectionAsync()
        {
            _testing = true;
            _testMessage = "Testing connection...";
            _testStatus = StatusKind.Info;

            try
            {
                serializedObject.ApplyModifiedProperties();

                using var uploader = new S3Uploader(Settings.CreateUploadOptions(null, null, null, false));
                _testMessage = await uploader.TestConnectionAsync();
                _testStatus = StatusKind.Ok;
            }
            catch (Exception exception)
            {
                _testMessage = "Connection failed: " + exception.Message;
                _testStatus = StatusKind.Error;
            }
            finally
            {
                _testing = false;

                // The inspector may have been closed or deselected while testing.
                if (this != null)
                    Repaint();
            }
        }

        private void DrawFolders()
        {
            using (UploaderGUI.Card("Folders"))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    Field(_buildFolder, "Build Folder");

                    if (GUILayout.Button("Browse", EditorStyles.miniButton, GUILayout.Width(55)))
                    {
                        // File panels inside an IMGUI layout pass break the layout, so open it afterwards.
                        EditorApplication.delayCall += BrowseBuildFolder;
                    }
                }

                string latestVersion = null;
                string platform = null;

                if (AddressablesBuildLocator.TryGetBuildsFolder(Settings.buildFolder, out var buildsFolder, out var error))
                {
                    var versions = AddressablesBuildLocator.GetVersions(buildsFolder);
                    latestVersion = versions.Length > 0 ? versions[0] : null;
                    platform = AddressablesBuildLocator.GetPlatforms(buildsFolder, latestVersion).FirstOrDefault();

                    EditorGUILayout.LabelField(versions.Length > 0
                        ? $"Found {versions.Length} version(s), latest {latestVersion}."
                        : "No versions yet. Build Addressables first.", UploaderGUI.Hint);
                }
                else
                {
                    EditorGUILayout.LabelField(error, UploaderGUI.Hint);
                }

                EditorGUILayout.Space(2);
                Field(_remoteFolder);

                var bucket = string.IsNullOrWhiteSpace(Settings.bucket) ? "<bucket>" : Settings.bucket;
                var path = Settings.GetRemotePath(latestVersion ?? "<version>", platform ?? AddressablesBuildLocator.ActivePlatform);
                EditorGUILayout.LabelField($"Uploads to {bucket}/{path}", UploaderGUI.Hint);
            }
        }

        private void BrowseBuildFolder()
        {
            if (this == null || target == null)
                return;

            var serverData = AddressablesBuildLocator.ServerDataFolder;
            var start = Directory.Exists(serverData) ? serverData : Directory.GetParent(Application.dataPath).FullName;
            var folder = EditorUtility.OpenFolderPanel("Choose the folder that holds version folders", start, "");

            if (string.IsNullOrEmpty(folder))
                return;

            if (!AddressablesBuildLocator.TryMakeRelativeToServerData(folder, out var relative))
            {
                EditorUtility.DisplayDialog("Uploader Settings", "Choose a folder inside the project's ServerData folder.", "OK");
                return;
            }

            serializedObject.Update();
            _buildFolder.stringValue = relative;
            serializedObject.ApplyModifiedProperties();
            Repaint();
        }

        private void DrawUpload()
        {
            using (UploaderGUI.Card("Upload"))
            {
                Field(_skipUnchangedFiles);
                Field(_deleteRemoteOnlyFiles, "Delete Remote-Only Files");

                if (_deleteRemoteOnlyFiles.boolValue)
                {
                    EditorGUILayout.LabelField(
                        "Files in the remote build folder that are not in the local build are deleted. " +
                        "Players still running an older catalog may need them. " +
                        "You confirm before each upload.", UploaderGUI.Hint);
                }

                if (!UploaderGUI.Foldout("UploadAdvanced", "Advanced"))
                    return;

                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.IntSlider(_parallelUploads, 1, 16, new GUIContent("Parallel Uploads", _parallelUploads.tooltip));
                    EditorGUILayout.IntSlider(_maxAttempts, 1, 10, new GUIContent("Attempts per File", _maxAttempts.tooltip));
                    Field(_publicRead, "Public Read");
                }
            }
        }

        private void DrawCacheControl()
        {
            using (UploaderGUI.Card("Cache-Control"))
            {
                Field(_catalogCacheControl, "Catalog Cache-Control");
                Field(_contentCacheControl, "Hashed Bundle Cache-Control");

                var isDefault =
                    _catalogCacheControl.stringValue == UploaderSettings.DefaultCatalogCacheControl &&
                    _contentCacheControl.stringValue == UploaderSettings.DefaultContentCacheControl;

                using (new EditorGUILayout.HorizontalScope())
                using (new EditorGUI.DisabledScope(isDefault))
                {
                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button("Reset Defaults", EditorStyles.miniButton))
                    {
                        _catalogCacheControl.stringValue = UploaderSettings.DefaultCatalogCacheControl;
                        _contentCacheControl.stringValue = UploaderSettings.DefaultContentCacheControl;
                        GUI.FocusControl(null);
                    }
                }

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField(
                    "Overrides give specific files their own Cache-Control instead of the defaults above. " +
                    "Use * for any text, e.g. *.json or ui_main_*.bundle. The first match wins.", UploaderGUI.Hint);

                _overridesList.DoLayoutList();

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button(new GUIContent("Add From Build...", "Pick a file from your latest build."),
                            EditorStyles.miniButton))
                        ShowAddFromBuildMenu();
                }

                EditorGUILayout.LabelField(
                    "Files already in the bucket keep their old Cache-Control until uploaded again. To apply a " +
                    "change now, turn off Skip Unchanged Files for one upload.", UploaderGUI.Hint);
            }
        }

        private void DrawOverridesHeader(Rect rect)
        {
            // Rows start after the drag handle, so the header columns do too.
            rect.xMin += 14;
            var (file, cacheControl) = SplitColumns(rect);
            EditorGUI.LabelField(file, "File");
            EditorGUI.LabelField(cacheControl, "Cache-Control");
        }

        private void DrawOverride(Rect rect, int index)
        {
            var element = _cacheControlOverrides.GetArrayElementAtIndex(index);
            var file = element.FindPropertyRelative(nameof(CacheControlOverride.file));
            var cacheControl = element.FindPropertyRelative(nameof(CacheControlOverride.cacheControl));

            var line = new Rect(rect.x, rect.y + 2, rect.width, EditorGUIUtility.singleLineHeight);
            var (fileRect, valueRect) = SplitColumns(line);

            EditorGUI.PropertyField(fileRect, file, GUIContent.none);
            EditorGUI.PropertyField(valueRect, cacheControl, GUIContent.none);

            if (!HasCatalogWarning(index))
                return;

            var warning = new Rect(rect.x, line.yMax + 2, rect.width, EditorGUIUtility.singleLineHeight);
            EditorGUI.LabelField(warning, new GUIContent(
                " Matches catalogs or .hash files: with a long cache, players may not get new content.",
                UploaderGUI.StatusIcon(StatusKind.Warning).image), EditorStyles.miniLabel);
        }

        private float GetOverrideHeight(int index)
        {
            var line = EditorGUIUtility.singleLineHeight;
            return line + 6 + (HasCatalogWarning(index) ? line + 2 : 0);
        }

        private bool HasCatalogWarning(int index)
        {
            var element = _cacheControlOverrides.GetArrayElementAtIndex(index);

            return CacheControlRules.MatchesCatalogs(element.FindPropertyRelative(nameof(CacheControlOverride.file)).stringValue) &&
                   CacheControlRules.IsLongCache(element.FindPropertyRelative(nameof(CacheControlOverride.cacheControl)).stringValue);
        }

        private static (Rect File, Rect CacheControl) SplitColumns(Rect rect)
        {
            const float gap = 4;
            var fileWidth = (rect.width - gap) * 0.45f;

            return (new Rect(rect.x, rect.y, fileWidth, rect.height),
                new Rect(rect.x + fileWidth + gap, rect.y, rect.width - fileWidth - gap, rect.height));
        }

        /// <summary>Adds a row at the end. The caller updates and applies serializedObject.</summary>
        private void InsertOverride(string file, string cacheControl)
        {
            var index = _cacheControlOverrides.arraySize;
            _cacheControlOverrides.InsertArrayElementAtIndex(index);

            var element = _cacheControlOverrides.GetArrayElementAtIndex(index);
            element.FindPropertyRelative(nameof(CacheControlOverride.file)).stringValue = file;
            element.FindPropertyRelative(nameof(CacheControlOverride.cacheControl)).stringValue = cacheControl;
        }

        /// <summary>
        /// A menu of the files in the latest build. A picked file is added as a pattern whose content hash or
        /// catalog version is *, starting with the Cache-Control it gets today.
        /// </summary>
        private void ShowAddFromBuildMenu()
        {
            var menu = new GenericMenu();

            if (!TryGetLatestBuild(out var folder, out var version, out var platform))
            {
                menu.AddDisabledItem(new GUIContent("No build found. Check Build Folder, or build Addressables first."));
                menu.ShowAsContext();
                return;
            }

            var ignored = new UploadOptions();
            var existing = new HashSet<string>(Settings.cacheControlOverrides
                .Where(rule => rule != null && !string.IsNullOrWhiteSpace(rule.file))
                .Select(rule => rule.file.Trim()), StringComparer.OrdinalIgnoreCase);

            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Where(name => !name.StartsWith(".", StringComparison.Ordinal) &&
                               !ignored.IgnoredFiles.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                               !ignored.IgnoredExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
                .GroupBy(CacheControlRules.ToPattern, StringComparer.OrdinalIgnoreCase)
                .OrderBy(same => same.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Menu paths treat '/' as a submenu, so the build is named without one.
            menu.AddDisabledItem(new GUIContent($"Files in {version}, {platform}"));
            menu.AddSeparator("");

            foreach (var same in files)
            {
                var pattern = same.Key;
                var value = CacheControlRules.GetDefault(same.First(), Settings.catalogCacheControl, Settings.contentCacheControl);

                if (existing.Contains(pattern))
                    menu.AddDisabledItem(new GUIContent(pattern), true);
                else
                    menu.AddItem(new GUIContent(pattern), false, () => AddOverrideFromMenu(pattern, value));
            }

            if (files.Count == 0)
                menu.AddDisabledItem(new GUIContent("No files"));

            menu.ShowAsContext();
        }

        private void AddOverrideFromMenu(string file, string cacheControl)
        {
            // The inspector may have been closed while the menu was open.
            if (this == null || target == null)
                return;

            serializedObject.Update();
            InsertOverride(file, cacheControl);
            serializedObject.ApplyModifiedProperties();
            _overridesList.index = _cacheControlOverrides.arraySize - 1;
            Repaint();
        }

        /// <summary>The newest version's folder for the active platform, or its first platform.</summary>
        private bool TryGetLatestBuild(out string folder, out string version, out string platform)
        {
            folder = null;
            version = null;
            platform = null;

            if (!AddressablesBuildLocator.TryGetBuildsFolder(Settings.buildFolder, out var builds, out _))
                return false;

            version = AddressablesBuildLocator.GetVersions(builds).FirstOrDefault();
            platform = version == null ? null : AddressablesBuildLocator.GetPlatforms(builds, version).FirstOrDefault();

            if (platform == null)
                return false;

            folder = Path.Combine(builds, version, platform);
            return true;
        }

        private void DrawCdn()
        {
            using (UploaderGUI.Card("CDN"))
            {
                Field(_cdnProvider, "Purge After Upload");

                if ((CdnProvider)_cdnProvider.enumValueIndex != CdnProvider.ArvanCloud)
                    return;

                Field(_cdnDomain, "CDN Domain");
                UploaderGUI.SecretField(Settings, SecretKind.ArvanApiKey,
                    new GUIContent("API Key", "Arvan API key with CDN purge permission. Stored on this computer, never in this asset."));
                Field(_arvanApiUrl, "API URL");
            }
        }

        private static void Field(SerializedProperty property, string label = null)
        {
            EditorGUILayout.PropertyField(property, new GUIContent(label ?? property.displayName, property.tooltip));
        }
    }
}
