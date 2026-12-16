# Performance investigation

What was measured to make the service as fast and lean as possible, what is adopted, and what was rejected.
All numbers: 4-core / 16 GB Linux VM, chrome-headless-shell 159, the sample condition report
(7 pages, ~55 printed photos, 4.7 MB PDF). Every candidate was checked against the reference PDF
(page count and a per-page pixel diff at 50 dpi); everything adopted produces a byte-for-byte identical rendering.

Two setups were used:

- **Real server**: the live report on `reports.example.com`. This is what users see, but network-bound.
- **Local mirror**: the same HTML, CSS and photos served from localhost (`bench/mirror`), to measure pure CPU and
  memory without network noise.

## Where the time goes

1. **Network, on the real server.** The report server speaks HTTP/1.1 only and has no cache headers on photos.
   Every job runs in its own incognito context, and Chrome allows 6 connections per host per context, so the
   ~105 image requests of one report go out ~17 rounds deep. From the test VM one request takes 0.2-0.5 s, so a
   single page load took ~8 s while Chrome used only ~1.5 s of CPU. The server itself sustains ~140 image
   requests per second, which is the real ceiling for many simultaneous jobs.
2. **Chrome CPU, on the local mirror.** ~0.65 CPU-s per PDF: renderer (layout, print, PDF) ~60%, browser
   process ~25%, network service ~10%. Images are about half of it; the 600 KB MudBlazor CSS and the
   header/footer are negligible.
3. **The .NET process.** ~0.1 CPU-s per PDF and, before this change, up to ~450 MB of heap under load.

## Ranked results

### Adopted

| # | Change | Effect | Where |
| --- | --- | --- | --- |
| 1 | **Pooled photo downloads** (`pooledFetchUrls`): matching requests are paused in Chrome (CDP `Fetch` domain) and downloaded by one shared .NET `SocketsHttpHandler` (32 keep-alive connections per server, shared by all jobs), then handed back to Chrome. Falls back to Chrome's own network on any error. | Real server, with #2: 48 at once 25.2 s → 12.3 s; one PDF 2.1 s → 1.4 s; Chrome CPU per PDF -20% (no TLS handshakes per job). | Service |
| 2 | **Block the thumbnail strip** (`blockUrls: ["*/files/Thumbnail/*"]`). The 52 thumbnails are hidden in print. | Identical PDF, half the requests: real server 1.36 → 1.88 PDF/s at 12 at once; one PDF 3.3 s → 2.1 s. | Example request |
| 3 | **`load` instead of `networkidle0` when JavaScript is off** (new default). Without scripts nothing can start loading after the load event; `networkidle0` just waits 500 ms more. | Identical PDF. One PDF on the mirror 1.0 s → 0.4 s; +10-15% throughput because render slots are not held idle. | Service default |
| 4 | **Streamed PDF transfer**: `printToPDF` with `ReturnAsStream`, base64 chunks decoded straight into one buffer. PuppeteerSharp first builds the whole base64 string (~2.7x the PDF size in UTF-16). | .NET memory after load 330-480 MB → ~210 MB; total peak at 48 at once 1.16-1.21 GB → 0.95-0.99 GB. Same throughput. | Service |

Combined, real server, same machine (README has the Docker numbers):

| Simultaneous | Before | After |
| --- | --- | --- |
| 1 | 4.0 s | 1.4 s |
| 12 (24 PDFs) | 16.9 s, peak 1041 MB | 7.0 s, peak 810 MB |
| 48 | 35.7 s, peak 1123 MB, 1.6 CPU-s/PDF | 12.3 s, peak 911 MB, 0.9 CPU-s/PDF |

### Measured, not adopted

| Candidate | Result | Why not |
| --- | --- | --- |
| Raw CDP driver instead of PuppeteerSharp (Node over `--remote-debugging-pipe`, `bench/cdp-driver.mjs`; Go chromedp or a .NET WebSocket client would land in the same place) | Driver CPU 0.04 vs 0.10 CPU-s/PDF; overall ~10% more throughput on the mirror, nothing on the real server. | Chrome is >85% of the cost. A rewrite of the browser layer (launch, crash handling, lifecycle, templates) for ≤10% CPU is not worth the risk. Revisit only if CPU-bound at scale. |
| .NET Native AOT | Builds; idle memory 59 → 35 MB. | ~3% of peak memory. Needs every PuppeteerSharp call to avoid anonymous types (PuppeteerSharp's source-generated JSON context rejects them). No CPU gain: the .NET process is not the bottleneck. |
| Workstation GC instead of server GC | Within noise. | |
| Chrome flags: `--enable-low-end-device-mode`, `--num-raster-threads=1`, `--disable-checker-imaging`, `--disable-lcd-text`, animation/scrolling threads off | All within ±5% (noise). | `--single-process` crashes. The existing flag set is already lean. |
| 2 or 4 browser processes instead of 1 with tabs | 4 processes ~+5% throughput, +80-100 MB. | Within noise for throughput; costs memory. Keep 1 (or 2 for crash isolation). |
| Shared browser context (`ShareBrowserContext`) with a cache | Mirror: 15-20% slower (disk cache writes). Real server, 12 at once: **4x slower** (all jobs share 6 connections). | Photos have no cache headers anyway. Documented as not recommended for speed. |
| Caching photos across jobs (in the pooled fetcher) | Same report printed repeatedly: 1.95 → 3.4 PDF/s. | Only helps reprints of the same report; different reports have different photos. Easy to add later if reprints are common. |
| Downscaling photos | Chrome embeds JPEGs as-is (no re-encode), so there is no decode cost to save. Downscaling would need a re-encode per image. | Smaller PDF, but more CPU, and changes output. |
| Lower concurrency (`MaxConcurrentRenders` = cores = 4) | Mirror: -8% throughput, -38% peak memory. Real server: -25% throughput. | A trade-off, not a win. Default stays 2 x cores; use cores when memory is tight. |
| Print-only HTML (server-rendered page without the `d-screen` duplicates: 536 KB → 322 KB) | +15% throughput on the mirror. | Needs a change in the report app (e.g. a `?print=1` mode that omits screen-only markup). Worth doing there: free and also shrinks the page download. |
| WeasyPrint (free, non-browser) on the same HTML | 11.7 CPU-s per PDF (17x Chrome), 6 pages instead of 7, no Chrome header/footer templates. | Slower and wrong. Prince was excluded (commercial). wkhtmltopdf is archived and has no flexbox (MudBlazor layout). Vivliostyle and Paged.js run on Chrome. |

## Why stop here

After the four adopted changes, on the real server the report server's ~140 requests/s is the ceiling: at 48 at
once Chrome no longer waits on its connection limit, and CPU per PDF is down to ~0.9 s. Every remaining
candidate in the service is either within ±5% (flags, process layout, GC, AOT) or a trade-off (concurrency).
The remaining real wins are outside the service: a print-only variant of the report page (+15% CPU, fewer
bytes) and an HTTP/2-capable, cacheable photo endpoint on the report server.

## Reproducing

```bash
# local mirror of the page (fill bench/mirror/mirror-data with page.html, CSS and photos first)
cd bench/mirror && go run . -root ./mirror-data &
# service benchmark: N requests, C at once, PSS memory and CPU of the whole process tree
python3 bench/bench.py --pid <service pid> --url http://localhost:8080/pdf --body examples/report-request.json -n 48 -c 48
# raw CDP driver for comparison
N=48 C=8 REQ=req.json CHROME=/opt/chrome/chrome-headless-shell node bench/cdp-driver.mjs
# fidelity check against the reference
python3 bench/compare.py reference.pdf out.pdf
```
