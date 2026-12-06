// @vitest-environment happy-dom
// Issue #1806 Task 1: how far does a collaboration replica grow over a long session? A Yjs replica
// keeps a tombstone for every deleted character, so its encoded size only ever grows while the visible
// buffer stays put. A late joiner hydrates from that whole encoding, so this ratio is what they pay.
// This is the characterisation (and regression guard) the compaction in `compaction.ts` argues with.
import { afterEach, expect, it } from 'vitest';
import * as Y from 'yjs';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { EditorView } from '@codemirror/view';
import { EditorState } from '@codemirror/state';
import { crdtExtension, sharedText } from '@/editor/collab/crdtBinding';

const views: EditorView[] = [];
afterEach(() => {
  while (views.length) views.pop()?.destroy();
  document.body.innerHTML = '';
});

const TEMPLATE = readFileSync(resolve(process.cwd(), '../../templates/pizzeria/ordering.koi'), 'utf8');

/** `cycles` type-a-few-characters-then-delete-them rounds, spread over the document. */
function editBurst(view: EditorView, cycles: number): void {
  for (let i = 0; i < cycles; i++) {
    const at = (i * 37) % view.state.doc.length;
    view.dispatch({ changes: { from: at, insert: 'abc' } });
    view.dispatch({ changes: { from: at, to: at + 3 } });
  }
}

it('measures encoded replica size against visible length after a long edit burst', () => {
  const doc = new Y.Doc();
  const parent = document.createElement('div');
  document.body.appendChild(parent);
  const view = new EditorView({
    state: EditorState.create({ doc: TEMPLATE, extensions: [crdtExtension(sharedText(doc), { hydrate: 'editor' })] }),
    parent,
  });
  views.push(view);
  const before = Y.encodeStateAsUpdate(doc).byteLength;

  editBurst(view, 2000);

  const length = view.state.doc.length;
  const bytes = Y.encodeStateAsUpdate(doc).byteLength;
  expect(view.state.doc.toString()).toBe(TEMPLATE);
  // Measured (2000 cycles over pizzeria/ordering.koi): 6755 chars visible, 6786 B fresh -> 56663 B after, ratio 8.39.
  expect(bytes).toBeGreaterThan(before);
  // Deliberately generous budget: fails only on a real regression, not on Yjs version noise.
  expect(bytes / length).toBeLessThan(20);
});
