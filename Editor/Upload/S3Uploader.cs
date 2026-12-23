using DevDude.AddressablesUploader.S3;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    /// <summary>
    /// Every file was uploaded, but the CDN purge failed. Retry with
    /// <see cref="S3Uploader.PurgeCdnAsync"/> and <see cref="Files"/>.
    /// </summary>
    public sealed class CdnPurgeException : Exception
    {
        public CdnPurgeException(IReadOnlyList<string> files, Exception inner)
            : base("All files were uploaded, but the CDN purge failed: " + inner.Message, inner)
        {
            Files = files;
        }

        /// <summary>Paths relative to the remote path.</summary>
        public IReadOnlyList<string> Files { get; }
    }

    /// <summary>
    /// Uploads a local folder to S3-compatible storage. Local files are compared with the files already
    /// in the bucket (size, then MD5 against the ETag), so only changed files are transferred.
    /// Typical use: <see cref="CreatePlanAsync"/>, review the plan, then <see cref="UploadAsync"/>.
    /// </summary>
    public class S3Uploader : IDisposable
    {
        public static readonly Version Version = new Version(3, 0, 1);

        private const int MaxKeysPerDelete = 1000;
        private const string LogPrefix = "[Addressables Uploader] ";

        private static readonly Regex Md5Pattern = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

        // Bundle Naming Mode "Append Hash": name_<content hash>.bundle
        private static readonly Regex ContentHashedName = new("_[0-9a-f]{32}\\.", RegexOptions.CultureInvariant);

        private readonly UploadOptions _options;
        private readonly S3Client _client;
        private readonly Func<string, string> _cacheControlFor;

        private bool _disposed;

        /// <summary>
        /// completedFiles, totalFiles: files hashed by <see cref="CreatePlanAsync"/>, files uploaded by
        /// <see cref="UploadAsync"/>. May be raised from a worker thread.
        /// </summary>
        public event Action<int, int> ProgressChanged;

        /// <summary>Raised for every message the uploader logs. May be raised from a worker thread.</summary>
        public event Action<LogType, string> LogReceived;

        public S3Uploader(UploadOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            try
            {
                ValidateOptions();

                _cacheControlFor = CacheControlRules.CreateResolver(
                    options.CacheControlOverrides, options.CatalogCacheControl, options.ContentCacheControl);

                _client = new S3Client(new S3ClientOptions
                {
                    Endpoint = options.Endpoint,
                    Bucket = options.Bucket,
                    AccessKey = options.AccessKey,
                    SecretKey = options.SecretKey,
                    ForcePathStyle = options.ForcePathStyle,
                    Region = options.Region,
                    MaxAttempts = options.MaxAttempts,
                    MaxConnections = Math.Max(1, options.ParallelUploads) + 1
                }, message => Log(LogType.Warning, message));
            }
            catch
            {
                // The uploader owns the purger, even when construction fails.
                _options.CdnPurger?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Joins key segments with '/', dropping empty segments and duplicate slashes.
        /// </summary>
        public static string CombineKey(params string[] parts)
        {
            return string.Join("/", parts
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .Select(part => part.Replace("\\", "/").Trim().Trim('/'))
                .Where(part => part.Length > 0));
        }

        /// <summary>
        /// Catalogs (.json, Addressables 2.x catalog*.bin) and their .hash files. They keep the same name
        /// across content updates, so they must not be cached forever and must upload after the bundles.
        /// </summary>
        public static bool IsCatalogFile(string path)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();

            if (extension == ".json" || extension == ".hash")
                return true;

            return extension == ".bin" &&
                   Path.GetFileName(path).StartsWith("catalog", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Files whose name ends with a content hash (Bundle Naming Mode "Append Hash"). A new build gives
        /// changed content a new name, so these can be cached forever. Every other file can change under
        /// the same name.
        /// </summary>
        public static bool IsContentHashedFile(string path)
        {
            return !IsCatalogFile(path) && ContentHashedName.IsMatch(Path.GetFileName(path));
        }

        /// <summary>The Cache-Control a file is uploaded with: its first matching override, otherwise the default.</summary>
        public string GetCacheControl(string path)
        {
            return _cacheControlFor(path);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _client?.Dispose();
            _options.CdnPurger?.Dispose();
            _disposed = true;
        }

        /// <summary>
        /// Checks endpoint, credentials and bucket by listing the remote path.
        /// Does not need <see cref="UploadOptions.LocalFolder"/>.
        /// </summary>
        public async Task<string> TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            var prefix = RemotePrefix();

            try
            {
                var objects = await _client.ListObjectsAsync(prefix, cancellationToken, maxKeys: 1, firstPageOnly: true);
                var location = string.IsNullOrEmpty(prefix) ? "the bucket root" : prefix;

                return objects.Count == 0
                    ? $"Connected to '{_options.Bucket}'. No files under {location} yet."
                    : $"Connected to '{_options.Bucket}'. Files found under {location}.";
            }
            catch (S3Exception exception) when (exception.ErrorCode == "AccessDenied")
            {
                throw new InvalidOperationException(
                    exception.Message + "\nThe credentials work but lack permission. The key needs s3:ListBucket " +
                    "to compare local files with the bucket.", exception);
            }
        }

        /// <summary>
        /// Hashes the local folder, lists the remote path and compares them.
        /// </summary>
        public async Task<UploadPlan> CreatePlanAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            ValidateLocalFolder();

            if (_options.DeleteRemoteOnlyFiles && RemotePrefix().Length == 0)
            {
                throw new InvalidOperationException(
                    "Remote path is empty, so deleting remote-only files would consider the whole bucket. " +
                    "Set a remote folder or disable deletion.");
            }

            Log(LogType.Log, $"Hashing local files in {_options.LocalFolder}...");

            var localFiles = await FileHasher.ScanAsync(_options, cancellationToken,
                (hashed, total) => ProgressChanged?.Invoke(hashed, total));

            if (localFiles.Count == 0)
                throw new InvalidOperationException("Local folder contains no uploadable files after filters.");

            Log(LogType.Log, $"Local files: {localFiles.Count}. Listing remote files under {_options.RemotePath}...");

            var remoteFiles = await ListRemoteFilesAsync(cancellationToken);

            Log(LogType.Log, $"Remote files: {remoteFiles.Count}.");

            return BuildPlan(localFiles, remoteFiles);
        }

        /// <summary>
        /// Runs a plan from <see cref="CreatePlanAsync"/> made with the same options. Bundles upload first,
        /// then catalogs, then their .hash files. Players download a new catalog only when its hash
        /// changes, so the hash must change last, once the catalog and its bundles are in place.
        /// Each step starts only if the previous one fully succeeded.
        /// </summary>
        public async Task UploadAsync(UploadPlan plan, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (plan == null)
                throw new ArgumentNullException(nameof(plan));

            if (plan.Fingerprint != GetFingerprint())
            {
                throw new InvalidOperationException(
                    "The plan was made for different settings or a different build. Compare again.");
            }

            Log(LogType.Log, plan.GetSummary());

            var content = plan.ToUpload.Where(path => !IsCatalogFile(path)).ToList();
            var catalogs = plan.ToUpload.Where(path => IsCatalogFile(path) && !IsHashFile(path)).ToList();
            var hashes = plan.ToUpload.Where(IsHashFile).ToList();
            var progress = new ProgressCounter(plan.ToUpload.Count);

            await UploadFilesAsync(content, plan, progress, cancellationToken);
            await UploadFilesAsync(catalogs, plan, progress, cancellationToken);
            await UploadFilesAsync(hashes, plan, progress, cancellationToken);

            if (plan.DeletesRemoteOnly)
                await DeleteRemoteFilesAsync(plan.RemoteOnly, cancellationToken);
            else if (plan.RemoteOnly.Count > 0)
                Log(LogType.Log, $"Deletion disabled; kept {plan.RemoteOnly.Count} remote-only file(s).");

            if (_options.CdnPurger != null)
            {
                var changed = plan.ToUpload.Concat(plan.ToDelete).ToList();

                try
                {
                    await PurgeCdnAsync(changed, cancellationToken);
                }
                catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    // The files are already in the bucket, so comparing again finds nothing to do and the
                    // purge would never be retried. Report it separately so it can be.
                    throw new CdnPurgeException(changed, exception);
                }
            }

            Log(LogType.Log, "Upload finished.");
        }

        /// <summary>
        /// Compares and uploads in one step, without a review.
        /// </summary>
        public async Task CompareAndUploadAsync(CancellationToken cancellationToken = default)
        {
            var plan = await CreatePlanAsync(cancellationToken);
            await UploadAsync(plan, cancellationToken);
        }

        /// <summary>
        /// Purges the CDN for files relative to the remote path. Used after an upload, and to retry a
        /// purge that failed (see <see cref="CdnPurgeException"/>).
        /// </summary>
        public async Task PurgeCdnAsync(IReadOnlyList<string> files, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (_options.CdnPurger == null)
                throw new InvalidOperationException("No CDN purger is configured.");

            if (files == null || files.Count == 0)
                return;

            var objectKeys = files.Select(RemoteKey).ToList();

            await _options.CdnPurger.PurgeAsync(objectKeys, cancellationToken);

            Log(LogType.Log, $"{_options.CdnPurger.Name} purged {objectKeys.Count} file(s).");
        }

        private async Task<Dictionary<string, RemoteFile>> ListRemoteFilesAsync(CancellationToken cancellationToken)
        {
            var prefix = RemotePrefix();
            var objects = await _client.ListObjectsAsync(prefix, cancellationToken);
            var files = new Dictionary<string, RemoteFile>(StringComparer.Ordinal);

            foreach (var item in objects)
            {
                // Skip "folder" placeholder objects created by some consoles.
                if (string.IsNullOrEmpty(item.Key) || item.Key.EndsWith("/", StringComparison.Ordinal))
                    continue;

                var relativePath = item.Key.Substring(prefix.Length);

                if (relativePath.Length > 0)
                    files[relativePath] = new RemoteFile { ETag = item.ETag, Size = item.Size };
            }

            return files;
        }

        private async Task UploadFilesAsync(
            List<string> files,
            UploadPlan plan,
            ProgressCounter progress,
            CancellationToken cancellationToken)
        {
            if (files.Count == 0)
                return;

            var errors = new ConcurrentBag<string>();

            using var semaphore = new SemaphoreSlim(Math.Max(1, _options.ParallelUploads));

            var tasks = files.Select(async file =>
            {
                await semaphore.WaitAsync(cancellationToken);

                try
                {
                    await UploadFileAsync(file, plan.LocalFiles[file].Md5, cancellationToken);
                    ProgressChanged?.Invoke(progress.Increment(), progress.Total);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    errors.Add($"{file}: {exception.Message}");
                    Log(LogType.Error, $"Upload failed: {file}\n{exception.Message}");
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);

            if (!errors.IsEmpty)
            {
                var message = new StringBuilder();
                message.AppendLine($"Upload failed for {errors.Count} file(s):");

                foreach (var error in errors)
                    message.AppendLine(error);

                throw new IOException(message.ToString());
            }
        }

        private async Task UploadFileAsync(string file, string expectedMd5, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();

            var localPath = Path.Combine(_options.LocalFolder, file);

            // SHA-256 signs the request; MD5 proves the file is what was reviewed and lets the
            // server reject a corrupted transfer.
            var hashes = await Task.Run(() => FileHasher.ComputeUploadHashes(localPath), cancellationToken);

            if (!string.Equals(hashes.Md5Hex, expectedMd5, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("File changed after comparing. Compare again.");

            await _client.PutObjectAsync(
                RemoteKey(file),
                () => new StreamContent(File.OpenRead(localPath), 81920),
                hashes.Sha256Hex,
                hashes.Md5Base64,
                GetContentType(localPath),
                _cacheControlFor(localPath),
                _options.PublicRead,
                cancellationToken);

            Log(LogType.Log, $"Uploaded: {file}");
        }

        private async Task DeleteRemoteFilesAsync(List<string> files, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();

            for (var start = 0; start < files.Count; start += MaxKeysPerDelete)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var keys = files.Skip(start).Take(MaxKeysPerDelete).Select(RemoteKey).ToList();
                var errors = await _client.DeleteObjectsAsync(keys, cancellationToken);

                if (errors.Count > 0)
                {
                    foreach (var error in errors)
                        Log(LogType.Error, $"Delete failed: {error.Key} - {error.Code} {error.Message}");

                    throw new IOException($"Failed deleting {errors.Count} remote file(s).");
                }

                Log(LogType.Log, $"Deleted {keys.Count} remote file(s).");
            }
        }

        private UploadPlan BuildPlan(Dictionary<string, LocalFile> localFiles, Dictionary<string, RemoteFile> remoteFiles)
        {
            var plan = new UploadPlan
            {
                RemotePath = _options.RemotePath,
                DeletesRemoteOnly = _options.DeleteRemoteOnlyFiles,
                LocalFiles = localFiles,
                RemoteFiles = remoteFiles,
                Fingerprint = GetFingerprint()
            };

            foreach (var local in localFiles.OrderBy(file => file.Key, StringComparer.Ordinal))
            {
                var reason = GetUploadReason(local.Value, remoteFiles.TryGetValue(local.Key, out var remote) ? remote : null);

                if (reason == null)
                {
                    plan.Unchanged.Add(local.Key);
                }
                else
                {
                    plan.ToUpload.Add(local.Key);
                    plan.Reasons[local.Key] = reason.Value;
                }
            }

            plan.RemoteOnly.AddRange(remoteFiles.Keys
                .Where(file => !localFiles.ContainsKey(file))
                .OrderBy(file => file, StringComparer.Ordinal));

            var cannotCompare = plan.Reasons.Values.Count(reason => reason == UploadReason.CannotCompare);

            if (cannotCompare > 0)
            {
                Log(LogType.Warning,
                    $"{cannotCompare} remote file(s) have an ETag that is not an MD5 (multipart or encrypted upload), " +
                    "so they cannot be compared and will be uploaded again.");
            }

            return plan;
        }

        private UploadReason? GetUploadReason(LocalFile local, RemoteFile remote)
        {
            if (remote == null)
                return UploadReason.New;

            if (!_options.SkipUnchangedFiles)
                return UploadReason.Forced;

            if (remote.Size != local.Size)
                return UploadReason.Changed;

            if (!Md5Pattern.IsMatch(remote.ETag ?? ""))
                return UploadReason.CannotCompare;

            return string.Equals(remote.ETag, local.Md5, StringComparison.OrdinalIgnoreCase)
                ? (UploadReason?)null
                : UploadReason.Changed;
        }

        private string GetFingerprint()
        {
            return string.Join("|",
                _options.Endpoint?.Trim(),
                _options.Bucket?.Trim(),
                _options.RemotePath,
                string.IsNullOrWhiteSpace(_options.LocalFolder) ? "" : Path.GetFullPath(_options.LocalFolder),
                _options.SkipUnchangedFiles,
                _options.DeleteRemoteOnlyFiles);
        }

        /// <summary>Remote path with a trailing slash, so listing never matches sibling folders.</summary>
        private string RemotePrefix()
        {
            var root = CombineKey(_options.RemotePath);
            return root.Length == 0 ? "" : root + "/";
        }

        /// <summary>
        /// The relative path is appended unchanged: it must match the listed keys exactly, or a file
        /// would be uploaded under one key and deleted under another.
        /// </summary>
        private string RemoteKey(string file)
        {
            return RemotePrefix() + file;
        }

        private static bool IsHashFile(string path)
        {
            return string.Equals(Path.GetExtension(path), ".hash", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetContentType(string filePath)
        {
            return Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".json" => "application/json",
                ".png" => "image/png",
                ".jpg" => "image/jpeg",
                ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".txt" => "text/plain",
                ".xml" => "application/xml",
                _ => "application/octet-stream"
            };
        }

        private void ValidateOptions()
        {
            if (string.IsNullOrWhiteSpace(_options.Endpoint))
                throw new InvalidOperationException("Endpoint is empty.");

            if (string.IsNullOrWhiteSpace(_options.Bucket))
                throw new InvalidOperationException("Bucket is empty.");

            if (string.IsNullOrWhiteSpace(_options.AccessKey))
                throw new InvalidOperationException("Access key is empty.");

            if (string.IsNullOrEmpty(_options.SecretKey))
                throw new InvalidOperationException("Secret key is missing. Enter it in the uploader settings.");
        }

        private void ValidateLocalFolder()
        {
            if (string.IsNullOrWhiteSpace(_options.LocalFolder))
                throw new InvalidOperationException("Local folder is empty.");

            if (!Directory.Exists(_options.LocalFolder))
                throw new DirectoryNotFoundException($"Local folder not found: {_options.LocalFolder}");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(S3Uploader));
        }

        private void Log(LogType type, string message)
        {
            Debug.unityLogger.Log(type, LogPrefix + message);
            LogReceived?.Invoke(type, message);
        }

        private sealed class ProgressCounter
        {
            private int _completed;

            public ProgressCounter(int total)
            {
                Total = total;
            }

            public int Total { get; }

            public int Increment()
            {
                return Interlocked.Increment(ref _completed);
            }
        }
    }
}
