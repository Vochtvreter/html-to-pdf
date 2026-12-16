namespace HtmlToPdf.Core;

/// <summary>
/// Service-wide settings for the renderer and its Chromium pool.
/// Bound from the "HtmlToPdf" configuration section (env vars: HtmlToPdf__MaxConcurrentRenders=16, ...).
/// </summary>
public sealed class HtmlToPdfOptions
{
    public const string SectionName = "HtmlToPdf";

    /// <summary>Path to a Chrome / chrome-headless-shell binary. When empty, PUPPETEER_EXECUTABLE_PATH is used, and
    /// otherwise a matching chrome-headless-shell is downloaded on first start (dev convenience).</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>Where the browser is downloaded to when no executable is configured.</summary>
    public string DownloadPath { get; set; } = Path.Combine(Path.GetTempPath(), "htmltopdf-browser");

    /// <summary>Number of Chromium processes. Each process renders many pages in parallel; more processes spread
    /// CPU-heavy work over cores and limit the blast radius of a crash.</summary>
    public int BrowserCount { get; set; } = 1;

    /// <summary>Maximum number of renders running at the same time across all browsers. 0 = 2 x CPU cores.</summary>
    public int MaxConcurrentRenders { get; set; }

    /// <summary>Maximum number of requests waiting for a render slot. Requests beyond this are rejected (HTTP 429)
    /// instead of piling up. 0 = unlimited.</summary>
    public int MaxQueueLength { get; set; } = 200;

    /// <summary>Restart a browser process after this many renders to keep memory in check. 0 = never.</summary>
    public int RecycleBrowserAfterRenders { get; set; } = 500;

    /// <summary>Default total time budget for a single render (navigation + waiting + printing).</summary>
    public int DefaultTimeoutMs { get; set; } = 60_000;

    /// <summary>Upper bound for the per-request timeout.</summary>
    public int MaxTimeoutMs { get; set; } = 180_000;

    /// <summary>Default viewport used to lay out the page before printing.</summary>
    public int ViewportWidth { get; set; } = 1280;
    public int ViewportHeight { get; set; } = 1024;

    /// <summary>Hosts that may be rendered (exact match or "*.example.com"). Empty = any host.
    /// Use this to prevent the service being abused to reach internal endpoints (SSRF).</summary>
    public string[] AllowedHosts { get; set; } = [];

    /// <summary>Allow rendering raw HTML passed in the request body (in addition to URLs).</summary>
    public bool AllowHtmlContent { get; set; } = true;

    /// <summary>Download &lt;img src="http..."&gt; in header/footer templates and inline them as data URIs.
    /// Chrome does not load remote resources in header/footer templates, so without this logos stay blank.</summary>
    public bool InlineTemplateImages { get; set; } = true;

    /// <summary>Run every job in the browser's shared default context instead of a fresh incognito context.
    /// Jobs then share the HTTP and image cache (logos, CSS, fonts, repeated photos are fetched and decoded once),
    /// which is much faster for heavy reports, but cookies/storage are shared too. Only enable for trusted sites.</summary>
    public bool ShareBrowserContext { get; set; }

    /// <summary>Retry a job once on a fresh browser when its browser crashed mid-render.</summary>
    public bool RetryOnBrowserCrash { get; set; } = true;

    /// <summary>URL patterns (wildcard '*') that pages are never allowed to load, for every request.</summary>
    public string[] BlockedUrls { get; set; } = [];

    /// <summary>Extra Chromium command line switches.</summary>
    public string[] ExtraBrowserArgs { get; set; } = [];

    /// <summary>Launch and warm up the browsers at startup instead of on the first request.</summary>
    public bool WarmUpOnStart { get; set; } = true;

    internal int EffectiveMaxConcurrentRenders =>
        MaxConcurrentRenders > 0 ? MaxConcurrentRenders : Math.Max(2, Environment.ProcessorCount * 2);
}
