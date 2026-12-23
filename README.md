# Addressables Uploader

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
- Optional: Addressables 1.21 or newer, for the profile check and **Build Content**. Without it the
  uploader still works from the folders in `ServerData`.

## Install

In Unity, open **Window > Package Manager**, select **+ > Add package from git URL**, and enter:

```text
https://github.com/salehb02/Addressables-Uploader.git#3.0.1
```

## Setup (once per project)

1. Open **Tools > DevDude > Addressables Uploader** and select **Create Settings**
   (or **Assets > Create > DevDude > Addressables Uploader Settings**).
2. In the settings Inspector, fill in the fields. A box at the top lists anything still missing.
   - **Storage**: pick a provider from **Presets**, then enter the bucket, access key ID and secret
     key. **Advanced** holds the region and path-style option. Select **Test Connection** to check.
   - **Folders**: **Browse** to the folder inside `ServerData` that holds your version folders.
     The Inspector shows the versions it found and where files will be uploaded.
   - **Upload**, **Cache-Control** and **CDN**: the defaults suit versioned Addressables builds.

### Secrets

The access key ID, the secret key and the Arvan API key are stored in EditorPrefs on this computer,
keyed to the settings asset. They are never written to the asset or committed, so each teammate
enters their own once and can use their own keys. EditorPrefs is plain text (the registry on Windows,
a plist on macOS), so use keys that have only the permissions listed below. Code that builds
`UploadOptions` itself must set `UploadOptions.AccessKey` and `UploadOptions.SecretKey`.

These environment variables take precedence over the stored keys, for every settings asset; the
Inspector says when one is in use. CI machines need nothing stored.

| Variable | Key |
| --- | --- |
| `ADDRESSABLES_UPLOAD_ACCESS_KEY` | Access key ID |
| `ADDRESSABLES_UPLOAD_SECRET_KEY` | Secret key |
| `ADDRESSABLES_UPLOAD_ARVAN_API_KEY` | Arvan API key, when **Purge After Upload** is `ArvanCloud` |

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
| Catalog Cache-Control | `no-cache`. For catalogs, `.hash` files and every file without a content hash in its name |
| Hashed Bundle Cache-Control | `public, max-age=31536000, immutable`. Only for bundles named `<name>_<32-character hash>.bundle` (Bundle Naming Mode **Append Hash**) |
| Cache-Control overrides | Cache-Control for specific files instead of the two above. See [Cache-Control overrides](#cache-control-overrides) |

## Upload a build

1. Open **Tools > DevDude > Addressables Uploader**.
2. In **Build**, pick the Addressables **Profile** and select **Build Content**, or build Addressables
   yourself. **Build Content** deletes the profile's previous remote build in `ServerData` first, so
   the folder holds only this build and the remote-only list is exact. It keeps
   `addressables_content_state.bin`, which content updates need, and builds for the active platform.
3. The latest version and your active platform are selected; change them in **Build** if needed.
4. Select **Compare with Bucket**. The window lists each file to upload (new, changed) or delete,
   and the remote files not in this build that it keeps, with sizes. Nothing changes yet.
5. Select **Upload** and confirm. What you reviewed is exactly what runs: if a file, the settings
   or the selected build changed since comparing, the window asks you to compare again.

### Profile check

With Addressables installed, the **Build** section lists the URLs the selected profile loads remote
content from (hover one for the groups using it) and checks them against the upload path. A remote
group that builds to `ServerData/<build folder>/1.2.0/Android` uploads to
`<remote folder>/1.2.0/Android`, so its load path must end with that, for example
`https://cdn.example.com/<remote folder>/1.2.0/Android`. The window warns when a remote group or the
remote catalog loads from somewhere else, or builds outside the build folder, and the upload
confirmation repeats the warning. Paths are evaluated for the active platform and app version, and
the same layout is assumed for the other versions and platforms.

### How files are compared

The uploader lists the files under `<remote folder>/<version>/<platform>/` in the bucket and compares
each local file with its remote copy: a different size means changed, otherwise the local MD5 is
compared with the remote ETag. There is no manifest file, so the comparison always reflects what is
really in the bucket.

An ETag is only an MD5 for single-part uploads without SSE-KMS encryption. Files uploaded another way
are shown as **can't compare** and uploaded once more; after that they compare normally. Uploads send
`Content-MD5`, so the storage rejects a corrupted transfer.

Files upload in three steps, each only after the previous one fully succeeded: bundles, then
catalogs (`.json`, or `catalog*.bin` in Addressables 2.x), then `.hash` files. Players download a new
catalog only when its hash changes, so the hash changes last, once the catalog and every bundle it
references are in place. If an upload fails, compare again: files that made it show as unchanged.

Only bundles whose name ends with a content hash get the long Cache-Control: a new build gives
changed content a new name. Every other file can change under the same name, so it gets the catalog
Cache-Control. Set the remote groups' **Bundle Naming Mode** to **Append Hash** (the default) to get
long caching for bundles.

With **Delete Remote-Only Files** on, remote files in the build's folder that are missing locally
are deleted in batches of 1000. With it off, the window lists them as kept.

### Cache-Control overrides

In the settings Inspector, **Cache-Control** holds the two defaults (**Catalog Cache-Control** and
**Hashed Bundle Cache-Control**) and a list of overrides. Each override is a file and the
Cache-Control it gets instead of the default:

- **File** is a file name; `*` matches any text and case is ignored, e.g. `settings.json`, `*.json`
  or `ui_main_*.bundle`. Folders are ignored: the name matches in any folder.
- The first matching row wins; drag rows to reorder them. Files no row matches get the defaults.
- An empty Cache-Control sends no header, so the CDN's default applies.
- **Add From Build...** lists the files of your latest build. Picking one adds a row for it, starting
  with the Cache-Control it gets today. A content hash or a catalog version in the name becomes `*`
  (`ui_main_<hash>.bundle` gives `ui_main_*.bundle`), so the row still matches after the next build.
- A row that gives catalogs or `.hash` files a long cache shows a warning: players would keep the
  old catalog and miss new content.

After comparing, hover a file in the window's list to see the Cache-Control it will be uploaded
with. Changing a default or an override after comparing asks you to compare again. Uploads from CI
use the same settings. Files already in the bucket keep their old Cache-Control until uploaded
again; turn off **Skip Unchanged Files** for one upload to apply a change to them.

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

## Upload from CI

Set the keys in the environment variables above, then run:

```text
Unity -batchmode -quit -projectPath . -buildTarget Android \
      -executeMethod DevDude.AddressablesUploader.CommandLineUploader.Upload \
      -uploadBuild -uploadProfile Production
```

It compares the build with the bucket and uploads what changed, in the same order as the window,
then purges the CDN when the settings asset says to. The editor exits with code 1 when anything
fails, including a CDN purge after a successful upload.

| Option | Meaning |
| --- | --- |
| `-uploadSettings <path>` | Settings asset, e.g. `Assets/UploaderSettings.asset`. Default: the project's only settings asset. |
| `-uploadBuild` | Run **Build Content** first: a clean content build for the active build target. |
| `-uploadProfile <name>` | Addressables profile to build and check. Default: the active profile. |
| `-uploadVersion <name>` | Version folder to upload. Default: the version just built, otherwise the latest. |
| `-uploadPlatform <name>` | Platform folder to upload. Default: the one just built, otherwise the active build target. |
| `-uploadDeleteRemoteOnly` | Delete remote-only files. The asset's **Delete Remote-Only Files** applies only to the window, where you confirm; CI deletes only with this option. |
| `-uploadSkipProfileCheck` | Upload even when the profile check fails. Without it, a mismatch between the profile's load paths and the upload path fails the run. |

`CommandLineUploader.Run(args)` does the same from your own build script, with the arguments as a
list; it throws instead of exiting.

## Upload from code

```csharp
var options = settings.CreateUploadOptions(localFolder, version, platform, includeCdnPurger: true);

using var uploader = new S3Uploader(options);
var plan = await uploader.CreatePlanAsync();   // review plan.ToUpload / plan.ToDelete
await uploader.UploadAsync(plan);
```

## Upgrading

### From 3.0.0 or older: new package name

The package is now `com.devdude.addressables-uploader` (it was `com.devdude.aws-uploader`), and the
repository is `Addressables-Uploader`. Unity treats the new name as a different package, so remove the
old one in the Package Manager before adding the new version. Settings assets and stored keys are kept.

### From 2.0.0 to 3.0.0

- The access key ID moves from the settings asset to this computer the first time the settings or
  the uploader window are opened. Save and commit the asset so the key leaves version control;
  teammates then enter their own access key ID once.
- Code: `UploaderSettings.accessKey` is gone. Read `UploaderSettings.AccessKey` instead, which comes
  from this computer or `ADDRESSABLES_UPLOAD_ACCESS_KEY`. `UploadOptions.AccessKey` is unchanged.
- The `ADDRESSABLES_UPLOAD_*` environment variables now override the keys stored on a computer,
  in the editor too.
- **Catalog Cache-Control** and **Hashed Bundle Cache-Control** moved from **Upload > Advanced** to
  the new **Cache-Control** section. Their values are kept.
- Only bundles with a content hash in their name get the long Cache-Control now; other files get the
  catalog value. Files already in the bucket keep their Cache-Control until uploaded again. To apply
  the new rule to them, turn off **Skip Unchanged Files** for one upload.

### From 1.x

The old `.upload-manifest.json` appears as a remote-only file. Delete it, or let one upload with
**Delete Remote-Only Files** on remove it.

## Troubleshooting

| Problem | Check |
| --- | --- |
| `Access key ID is missing` or `Secret key is missing` | Paste it into the settings Inspector. Keys are stored per computer, so each teammate enters their own. In CI, set the environment variables. |
| A profile load path warning | Change **Remote Folder** or the profile's remote load path so the load path ends with the upload path the window shows. |
| Connection fails | Check endpoint, bucket, access key, secret key, region and path-style setting, then **Test Connection**. |
| `AccessDenied` when comparing | The key needs `s3:ListBucket` on the bucket. |
| No build is found | Check that builds exist under `ServerData/<build folder>/<version>/<platform>`. |
| `SignatureDoesNotMatch` | Check the secret key and region. Non-AWS providers default to `us-east-1`. |
| `File changed after comparing` | Compare again after the build finishes. |
| CDN still serves old files | Check that **CDN Domain** is the public domain, the API key can purge, and the CDN points at the same paths. |
| Players get `AccessDenied` | Turn on **Public Read** only if your CDN needs public objects, or configure private-origin access in the CDN. |
| Unity reports an unsupported `Content-Encoding` | Files uploaded by 1.0.x used chunked encoding. Turn off **Skip Unchanged Files** for one upload, then back on. |
