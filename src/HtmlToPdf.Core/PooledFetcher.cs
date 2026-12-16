using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp;

namespace HtmlToPdf.Core;

/// <summary>
/// Downloads selected page resources (typically report photos) with one shared .NET connection pool instead of
/// letting each job's browser context download them itself.
/// <para>
/// Why: every job runs in its own incognito context, and Chrome allows only 6 connections per host per context.
/// For an HTTP/1.1 server with ~100 images per page that means ~17 sequential round trips per job, plus fresh
/// TLS handshakes for every job. The shared pool keeps warm keep-alive connections and fetches all images of a
/// page in parallel, which cuts page-load time several-fold on a high-latency link.
/// </para>
/// <para>
/// Limits: Chrome does not expose cookies at this stage, so only use it for URLs that do not need cookies
/// (URL-token or public images). Any failure falls back to Chrome's own network stack for that request.
/// </para>
/// </summary>
public sealed class PooledFetcher : IDisposable
{
    private static readonly HashSet<string> SkipRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Accept-Encoding", "Content-Length", "Transfer-Encoding",
    };

    private static readonly HashSet<string> SkipResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Encoding", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
    };

    private readonly HttpClient _http;
    private readonly ILogger<PooledFetcher> _logger;
    private readonly long _maxBytes;

    public PooledFetcher(IOptions<HtmlToPdfOptions> options, ILogger<PooledFetcher> logger)
    {
        _logger = logger;
        _maxBytes = options.Value.PooledFetchMaxBytes;
        _http = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Math.Max(1, options.Value.PooledFetchMaxConnectionsPerServer),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            AllowAutoRedirect = true,
            EnableMultipleHttp2Connections = true,
        })
        {
            Timeout = TimeSpan.FromSeconds(60),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    /// <summary>Starts intercepting requests that match <paramref name="patterns"/> on this page.</summary>
    public async Task AttachAsync(IPage page, IReadOnlyCollection<string> patterns, CancellationToken ct)
    {
        if (patterns.Count == 0) return;
        var client = page.Client;
        client.MessageReceived += (_, e) =>
        {
            if (e.MessageID != "Fetch.requestPaused") return;
            _ = HandleAsync(client, e.MessageData, ct);
        };
        await client.SendAsync("Fetch.enable", new
        {
            patterns = patterns.Select(p => new { urlPattern = p, requestStage = "Request" }).ToArray(),
        });
    }

    private async Task HandleAsync(ICDPSession client, JsonElement data, CancellationToken ct)
    {
        var requestId = data.GetProperty("requestId").GetString();
        var request = data.GetProperty("request");
        var url = request.GetProperty("url").GetString()!;
        var method = request.GetProperty("method").GetString() ?? "GET";
        try
        {
            if (method != "GET") throw new NotSupportedException("only GET is pooled");

            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            if (request.TryGetProperty("headers", out var headers))
            {
                foreach (var h in headers.EnumerateObject())
                {
                    if (!SkipRequestHeaders.Contains(h.Name))
                        message.Headers.TryAddWithoutValidation(h.Name, h.Value.GetString());
                }
            }

            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.Content.Headers.ContentLength > _maxBytes) throw new InvalidOperationException("response too large");
            var body = await response.Content.ReadAsByteArrayAsync(ct);

            var responseHeaders = response.Headers.Concat(response.Content.Headers)
                .Where(h => !SkipResponseHeaders.Contains(h.Key))
                .SelectMany(h => h.Value.Select(v => new { name = h.Key, value = v }))
                .ToArray();

            await client.SendAsync("Fetch.fulfillRequest", new
            {
                requestId,
                responseCode = (int)response.StatusCode,
                responseHeaders,
                body = Convert.ToBase64String(body),
            });
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _logger.LogDebug(ex, "Pooled fetch of {Url} failed; letting the browser load it", url);
            try
            {
                await client.SendAsync("Fetch.continueRequest", new { requestId });
            }
            catch (Exception inner)
            {
                _logger.LogDebug(inner, "Could not continue request {Url}", url);
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
