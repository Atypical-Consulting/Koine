// The ACP `terminal/*` client methods over the host's agent-terminal broker (#2229, ADR 0027 rule 4).
//
// The host does the running — no shell, the agent's own rule-3 launch checks, output bounded and
// truncated from the start — so this side only keeps the ids it opened. An id it did not open is
// refused rather than forwarded, and `releaseAll` (session end, client close, agent exit) releases
// every one: an abandoned session cannot leave a command running. The host also kills them all when
// the agent stops, so a frontend that forgets cannot leak a process either.
//
// The per-create permission prompt is the client's (`client.ts`), before anything reaches here.
import type { AcpTerminal } from '@/acp/client';
import type { AgentTerminalHost } from '@/host/types';

export function createTerminalBridge(host: AgentTerminalHost): AcpTerminal {
  const open = new Set<string>();
  const owned = (id: string): string => {
    if (!open.has(id)) throw new Error(`unknown terminal ${id}`);
    return id;
  };
  return {
    async create({ command, args, env, cwd, outputByteLimit }) {
      const id = await host.create({ command, args, env, cwd, outputByteLimit });
      open.add(id);
      return id;
    },
    output: async (id) => host.output(owned(id)),
    waitForExit: async (id) => host.waitForExit(owned(id)),
    kill: async (id) => host.kill(owned(id)),
    async release(id) {
      open.delete(owned(id));
      await host.release(id);
    },
    async releaseAll() {
      const ids = [...open];
      open.clear();
      await Promise.all(ids.map((id) => host.release(id).catch(() => {})));
    },
  };
}
