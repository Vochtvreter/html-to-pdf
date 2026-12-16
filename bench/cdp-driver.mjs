// Minimal raw-CDP driver over --remote-debugging-pipe. Runs N jobs with concurrency C, prints JSON stats.
// env: CHROME, FLAGS (extra, space-separated), N, C, URL, BROWSERS (processes), SHARED=1 (reuse default context), WAIT=load|idle, OUT
import { spawn } from 'node:child_process';
import fs from 'node:fs';
const req = JSON.parse(fs.readFileSync(process.env.REQ || 'req-local.json'));
const N = +(process.env.N || 12), C = +(process.env.C || 12), B = +(process.env.BROWSERS || 1);
const base = ['--headless', '--no-sandbox', '--disable-gpu', '--no-zygote', '--hide-scrollbars', '--mute-audio', '--font-render-hinting=none',
  '--disable-extensions', '--disable-background-networking', '--disable-background-timer-throttling', '--disable-backgrounding-occluded-windows',
  '--disable-renderer-backgrounding', '--disable-breakpad', '--disable-component-update', '--disable-default-apps', '--disable-sync',
  '--no-first-run', '--disable-dev-shm-usage', '--remote-debugging-pipe', '--user-data-dir=/tmp/cdp-udd-' + process.pid + '-',
  '--disable-features=site-per-process,Translate,MediaRouter,OptimizationHints,DialMediaRouteProvider,WebUIOmniboxPopup,WebUIOmniboxAimPopup',
  ].concat(process.env.PROXY ? ['--proxy-server=' + process.env.PROXY] : []);
function launch(i) {
  const args = base.map(a => a.endsWith('-') && a.startsWith('--user-data') ? a + i : a).concat((process.env.FLAGS || '').split(' ').filter(Boolean));
  const p = spawn(process.env.CHROME || '/opt/chrome-headless-shell-linux64/chrome-headless-shell', args, { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
  let id = 0, buf = Buffer.alloc(0); const pending = new Map(), listeners = new Set();
  p.stdio[4].on('data', d => {
    buf = Buffer.concat([buf, d]); let z;
    while ((z = buf.indexOf(0)) >= 0) {
      const m = JSON.parse(buf.subarray(0, z).toString()); buf = buf.subarray(z + 1);
      if (m.id && pending.has(m.id)) { const [res, rej] = pending.get(m.id); pending.delete(m.id); m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result); }
      else for (const l of listeners) l(m);
    }
  });
  const send = (method, params = {}, sessionId) => new Promise((res, rej) => { const i = ++id; pending.set(i, [res, rej]); p.stdio[3].write(JSON.stringify({ id: i, method, params, sessionId }) + '\0'); });
  const once = (pred) => new Promise(r => { const l = m => { if (pred(m)) { listeners.delete(l); r(m); } }; listeners.add(l); });
  const on = l => listeners.add(l);
  return { p, send, once, on };
}
const cache = new Map();
const CACHE = process.env.CACHE === '1';
async function fetchCached(rq) {
  const key = rq.url;
  if (CACHE && rq.method === 'GET' && /\.(jpg|jpeg|png|gif|webp|svg|css|woff2?)(\?|$)/i.test(rq.url)) {
    if (!cache.has(key)) cache.set(key, doFetch(rq));
    return cache.get(key);
  }
  return doFetch(rq);
}
async function doFetch(rq) {
  const res = await fetch(rq.url, { method: rq.method, headers: Object.fromEntries(Object.entries(rq.headers).filter(([k]) => !/^(host|connection|accept-encoding)$/i.test(k))) });
  const buf = Buffer.from(await res.arrayBuffer());
  const headers = []; res.headers.forEach((v, k) => { if (!/^(content-encoding|content-length|transfer-encoding)$/i.test(k)) headers.push({ name: k, value: v }); });
  return { status: res.status, headers, body: buf.toString('base64') };
}
const browsers = Array.from({ length: B }, (_, i) => launch(i));
const shared = process.env.SHARED === '1';
async function job(b, k) {
  const t = performance.now();
  let ctx;
  if (!shared) ctx = (await b.send('Target.createBrowserContext', { disposeOnDetach: true })).browserContextId;
  const { targetId } = await b.send('Target.createTarget', { url: 'about:blank', browserContextId: ctx });
  const { sessionId: s } = await b.send('Target.attachToTarget', { targetId, flatten: true });
  await Promise.all([
    b.send('Page.enable', {}, s),
    b.send('Network.enable', {}, s),
    b.send('Network.setBlockedURLs', { urls: req.blockUrls || [] }, s),
    b.send('Emulation.setScriptExecutionDisabled', { value: true }, s),
    b.send('Emulation.setEmulatedMedia', { media: 'print' }, s),
    b.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 1024, deviceScaleFactor: 1, mobile: false }, s),
  ]);
  if (process.env.INTERCEPT === '1') {
    b.on(m => {
      if (m.sessionId !== s || m.method !== 'Fetch.requestPaused') return;
      const p = m.params;
      fetchCached(p.request).then(r => b.send('Fetch.fulfillRequest', { requestId: p.requestId, responseCode: r.status,
        responseHeaders: r.headers, body: r.body }, s)).catch(e => b.send('Fetch.failRequest', { requestId: p.requestId, errorReason: 'Failed' }, s).catch(() => {}));
    });
    await b.send('Fetch.enable', { patterns: [{ urlPattern: '*', requestStage: 'Request' }] }, s);
  }
  const loaded = b.once(m => m.sessionId === s && m.method === 'Page.loadEventFired');
  await b.send('Page.navigate', { url: req.url }, s);
  await loaded;
  const tl = performance.now();
  const r = await b.send('Page.printToPDF', {
    paperWidth: 8.27, paperHeight: 11.7, marginTop: 20 / 25.4, marginBottom: 0.4, marginLeft: 10 / 25.4, marginRight: 10 / 25.4,
    printBackground: true, displayHeaderFooter: true, headerTemplate: req.headerHtml, footerTemplate: req.footerHtml,
    transferMode: 'ReturnAsStream', generateTaggedPDF: false, generateDocumentOutline: false }, s);
  const chunks = [];
  for (;;) { const c = await b.send('IO.read', { handle: r.stream, size: 1 << 20 }, s); chunks.push(Buffer.from(c.data, c.base64Encoded ? 'base64' : 'utf8')); if (c.eof) break; }
  await b.send('IO.close', { handle: r.stream }, s);
  const pdf = Buffer.concat(chunks);
  if (k === 0 && process.env.OUT) fs.writeFileSync(process.env.OUT, pdf);
  if (shared) await b.send('Target.closeTarget', { targetId }); else await b.send('Target.disposeBrowserContext', { browserContextId: ctx });
  return [performance.now() - t, tl - t, pdf.length];
}
await new Promise(r => setTimeout(r, 1500));
await job(browsers[0], -1); // warm
let next = 0; const lat = []; const t0 = performance.now();
let rr = 0;
await Promise.all(Array.from({ length: C }, async () => { while (next < N) { const k = next++; lat.push(await job(browsers[(rr++) % B], k)); } }));
const wall = (performance.now() - t0) / 1000; lat.sort((a, b) => a[0] - b[0]);
console.log(JSON.stringify({ wall: +wall.toFixed(2), pdf_per_s: +(N / wall).toFixed(2), p50: +(lat[lat.length >> 1][0] / 1000).toFixed(2), load_p50: +(lat[lat.length >> 1][1] / 1000).toFixed(2), size_kb: lat[0][2] >> 10 }));
for (const b of browsers) b.p.kill();
process.exit(0);
