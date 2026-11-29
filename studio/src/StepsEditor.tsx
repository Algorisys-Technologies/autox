import { useEffect, useMemo, useRef, useState } from 'react';

type Json = null | boolean | number | string | Json[] | { [k: string]: Json };
type Step = { type: string; [k: string]: Json };
type Path = (number | string)[];   // e.g. [2, 'then', 0] = first step in the then-branch of step 3

const WIN = { title: 'App title*' };
const SEL = { window: WIN, paths: [{ driver: 'uia', steps: [{ scope: 'descendants', match: { name: 'Save' } }] }] };

/** Templates for "Add step". Fields mirror the flow schema. */
const TEMPLATES: Record<string, Step> = {
  launch: { type: 'launch', path: 'C:\\Apps\\app.exe' },
  wait: { type: 'wait', for: SEL, timeout: '00:00:10' },
  click: { type: 'click', target: SEL },
  typeText: { type: 'typeText', text: '${value}', target: SEL },
  'typeText (focused field)': { type: 'typeText', text: '${value}', window: WIN },
  'click (point in window)': { type: 'click', window: WIN, at: '100,50' },
  getText: { type: 'getText', into: 'result', target: SEL },
  press: { type: 'press', keys: 'Enter', window: WIN },
  if: { type: 'if', condition: '${x} == 1', then: [], else: [] },
  loop: { type: 'loop', over: 'rows', as: 'row', body: [] },
  try: { type: 'try', try: [], catch: [{ type: 'log', message: 'Failed at ${error.step}: ${error.message}' }], finally: [] },
  retry: { type: 'retry', times: 3, delay: '00:00:02', body: [] },
  fail: { type: 'fail', message: 'Stopping: ${reason}' },
  set: { type: 'set', name: 'x', value: '1' },
  log: { type: 'log', message: 'Hello ${x}' },
  assert: { type: 'assert', condition: '${x} == 1', message: 'x should be 1' },
  close: { type: 'close', window: WIN },
  readTable: { type: 'readTable', file: 'data.xlsx', into: 'rows' },
  writeTable: { type: 'writeTable', file: 'out.xlsx', from: 'rows' },
  appendRow: { type: 'appendRow', file: 'results.csv', values: { Name: '${row.Name}', Status: 'done' } },
  findImage: { type: 'findImage', window: WIN, image: 'images/button.png', click: true },
  browserOpen: { type: 'browserOpen', browser: 'edge', url: 'https://example.com' },
  browserGoto: { type: 'browserGoto', url: 'https://example.com' },
  browserClick: { type: 'browserClick', css: '#submit' },
  browserType: { type: 'browserType', css: '#name', text: '${value}' },
  browserGetText: { type: 'browserGetText', css: '#status', into: 'status' },
  browserWait: { type: 'browserWait', css: '#status', state: 'visible' },
  browserEval: { type: 'browserEval', script: 'document.title', into: 'title' },
  browserClose: { type: 'browserClose' },
  sapConnect: { type: 'sapConnect', connection: 'PRD - Production', client: '100', user: '${sapUser}', password: '${secrets.sapPassword}', language: 'EN' },
  sapTransaction: { type: 'sapTransaction', code: 'VA01' },
  sapSet: { type: 'sapSet', id: 'wnd[0]/usr/ctxtVBAK-AUART', value: 'OR' },
  sapPress: { type: 'sapPress', id: 'wnd[0]/tbar[1]/btn[8]' },
  sapSendKey: { type: 'sapSendKey', keys: 'Enter' },
  sapGetText: { type: 'sapGetText', id: 'wnd[0]/usr/txtNETWR', into: 'net' },
  sapWait: { type: 'sapWait', id: 'wnd[1]', timeout: '00:00:05', required: false, into: 'popup' },
  sapStatus: { type: 'sapStatus', into: 'status', failOnError: true },
  sapReadGrid: { type: 'sapReadGrid', id: 'wnd[0]/usr/cntlGRID1/shellcont/shell', into: 'rows' },
  sapCall: { type: 'sapCall', id: 'wnd[0]/usr/cntlGRID1/shellcont/shell', method: 'doubleClickCurrentCell', args: [] },
};

/** Child step lists of container steps, in display order. */
const BRANCHES: Record<string, string[]> = { if: ['then', 'else'], loop: ['body'], try: ['try', 'catch', 'finally'], retry: ['body'] };

interface Props {
  text: string;
  onChange(text: string): void;
  /** Step paths with a breakpoint ("2", "2.then.0"): the same paths the runner reports. */
  breakpoints?: Set<string>;
  onToggleBreakpoint?(path: string): void;
  /** Path of the step the debugger is paused before. */
  current?: string;
}

/** Debugger state shared by every step card. */
interface Debug {
  breakpoints?: Set<string>;
  onToggleBreakpoint?(path: string): void;
  current?: string;
}

/** Visual editor over the flow's JSON text: changes are written back as formatted JSON. */
export function StepsEditor({ text, onChange, breakpoints, onToggleBreakpoint, current }: Props) {
  const parsed = useMemo(() => {
    try {
      const doc = JSON.parse(text);
      if (!doc || typeof doc !== 'object' || !Array.isArray(doc.steps)) return { error: 'The flow has no "steps" array.' };
      return { doc };
    } catch (e) { return { error: `The JSON does not parse: ${(e as Error).message}` }; }
  }, [text]);
  const [selected, setSelected] = useState<string>();

  if ('error' in parsed) return <div className="banner bad">{parsed.error} Fix it in the JSON view.</div>;
  const doc = parsed.doc as { steps: Step[]; [k: string]: Json };

  const commit = (mutate: (d: typeof doc) => void) => {
    const copy = structuredClone(doc);
    mutate(copy);
    onChange(JSON.stringify(copy, null, 2) + '\n');
  };

  const listAt = (d: typeof doc, path: Path): Step[] => {
    let list: Json = d.steps;
    for (let i = 0; i < path.length; i += 2) {
      const owner: Step = (list as Step[])[path[i] as number];
      const key = path[i + 1] as string;
      if (!Array.isArray(owner[key])) owner[key] = [];   // e.g. adding the first step to a missing catch list
      list = owner[key];
    }
    return list as Step[];
  };

  const ops = {
    add(listPath: Path, type: string) {
      commit(d => listAt(d, listPath).push(structuredClone(TEMPLATES[type])));
      setSelected(undefined);
    },
    move(listPath: Path, index: number, delta: number) {
      commit(d => {
        const l = listAt(d, listPath);
        const j = index + delta;
        if (j < 0 || j >= l.length) return;
        [l[index], l[j]] = [l[j], l[index]];
      });
    },
    remove(listPath: Path, index: number) {
      if (!confirm('Delete this step?')) return;
      commit(d => { listAt(d, listPath).splice(index, 1); });
      setSelected(undefined);
    },
    duplicate(listPath: Path, index: number) {
      commit(d => { const l = listAt(d, listPath); l.splice(index + 1, 0, structuredClone(l[index])); });
    },
    update(listPath: Path, index: number, step: Step) {
      commit(d => { listAt(d, listPath)[index] = step; });
    },
  };

  return (
    <div className="steps-editor">
      <StepList steps={doc.steps} path={[]} selected={selected} onSelect={setSelected} ops={ops}
        debug={{ breakpoints, onToggleBreakpoint, current }} />
    </div>
  );
}

type Ops = {
  add(listPath: Path, type: string): void;
  move(listPath: Path, index: number, delta: number): void;
  remove(listPath: Path, index: number): void;
  duplicate(listPath: Path, index: number): void;
  update(listPath: Path, index: number, step: Step): void;
};

function StepList({ steps, path, selected, onSelect, ops, debug }: {
  steps: Step[]; path: Path; selected?: string; onSelect(id?: string): void; ops: Ops; debug: Debug;
}) {
  const [adding, setAdding] = useState('');
  const currentRef = useRef<HTMLLIElement>(null);
  useEffect(() => { currentRef.current?.scrollIntoView({ block: 'nearest' }); }, [debug.current]);
  return (
    <ol className="step-list">
      {steps.map((s, i) => {
        const id = [...path, i].join('.');
        const branches = BRANCHES[s.type] ?? [];
        return (
          <li key={id} ref={debug.current === id ? currentRef : undefined}
              className={`step-card ${selected === id ? 'active' : ''} ${debug.current === id ? 'paused' : ''}`}>
            <div className="step-head" onClick={() => onSelect(selected === id ? undefined : id)}>
              {debug.onToggleBreakpoint && (
                <button className={`bp ${debug.breakpoints?.has(id) ? 'on' : ''}`} title="Breakpoint: pause before this step when debugging"
                  onClick={e => { e.stopPropagation(); debug.onToggleBreakpoint!(id); }}>●</button>
              )}
              {debug.current === id && <span className="here" title="Paused here">▶</span>}
              <span className="step-no">{i + 1}</span>
              <span className="step-type">{s.type}</span>
              <span className="step-summary">{typeof s.label === 'string' && s.label ? s.label : summary(s)}</span>
              <span className="spacer" />
              <span className="step-actions" onClick={e => e.stopPropagation()}>
                <button title="Move up" onClick={() => ops.move(path, i, -1)} disabled={i === 0}>↑</button>
                <button title="Move down" onClick={() => ops.move(path, i, 1)} disabled={i === steps.length - 1}>↓</button>
                <button title="Duplicate" onClick={() => ops.duplicate(path, i)}>⧉</button>
                <button title="Delete" onClick={() => ops.remove(path, i)}>✕</button>
              </span>
            </div>
            {selected === id && <StepForm step={s} onSave={next => ops.update(path, i, next)} />}
            {branches.map(b => (
              <div key={b} className="branch">
                <div className="branch-name">{b}</div>
                <StepList steps={(s[b] as Step[] | undefined) ?? []} path={[...path, i, b]} selected={selected} onSelect={onSelect} ops={ops} debug={debug} />
              </div>
            ))}
          </li>
        );
      })}
      <li className="step-add">
        <select value={adding} onChange={e => { if (e.target.value) { ops.add(path, e.target.value); setAdding(''); } }}>
          <option value="">+ Add step…</option>
          {Object.keys(TEMPLATES).map(t => <option key={t} value={t}>{t}</option>)}
        </select>
      </li>
    </ol>
  );
}

/** One line describing the step when it has no label. */
function summary(s: Step): string {
  const sel = (o: Json | undefined) => {
    if (!o || typeof o !== 'object' || Array.isArray(o)) return '';
    const paths = (o as { paths?: { driver?: string; steps?: { match?: Record<string, string> }[] }[] }).paths ?? [];
    const first = paths[0];
    const match = first?.steps?.[first.steps.length - 1]?.match;
    const what = match ? Object.entries(match).map(([k, v]) => `${k}=${v}`).join(' ') : '';
    return `${first?.driver ?? ''} ${what}`.trim();
  };
  switch (s.type) {
    case 'launch': return String(s.path ?? '');
    case 'click': return s.target ? sel(s.target) : `at ${s.at ?? '?'}`;
    case 'typeText': return `"${s.text}" → ${s.target ? sel(s.target) : 'focused field'}`;
    case 'getText': return `${sel(s.target)} → ${s.into}`;
    case 'wait': return s.for ? sel(s.for) : `sleep ${s.timeout ?? ''}`;
    case 'if': case 'assert': return String(s.condition ?? '');
    case 'try': return s.catch ? 'catch errors' : 'errors pass on (no catch)';
    case 'retry': return `up to ${s.times ?? 3} times, ${s.delay ?? '00:00:01'} apart`;
    case 'fail': return String(s.message ?? '');
    case 'loop': return `${s.as ?? 'item'} in ${s.over}`;
    case 'set': return `${s.name} = ${s.value}`;
    case 'log': return String(s.message ?? '');
    case 'press': return String(s.keys ?? '');
    case 'readTable': return `${s.file} → ${s.into}`;
    case 'writeTable': return `${s.from} → ${s.file}`;
    case 'appendRow': return String(s.file ?? '');
    case 'findImage': return `${s.image}${s.click ? ' (click)' : ''}`;
    case 'sapConnect': return `${s.connection ?? 'open connection'}${s.user ? ` as ${s.user}` : ''}`;
    case 'sapTransaction': return String(s.code ?? '');
    case 'sapSet': return `${s.property && s.property !== 'text' ? `${s.property} ` : ''}"${s.value}" → ${s.id}`;
    case 'sapSendKey': return `${s.keys ?? 'Enter'}`;
    case 'sapGetText': case 'sapReadGrid': return `${s.id} → ${s.into}`;
    case 'sapCall': return `${s.method} on ${s.id}`;
    default:
      return s.css ? String(s.css) : s.url ? String(s.url) : s.id ? String(s.id) : '';
  }
}

/** Generic form: text, number and checkbox for scalars; JSON text for objects (selectors, windows, values). */
function StepForm({ step, onSave }: { step: Step; onSave(s: Step): void }) {
  const branches = new Set(BRANCHES[step.type] ?? []);
  const keys = Object.keys(step).filter(k => k !== 'type' && !branches.has(k));
  const [draft, setDraft] = useState<Record<string, string | boolean>>(() =>
    Object.fromEntries(keys.map(k => [k, typeof step[k] === 'boolean' ? (step[k] as boolean)
      : typeof step[k] === 'object' && step[k] !== null ? JSON.stringify(step[k], null, 2) : String(step[k] ?? '')])));
  const [newKey, setNewKey] = useState('');
  const [error, setError] = useState<string>();

  const save = () => {
    try {
      const next: Step = { type: step.type };
      for (const k of Object.keys(draft)) {
        const original = step[k];
        const v = draft[k];
        if (typeof v === 'boolean') next[k] = v;
        else if (typeof original === 'number') next[k] = Number(v);
        else if (typeof original === 'object' && original !== null) next[k] = JSON.parse(v);
        else if (v.trim().startsWith('{') || v.trim().startsWith('[')) next[k] = JSON.parse(v);   // new structured field
        else if (v !== '' || original !== undefined) next[k] = v;
      }
      // Keep branches as they are. A missing catch differs from an empty one: missing passes the error on.
      for (const b of branches) if (b in step) next[b] = step[b];
      setError(undefined);
      onSave(next);
    } catch (e) { setError(`Field is not valid JSON: ${(e as Error).message}`); }
  };

  return (
    <div className="step-form" onKeyDown={e => { if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') save(); }}>
      {Object.entries(draft).map(([k, v]) => (
        <label key={k} className="field">
          <span>{k}</span>
          {typeof v === 'boolean'
            ? <input type="checkbox" checked={v} onChange={e => setDraft({ ...draft, [k]: e.target.checked })} />
            : v.includes('\n') || v.startsWith('{') || v.startsWith('[')
              ? <textarea rows={Math.min(14, v.split('\n').length + 1)} value={v} onChange={e => setDraft({ ...draft, [k]: e.target.value })} />
              : <input value={v} onChange={e => setDraft({ ...draft, [k]: e.target.value })} />}
        </label>
      ))}
      <div className="row">
        <input placeholder="add field, e.g. label, timeout, continueOnError" value={newKey} onChange={e => setNewKey(e.target.value)} />
        <button onClick={() => {
          const k = newKey.trim();
          if (!k || k in draft) return;
          setDraft({ ...draft, [k]: k === 'continueOnError' || k === 'double' || k === 'headless' ? false : '' });
          setNewKey('');
        }}>Add field</button>
        <span className="spacer" />
        <button className="primary" onClick={save}>Apply</button>
      </div>
      {error && <div className="banner bad">{error}</div>}
    </div>
  );
}
