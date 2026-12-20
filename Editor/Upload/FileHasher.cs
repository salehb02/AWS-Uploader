using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DevDude.AddressablesUploader.S3;

namespace DevDude.AddressablesUploader
{
    public readonly struct FileHashes
    {
        public FileHashes(byte[] md5, byte[] sha256)
        {
            Md5Hex = SigV4Signer.ToHex(md5);
            Md5Base64 = Convert.ToBase64String(md5);
            Sha256Hex = SigV4Signer.ToHex(sha256);
        }

        public string Md5Hex { get; }
        public string Md5Base64 { get; }
        public string Sha256Hex { get; }
    }

    public static class FileHasher
    {
        /// <summary>
        /// Lowercase hex MD5 of a file, comparable with the ETag of a single-part S3 upload.
        /// </summary>
        public static string ComputeMd5(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            using var md5 = MD5.Create();

            return SigV4Signer.ToHex(md5.ComputeHash(stream));
        }

        /// <summary>
        /// MD5 (for Content-MD5 and ETag comparison) and SHA-256 (for SigV4) in a single read.
        /// </summary>
        public static FileHashes ComputeUploadHashes(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            using var md5 = MD5.Create();
            using var sha256 = SHA256.Create();

            var buffer = new byte[81920];
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                md5.TransformBlock(buffer, 0, read, null, 0);
                sha256.TransformBlock(buffer, 0, read, null, 0);
            }

            md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            return new FileHashes(md5.Hash, sha256.Hash);
        }

        /// <summary>
        /// Hashes every uploadable file below the local folder on a background thread.
        /// Keys are relative paths with forward slashes.
        /// </summary>
        /// <param name="progress">hashedFiles, totalFiles. Called from the background thread.</param>
        public static Task<Dictionary<string, LocalFile>> ScanAsync(
            UploadOptions options,
            CancellationToken cancellationToken = default,
            Action<int, int> progress = null)
        {
            return Task.Run(() => ScanLocalFiles(options, cancellationToken, progress), cancellationToken);
        }

        public static Dictionary<string, LocalFile> ScanLocalFiles(
            UploadOptions options,
            CancellationToken cancellationToken = default,
            Action<int, int> progress = null)
        {
            var ignoredExtensions = new HashSet<string>(options.IgnoredExtensions, StringComparer.OrdinalIgnoreCase);
            var ignoredFiles = new HashSet<string>(options.IgnoredFiles, StringComparer.OrdinalIgnoreCase);
            var toHash = new List<(string Path, string RelativePath)>();

            foreach (var file in Directory.GetFiles(options.LocalFolder, "*", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(options.LocalFolder, file).Replace("\\", "/");

                if (!ShouldIgnore(file, relativePath, options, ignoredExtensions, ignoredFiles))
                    toHash.Add((file, relativePath));
            }

            var files = new Dictionary<string, LocalFile>(StringComparer.Ordinal);

            foreach (var (file, relativePath) in toHash)
            {
                cancellationToken.ThrowIfCancellationRequested();

                files[relativePath] = new LocalFile
                {
                    Md5 = ComputeMd5(file),
                    Size = new FileInfo(file).Length
                };

                progress?.Invoke(files.Count, toHash.Count);
            }

            return files;
        }

        private static bool ShouldIgnore(
            string file,
            string relativePath,
            UploadOptions options,
            HashSet<string> ignoredExtensions,
            HashSet<string> ignoredFiles)
        {
            var fileName = Path.GetFileName(file);

            if (options.IgnoreHiddenFiles)
            {
                // Dot-files and dot-folders are hidden on macOS/Linux; the attribute covers Windows files.
                if (relativePath.StartsWith(".", StringComparison.Ordinal) ||
                    relativePath.Contains("/.", StringComparison.Ordinal))
                    return true;

                if ((File.GetAttributes(file) & FileAttributes.Hidden) != 0)
                    return true;
            }

            return ignoredExtensions.Contains(Path.GetExtension(file)) || ignoredFiles.Contains(fileName);
        }
    }
}
