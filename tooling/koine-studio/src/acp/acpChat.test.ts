import { describe, it, expect, vi } from 'vitest';
import { createAcpChat, type AcpChatDeps } from '@/acp/acpChat';
import type { AgentSpec } from '@/host/types';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';

const SPEC: AgentSpec = { command: 'npx', args: ['agent'], cwd: '/w' };
const URI = 'file:///w/billing.koi';
const SNAPSHOT = { files: { [URI]: 'context Billing {}' }, displayPath: { [URI]: 'billing.koi' }, rootOf: { [URI]: '/w' } };

function setup(over: Partial<AcpChatDeps> = {}, onPrompt?: FakeAcpAgent['onPrompt']) {
  const agents: FakeAcpAgent[] = [];
  let spec: AgentSpec | null = SPEC;
  const chat = createAcpChat({
    createTransport: () => {
      const a = new FakeAcpAgent();
      a.agentCapabilities = { mcpCapabilities: { http: true } };
      if (onPrompt) a.onPrompt = onPrompt;
      agents.push(a);
      return a;
    },
    agentSpec: () => spec,
    mcpEndpoint: async () => ({ url: 'http://127.0.0.1:8123/mcp', fallback: false }),
    readFile: async () => '',
    ...over,
  });
  const turn = (onUpdate = vi.fn()) => ({ snapshot: SNAPSHOT, signal: new AbortController().signal, onUpdate });
  return { chat, agents, turn, setSpec: (s: AgentSpec | null) => (spec = s) };
}

describe('createAcpChat', () => {
  it('starts the agent on the first prompt and hands it Koine’s MCP server at session/new', async () => {
    const { chat, agents, turn } = setup();
    await chat.prompt('hi', turn());

    expect(agents).toHaveLength(1);
    expect(agents[0].started).toEqual(SPEC);
    expect(agents[0].calls('session/new')[0].params).toEqual({
      cwd: '/w',
      mcpServers: [{ type: 'http', name: 'koine', url: 'http://127.0.0.1:8123/mcp', headers: [] }],
    });
  });

  it('reuses the session across turns, and restarts the agent when the selected agent changes', async () => {
    const { chat, agents, turn, setSpec } = setup();
    await chat.prompt('one', turn());
    await chat.prompt('two', turn());
    expect(agents).toHaveLength(1);
    expect(agents[0].calls('session/prompt')).toHaveLength(2);

    setSpec({ ...SPEC, args: ['other-agent'] });
    await chat.prompt('three', turn());
    expect(agents[0].stopped).toBe(true);
    expect(agents).toHaveLength(2);
  });

  it('streams every session/update of the turn to onUpdate', async () => {
    const { chat, agents, turn } = setup({}, async () => {
      agents[0].update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Hello' } });
    });
    const onUpdate = vi.fn();
    await chat.prompt('hi', turn(onUpdate));
    expect(onUpdate).toHaveBeenCalledWith({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Hello' } });
  });

  it('an fs write during the turn stages into the returned session; outside a root it is refused', async () => {
    let refused: unknown;
    const { chat, agents, turn } = setup({}, async () => {
      await agents[0].request('fs/write_text_file', { path: '/w/billing.koi', content: 'context Billing { v2 }' });
      refused = (await agents[0].request('fs/write_text_file', { path: '/etc/x.koi', content: 'x' })).error;
    });
    const edits = await chat.prompt('edit', turn());

    expect(agents[0].calls('initialize')[0].params?.clientCapabilities).toMatchObject({
      fs: { readTextFile: true, writeTextFile: true },
      terminal: false,
    });
    expect(edits.staged()).toEqual([{ key: URI, relPath: 'billing.koi', body: 'context Billing { v2 }', isNew: false }]);
    expect((refused as { message?: unknown } | undefined)?.message).toMatch(/outside/);
  });

  it('an fs write arriving after the turn resolved is refused — there is no review to land it in', async () => {
    const { chat, agents, turn } = setup();
    const edits = await chat.prompt('hi', turn());
    const late = await agents[0].request('fs/write_text_file', { path: '/w/billing.koi', content: 'late' });
    expect(late.error?.message).toMatch(/no turn is in flight/);
    expect(edits.staged()).toEqual([]);
  });

  it('refuses to start without an opened folder, and a dead agent is replaced on the next prompt', async () => {
    const { chat, agents, turn, setSpec } = setup();
    setSpec(null);
    await expect(chat.prompt('hi', turn())).rejects.toThrow(/Open a folder/);
    expect(agents).toHaveLength(0);

    setSpec(SPEC);
    await chat.prompt('hi', turn());
    agents[0].die(1);
    await chat.prompt('again', turn());
    expect(agents).toHaveLength(2);
  });

  it('Stop works while the agent is still starting: the turn rejects and the half-started agent is stopped', async () => {
    const silent = new FakeAcpAgent();
    silent.send = async () => {}; // an agent that never answers initialize
    const { chat, turn } = setup({ createTransport: () => silent });
    const aborter = new AbortController();
    const pending = chat.prompt('hi', { ...turn(), signal: aborter.signal });
    await vi.waitFor(() => expect(silent.started).not.toBeNull());
    aborter.abort();
    await expect(pending).rejects.toThrow(/stopped/);
    expect(silent.stopped).toBe(true);
  });

  it('serves terminal/* through the host broker, asking the turn’s permission handler per create (#2229)', async () => {
    const terminal = {
      create: vi.fn(async () => 'term-1'),
      output: vi.fn(async () => ({ output: 'ok\n', truncated: false })),
      waitForExit: vi.fn(async () => ({ exitCode: 0 })),
      kill: vi.fn(async () => {}),
      release: vi.fn(async () => {}),
    };
    let output: unknown;
    const { chat, agents, turn } = setup({ terminal }, async () => {
      const { terminalId } = (await agents[0].request('terminal/create', { command: 'ls' })).result as { terminalId: string };
      output = (await agents[0].request('terminal/output', { terminalId })).result;
    });
    await chat.prompt('run', { ...turn(), requestPermission: async () => 'allow_once' });

    expect(agents[0].calls('initialize')[0].params?.clientCapabilities).toMatchObject({ terminal: true });
    expect(output).toEqual({ output: 'ok\n', truncated: false });
    await chat.close();
    expect(terminal.release).toHaveBeenCalledWith('term-1');
  });

  it('close() stops the agent', async () => {
    const { chat, agents, turn } = setup();
    await chat.prompt('hi', turn());
    await chat.close();
    expect(agents[0].stopped).toBe(true);
  });

  it('relays session-scoped updates, resets session state on start and close, and sets the mode (#2229)', async () => {
    const MODES = { currentModeId: 'ask', availableModes: [{ id: 'ask', name: 'Ask' }, { id: 'code', name: 'Code' }] };
    const onSessionUpdate = vi.fn();
    const onSessionReset = vi.fn();
    const agents: FakeAcpAgent[] = [];
    const { chat, turn } = setup({
      onSessionUpdate,
      onSessionReset,
      createTransport: () => {
        const a = new FakeAcpAgent();
        a.modes = MODES;
        agents.push(a);
        return a;
      },
    });
    await chat.prompt('hi', turn());
    expect(onSessionReset).toHaveBeenLastCalledWith(MODES);

    agents[0].update({ sessionUpdate: 'available_commands_update', availableCommands: [] });
    await vi.waitFor(() => expect(onSessionUpdate).toHaveBeenCalledOnce());

    await chat.setMode('code');
    expect(agents[0].calls('session/set_mode')[0].params).toEqual({ sessionId: 'sess-1', modeId: 'code' });
    expect(onSessionUpdate).toHaveBeenLastCalledWith({ sessionUpdate: 'current_mode_update', currentModeId: 'code' });

    await chat.close();
    expect(onSessionReset).toHaveBeenLastCalledWith(null);
  });
});
