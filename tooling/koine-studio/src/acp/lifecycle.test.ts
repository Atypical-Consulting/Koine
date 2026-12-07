// @vitest-environment happy-dom
// Session resumption (`session/load`) and the agent-failure paths of the handshake (#2229): a load
// replays the agent's history into the transcript instead of the local copy (never both), and an agent
// that fails or never answers `initialize` ends the turn with an error rather than a spinner.
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { createAcpChat, type AcpChatDeps } from '@/acp/acpChat';
import { createAcpClient } from '@/acp/client';
import { replayedMessages } from '@/acp/sessionUpdate';
import { createAssistantChat } from '@/ai/aiPanel';
import type { AgentSpec } from '@/host/types';
import { loadAcpSession, loadChat, saveAcpSession, saveChat } from '@/settings/persistence';
import { createAppStore } from '@/store/index';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';

const SPEC: AgentSpec = { command: 'npx', args: ['agent'], cwd: '/w' };
const URI = 'file:///w/billing.koi';
const SNAPSHOT = { files: { [URI]: 'context Billing {}' }, displayPath: { [URI]: 'billing.koi' }, rootOf: { [URI]: '/w' } };
const text = (t: string) => ({ type: 'text', text: t });
const REPLAY = [
  { sessionUpdate: 'user_message_chunk', content: text('Add an ') },
  { sessionUpdate: 'user_message_chunk', content: text('Invoice') },
  { sessionUpdate: 'agent_thought_chunk', content: text('thinking') },
  { sessionUpdate: 'agent_message_chunk', content: text('Done.') },
  { sessionUpdate: 'tool_call', toolCallId: 't1', title: 'validate', status: 'completed' },
  { sessionUpdate: 'user_message_chunk', content: text('Thanks') },
  { sessionUpdate: 'agent_message_chunk', content: text('Welcome') },
];
const HISTORY = [
  { role: 'user', content: 'Add an Invoice' },
  { role: 'assistant', content: 'Done.', offerApply: false },
  { role: 'user', content: 'Thanks' },
  { role: 'assistant', content: 'Welcome', offerApply: false },
];

/** The agent each launch gets; `configure` scripts it. */
function launcher(configure: (a: FakeAcpAgent) => void = () => {}) {
  const agents: FakeAcpAgent[] = [];
  const createTransport = () => {
    const a = new FakeAcpAgent();
    configure(a);
    agents.push(a);
    return a;
  };
  return { agents, createTransport };
}

function chatOver(over: Partial<AcpChatDeps>) {
  return createAcpChat({
    createTransport: () => new FakeAcpAgent(),
    agentSpec: () => SPEC,
    mcpEndpoint: async () => null,
    readFile: async () => '',
    ...over,
  });
}

const turn = (onHistory = vi.fn()) => ({ snapshot: SNAPSHOT, signal: new AbortController().signal, onUpdate: vi.fn(), onHistory });

beforeEach(() => localStorage.clear());
afterEach(() => {
  document.body.innerHTML = '';
});

describe('replayedMessages', () => {
  test('folds a replay into user/assistant turns: chunks merge, reasoning and tool cards stay live-only', () => {
    expect(replayedMessages(REPLAY as never)).toEqual(HISTORY);
  });
});

describe('AcpClient.loadSession', () => {
  test('is refused unless the agent declared loadSession', async () => {
    const agent = new FakeAcpAgent();
    const client = createAcpClient(agent);
    await client.initialize(SPEC);
    await expect(client.loadSession({ sessionId: 's', cwd: '/w', mcpServers: [] })).rejects.toThrow(/loadSession/);
    expect(agent.calls('session/load')).toHaveLength(0);
  });

  test('collects the replay, opens the session, then relays the replay as session updates', async () => {
    const agent = new FakeAcpAgent();
    agent.agentCapabilities = { loadSession: true };
    agent.replay = REPLAY;
    const order: string[] = [];
    const client = createAcpClient(agent, {
      onSessionStart: () => order.push('start'),
      onSessionUpdate: (u) => order.push(u.sessionUpdate),
    });
    await client.initialize(SPEC);
    const replay = await client.loadSession({ sessionId: 'old', cwd: '/w', mcpServers: [] });
    expect(replay).toEqual(REPLAY);
    expect(client.sessionId).toBe('old');
    expect(order).toEqual(['start', ...REPLAY.map((u) => u.sessionUpdate)]);
  });
});

describe('createAcpChat resumption', () => {
  test('a relaunch loads the saved session instead of opening a new one, and hands back its history', async () => {
    const saved = new Map<string, string | null>();
    const sessions = { load: (k: string) => saved.get(k) ?? null, save: (k: string, id: string | null) => void saved.set(k, id) };
    const first = launcher((a) => (a.agentCapabilities = { loadSession: true }));
    await chatOver({ ...first, sessions }).prompt('hi', turn());
    expect([...saved.values()]).toEqual(['sess-1']);

    // A new app session: a fresh driver, a fresh agent.
    const second = launcher((a) => {
      a.agentCapabilities = { loadSession: true };
      a.replay = REPLAY;
    });
    const onHistory = vi.fn();
    await chatOver({ ...second, sessions }).prompt('again', turn(onHistory));
    expect(second.agents[0].calls('session/new')).toHaveLength(0);
    expect(second.agents[0].calls('session/load')[0].params).toMatchObject({ sessionId: 'sess-1', cwd: '/w' });
    expect(onHistory).toHaveBeenCalledWith(HISTORY);
    expect(second.agents[0].calls('session/prompt')[0].params).toMatchObject({ sessionId: 'sess-1' });
  });

  test('falls back to session/new when the load fails, or the agent cannot load', async () => {
    const sessions = { load: () => 'gone', save: vi.fn() };
    const failing = launcher((a) => {
      a.agentCapabilities = { loadSession: true };
      a.loadFails = true;
    });
    const onHistory = vi.fn();
    await chatOver({ ...failing, sessions }).prompt('hi', turn(onHistory));
    expect(failing.agents[0].calls('session/new')).toHaveLength(1);
    expect(sessions.save).toHaveBeenLastCalledWith(expect.any(String), 'sess-1');
    expect(onHistory).not.toHaveBeenCalled();

    const unable = launcher();
    await chatOver({ ...unable, sessions }).prompt('hi', turn());
    expect(unable.agents[0].calls('session/load')).toHaveLength(0);
    expect(unable.agents[0].calls('session/new')).toHaveLength(1);
  });

  test('clear() forgets the saved session, so the next launch starts fresh', async () => {
    const sessions = { load: vi.fn(() => 'sess-1'), save: vi.fn() };
    await chatOver({ sessions }).clear();
    expect(sessions.save).toHaveBeenCalledWith(expect.any(String), null);
  });

  test('clear() forgets the session of the agent it talked to, even once another agent is selected', async () => {
    const saved = new Map<string, string | null>();
    const sessions = { load: (k: string) => saved.get(k) ?? null, save: (k: string, id: string | null) => void saved.set(k, id) };
    let spec: AgentSpec = SPEC;
    const chat = chatOver({ ...launcher((a) => (a.agentCapabilities = { loadSession: true })), sessions, agentSpec: () => spec });
    await chat.prompt('hi', turn());
    spec = { ...SPEC, args: ['other-agent'] };
    await chat.clear();
    expect([...saved.values()].filter(Boolean)).toEqual([]);
  });
});

describe('createAcpChat handshake failures', () => {
  /** A host whose `start` (consent dialog + spawn, a first-run download) takes `ms`. */
  const slowStart = (a: FakeAcpAgent, ms: number) => {
    a.start = async (spec) => {
      await new Promise((r) => setTimeout(r, ms));
      a.started = spec;
    };
  };

  test('an agent that never answers initialize fails the turn after the timeout, and is stopped', async () => {
    const silent = launcher((a) => {
      a.initialize = 'never';
      slowStart(a, 60);
    });
    const chat = chatOver({ ...silent, handshakeTimeoutMs: 20 });
    await expect(chat.prompt('hi', turn())).rejects.toThrow(/did not answer initialize within/);
    expect(silent.agents[0].started).not.toBeNull(); // timed from the started process, not the dialog
    expect(silent.agents[0].stopped).toBe(true);
  });

  test('the timeout never counts the host’s start: a consent dialog read slowly still connects', async () => {
    const slow = launcher((a) => slowStart(a, 60));
    await chatOver({ ...slow, handshakeTimeoutMs: 20 }).prompt('hi', turn());
    expect(slow.agents[0].calls('session/prompt')).toHaveLength(1);
  });

  test('a failed initialize fails the turn with the agent’s reason, and the next prompt relaunches', async () => {
    let fail = true;
    const agents = launcher((a) => {
      if (fail) a.initialize = 'fail';
    });
    const chat = chatOver(agents);
    await expect(chat.prompt('hi', turn())).rejects.toThrow(/could not start.*unsupported protocol version/);
    expect(agents.agents[0].stopped).toBe(true);
    fail = false;
    await chat.prompt('hi', turn());
    expect(agents.agents).toHaveLength(2);
  });
});

describe('assistant panel lifecycle', () => {
  function panel(configure: (a: FakeAcpAgent) => void, handshakeTimeoutMs?: number) {
    const container = document.createElement('div');
    document.body.appendChild(container);
    const store = createAppStore();
    const { agents, createTransport } = launcher(configure);
    const acp = chatOver({ createTransport, handshakeTimeoutMs, sessions: { load: loadAcpSession, save: saveAcpSession } });
    createAssistantChat({
      container,
      store,
      acp,
      getContext: () => ({ fileName: 'billing.koi', source: '', diagnostics: [] }),
      getSelection: () => null,
      onOpenPrefs: () => {},
      getWorkspaceKey: () => 'ws',
      getWorkspaceFiles: () => SNAPSHOT,
    });
    const send = (prompt: string) => {
      const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
      input.value = prompt;
      input.dispatchEvent(new Event('input'));
      container.querySelector<HTMLButtonElement>('.koi-assistant-send')!.click();
    };
    return { container, store, agents, send };
  }

  test('a resumed session replaces the local transcript with its replay — no turn is duplicated', async () => {
    // The previous app session persisted both the transcript and the session id.
    saveChat('ws', [{ role: 'user', content: 'Add an Invoice' }, { role: 'assistant', content: 'Done.' }]);
    saveAcpSession(JSON.stringify([SPEC.cwd, SPEC.command, SPEC.args]), 'sess-1');
    const { store, send } = panel((a) => {
      a.agentCapabilities = { loadSession: true };
      a.replay = REPLAY;
      a.onPrompt = async () => a.update({ sessionUpdate: 'agent_message_chunk', content: text('Next!') });
    });
    send('Next');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('idle'));
    expect(store.getState().chat.messages.map((m) => m.content)).toEqual([
      'Add an Invoice', 'Done.', 'Thanks', 'Welcome', 'Next', 'Next!',
    ]);
    expect(loadChat('ws').map((m) => m.content)).toEqual(['Add an Invoice', 'Done.', 'Thanks', 'Welcome', 'Next', 'Next!']);
  });

  test('an agent that never answers initialize ends in an error notice, not a spinner', async () => {
    const { container, store, agents, send } = panel((a) => (a.initialize = 'never'), 20);
    send('hi');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('error'));
    // The panel's own text, verbatim — never behind a generic "Request failed: " prefix.
    expect(container.querySelector('.koi-msg-error')?.textContent).toBe(
      'The agent could not start: it did not answer initialize within 0.02s',
    );
    expect(container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!.disabled).toBe(false);
    expect(agents[0].stopped).toBe(true);
  });

  test('a failed initialize ends in an error notice naming the agent’s reason', async () => {
    const { container, store, send } = panel((a) => (a.initialize = 'fail'));
    send('hi');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('error'));
    expect(container.querySelector('.koi-msg-error')?.textContent).toMatch(/^The agent could not start: .*unsupported protocol version/);
  });

  test('Clear conversation ends the session for good: the next send opens a new one, never loads the old', async () => {
    const { container, store, agents, send } = panel((a) => (a.agentCapabilities = { loadSession: true }));
    send('one');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('idle'));
    expect(agents[0].calls('session/new')).toHaveLength(1);
    container.querySelector<HTMLButtonElement>('.koi-assistant-clear')!.click();
    send('two');
    await vi.waitFor(() => expect(agents[1]?.calls('session/prompt')).toHaveLength(1));
    expect(agents[1].calls('session/load')).toHaveLength(0);
    expect(agents[1].calls('session/new')).toHaveLength(1);
  });
});
