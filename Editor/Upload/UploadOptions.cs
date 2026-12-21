using System.Collections.Generic;
using DevDude.AddressablesUploader.Cdn;

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// Everything <see cref="S3Uploader"/> needs for one upload. Build it with
    /// <see cref="UploaderSettings.CreateUploadOptions"/> or fill it in code.
    /// </summary>
    public class UploadOptions
    {
        /// <summary>S3-compatible endpoint, e.g. https://s3.example.com</summary>
        public string Endpoint;

        public string Bucket;

        public string AccessKey;

        /// <summary>Required. Never serialize this value.</summary>
        [System.NonSerialized]
        public string SecretKey;

        /// <summary>Address the bucket as endpoint/bucket instead of bucket.endpoint.</summary>
        public bool ForcePathStyle = true;

        /// <summary>Signing region. Empty means us-east-1 (or the region in an AWS endpoint).</summary>
        public string Region;

        /// <summary>Absolute local folder to upload, e.g. D:/Project/ServerData/MyGame/1.4.2/Android</summary>
        public string LocalFolder;

        /// <summary>Key prefix files are uploaded under, e.g. Addressables/1.4.2/Android. See <see cref="S3Uploader.CombineKey"/>.</summary>
        public string RemotePath;

        public int ParallelUploads = 4;

        /// <summary>Attempts per S3 request, including the first one.</summary>
        public int MaxAttempts = 3;

        /// <summary>Skip files whose remote copy already matches.</summary>
        public bool SkipUnchangedFiles = true;

        /// <summary>Delete remote files under <see cref="RemotePath"/> that are not in the local folder.</summary>
        public bool DeleteRemoteOnlyFiles;

        /// <summary>Upload with a public-read ACL.</summary>
        public bool PublicRead;

        /// <summary>Cache-Control for catalogs, .hash files and files without a content hash in their name.</summary>
        public string CatalogCacheControl = "no-cache";

        /// <summary>Cache-Control for files named with a content hash. See <see cref="S3Uploader.IsContentHashedFile"/>.</summary>
        public string ContentCacheControl = "public, max-age=31536000, immutable";

        /// <summary>
        /// Per-file Cache-Control that replaces the two defaults above for matching file names. The first
        /// match wins. See <see cref="CacheControlRules"/>.
        /// </summary>
        public List<CacheControlOverride> CacheControlOverrides = new();

        public bool IgnoreHiddenFiles = true;

        public readonly List<string> IgnoredExtensions = new() { ".meta", ".DS_Store", ".tmp" };

        public readonly List<string> IgnoredFiles = new() { "Thumbs.db" };

        /// <summary>
        /// Optional CDN purge after a successful upload. Ownership passes to the uploader,
        /// which disposes it.
        /// </summary>
        public ICdnPurger CdnPurger;
    }
}
