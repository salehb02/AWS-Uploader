using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DevDude.AddressablesUploader.S3
{
    /// <summary>
    /// AWS Signature Version 4 header signing, as used by S3 and S3-compatible providers.
    /// https://docs.aws.amazon.com/AmazonS3/latest/API/sig-v4-header-based-auth.html
    /// </summary>
    internal static class SigV4Signer
    {
        public const string Algorithm = "AWS4-HMAC-SHA256";
        public const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        /// <summary>
        /// Builds the Authorization header value.
        /// </summary>
        /// <param name="headers">Headers to sign, keyed by lowercase name. Must include host,
        /// x-amz-date and x-amz-content-sha256.</param>
        public static string CreateAuthorization(
            string method,
            string canonicalUri,
            string canonicalQuery,
            IReadOnlyDictionary<string, string> headers,
            string payloadHash,
            DateTime timestampUtc,
            string region,
            string service,
            string accessKey,
            string secretKey)
        {
            var amzDate = FormatAmzDate(timestampUtc);
            var dateStamp = amzDate.Substring(0, 8);

            var sortedHeaders = headers
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToList();

            var canonicalHeaders = new StringBuilder();

            foreach (var pair in sortedHeaders)
                canonicalHeaders.Append(pair.Key).Append(':').Append(pair.Value.Trim()).Append('\n');

            var signedHeaders = string.Join(";", sortedHeaders.Select(pair => pair.Key));

            var canonicalRequest =
                $"{method}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";

            var scope = $"{dateStamp}/{region}/{service}/aws4_request";

            var stringToSign =
                $"{Algorithm}\n{amzDate}\n{scope}\n{ToHex(Sha256(Encoding.UTF8.GetBytes(canonicalRequest)))}";

            var signingKey = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
            signingKey = HmacSha256(signingKey, region);
            signingKey = HmacSha256(signingKey, service);
            signingKey = HmacSha256(signingKey, "aws4_request");

            var signature = ToHex(HmacSha256(signingKey, stringToSign));

            return $"{Algorithm} Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}";
        }

        public static string FormatAmzDate(DateTime timestampUtc)
        {
            return timestampUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// RFC 3986 encoding as required by SigV4: every byte except A-Z a-z 0-9 - _ . ~ is
        /// percent-encoded with uppercase hex. '/' is kept only when encodeSlash is false.
        /// </summary>
        public static string UriEncode(string value, bool encodeSlash)
        {
            var builder = new StringBuilder(value.Length * 2);

            foreach (var b in Encoding.UTF8.GetBytes(value))
            {
                var c = (char)b;

                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                    c == '-' || c == '_' || c == '.' || c == '~' || (c == '/' && !encodeSlash))
                {
                    builder.Append(c);
                }
                else
                {
                    builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
            }

            return builder.ToString();
        }

        public static string BuildCanonicalQuery(IEnumerable<KeyValuePair<string, string>> parameters)
        {
            if (parameters == null)
                return string.Empty;

            return string.Join("&", parameters
                .Select(pair => (Key: UriEncode(pair.Key, true), Value: UriEncode(pair.Value ?? string.Empty, true)))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ThenBy(pair => pair.Value, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value}"));
        }

        public static byte[] Sha256(byte[] data)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(data);
        }

        public static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);

            foreach (var b in bytes)
                builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));

            return builder.ToString();
        }

        private static byte[] HmacSha256(byte[] key, string data)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        }
    }
}
