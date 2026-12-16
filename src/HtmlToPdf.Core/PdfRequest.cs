using System.Text.Json.Serialization;

namespace HtmlToPdf.Core;

/// <summary>A single render job. Either <see cref="Url"/> or <see cref="Html"/> must be set.</summary>
public sealed class PdfRequest
{
    /// <summary>The page to print (http or https).</summary>
    public string? Url { get; set; }

    /// <summary>Raw HTML to print instead of a URL.</summary>
    public string? Html { get; set; }

    /// <summary>HTML template repeated at the top of each page. Supports Chrome's placeholders:
    /// &lt;span class="pageNumber"&gt;, "totalPages", "date", "title", "url".</summary>
    public string? HeaderHtml { get; set; }

    /// <summary>HTML template repeated at the bottom of each page (same placeholders as the header).</summary>
    public string? FooterHtml { get; set; }

    /// <summary>Paper format: A0-A6, Letter, Legal, Tabloid, Ledger. Ignored when Width/Height are set.</summary>
    public string? Format { get; set; }

    /// <summary>Custom paper size with CSS units, e.g. "210mm".</summary>
    public string? Width { get; set; }
    public string? Height { get; set; }

    public bool? Landscape { get; set; }

    /// <summary>Print CSS backgrounds and colours. Default true.</summary>
    public bool? PrintBackground { get; set; }

    /// <summary>Use the page's CSS @page size instead of Format.</summary>
    public bool? PreferCssPageSize { get; set; }

    /// <summary>Scale of the page rendering, 0.1 - 2. Default 1.</summary>
    public decimal? Scale { get; set; }

    /// <summary>Margins with CSS units, e.g. "1cm". When a header/footer is set and the matching margin is not,
    /// a sensible default is used so the header/footer has room.</summary>
    public string? MarginTop { get; set; }
    public string? MarginBottom { get; set; }
    public string? MarginLeft { get; set; }
    public string? MarginRight { get; set; }

    /// <summary>Page ranges to print, e.g. "1-5, 8".</summary>
    public string? PageRanges { get; set; }

    /// <summary>Navigation completion event: load, domcontentloaded, networkidle0 (default), networkidle2.</summary>
    public string? WaitUntil { get; set; }

    /// <summary>CSS selector that must be present before printing.</summary>
    public string? WaitForSelector { get; set; }

    /// <summary>JavaScript expression that must become truthy before printing, e.g. "window.reportReady === true".</summary>
    public string? WaitForFunction { get; set; }

    /// <summary>Extra delay after everything is loaded (ms).</summary>
    public int? DelayMs { get; set; }

    /// <summary>Wait until all images (including lazy ones) and web fonts have loaded. Default true.</summary>
    public bool? WaitForImages { get; set; }

    /// <summary>"print" (default) or "screen".</summary>
    public string? MediaType { get; set; }

    /// <summary>Total time budget in ms (capped by the server's MaxTimeoutMs).</summary>
    public int? TimeoutMs { get; set; }

    /// <summary>Viewport size used to lay out the page.</summary>
    public int? ViewportWidth { get; set; }
    public int? ViewportHeight { get; set; }

    /// <summary>Disable JavaScript on the page.</summary>
    public bool? DisableJavaScript { get; set; }

    /// <summary>Extra HTTP headers sent with every request the page makes (e.g. Authorization, Accept-Language).</summary>
    public Dictionary<string, string>? HttpHeaders { get; set; }

    /// <summary>URL patterns the page may not load, e.g. "*fonts.googleapis.com*". Wildcards '*' are supported.
    /// Blocking third-party fonts, analytics or trackers speeds up rendering. Added to the server's BlockedUrls.</summary>
    public string[]? BlockUrls { get; set; }

    /// <summary>URL patterns (wildcard '*') downloaded through the server's shared connection pool instead of by the
    /// browser. Much faster for pages with many images on a slow or HTTP/1.1 server. Cookies are not sent for these
    /// requests. Added to the server's PooledFetchUrls.</summary>
    public string[]? PooledFetchUrls { get; set; }

    /// <summary>Embed a document outline (bookmarks) generated from headings.</summary>
    public bool? Outline { get; set; }

    /// <summary>Generate a tagged (accessible) PDF. Default false (smaller, faster).</summary>
    public bool? Tagged { get; set; }

    [JsonIgnore]
    internal bool HasHeaderOrFooter => !string.IsNullOrWhiteSpace(HeaderHtml) || !string.IsNullOrWhiteSpace(FooterHtml);
}
