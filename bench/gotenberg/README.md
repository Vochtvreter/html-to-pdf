# Gotenberg vs this service

Head-to-head benchmark on the sample condition report (7 pages, ~55 photos), same machine, same Docker limits.
Results from 2026-12-16 are in `results/` (raw JSON lines and charts).

```bash
docker build -t html-to-pdf:latest .
docker pull gotenberg/gotenberg:8.40.0 && docker pull gotenberg/gotenberg:8.26.0
# main matrix: 5 configs x 2 limits (4 CPU; 2 CPU + 1 GB) x concurrency 1, 6, 12, 24, 48
python3 bench/gotenberg/run.py --out main.jsonl --pdfdir pdfs
# ablation: our service starting from Gotenberg's default request, one difference added at a time
python3 bench/gotenberg/run.py --configs abl-0-gotenberg-like,abl-1-js-off,abl-2-load-wait,abl-3-block-urls,g840-tuned-nodeny \
  --limits 4cpu --levels 1,12,48 --out ablation.jsonl --pdfdir pdfs-abl
python3 bench/gotenberg/plot.py main.jsonl ablation.jsonl --out charts
python3 bench/compare.py reference.pdf pdfs/ours_4cpu_c12.pdf
```

Each cell runs in a fresh container (`--network host`), waits for health, does one warm-up conversion, then sends
N requests with C at once (C=1: three in a row). Memory is the container's working set (cgroup usage minus inactive
file cache) sampled every 100 ms; CPU is the container's total CPU time. In a sandbox with an egress proxy, set
`PROXY` (passed to Chrome) and `NSSDB` (an NSS db that trusts the proxy CA).

Configs:

| Name | What |
| --- | --- |
| `ours` | This service with `examples/report-request.json` |
| `g840-default` / `g826-default` | "Standard": Gotenberg out of the box, 30 s API timeout, JavaScript on |
| `g840-tuned` / `g826-tuned` | "Tuned": configured by us for a fair comparison. API timeout 300 s, no queue limit, JavaScript off, Google Fonts and thumbnails denied. 8.26's deny list does not apply to sub-resources. |
| `g840-tuned-nodeny` | As tuned, without the deny list |
| `abl-*` | This service with standard Gotenberg's request, then JS off, `load` wait, URL blocking; `ours` adds pooled photo downloads |

## Results (2026-12-16) as multipliers

Compared with tuned Gotenberg 8.40, this service is:

| | 12 at once (4 CPU) | 48 at once (4 CPU) | 48 at once (2 CPU, 1 GB) |
| --- | --- | --- | --- |
| Speed | 2.0× faster | 2.7× faster | 2.3× faster |
| CPU seconds per PDF | 2.0× less (1.1 vs 2.3) | 2.2× less (1.0 vs 2.3) | 2.6× less (1.0 vs 2.5) |
| Peak memory | about equal (700 vs 740 MB) | 1.1× more (860 vs 770 MB) | 1.7× less (510 vs 870 MB) |

Compared with standard Gotenberg 8.40: about 20× faster at 12 at once (it finishes 3 of 12), 7.6× less CPU per PDF
(1.9 s vs 14 s for a single PDF), 3.5× less memory at 12 at once (700 MB vs 2.4 GB); in 1 GB it is OOM-killed.
This service failed 0 of 186 requests in the whole matrix.

Charts in `results/charts/`: `throughput.png`, `failures.png`, `cpu.png` (CPU seconds per finished PDF), `memory.png`,
`latency.png`, `ablation.png`. CPU per PDF is the container's total CPU time divided by finished PDFs; failed
standard runs are left out of `cpu.png` above 20 s.
