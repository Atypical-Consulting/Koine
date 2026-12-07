// @vitest-environment happy-dom
// The assistant panel driving an ACP agent session (#2123): stream → transcript, stop → session/cancel,
// fs writes → the change-set review, permission requests → the PermissionPrompt.
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { createAcpChat } from '@/acp/acpChat';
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

function setup(onPrompt: (agent: FakeAcpAgent, params: Record<string, unknown>) => Promise<string | void>) {
  const container = document.createElement('div');
  document.body.appendChild(container);
  const store = createAppStore();
  const agents: FakeAcpAgent[] = [];
  const acp = createAcpChat({
    createTransport: () => {
      const a = new FakeAcpAgent();
      a.onPrompt = (params) => onPrompt(a, params);
      agents.push(a);
      return a;
    },
    agentSpec: () => ({ command: 'npx', args: ['agent'], cwd: '/w' }),
    mcpEndpoint: async () => null,
    readFile: async () => '',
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
    getWorkspaceKey: () => 'ws',
    getUseTools: () => false,
    getConstrainGrammar: () => false,
    getWorkspaceFiles: () => ({ files: { [URI]: 'context Billing {}' }, displayPath: { [URI]: 'billing.koi' }, rootOf: { [URI]: '/w' } }),
  };
  createAssistantChat(opts);
  return { container, store, agents };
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
