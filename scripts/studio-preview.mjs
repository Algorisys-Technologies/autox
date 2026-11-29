// Studio UI preview with a fake API, for looking at the UI where `rpa studio` can't run (Linux, macOS).
// Flows come from the samples folder (read-only: saving is not supported). Windows, inspect, pick and run
// return canned data. Debug runs pause at breakpoints among the top-level steps. Usage: node scripts/studio-preview.mjs <studio dist dir> <samples dir> [port]
// Open http://127.0.0.1:<port>/?token=test
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
const dist = path.resolve(process.argv[2]), samples = process.argv[3], port = Number(process.argv[4] ?? 5199);
const TOKEN = 'test';
const flows = Object.fromEntries(fs.readdirSync(samples).filter(f => f.endsWith('.flow.json')).map(f => [f, fs.readFileSync(path.join(samples, f), 'utf8')]));
const json = (res, code, obj) => { res.writeHead(code, { 'content-type': 'application/json' }); res.end(JSON.stringify(obj)); };
const tree = { role: 'window', name: 'RPA Fixture - Win32 (x86)', className: 'RpaFixtureForm', bounds: { x: 0, y: 0, width: 540, height: 290 }, hwnd: '0x1A2B', extra: {}, children: [
  { role: 'edit', name: '', className: 'Edit', bounds: { x: 110, y: 16, width: 200, height: 22 }, hwnd: '0x1A2C', extra: { ctrlId: '101' }, children: [] },
  { role: 'button', name: 'Clear', className: 'Button', bounds: { x: 330, y: 16, width: 90, height: 26 }, hwnd: '0x1A2E', extra: { ctrlId: '103', defaultAction: 'Press' }, children: [] } ] };

// ---- debug preview
let run = null;
function readBody(req, cb) { let b = ''; req.on('data', d => b += d); req.on('end', () => cb(b)); }
function emit(kind, data) {
  const e = `event: ${kind}\ndata: ${JSON.stringify(data)}\n\n`;
  run.events.push(e);
  for (const l of run.listeners) l.write(e);
}
function pauseAt(i, reason, send = true) {
  const s = run.steps[i] ?? {};
  const p = { position: { id: String(i + 1), path: String(i), type: s.type ?? '?', label: s.label, depth: 0 }, variables: { ...run.vars, step: String(i) }, reason };
  if (send) emit('paused', p);
  return p;
}
function finish(success, error) {
  emit('done', { id: run.id, flow: 'preview', file: '', started: new Date().toISOString(), done: true, success, error, elapsedMs: 1200, variables: run.vars });
  for (const l of run.listeners) l.end();
  run.listeners = [];
}
function advance(command) {
  if (run.at >= 0) emit('resumed', command);
  if (command === 'pause') { pauseAt(Math.max(run.at, 0), 'paused'); return; }
  for (let i = run.at + 1; i < run.steps.length; i++) {
    const stepping = command === 'stepInto' || command === 'stepOver';
    if (i > 0) emit('step', { id: String(i), type: run.steps[i - 1]?.type ?? '?', status: 'ok', elapsed: '00:00:00.1', path: String(i - 1) });
    if (stepping || run.bps.has(String(i))) { run.at = i; pauseAt(i, stepping ? 'step' : 'breakpoint'); return; }
  }
  run.at = run.steps.length;
  finish(true);
}

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname.startsWith('/api')) {
    if (req.headers['x-rpa-token'] !== TOKEN) return json(res, 401, {});
    const p = url.pathname.slice(4);
    if (p === '/info') return json(res, 200, { version: '0.0.1', workspace: 'C:\\rpa\\samples', drivers: ['uia', 'uia2', 'msaa', 'win32', 'gdihook'] });
    if (p === '/flows') return json(res, 200, Object.entries(flows).map(([f, t]) => { try { const j = JSON.parse(t); return { file: f, name: j.name, steps: j.steps.length }; } catch (e) { return { file: f, steps: 0, error: String(e) }; } }));
    if (p.startsWith('/flows/')) { const f = decodeURIComponent(p.slice(7)); res.writeHead(200, { 'content-type': 'application/json' }); return res.end(flows[f]); }
    if (p === '/validate') { let b = ''; req.on('data', d => b += d); return req.on('end', () => { try { const j = JSON.parse(b); json(res, 200, { name: j.name, steps: j.steps.length }); } catch (e) { json(res, 200, { steps: 0, error: String(e.message) }); } }); }
    if (p === '/windows') return json(res, 200, [{ hwnd: '0x1A2B', title: 'RPA Fixture - Win32 (x86)', class: 'RpaFixtureForm', pid: 4242, process: 'fixture-win32-x86.exe', arch: 'x86' }]);
    if (p === '/inspect') return json(res, 200, { driver: 'msaa', fit: [{ driver: 'uia', fit: 'full' }, { driver: 'msaa', fit: 'full' }], tree });
    if (p === '/runs' && req.method === 'POST') return readBody(req, b => {
      const r = JSON.parse(b || '{}');
      if (!r.debug) { run = null; return json(res, 200, { id: 'r1' }); }
      // Debug preview: pause at breakpoints among the flow's top-level steps (canned variables).
      let steps = [];
      try { steps = JSON.parse(flows[r.file]).steps ?? []; } catch { /* invalid flow */ }
      run = { id: 'd1', steps, at: -1, bps: new Set(r.breakpoints ?? []), stopAtStart: !!r.stopAtStart, events: [], listeners: [], vars: { first: 'Ada', row: '{"Name":"Ada","Amount":120}' } };
      return json(res, 200, { id: 'd1' });
    });
    if (p === '/runs/r1/events') {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      const ev = (k, d) => res.write(`event: ${k}\ndata: ${JSON.stringify(d)}\n\n`);
      ev('log', '[1] launch ok (120 ms)'); ev('step', { id: '1', type: 'launch', status: 'ok', elapsed: '00:00:00.12' });
      ev('step', { id: '2', type: 'click', label: 'Painted Save', status: 'failed', elapsed: '00:00:10', error: 'Element not found within 10s. Window: title=RPA Fixture* (1 matching window); tried drivers: gdihook. Driver errors: gdihook: injection blocked', screenshot: 'step-2-failed.png' });
      ev('done', { id: 'r1', flow: 'gdihook-fixture', done: true, success: false, error: '[2] click failed', elapsedMs: 10230, variables: { first: 'Ada', arch: 'x86' } });
      return res.end();
    }
    if (run && p === '/runs/d1/events') {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      run.listeners.push(res);
      for (const e of run.events) res.write(e);
      if (run.at === -1) advance(run.stopAtStart ? 'stepInto' : 'continue');
      return;
    }
    if (run && p === '/runs/d1/debug') return readBody(req, b => { advance(JSON.parse(b).command); json(res, 200, {}); });
    if (run && p === '/runs/d1/breakpoints') return readBody(req, b => { run.bps = new Set(JSON.parse(b).paths); json(res, 200, {}); });
    if (run && p === '/runs/d1/cancel') { finish(false, 'Cancelled.'); return json(res, 200, {}); }
    if (run && p === '/runs/d1/evaluate') return readBody(req, b => {
      const e = JSON.parse(b).expression.replace(/^\$\{|\}$/g, '');
      return e in run.vars ? json(res, 200, { value: run.vars[e] }) : json(res, 400, { error: `Undefined variable '${e}'.` });
    });
    if (run && p === '/runs/d1/variables') return readBody(req, b => { const v = JSON.parse(b); run.vars[v.name] = v.value; json(res, 200, pauseAt(run.at, 'step', false)); });
    return json(res, 404, { error: 'not mocked' });
  }
  const f = path.join(dist, url.pathname === '/' ? 'index.html' : url.pathname);
  if (!f.startsWith(dist + path.sep) || !fs.existsSync(f) || !fs.statSync(f).isFile()) { res.writeHead(404); return res.end(); }
  res.writeHead(200, { 'content-type': f.endsWith('.js') ? 'text/javascript' : f.endsWith('.css') ? 'text/css' : f.endsWith('.svg') ? 'image/svg+xml' : 'text/html' });
  fs.createReadStream(f).pipe(res);
}).listen(port, '127.0.0.1', () => console.log(`Studio preview (fake data): http://127.0.0.1:${port}/?token=${TOKEN}`));
