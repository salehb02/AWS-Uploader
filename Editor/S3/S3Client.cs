using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace DevDude.AddressablesUploader.S3
{
    internal sealed class S3ClientOptions
    {
        public string Endpoint;
        public string Bucket;
        public string AccessKey;
        public string SecretKey;
        public bool ForcePathStyle = true;

        /// <summary>Signing region. When empty it is taken from an AWS endpoint, otherwise us-east-1.</summary>
        public string Region;

        /// <summary>Total attempts per request, including the first one.</summary>
        public int MaxAttempts = 3;

        public TimeSpan Timeout = TimeSpan.FromMinutes(15);

        /// <summary>Simultaneous connections to the endpoint. Mono defaults to 2 per host.</summary>
        public int MaxConnections = 4;
    }

    internal sealed class S3ObjectInfo
    {
        public string Key;

        /// <summary>Lowercase ETag without quotes. Equals the MD5 hex for single-part uploads.</summary>
        public string ETag;

        public long Size;
    }

    internal sealed class S3DeleteError
    {
        public string Key;
        public string Code;
        public string Message;
    }

    /// <summary>
    /// Minimal dependency-free S3 client covering the operations the uploader needs.
    /// </summary>
    internal sealed class S3Client : IDisposable
    {
        private const string Service = "s3";
        private const string DefaultRegion = "us-east-1";

        private static readonly Regex AwsRegionPattern =
            new(@"(?:^|\.)s3[.-](?:dualstack\.)?([a-z0-9-]+)\.amazonaws\.com(?:\.cn)?$", RegexOptions.IgnoreCase);

        private readonly S3ClientOptions _options;
        private readonly Uri _endpoint;
        private readonly string _region;
        private readonly HttpClient _http;
        private readonly Action<string> _logWarning;

        // Corrects for a local clock that differs from the server clock.
        private TimeSpan _clockOffset = TimeSpan.Zero;

        public S3Client(S3ClientOptions options, Action<string> logWarning = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logWarning = logWarning;

            if (string.IsNullOrWhiteSpace(options.Bucket))
                throw new ArgumentException("Bucket is empty.", nameof(options));

            if (string.IsNullOrWhiteSpace(options.AccessKey) || string.IsNullOrEmpty(options.SecretKey))
                throw new ArgumentException("S3 credentials are empty.", nameof(options));

            _endpoint = ParseEndpoint(options.Endpoint);
            _region = string.IsNullOrWhiteSpace(options.Region)
                ? DetectRegion(_endpoint.Host)
                : options.Region.Trim();

            _http = new HttpClient { Timeout = options.Timeout };
            RaiseConnectionLimit();
        }

        /// <summary>
        /// Unity's Mono HTTP stack honours ServicePointManager, which allows only 2 connections per host,
        /// so parallel uploads would silently run two at a time. .NET Core ignores this setting.
        /// </summary>
        private void RaiseConnectionLimit()
        {
            try
            {
                var (uri, _, _) = BuildUri(new S3Request { Method = HttpMethod.Get });
#pragma warning disable SYSLIB0014
                var servicePoint = ServicePointManager.FindServicePoint(uri);
#pragma warning restore SYSLIB0014
                var limit = Math.Max(2, _options.MaxConnections);

                if (servicePoint.ConnectionLimit < limit)
                    servicePoint.ConnectionLimit = limit;
            }
            catch (Exception)
            {
                // Not supported on this runtime; uploads still work, just with fewer connections.
            }
        }

        public void Dispose()
        {
            _http.Dispose();
        }

        /// <summary>
        /// Lists every object under a prefix, following continuation tokens.
        /// </summary>
        public async Task<List<S3ObjectInfo>> ListObjectsAsync(
            string prefix,
            CancellationToken cancellationToken,
            int maxKeys = 1000,
            bool firstPageOnly = false)
        {
            var objects = new List<S3ObjectInfo>();
            string continuationToken = null;

            do
            {
                var query = new List<KeyValuePair<string, string>>
                {
                    new("list-type", "2"),
                    new("max-keys", maxKeys.ToString(CultureInfo.InvariantCulture))
                };

                if (!string.IsNullOrEmpty(prefix))
                    query.Add(new KeyValuePair<string, string>("prefix", prefix));

                if (continuationToken != null)
                    query.Add(new KeyValuePair<string, string>("continuation-token", continuationToken));

                var response = await SendAsync(new S3Request
                {
                    Method = HttpMethod.Get,
                    Query = query,
                    PayloadHash = SigV4Signer.EmptyPayloadHash
                }, cancellationToken).ConfigureAwait(false);

                var root = XDocument.Parse(Encoding.UTF8.GetString(response.Body)).Root;

                if (root == null)
                    throw new InvalidDataException("S3 returned an empty listing response.");

                foreach (var element in root.Elements().Where(e => e.Name.LocalName == "Contents"))
                {
                    objects.Add(new S3ObjectInfo
                    {
                        Key = S3Exception.ChildValue(element, "Key"),
                        ETag = (S3Exception.ChildValue(element, "ETag") ?? "").Trim('"').ToLowerInvariant(),
                        Size = long.TryParse(S3Exception.ChildValue(element, "Size"), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var size) ? size : -1
                    });
                }

                var truncated = string.Equals(S3Exception.ChildValue(root, "IsTruncated"), "true",
                    StringComparison.OrdinalIgnoreCase);

                continuationToken = truncated ? S3Exception.ChildValue(root, "NextContinuationToken") : null;

                if (truncated && string.IsNullOrEmpty(continuationToken) && !firstPageOnly)
                    throw new InvalidDataException("S3 listing was truncated but returned no continuation token.");
            }
            while (continuationToken != null && !firstPageOnly);

            return objects;
        }

        /// <summary>Uploads an object with a single PUT (up to 5 GB).</summary>
        /// <param name="contentFactory">Creates a fresh body for each attempt.</param>
        /// <param name="payloadSha256Hex">Lowercase hex SHA-256 of the body.</param>
        /// <param name="contentMd5Base64">Base64 MD5 of the body; the server rejects a corrupted upload.</param>
        public Task PutObjectAsync(
            string key,
            Func<HttpContent> contentFactory,
            string payloadSha256Hex,
            string contentMd5Base64,
            string contentType,
            string cacheControl,
            bool publicRead,
            CancellationToken cancellationToken)
        {
            var request = new S3Request
            {
                Method = HttpMethod.Put,
                Key = key,
                ContentFactory = contentFactory,
                PayloadHash = payloadSha256Hex,
                ContentMd5 = contentMd5Base64,
                ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
                CacheControl = string.IsNullOrWhiteSpace(cacheControl) ? null : cacheControl.Trim()
            };

            if (publicRead)
                request.AmzHeaders["x-amz-acl"] = "public-read";

            return SendAsync(request, cancellationToken);
        }

        /// <summary>Deletes up to 1000 keys in one request. Returns the keys that failed.</summary>
        public async Task<IReadOnlyList<S3DeleteError>> DeleteObjectsAsync(
            IReadOnlyList<string> keys,
            CancellationToken cancellationToken)
        {
            if (keys == null || keys.Count == 0)
                return Array.Empty<S3DeleteError>();

            if (keys.Count > 1000)
                throw new ArgumentException("S3 accepts at most 1000 keys per delete request.", nameof(keys));

            var document = new XElement("Delete",
                new XElement("Quiet", "true"),
                keys.Select(key => new XElement("Object", new XElement("Key", key))));

            var body = Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));

            byte[] md5;
            using (var hasher = MD5.Create())
                md5 = hasher.ComputeHash(body);

            var response = await SendAsync(new S3Request
            {
                Method = HttpMethod.Post,
                Query = new[] { new KeyValuePair<string, string>("delete", "") },
                ContentFactory = () => new ByteArrayContent(body),
                PayloadHash = SigV4Signer.ToHex(SigV4Signer.Sha256(body)),
                ContentType = "application/xml",
                ContentMd5 = Convert.ToBase64String(md5)
            }, cancellationToken).ConfigureAwait(false);

            return ParseDeleteErrors(response.Body);
        }

        private async Task<S3Response> SendAsync(S3Request request, CancellationToken cancellationToken)
        {
            var maxAttempts = Math.Max(1, _options.MaxAttempts);
            Exception lastException = null;

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var retryImmediately = false;

                try
                {
                    using var message = CreateHttpRequest(request);
                    using var response = await _http
                        .SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken)
                        .ConfigureAwait(false);

                    var body = response.Content == null
                        ? Array.Empty<byte>()
                        : await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

                    if (response.IsSuccessStatusCode)
                        return new S3Response { StatusCode = response.StatusCode, Body = body };

                    var error = S3Exception.FromResponse(request.Method.Method, request.Key, response, body);

                    if (error.ErrorCode == "RequestTimeTooSkewed" && TryCorrectClock(response))
                    {
                        retryImmediately = true;
                    }
                    else if (!IsTransient(error))
                    {
                        throw error;
                    }

                    lastException = error;
                }
                catch (HttpRequestException exception)
                {
                    lastException = exception;
                }
                catch (IOException exception) when (
                    !(exception is FileNotFoundException) && !(exception is DirectoryNotFoundException))
                {
                    // A missing local file is not a network problem, so it is not retried.
                    lastException = exception;
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // HttpClient reports its own timeout as a cancellation.
                    lastException = new TimeoutException(
                        $"S3 request timed out after {_options.Timeout.TotalSeconds:0}s.", exception);
                }

                if (attempt == maxAttempts)
                    break;

                var target = string.IsNullOrEmpty(request.Key) ? _options.Bucket : request.Key;
                _logWarning?.Invoke(
                    $"S3 {request.Method} {target} failed (attempt {attempt}/{maxAttempts}), retrying: " +
                    lastException.Message);

                if (!retryImmediately)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }

            if (lastException is S3Exception)
                throw lastException;

            throw new IOException(
                $"S3 {request.Method} {request.Key} failed after {maxAttempts} attempts: {lastException?.Message}",
                lastException);
        }

        private HttpRequestMessage CreateHttpRequest(S3Request request)
        {
            var (uri, canonicalUri, canonicalQuery) = BuildUri(request);
            var timestamp = DateTime.UtcNow + _clockOffset;
            var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

            var signedHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = host,
                ["x-amz-date"] = SigV4Signer.FormatAmzDate(timestamp),
                ["x-amz-content-sha256"] = request.PayloadHash
            };

            if (request.ContentType != null)
                signedHeaders["content-type"] = request.ContentType;

            if (request.ContentMd5 != null)
                signedHeaders["content-md5"] = request.ContentMd5;

            foreach (var header in request.AmzHeaders)
                signedHeaders[header.Key] = header.Value;

            var authorization = SigV4Signer.CreateAuthorization(
                request.Method.Method,
                canonicalUri,
                canonicalQuery,
                signedHeaders,
                request.PayloadHash,
                timestamp,
                _region,
                Service,
                _options.AccessKey,
                _options.SecretKey);

            var message = new HttpRequestMessage(request.Method, uri);
            message.Headers.ExpectContinue = false;
            message.Headers.TryAddWithoutValidation("Authorization", authorization);
            message.Headers.TryAddWithoutValidation("x-amz-date", signedHeaders["x-amz-date"]);
            message.Headers.TryAddWithoutValidation("x-amz-content-sha256", request.PayloadHash);

            foreach (var header in request.AmzHeaders)
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);

            if (request.CacheControl != null)
                message.Headers.TryAddWithoutValidation("Cache-Control", request.CacheControl);

            if (request.ContentFactory != null)
            {
                var content = request.ContentFactory();

                content.Headers.Remove("Content-Type");

                if (request.ContentType != null)
                    content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);

                if (request.ContentMd5 != null)
                    content.Headers.TryAddWithoutValidation("Content-MD5", request.ContentMd5);

                message.Content = content;
            }

            return message;
        }

        private (Uri Uri, string CanonicalUri, string CanonicalQuery) BuildUri(S3Request request)
        {
            var encodedKey = string.IsNullOrEmpty(request.Key) ? string.Empty : SigV4Signer.UriEncode(request.Key, false);
            var bucket = SigV4Signer.UriEncode(_options.Bucket, true);

            string host;
            string path;

            if (_options.ForcePathStyle)
            {
                host = _endpoint.Host;
                path = string.IsNullOrEmpty(encodedKey) ? $"/{bucket}" : $"/{bucket}/{encodedKey}";
            }
            else
            {
                host = $"{_options.Bucket}.{_endpoint.Host}";
                path = $"/{encodedKey}";
            }

            var query = SigV4Signer.BuildCanonicalQuery(request.Query);
            var authority = _endpoint.IsDefaultPort ? host : $"{host}:{_endpoint.Port}";
            var url = $"{_endpoint.Scheme}://{authority}{path}{(query.Length > 0 ? "?" + query : "")}";

            return (new Uri(url), path, query);
        }

        private bool TryCorrectClock(HttpResponseMessage response)
        {
            var serverDate = response.Headers.Date;

            if (!serverDate.HasValue)
                return false;

            var offset = serverDate.Value.UtcDateTime - DateTime.UtcNow;

            if (Math.Abs((offset - _clockOffset).TotalSeconds) < 1)
                return false;

            _clockOffset = offset;
            _logWarning?.Invoke($"Local clock differs from the S3 server by {offset.TotalSeconds:0}s; compensating.");
            return true;
        }

        private static bool IsTransient(S3Exception error)
        {
            var status = (int)error.StatusCode;

            return (status >= 500 && status != 501) || status == 408 || status == 429 ||
                   error.ErrorCode == "SlowDown" ||
                   error.ErrorCode == "RequestTimeout" ||
                   error.ErrorCode == "InternalError";
        }

        private static IReadOnlyList<S3DeleteError> ParseDeleteErrors(byte[] body)
        {
            var errors = new List<S3DeleteError>();

            if (body == null || body.Length == 0)
                return errors;

            var root = XDocument.Parse(Encoding.UTF8.GetString(body)).Root;

            if (root == null)
                return errors;

            foreach (var element in root.Elements().Where(e => e.Name.LocalName == "Error"))
            {
                errors.Add(new S3DeleteError
                {
                    Key = S3Exception.ChildValue(element, "Key"),
                    Code = S3Exception.ChildValue(element, "Code"),
                    Message = S3Exception.ChildValue(element, "Message")
                });
            }

            return errors;
        }

        private static Uri ParseEndpoint(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
                throw new ArgumentException("Endpoint is empty.");

            var value = endpoint.Trim();

            if (!value.Contains("://"))
                value = "https://" + value;

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException($"Invalid endpoint: {endpoint}");

            if (uri.AbsolutePath.Trim('/').Length > 0)
                throw new ArgumentException($"Endpoint must not contain a path: {endpoint}");

            return uri;
        }

        private static string DetectRegion(string host)
        {
            var match = AwsRegionPattern.Match(host);

            if (match.Success && !string.Equals(match.Groups[1].Value, "external-1", StringComparison.OrdinalIgnoreCase))
                return match.Groups[1].Value.ToLowerInvariant();

            return DefaultRegion;
        }

        private sealed class S3Request
        {
            public HttpMethod Method;
            public string Key;
            public IEnumerable<KeyValuePair<string, string>> Query;
            public Func<HttpContent> ContentFactory;
            public string PayloadHash;
            public string ContentType;
            public string ContentMd5;
            public string CacheControl;
            public readonly Dictionary<string, string> AmzHeaders = new(StringComparer.Ordinal);
        }

        private sealed class S3Response
        {
            public HttpStatusCode StatusCode;
            public byte[] Body;
        }
    }
}
