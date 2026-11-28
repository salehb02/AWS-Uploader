# Addressables S3 Uploader

Compare a Unity Addressables build with the files in an S3-compatible bucket, upload only what
changed, and optionally purge the CDN in front of it.

There are no third-party DLLs: requests are signed with AWS Signature V4 by a small built-in client,
so the package cannot conflict with another copy of the AWS SDK in your project.

## Requirements

- Unity 2022.3 or newer
- An S3-compatible bucket: AWS S3, ArvanCloud Object Storage, Cloudflare R2, Backblaze B2, MinIO,
  or a compatible service
- Addressables builds under `<project>/ServerData/<build folder>/<version>/<platform>`, where the
  build folder may be nested, such as `MyGame` or `Company/MyGame`

## Install

In Unity, open **Window > Package Manager**, select **+ > Add package from git URL**, and enter:

```text
https://github.com/salehb02/AWS-Uploader.git#2.0.0
```

## Setup (once per project)

1. Open **Tools > DevDude > Addressables Uploader** and select **Create Settings**
   (or **Assets > Create > DevDude > Addressables Uploader Settings**).
2. In the settings Inspector, fill in the fields. A box at the top lists anything still missing.
   - **Storage**: pick a provider from **Presets**, then enter the bucket, access key ID and secret
     key. **Advanced** holds the region and path-style option. Select **Test Connection** to check.
   - **Folders**: **Browse** to the folder inside `ServerData` that holds your version folders.
     The Inspector shows the versions it found and where files will be uploaded.
   - **Upload** and **CDN**: the defaults suit versioned Addressables builds.

### Secrets

The secret key and the Arvan API key are stored in EditorPrefs on this computer, keyed to the
settings asset. They are never written to the asset or committed, so each teammate enters their own
once. EditorPrefs is plain text (the registry on Windows, a plist on macOS), so use keys that have
only the permissions listed below. Environment variables are not read; code that builds
`UploadOptions` itself must set `UploadOptions.SecretKey`.

### Settings reference

| Field | Guidance |
| --- | --- |
| Endpoint | Provider endpoint without bucket or path, e.g. `https://s3.ir-thr-at1.arvanstorage.ir` |
| Region (Advanced) | Only when your provider requires one. Defaults to `us-east-1` |
| Path-Style URLs (Advanced) | On for most S3-compatible providers; off for AWS S3 virtual-hosted endpoints |
| Build Folder | Folder inside `ServerData` that holds version folders |
| Remote Folder | Folder inside the bucket, usually `Addressables` |
| Skip Unchanged Files | Turn off for one upload to replace every file, e.g. after fixing metadata |
| Delete Remote-Only Files | Delete files in the remote build folder that are not in the local build |
| Public Read (Advanced) | Only when the bucket or CDN requires public-read objects |
| Cache-Control (Advanced) | `no-cache` for catalogs and `.hash` files; `public, max-age=31536000, immutable` for bundles |

## Upload a build

1. Build Addressables.
2. Open **Tools > DevDude > Addressables Uploader**. The latest version and your active platform
   are selected; change them in **Build** if needed.
3. Select **Compare with Bucket**. The window lists each file to upload (new, changed) or delete,
   with sizes. Nothing changes yet.
4. Select **Upload** and confirm. What you reviewed is exactly what runs: if a file, the settings
   or the selected build changed since comparing, the window asks you to compare again.

### How files are compared

The uploader lists the files under `<remote folder>/<version>/<platform>/` in the bucket and compares
each local file with its remote copy: a different size means changed, otherwise the local MD5 is
compared with the remote ETag. There is no manifest file, so the comparison always reflects what is
really in the bucket.

An ETag is only an MD5 for single-part uploads without SSE-KMS encryption. Files uploaded another way
are shown as **can't compare** and uploaded once more; after that they compare normally. Uploads send
`Content-MD5`, so the storage rejects a corrupted transfer.

Bundles upload first; catalogs (`.json`, or `catalog*.bin` in Addressables 2.x) and `.hash` files
upload only after every bundle succeeded, so players never get a catalog that references missing
bundles. If an upload fails, compare again: files that made it show as unchanged.

With **Delete Remote-Only Files** on, remote files in the build's folder that are missing locally
are deleted in batches of 1000. With it off, the window says how many are kept.

Upgrading from 1.x: the old `.upload-manifest.json` appears as a remote-only file. Delete it, or let
one upload with **Delete Remote-Only Files** on remove it.

### Required permissions

The access key needs `s3:ListBucket` on the bucket, `s3:PutObject` on the upload prefix,
`s3:PutObjectAcl` when **Public Read** is on, and `s3:DeleteObject` when **Delete Remote-Only Files**
is on.

## ArvanCloud CDN purge

1. In **CDN**, set **Purge After Upload** to `ArvanCloud`.
2. Set **CDN Domain** to the public domain only, e.g. `cdn.example.com` (no `https://` or path).
3. Create an Arvan API key that can purge the CDN cache and paste it into **API Key**.

Uploaded and deleted files are purged after all S3 work succeeded. Purge requests are batched and
retried. If the purge still fails, the files stay uploaded and the window offers **Retry CDN Purge**.

## Add another CDN

Implement `ICdnPurger` and convert the object keys it receives to the URLs your CDN expects.

```csharp
public sealed class MyCdnPurger : ICdnPurger
{
    public string Name => "My CDN";

    public Task PurgeAsync(IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken = default)
    {
        // Call the CDN purge API for objectKeys here.
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
```

From code, assign it to `UploadOptions.CdnPurger`. To offer it in the settings Inspector, add it to
`CdnProvider` and construct it in `UploaderSettings.CreateCdnPurger`.

## Upload from code

```csharp
var options = settings.CreateUploadOptions(localFolder, version, platform, includeCdnPurger: true);

using var uploader = new S3Uploader(options);
var plan = await uploader.CreatePlanAsync();   // review plan.ToUpload / plan.ToDelete
await uploader.UploadAsync(plan);
```

## Troubleshooting

| Problem | Check |
| --- | --- |
| `Secret key is missing` | Paste it into **Secret Key** in the settings Inspector. |
| Connection fails | Check endpoint, bucket, access key, secret key, region and path-style setting, then **Test Connection**. |
| `AccessDenied` when comparing | The key needs `s3:ListBucket` on the bucket. |
| No build is found | Check that builds exist under `ServerData/<build folder>/<version>/<platform>`. |
| `SignatureDoesNotMatch` | Check the secret key and region. Non-AWS providers default to `us-east-1`. |
| `File changed after comparing` | Compare again after the build finishes. |
| CDN still serves old files | Check that **CDN Domain** is the public domain, the API key can purge, and the CDN points at the same paths. |
| Players get `AccessDenied` | Turn on **Public Read** only if your CDN needs public objects, or configure private-origin access in the CDN. |
| Unity reports an unsupported `Content-Encoding` | Files uploaded by 1.0.x used chunked encoding. Turn off **Skip Unchanged Files** for one upload, then back on. |
