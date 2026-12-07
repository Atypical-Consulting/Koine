import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { PanelHostDeps } from '@/shell/panelHost';

// Mock the five panel constructors so we can assert WHEN each is built (laziness) and that teardown
// disposes only what was built — without spinning up real panels (SDK, PTY broker, settings DOM).
const { handles, ctors } = vi.hoisted(() => {
  const handles = {
    settings: { refresh: vi.fn(), destroy: vi.fn() },
    assistant: { explainSelection: vi.fn() },
    scenario: { refresh: vi.fn() },
    terminal: { applyTheme: vi.fn(), dispose: vi.fn() },
    review: { dispose: vi.fn() },
  };
  const ctors = {
    createSettingsPage: vi.fn(() => handles.settings),
    // Takes its options so the snapshot/apply seam tests (#472 Task 3) can read them back off the call.
    createAssistantChat: vi.fn((_opts: unknown) => handles.assistant),
    createScenarioPanel: vi.fn(() => handles.scenario),
    createTerminalPanel: vi.fn(() => handles.terminal),
    createReviewPanel: vi.fn(() => handles.review),
  };
  return { handles, ctors };
});
vi.mock('@/settings/settingsPage', () => ({ createSettingsPage: ctors.createSettingsPage }));
vi.mock('@/ai/aiPanel', () => ({ createAssistantChat: ctors.createAssistantChat }));
vi.mock('@/scenarios/scenarioPanel', () => ({ createScenarioPanel: ctors.createScenarioPanel }));
vi.mock('@/shell/terminal/terminalPanel', () => ({ createTerminalPanel: ctors.createTerminalPanel }));
vi.mock('@/review/ReviewPanel', () => ({ createReviewPanel: ctors.createReviewPanel }));

const sessionLeave = vi.hoisted(() => vi.fn(async () => {}));
const createCollabSession = vi.hoisted(() =>
  vi.fn(() => ({ getState: () => ({ status: 'idle', participants: [] }), subscribe: () => () => {}, leave: sessionLeave })),
);
vi.mock('@/editor/collab/session', () => ({ createCollabSession }));

import { createPanelHost } from '@/shell/panelHost';
import type { AssistantPanelOptions } from '@/ai/aiPanel';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';
import { createAppStore } from '@/store/index';
import { warmAgentSecrets } from '@/acp/agentEnvSecrets';
import { saveSecret } from '@/ai/secrets';
import { loadSettings, patchSettings } from '@/settings/persistence';

const PANEL_IDS = ['view-assistant', 'view-scenarios', 'panel-terminal', 'panel-review', 'panel-collab', 'settings-page-header', 'settings-page-body'];

const showSettings = vi.fn();
const closeSettings = vi.fn();
function makeDeps(): PanelHostDeps {
  return {
    prefsCallbacks: {} as PanelHostDeps['prefsCallbacks'],
    store: {} as PanelHostDeps['store'],
    settingsCategory: () => undefined,
    showSettings,
    closeSettings,
    getSource: () => '',
    getSelection: () => null,
    diagnosticsFor: () => [],
    workspace: {
      activeUri: () => 'file:///a.koi',
      buffers: new Map(),
      folderRootToken: () => '',
      applyFileEdit: async () => null,
    },
    lsp: {} as PanelHostDeps['lsp'],
    platform: {} as PanelHostDeps['platform'],
    reviewStore: {} as PanelHostDeps['reviewStore'],
    gotoSourceSpan: vi.fn(),
    reviewAuthorName: () => 'You',
    collabEditor: {} as PanelHostDeps['collabEditor'],
  };
}

beforeEach(() => {
  vi.clearAllMocks();
  localStorage.clear();
  document.body.innerHTML = '';
  for (const id of PANEL_IDS) {
    const node = document.createElement('div');
    node.id = id;
    document.body.appendChild(node);
  }
});

describe('panelHost', () => {
  it('builds nothing at construction (every panel is lazy)', () => {
    createPanelHost(makeDeps());
    expect(ctors.createAssistantChat).not.toHaveBeenCalled();
    expect(ctors.createScenarioPanel).not.toHaveBeenCalled();
    expect(ctors.createTerminalPanel).not.toHaveBeenCalled();
    expect(ctors.createReviewPanel).not.toHaveBeenCalled();
    expect(ctors.createSettingsPage).not.toHaveBeenCalled();
  });

  it('builds each panel on first ensure* and reuses it thereafter', () => {
    const host = createPanelHost(makeDeps());

    expect(host.ensureAssistant()).toBe(host.ensureAssistant());
    expect(ctors.createAssistantChat).toHaveBeenCalledTimes(1);

    expect(host.ensureScenarios()).toBe(host.ensureScenarios());
    expect(ctors.createScenarioPanel).toHaveBeenCalledTimes(1);

    expect(host.ensureTerminal()).toBe(host.ensureTerminal());
    expect(ctors.createTerminalPanel).toHaveBeenCalledTimes(1);

    host.ensureReview();
    host.ensureReview();
    expect(ctors.createReviewPanel).toHaveBeenCalledTimes(1);
  });

  it('openSettings records the intent and builds the page lazily, refreshing on re-open', () => {
    const host = createPanelHost(makeDeps());
    host.openSettings('about');
    expect(showSettings).toHaveBeenCalledWith('about');
    expect(ctors.createSettingsPage).toHaveBeenCalledTimes(1);

    host.openSettings();
    expect(ctors.createSettingsPage).toHaveBeenCalledTimes(1); // reused, not rebuilt
    expect(handles.settings.refresh).toHaveBeenCalled();
  });

  it('applyTerminalTheme is a no-op until the terminal exists, then drives it', () => {
    const host = createPanelHost(makeDeps());
    host.applyTerminalTheme();
    expect(handles.terminal.applyTheme).not.toHaveBeenCalled();

    host.ensureTerminal();
    host.applyTerminalTheme();
    expect(handles.terminal.applyTheme).toHaveBeenCalledOnce();
  });

  // #472 Task 3: the snapshot producer keys by the buffer uri (the buffers Map key), so two roots
  // holding the SAME relPath both survive — no collapse — while displayPath carries each key's
  // workspace-relative label for the review UI.
  // #1132 Task 3: the snapshot also carries `rootOf`, mapping each key to its buffer's rootToken —
  // the root-inference/apply-routing seam needs to know which root a staged edit's buffer lives under.
  it('snapshots the workspace keyed by buffer uri with relPath as the display path (#472), plus rootOf per key (#1132)', () => {
    const deps = makeDeps();
    deps.workspace.buffers = new Map([
      ['file:///wsA/model.koi', { relPath: 'model.koi', text: 'context A {}', rootToken: 'mem://wsA' }],
      ['file:///wsB/model.koi', { relPath: 'model.koi', text: 'context B {}', rootToken: 'mem://wsB' }],
    ]);
    const host = createPanelHost(deps);
    host.ensureAssistant();
    const opts = ctors.createAssistantChat.mock.calls[0][0] as {
      getWorkspaceFiles?: () => {
        files: Record<string, string>;
        displayPath: Record<string, string>;
        rootOf: Record<string, string>;
      };
    };
    expect(opts.getWorkspaceFiles!()).toEqual({
      files: { 'file:///wsA/model.koi': 'context A {}', 'file:///wsB/model.koi': 'context B {}' },
      displayPath: { 'file:///wsA/model.koi': 'model.koi', 'file:///wsB/model.koi': 'model.koi' },
      rootOf: { 'file:///wsA/model.koi': 'mem://wsA', 'file:///wsB/model.koi': 'mem://wsB' },
    });
  });

  // #472 Task 3: the change-set apply addresses each write by the staged edit's OPAQUE key (buffer
  // uri, or `new:<relPath>` for a file to create) — never the ambiguous relPath — while the
  // partial-apply failure report speaks the user's language: the DISPLAY relPath.
  it('onApplyChangeSet forwards each staged edit by KEY and reports failures by display relPath (#472)', async () => {
    const deps = makeDeps();
    const applyFileEdit = vi.fn(async (key: string, _body: string) => (key.startsWith('new:') ? null : key));
    deps.workspace.applyFileEdit = applyFileEdit;
    const host = createPanelHost(deps);
    host.ensureAssistant();
    const opts = ctors.createAssistantChat.mock.calls[0][0] as {
      onApplyChangeSet?: (
        files: { key: string; relPath: string; body: string; isNew: boolean }[],
      ) => Promise<{ failed: string[] }>;
    };
    const result = await opts.onApplyChangeSet!([
      { key: 'file:///wsB/model.koi', relPath: 'model.koi', body: 'context B { v2 }', isNew: false },
      { key: 'new:fresh.koi', relPath: 'fresh.koi', body: 'context Fresh {}', isNew: true },
    ]);
    expect(applyFileEdit).toHaveBeenNthCalledWith(1, 'file:///wsB/model.koi', 'context B { v2 }');
    expect(applyFileEdit).toHaveBeenNthCalledWith(2, 'new:fresh.koi', 'context Fresh {}');
    expect(result).toEqual({ failed: ['fresh.koi'] });
  });

  it('dispose tears down only the panels that were built', () => {
    const host = createPanelHost(makeDeps());
    expect(() => host.dispose()).not.toThrow(); // nothing built → safe

    host.ensureTerminal();
    host.ensureReview();
    host.openSettings();
    host.dispose();
    expect(handles.terminal.dispose).toHaveBeenCalled();
    expect(handles.review.dispose).toHaveBeenCalled();
    expect(handles.settings.destroy).toHaveBeenCalled();
  });

  it('ensureCollab renders the desktop-only placeholder on a host that cannot collaborate (#1809)', () => {
    const deps = makeDeps();
    deps.platform = { canCollaborate: false } as PanelHostDeps['platform'];
    const host = createPanelHost(deps);
    host.ensureCollab();
    host.ensureCollab(); // idempotent
    expect(document.getElementById('panel-collab')!.querySelector('.koi-collab-placeholder')).not.toBeNull();
    expect(createCollabSession).not.toHaveBeenCalled();
    host.dispose();
  });

  it('ensureCollab builds a session over the platform transport on a capable host (#1809)', () => {
    const transport = {};
    const deps = makeDeps();
    deps.platform = { canCollaborate: true, createCollabTransport: () => transport } as unknown as PanelHostDeps['platform'];
    const host = createPanelHost(deps);
    host.ensureCollab();
    expect(createCollabSession).toHaveBeenCalledWith(expect.objectContaining({ transport, editor: deps.collabEditor }));
    host.dispose();
    expect(sessionLeave).toHaveBeenCalled();
  });

  it('drives the assistant through an ACP session on a host that can spawn agents, ended on dispose (#2123)', async () => {
    const agent = new FakeAcpAgent();
    const modes = { currentModeId: 'ask', availableModes: [{ id: 'ask', name: 'Ask' }] };
    agent.modes = modes;
    const deps = makeDeps();
    deps.store = createAppStore();
    let root = '';
    deps.workspace.folderRootToken = () => root;
    const acpTerminal = { create: vi.fn(), output: vi.fn(), waitForExit: vi.fn(), kill: vi.fn(), release: vi.fn() };
    deps.platform = {
      createAcpTransport: () => agent,
      acpTerminal,
      mcpEndpoint: async () => null,
      readTextFile: async () => '',
    } as unknown as PanelHostDeps['platform'];
    const host = createPanelHost(deps);
    host.ensureAssistant();
    const { acp } = ctors.createAssistantChat.mock.calls[0][0] as AssistantPanelOptions;
    const turn = { snapshot: { files: {}, displayPath: {} }, signal: new AbortController().signal, onUpdate: () => {} };

    // No folder open → no agent launched; with one, the default agent runs IN that folder.
    await expect(acp.prompt('hi', turn)).rejects.toThrow(/Open a folder/);
    expect(agent.started).toBeNull();
    root = '/w';
    await acp.prompt('hi', turn);
    expect(agent.started).toMatchObject({ command: 'npx', cwd: '/w', label: 'Claude Code' });
    expect(deps.store.getState().chat.agent.modes).toEqual(modes); // the session state reaches the store (#2229)
    // The host's terminal broker is offered to the agent, and the session id is saved for a resume (#2229).
    expect(agent.calls('initialize')[0].params?.clientCapabilities).toMatchObject({ terminal: true });
    const saved = Object.keys(localStorage).filter((k) => k.startsWith('koine.studio.acpSession.'));
    expect(saved.map((k) => localStorage.getItem(k))).toEqual(['sess-1']);

    host.dispose();
    await vi.waitFor(() => expect(agent.stopped).toBe(true));
    expect(deps.store.getState().chat.agent.modes).toBeNull();
  });

  it('a send issued before the boot secret warm resolves still launches with the stored credential (#2229)', async () => {
    const agent = new FakeAcpAgent();
    const deps = makeDeps();
    deps.store = createAppStore();
    deps.workspace.folderRootToken = () => '/w';
    deps.platform = {
      createAcpTransport: () => agent,
      mcpEndpoint: async () => null,
      readTextFile: async () => '',
    } as unknown as PanelHostDeps['platform'];
    const env = [{ name: 'MY_API_KEY', value: '' }];
    patchSettings({ acpCustomAgents: [{ id: 'mine', label: 'Mine', command: 'my-agent', args: [], env }], acpAgent: 'mine' });
    await saveSecret('acpEnv:mine:MY_API_KEY', 'sk-stored');
    void warmAgentSecrets(loadSettings().acpCustomAgents); // as at boot: started, never awaited
    createPanelHost(deps).ensureAssistant();
    const { acp } = ctors.createAssistantChat.mock.calls[0][0] as AssistantPanelOptions;
    const turn = { snapshot: { files: {}, displayPath: {} }, signal: new AbortController().signal, onUpdate: () => {} };
    await acp.prompt('hi', turn);
    expect(agent.started?.env).toEqual([{ name: 'MY_API_KEY', value: 'sk-stored' }]);
  });

  it('on a host that cannot spawn agents a send fails with a clear note, never a raw-LLM fallback (#2229)', async () => {
    const deps = makeDeps();
    deps.workspace.folderRootToken = () => '/w';
    createPanelHost(deps).ensureAssistant();
    const { acp } = ctors.createAssistantChat.mock.calls[0][0] as AssistantPanelOptions;
    const turn = { snapshot: { files: {}, displayPath: {} }, signal: new AbortController().signal, onUpdate: () => {} };
    await expect(acp.prompt('hi', turn)).rejects.toThrow(/cannot run coding agents/);
  });
});
