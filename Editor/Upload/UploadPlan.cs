using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DevDude.AddressablesUploader
{
    public sealed class LocalFile
    {
        /// <summary>Lowercase hex MD5.</summary>
        public string Md5;

        public long Size;
    }

    public sealed class RemoteFile
    {
        /// <summary>Lowercase ETag without quotes.</summary>
        public string ETag;

        public long Size;
    }

    /// <summary>Why a file is in <see cref="UploadPlan.ToUpload"/>.</summary>
    public enum UploadReason
    {
        New,
        Changed,

        /// <summary>The remote ETag is not an MD5 (multipart or encrypted upload), so it cannot be compared.</summary>
        CannotCompare,

        /// <summary>Skipping unchanged files is disabled.</summary>
        Forced
    }

    /// <summary>
    /// Result of comparing a local build with the files in the bucket.
    /// </summary>
    public class UploadPlan
    {
        public string RemotePath;

        /// <summary>New or changed files, sorted.</summary>
        public List<string> ToUpload = new();

        public Dictionary<string, UploadReason> Reasons = new(StringComparer.Ordinal);

        /// <summary>Files whose remote copy matches.</summary>
        public List<string> Unchanged = new();

        /// <summary>Remote files under <see cref="RemotePath"/> that are not in the local build.</summary>
        public List<string> RemoteOnly = new();

        /// <summary>Whether <see cref="RemoteOnly"/> files are deleted by the upload.</summary>
        public bool DeletesRemoteOnly;

        /// <summary>Local files by relative path, as hashed when the plan was made.</summary>
        public Dictionary<string, LocalFile> LocalFiles = new(StringComparer.Ordinal);

        /// <summary>Remote files by path relative to <see cref="RemotePath"/>.</summary>
        public Dictionary<string, RemoteFile> RemoteFiles = new(StringComparer.Ordinal);

        /// <summary>Identifies the endpoint, bucket, folders and options the plan was made for.</summary>
        public string Fingerprint;

        public IReadOnlyList<string> ToDelete => DeletesRemoteOnly ? RemoteOnly : Array.Empty<string>();

        public bool HasChanges => ToUpload.Count > 0 || ToDelete.Count > 0;

        public long UploadSize => ToUpload.Sum(file => LocalFiles.TryGetValue(file, out var info) ? info.Size : 0);

        public string GetSummary()
        {
            return new StringBuilder()
                .AppendLine($"Remote:    {RemotePath}")
                .AppendLine($"Upload:    {ToUpload.Count}")
                .AppendLine($"Unchanged: {Unchanged.Count}")
                .AppendLine(DeletesRemoteOnly
                    ? $"Delete:    {RemoteOnly.Count}"
                    : $"Delete:    0 ({RemoteOnly.Count} remote-only files kept)")
                .ToString();
        }
    }
}
