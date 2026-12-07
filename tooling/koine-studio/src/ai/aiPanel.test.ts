// Integration tests for the assembled assistant (#990 Task 6): `createAssistantChat` binds the host
// deps into the send effect and renders the declarative AssistantChat (Transcript + ChangeSetPanel +
// Composer) over the chat slice. Since #2229 the only send path is the ACP agent, scripted here by
// `fakeAcpChat` (the protocol itself is covered by aiPanel.acp.test.ts): the explain flow and draft
// handling, tool cards across rollback/stop, the change set (#473/#474/#633/#684 — apply/partial/
// reject/supersede/drift) and workspace switching (mid-stream deferral).
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { SessionUpdate } from '@agentclientprotocol/sdk';
import { createAssistantChat, inferNewFileRoot, type AssistantPanelOptions } from '@/ai/aiPanel';
import { newFileKeyInRoot, type StagedEdit } from '@/ai/editSession';
import { loadChat, saveChat } from '@/settings/persistence';
import { createAppStore } from '@/store/index';
import { fakeAcpChat, type FakeAcpChat } from '@/testUtils/fakeAcpChat';

// The scripted agent every panel below talks to, fresh per test.
let acp: FakeAcpChat;
beforeEach(() => {
  acp = fakeAcpChat();
});

// A settled ACP tool card (the agent ran a tool and it completed).
const toolCall = (id: string, title: string): SessionUpdate => ({
  sessionUpdate: 'tool_call',
  toolCallId: id,
  title,
  status: 'completed',
});

// Flush the async send + Preact's deferred effects (useEffect schedules on rAF/timeout, not a
// microtask), so a NEGATIVE assertion after `settle()` is meaningful.
async function settle(): Promise<void> {
  await new Promise((r) => setTimeout(r, 50));
}

// The getWorkspaceFiles shape since #472 Task 2: `{ files, displayPath }` keyed by opaque session key.
// These single-root harnesses key by relPath with an identity display map (the legacy behavior).
function wsSnapshot(files: Record<string, string>): {
  files: Record<string, string>;
  displayPath: Record<string, string>;
} {
  return { files, displayPath: Object.fromEntries(Object.keys(files).map((p) => [p, p])) };
}

// Type a prompt through the CONTROLLED composer (the input listener lands it in chat.draft
// synchronously) and send it via the Send button (the from-input path).
function typeSend(container: HTMLElement, text: string): void {
  const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
  input.value = text;
  input.dispatchEvent(new Event('input'));
  container.querySelector<HTMLButtonElement>('.koi-assistant-send')!.click();
}

// Type into the composer WITHOUT sending (the draft-preservation tests).
function typeDraft(container: HTMLElement, text: string): void {
  const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
  input.value = text;
  input.dispatchEvent(new Event('input'));
}

describe('explain action (panel integration)', () => {
  beforeEach(() => {
    localStorage.clear();
  });
  afterEach(() => {
    localStorage.clear();
  });

  function makeOpts(container: HTMLElement, overrides: Partial<AssistantPanelOptions> = {}): AssistantPanelOptions {
    return {
      container,
      // A fresh store per constructed panel, so the app-store singleton doesn't leak chat state
      // across tests (the chat slice, not panel closures, holds the transcript since #984).
      store: createAppStore(),
      acp,
      getContext: () => ({ fileName: 'm.koi', source: 'context X {}', diagnostics: [] }),
      onApplyModel: () => {},
      onOpenPrefs: () => {},
      getWorkspaceKey: () => 'test',
      getSelection: () => ({ text: 'value Money { ... }' }),
      ...overrides,
    };
  }

  test('explain asks the agent to explain the selection and renders the reply, without Apply', async () => {
    acp.turn = (_s, say) => say('Here:\n```koine\ncontext X {}\n```');
    const container = document.createElement('div');
    const panel = createAssistantChat(makeOpts(container));
    panel.explainSelection();

    await vi.waitFor(() => expect(container.querySelector('.koi-msg-assistant .koi-md')).not.toBeNull());
    expect(acp.prompts[0]).toContain('value Money { ... }'); // the selection is what gets explained
    await settle();
    // An agent edits through fs writes, so no reply offers "Apply to editor" — even one with a koine block.
    expect(container.querySelector('.koi-assistant-apply')).toBeNull();
  });

  test('a request failure surfaces the JSON "message", not the whole blob', async () => {
    const container = document.createElement('div');
    createAssistantChat(makeOpts(container));
    acp.failOnce(new Error('500 {"error":{"message":"upstream timeout"}}'));
    container.querySelector<HTMLButtonElement>('.koi-assistant-quick .koi-assistant-action')!.click();

    await vi.waitFor(() => expect(container.querySelector('.koi-msg-error')).not.toBeNull());
    const reply = container.querySelector('.koi-msg-assistant:last-of-type');
    expect(reply?.textContent).toContain('upstream timeout');
    expect(reply?.textContent).not.toContain('{');
  });

  // Quick actions (and Explain) pass their own built prompt — they must neither clear a draft the
  // user typed but hasn't sent, nor (on failure) overwrite that draft with the canned action text.
  test('a quick action preserves a typed-but-unsent draft', async () => {
    const container = document.createElement('div');
    createAssistantChat(makeOpts(container));
    const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
    typeDraft(container, 'my half-written domain question');
    container.querySelector<HTMLButtonElement>('.koi-assistant-quick .koi-assistant-action')!.click();
    await settle();

    expect(input.value).toBe('my half-written domain question');
  });

  test('a FAILED quick action does not replace the typed draft with the canned prompt', async () => {
    const container = document.createElement('div');
    createAssistantChat(makeOpts(container));
    const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
    typeDraft(container, 'my half-written domain question');
    acp.failOnce(new Error('endpoint unreachable'));
    container.querySelector<HTMLButtonElement>('.koi-assistant-quick .koi-assistant-action')!.click();
    await settle();

    // The turn rolled back, but the draft is intact — NOT the quick action's boilerplate text.
    expect(input.value).toBe('my half-written domain question');
  });

  test('a typed send still clears the input, and a failure restores the TYPED prompt', async () => {
    const container = document.createElement('div');
    createAssistantChat(makeOpts(container));
    const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
    typeSend(container, 'typed question');
    await vi.waitFor(() => expect(input.value).toBe('')); // sent from the input ⇒ cleared

    acp.failOnce(new Error('boom'));
    typeSend(container, 'second question');
    await vi.waitFor(() => expect(input.value).toBe('second question')); // failed ⇒ restored for a retry
  });
});

// --- tool-call cards across the turn lifecycle: one card per tool the agent ran (#1133) ------------
// The cards live on the EPHEMERAL chat.turn until the commit carries them onto the message, so a failed
// turn's rollback removes them with the user bubble. (Their rendering is Transcript.test.tsx's.)
describe('tool-call cards (panel integration)', () => {
  beforeEach(() => {
    localStorage.clear();
  });
  afterEach(() => {
    localStorage.clear();
  });

  function opts(container: HTMLElement, over: Partial<AssistantPanelOptions> = {}): AssistantPanelOptions {
    return {
      container,
      // A fresh store per constructed panel, so the app-store singleton doesn't leak chat state
      // across tests (the chat slice, not panel closures, holds the transcript since #984).
      store: createAppStore(),
      acp,
      getContext: () => ({ fileName: 'm.koi', source: 'context X {}', diagnostics: [] }),
      onApplyModel: () => {},
      onOpenPrefs: () => {},
      getWorkspaceKey: () => 'ws',
      getSelection: () => null,
      ...over,
    };
  }

  // Drive a send via the first quick action.
  function fire(container: HTMLElement): void {
    container.querySelector<HTMLButtonElement>('.koi-assistant-quick .koi-assistant-action')!.click();
  }

  test('a turn rollback removes the tool cards (they live on the rolled-back ephemeral turn)', async () => {
    let failTurn!: (e: unknown) => void;
    const gate = new Promise<string>((_res, rej) => {
      failTurn = rej;
    });
    acp.turn = async (_s, _say, t) => {
      t.onUpdate(toolCall('t1', 'koine_validate'));
      return gate; // stay in-flight until the test rejects it (a real error, nothing streamed)
    };
    const container = document.createElement('div');
    createAssistantChat(opts(container));
    fire(container);

    // The card was created during the turn …
    await vi.waitFor(() => expect(container.querySelector('.koi-assistant-tool')).not.toBeNull());

    // … then the turn fails with nothing streamed → full rollback removes the user bubble AND the cards.
    failTurn(new Error('network boom'));
    await vi.waitFor(() => expect(container.querySelector('.koi-msg-error')).not.toBeNull());
    expect(container.querySelector('.koi-assistant-tool')).toBeNull();
  });

  // #1133: the settled cards now live on the COMMITTED message, not a host-side snapshot closure —
  // so a failed follow-up's rollback (which pops only the trailing USER message) leaves a PRIOR
  // turn's cards untouched, and a stop-mid-stream partial commits its cards along with it.
  test('a failed follow-up send rollback leaves the PREVIOUS turn cards in the DOM, no dangling user bubble', async () => {
    acp.turn = (_s, say, t) => {
      t.onUpdate(toolCall('t1', 'koine_compile'));
      say('First reply.');
    };
    const container = document.createElement('div');
    createAssistantChat(opts(container));
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-assistant-tool[data-state="ok"]')).not.toBeNull());
    await vi.waitFor(() => expect(container.textContent).toContain('First reply.'));

    acp.failOnce(new Error('network boom'));
    typeSend(container, 'a follow-up that fails');
    await vi.waitFor(() => expect(container.querySelector('.koi-msg-error')).not.toBeNull());

    // The FIRST turn's card is still there — rollback pops only the just-sent user message.
    expect(container.querySelector('.koi-assistant-tool[data-state="ok"]')).not.toBeNull();
    const userBubbles = [...container.querySelectorAll('.koi-msg-user')].map((el) => el.textContent);
    expect(userBubbles).not.toContain('a follow-up that fails');
  });

  test('stop-mid-stream with a usable partial commits it WITH its cards (rendered from the message)', async () => {
    const container = document.createElement('div');
    acp.turn = async (_s, say, t) => {
      t.onUpdate(toolCall('t1', 'koine_validate'));
      say('Partial reply.');
      await settle(); // let the composer render its Stop button
      container.querySelector<HTMLButtonElement>('.koi-assistant-stop')!.click(); // user Stops
      // …and the agent ends the turn `cancelled`: the prompt resolves normally.
    };
    createAssistantChat(opts(container));
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-assistant-stopped')).not.toBeNull());
    expect(container.querySelector('.koi-assistant-tool[data-state="ok"]')).not.toBeNull();
    expect(container.textContent).toContain('Partial reply.');
  });
});

// --- multi-file change set (#... agentic edits): the per-file review/apply panel ----------------
describe('multi-file change set (agentic edits)', () => {
  beforeEach(() => {
    localStorage.clear();
  });
  afterEach(() => {
    localStorage.clear();
  });

  function opts(container: HTMLElement, over: Partial<AssistantPanelOptions> = {}): AssistantPanelOptions {
    return {
      container,
      // A fresh store per constructed panel, so the app-store singleton doesn't leak chat state
      // across tests (the chat slice, not panel closures, holds the transcript since #984).
      store: createAppStore(),
      acp,
      getContext: () => ({ fileName: 'm.koi', source: 'context X {}', diagnostics: [] }),
      onApplyModel: () => {},
      onOpenPrefs: () => {},
      getWorkspaceKey: () => 'ws',
      getSelection: () => null,
      ...over,
    };
  }

  // Drive a send via the first quick action.
  function fire(container: HTMLElement): void {
    container.querySelector<HTMLButtonElement>('.koi-assistant-quick .koi-assistant-action')!.click();
  }

  test('renders a per-file review for a staged multi-file turn, Apply writes only accepted files', async () => {
    // The model stages two full-file edits into the per-turn session: one revising an existing file
    // (orders.koi, present in the workspace snapshot → "modified") and one brand-new (events.koi → "new").
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* edited */ }'); // modified (in initial)
      session.stage('events.koi', 'integration event OrderPlaced {}'); // new (absent from snapshot)
      say('Stationed two edits.');
    };

    const onApplyChangeSet = vi.fn(
      async (_files: { relPath: string; body: string; isNew: boolean }[]) => ({ failed: [] as string[] }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

    // Exactly two file rows, one badge of each kind, two checked accept boxes, apply labelled "2".
    const rows = container.querySelectorAll('.koi-changeset-file');
    expect(rows.length).toBe(2);
    expect(container.querySelectorAll('.koi-changeset-badge-modified').length).toBe(1);
    expect(container.querySelectorAll('.koi-changeset-badge-new').length).toBe(1);
    const checks = container.querySelectorAll<HTMLInputElement>('.koi-changeset-accept');
    expect(checks.length).toBe(2);
    expect([...checks].every((c) => c.checked)).toBe(true);
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    expect(applyBtn.textContent).toContain('2');

    // Uncheck the events.koi (new) row → the apply label drops to "1".
    const eventsRow = [...rows].find((r) => r.textContent?.includes('events.koi'))!;
    const eventsCheck = eventsRow.querySelector<HTMLInputElement>('.koi-changeset-accept')!;
    eventsCheck.checked = false;
    eventsCheck.dispatchEvent(new Event('change'));
    await vi.waitFor(() => expect(applyBtn.textContent).toContain('1'));

    // Apply writes ONLY the still-accepted file (orders.koi).
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    const accepted = onApplyChangeSet.mock.calls[0][0];
    expect(accepted.length).toBe(1);
    expect(accepted[0].relPath).toBe('orders.koi');
  });

  // #472 Task 3: the apply payload carries each staged edit's OPAQUE KEY — the snapshot key (buffer
  // uri) for a revision of an existing file, a `new:<relPath>` key for a brand-new one — so the host's
  // applyFileEdit resolves unambiguously across a multi-root workspace; the display relPath rides
  // along for the partial-apply report. (Carrying the key through the review UI itself is Task 4.)
  test('apply forwards the snapshot key (uri / new-file key) alongside the display relPath', async () => {
    acp.turn = (session, say) => {
      session.stage('file:///wsA/orders.koi', 'context Orders { v2 }'); // revision, by uri key
      session.stage('new:fresh.koi', 'context Fresh {}'); // brand-new file
      say('Staged.');
    };
    const onApplyChangeSet = vi.fn(
      async (_files: { key: string; relPath: string; body: string; isNew: boolean }[]) => ({
        failed: [] as string[],
      }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => ({
          files: { 'file:///wsA/orders.koi': 'context Orders {}' },
          displayPath: { 'file:///wsA/orders.koi': 'orders.koi' },
        }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset-apply')).not.toBeNull());
    container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    expect(onApplyChangeSet.mock.calls[0][0]).toEqual([
      { key: 'file:///wsA/orders.koi', relPath: 'orders.koi', body: 'context Orders { v2 }', isNew: false },
      { key: 'new:fresh.koi', relPath: 'fresh.koi', body: 'context Fresh {}', isNew: true },
    ]);
  });

  // #472 Task 4: the review rows carry the staged edit's KEY end-to-end, so two roots staging the
  // SAME relPath review as two disambiguated rows and apply to their OWN buffers — not a first-match
  // duplicate resolved back from the colliding relPath at payload time.
  test('colliding relPaths across roots: two disambiguated rows, apply forwards BOTH distinct keys', async () => {
    acp.turn = (session, say) => {
      session.stage('file:///wsA/model.koi', 'context A { v2 }');
      session.stage('file:///wsB/model.koi', 'context B { v2 }');
      say('Staged.');
    };
    const onApplyChangeSet = vi.fn(
      async (_files: { key: string; relPath: string; body: string; isNew: boolean }[]) => ({
        failed: [] as string[],
      }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => ({
          files: { 'file:///wsA/model.koi': 'context A {}', 'file:///wsB/model.koi': 'context B {}' },
          displayPath: { 'file:///wsA/model.koi': 'model.koi', 'file:///wsB/model.koi': 'model.koi' },
        }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    // The review rows carry the SAME labels the edit session lists (buildDisplayIndex over the session,
    // in session snapshot order: wsA → @1, wsB → @2) — not labels re-derived from row order.
    expect([...container.querySelectorAll('.koi-changeset-path')].map((el) => el.textContent)).toEqual([
      'model.koi@1',
      'model.koi@2',
    ]);

    container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    // Each row applied under its OWN root's uri, with its own body — no wrong-root clobber. The
    // payload's failure-report label is the DISAMBIGUATED display path, so a partial-apply report can
    // name the exact twin that didn't write (a bare `model.koi` could mean either root).
    expect(onApplyChangeSet.mock.calls[0][0]).toEqual([
      { key: 'file:///wsA/model.koi', relPath: 'model.koi@1', body: 'context A { v2 }', isNew: false },
      { key: 'file:///wsB/model.koi', relPath: 'model.koi@2', body: 'context B { v2 }', isNew: false },
    ]);
  });

  // The FIX for the swapped-labels bug: the review labels are the edit session's labels (single source),
  // even when the model stages the twins in the OPPOSITE order to the session snapshot. A row-order
  // re-derivation would label the first row `model.koi@1` — but that row is wsB, the file the edit session
  // called `model.koi@2` — so the user would uncheck/accept the wrong root's file.
  test('reverse-staged colliding twins: review labels still follow the session labels, per KEY', async () => {
    acp.turn = (session, say) => {
      session.stage('file:///wsB/model.koi', 'context B { v2 }'); // wsB staged FIRST
      session.stage('file:///wsA/model.koi', 'context A { v2 }');
      say('Staged.');
    };
    const onApplyChangeSet = vi.fn(
      async (_files: { key: string; relPath: string; body: string; isNew: boolean }[]) => ({
        failed: [] as string[],
      }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => ({
          files: { 'file:///wsA/model.koi': 'context A {}', 'file:///wsB/model.koi': 'context B {}' },
          displayPath: { 'file:///wsA/model.koi': 'model.koi', 'file:///wsB/model.koi': 'model.koi' },
        }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    // Rows render in STAGE order (wsB first), but each keeps the label the edit session gave ITS key —
    // `model.koi@1`/`@2` are assigned in session.list() (snapshot) order: wsA → @1, wsB → @2.
    expect([...container.querySelectorAll('.koi-changeset-path')].map((el) => el.textContent)).toEqual([
      'model.koi@2',
      'model.koi@1',
    ]);

    container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    expect(onApplyChangeSet.mock.calls[0][0]).toEqual([
      { key: 'file:///wsB/model.koi', relPath: 'model.koi@2', body: 'context B { v2 }', isNew: false },
      { key: 'file:///wsA/model.koi', relPath: 'model.koi@1', body: 'context A { v2 }', isNew: false },
    ]);
  });

  // #1132 Task 3: a brand-new file's destination root is INFERRED from the other staged edits' roots
  // (via the workspace snapshot's `rootOf`, #1132 Task 3's panelHost/aiPanel wiring) — exactly one
  // distinct root among the turn's revisions of EXISTING files ⇒ that root; anything else ⇒ null (left
  // for a later explicit choice, Task 4's picker).
  describe('new-file target-root inference (#1132)', () => {
    test('one existing-file edit under a root plus one new file: the new file infers that root', async () => {
      acp.turn = (session, say) => {
        session.stage('file:///wsB/orders.koi', 'context Orders { v2 }'); // revision, under root B
        session.stage('new:events.koi', 'integration event OrderPlaced {}'); // brand-new
        say('Staged.');
      };
      const store = createAppStore();
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          store,
          getWorkspaceFiles: () => ({
            files: { 'file:///wsB/orders.koi': 'context Orders {}' },
            displayPath: { 'file:///wsB/orders.koi': 'orders.koi' },
            rootOf: { 'file:///wsB/orders.koi': 'wsB' },
          }),
          onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
        }),
      );
      fire(container);

      await vi.waitFor(() => expect(store.getState().chat.changeSet).not.toBeNull());
      const files = store.getState().chat.changeSet!.files;
      const newFileRow = files.find((f) => f.isNew)!;
      expect(newFileRow.targetRoot).toBe('wsB');
    });

    test('existing-file edits under TWO different roots leave the new file’s targetRoot null (ambiguous)', async () => {
      acp.turn = (session, say) => {
        session.stage('file:///wsA/orders.koi', 'context Orders A { v2 }');
        session.stage('file:///wsB/billing.koi', 'context Billing { v2 }');
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const store = createAppStore();
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          store,
          getWorkspaceFiles: () => ({
            files: {
              'file:///wsA/orders.koi': 'context Orders A {}',
              'file:///wsB/billing.koi': 'context Billing {}',
            },
            displayPath: {
              'file:///wsA/orders.koi': 'orders.koi',
              'file:///wsB/billing.koi': 'billing.koi',
            },
            rootOf: {
              'file:///wsA/orders.koi': 'wsA',
              'file:///wsB/billing.koi': 'wsB',
            },
          }),
          onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
        }),
      );
      fire(container);

      await vi.waitFor(() => expect(store.getState().chat.changeSet).not.toBeNull());
      const files = store.getState().chat.changeSet!.files;
      const newFileRow = files.find((f) => f.isNew)!;
      expect(newFileRow.targetRoot).toBeNull();
    });

    test('a new-file-only turn (no existing-file edits to infer from) leaves targetRoot null', async () => {
      acp.turn = (session, say) => {
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const store = createAppStore();
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          store,
          // A legacy/single-root snapshot with no rootOf at all — "no root info available".
          getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
          onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
        }),
      );
      fire(container);

      await vi.waitFor(() => expect(store.getState().chat.changeSet).not.toBeNull());
      const files = store.getState().chat.changeSet!.files;
      const newFileRow = files.find((f) => f.isNew)!;
      expect(newFileRow.targetRoot).toBeNull();
    });
  });

  // #1132: inferNewFileRoot is exported specifically to be a pure, directly-testable helper — these
  // pin its branches without going through the full turn/DOM integration flow the tests above use.
  describe('inferNewFileRoot (pure helper, #1132)', () => {
    const edit = (key: string, isNew: boolean): StagedEdit => ({ key, relPath: key, body: '', isNew });

    test('exactly one distinct root among the non-new edits infers that root', () => {
      const staged = [edit('a', false), edit('b', false), edit('new:c.koi', true)];
      const rootOf = { a: 'wsA', b: 'wsA' };
      expect(inferNewFileRoot(staged, rootOf)).toBe('wsA');
    });

    test('two distinct roots among the non-new edits is ambiguous → null', () => {
      const staged = [edit('a', false), edit('b', false), edit('new:c.koi', true)];
      const rootOf = { a: 'wsA', b: 'wsB' };
      expect(inferNewFileRoot(staged, rootOf)).toBeNull();
    });

    test('no non-new edits (new-file-only turn) → null', () => {
      const staged = [edit('new:c.koi', true)];
      expect(inferNewFileRoot(staged, { c: 'wsA' })).toBeNull();
    });

    test('rootOf undefined (host can’t supply root info) → null, even with a single non-new edit', () => {
      const staged = [edit('a', false), edit('new:c.koi', true)];
      expect(inferNewFileRoot(staged, undefined)).toBeNull();
    });

    test('a non-new edit whose key has no rootOf entry is skipped, not counted as a distinct root', () => {
      const staged = [edit('a', false), edit('b', false), edit('new:c.koi', true)];
      // Only 'a' resolves; 'b' has no rootOf entry and must not count as a second (ambiguous) root.
      const rootOf = { a: 'wsA' };
      expect(inferNewFileRoot(staged, rootOf)).toBe('wsA');
    });

    test('two new files in the same staged turn both resolve from the same non-new-edit root', () => {
      const staged = [edit('a', false), edit('new:c.koi', true), edit('new:d.koi', true)];
      const rootOf = { a: 'wsA' };
      // inferNewFileRoot itself only computes ONE root for the whole turn; the caller (aiPanel.ts's
      // stageChangeSet call site) assigns it to every isNew edit — this pins the shared source value.
      const inferred = inferNewFileRoot(staged, rootOf);
      expect(inferred).toBe('wsA');
      expect(staged.filter((e) => e.isNew)).toHaveLength(2);
    });
  });

  // #1132 Task 3: the apply payload mints a `new-in:<root>:<relPath>` key for a new-file row whose
  // targetRoot was resolved, so the host creates it under that root; a row with no resolved root keeps
  // the plain `new:<relPath>` key exactly as before (unresolved ⇒ today's primary-root behavior).
  describe('apply payload key routing by targetRoot (#1132)', () => {
    test('a resolved targetRoot mints a newFileKeyInRoot payload key', async () => {
      acp.turn = (session, say) => {
        session.stage('file:///wsB/orders.koi', 'context Orders { v2 }');
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const onApplyChangeSet = vi.fn(async (_files: { key: string; isNew: boolean }[]) => ({ failed: [] as string[] }));
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          getWorkspaceFiles: () => ({
            files: { 'file:///wsB/orders.koi': 'context Orders {}' },
            displayPath: { 'file:///wsB/orders.koi': 'orders.koi' },
            rootOf: { 'file:///wsB/orders.koi': 'wsB' },
          }),
          onApplyChangeSet,
        }),
      );
      fire(container);

      await vi.waitFor(() => expect(container.querySelector('.koi-changeset-apply')).not.toBeNull());
      container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
      await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
      const payload = onApplyChangeSet.mock.calls[0][0];
      const newFileEntry = payload.find((f) => f.isNew)!;
      expect(newFileEntry.key).toBe(newFileKeyInRoot('wsB', 'events.koi'));
    });

    test('no resolved targetRoot keeps the plain new: payload key', async () => {
      acp.turn = (session, say) => {
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const onApplyChangeSet = vi.fn(async (_files: { key: string; isNew: boolean }[]) => ({ failed: [] as string[] }));
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
          onApplyChangeSet,
        }),
      );
      fire(container);

      await vi.waitFor(() => expect(container.querySelector('.koi-changeset-apply')).not.toBeNull());
      container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
      await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
      const payload = onApplyChangeSet.mock.calls[0][0];
      const newFileEntry = payload.find((f) => f.isNew)!;
      expect(newFileEntry.key).toBe('new:events.koi');
    });
  });

  test('surfaces the end-of-turn validation diagnostics in the change set, before apply (issue #474)', async () => {
    // The agent stages a BROKEN file; the single end-of-turn validation reports the error. The
    // change-set panel must show those diagnostics alongside the staged file so a write that broke
    // the model is visible BEFORE the user applies anything.
    const DIAG = 'ok: false — 1 error(s), 0 warning(s):\n- [error] 1:16 unexpected end of input';
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders {'); // unbalanced — broken
      say('Staged one edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        validateStaged: vi.fn(async () => DIAG),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    // The staged file row is present...
    expect(container.querySelector('.koi-changeset-file')?.textContent).toContain('orders.koi');
    // ...and the end-of-turn diagnostics are rendered, pre-apply.
    const diag = container.querySelector('.koi-changeset-diagnostics');
    expect(diag).not.toBeNull();
    expect(diag?.textContent).toContain('1 error');
    expect(diag?.textContent).toContain('unexpected end of input');
  });

  test('a CLEAN end-of-turn validation shows the change set without a diagnostics block', async () => {
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* ok */ }');
      say('Staged one edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        validateStaged: vi.fn(async () => 'ok: true — no diagnostics. The model compiles.'),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    // No errors ⇒ no alarming diagnostics block (the clean `ok: true` summary isn't shown).
    expect(container.querySelector('.koi-changeset-diagnostics')).toBeNull();
  });

  test('a "could not validate" note (validation did not run) is surfaced in the change set', async () => {
    // When the end-of-turn validation could not run (e.g. desktop MCP sidecar unreachable), the panel
    // must show the note so the user knows the staged set was NOT validated before applying.
    const NOTE = 'ok: false — could not validate the staged workspace: MCP koine_validate failed: HTTP 503';
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders {}');
      say('Staged one edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        validateStaged: vi.fn(async () => NOTE),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const diag = container.querySelector('.koi-changeset-diagnostics');
    expect(diag).not.toBeNull();
    expect(diag?.textContent).toContain('could not validate');
  });

  // FIX: Clear conversation must retire the pending change set with the transcript it reviewed —
  // the retired imperative panel's rebuild destroyed the island; the slice is the one owner now.
  test('Clear conversation retires the pending change set (the review panel is gone after Clear)', async () => {
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* edited */ }');
      say('Edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

    container.querySelector<HTMLButtonElement>('.koi-assistant-clear')!.click();
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).toBeNull());
    expect(container.querySelectorAll('.koi-msg').length).toBe(0); // the transcript emptied too
  });

  test('a turn that staged nothing shows no change set (and no single-file Apply)', async () => {
    acp.turn = (_session, say) => {
      say('Here:\n```koine\ncontext X {}\n```');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-msg-assistant .koi-md')).not.toBeNull());
    await settle();
    expect(container.querySelector('.koi-changeset')).toBeNull();
    expect(container.querySelector('.koi-assistant-apply')).toBeNull();
  });

  test('a partial-apply failure is surfaced (no false "Applied ✓"), and a successful apply locks the review', async () => {
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* edited */ }');
      session.stage('events.koi', 'integration event OrderPlaced {}');
      say('Two edits.');
    };
    // First apply fails to write events.koi; the panel must report it and NOT show a terminal "Applied ✓".
    const onApplyChangeSet = vi.fn(async (_files: { relPath: string; body: string; isNew: boolean }[]) => ({
      failed: ['events.koi'] as string[],
    }));
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset-apply')).not.toBeNull());
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() =>
      expect(container.querySelector('.koi-changeset-status')?.textContent).toContain('events.koi'),
    );
    // Discard is still present (the change set isn't terminal) and Apply re-opened for a retry.
    expect(container.querySelector('.koi-changeset-discard')).not.toBeNull();
    expect(applyBtn.textContent).not.toContain('✓');
    expect(applyBtn.disabled).toBe(false);
  });

  // #633: onApply can REJECT, not just resolve with { failed }. applyFileEdit only converts disk-write
  // errors into a { failed } return; an un-guarded throw from a non-disk op (renderer/LSP sync, dirty
  // refresh, saved-callback) escapes as a rejection. Without a .catch the Apply button is left stuck
  // disabled forever, the error is swallowed, and the rejection is unhandled. A rejected apply must
  // re-enable Apply and surface the error in the status live region.
  test('a REJECTED apply re-enables Apply and surfaces the error (no stuck-disabled button)', async () => {
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* edited */ }');
      session.stage('events.koi', 'integration event OrderPlaced {}');
      say('Two edits.');
    };
    // The apply REJECTS (throws) rather than resolving with { failed } — an un-guarded throw mid-apply.
    const onApplyChangeSet = vi.fn(async (_files: { relPath: string; body: string; isNew: boolean }[]) => {
      throw new Error('setDoc blew up');
    });
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );
    fire(container);

    await vi.waitFor(() => expect(container.querySelector('.koi-changeset-apply')).not.toBeNull());
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();

    // The rejection is surfaced in the polite live region (not swallowed)…
    await vi.waitFor(() =>
      expect(container.querySelector('.koi-changeset-status')?.textContent).toContain('setDoc blew up'),
    );
    // …and Apply is re-enabled (not stuck disabled), so the user can retry the still-checked set; the
    // panel is non-terminal (no "Applied ✓", Discard still present).
    expect(applyBtn.disabled).toBe(false);
    expect(applyBtn.textContent).not.toContain('✓');
    expect(container.querySelector('.koi-changeset-discard')).not.toBeNull();
  });

  // The in-flight window: the slice's `applying` phase keeps Apply disabled while onApply is pending,
  // even though the accept checkboxes stay togglable — so a mid-apply toggle can't re-enable Apply and
  // let a second click run a CONCURRENT apply.
  test('toggling an accept checkbox mid-apply keeps Apply disabled (no second concurrent apply)', async () => {
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* edited */ }');
      session.stage('events.koi', 'integration event OrderPlaced {}');
      say('Two edits.');
    };
    // A deferred apply we settle by hand, so the checkbox can be toggled WHILE the apply is in flight.
    let resolveApply!: (v: { failed: string[] }) => void;
    const applyGate = new Promise<{ failed: string[] }>((res) => {
      resolveApply = res;
    });
    const onApplyChangeSet = vi.fn(async () => applyGate);
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );

    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    await vi.waitFor(() => expect(applyBtn.disabled).toBe(true)); // the in-flight guard

    // Second thoughts mid-apply: unchecking a file must NOT re-enable Apply while the first apply
    // is still pending…
    const check = container.querySelector<HTMLInputElement>('.koi-changeset-accept')!;
    check.checked = false;
    check.dispatchEvent(new Event('change'));
    await settle();
    expect(applyBtn.disabled).toBe(true);

    // …so a second click can't start a concurrent apply.
    applyBtn.click();
    expect(onApplyChangeSet).toHaveBeenCalledTimes(1);

    // Once the in-flight apply settles, the panel reaches its normal terminal state, reporting the
    // count that was actually written (both files were in flight when Apply was clicked).
    resolveApply({ failed: [] });
    await vi.waitFor(() => expect(applyBtn.textContent).toContain('✓'));
    expect(applyBtn.textContent).toContain('2');
  });

  // #473 (Task 1): a stale change set from a prior turn must not stay applyable after a NEW send —
  // a late Apply on it would write stale full-file bodies wholesale over everything done since. The
  // review surface renders the slice's ONE current set, so the retired treatment shows the moment the
  // send begins and the fresh set replaces it once the new turn stages.
  test('a new send supersedes the prior un-applied change set (Apply + checkboxes disabled, superseded notice)', async () => {
    // Each turn stages a one-file change set; turn 2 is HELD in flight so the retired treatment of
    // turn 1's set is observable before the replacement set stages.
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 2) {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
      }
      session.stage('orders.koi', `context Orders { /* t${turn} */ }`);
      say('Edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );

    // First turn stages a change set; capture its (still-live) Apply button + accept checkboxes.
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;
    const applyBtn = panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    const checks = panel.querySelectorAll<HTMLInputElement>('.koi-changeset-accept');
    expect(applyBtn.disabled).toBe(false);
    expect([...checks].some((c) => c.disabled)).toBe(false);

    // A second send begins → the prior set is retired: Apply + every accept checkbox disabled and a
    // "superseded" notice in its status live region, so a late click can't clobber newer work.
    fire(container);
    await vi.waitFor(() => expect(panel.classList.contains('koi-changeset-superseded')).toBe(true));
    expect(applyBtn.disabled).toBe(true);
    expect([...checks].every((c) => c.disabled)).toBe(true);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i);

    // Turn 2 settles and stages a fresh set: the review surface shows it live again.
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
    await vi.waitFor(() => expect(panel.classList.contains('koi-changeset-superseded')).toBe(false));
    expect(container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.disabled).toBe(false);
  });

  // Idempotency: invalidation must never overwrite an ALREADY-applied set's terminal "Applied ✓".
  test('superseding an already-applied change set is a no-op (keeps "Applied ✓", no "superseded")', async () => {
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 2) {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
      }
      session.stage('orders.koi', `context Orders { /* t${turn} */ }`);
      say('Edit.');
    };
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet: vi.fn(async () => ({ failed: [] as string[] })),
      }),
    );

    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;
    const applyBtn = panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    // Apply the first change set to terminal "Applied ✓".
    applyBtn.click();
    await vi.waitFor(() => expect(applyBtn.textContent).toContain('✓'));

    // A later send must NOT overwrite the applied set's terminal status with a "superseded" notice.
    fire(container);
    await settle();
    expect(applyBtn.textContent).toContain('✓');
    expect(panel.querySelector('.koi-changeset-status')?.textContent).not.toMatch(/superseded/i);

    // The new turn's fresh set then replaces the surface (a live review again, no stale terminal state).
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
    await vi.waitFor(() => expect(applyBtn.textContent).not.toContain('✓'));
  });

  // #684: the reverse of the "already-applied" guard above. A set superseded WHILE its apply is in
  // flight must stay terminal — a late-settling FAILURE (reject from #633's .catch, or a { failed }
  // result from the partial-failure branch) must not re-enable Apply on the retired set nor overwrite
  // the "superseded" notice with an "Apply failed" / "couldn't write" one.
  test('superseded mid-apply: a later REJECTED apply does not un-retire the panel (#684)', async () => {
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 2) {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
      }
      session.stage('orders.koi', `context Orders { /* t${turn} */ }`);
      say('Edit.');
    };
    // A deferred apply we settle by hand, so the set can be superseded WHILE the apply is in flight.
    let rejectApply!: (e: unknown) => void;
    const applyGate = new Promise<{ failed: string[] }>((_res, rej) => {
      rejectApply = rej;
    });
    const onApplyChangeSet = vi.fn(async () => applyGate);
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );

    // Turn 1 stages a change set; click Apply → onApply goes in flight (the deferred above).
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;
    const applyBtn = panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
    await vi.waitFor(() => expect(applyBtn.disabled).toBe(true)); // in-flight guard

    // A new send supersedes the set WHILE its apply is still in flight (turn 2 held → set 1 stays current).
    fire(container);
    await vi.waitFor(() => expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i));
    expect(applyBtn.disabled).toBe(true);

    // The in-flight apply now REJECTS. The retired set must STAY terminal: no "Apply failed"
    // overwrite of the "superseded" notice, and Apply must NOT be re-enabled.
    rejectApply(new Error('setDoc blew up'));
    await settle();

    expect(applyBtn.disabled).toBe(true);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).not.toMatch(/Apply failed/i);

    // Hygiene: let the held turn settle before the test ends.
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
  });

  test('superseded mid-apply: a later { failed } apply does not un-retire the panel (#684)', async () => {
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 2) {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
      }
      session.stage('orders.koi', `context Orders { /* t${turn} */ }`);
      say('Edit.');
    };
    // A deferred apply we resolve by hand with a partial failure once the set is already superseded.
    let resolveApply!: (v: { failed: string[] }) => void;
    const applyGate = new Promise<{ failed: string[] }>((res) => {
      resolveApply = res;
    });
    const onApplyChangeSet = vi.fn(async () => applyGate);
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );

    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;
    const applyBtn = panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));

    // Supersede the set while its apply is in flight.
    fire(container);
    await vi.waitFor(() => expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i));

    // The in-flight apply settles as a partial failure. The retired set stays terminal: no
    // "couldn't write …" overwrite, Apply not re-enabled.
    resolveApply({ failed: ['orders.koi'] });
    await settle();

    expect(applyBtn.disabled).toBe(true);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).not.toMatch(/couldn't write/i);

    // Hygiene: let the held turn settle before the test ends.
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
  });

  // #684: even a SUCCESSFUL in-flight apply that settles after a supersede must not present the retired
  // set as the live applied one — the disk write is unavoidable once in flight, but the review keeps
  // the "superseded" notice rather than flipping to a misleading "Applied ✓".
  test('superseded mid-apply: a later SUCCESSFUL apply still shows "superseded", not "Applied ✓" (#684)', async () => {
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 2) {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
      }
      session.stage('orders.koi', `context Orders { /* t${turn} */ }`);
      say('Edit.');
    };
    let resolveApply!: (v: { failed: string[] }) => void;
    const applyGate = new Promise<{ failed: string[] }>((res) => {
      resolveApply = res;
    });
    const onApplyChangeSet = vi.fn(async () => applyGate);
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot({ 'orders.koi': 'context Orders {}' }),
        onApplyChangeSet,
      }),
    );

    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;
    const applyBtn = panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));

    fire(container);
    await vi.waitFor(() => expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i));

    // The in-flight apply succeeds AFTER the supersede. The retired set keeps its "superseded"
    // status and Apply stays disabled — no terminal "Applied ✓" flip on a review the user retired.
    resolveApply({ failed: [] });
    await settle();

    expect(applyBtn.disabled).toBe(true);
    expect(applyBtn.textContent).not.toContain('✓');
    expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i);

    // Hygiene: let the held turn settle before the test ends.
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
  });

  // #473 (Task 2): a file edited between SEND and Apply (the staged body was computed against the OLD
  // text) must not be silently clobbered — detect the drift against a LIVE read, warn, and skip it,
  // while clean files still apply.
  test('drift: a file changed between send and apply is warned + skipped; clean files still apply', async () => {
    // The live workspace read; reassigned (not mutated) to simulate a concurrent edit after SEND.
    let ws: Record<string, string> = { 'orders.koi': 'context Orders {}', 'events.koi': 'context Events {}' };
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* a */ }');
      session.stage('events.koi', 'context Events { /* b */ }');
      say('Two edits.');
    };
    const onApplyChangeSet = vi.fn(
      async (_files: { relPath: string; body: string; isNew: boolean }[]) => ({ failed: [] as string[] }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot(ws), // a LIVE read — currentText reflects concurrent edits at apply time
        onApplyChangeSet,
      }),
    );
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

    // Concurrent edit: the Domain Developer keeps typing in orders.koi while the turn ran — its live
    // text now differs from the snapshot the change set was staged against. events.koi is untouched.
    ws = { ...ws, 'orders.koi': 'context Orders { /* user typed this */ }' };

    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));

    // Only the clean file (events.koi) was written; the drifted one (orders.koi) was skipped.
    const written = onApplyChangeSet.mock.calls[0][0].map((f) => f.relPath);
    expect(written).toEqual(['events.koi']);

    // The drifted row carries a "changed since this was proposed" warning.
    await vi.waitFor(() => {
      const ordersRow = [...container.querySelectorAll('.koi-changeset-file')].find((r) =>
        r.textContent?.includes('orders.koi'),
      )!;
      expect(ordersRow.querySelector('.koi-changeset-drift')?.textContent).toMatch(/changed since/i);
    });
    // …and the status live region announces the skip.
    expect(container.querySelector('.koi-changeset-status')?.textContent).toMatch(/changed since|skipped/i);
  });

  test('drift: every accepted file changed ⇒ nothing is written and Apply stays usable for a fresh review', async () => {
    let ws: Record<string, string> = { 'orders.koi': 'context Orders {}' };
    acp.turn = (session, say) => {
      session.stage('orders.koi', 'context Orders { /* staged */ }');
      say('One edit.');
    };
    const onApplyChangeSet = vi.fn(async () => ({ failed: [] as string[] }));
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot(ws),
        onApplyChangeSet,
      }),
    );
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

    // The only accepted file drifts.
    ws = { 'orders.koi': 'context Orders { /* user edit */ }' };
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() =>
      expect(container.querySelector('.koi-changeset-status')?.textContent).toMatch(/changed since|nothing/i),
    );

    // Nothing was written, Apply is NOT stranded disabled, and the panel is still open (Discard present).
    expect(onApplyChangeSet).not.toHaveBeenCalled();
    expect(applyBtn.disabled).toBe(false);
    expect(applyBtn.textContent).not.toContain('✓');
    expect(container.querySelector('.koi-changeset-discard')).not.toBeNull();
  });

  test('drift edge: a new file whose path now EXISTS is treated as drift (not clobbered)', async () => {
    let ws: Record<string, string> = { 'orders.koi': 'context Orders {}' };
    acp.turn = (session, say) => {
      session.stage('events.koi', 'integration event OrderPlaced {}'); // NEW (absent at send)
      say('New file.');
    };
    const onApplyChangeSet = vi.fn(async () => ({ failed: [] as string[] }));
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot(ws),
        onApplyChangeSet,
      }),
    );
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

    // A file appeared at events.koi since SEND (created by the user / another action) → presence = drift.
    ws = { ...ws, 'events.koi': 'context Events {}' };
    const applyBtn = container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!;
    applyBtn.click();
    await vi.waitFor(() =>
      expect(container.querySelector('.koi-changeset-status')?.textContent).toMatch(/changed since|nothing/i),
    );
    expect(onApplyChangeSet).not.toHaveBeenCalled();
    const eventsRow = [...container.querySelectorAll('.koi-changeset-file')].find((r) =>
      r.textContent?.includes('events.koi'),
    )!;
    expect(eventsRow.querySelector('.koi-changeset-drift')).not.toBeNull();
  });

  // #1132 Task 3: new-file drift is SCOPED to the row's chosen destination root, when the host can
  // supply root info — a same-relPath hit under a DIFFERENT root must not block creating this file
  // under its own root (two roots may each legitimately want their own events.koi).
  describe('new-file drift is scoped by targetRoot when rootOf is available (#1132)', () => {
    test('a same-relPath hit under a DIFFERENT root than the inferred targetRoot is NOT drift', async () => {
      let snapshot: { files: Record<string, string>; displayPath: Record<string, string>; rootOf?: Record<string, string> } = {
        files: { 'file:///wsA/orders.koi': 'context Orders {}' },
        displayPath: { 'file:///wsA/orders.koi': 'orders.koi' },
        rootOf: { 'file:///wsA/orders.koi': 'wsA' },
      };
      acp.turn = (session, say) => {
        session.stage('file:///wsA/orders.koi', 'context Orders { v2 }'); // infers targetRoot wsA
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const onApplyChangeSet = vi.fn(async (_files: { relPath: string }[]) => ({ failed: [] as string[] }));
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          getWorkspaceFiles: () => snapshot,
          onApplyChangeSet,
        }),
      );
      fire(container);
      await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

      // events.koi now exists, but under root B — NOT the new row's target root (wsA).
      snapshot = {
        files: { ...snapshot.files, 'file:///wsB/events.koi': 'context Events {}' },
        displayPath: { ...snapshot.displayPath, 'file:///wsB/events.koi': 'events.koi' },
        rootOf: { ...snapshot.rootOf, 'file:///wsB/events.koi': 'wsB' },
      };

      container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
      await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
      const written = onApplyChangeSet.mock.calls[0][0].map((f: { relPath: string }) => f.relPath);
      expect(written.sort()).toEqual(['events.koi', 'orders.koi']); // neither row skipped as drift
    });

    test('a same-relPath hit under the row’s OWN targetRoot still counts as drift', async () => {
      let snapshot: { files: Record<string, string>; displayPath: Record<string, string>; rootOf?: Record<string, string> } = {
        files: { 'file:///wsA/orders.koi': 'context Orders {}' },
        displayPath: { 'file:///wsA/orders.koi': 'orders.koi' },
        rootOf: { 'file:///wsA/orders.koi': 'wsA' },
      };
      acp.turn = (session, say) => {
        session.stage('file:///wsA/orders.koi', 'context Orders { v2 }'); // infers targetRoot wsA
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const onApplyChangeSet = vi.fn(async (_files: { relPath: string }[]) => ({ failed: [] as string[] }));
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          getWorkspaceFiles: () => snapshot,
          onApplyChangeSet,
        }),
      );
      fire(container);
      await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

      // events.koi now exists UNDER root A — the row's OWN target root.
      snapshot = {
        files: { ...snapshot.files, 'file:///wsA/events.koi': 'context Events {}' },
        displayPath: { ...snapshot.displayPath, 'file:///wsA/events.koi': 'events.koi' },
        rootOf: { ...snapshot.rootOf, 'file:///wsA/events.koi': 'wsA' },
      };

      container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
      await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
      const written = onApplyChangeSet.mock.calls[0][0].map((f: { relPath: string }) => f.relPath);
      expect(written).toEqual(['orders.koi']); // events.koi skipped — drifted under its OWN target root
    });

    test('when the FRESH read carries no rootOf at all, falls back to legacy any-root drift matching', async () => {
      let snapshot: { files: Record<string, string>; displayPath: Record<string, string>; rootOf?: Record<string, string> } = {
        files: { 'file:///wsA/orders.koi': 'context Orders {}' },
        displayPath: { 'file:///wsA/orders.koi': 'orders.koi' },
        rootOf: { 'file:///wsA/orders.koi': 'wsA' },
      };
      acp.turn = (session, say) => {
        session.stage('file:///wsA/orders.koi', 'context Orders { v2 }'); // infers targetRoot wsA
        session.stage('new:events.koi', 'integration event OrderPlaced {}');
        say('Staged.');
      };
      const onApplyChangeSet = vi.fn(async (_files: { relPath: string }[]) => ({ failed: [] as string[] }));
      const container = document.createElement('div');
      createAssistantChat(
        opts(container, {
          getWorkspaceFiles: () => snapshot,
          onApplyChangeSet,
        }),
      );
      fire(container);
      await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());

      // events.koi appears under a DIFFERENT root (wsB), and this time the fresh read at apply time
      // carries NO rootOf at all (the host couldn't supply root info this time) — the legacy any-root
      // check must still catch it, since there's no root info to scope the match by.
      snapshot = {
        files: { ...snapshot.files, 'file:///wsB/events.koi': 'context Events {}' },
        displayPath: { ...snapshot.displayPath, 'file:///wsB/events.koi': 'events.koi' },
        rootOf: undefined,
      };

      container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
      await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));
      const written = onApplyChangeSet.mock.calls[0][0].map((f: { relPath: string }) => f.relPath);
      expect(written).toEqual(['orders.koi']); // events.koi treated as drift via the legacy any-root path
    });
  });

  // #473 (Task 3): both guards active on the same turn driver. A new send supersedes the prior set
  // (across-turn staleness) AND the fresh set skips a file edited since SEND (within-turn staleness) —
  // the two guards cover disjoint windows and coexist.
  test('both guards together: a new send supersedes the first set; the second skips a drifted file', async () => {
    let ws: Record<string, string> = { 'a.koi': 'context A {}', 'b.koi': 'context B {}' };
    let releaseTurn2: (() => void) | null = null;
    let turn = 0;
    acp.turn = async (session, say) => {
      turn++;
      if (turn === 1) {
        session.stage('a.koi', 'context A { /* t1 */ }');
      } else {
        await new Promise<void>((r) => {
          releaseTurn2 = r;
        });
        session.stage('a.koi', 'context A { /* t2 */ }');
        session.stage('b.koi', 'context B { /* t2 */ }');
      }
      say('staged');
    };
    const onApplyChangeSet = vi.fn(
      async (_files: { relPath: string; body: string; isNew: boolean }[]) => ({ failed: [] as string[] }),
    );
    const container = document.createElement('div');
    createAssistantChat(
      opts(container, {
        getWorkspaceFiles: () => wsSnapshot(ws),
        onApplyChangeSet,
      }),
    );

    // Turn 1 stages a change set.
    fire(container);
    await vi.waitFor(() => expect(container.querySelector('.koi-changeset')).not.toBeNull());
    const panel = container.querySelector('.koi-changeset')!;

    // Guard A (across-turn): a second send retires turn 1's set the moment it begins.
    fire(container);
    await vi.waitFor(() => expect(panel.classList.contains('koi-changeset-superseded')).toBe(true));
    expect(panel.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.disabled).toBe(true);
    expect(panel.querySelector('.koi-changeset-status')?.textContent).toMatch(/superseded/i);

    // Turn 2 settles and stages the replacement set (a.koi + b.koi).
    await vi.waitFor(() => expect(releaseTurn2).not.toBeNull());
    releaseTurn2!();
    await vi.waitFor(() => expect(container.querySelectorAll('.koi-changeset-file').length).toBe(2));

    // Guard B (within-turn): a concurrent edit drifts a.koi before turn 2's set is applied.
    ws = { ...ws, 'a.koi': 'context A { /* user edit */ }' };
    container.querySelector<HTMLButtonElement>('.koi-changeset-apply')!.click();
    await vi.waitFor(() => expect(onApplyChangeSet).toHaveBeenCalledTimes(1));

    // The drifted a.koi was skipped; only the clean b.koi was written.
    const written = onApplyChangeSet.mock.calls[0][0].map((f) => f.relPath);
    expect(written).toEqual(['b.koi']);
    await vi.waitFor(() => {
      const aRow = [...container.querySelectorAll('.koi-changeset-file')].find((r) => r.textContent?.includes('a.koi'))!;
      expect(aRow.querySelector('.koi-changeset-drift')).not.toBeNull();
    });
  });
});

// --- workspace switching around send: the transcript and the storage key must travel together --
// The chat slice holds the transcript that syncWorkspace() re-points, while send() persists under a
// key captured at send time. The two must never diverge: a folder switch while the AI rail stayed
// visible (no syncWorkspace call) must not push the new turn onto the OLD folder's transcript or wipe
// the new folder's history, and a syncWorkspace() during an in-flight request must be deferred so the
// finished reply is committed into the send-time workspace's transcript.
describe('workspace switching around send (per-workspace transcript integrity)', () => {
  beforeEach(() => {
    localStorage.clear();
  });
  afterEach(() => {
    localStorage.clear();
  });

  function opts(container: HTMLElement, over: Partial<AssistantPanelOptions> = {}): AssistantPanelOptions {
    return {
      container,
      // A fresh store per constructed panel, so the app-store singleton doesn't leak chat state
      // across tests (the chat slice, not panel closures, holds the transcript since #984).
      store: createAppStore(),
      acp,
      getContext: () => ({ fileName: 'm.koi', source: 'context X {}', diagnostics: [] }),
      onApplyModel: () => {},
      onOpenPrefs: () => {},
      getWorkspaceKey: () => 'ws',
      getSelection: () => null,
      ...over,
    };
  }

  test('a send after an in-place folder switch lands on the NEW workspace transcript (no cross-workspace bleed)', async () => {
    acp.turn = (_session, say) => {
      say('reply');
    };
    // Folder B already has a saved conversation from an earlier session.
    saveChat('B', [
      { role: 'user', content: 'earlier B question' },
      { role: 'assistant', content: 'earlier B answer' },
    ]);
    let key = 'A';
    const container = document.createElement('div');
    createAssistantChat(opts(container, { getWorkspaceKey: () => key }));

    typeSend(container, 'hello from A');
    await vi.waitFor(() => expect(loadChat('A').length).toBe(2));

    // The folder switches IN PLACE while the AI rail stays visible — the host never calls
    // syncWorkspace() — and the user asks a question in the new folder.
    key = 'B';
    typeSend(container, 'hello from B');
    await vi.waitFor(() => expect(loadChat('B').some((m) => m.content === 'reply')).toBe(true));

    // B kept its OWN saved history plus the new turn; A's conversation did not bleed into it…
    expect(loadChat('B').map((m) => m.content)).toEqual([
      'earlier B question',
      'earlier B answer',
      'hello from B',
      'reply',
    ]);
    // …and A's stored transcript is exactly its own turn.
    expect(loadChat('A').map((m) => m.content)).toEqual(['hello from A', 'reply']);
  });

  // After a turn settles, focus must RETURN to the composer so the user can type the next prompt.
  // The trap: finishChatTurn() flips chat.status, but the Composer's `disabled={busy}` re-render is
  // DEFERRED (the store hook flushes async), so a focus() fired right after it would land on a
  // still-disabled textarea and silently no-op. The host must flush the render synchronously first.
  test('after a completed send, focus lands on the ENABLED composer textarea (not a disabled no-op)', async () => {
    acp.turn = (_session, say) => {
      say('reply');
    };
    // Spy on focus() to record the textarea's disabled state AT CALL TIME — asserting the final DOM
    // alone would be false-green, since the deferred re-render enables the textarea soon afterwards.
    const disabledAtFocus: boolean[] = [];
    // Read the base implementation through its DESCRIPTOR — `HTMLElement.prototype.focus` as a bare
    // value is an unbound method read (the very thing unbound-method flags); the explicit `.call(this)`
    // below is what makes detaching it safe here, and the cast restores the type the descriptor erases.
    const origFocus = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'focus')?.value as (
      this: HTMLElement,
    ) => void;
    const focusSpy = vi
      .spyOn(HTMLTextAreaElement.prototype, 'focus')
      .mockImplementation(function (this: HTMLTextAreaElement) {
        disabledAtFocus.push(this.disabled);
        origFocus.call(this);
      });
    try {
      const container = document.createElement('div');
      document.body.append(container); // focus() only takes on connected elements
      createAssistantChat(opts(container));

      typeSend(container, 'hello');
      await vi.waitFor(() => expect(disabledAtFocus.length).toBeGreaterThan(0));

      // The settle-time focus targeted an ENABLED textarea (the re-render was flushed first)…
      expect(disabledAtFocus[disabledAtFocus.length - 1]).toBe(false);
      // …and actually took: the composer owns keyboard focus for the next prompt.
      const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
      expect(input.disabled).toBe(false);
      expect(document.activeElement).toBe(input);
      container.remove();
    } finally {
      focusSpy.mockRestore();
    }
  });

  test('syncWorkspace() mid-stream is deferred: the turn persists under its send-time workspace', async () => {
    saveChat('B', [{ role: 'user', content: 'b history' }]);
    let key = 'A';
    let finish!: () => void;
    acp.turn = async (_session, say) => {
      say('A reply');
      await new Promise<void>((r) => {
        finish = r;
      });
    };
    const container = document.createElement('div');
    const panel = createAssistantChat(opts(container, { getWorkspaceKey: () => key }));

    typeSend(container, 'question in A');
    await vi.waitFor(() => expect(acp.prompts).toHaveLength(1));

    // Mid-stream the folder switches and the AI Chat view is re-shown → the host calls syncWorkspace().
    key = 'B';
    panel.syncWorkspace();

    // The in-flight turn still settles into folder A's transcript, under A's key…
    finish();
    await vi.waitFor(() => expect(loadChat('A').map((m) => m.content)).toEqual(['question in A', 'A reply']));
    // …folder B's stored conversation is untouched by A's turn…
    expect(loadChat('B').map((m) => m.content)).toEqual(['b history']);
    // …and the deferred sync then re-pointed the panel at B's transcript.
    await vi.waitFor(() =>
      expect(container.querySelector('.koi-assistant-transcript')?.textContent).toContain('b history'),
    );
  });
});
