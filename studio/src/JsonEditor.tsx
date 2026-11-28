import { useEffect, useRef } from 'react';
import { EditorView, basicSetup } from 'codemirror';
import { EditorState } from '@codemirror/state';
import { json, jsonParseLinter } from '@codemirror/lang-json';
import { linter, lintGutter, type Diagnostic } from '@codemirror/lint';

export interface JsonEditorHandle {
  /** Inserts text at the cursor (replacing the selection). */
  insert(text: string): void;
}

interface Props {
  value: string;
  onChange(text: string): void;
  /** Extra diagnostics from the server (flow-level errors), shown on line 1. */
  serverError?: string;
  handleRef?: React.MutableRefObject<JsonEditorHandle | null>;
}

/** CodeMirror 6 JSON editor. Re-created only when the document is replaced from outside (another flow opened). */
export function JsonEditor({ value, onChange, serverError, handleRef }: Props) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const onChangeRef = useRef(onChange);
  const serverErrorRef = useRef(serverError);
  onChangeRef.current = onChange;
  serverErrorRef.current = serverError;

  useEffect(() => {
    const serverLint = linter((): Diagnostic[] =>
      serverErrorRef.current ? [{ from: 0, to: 0, severity: 'error', message: serverErrorRef.current }] : [], { delay: 300 });
    view.current = new EditorView({
      parent: host.current!,
      state: EditorState.create({
        doc: value,
        extensions: [
          basicSetup,
          json(),
          lintGutter(),
          linter(jsonParseLinter()),
          serverLint,
          EditorView.updateListener.of(u => { if (u.docChanged) onChangeRef.current(u.state.doc.toString()); }),
          EditorView.theme({ '&': { height: '100%' }, '.cm-scroller': { fontFamily: 'var(--mono)' } }),
        ],
      }),
    });
    if (handleRef) {
      handleRef.current = {
        insert(text) {
          const v = view.current!;
          const sel = v.state.selection.main;
          v.dispatch({ changes: { from: sel.from, to: sel.to, insert: text }, selection: { anchor: sel.from + text.length } });
          v.focus();
        },
      };
    }
    return () => view.current?.destroy();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Replace the document when a different flow is loaded.
  useEffect(() => {
    const v = view.current;
    if (v && v.state.doc.toString() !== value) v.dispatch({ changes: { from: 0, to: v.state.doc.length, insert: value } });
  }, [value]);

  return <div className="editor" ref={host} />;
}
