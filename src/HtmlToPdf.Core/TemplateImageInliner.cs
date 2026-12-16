using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace HtmlToPdf.Core;

/// <summary>
/// Chrome renders header/footer templates in a separate, offline document: remote images (logos) never load.
/// This replaces http(s) image sources in a template with base64 data URIs. Results are cached because the same
/// logo is typically used for thousands of documents.
/// </summary>
public sealed partial class TemplateImageInliner(IHttpClientFactory httpClientFactory, ILogger<TemplateImageInliner> logger)
{
    public const string HttpClientName = "template-images";
    private const int MaxImageBytes = 2 * 1024 * 1024;
    private const int MaxCacheEntries = 256;
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _cache = new();

    [GeneratedRegex("""(<img\b[^>]*?\bsrc\s*=\s*)(["'])(https?://[^"']+)\2""", RegexOptions.IgnoreCase)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex("""url\(\s*(["']?)(https?://[^"')]+)\1\s*\)""", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrlRegex();

    public async Task<string?> InlineAsync(string? template, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(template)) return template;

        var urls = ImgSrcRegex().Matches(template).Select(m => m.Groups[3].Value)
            .Concat(CssUrlRegex().Matches(template).Select(m => m.Groups[2].Value))
            .Distinct()
            .ToList();
        if (urls.Count == 0) return template;

        var resolved = new Dictionary<string, string>();
        foreach (var url in urls)
        {
            var data = await GetDataUriAsync(url, ct);
            if (data is not null) resolved[url] = data;
        }

        var result = ImgSrcRegex().Replace(template, m =>
            resolved.TryGetValue(m.Groups[3].Value, out var d) ? $"{m.Groups[1].Value}{m.Groups[2].Value}{d}{m.Groups[2].Value}" : m.Value);
        result = CssUrlRegex().Replace(result, m =>
            resolved.TryGetValue(m.Groups[2].Value, out var d) ? $"url('{d}')" : m.Value);
        return result;
    }

    private async Task<string?> GetDataUriAsync(string url, CancellationToken ct)
    {
        if (_cache.Count > MaxCacheEntries) _cache.Clear();
        var lazy = _cache.GetOrAdd(url, u => new Lazy<Task<string?>>(() => DownloadAsync(u)));
        var result = await lazy.Value.WaitAsync(ct);
        if (result is null) _cache.TryRemove(url, out _); // do not cache failures
        return result;
    }

    private async Task<string?> DownloadAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxImageBytes)
                throw new InvalidOperationException("Image too large");
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
            if (bytes.Length > MaxImageBytes) throw new InvalidOperationException("Image too large");
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? GuessMediaType(url);
            return $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not inline header/footer image {Url}", url);
            return null;
        }
    }

    private static string GuessMediaType(string url)
    {
        var path = new Uri(url).AbsolutePath.ToLowerInvariant();
        return Path.GetExtension(path) switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".webp" => "image/webp",
            _ => new MediaTypeHeaderValue("application/octet-stream").MediaType!,
        };
    }
}
