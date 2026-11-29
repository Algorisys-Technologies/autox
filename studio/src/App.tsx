import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  api, type DebugCommand, type DebugPause, type FlowSummary, type Info, type InspectResult, type PickResult, type RunSummary, type StepRecord,
  type TreeNode, type Validation, type WindowInfo,
} from './api';
import { JsonEditor, type JsonEditorHandle } from './JsonEditor';
import { StepsEditor } from './StepsEditor';

const NEW_FLOW = (name: string) => `{
  "$schema": "../schema/flow.schema.json",
  "name": "${name}",
  "variables": {},
  "steps": [
    { "type": "log", "message": "Hello from ${name}" }
  ]
}
`;

type Tab = 'run' | 'record' | 'pick' | 'inspect';

/** Breakpoints are kept per flow file in this browser only. */
const bpKey = (file: string) => `rpa-breakpoints:${file}`;
function loadBreakpoints(file: string): Set<string> {
  try { return new Set(JSON.parse(localStorage.getItem(bpKey(file)) ?? '[]') as string[]); } catch { return new Set(); }
}
function storeBreakpoints(file: string, bps: Set<string>) {
  try { localStorage.setItem(bpKey(file), JSON.stringify([...bps])); } catch { /* storage may be blocked */ }
}

export function App() {
  const [info, setInfo] = useState<Info>();
  const [flows, setFlows] = useState<FlowSummary[]>([]);
  const [file, setFile] = useState<string>();
  const [text, setText] = useState('');
  const [saved, setSaved] = useState('');
  const [check, setCheck] = useState<Validation>();
  const [error, setError] = useState<string>();
  const [tab, setTab] = useState<Tab>('run');
  const [view, setView] = useState<'steps' | 'json'>('steps');
  const editor = useRef<JsonEditorHandle | null>(null);
  const dirty = text !== saved;
  const [breakpoints, setBreakpoints] = useState<Set<string>>(new Set());
  const [pausedAt, setPausedAt] = useState<string>();

  useEffect(() => { setBreakpoints(file ? loadBreakpoints(file) : new Set()); }, [file]);
  const toggleBreakpoint = useCallback((path: string) => {
    if (!file) return;
    setBreakpoints(prev => {
      const next = new Set(prev);
      if (!next.delete(path)) next.add(path);
      storeBreakpoints(file, next);
      return next;
    });
  }, [file]);
  const onPaused = useCallback((path?: string) => {
    setPausedAt(path);
    if (path) { setView('steps'); setTab('run'); }
  }, []);

  const refreshFlows = useCallback(() => api.flows().then(setFlows).catch(e => setError(String(e.message ?? e))), []);

  useEffect(() => {
    api.info().then(setInfo).catch(e => setError(String(e.message ?? e)));
    refreshFlows();
  }, [refreshFlows]);

  // Validate on the server shortly after typing stops: it knows every step type and field.
  useEffect(() => {
    if (!file) return;
    const t = setTimeout(() => api.validate(text).then(setCheck).catch(() => {}), 400);
    return () => clearTimeout(t);
  }, [text, file]);

  const open = async (f: string) => {
    if (dirty && !confirm(`Discard unsaved changes to ${file}?`)) return;
    try {
      const t = await api.readFlow(f);
      setFile(f); setText(t); setSaved(t); setError(undefined);
    } catch (e) { setError(String((e as Error).message)); }
  };

  const save = useCallback(async () => {
    if (!file) return;
    try {
      const v = await api.saveFlow(file, text);
      setSaved(text); setCheck(v); setError(undefined);
      refreshFlows();
    } catch (e) { setError(String((e as Error).message)); }
  }, [file, text, refreshFlows]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key === 's') { e.preventDefault(); save(); }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [save]);

  const create = async () => {
    const name = prompt('New flow name (letters, digits, dashes):')?.trim();
    if (!name) return;
    if (!/^[\w-]+$/.test(name)) { setError('Use letters, digits, dashes and underscores only.'); return; }
    const f = `${name}.flow.json`;
    try {
      await api.saveFlow(f, NEW_FLOW(name));
      await refreshFlows();
      await open(f);
    } catch (e) { setError(String((e as Error).message)); }
  };

  return (
    <div className="app">
      <header>
        <strong>rpa studio</strong>
        <span className="muted" title={info?.workspace}>{info?.workspace}</span>
        <span className="spacer" />
        <span className="muted">drivers: {info?.drivers.join(', ')}</span>
      </header>

      <aside className="flows">
        <div className="row">
          <h2>Flows</h2>
          <button onClick={create}>New</button>
        </div>
        <ul>
          {flows.map(f => (
            <li key={f.file} className={f.file === file ? 'active' : ''} onClick={() => open(f.file)} title={f.error ?? f.file}>
              <span>{f.name ?? f.file}</span>
              <small className={f.error ? 'bad' : 'muted'}>{f.error ? 'invalid' : `${f.steps} steps`}</small>
            </li>
          ))}
          {flows.length === 0 && <li className="muted">No *.flow.json files in the workspace.</li>}
        </ul>
      </aside>

      <main className="center">
        <div className="row toolbar">
          <span className="file">{file ?? 'Open a flow'}{dirty ? ' •' : ''}</span>
          {file && (
            <span className="seg">
              <button className={view === 'steps' ? 'active' : ''} onClick={() => setView('steps')}>Steps</button>
              <button className={view === 'json' ? 'active' : ''} onClick={() => setView('json')}>JSON</button>
            </span>
          )}
          <span className="spacer" />
          {check?.error ? <span className="bad" title={check.error}>✗ {check.error.slice(0, 80)}</span>
            : file && <span className="good">✓ {check?.steps ?? 0} steps</span>}
          <button onClick={save} disabled={!file || !dirty}>Save</button>
        </div>
        {error && <div className="banner bad">{error}</div>}
        {!file && <div className="empty muted">Pick a flow on the left, or create one.</div>}
        {file && view === 'steps' && <StepsEditor text={text} onChange={setText}
          breakpoints={breakpoints} onToggleBreakpoint={toggleBreakpoint} current={pausedAt} />}
        {file && view === 'json' && <JsonEditor value={text} onChange={setText} serverError={check?.error} handleRef={editor} />}
      </main>

      <section className="side">
        <nav className="tabs">
          {(['run', 'record', 'pick', 'inspect'] as Tab[]).map(t => (
            <button key={t} className={tab === t ? 'active' : ''} onClick={() => setTab(t)}>{t}</button>
          ))}
        </nav>
        {/* Kept mounted while hidden so a debug session survives switching tabs. */}
        <div hidden={tab !== 'run'}>
          <RunPanel file={file} dirty={dirty} save={save} breakpoints={breakpoints} onPaused={onPaused} />
        </div>
        {tab === 'record' && <RecordPanel insert={s => { setView('json'); setTimeout(() => editor.current?.insert(s), 0); }} canInsert={!!file}
          saveAs={async (name, steps) => {
            const f = `${name}.flow.json`;
            const text = JSON.stringify({ $schema: '../schema/flow.schema.json', name, variables: {}, steps }, null, 2) + '\n';
            try { await api.saveFlow(f, text); await refreshFlows(); await open(f); } catch (e) { setError(String((e as Error).message)); }
          }} />}
        {tab === 'pick' && <PickPanel insert={s => { setView('json'); setTimeout(() => editor.current?.insert(s), 0); }} canInsert={!!file} />}
        {tab === 'inspect' && <InspectPanel drivers={info?.drivers ?? []} insert={s => { setView('json'); setTimeout(() => editor.current?.insert(s), 0); }} canInsert={!!file} />}
      </section>
    </div>
  );
}

// ------------------------------------------------------------------ run

function RunPanel({ file, dirty, save, breakpoints, onPaused }: {
  file?: string; dirty: boolean; save(): Promise<void>; breakpoints: Set<string>; onPaused(path?: string): void;
}) {
  const [runId, setRunId] = useState<string>();
  const [debugging, setDebugging] = useState(false);
  const [pause, setPause] = useState<DebugPause>();
  const [watch, setWatch] = useState('');
  const [watchResult, setWatchResult] = useState<{ value?: string; error?: string }>();
  const [editing, setEditing] = useState<{ name: string; value: string }>();
  const [steps, setSteps] = useState<StepRecord[]>([]);
  const [log, setLog] = useState<string[]>([]);
  const [summary, setSummary] = useState<RunSummary>();
  const [vars, setVars] = useState('');
  const [err, setErr] = useState<string>();
  const [shot, setShot] = useState<string>();
  const abort = useRef<AbortController>(null);

  useEffect(() => () => abort.current?.abort(), []);

  const start = async (debug = false, stopAtStart = false) => {
    if (!file) return;
    if (dirty) await save();
    setSteps([]); setLog([]); setSummary(undefined); setErr(undefined); setShot(undefined);
    setDebugging(debug); setPause(undefined); setWatchResult(undefined); onPaused(undefined);
    const parsed: Record<string, string> = {};
    for (const line of vars.split('\n')) {
      const i = line.indexOf('=');
      if (i > 0) parsed[line.slice(0, i).trim()] = line.slice(i + 1);
    }
    try {
      const { id } = await api.startRun(file, parsed, debug ? { breakpoints: [...breakpoints], stopAtStart } : undefined);
      setRunId(id);
      abort.current?.abort();
      const ctl = new AbortController();
      abort.current = ctl;
      api.events(id, (kind, data) => {
        if (kind === 'log') setLog(l => [...l, data as string]);
        else if (kind === 'step') setSteps(s => [...s, data as StepRecord]);
        else if (kind === 'paused') { const p = data as DebugPause; setPause(p); onPaused(p.position.path); }
        else if (kind === 'resumed') { setPause(undefined); setEditing(undefined); onPaused(undefined); }
        else if (kind === 'done') { setSummary(data as RunSummary); setPause(undefined); onPaused(undefined); }
      }, ctl.signal).catch(e => { if (!ctl.signal.aborted) setErr(String(e.message ?? e)); });
    } catch (e) { setErr(String((e as Error).message)); }
  };

  const running = !!runId && !summary;

  // Breakpoints changed while debugging: send them to the running session.
  useEffect(() => {
    if (running && debugging && runId) api.setBreakpoints(runId, [...breakpoints]).catch(() => {});
  }, [breakpoints, running, debugging, runId]);

  const command = useCallback((c: DebugCommand) => {
    if (runId) api.debug(runId, c).catch(e => setErr(String(e.message ?? e)));
  }, [runId]);

  // F5 continue (or start debugging), F10 step over, F11 step into, Shift+F11 step out, Shift+F5 stop.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (!['F5', 'F10', 'F11'].includes(e.key)) return;
      e.preventDefault();
      if (e.key === 'F5' && e.shiftKey) { if (running && runId) api.cancelRun(runId); return; }
      if (!running) { if (e.key === 'F5') start(true); else if (e.key === 'F10' || e.key === 'F11') start(true, true); return; }
      if (!pause) return;
      command(e.key === 'F5' ? 'continue' : e.key === 'F10' ? 'stepOver' : e.shiftKey ? 'stepOut' : 'stepInto');
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  });

  const evaluate = async () => {
    if (!runId || !watch.trim()) return;
    try { setWatchResult({ value: (await api.evaluate(runId, watch)).value }); }
    catch (e) { setWatchResult({ error: String((e as Error).message) }); }
  };

  const saveVariable = async () => {
    if (!runId || !editing) return;
    try { setPause(await api.setVariable(runId, editing.name, editing.value)); setEditing(undefined); }
    catch (e) { setErr(String((e as Error).message)); }
  };

  const showShot = async (name: string) => {
    if (!runId) return;
    try { setShot(await api.imageUrl(runId, name)); } catch (e) { setErr(String((e as Error).message)); }
  };

  return (
    <div className="panel">
      <label className="muted">Variables (name=value per line)</label>
      <textarea rows={3} value={vars} onChange={e => setVars(e.target.value)} placeholder="arch=x86" />
      <div className="row">
        <button className="primary" onClick={() => start()} disabled={!file || running}>{running && !debugging ? 'Running…' : 'Run'}</button>
        <button onClick={() => start(true)} disabled={!file || running}
          title={`Run and pause at breakpoints (F5). F10/F11 start paused at the first step. ${breakpoints.size} breakpoint(s).`}>
          {running && debugging ? 'Debugging…' : 'Debug'}
        </button>
        {running && <button onClick={() => runId && api.cancelRun(runId)} title="Shift+F5">Stop</button>}
        {summary && <span className={summary.success ? 'good' : 'bad'}>
          {summary.success ? '✓ passed' : '✗ failed'} in {((summary.elapsedMs ?? 0) / 1000).toFixed(1)}s
        </span>}
      </div>
      {err && <div className="banner bad">{err}</div>}
      {summary?.error && <div className="banner bad">{summary.error}</div>}

      {running && debugging && (
        <div className="debugbar">
          <span className="where small">
            {pause
              ? <>Paused before step <span className="mono" title={`path ${pause.position.path}`}>{pause.position.id}</span> {pause.position.type}
                  {pause.position.label ? ` "${pause.position.label}"` : ''} <span className="muted">({pause.reason})</span></>
              : <span className="muted">Running… set a breakpoint (●) on a step, or</span>}
          </span>
          {pause ? <>
            <button className="primary" onClick={() => command('continue')} title="F5">▶ Continue</button>
            <button onClick={() => command('stepOver')} title="F10: run this step, including the steps inside it">Step over</button>
            <button onClick={() => command('stepInto')} title="F11: pause at the very next step">Step into</button>
            <button onClick={() => command('stepOut')} title="Shift+F11: run to the end of the current list">Step out</button>
          </> : <button onClick={() => command('pause')}>❚❚ Pause</button>}
        </div>
      )}

      {pause && (
        <>
          <details open>
            <summary>Variables (click a value to change it)</summary>
            <table className="kv"><tbody>
              {Object.entries(pause.variables).map(([k, v]) => (
                <tr key={k}>
                  <td>{k}</td>
                  {editing?.name === k
                    ? <td><input autoFocus value={editing.value} onChange={e => setEditing({ name: k, value: e.target.value })}
                        onKeyDown={e => { if (e.key === 'Enter') saveVariable(); if (e.key === 'Escape') setEditing(undefined); }}
                        onBlur={() => setEditing(undefined)} /></td>
                    : <td className="mono edit" onClick={() => setEditing({ name: k, value: v })}>{v}</td>}
                </tr>
              ))}
            </tbody></table>
          </details>
          <div className="row">
            <input placeholder="watch: row.Name or Total ${total}" value={watch} onChange={e => setWatch(e.target.value)}
              onKeyDown={e => { if (e.key === 'Enter') evaluate(); }} />
            <button onClick={evaluate}>Evaluate</button>
          </div>
          {watchResult && <div className={`small mono ${watchResult.error ? 'bad' : ''}`}>{watchResult.error ?? watchResult.value}</div>}
        </>
      )}

      <ol className="steps">
        {steps.map(s => (
          <li key={s.id} className={s.status === 'ok' ? 'good' : s.status === 'failedHandled' ? 'handled' : 'bad'}
              title={s.status === 'failedHandled' ? 'Failed, handled by try or retry' : undefined}>
            <span className="mono">{s.id}</span> {s.type}{s.label ? ` — ${s.label}` : ''}
            {s.error && <div className="small">{s.error}</div>}
            {s.screenshot && <button className="link" onClick={() => showShot(s.screenshot!)}>screenshot</button>}
          </li>
        ))}
      </ol>
      {shot && <img className="shot" src={shot} alt="Screen at the failing step" onClick={() => setShot(undefined)} />}

      {summary?.variables && Object.keys(summary.variables).length > 0 && (
        <details open>
          <summary>Variables</summary>
          <table className="kv"><tbody>
            {Object.entries(summary.variables).map(([k, v]) => <tr key={k}><td>{k}</td><td className="mono">{v}</td></tr>)}
          </tbody></table>
        </details>
      )}
      <details>
        <summary>Log ({log.length})</summary>
        <pre className="log">{log.join('\n')}</pre>
      </details>
    </div>
  );
}

// ------------------------------------------------------------------ record

function RecordPanel({ insert, canInsert, saveAs }: {
  insert(s: string): void; canInsert: boolean; saveAs(name: string, steps: unknown[]): Promise<void>;
}) {
  const [recording, setRecording] = useState(false);
  const [events, setEvents] = useState(0);
  const [steps, setSteps] = useState<unknown[]>();
  const [err, setErr] = useState<string>();

  // While recording, poll: the Pause key in any app also stops it.
  useEffect(() => {
    if (!recording) return;
    const t = setInterval(async () => {
      try {
        const s = await api.recordStatus();
        setEvents(s.events);
        if (!s.recording) { setRecording(false); setSteps(s.steps ?? []); }
      } catch (e) { setErr(String((e as Error).message)); }
    }, 1000);
    return () => clearInterval(t);
  }, [recording]);

  const start = async () => {
    setErr(undefined); setSteps(undefined); setEvents(0);
    try { await api.recordStart(); setRecording(true); } catch (e) { setErr(String((e as Error).message)); }
  };
  const stop = async () => {
    try { const r = await api.recordStop(); setRecording(false); setSteps(r.steps); } catch (e) { setErr(String((e as Error).message)); }
  };
  const stepsText = steps ? steps.map(s => JSON.stringify(s, null, 2)).join(',\n') : '';

  return (
    <div className="panel">
      <p className="muted">
        Start, then switch to the app and work as usual. Each click is replayed after a short pause while the
        element is captured. Press <b>Pause</b> in any app, or Stop here, to finish.
      </p>
      <div className="row">
        {!recording
          ? <button className="primary" onClick={start}>● Record</button>
          : <button className="primary" onClick={stop}>■ Stop</button>}
        {recording && <span className="bad">recording… {events} events</span>}
      </div>
      {err && <div className="banner bad">{err}</div>}
      {steps && (
        <>
          <p className="muted small">{steps.length} steps recorded.</p>
          <pre className="code">{stepsText || '(nothing recorded)'}</pre>
          <div className="row">
            <button onClick={() => insert(stepsText)} disabled={!canInsert || !steps.length} title="Insert inside a steps array">Insert at cursor</button>
            <button disabled={!steps.length} onClick={() => {
              const name = prompt('Save as new flow named:', `recorded-${new Date().toISOString().slice(0, 16).replace(/[-:T]/g, '')}`)?.trim();
              if (name && /^[\w-]+$/.test(name)) saveAs(name, steps);
            }}>Save as new flow</button>
          </div>
        </>
      )}
    </div>
  );
}

// ------------------------------------------------------------------ pick

function PickPanel({ insert, canInsert }: { insert(s: string): void; canInsert: boolean }) {
  const [delay, setDelay] = useState(3);
  const [gdi, setGdi] = useState(false);
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<PickResult>();
  const [err, setErr] = useState<string>();

  const pick = async () => {
    setBusy(true); setErr(undefined); setResult(undefined);
    try { setResult(await api.pick(delay, gdi)); } catch (e) { setErr(String((e as Error).message)); }
    setBusy(false);
  };
  const json = useMemo(() => result ? JSON.stringify(result.selector, null, 2) : '', [result]);

  return (
    <div className="panel">
      <p className="muted">Click Pick, then hover over the element in the app within {delay} s.</p>
      <div className="row">
        <label>Delay <input type="number" min={0} max={30} value={delay} onChange={e => setDelay(Number(e.target.value))} /> s</label>
        <label title="Also try the GDI hook (injects into the app)"><input type="checkbox" checked={gdi} onChange={e => setGdi(e.target.checked)} /> gdihook</label>
        <button className="primary" onClick={pick} disabled={busy}>{busy ? 'Hover now…' : 'Pick'}</button>
      </div>
      {err && <div className="banner bad">{err}</div>}
      {result && (
        <>
          <ul className="reports">
            {result.reports.map((r, i) => (
              <li key={i} className={r.verified ? 'good' : 'muted'}>
                <span className="mono">{r.driver}</span> {r.role ? `${r.role} "${r.name ?? ''}"` : ''} {r.verified ? '✓' : `— ${r.error}`}
              </li>
            ))}
          </ul>
          <pre className="code">{json}</pre>
          <div className="row">
            <button onClick={() => insert(json)} disabled={!canInsert}>Insert at cursor</button>
            <button onClick={() => navigator.clipboard?.writeText(json)}>Copy</button>
          </div>
        </>
      )}
    </div>
  );
}

// ------------------------------------------------------------------ inspect

function InspectPanel({ drivers, insert, canInsert }: { drivers: string[]; insert(s: string): void; canInsert: boolean }) {
  const [windows, setWindows] = useState<WindowInfo[]>([]);
  const [hwnd, setHwnd] = useState('');
  const [driver, setDriver] = useState('');
  const [result, setResult] = useState<InspectResult>();
  const [node, setNode] = useState<TreeNode>();
  const [err, setErr] = useState<string>();

  const refresh = () => api.windows().then(setWindows).catch(e => setErr(String(e.message ?? e)));
  useEffect(() => { refresh(); }, []);

  const inspect = async () => {
    if (!hwnd) return;
    setErr(undefined); setNode(undefined);
    try { setResult(await api.inspect(hwnd, driver || undefined)); } catch (e) { setErr(String((e as Error).message)); }
  };

  const stepFor = (n: TreeNode) => {
    const match: Record<string, string> = {};
    if (n.automationId) match.id = n.automationId;
    else {
      if (n.role) match.role = n.role;
      if (n.name) match.name = n.name;
      else if (n.extra?.ctrlId && n.extra.ctrlId !== '0') { match.class = n.className ?? ''; match.ctrlId = n.extra.ctrlId; }
    }
    return JSON.stringify({ scope: 'descendants', match }, null, 2);
  };

  return (
    <div className="panel">
      <div className="row">
        <select value={hwnd} onChange={e => setHwnd(e.target.value)}>
          <option value="">Window…</option>
          {windows.map(w => <option key={w.hwnd} value={w.hwnd}>{w.title} — {w.process} ({w.arch})</option>)}
        </select>
        <button onClick={refresh} title="Refresh window list">↻</button>
      </div>
      <div className="row">
        <select value={driver} onChange={e => setDriver(e.target.value)}>
          <option value="">best driver</option>
          {drivers.map(d => <option key={d} value={d}>{d}</option>)}
        </select>
        <button className="primary" onClick={inspect} disabled={!hwnd}>Inspect</button>
      </div>
      {err && <div className="banner bad">{err}</div>}
      {result && (
        <>
          <p className="muted small">driver <b>{result.driver}</b> · fit {result.fit.map(f => `${f.driver}=${f.fit}`).join(', ')}</p>
          <div className="tree"><Node n={result.tree} depth={0} selected={node} onSelect={setNode} /></div>
        </>
      )}
      {node && (
        <>
          <table className="kv"><tbody>
            {Object.entries({ role: node.role, name: node.name, id: node.automationId, class: node.className, text: node.text,
              bounds: `${node.bounds.x},${node.bounds.y} ${node.bounds.width}x${node.bounds.height}`, hwnd: node.hwnd, ...node.extra })
              .filter(([, v]) => v).map(([k, v]) => <tr key={k}><td>{k}</td><td className="mono">{String(v)}</td></tr>)}
          </tbody></table>
          <div className="row">
            <button onClick={() => insert(stepFor(node))} disabled={!canInsert}>Insert step</button>
          </div>
        </>
      )}
    </div>
  );
}

function Node({ n, depth, selected, onSelect }: { n: TreeNode; depth: number; selected?: TreeNode; onSelect(n: TreeNode): void }) {
  const [open, setOpen] = useState(depth < 2);
  const has = n.children.length > 0;
  return (
    <div>
      <div className={`node ${selected === n ? 'active' : ''}`} style={{ paddingLeft: depth * 12 }} onClick={() => onSelect(n)}>
        <span className="twisty" onClick={e => { e.stopPropagation(); setOpen(!open); }}>{has ? (open ? '▾' : '▸') : '·'}</span>
        <span className="role">{n.role}</span> {n.name && <span>"{n.name}"</span>}
        {n.automationId && <span className="muted"> #{n.automationId}</span>}
      </div>
      {open && n.children.map((c, i) => <Node key={i} n={c} depth={depth + 1} selected={selected} onSelect={onSelect} />)}
    </div>
  );
}
