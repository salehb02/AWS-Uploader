using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DevDude.AddressablesUploader.Cdn
{
    /// <summary>
    /// Purges ArvanCloud CDN cache for uploaded files.
    /// </summary>
    public sealed class ArvanCdnPurger : ICdnPurger
    {
        private readonly HttpClient _client;
        private readonly string _apiBaseUrl;
        private readonly string _domain;
        private readonly int _maxUrlsPerRequest;
        private readonly int _retryCount;

        public string Name => "ArvanCloud CDN";

        public ArvanCdnPurger(
            string apiBaseUrl,
            string domain,
            string apiKey,
            int maxUrlsPerRequest = 100,
            int retryCount = 3)
        {
            if (string.IsNullOrWhiteSpace(apiBaseUrl))
                throw new ArgumentException("Arvan CDN API URL is empty.", nameof(apiBaseUrl));

            if (string.IsNullOrWhiteSpace(domain))
                throw new ArgumentException("Arvan CDN domain is empty.", nameof(domain));

            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("Arvan API key is missing.", nameof(apiKey));

            if (maxUrlsPerRequest < 1)
                throw new ArgumentOutOfRangeException(nameof(maxUrlsPerRequest));

            if (retryCount < 1)
                throw new ArgumentOutOfRangeException(nameof(retryCount));

            _apiBaseUrl = apiBaseUrl.TrimEnd('/');
            _domain = NormalizeDomain(domain);
            _maxUrlsPerRequest = maxUrlsPerRequest;
            _retryCount = retryCount;
            _client = new HttpClient();
            _client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Authorization",
                apiKey.StartsWith("Apikey ", StringComparison.OrdinalIgnoreCase)
                    ? apiKey
                    : $"Apikey {apiKey}");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        }

        public async Task PurgeAsync(
            IReadOnlyCollection<string> objectKeys,
            CancellationToken cancellationToken = default)
        {
            if (objectKeys == null || objectKeys.Count == 0)
                return;

            var urls = new List<string>(objectKeys.Count);

            foreach (var objectKey in objectKeys)
            {
                var path = objectKey.Replace("\\", "/").TrimStart('/');
                urls.Add($"https://{_domain}/{EscapePath(path)}");
            }

            for (var start = 0; start < urls.Count; start += _maxUrlsPerRequest)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(_maxUrlsPerRequest, urls.Count - start);
                var batch = urls.GetRange(start, count);

                await PurgeBatchWithRetryAsync(batch, cancellationToken);
            }
        }

        private async Task PurgeBatchWithRetryAsync(
            List<string> urls,
            CancellationToken cancellationToken)
        {
            Exception lastException = null;

            for (var attempt = 1; attempt <= _retryCount; attempt++)
            {
                try
                {
                    await PurgeBatchAsync(urls, cancellationToken);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException || exception is OperationCanceledException)
                {
                    // OperationCanceledException without a cancelled token is an HttpClient timeout.
                    lastException = exception;

                    if (attempt == _retryCount)
                        break;

                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken);
                }
            }

            throw new HttpRequestException(
                $"Arvan CDN cache purge failed after {_retryCount} attempts: {lastException?.Message}",
                lastException);
        }

        private async Task PurgeBatchAsync(List<string> urls, CancellationToken cancellationToken)
        {
            var body = JsonConvert.SerializeObject(new
            {
                purge = "individual",
                purge_urls = urls
            });

            var endpoint = $"{_apiBaseUrl}/domains/{Uri.EscapeDataString(_domain)}/caching";
            using var request = new HttpRequestMessage(HttpMethod.Delete, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using var response = await _client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Arvan CDN cache purge failed ({(int)response.StatusCode} {response.ReasonPhrase}): {responseBody}");
            }
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        private static string NormalizeDomain(string domain)
        {
            var value = domain.Trim();

            if (!value.Contains("://"))
                value = $"https://{value}";

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
                throw new ArgumentException($"Invalid Arvan CDN domain: {domain}", nameof(domain));

            return uri.Host;
        }

        private static string EscapePath(string path)
        {
            var parts = path.Split('/');

            for (var i = 0; i < parts.Length; i++)
                parts[i] = Uri.EscapeDataString(parts[i]);

            return string.Join("/", parts);
        }
    }
}
