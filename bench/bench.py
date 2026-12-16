"""Fire N requests with concurrency C at an endpoint; sample PSS of a process tree.
usage: bench.py --pid ROOTPID --url http://.../pdf --body req.json -n 48 -c 48 [--out dir]
   or: bench.py --pid ROOTPID --cmd 'shell cmd {i}' ...  (for CLI engines)"""
import argparse, json, os, subprocess, threading, time, urllib.request, statistics, concurrent.futures as cf

def tree(root):
    kids = {}
    for p in os.listdir('/proc'):
        if p.isdigit():
            try:
                with open(f'/proc/{p}/stat') as f: s = f.read()
                ppid = int(s.rsplit(')',1)[1].split()[1]); kids.setdefault(ppid, []).append(int(p))
            except Exception: pass
    out, st = [], [root]
    while st:
        x = st.pop(); out.append(x); st += kids.get(x, [])
    return out

def pss(pids):
    t = 0
    for p in pids:
        try:
            with open(f'/proc/{p}/smaps_rollup') as f:
                for l in f:
                    if l.startswith('Pss:'): t += int(l.split()[1]); break
        except Exception: pass
    return t // 1024

def cpu_ticks(pids):
    t = 0
    for p in pids:
        try:
            with open(f'/proc/{p}/stat') as f: s = f.read().rsplit(')',1)[1].split()
            t += int(s[11]) + int(s[12])
        except Exception: pass
    return t

ap = argparse.ArgumentParser()
ap.add_argument('--pid', type=int, required=True); ap.add_argument('--url'); ap.add_argument('--body'); ap.add_argument('--cmd')
ap.add_argument('-n', type=int, default=12); ap.add_argument('-c', type=int, default=12); ap.add_argument('--out'); ap.add_argument('--label', default='')
a = ap.parse_args()
body = open(a.body,'rb').read() if a.body else None
peak = [0]; stop = False; seen_cpu = {}
def sampler():
    while not stop:
        pids = tree(a.pid); peak[0] = max(peak[0], pss(pids))
        for p in pids:
            try:
                with open(f'/proc/{p}/stat') as f: s = f.read().rsplit(')',1)[1].split()
                seen_cpu[p] = int(s[11]) + int(s[12]) + int(s[13]) + int(s[14])
            except Exception: pass
        time.sleep(0.1)
base_pids = tree(a.pid)
for p in base_pids:
    try:
        with open(f'/proc/{p}/stat') as f: s = f.read().rsplit(')',1)[1].split()
        seen_cpu[p] = 0
    except Exception: pass
cpu0 = {}
for p in base_pids:
    try:
        with open(f'/proc/{p}/stat') as f: s = f.read().rsplit(')',1)[1].split()
        cpu0[p] = int(s[11]) + int(s[12]) + int(s[13]) + int(s[14])
    except Exception: pass
base = pss(base_pids)
th = threading.Thread(target=sampler, daemon=True); th.start()
def one(i):
    t = time.time()
    if a.cmd:
        r = subprocess.run(a.cmd.format(i=i), shell=True, capture_output=True); ok = r.returncode == 0; size = 0
        if not ok: print(r.stderr[-300:])
    else:
        req = urllib.request.Request(a.url, data=body, headers={'Content-Type':'application/json'})
        try:
            with urllib.request.urlopen(req, timeout=300) as r: data = r.read(); ok = r.status == 200; size = len(data)
            if a.out and i == 0: open(os.path.join(a.out, f'{a.label or "out"}.pdf'),'wb').write(data)
        except Exception as e: ok = False; size = 0; print('ERR', e)
    return time.time() - t, ok, size
t0 = time.time()
with cf.ThreadPoolExecutor(a.c) as ex: res = list(ex.map(one, range(a.n)))
wall = time.time() - t0
time.sleep(0.3); stop = True; th.join()
lat = sorted(r[0] for r in res); okc = sum(r[1] for r in res)
hz = os.sysconf('SC_CLK_TCK')
cpu = sum(v - cpu0.get(p, 0) for p, v in seen_cpu.items()) / hz
root_cpu = (seen_cpu.get(a.pid,0) - cpu0.get(a.pid,0)) / hz
root_mb = pss([a.pid])
r = dict(label=a.label, n=a.n, c=a.c, ok=okc, wall=round(wall,2), pdf_per_s=round(a.n/wall,2), p50=round(statistics.median(lat),2),
         p95=round(lat[int(len(lat)*0.95)-1 if len(lat)>1 else 0],2), cpu_s_per_pdf=round(cpu/a.n,2), base_mb=base, peak_mb=peak[0], size_kb=res[0][2]//1024, root_cpu_per_pdf=round(root_cpu/a.n,3), root_mb_end=root_mb)
print(json.dumps(r))
open(os.environ.get('RESULTS','results.jsonl'),'a').write(json.dumps(r)+'\n')
