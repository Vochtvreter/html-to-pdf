# HtmlToPdf

A small .NET 10 service that prints web pages to PDF. Send it a URL (or raw HTML), optionally with an HTML
header and footer, and get a PDF back. It runs in Docker and is built to handle many PDFs at the same time
without falling over.

## Why not just Gotenberg / a browser per request?

The output has to look exactly like Chrome's print output, so the engine is Chrome. What usually makes
Chrome-based converters slow or crash under load is how the browser is driven, not the browser itself:

| Problem | What this service does |
| --- | --- |
| Starting a browser (or a heavy browser setup) per document | One long-lived, warm `chrome-headless-shell` process (the stripped-down headless build of Chrome). Each job gets its own **incognito browser context** in that process: isolated cookies/storage, created in milliseconds. |
| Everything runs at once, memory spikes, the process is OOM-killed | A hard cap on parallel renders (default `2 x CPU cores`). Extra requests wait in a queue. When the queue is full the service answers `429` with `Retry-After` instead of crashing. |
| Memory creeps up over time | Each browser is recycled after N renders (default 500), gracefully: new jobs go to a fresh browser, the old one is closed when its running jobs finish. |
| A browser crash takes the service down | A crashed browser is detected and replaced automatically, and the jobs that were running on it are retried once on the new browser. |
| Restarts stop all work | Recycling is rolling: no job ever waits for a restart. |
| Every job downloads ~100 images over Chrome's 6 connections per host | Optional `pooledFetchUrls`: matching resources (report photos) are downloaded by one shared .NET connection pool with warm keep-alive connections and up to 32 parallel connections per server. |
| Logos in header/footer stay blank | Chrome renders header/footer templates offline. Remote `<img>` sources in templates are downloaded once, cached and inlined as data URIs. |
| Images not loaded yet when printing | After the page settles, the service forces lazy images to load and waits for all images and web fonts. |

First measurement on a 4-core machine with a report-like page (40 photos, header, footer, 5 pages):
48 simultaneous requests, all succeeded in ~11 s (14.5 s in Docker limited to 2 CPUs / 1 GB, peak ~150 MB).

## Compared with Gotenberg

Head-to-head on the real test report (7 pages, ~55 photos, header and footer), on the same machine with the same
Docker limits, each run in a fresh container. All setups produce the same 7-page PDF.

**What "standard" and "tuned" mean.** *Standard* Gotenberg is Gotenberg as it comes out of the box (JavaScript on,
30 s time limit). *Tuned* Gotenberg is Gotenberg configured by us, as far as its options allow, to make the comparison
fair: JavaScript off, 300 s time limit, Google Fonts and unprinted thumbnails blocked. Both Gotenberg 8.40 and 8.26
were tested; the numbers below use 8.40, the faster one.

**In short, compared with tuned Gotenberg, this service is:**

| | 12 PDFs at once | 48 PDFs at once | Small server (2 CPU, 1 GB), 48 at once |
| --- | --- | --- | --- |
| Speed (finished PDFs per second) | **2.0× faster** (1.97 vs 0.99) | **2.7× faster** (2.86 vs 1.05) | **2.3× faster** (1.78 vs 0.77) |
| Processor work per PDF | **2.0× less** (1.1 s vs 2.3 s) | **2.2× less** (1.0 s vs 2.3 s) | **2.6× less** (1.0 s vs 2.5 s) |
| Peak memory | about the same (700 MB vs 740 MB) | 1.1× more (860 MB vs 770 MB) | **1.7× less** (510 MB vs 870 MB) |
| Failed PDFs | 0 vs 0 | 0 vs 0 | 0 vs 0 |

**And compared with standard Gotenberg:**

- **About 20× faster** at 12 at once (1.97 vs 0.10 finished PDFs per second): standard Gotenberg finishes only
  **3 of 12** PDFs; the rest run into its 30 s time limit. At 48 at once it finishes none.
- **7.6× less processor work** per PDF (1.9 s vs 14 s for a single PDF), because it runs the page's scripts for
  every PDF.
- **3.5× less memory** at 12 at once (700 MB vs 2.4 GB). On a 1 GB server standard Gotenberg runs out of memory and
  its browser is killed; this is the crash the current setup hits at ~12 PDFs.

**This service failed 0 of 186 PDFs** across all tests, including the 1 GB server.

Full numbers at 48 at once on 4 CPUs:

| | Finished PDFs per second | Failed | Total time | Slowest request | Processor per PDF | Peak memory |
| --- | --- | --- | --- | --- | --- | --- |
| **This service** | **2.86** | **0 / 48** | **16.8 s** | **16.7 s** | **1.0 s** | 860 MB |
| Gotenberg 8.40 tuned | 1.05 | 0 / 48 | 45.8 s | 45.8 s | 2.3 s | 773 MB |
| Gotenberg 8.26 tuned | 0.36 | 0 / 48 | 133.1 s | 133.1 s | 2.2 s | 520 MB |
| Gotenberg 8.40 standard | 0 | 48 / 48 | | | | 2.5 GB |
| Gotenberg 8.26 standard | 0.17 | 43 / 48 | | | | 495 MB |

Gotenberg 8.26 is 8× slower than this service because it converts one page at a time. Tuned Gotenberg keeps the
processors less busy (59% vs 73% on average at 48 at once) because it sits idle while it waits for photo downloads,
which is also why it is slower.

![Speed](bench/gotenberg/results/charts/throughput.png)
![Failures](bench/gotenberg/results/charts/failures.png)
![Processor work per PDF](bench/gotenberg/results/charts/cpu.png)
![Memory](bench/gotenberg/results/charts/memory.png)

### Where the difference comes from

Starting from this service with exactly standard Gotenberg's request, then adding one change at a time
(4 CPUs, 12 and 48 at once):

| Change | Gain |
| --- | --- |
| JavaScript off (no Blazor WebAssembly boot per PDF) | **3.8x** (0.26 → 0.98 PDFs/s at 12 at once) |
| Shared, pooled photo downloads (`pooledFetchUrls`) | **1.55x** (1.84 → 2.86 at 48) |
| Block Google Fonts and the unprinted thumbnails | **1.4x** (1.12 → 1.60 at 12, 1.32 → 1.84 at 48) |
| `load` wait instead of network idle | 1.05–1.15x |
| The engine itself, same settings as tuned Gotenberg | **1.6–1.8x** (1.60 vs 0.99 at 12, 1.84 vs 1.05 at 48; 1.0 vs 2.3 s CPU per PDF) |

So most of the gain is in how the page is requested, and part of that (JavaScript off, URL blocking) can also be
applied to Gotenberg. What Gotenberg cannot do is share photo downloads between jobs, and its per-job overhead
(a fresh browser context per conversion, so nothing is reused between jobs) costs ~1.7x on top.

![Ablation](bench/gotenberg/results/charts/ablation.png)
![Waiting time](bench/gotenberg/results/charts/latency.png)

The scripts, raw results and how to reproduce them are in [bench/gotenberg](bench/gotenberg/README.md). Every
optimization that was measured, including the ones that did not help, is in
[docs/performance.md](docs/performance.md).

## Run it

```bash
docker compose up --build
# or
docker build -t html-to-pdf .
docker run --rm -p 8080:8080 --init html-to-pdf
```

```bash
# simplest call
curl -o page.pdf "http://localhost:8080/pdf?url=https://example.com"

# full JSON API
curl -o report.pdf -X POST http://localhost:8080/pdf \
  -H "Content-Type: application/json" \
  --data @examples/report-request.json
```

`examples/` holds a header and footer that reproduce the sample condition report layout
(logo, title, customer address, rule line / date, page x/y), and the request that uses them.

### The sample condition report

`examples/report-request.json` reproduces the Gotenberg reference PDF for the test report: same paper size
(8.27in x 11.7in, as Gotenberg uses), 7 pages, identical page breaks, and the page content is pixel-identical at
60 dpi; header and footer text positions match to within 0.2pt. Things that matter for this page:

- **`disableJavaScript: true`.** The report is fully server-rendered, but with JavaScript on, every PDF boots the
  Blazor WebAssembly runtime (~250 extra `_framework` downloads per page), which costs ~6 s and ~350 MB of renderer
  memory per PDF and produces exactly the same output. With JavaScript off a PDF takes ~4.5 s and ~85 MB.
- **Block Google Fonts.** The page maps `Inter` to the local Liberation Sans, and the reference PDF uses Liberation
  Sans, but the page also loads Inter from Google Fonts, which would win. Blocking `fonts.googleapis.com` and
  `fonts.gstatic.com` gives the reference fonts and saves the downloads.
- **Block the thumbnails.** The page contains a thumbnail strip (52 images) that is hidden in print. Blocking
  `*/files/Thumbnail/*` gives a byte-for-byte identical PDF with half the image downloads.
- **Pool the photo downloads.** The report server speaks HTTP/1.1, so Chrome fetches the ~55 photos over at most
  6 connections per job. `pooledFetchUrls: ["https://reports.example.com/files/*"]` downloads them through
  the service's shared connection pool instead.
- Margins: top `20mm`, bottom `0.4in`, left/right `10mm`. Chrome adds its own padding below a footer template, so
  the footer uses `margin-bottom:-12px` to sit where Gotenberg's did.

Smoke test against the real page (Docker, 4 cores, JavaScript off), all requests returned the 7-page PDF:

| Simultaneous requests | Limits | Wall time | Per request (median / max) | Peak container memory |
| --- | --- | --- | --- | --- |
| 1 | none | 4.4 s | 4.4 s | 228 MB |
| 12 | none (8 parallel) | 11.6 s | 6.6 s / 11.6 s | 700 MB |
| 24 | none (8 parallel) | 18.4 s | 12.2 s / 18.3 s | 895 MB |
| 48 | none (8 parallel) | 35.5 s | 18.3 s / 35.3 s | 910 MB |
| 12 | `--cpus=2 --memory=1g` (4 parallel) | 17.2 s | 11.6 s / 17.0 s | 500 MB |

After the tuning above (pooled photo downloads, thumbnails blocked, `load` instead of `networkidle0`, streamed
PDF transfer), same machine, real report server, identical PDF:

| Simultaneous requests | Before: wall / median | After: wall / median | Peak memory before / after | CPU per PDF before / after |
| --- | --- | --- | --- | --- |
| 1 | 4.0 s | 1.4 s | 448 / 416 MB | 1.7 / 1.6 s |
| 12 | 16.9 s for 24 / 5.7 s | 7.0 s for 24 / 2.8 s | 1041 / 810 MB | 1.5 / 0.9 s |
| 48 | 35.7 s / 20.5 s | 12.3 s / 7.4 s | 1123 / 911 MB | 1.6 / 0.9 s |

See [docs/performance.md](docs/performance.md) for everything that was measured, including what did not help.

With JavaScript on, 12 simultaneous requests took 38.6 s and peaked at 2.9 GB; in a 1 GB container Chrome's
renderers ran out of memory and 10 of 12 failed with `502 Page crashed` (the service itself stayed up).

## API

| Endpoint | |
| --- | --- |
| `POST /pdf` | JSON body (below). Returns `application/pdf`. Add `?download=true` for an attachment file name. |
| `GET /pdf?url=...` | Same, with the common options as query parameters. |
| `GET /health` | Liveness plus pool statistics. |
| `GET /stats` | Pool statistics: active renders, queued requests, browsers, renders completed. |

Errors are `application/problem+json`: `400` invalid request, `502` page could not be loaded (or returned an
HTTP error), `429` queue full (retry later), `504` render timed out.

### Request body

| Field | Default | Description |
| --- | --- | --- |
| `url` | | Page to print (http/https). Either `url` or `html` is required. |
| `html` | | Raw HTML to print instead of a URL. |
| `headerHtml` / `footerHtml` | | HTML repeated on every page. Chrome placeholders: `<span class="pageNumber">`, `totalPages`, `date`, `title`, `url`. Style everything inline; external CSS is not loaded. |
| `format` | `A4` | A0–A6, Letter, Legal, Tabloid, Ledger. |
| `width` / `height` | | Custom paper size, e.g. `"210mm"`. Overrides `format`. |
| `landscape` | `false` | |
| `printBackground` | `true` | |
| `preferCssPageSize` | `false` | Use the page's `@page { size }`. |
| `scale` | `1` | 0.1–2. |
| `marginTop/Bottom/Left/Right` | `10mm` | Top defaults to `25mm` with a header, bottom to `18mm` with a footer. |
| `pageRanges` | all | e.g. `"1-3, 5"`. |
| `waitUntil` | `networkidle0`, or `load` when `disableJavaScript` is true | `load`, `domcontentloaded`, `networkidle0`, `networkidle2`. Without JavaScript nothing can load after the load event, so waiting another 500 ms for network idle only adds latency. |
| `waitForSelector` | | CSS selector that must exist before printing. |
| `waitForFunction` | | JS expression that must become truthy, e.g. `window.reportReady === true`. |
| `waitForImages` | `true` | Wait for all images (lazy ones too) and fonts. |
| `delayMs` | | Extra wait before printing. |
| `mediaType` | `print` | `print` or `screen` CSS. |
| `timeoutMs` | `60000` | Total budget for this job (capped by `MaxTimeoutMs`). |
| `viewportWidth/Height` | `1280x1024` | |
| `disableJavaScript` | `false` | Print the server-rendered HTML only. Much cheaper for pre-rendered pages (e.g. Blazor Server with prerendering: no SignalR circuit per PDF). |
| `blockUrls` | | URL patterns the page may not load (`*` wildcard), e.g. `["*fonts.googleapis.com*"]`. Uses Chrome's network-level blocking, no per-request interception cost. |
| `pooledFetchUrls` | | URL patterns (`*` wildcard) downloaded by the service's shared connection pool instead of by Chrome, e.g. `["https://reports.example.com/files/*"]`. Much faster for image-heavy pages on a slow or HTTP/1.1 server. Cookies are not sent for these requests; on any error the request falls back to Chrome. |
| `httpHeaders` | | Extra headers for every request the page makes (auth, `Accept-Language`). |
| `outline` / `tagged` | `false` | PDF bookmarks / tagged (accessible) PDF. |

## Configuration

Settings live in the `HtmlToPdf` section of `appsettings.json` and can be set with environment variables
(`HtmlToPdf__MaxConcurrentRenders=8`).

| Setting | Default | |
| --- | --- | --- |
| `MaxConcurrentRenders` | `0` (= 2 x cores) | Hard cap on parallel renders. The main knob: lower it for very heavy pages. |
| `MaxQueueLength` | `200` | Requests allowed to wait. Beyond this: `429`. `0` = unlimited. |
| `BrowserCount` | `1` | Chrome processes. More than one spreads work and limits the impact of a crash. |
| `RecycleBrowserAfterRenders` | `500` | `0` = never. |
| `DefaultTimeoutMs` / `MaxTimeoutMs` | `60000` / `180000` | |
| `AllowedHosts` | any | Restrict which hosts may be printed (`reports.example.com`, `*.example.com`). Strongly recommended when the service is reachable by others, to prevent it being used to reach internal addresses. |
| `AllowHtmlContent` | `true` | Allow the `html` field. |
| `ShareBrowserContext` | `false` | Share cache/cookies between jobs. Default: incognito context per job. Not recommended for speed: jobs then share Chrome's 6 connections per host (4x slower with 12 concurrent jobs against an HTTP/1.1 server), and only resources with cache headers are reused. Use `PooledFetchUrls`. |
| `RetryOnBrowserCrash` | `true` | Retry a job once if its browser crashed. |
| `InlineTemplateImages` | `true` | Inline remote images in header/footer templates. |
| `ExecutablePath` | | Chrome binary. Without it (outside Docker), a matching `chrome-headless-shell` is downloaded on first start. |
| `WarmUpOnStart` | `true` | Start browsers at boot. |
| `BlockedUrls` | | URL patterns blocked for every request (added to the request's `blockUrls`). |
| `PooledFetchUrls` | | URL patterns fetched through the shared pool for every request (added to the request's `pooledFetchUrls`). |
| `PooledFetchMaxConnectionsPerServer` | `32` | Parallel connections per server, shared by all jobs. |
| `ExtraBrowserArgs` | | Extra Chromium switches. |

The date in a footer (`<span class="date">`) uses the container's time zone: set `TZ`.

## Use as a library

`src/HtmlToPdf.Core` has no ASP.NET dependency:

```csharp
services.AddHtmlToPdf(o => o.MaxConcurrentRenders = 8);
// ...
byte[] pdf = await renderer.RenderAsync(new PdfRequest { Url = "https://example.com", FooterHtml = "..." });
```

## Development

```bash
dotnet build
dotnet run --project src/HtmlToPdf.Api          # downloads chrome-headless-shell on first run
PUPPETEER_EXECUTABLE_PATH=/path/to/chrome-headless-shell dotnet test   # browser tests run only with a browser
```

The Docker image uses Chrome for Testing's linux64 build, so it is amd64 only.
