using System;
using System.Collections.Generic;
using System.Linq;
using DevDude.AddressablesUploader.Cdn;
using UnityEditor;
using UnityEngine;
using UnityEngine.Serialization;

namespace DevDude.AddressablesUploader
{
    [CreateAssetMenu(fileName = "UploaderSettings", menuName = "DevDude/Addressables Uploader Settings")]
    public class UploaderSettings : ScriptableObject
    {
        public const string DefaultCatalogCacheControl = "no-cache";
        public const string DefaultContentCacheControl = "public, max-age=31536000, immutable";

        // Storage

        [FormerlySerializedAs("serviceUrl")]
        [Tooltip("S3-compatible endpoint without bucket or path, e.g. https://s3.ir-thr-at1.arvanstorage.ir")]
        public string endpoint;

        [FormerlySerializedAs("bucketName")]
        public string bucket;

        // Versions up to 2.0.0 kept the access key ID here. It now lives on each computer, like the
        // secret key; MoveLegacyAccessKey moves it there and clears this field.
        [SerializeField, HideInInspector, FormerlySerializedAs("accessKey")]
        private string legacyAccessKey;

        [Tooltip("Signing region. Leave empty for us-east-1, or set it when your provider requires one.")]
        [FormerlySerializedAs("authenticationRegion")]
        public string region;

        [Tooltip("Address the bucket as endpoint/bucket instead of bucket.endpoint. " +
                 "Most S3-compatible providers need this; AWS S3 does not.")]
        public bool forcePathStyle = true;

        // Folders

        [FormerlySerializedAs("localFolder")]
        [Tooltip("Folder inside ServerData that holds <version>/<platform> builds, e.g. MyGame.")]
        public string buildFolder;

        [Tooltip("Folder inside the bucket. Files go to <remoteFolder>/<version>/<platform>.")]
        public string remoteFolder = "Addressables";

        // Upload

        [FormerlySerializedAs("uploadChangedFilesOnly")]
        [Tooltip("Skip files whose remote copy already matches. Turn off once to re-upload everything.")]
        public bool skipUnchangedFiles = true;

        [FormerlySerializedAs("deleteRemovedFiles")]
        [Tooltip("Delete files in the remote build folder that are not in the local build.")]
        public bool deleteRemoteOnlyFiles;

        [FormerlySerializedAs("makeUploadedFilesPublic")]
        [Tooltip("Upload with a public-read ACL. Only needed when your bucket or CDN requires public files.")]
        public bool publicRead;

        [Range(1, 16)]
        [Tooltip("Files uploaded at the same time.")]
        public int parallelUploads = 4;

        [Range(1, 10)]
        [FormerlySerializedAs("retryCount")]
        [Tooltip("Attempts per request before a file is reported as failed.")]
        public int maxAttempts = 3;

        [Tooltip("Cache-Control for catalogs, .hash files, and every file without a content hash in its name. " +
                 "These can change under the same name, so a CDN must not keep them.")]
        public string catalogCacheControl = DefaultCatalogCacheControl;

        [Tooltip("Cache-Control for bundles whose name ends with a content hash (Bundle Naming Mode: Append Hash). " +
                 "Changed content gets a new name, so these can be cached forever.")]
        public string contentCacheControl = DefaultContentCacheControl;

        [Tooltip("Cache-Control for specific files, instead of the two defaults above. The first match wins.")]
        public List<CacheControlOverride> cacheControlOverrides = new();

        // CDN

        [FormerlySerializedAs("cacheInvalidationProvider")]
        [Tooltip("Purge this CDN's cache for changed files after each upload.")]
        public CdnProvider cdnProvider = CdnProvider.None;

        [Tooltip("Public CDN domain without scheme or path, e.g. cdn.example.com")]
        public string cdnDomain;

        [FormerlySerializedAs("arvanCdnApiUrl")]
        [Tooltip("ArvanCloud CDN API base URL.")]
        public string arvanApiUrl = "https://napi.arvancloud.ir/cdn/4.0";

        public bool UsesArvanCdn => cdnProvider == CdnProvider.ArvanCloud;

        /// <summary>Access key ID, stored on this computer (EditorPrefs), never in this asset.</summary>
        public string AccessKey
        {
            get
            {
                MoveLegacyAccessKey();
                return SecretStore.Get(this, SecretKind.S3AccessKey);
            }
        }

        /// <summary>
        /// Moves an access key ID saved by an older version from this asset to this computer, and clears it
        /// from the asset. A key already entered on this computer wins. Save the asset afterwards so the
        /// key stops being committed.
        /// </summary>
        public void MoveLegacyAccessKey()
        {
            if (string.IsNullOrEmpty(legacyAccessKey) || !SecretStore.CanStore(this))
                return;

            // The stored value, not an environment variable that may be gone tomorrow.
            if (SecretStore.GetStored(this, SecretKind.S3AccessKey) == null)
                SecretStore.Set(this, SecretKind.S3AccessKey, legacyAccessKey);

            legacyAccessKey = null;
            EditorUtility.SetDirty(this);
        }

        /// <summary>
        /// Everything that must be fixed before the uploader can connect or upload, as short sentences.
        /// </summary>
        public List<string> GetProblems()
        {
            var problems = new List<string>();

            if (string.IsNullOrWhiteSpace(endpoint))
                problems.Add("Endpoint is empty.");
            else if (!Uri.TryCreate(endpoint.Contains("://") ? endpoint.Trim() : "https://" + endpoint.Trim(),
                         UriKind.Absolute, out var uri) || uri.AbsolutePath.Trim('/').Length > 0)
                problems.Add("Endpoint must look like https://s3.example.com, without a bucket or path.");

            if (string.IsNullOrWhiteSpace(bucket))
                problems.Add("Bucket is empty.");

            if (string.IsNullOrWhiteSpace(AccessKey))
                problems.Add("Access key ID is missing.");

            if (!SecretStore.Has(this, SecretKind.S3SecretKey))
                problems.Add("Secret key is missing.");

            if (UsesArvanCdn)
            {
                if (string.IsNullOrWhiteSpace(cdnDomain))
                    problems.Add("CDN domain is empty.");
                else if (cdnDomain.Contains("/") && !cdnDomain.Contains("://"))
                    problems.Add("CDN domain must be a domain only, without a path.");

                if (string.IsNullOrWhiteSpace(arvanApiUrl))
                    problems.Add("Arvan API URL is empty.");

                if (!SecretStore.Has(this, SecretKind.ArvanApiKey))
                    problems.Add("Arvan API key is missing.");
            }

            return problems;
        }

        public string GetRemotePath(string version, string platform)
        {
            return S3Uploader.CombineKey(remoteFolder, version, platform);
        }

        public UploadOptions CreateUploadOptions(string localFolder, string version, string platform, bool includeCdnPurger)
        {
            return new UploadOptions
            {
                Endpoint = endpoint,
                Bucket = bucket,
                AccessKey = AccessKey,
                SecretKey = SecretStore.Get(this, SecretKind.S3SecretKey),
                ForcePathStyle = forcePathStyle,
                Region = region,
                LocalFolder = localFolder,
                RemotePath = GetRemotePath(version, platform),
                ParallelUploads = parallelUploads,
                MaxAttempts = maxAttempts,
                SkipUnchangedFiles = skipUnchangedFiles,
                DeleteRemoteOnlyFiles = deleteRemoteOnlyFiles,
                PublicRead = publicRead,
                CatalogCacheControl = catalogCacheControl,
                ContentCacheControl = contentCacheControl,
                CacheControlOverrides = cacheControlOverrides
                    .Where(rule => rule != null)
                    .Select(rule => new CacheControlOverride(rule.file, rule.cacheControl))
                    .ToList(),
                CdnPurger = includeCdnPurger ? CreateCdnPurger() : null
            };
        }

        /// <summary>
        /// Settings that change what a plan contains. A plan made with different values is out of date.
        /// </summary>
        public string GetPlanFingerprint()
        {
            // Cache-Control is included because the window shows each file's value after comparing.
            var overrides = string.Join("\n", cacheControlOverrides
                .Where(rule => rule != null)
                .Select(rule => rule.file + "\t" + rule.cacheControl));

            return string.Join("|", endpoint, bucket, remoteFolder, buildFolder, skipUnchangedFiles, deleteRemoteOnlyFiles,
                catalogCacheControl, contentCacheControl, overrides);
        }

        /// <summary>Gives each file's Cache-Control with the current values. See <see cref="CacheControlRules"/>.</summary>
        public Func<string, string> CreateCacheControlResolver()
        {
            return CacheControlRules.CreateResolver(cacheControlOverrides, catalogCacheControl, contentCacheControl);
        }

        private ICdnPurger CreateCdnPurger()
        {
            switch (cdnProvider)
            {
                case CdnProvider.None:
                    return null;

                case CdnProvider.ArvanCloud:
                    return new ArvanCdnPurger(arvanApiUrl, cdnDomain, SecretStore.Get(this, SecretKind.ArvanApiKey));

                default:
                    throw new NotSupportedException($"CDN provider is not supported: {cdnProvider}");
            }
        }

        private void OnValidate()
        {
            parallelUploads = Mathf.Clamp(parallelUploads, 1, 16);
            maxAttempts = Mathf.Clamp(maxAttempts, 1, 10);
        }
    }
}
