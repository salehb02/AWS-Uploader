using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace DevDude.AddressablesUploader.S3
{
    public sealed class S3Exception : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string ErrorCode { get; }
        public string RequestId { get; }

        public S3Exception(HttpStatusCode statusCode, string errorCode, string message, string requestId)
            : base(message)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
            RequestId = requestId;
        }

        internal static S3Exception FromResponse(string method, string key, HttpResponseMessage response, byte[] body)
        {
            string code = null;
            string message = null;
            string requestId = null;

            if (body != null && body.Length > 0)
            {
                try
                {
                    var root = XDocument.Parse(Encoding.UTF8.GetString(body)).Root;

                    if (root != null && root.Name.LocalName == "Error")
                    {
                        code = ChildValue(root, "Code");
                        message = ChildValue(root, "Message");
                        requestId = ChildValue(root, "RequestId");
                    }
                }
                catch (Exception)
                {
                    // Not an S3 XML error body; fall back to the HTTP status.
                }
            }

            if (requestId == null && response.Headers.TryGetValues("x-amz-request-id", out var ids))
                requestId = ids.FirstOrDefault();

            var status = (int)response.StatusCode;
            var target = string.IsNullOrEmpty(key) ? "" : $" {key}";
            var text =
                $"S3 {method}{target} failed: {status} {response.ReasonPhrase}" +
                (code != null ? $" [{code}]" : "") +
                (message != null ? $" {message}" : "") +
                (requestId != null ? $" (RequestId: {requestId})" : "");

            return new S3Exception(response.StatusCode, code, text, requestId);
        }

        internal static string ChildValue(XElement parent, string localName)
        {
            return parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
        }
    }
}
