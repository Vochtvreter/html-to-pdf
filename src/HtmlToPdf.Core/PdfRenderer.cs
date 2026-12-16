using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp;
using PuppeteerSharp.Media;

namespace HtmlToPdf.Core;

public interface IPdfRenderer
{
    /// <summary>Renders the request to a PDF and returns its bytes.</summary>
    Task<byte[]> RenderAsync(PdfRequest request, CancellationToken ct = default);
}

public sealed class PdfRenderer(
    BrowserPool pool,
    TemplateImageInliner inliner,
    PooledFetcher fetcher,
    IOptions<HtmlToPdfOptions> options,
    ILogger<PdfRenderer> logger) : IPdfRenderer
{
    private readonly HtmlToPdfOptions _options = options.Value;

    // Chrome prints header/footer templates without backgrounds/colours unless told otherwise, and with a
    // default font size so small it is unreadable. These defaults can be overridden by the template's own CSS.
    private const string TemplatePrelude =
        "<style>html{-webkit-print-color-adjust:exact;print-color-adjust:exact;}" +
        "body{margin:0;font-size:10px;}</style>";

    private const string WaitForAssetsScript = """
        async () => {
          document.querySelectorAll('img[loading="lazy"]').forEach(i => i.loading = 'eager');
          const pending = Array.from(document.images).filter(i => !i.complete);
          await Promise.all(pending.map(i => new Promise(r => {
            i.addEventListener('load', r, { once: true });
            i.addEventListener('error', r, { once: true });
          })));
          if (document.fonts && document.fonts.ready) await document.fonts.ready;
          return pending.length;
        }
        """;

    public async Task<byte[]> RenderAsync(PdfRequest request, CancellationToken ct = default)
    {
        Validate(request);

        var timeoutMs = Math.Clamp(request.TimeoutMs ?? _options.DefaultTimeoutMs, 1_000, _options.MaxTimeoutMs);
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var token = linked.Token;
        var sw = Stopwatch.StartNew();

        try
        {
            // Prepare templates before taking a browser slot (may download a logo once).
            var header = request.HeaderHtml;
            var footer = request.FooterHtml;
            if (_options.InlineTemplateImages)
            {
                header = await inliner.InlineAsync(header, token);
                footer = await inliner.InlineAsync(footer, token);
            }

            for (var attempt = 1; ; attempt++)
            {
                await using var lease = await pool.AcquireAsync(token);
                var queuedMs = sw.ElapsedMilliseconds;
                try
                {
                    var pdf = await RenderOnBrowserAsync(lease.Browser, request, header, footer, timeoutMs, token);
                    logger.LogInformation("Rendered {Target} in {Elapsed} ms (queued {Queued} ms, {Bytes} bytes)",
                        Describe(request), sw.ElapsedMilliseconds, queuedMs, pdf.Length);
                    return pdf;
                }
                catch (Exception ex) when (attempt == 1 && _options.RetryOnBrowserCrash && !lease.Browser.IsConnected
                                           && !token.IsCancellationRequested)
                {
                    // Only this job is retried; other jobs on the crashed browser retry themselves.
                    logger.LogWarning(ex, "Browser crashed while rendering {Target}; retrying once on a new browser", Describe(request));
                }
            }
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new RenderTimeoutException($"Rendering did not finish within {timeoutMs} ms.", ex);
        }
        catch (WaitTaskTimeoutException ex)
        {
            throw new RenderTimeoutException($"Rendering did not finish within {timeoutMs} ms: {ex.Message}", ex);
        }
    }

    private async Task<byte[]> RenderOnBrowserAsync(
        IBrowser browser, PdfRequest request, string? header, string? footer, int timeoutMs, CancellationToken token)
    {
        if (_options.ShareBrowserContext)
        {
            var page = await browser.DefaultContext.NewPageAsync();
            try
            {
                return await RenderPageAsync(page, request, header, footer, timeoutMs, token);
            }
            finally
            {
                await SafeAsync(() => page.CloseAsync(), "close page");
            }
        }

        var context = await browser.CreateBrowserContextAsync();
        try
        {
            return await RenderPageAsync(await context.NewPageAsync(), request, header, footer, timeoutMs, token);
        }
        finally
        {
            await SafeAsync(() => context.CloseAsync(), "close browser context");
        }
    }

    private async Task SafeAsync(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to {What}", what);
        }
    }

    private async Task<byte[]> RenderPageAsync(
        IPage page, PdfRequest request, string? header, string? footer, int timeoutMs, CancellationToken token)
    {
        page.DefaultTimeout = timeoutMs;
        page.DefaultNavigationTimeout = timeoutMs;

        await page.SetViewportAsync(new ViewPortOptions
        {
            Width = request.ViewportWidth ?? _options.ViewportWidth,
            Height = request.ViewportHeight ?? _options.ViewportHeight,
        });
        await page.EmulateMediaTypeAsync(
            string.Equals(request.MediaType, "screen", StringComparison.OrdinalIgnoreCase) ? MediaType.Screen : MediaType.Print);
        if (request.DisableJavaScript == true) await page.SetJavaScriptEnabledAsync(false);
        if (request.HttpHeaders is { Count: > 0 }) await page.SetExtraHttpHeadersAsync(request.HttpHeaders);
        string[] blocked = [.. _options.BlockedUrls, .. request.BlockUrls ?? []];
        if (blocked.Length > 0)
        {
            // Blocking in the network stack is much cheaper than request interception (no round trip per request).
            await page.Client.SendAsync("Network.setBlockedURLs", new { urls = blocked });
        }

        string[] pooled = [.. _options.PooledFetchUrls, .. request.PooledFetchUrls ?? []];
        if (pooled.Length > 0) await fetcher.AttachAsync(page, pooled, token);

        var waitUntil = new[] { ParseWaitUntil(request.WaitUntil, request.DisableJavaScript == true) };
        if (request.Url is not null)
        {
            IResponse? response;
            try
            {
                response = await page.GoToAsync(request.Url, new NavigationOptions { Timeout = timeoutMs, WaitUntil = waitUntil })
                    .WaitAsync(token);
            }
            catch (NavigationException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
            {
                throw new RenderTimeoutException($"Loading {request.Url} did not finish within {timeoutMs} ms.", ex);
            }
            catch (NavigationException ex)
            {
                throw new NavigationFailedException($"Could not load {request.Url}: {ex.Message}", ex);
            }
            if (response is { Ok: false })
                throw new NavigationFailedException($"{request.Url} responded with HTTP {(int)response.Status}.");
        }
        else
        {
            // networkidle is not supported for SetContent; wait for load and then for the network separately.
            await page.SetContentAsync(request.Html!, new SetContentOptions { Timeout = timeoutMs, WaitUntil = [WaitUntilNavigation.Load] })
                .WaitAsync(token);
            if (waitUntil[0] is WaitUntilNavigation.Networkidle0 or WaitUntilNavigation.Networkidle2)
                await page.WaitForNetworkIdleAsync(new WaitForNetworkIdleOptions { Timeout = timeoutMs, IdleTime = 300 }).WaitAsync(token);
        }

        if (!string.IsNullOrWhiteSpace(request.WaitForSelector))
            await page.WaitForSelectorAsync(request.WaitForSelector, new WaitForSelectorOptions { Timeout = timeoutMs }).WaitAsync(token);

        if (!string.IsNullOrWhiteSpace(request.WaitForFunction))
            await page.WaitForExpressionAsync(request.WaitForFunction, new WaitForFunctionOptions { Timeout = timeoutMs, PollingInterval = 100 })
                .WaitAsync(token);

        if (request.WaitForImages != false && request.DisableJavaScript != true)
            await page.EvaluateFunctionAsync<int>(WaitForAssetsScript).WaitAsync(token);

        if (request.DelayMs is > 0)
            await Task.Delay(Math.Min(request.DelayMs.Value, timeoutMs), token);

        var pdfOptions = BuildPdfOptions(request, header, footer, timeoutMs);
        return await PrintToPdfAsync(page, pdfOptions).WaitAsync(token);
    }

    /// <summary>
    /// Page.printToPDF with the result streamed in chunks and decoded straight into one byte array. PuppeteerSharp's
    /// PdfDataAsync first concatenates the whole base64 text into a string (~2.7x the PDF size in UTF-16) and then
    /// decodes it, which for multi-MB reports puts a lot of short-lived large objects on the .NET heap.
    /// </summary>
    internal static async Task<byte[]> PrintToPdfAsync(IPage page, PdfOptions o)
    {
        decimal width = 8.5m, height = 11m;
        if (o.Format is not null)
        {
            width = o.Format.Width;
            height = o.Format.Height;
        }
        else
        {
            if (o.Width is not null) width = ToInches(o.Width);
            if (o.Height is not null) height = ToInches(o.Height);
        }

        var result = await page.Client.SendAsync<JsonElement>("Page.printToPDF", new Dictionary<string, object?>
        {
            ["transferMode"] = "ReturnAsStream",
            ["landscape"] = o.Landscape,
            ["displayHeaderFooter"] = o.DisplayHeaderFooter,
            ["headerTemplate"] = o.HeaderTemplate ?? string.Empty,
            ["footerTemplate"] = o.FooterTemplate ?? string.Empty,
            ["printBackground"] = o.PrintBackground,
            ["scale"] = o.Scale,
            ["paperWidth"] = width,
            ["paperHeight"] = height,
            ["marginTop"] = ToInches(o.MarginOptions.Top),
            ["marginBottom"] = ToInches(o.MarginOptions.Bottom),
            ["marginLeft"] = ToInches(o.MarginOptions.Left),
            ["marginRight"] = ToInches(o.MarginOptions.Right),
            ["pageRanges"] = o.PageRanges ?? string.Empty,
            ["preferCSSPageSize"] = o.PreferCSSPageSize,
            ["generateTaggedPDF"] = o.Tagged,
            ["generateDocumentOutline"] = o.Outline,
        });

        var handle = result.GetProperty("stream").GetString();
        using var pdf = new MemoryStream();
        var buffer = new byte[ChunkSize];
        try
        {
            while (true)
            {
                var chunk = await page.Client.SendAsync<JsonElement>("IO.read", new { handle, size = ChunkSize });
                var data = chunk.GetProperty("data").GetString() ?? string.Empty;
                if (chunk.TryGetProperty("base64Encoded", out var b64) && b64.GetBoolean())
                {
                    if (!Convert.TryFromBase64String(data, buffer, out var written))
                    {
                        var bytes = Convert.FromBase64String(data);
                        pdf.Write(bytes);
                    }
                    else
                    {
                        pdf.Write(buffer, 0, written);
                    }
                }
                else
                {
                    pdf.Write(System.Text.Encoding.UTF8.GetBytes(data));
                }
                if (chunk.GetProperty("eof").GetBoolean()) break;
            }
        }
        finally
        {
            try
            {
                await page.Client.SendAsync("IO.close", new { handle });
            }
            catch
            {
                // the page may already be gone
            }
        }
        return pdf.ToArray();
    }

    private const int ChunkSize = 256 * 1024;

    /// <summary>CSS length ("20mm", "0.4in", "1cm", "96px" or a bare pixel number) in inches, like Puppeteer.</summary>
    internal static decimal ToInches(object? value)
    {
        if (value is null) return 0;
        if (value is not string text)
            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture) / 96m;
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var v = text.Trim().ToLowerInvariant();
        decimal pxPerUnit = 1;
        foreach (var (unit, px) in new[] { ("px", 1m), ("in", 96m), ("cm", 37.8m), ("mm", 3.78m) })
        {
            if (v.EndsWith(unit, StringComparison.Ordinal))
            {
                v = v[..^unit.Length];
                pxPerUnit = px;
                break;
            }
        }
        return decimal.Parse(v, System.Globalization.CultureInfo.InvariantCulture) * pxPerUnit / 96m;
    }

    internal static PdfOptions BuildPdfOptions(PdfRequest request, string? header, string? footer, int timeoutMs)
    {
        var hasHeader = !string.IsNullOrWhiteSpace(header);
        var hasFooter = !string.IsNullOrWhiteSpace(footer);
        var pdf = new PdfOptions
        {
            PrintBackground = request.PrintBackground ?? true,
            Landscape = request.Landscape ?? false,
            PreferCSSPageSize = request.PreferCssPageSize ?? false,
            Scale = request.Scale ?? 1m,
            PageRanges = request.PageRanges ?? string.Empty,
            Outline = request.Outline ?? false,
            Tagged = request.Tagged ?? false,
            Timeout = timeoutMs,
            MarginOptions = new MarginOptions
            {
                // Leave room for the header/footer if the caller did not size the margins themselves.
                Top = request.MarginTop ?? (hasHeader ? "25mm" : "10mm"),
                Bottom = request.MarginBottom ?? (hasFooter ? "18mm" : "10mm"),
                Left = request.MarginLeft ?? "10mm",
                Right = request.MarginRight ?? "10mm",
            },
        };

        if (!string.IsNullOrWhiteSpace(request.Width) || !string.IsNullOrWhiteSpace(request.Height))
        {
            pdf.Width = request.Width;
            pdf.Height = request.Height;
        }
        else
        {
            pdf.Format = ParseFormat(request.Format);
        }

        if (hasHeader || hasFooter)
        {
            pdf.DisplayHeaderFooter = true;
            // An empty template must still be supplied, otherwise Chrome prints its default title/date/url.
            pdf.HeaderTemplate = hasHeader ? TemplatePrelude + header : "<span></span>";
            pdf.FooterTemplate = hasFooter ? TemplatePrelude + footer : "<span></span>";
        }
        return pdf;
    }

    private void Validate(PdfRequest request)
    {
        var hasUrl = !string.IsNullOrWhiteSpace(request.Url);
        var hasHtml = !string.IsNullOrEmpty(request.Html);
        if (hasUrl == hasHtml)
            throw new PdfRequestValidationException("Provide exactly one of 'url' or 'html'.");

        if (hasHtml && !_options.AllowHtmlContent)
            throw new PdfRequestValidationException("Rendering raw HTML is disabled on this server.");

        if (hasUrl)
        {
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new PdfRequestValidationException("'url' must be an absolute http(s) URL.");
            if (_options.AllowedHosts.Length > 0 && !_options.AllowedHosts.Any(h => HostMatches(uri.Host, h)))
                throw new PdfRequestValidationException($"Host '{uri.Host}' is not allowed.");
            request.Url = uri.AbsoluteUri;
        }

        if (request.Scale is < 0.1m or > 2m)
            throw new PdfRequestValidationException("'scale' must be between 0.1 and 2.");
        _ = ParseWaitUntil(request.WaitUntil, false);
        if (string.IsNullOrWhiteSpace(request.Width) && string.IsNullOrWhiteSpace(request.Height))
            _ = ParseFormat(request.Format);
    }

    internal static bool HostMatches(string host, string pattern) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase) || host.Equals(pattern[2..], StringComparison.OrdinalIgnoreCase)
            : host.Equals(pattern, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Default: networkidle0 (500 ms without network activity) so script-driven pages can finish. With JavaScript
    /// disabled nothing can start loading after the load event, so the default becomes "load", which saves the
    /// 500 ms idle wait on every job (about 3x lower latency for a server-rendered report, same output).
    /// </summary>
    internal static WaitUntilNavigation ParseWaitUntil(string? value, bool javaScriptDisabled) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => javaScriptDisabled ? WaitUntilNavigation.Load : WaitUntilNavigation.Networkidle0,
        "networkidle0" => WaitUntilNavigation.Networkidle0,
        "networkidle2" => WaitUntilNavigation.Networkidle2,
        "load" => WaitUntilNavigation.Load,
        "domcontentloaded" => WaitUntilNavigation.DOMContentLoaded,
        _ => throw new PdfRequestValidationException("'waitUntil' must be load, domcontentloaded, networkidle0 or networkidle2."),
    };

    private static PaperFormat ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "a4" => PaperFormat.A4,
        "a0" => PaperFormat.A0,
        "a1" => PaperFormat.A1,
        "a2" => PaperFormat.A2,
        "a3" => PaperFormat.A3,
        "a5" => PaperFormat.A5,
        "a6" => PaperFormat.A6,
        "letter" => PaperFormat.Letter,
        "legal" => PaperFormat.Legal,
        "tabloid" => PaperFormat.Tabloid,
        "ledger" => PaperFormat.Ledger,
        _ => throw new PdfRequestValidationException("Unknown 'format'. Use A0-A6, Letter, Legal, Tabloid or Ledger."),
    };

    private static string Describe(PdfRequest r) => r.Url ?? $"inline HTML ({r.Html!.Length} chars)";
}
