// inspectorWrites: the inspector / glossary write path (the #91 round-trip) — the `.koi` mutations behind
// the Properties panel and glossary (rename, set-description). Lifted out of ide.tsx's init() (#2072) so
// the composition root stays under its line budget. The controller triggers these through injected
// callbacks and re-renders in step on success; everything is reached through `deps` (the workspace is a
// getter because ide.tsx constructs it after the inspector controller).
import type { GlossaryEntry, KoineLsp } from '@/lsp/lsp';
import type { KoineEditor } from '@/editor/editor';
import type { AppStore } from '@/store/index';
import type { StatusKind } from '@/shell/editorSession';
import type { WorkspaceController } from '@/shell/workspaceController';
import { reanchorSelectionAfterRename } from '@/model/selection';
import { renameStatusMessage, type InspectorElement } from '@/model/inspector';

export interface InspectorWritesDeps {
  lsp: KoineLsp;
  editor: Pick<KoineEditor, 'applyEdits'>;
  store: AppStore;
  setStatus: (text: string, kind: StatusKind) => void;
  workspace: () => WorkspaceController;
}

export function createInspectorWrites({ lsp, editor, store, setStatus, workspace }: InspectorWritesDeps) {
  /** Apply the server's doc-comment edit to the buffer that owns it, activating that buffer first. */
  async function applyDoc(id: string, text: string): Promise<void> {
    const result = await lsp.setDoc(id, text);
    if (!result.edits.length) return;
    const ws = workspace();
    if (result.uri && result.uri !== ws.activeUri() && ws.buffers.has(result.uri)) ws.activateFile(result.uri);
    editor.applyEdits(result.edits);
  }

  return {
    /** Glossary description: errors propagate (the controller surfaces them in the glossary pane). */
    saveDescription: (entry: GlossaryEntry, text: string): Promise<void> => applyDoc(entry.id, text),

    /** Properties-panel description: errors are surfaced in the status line. */
    async saveInspectorDescription(element: InspectorElement, text: string): Promise<void> {
      try {
        await applyDoc(element.id, text);
      } catch (e) {
        setStatus('Saving description failed: ' + String(e), 'error');
      }
    },

    /**
     * Rename the selected element via the LSP rename refactor (the seam F2 uses). The position is aimed
     * one char INTO the name: the token locator's match window is `(start, end]`, so `nameRange.start`
     * verbatim resolved nothing. A rename resolving to no edits is surfaced, not swallowed.
     */
    async renameElement(element: InspectorElement, newName: string): Promise<void> {
      const start = element.nameRange.start;
      try {
        const edit = await lsp.rename(start.line, start.character + 1, newName);
        if (!edit?.changes || Object.keys(edit.changes).length === 0) {
          setStatus('Rename rejected', 'error');
          return;
        }
        workspace().applyWorkspaceEdit(edit);
        // Re-anchor the selection to the renamed element's new identity (#537): applyWorkspaceEdit
        // rebuilds the model under the NEW name but leaves the stored selection on the OLD one.
        const current = store.getState().selection;
        const reanchored = reanchorSelectionAfterRename(current, element, newName);
        if (reanchored !== current) store.getState().setSelection(reanchored);
        // Flag an ambiguous / colliding co-rename of an aggregate root's <Root>Id identity (#550).
        const idWarning = renameStatusMessage(element, newName, edit);
        if (idWarning) setStatus(idWarning, 'error');
      } catch (e) {
        setStatus('Rename failed: ' + String(e), 'error');
      }
    },
  };
}
