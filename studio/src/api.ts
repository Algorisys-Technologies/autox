// Client for the `rpa studio` API. Every call carries the per-session token from the URL.

const TOKEN_KEY = 'rpa-token';

function token(): string {
  const fromUrl = new URLSearchParams(location.search).get('token');
  if (fromUrl) {
    try { sessionStorage.setItem(TOKEN_KEY, fromUrl); } catch { /* storage may be blocked */ }
    history.replaceState(null, '', location.pathname);   // keep the token out of the address bar
    return fromUrl;
  }
  try { return sessionStorage.getItem(TOKEN_KEY) ?? ''; } catch { return ''; }
}

const TOKEN = token();

export class ApiError extends Error {
  constructor(message: string, readonly status: number, readonly body?: unknown) { super(message); }
}

/** raw: return the body as text even when it is JSON (flow files are edited as text). */
async function call<T>(path: string, init: RequestInit = {}, raw = false): Promise<T> {
  const res = await fetch(`/api${path}`, {
    ...init,
    headers: { 'X-Rpa-Token': TOKEN, ...(init.headers ?? {}) },
  });
  const text = await res.text();
  const isJson = (res.headers.get('content-type') ?? '').includes('json');
  const body = text && isJson && (!raw || !res.ok) ? JSON.parse(text) : text;
  if (!res.ok) {
    const msg = typeof body === 'object' && body && 'error' in body ? String((body as { error: unknown }).error) : `${res.status} ${res.statusText}`;
    throw new ApiError(res.status === 401 ? 'Not authorized: open Studio with the link that `rpa studio` printed.' : msg, res.status, body);
  }
  return body as T;
}

export interface Info { version: string; workspace: string; drivers: string[] }
export interface FlowSummary { file: string; name?: string; steps: number; error?: string }
export interface Validation { name?: string; steps: number; error?: string }
export type StepStatus = 'ok' | 'failed' | 'failedContinued' | 'failedHandled';
export interface StepRecord { id: string; type: string; label?: string; status: StepStatus; elapsed: string; error?: string; screenshot?: string; path?: string }
export type DebugCommand = 'continue' | 'stepOver' | 'stepInto' | 'stepOut' | 'pause';
/** The run is paused before this step. path is the step's place in the flow JSON ("2.then.0"), id its run id ("3.1"). */
export interface DebugPause {
  position: { id: string; path: string; type: string; label?: string; depth: number };
  variables: Record<string, string>;
  reason: 'breakpoint' | 'step' | 'paused';
}
export interface RunSummary {
  id: string; flow: string; file: string; started: string; done: boolean;
  success?: boolean; error?: string; elapsedMs?: number; variables?: Record<string, string>;
}
export interface WindowInfo { hwnd: string; title: string; class: string; pid: number; process: string; arch?: string }
export interface TreeNode {
  role?: string; name?: string; className?: string; automationId?: string; text?: string;
  bounds: { x: number; y: number; width: number; height: number };
  hwnd: string; extra: Record<string, string>; children: TreeNode[];
}
export interface InspectResult { driver: string; fit: { driver: string; fit: string }[]; tree: TreeNode }
export interface PickReport { driver: string; role?: string; name?: string; bounds: string; verified: boolean; error?: string }
export interface PickResult { hwnd: string; x: number; y: number; selector: unknown; reports: PickReport[] }

const enc = encodeURIComponent;
const flowPath = (file: string) => file.split('/').map(enc).join('/');

export const api = {
  info: () => call<Info>('/info'),
  flows: () => call<FlowSummary[]>('/flows'),
  readFlow: (file: string) => call<string>(`/flows/${flowPath(file)}`, {}, true),
  saveFlow: (file: string, text: string) =>
    call<Validation>(`/flows/${flowPath(file)}`, { method: 'PUT', body: text, headers: { 'Content-Type': 'application/json' } }),
  validate: (text: string) => call<Validation>('/validate', { method: 'POST', body: text, headers: { 'Content-Type': 'application/json' } }),
  startRun: (file: string, vars: Record<string, string>, debug?: { breakpoints: string[]; stopAtStart: boolean }) =>
    call<{ id: string }>('/runs', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ file, vars, debug: !!debug, breakpoints: debug?.breakpoints, stopAtStart: debug?.stopAtStart }),
    }),
  debug: (id: string, command: DebugCommand) =>
    call<void>(`/runs/${enc(id)}/debug`, { method: 'POST', body: JSON.stringify({ command }), headers: { 'Content-Type': 'application/json' } }),
  setBreakpoints: (id: string, paths: string[]) =>
    call<void>(`/runs/${enc(id)}/breakpoints`, { method: 'PUT', body: JSON.stringify({ paths }), headers: { 'Content-Type': 'application/json' } }),
  evaluate: (id: string, expression: string) =>
    call<{ value: string }>(`/runs/${enc(id)}/evaluate`, { method: 'POST', body: JSON.stringify({ expression }), headers: { 'Content-Type': 'application/json' } }),
  setVariable: (id: string, name: string, value: string) =>
    call<DebugPause>(`/runs/${enc(id)}/variables`, { method: 'POST', body: JSON.stringify({ name, value }), headers: { 'Content-Type': 'application/json' } }),
  cancelRun: (id: string) => call<void>(`/runs/${enc(id)}/cancel`, { method: 'POST' }),
  windows: () => call<WindowInfo[]>('/windows'),
  inspect: (hwnd: string, driver?: string, depth = 6) =>
    call<InspectResult>(`/inspect?hwnd=${enc(hwnd)}&depth=${depth}${driver ? `&driver=${enc(driver)}` : ''}`),
  pick: (delaySeconds: number, gdiHook: boolean) =>
    call<PickResult>('/pick', { method: 'POST', body: JSON.stringify({ delaySeconds, gdiHook }), headers: { 'Content-Type': 'application/json' } }),
  recordStatus: () => call<{ recording: boolean; events: number; steps?: unknown[] }>('/record'),
  recordStart: () => call<{ recording: boolean }>('/record/start', { method: 'POST' }),
  recordStop: () => call<{ steps: unknown[] }>('/record/stop', { method: 'POST' }),
  fileUrl: (runId: string, name: string) => `/api/runs/${enc(runId)}/files/${enc(name)}`,
  /** Run events over SSE. EventSource cannot send headers, so the stream is read with fetch instead. */
  async events(runId: string, onEvent: (kind: string, data: unknown) => void, signal: AbortSignal) {
    const res = await fetch(`/api/runs/${enc(runId)}/events`, { headers: { 'X-Rpa-Token': TOKEN }, signal });
    if (!res.ok || !res.body) throw new ApiError(`events: ${res.status}`, res.status);
    const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
    let buf = '';
    for (;;) {
      const { value, done } = await reader.read();
      if (done) return;
      buf += value;
      let sep: number;
      while ((sep = buf.indexOf('\n\n')) >= 0) {
        const chunk = buf.slice(0, sep);
        buf = buf.slice(sep + 2);
        let kind = 'message';
        let data = '';
        for (const line of chunk.split('\n')) {
          if (line.startsWith('event: ')) kind = line.slice(7);
          else if (line.startsWith('data: ')) data += line.slice(6);
        }
        onEvent(kind, data ? JSON.parse(data) : null);
      }
    }
  },
  /** Screenshots need the token too, so load them as blobs. */
  async imageUrl(runId: string, name: string): Promise<string> {
    const res = await fetch(api.fileUrl(runId, name), { headers: { 'X-Rpa-Token': TOKEN } });
    if (!res.ok) throw new ApiError(`image: ${res.status}`, res.status);
    return URL.createObjectURL(await res.blob());
  },
};
