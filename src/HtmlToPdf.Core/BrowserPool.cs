using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp;

namespace HtmlToPdf.Core;

/// <summary>
/// Keeps a small number of long-lived Chromium processes and hands out "leases" on them.
/// Every render gets its own incognito browser context (isolated cookies/storage) inside a shared process,
/// which is far cheaper than starting a browser per request. A global semaphore caps parallel renders and
/// a bounded wait queue sheds load instead of letting latency grow without limit.
/// Browsers are recycled after N renders and replaced automatically if they crash.
/// </summary>
public sealed class BrowserPool : IAsyncDisposable
{
    private readonly HtmlToPdfOptions _options;
    private readonly ILogger<BrowserPool> _logger;
    private readonly SemaphoreSlim _renderSlots;
    private readonly SemaphoreSlim _launchLock = new(1, 1);
    private readonly Lock _sync = new();
    private readonly List<BrowserSlot> _slots = [];
    private string? _executablePath;
    private int _waiting;
    private long _completed;
    private long _launched;
    private bool _disposed;

    public BrowserPool(IOptions<HtmlToPdfOptions> options, ILogger<BrowserPool> logger)
    {
        _options = options.Value;
        _logger = logger;
        _renderSlots = new SemaphoreSlim(_options.EffectiveMaxConcurrentRenders, _options.EffectiveMaxConcurrentRenders);
    }

    public PoolStats GetStats()
    {
        lock (_sync)
        {
            return new PoolStats(
                MaxConcurrentRenders: _options.EffectiveMaxConcurrentRenders,
                ActiveRenders: _options.EffectiveMaxConcurrentRenders - _renderSlots.CurrentCount,
                QueuedRequests: Volatile.Read(ref _waiting),
                Browsers: _slots.Count,
                BrowsersLaunched: Interlocked.Read(ref _launched),
                RendersCompleted: Interlocked.Read(ref _completed));
        }
    }

    /// <summary>Starts all browsers up front so the first requests do not pay the launch cost.</summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        await EnsureExecutableAsync(ct);
        var tasks = new List<Task<IBrowser>>();
        lock (_sync)
        {
            while (_slots.Count < Math.Max(1, _options.BrowserCount))
            {
                var slot = CreateSlot();
                tasks.Add(slot.BrowserTask);
            }
        }
        await Task.WhenAll(tasks);
    }

    /// <summary>Waits for a free render slot and returns a lease on a connected browser.</summary>
    public async Task<BrowserLease> AcquireAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var waiting = Interlocked.Increment(ref _waiting);
        try
        {
            if (_options.MaxQueueLength > 0 && waiting > _options.MaxQueueLength + _renderSlots.CurrentCount)
                throw new RendererBusyException($"Too many pending requests ({waiting - 1} waiting). Try again later.");
            await _renderSlots.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        try
        {
            await EnsureExecutableAsync(ct);
            for (var attempt = 0; ; attempt++)
            {
                BrowserSlot slot;
                lock (_sync)
                {
                    slot = PickSlot();
                    slot.Active++;
                }

                IBrowser browser;
                try
                {
                    browser = await slot.BrowserTask.WaitAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && attempt < 2)
                {
                    _logger.LogWarning(ex, "Browser launch failed, retrying");
                    Release(slot);
                    RemoveSlot(slot);
                    continue;
                }
                catch
                {
                    Release(slot);
                    RemoveSlot(slot);
                    throw;
                }

                if (!browser.IsConnected)
                {
                    Release(slot);
                    RemoveSlot(slot);
                    if (attempt < 2) continue;
                    throw new InvalidOperationException("Browser is not connected.");
                }

                return new BrowserLease(this, slot, browser);
            }
        }
        catch
        {
            _renderSlots.Release();
            throw;
        }
    }

    internal void Return(BrowserSlot slot)
    {
        Interlocked.Increment(ref _completed);
        Release(slot);
        _renderSlots.Release();
    }

    private void Release(BrowserSlot slot)
    {
        bool close;
        lock (_sync)
        {
            slot.Active--;
            close = slot.Retired && slot.Active == 0 && !slot.Closing;
            if (close) slot.Closing = true;
        }
        if (close) _ = CloseSlotAsync(slot);
    }

    /// <summary>Picks the least busy live browser, launching new ones up to BrowserCount. Caller holds _sync.</summary>
    private BrowserSlot PickSlot()
    {
        var live = _slots.Where(s => !s.Retired).ToList();
        if (live.Count < Math.Max(1, _options.BrowserCount))
        {
            var created = CreateSlot();
            live.Add(created);
        }

        var best = live.MinBy(s => s.Active)!;
        best.Renders++;
        if (_options.RecycleBrowserAfterRenders > 0 && best.Renders >= _options.RecycleBrowserAfterRenders)
        {
            // This lease still uses it; new leases go to a fresh browser. It is closed once idle.
            best.Retired = true;
            _logger.LogInformation("Recycling browser #{Id} after {Renders} renders", best.Id, best.Renders);
        }
        return best;
    }

    /// <summary>Caller holds _sync.</summary>
    private BrowserSlot CreateSlot()
    {
        var slot = new BrowserSlot(Interlocked.Increment(ref _launched));
        slot.BrowserTask = LaunchAsync(slot);
        _slots.Add(slot);
        return slot;
    }

    private void RemoveSlot(BrowserSlot slot)
    {
        lock (_sync)
        {
            slot.Retired = true;
            _slots.Remove(slot);
        }
    }

    private async Task<IBrowser> LaunchAsync(BrowserSlot slot)
    {
        await Task.Yield(); // never launch while holding the pool lock
        var args = new List<string>
        {
            "--no-sandbox",                  // containers usually lack the user namespaces Chrome's sandbox needs
            "--disable-setuid-sandbox",
            "--disable-dev-shm-usage",       // /dev/shm is tiny (64MB) in Docker; use /tmp instead
            "--disable-gpu",
            "--no-zygote",
            "--hide-scrollbars",
            "--mute-audio",
            "--font-render-hinting=none",    // consistent glyph metrics between machines
            "--disable-extensions",
            "--disable-background-networking",
            "--disable-background-timer-throttling",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-breakpad",
            "--disable-component-update",
            "--disable-default-apps",
            "--disable-sync",
            "--metrics-recording-only",
            "--no-first-run",
            "--no-default-browser-check",
            // site-per-process off: one renderer per page instead of one per frame origin (less memory).
            // WebUI omnibox popups are preloaded by default and cost ~85MB for nothing in headless use.
            "--disable-features=site-per-process,Translate,MediaRouter,OptimizationHints,DialMediaRouteProvider,BlinkGenPropertyTrees,WebUIOmniboxPopup,WebUIOmniboxAimPopup",
        };
        args.AddRange(_options.ExtraBrowserArgs);

        var launch = new LaunchOptions
        {
            ExecutablePath = _executablePath,
            HeadlessMode = HeadlessMode.Shell,
            Args = [.. args],
            DefaultViewport = null,
            Pipe = true, // talk to Chrome over a pipe instead of a local WebSocket
            ProtocolTimeout = Math.Max(_options.MaxTimeoutMs, 60_000) + 30_000,
            Timeout = 60_000,
        };

        var browser = await Puppeteer.LaunchAsync(launch);
        browser.Disconnected += (_, _) =>
        {
            _logger.LogWarning("Browser #{Id} disconnected; it will be replaced", slot.Id);
            RemoveSlot(slot);
        };
        _logger.LogInformation("Launched browser #{Id} ({Version})", slot.Id, await browser.GetVersionAsync());
        return browser;
    }

    private async Task CloseSlotAsync(BrowserSlot slot)
    {
        RemoveSlot(slot);
        try
        {
            if (slot.BrowserTask.IsCompletedSuccessfully)
                await slot.BrowserTask.Result.CloseAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error closing browser #{Id}", slot.Id);
        }
    }

    private async Task EnsureExecutableAsync(CancellationToken ct)
    {
        if (_executablePath is not null) return;
        await _launchLock.WaitAsync(ct);
        try
        {
            if (_executablePath is not null) return;
            var path = _options.ExecutablePath;
            if (string.IsNullOrWhiteSpace(path))
                path = Environment.GetEnvironmentVariable("PUPPETEER_EXECUTABLE_PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                _logger.LogInformation("No browser configured; downloading chrome-headless-shell to {Path}", _options.DownloadPath);
                var fetcher = new BrowserFetcher(new BrowserFetcherOptions
                {
                    Browser = SupportedBrowser.ChromeHeadlessShell,
                    Path = _options.DownloadPath,
                });
                var installed = await fetcher.DownloadAsync();
                path = installed.GetExecutablePath();
            }
            _executablePath = path;
        }
        finally
        {
            _launchLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        List<BrowserSlot> slots;
        lock (_sync)
        {
            slots = [.. _slots];
            _slots.Clear();
        }
        foreach (var slot in slots)
        {
            try
            {
                var browser = await slot.BrowserTask;
                await browser.CloseAsync();
            }
            catch
            {
                // shutting down anyway
            }
        }
    }

    internal sealed class BrowserSlot(long id)
    {
        public long Id { get; } = id;
        public Task<IBrowser> BrowserTask { get; set; } = null!;
        public int Active { get; set; }
        public int Renders { get; set; }
        public bool Retired { get; set; }
        public bool Closing { get; set; }
    }
}

/// <summary>Exclusive use of one render slot on a browser. Dispose to give it back.</summary>
public sealed class BrowserLease : IAsyncDisposable
{
    private readonly BrowserPool _pool;
    private readonly BrowserPool.BrowserSlot _slot;
    private int _returned;

    internal BrowserLease(BrowserPool pool, BrowserPool.BrowserSlot slot, IBrowser browser)
    {
        _pool = pool;
        _slot = slot;
        Browser = browser;
    }

    public IBrowser Browser { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _returned, 1) == 0) _pool.Return(_slot);
        return ValueTask.CompletedTask;
    }
}

public sealed record PoolStats(
    int MaxConcurrentRenders,
    int ActiveRenders,
    int QueuedRequests,
    int Browsers,
    long BrowsersLaunched,
    long RendersCompleted);
