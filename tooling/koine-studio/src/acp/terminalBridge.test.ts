import { describe, it, expect, vi } from 'vitest';
import { createAcpClient } from '@/acp/client';
import { createTerminalBridge } from '@/acp/terminalBridge';
import type { AgentTerminalHost, AgentTerminalRequest } from '@/host/types';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';

const SPEC = { command: 'npx', args: ['agent'], cwd: '/w' };

/** The host's terminal broker, in memory: each terminal "printed" its command line and exited 0. */
function fakeHost() {
  const live = new Map<string, AgentTerminalRequest>();
  let next = 1;
  const host = {
    create: vi.fn(async (req: AgentTerminalRequest) => {
      const id = `term-${next++}`;
      live.set(id, req);
      return id;
    }),
    output: vi.fn(async (id: string) => ({
      output: `${[live.get(id)!.command, ...(live.get(id)!.args ?? [])].join(' ')}\n`,
      truncated: false,
      exitStatus: { exitCode: 0, signal: null },
    })),
    waitForExit: vi.fn(async () => ({ exitCode: 0, signal: null })),
    kill: vi.fn(async (_id: string) => {}),
    release: vi.fn(async (id: string) => {
      live.delete(id);
    }),
  } satisfies AgentTerminalHost;
  return { host, live };
}

/** A client serving terminals through the bridge, where the user approves every `terminal/create`. */
async function setup() {
  const { host, live } = fakeHost();
  const agent = new FakeAcpAgent();
  const client = createAcpClient(agent, {
    terminal: createTerminalBridge(host),
    requestPermission: async () => 'allow_once',
  });
  await client.initialize(SPEC);
  await client.newSession({ cwd: '/w', mcpServers: [] });
  return { host, live, agent, client };
}

describe('createTerminalBridge (#2229)', () => {
  it('terminal/create then terminal/output returns what the child printed', async () => {
    const { agent, host } = await setup();
    const created = await agent.request('terminal/create', { command: 'dotnet', args: ['test'], outputByteLimit: 1000 });
    const { terminalId } = created.result as { terminalId: string };
    expect(host.create).toHaveBeenCalledWith(expect.objectContaining({ command: 'dotnet', args: ['test'], outputByteLimit: 1000 }));

    const out = await agent.request('terminal/output', { terminalId });
    expect(out.result).toEqual({ output: 'dotnet test\n', truncated: false, exitStatus: { exitCode: 0, signal: null } });
    expect((await agent.request('terminal/wait_for_exit', { terminalId })).result).toEqual({ exitCode: 0, signal: null });
  });

  it('a terminal it did not open is refused, never forwarded to the host', async () => {
    const { agent, host } = await setup();
    const res = await agent.request('terminal/output', { terminalId: 'term-99' });
    expect(res.error?.message).toMatch(/unknown terminal/);
    expect(host.output).not.toHaveBeenCalled();
  });

  it('kill keeps the terminal readable; release forgets it', async () => {
    const { agent, host } = await setup();
    const { terminalId } = (await agent.request('terminal/create', { command: 'sleep', args: ['9'] })).result as { terminalId: string };
    await agent.request('terminal/kill', { terminalId });
    expect(host.kill).toHaveBeenCalledWith(terminalId);
    expect((await agent.request('terminal/output', { terminalId })).error).toBeUndefined();

    await agent.request('terminal/release', { terminalId });
    expect(host.release).toHaveBeenCalledWith(terminalId);
    expect((await agent.request('terminal/output', { terminalId })).error?.message).toMatch(/unknown terminal/);
  });

  it.each([
    ['a new session starts', (c: Awaited<ReturnType<typeof setup>>) => c.client.newSession({ cwd: '/w', mcpServers: [] })],
    ['the client closes', (c: Awaited<ReturnType<typeof setup>>) => c.client.close()],
    ['the agent exits', async (c: Awaited<ReturnType<typeof setup>>) => c.agent.die(1)],
  ])('ending the session releases every terminal it opened — when %s', async (_, end) => {
    const ctx = await setup();
    await ctx.agent.request('terminal/create', { command: 'a' });
    await ctx.agent.request('terminal/create', { command: 'b' });
    expect(ctx.live.size).toBe(2);

    await end(ctx);
    await vi.waitFor(() => expect(ctx.live.size).toBe(0));
    expect(ctx.host.release).toHaveBeenCalledTimes(2);
  });
});
