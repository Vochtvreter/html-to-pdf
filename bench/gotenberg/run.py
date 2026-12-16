"""Head-to-head benchmark: this service vs Gotenberg, same machine, same Docker limits, same report.

Every (engine config, resource limit, concurrency) cell runs in a fresh container: start, wait for health,
one warm-up conversion, then N requests with C at once. Memory (working set = usage - inactive file) and CPU
come from the container's cgroup (v1 or v2), sampled every 100 ms.

usage: python3 run.py --out results.jsonl --configs ours,g840-default --limits 4cpu,2cpu-1g --levels 1,6,12,24,48
Environment: PROXY (optional outbound proxy, e.g. in a sandbox), NSSDB (optional host dir with an NSS db
that trusts the proxy CA), OURS_IMAGE (default html-to-pdf:latest).
"""
import argparse, base64, copy, json, os, statistics, subprocess, threading, time, urllib.request, uuid
import concurrent.futures as cf

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
REQ = json.load(open(os.path.join(REPO, 'examples', 'report-request.json')))
PROXY = os.environ.get('PROXY', '')
NSSDB = os.environ.get('NSSDB', '')
OURS_IMAGE = os.environ.get('OURS_IMAGE', 'html-to-pdf:latest')
LOGO = 'https://assets.example.com/reports/default.png'

LIMITS = {
    '4cpu': ['--cpus=4'],
    '2cpu-1g': ['--cpus=2', '--memory=1g', '--memory-swap=1g'],
}

# ---- request variants for this service (used for the ablation ladder) --------------------------------
def ours_body(js=False, wait=None, block_fonts=True, block_thumbs=True, pooled=True):
    r = copy.deepcopy(REQ)
    r['disableJavaScript'] = not js
    if wait: r['waitUntil'] = wait
    bl = []
    if block_fonts: bl += ['*fonts.googleapis.com*', '*fonts.gstatic.com*']
    if block_thumbs: bl += ['*/files/Thumbnail/*']
    r['blockUrls'] = bl
    if not pooled: r.pop('pooledFetchUrls', None)
    return json.dumps(r).encode()

# ---- Gotenberg: same page, paper, margins, header and footer ------------------------------------------
_logo_data = None
def gotenberg_files():
    global _logo_data
    if _logo_data is None:
        with urllib.request.urlopen(LOGO, timeout=30) as f:
            _logo_data = 'data:image/png;base64,' + base64.b64encode(f.read()).decode()
    wrap = lambda b: ('<!doctype html><html><head><meta charset="utf-8"></head><body>' + b + '</body></html>').encode()
    # Chrome does not load remote images in header templates, so the logo is inlined (as Gotenberg users must).
    return {'header.html': wrap(REQ['headerHtml'].replace(LOGO, _logo_data)), 'footer.html': wrap(REQ['footerHtml'])}

def multipart(fields, files):
    b = uuid.uuid4().hex; out = []
    for k, v in fields.items():
        out.append(f'--{b}\r\nContent-Disposition: form-data; name="{k}"\r\n\r\n{v}\r\n'.encode())
    for name, data in files.items():
        out.append(f'--{b}\r\nContent-Disposition: form-data; name="files"; filename="{name}"\r\nContent-Type: text/html\r\n\r\n'.encode() + data + b'\r\n')
    out.append(f'--{b}--\r\n'.encode())
    return b''.join(out), f'multipart/form-data; boundary={b}'

def gotenberg_body():
    fields = dict(url=REQ['url'], paperWidth='8.27', paperHeight='11.7', marginTop='20mm', marginBottom='0.4in',
                  marginLeft='10mm', marginRight='10mm', printBackground='true')
    return multipart(fields, gotenberg_files())

GOT_DENY = [r'^file:(?!//\/tmp/).*', r'.*fonts\.googleapis\.com.*', r'.*fonts\.gstatic\.com.*', r'.*/files/Thumbnail/.*']

def gotenberg_cfg(tag, tuned, deny=True):
    args = ['gotenberg', '--chromium-auto-start=true']
    if PROXY: args.append(f'--chromium-proxy-server={PROXY}')
    if tuned:
        # Raise the 30 s API timeout, no queue limit, JS off (the page is server-rendered) and the same
        # blocked URLs as our request. --chromium-max-concurrency only exists from 8.27; 6 is its maximum.
        args += ['--api-timeout=300s', '--chromium-disable-javascript=true', '--chromium-max-queue-size=0']
        if deny: args += [f'--chromium-deny-list={d}' for d in GOT_DENY]
    vol = ['-v', f'{NSSDB}:/home/gotenberg/.pki/nssdb'] if NSSDB else []
    body, ctype = None, None
    return dict(image=f'gotenberg/gotenberg:{tag}', run=vol, cmd=args, port=3000, health='/health',
                url='http://127.0.0.1:3000/forms/chromium/convert/url', body=gotenberg_body)

def ours_cfg(**kw):
    env = ['-e', 'TZ=Europe/Brussels']
    if PROXY: env += ['-e', f'HTTPS_PROXY={PROXY}', '-e', f'HtmlToPdf__ExtraBrowserArgs__0=--proxy-server={PROXY}']
    vol = ['-v', f'{NSSDB}:/tmp/.pki/nssdb'] if NSSDB else []
    return dict(image=OURS_IMAGE, run=['--init', '--shm-size=256m'] + env + vol, cmd=[], port=8080, health='/health',
                url='http://127.0.0.1:8080/pdf', body=lambda: (ours_body(**kw), 'application/json'))

CONFIGS = {
    'ours':           lambda: ours_cfg(),
    'g840-default':   lambda: gotenberg_cfg('8.40.0', False),
    'g840-tuned':     lambda: gotenberg_cfg('8.40.0', True),
    'g840-tuned-nodeny': lambda: gotenberg_cfg('8.40.0', True, deny=False),  # isolates the deny-list cost
    'g826-default':   lambda: gotenberg_cfg('8.26.0', False),
    'g826-tuned':     lambda: gotenberg_cfg('8.26.0', True),
    # ablation ladder: start from a Gotenberg-equivalent request and add one difference at a time
    'abl-0-gotenberg-like': lambda: ours_cfg(js=True, wait='networkidle0', block_fonts=False, block_thumbs=False, pooled=False),
    'abl-1-js-off':         lambda: ours_cfg(js=False, wait='networkidle0', block_fonts=False, block_thumbs=False, pooled=False),
    'abl-2-load-wait':      lambda: ours_cfg(js=False, wait='load', block_fonts=False, block_thumbs=False, pooled=False),
    'abl-3-block-urls':     lambda: ours_cfg(js=False, wait='load', block_fonts=True, block_thumbs=True, pooled=False),
    'abl-4-pooled-fetch':   lambda: ours_cfg(),
}

# ---- cgroup metrics ---------------------------------------------------------------------------------
def cg_paths(cid):
    v1 = f'/sys/fs/cgroup/memory/docker/{cid}'
    if os.path.isdir(v1):
        return dict(v=1, mem=v1, cpu=f'/sys/fs/cgroup/cpuacct/docker/{cid}')
    for p in (f'/sys/fs/cgroup/system.slice/docker-{cid}.scope', f'/sys/fs/cgroup/docker/{cid}'):
        if os.path.isdir(p): return dict(v=2, mem=p, cpu=p)
    raise RuntimeError('cgroup not found')

def read_mem(cg):
    st = dict(l.split() for l in open(os.path.join(cg['mem'], 'memory.stat')))
    if cg['v'] == 1:
        return int(open(os.path.join(cg['mem'], 'memory.usage_in_bytes')).read()) - int(st.get('total_inactive_file', 0))
    return int(open(os.path.join(cg['mem'], 'memory.current')).read()) - int(st.get('inactive_file', 0))

def read_cpu(cg):  # seconds
    if cg['v'] == 1: return int(open(os.path.join(cg['cpu'], 'cpuacct.usage')).read()) / 1e9
    for l in open(os.path.join(cg['cpu'], 'cpu.stat')):
        if l.startswith('usage_usec'): return int(l.split()[1]) / 1e6

def oom_kills(cg):
    try:
        for l in open(os.path.join(cg['mem'], 'memory.oom_control' if cg['v'] == 1 else 'memory.events')):
            if l.startswith('oom_kill '): return int(l.split()[1])
    except Exception: pass
    return 0

# ---- one cell ---------------------------------------------------------------------------------------
def sh(*a, check=True): return subprocess.run(a, capture_output=True, text=True, check=check).stdout.strip()

def post(url, body, ctype, timeout=330):
    req = urllib.request.Request(url, data=body, headers={'Content-Type': ctype})
    t = time.time()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            data = r.read(); return time.time() - t, r.status, data
    except urllib.error.HTTPError as e: return time.time() - t, e.code, b''
    except Exception as e: return time.time() - t, type(e).__name__, b''

def run_cell(name, cfg, limit, c, n, pdfdir):
    sh('docker', 'rm', '-f', 'bench-target', check=False)
    cid = sh('docker', 'run', '-d', '--name', 'bench-target', '--network', 'host', *LIMITS[limit], *cfg['run'], cfg['image'], *cfg['cmd'])
    base = f"http://127.0.0.1:{cfg['port']}"
    for _ in range(120):
        try:
            urllib.request.urlopen(base + cfg['health'], timeout=2).read(); break
        except Exception: time.sleep(0.5)
    body, ctype = cfg['body']()
    w = post(cfg['url'], body, ctype)  # warm-up (browser start, DNS, TLS)
    cg = cg_paths(cid); time.sleep(1)
    idle_mb = read_mem(cg) / 2**20
    samples = []; stop = threading.Event()
    def sampler():
        while not stop.is_set():
            try: samples.append((time.time(), read_mem(cg), read_cpu(cg)))
            except Exception: pass
            time.sleep(0.1)
    th = threading.Thread(target=sampler, daemon=True); th.start()
    oom0 = oom_kills(cg); cpu0 = read_cpu(cg); t0 = time.time()
    with cf.ThreadPoolExecutor(c) as ex:
        res = list(ex.map(lambda i: post(cfg['url'], body, ctype), range(n)))
    wall = time.time() - t0; cpu = read_cpu(cg) - cpu0
    stop.set(); th.join()
    restarts = sh('docker', 'inspect', '-f', '{{.RestartCount}} {{.State.Running}} {{.State.OOMKilled}}', cid, check=False)
    ok = [r for r in res if r[1] == 200 and r[2][:4] == b'%PDF']
    lat_ok = sorted(r[0] for r in ok)
    errors = {}
    for r in res:
        if not (r[1] == 200 and r[2][:4] == b'%PDF'): errors[str(r[1])] = errors.get(str(r[1]), 0) + 1
    if ok:
        open(os.path.join(pdfdir, f'{name}_{limit}_c{c}.pdf'), 'wb').write(ok[0][2])
    # peak CPU: busiest 1 s window
    peak_cores = 0.0
    for i in range(len(samples)):
        j = i
        while j < len(samples) and samples[j][0] - samples[i][0] < 1.0: j += 1
        if j < len(samples) and samples[j][0] > samples[i][0]:
            peak_cores = max(peak_cores, (samples[j][2] - samples[i][2]) / (samples[j][0] - samples[i][0]))
    rec = dict(config=name, limit=limit, c=c, n=n, ok=len(ok), failed=n - len(ok), errors=errors,
               wall_s=round(wall, 2), pdf_per_s=round(len(ok) / wall, 3),
               p50_s=round(statistics.median(lat_ok), 2) if ok else None,
               p95_s=round(lat_ok[max(0, int(round(len(lat_ok) * 0.95)) - 1)], 2) if ok else None,
               max_s=round(lat_ok[-1], 2) if ok else None,
               idle_mb=round(idle_mb), peak_mb=round(max((s[1] for s in samples), default=0) / 2**20),
               cpu_s=round(cpu, 1), cpu_s_per_pdf=round(cpu / max(1, len(ok)), 2), avg_cores=round(cpu / wall, 2),
               peak_cores=round(peak_cores, 2), oom_kills=oom_kills(cg) - oom0, warmup_status=w[1],
               container=restarts, pdf_kb=len(ok[0][2]) // 1024 if ok else 0)
    sh('docker', 'rm', '-f', 'bench-target', check=False)
    return rec

if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('--configs', default='ours,g840-default,g840-tuned,g826-default,g826-tuned')
    ap.add_argument('--limits', default='4cpu,2cpu-1g')
    ap.add_argument('--levels', default='1,6,12,24,48')
    ap.add_argument('--out', default='results.jsonl'); ap.add_argument('--pdfdir', default='pdfs')
    a = ap.parse_args(); os.makedirs(a.pdfdir, exist_ok=True)
    for limit in a.limits.split(','):
        for name in a.configs.split(','):
            for c in map(int, a.levels.split(',')):
                n = 3 if c == 1 else c   # c=1: three sequential PDFs; otherwise exactly C at once
                rec = run_cell(name, CONFIGS[name](), limit, c, n, a.pdfdir)
                print(json.dumps(rec), flush=True)
                with open(a.out, 'a') as f: f.write(json.dumps(rec) + '\n')
