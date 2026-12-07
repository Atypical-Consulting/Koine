// @vitest-environment happy-dom
// The assistant panel driving an ACP agent session (#2123): stream → transcript, stop → session/cancel,
// fs writes → the change-set review, permission requests → the PermissionPrompt.
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { createAcpChat } from '@/acp/acpChat';
import { applyAgentUpdate } from '@/acp/sessionUpdate';
import { createAssistantChat, type AssistantPanelOptions } from '@/ai/aiPanel';
import { runAssistant } from '@/ai/ai';
import { createAppStore } from '@/store/index';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';

vi.mock('@/ai/ai', async (orig) => ({
  ...(await orig<typeof import('@/ai/ai')>()),
  runAssistant: vi.fn(async () => 'raw LLM reply'),
}));

const URI = 'file:///w/billing.koi';
const text = (t: string) => ({ type: 'text', text: t });

function setup(
  onPrompt: (agent: FakeAcpAgent, params: Record<string, unknown>) => Promise<string | void>,
  workspaceKey: () => string = () => 'ws',
  configure: (agent: FakeAcpAgent) => void = () => {},
) {
  const container = document.createElement('div');
  document.body.appendChild(container);
  const store = createAppStore();
  const agents: FakeAcpAgent[] = [];
  const acp = createAcpChat({
    createTransport: () => {
      const a = new FakeAcpAgent();
      a.onPrompt = (params) => onPrompt(a, params);
      configure(a);
      agents.push(a);
      return a;
    },
    agentSpec: () => ({ command: 'npx', args: ['agent'], cwd: '/w' }),
    mcpEndpoint: async () => null,
    readFile: () => Promise.reject(new Error('ENOENT')), // nothing on disk beyond the open buffers
    // As panelHost wires them (#2229).
    onSessionUpdate: (u) => store.getState().updateChatAgent((a) => applyAgentUpdate(a, u)),
    onSessionReset: (modes) => store.getState().updateChatAgent(() => ({ commands: [], modes })),
  });
  const opts: AssistantPanelOptions = {
    container,
    store,
    acp,
    getProvider: () => 'anthropic',
    getBaseUrl: () => '',
    getApiKey: () => '', // an agent session needs no LLM key
    getModel: () => '',
    getContext: () => ({ fileName: 'billing.koi', source: '', diagnostics: [] }),
    getSelection: () => null,
    onApplyModel: () => {},
    onOpenPrefs: () => {},
    getWorkspaceKey: workspaceKey,
    getUseTools: () => false,
    getConstrainGrammar: () => false,
    getWorkspaceFiles: () => ({ files: { [URI]: 'context Billing {}' }, displayPath: { [URI]: 'billing.koi' }, rootOf: { [URI]: '/w' } }),
  };
  const panel = createAssistantChat(opts);
  return { container, store, agents, panel };
}

function send(container: HTMLElement, prompt: string): void {
  const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
  input.value = prompt;
  input.dispatchEvent(new Event('input'));
  container.querySelector<HTMLButtonElement>('.koi-assistant-send')!.click();
}

beforeEach(() => localStorage.clear());
afterEach(() => {
  document.body.innerHTML = '';
  vi.mocked(runAssistant).mockClear();
});

describe('assistant panel over an ACP session', () => {
  test('a live plan renders as one checklist that each plan update replaces; commands and modes reach the composer (#2229)', async () => {
    let release!: () => void;
    const entry = (content: string, status: string) => ({ content, status, priority: 'medium' });
    const { container, agents } = setup(
      async (agent) => {
        agent.update({ sessionUpdate: 'plan', entries: [entry('Read the model', 'in_progress')] });
        agent.update({ sessionUpdate: 'plan', entries: [entry('Read the model', 'completed'), entry('Validate', 'pending')] });
        await new Promise<void>((r) => (release = r));
      },
      undefined,
      (a) => {
        a.modes = { currentModeId: 'ask', availableModes: [{ id: 'ask', name: 'Ask' }, { id: 'code', name: 'Code' }] };
        a.updatesAfterNewSession = [{ sessionUpdate: 'available_commands_update', availableCommands: [{ name: 'review', description: 'Review' }] }];
      },
    );
    send(container, 'hi');
    await vi.waitFor(() => expect(container.querySelectorAll('.koi-agent-plan li')).toHaveLength(2));
    release();
    await vi.waitFor(() => expect(container.querySelector('.koi-agent-plan')).toBeNull()); // left with the turn

    const select = container.querySelector<HTMLSelectElement>('select.koi-assistant-mode')!;
    expect(select.value).toBe('ask');
    select.value = 'code';
    select.dispatchEvent(new Event('change'));
    await vi.waitFor(() => expect(select.value).toBe('code'));
    expect(agents[0].calls('session/set_mode')[0].params).toEqual({ sessionId: 'sess-1', modeId: 'code' });

    const input = container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')!;
    input.value = '/';
    input.dispatchEvent(new Event('input'));
    await vi.waitFor(() => expect(container.querySelector('[role="option"]')?.textContent).toContain('/review'));
  });

  test('streams the reply and the reasoning as separate channels, and commits the reply', async () => {
    let release!: () => void;
    const { container, store } = setup(async (agent) => {
      agent.update({ sessionUpdate: 'agent_thought_chunk', content: text('Planning…') });
      agent.update({ sessionUpdate: 'agent_message_chunk', content: text('Hello from the agent') });
      await new Promise<void>((r) => (release = r));
    });
    send(container, 'hi');

    await vi.waitFor(() => expect(container.querySelector('.koi-msg-thought')?.textContent).toBe('Planning…'));
    expect(container.querySelector('.koi-msg-assistant')?.textContent).toBe('Hello from the agent');
    release();
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('idle'));
    expect(store.getState().chat.messages.map((m) => [m.role, m.content])).toEqual([
      ['user', 'hi'],
      ['assistant', 'Hello from the agent'],
    ]);
    expect(container.querySelector('.koi-msg-thought')).toBeNull(); // reasoning is never committed
    expect(runAssistant).not.toHaveBeenCalled(); // the raw-LLM path is not involved
  });

  test('stop sends session/cancel for the live session and settles the turn as stopped', async () => {
    const { container, store, agents } = setup(async (agent) => {
      agent.update({ sessionUpdate: 'agent_message_chunk', content: text('Partial answer') });
      await vi.waitFor(() => expect(agent.calls('session/cancel')).toHaveLength(1));
      return 'cancelled';
    });
    send(container, 'long task');
    await vi.waitFor(() => expect(container.querySelector('.koi-msg-assistant')?.textContent).toBe('Partial answer'));

    container.querySelector<HTMLButtonElement>('.koi-assistant-stop')!.click();

    await vi.waitFor(() => expect(store.getState().chat.status).not.toBe('streaming'));
    expect(agents[0].calls('session/cancel')[0].params).toEqual({ sessionId: 'sess-1' });
    // The partial is kept, marked as stopped — the same settle as a stopped raw-LLM stream.
    expect(store.getState().chat.messages.at(-1)).toMatchObject({ role: 'assistant', content: 'Partial answer' });
    await vi.waitFor(() => expect(container.querySelector('.koi-assistant-stopped')).not.toBeNull());
  });

  test("an agent's fs writes land in the change-set review — a new file under its own root — not on disk", async () => {
    const { container, store } = setup(async (agent) => {
      // Only a new file: no existing-file edit to infer a root from, so the key's own root must win.
      await agent.request('fs/write_text_file', { path: '/w/sub/orders.koi', content: 'context Orders {}' });
      agent.update({ sessionUpdate: 'agent_message_chunk', content: text('Added a file.') });
    });
    send(container, 'edit');
    await vi.waitFor(() => expect(store.getState().chat.changeSet).not.toBeNull());
    const rows = store.getState().chat.changeSet!.files.map((f) => ({ key: f.key, isNew: f.isNew, targetRoot: f.targetRoot, before: f.before }));
    expect(rows).toEqual([{ key: 'new-in:%2Fw:sub/orders.koi', isNew: true, targetRoot: '/w', before: '' }]);
    expect(store.getState().chat.messages.at(-1)?.content).toBe('Added a file.');
  });

  test("an agent's login failure is shown as the agent's error, not as a missing API key", async () => {
    const { container } = setup(async () => {
      throw new Error('never reached');
    });
    // Fail the handshake the way an agent that needs a login does.
    const agentError = new Error('Authentication required');
    vi.spyOn(FakeAcpAgent.prototype, 'start').mockRejectedValueOnce(agentError);
    send(container, 'hi');
    await vi.waitFor(() => expect(container.querySelector('.koi-msg-error')?.textContent).toMatch(/Authentication required/));
    expect(container.textContent).not.toMatch(/API key/);
  });

  test('a dead agent fails the turn with its exit code instead of hanging', async () => {
    const { container, store } = setup(async (agent) => {
      agent.die(137);
      await new Promise(() => {}); // never answers
    });
    send(container, 'hi');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('error'));
    expect(container.querySelector('.koi-msg-error')?.textContent).toMatch(/exited with code 137/);
  });
});

const PERMISSION = {
  toolCall: { toolCallId: 'call-1', title: 'Run the tests', kind: 'execute' },
  options: [
    { optionId: 'yes', name: 'Allow once', kind: 'allow_once' },
    { optionId: 'no', name: 'Reject', kind: 'reject_once' },
  ],
};

describe('permission prompts during an ACP turn (ADR 0027 rule 4)', () => {
  test("renders the agent's options verbatim, and the chosen one answers the agent", async () => {
    let answer: unknown;
    const { container } = setup(async (agent) => {
      answer = (await agent.request('session/request_permission', PERMISSION)).result;
    });
    send(container, 'run tests');

    await vi.waitFor(() => expect(container.querySelector('.koi-acp-permission')).not.toBeNull());
    const buttons = [...container.querySelectorAll<HTMLButtonElement>('.koi-acp-permission-options button')];
    expect(buttons.map((b) => b.textContent)).toEqual(['Allow once · allow_once', 'Reject · reject_once', 'Dismiss']);
    buttons[0].click();

    await vi.waitFor(() => expect(answer).toEqual({ outcome: { outcome: 'selected', optionId: 'yes' } }));
    expect(container.querySelector('.koi-acp-permission')).toBeNull(); // unmounted once answered
  });

  test('stopping the turn answers an open prompt `cancelled` and removes it', async () => {
    let answer: unknown;
    const { container, store } = setup(async (agent) => {
      answer = (await agent.request('session/request_permission', PERMISSION)).result;
      return 'cancelled';
    });
    send(container, 'run tests');
    await vi.waitFor(() => expect(container.querySelector('.koi-acp-permission')).not.toBeNull());

    container.querySelector<HTMLButtonElement>('.koi-assistant-stop')!.click();

    await vi.waitFor(() => expect(answer).toEqual({ outcome: { outcome: 'cancelled' } }));
    expect(container.querySelector('.koi-acp-permission')).toBeNull();
    await vi.waitFor(() => expect(store.getState().chat.status).not.toBe('streaming'));
  });

  test('switching the workspace away ends the agent session', async () => {
    let key = 'ws-a';
    const { container, store, agents, panel } = setup(async () => {}, () => key);
    send(container, 'hi');
    await vi.waitFor(() => expect(store.getState().chat.status).toBe('idle'));

    key = 'ws-b';
    panel.syncWorkspace();
    await vi.waitFor(() => expect(agents[0].stopped).toBe(true));
  });
});
