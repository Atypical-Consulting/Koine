// The ACP agent registry (#1970 Task 7, ADR 0022 + ADR 0027).
//
// An agent is a configuration row: three built-in seeds plus whatever the user adds in settings.json
// (`ai.customAgents`). User entries are additive — the defaults are seeds, not a whitelist.
//
// Nothing here is a trust decision. The registry lives in webview-writable localStorage, so the Rust
// host treats every entry the same, whatever its `source` claims: it resolves the command itself and
// asks in a native dialog before the first launch of each exact command line in each workspace (ADR
// 0027). This module only builds the spec the host is asked to run.
//
// Two rules from ADR 0027 shape the data:
//   - The built-in package names are VERSION-PINNED. A floating name would let a pin approve whatever
//     npm serves on the day; with a version, upgrading Studio changes the fingerprint and prompts again.
//     `--yes` stops npx from prompting on stdin, which is the agent's JSON-RPC channel.
//   - Secret env values belong in the encrypted secret store, never the plaintext settings blob. A user
//     entry's credential-named values are moved there on save (`agentEnvSecrets.ts`) and merged back
//     only into the launch spec. The built-in seeds' env holds no secret.
import type { AgentSpec } from '@/host/types';
import { isCodeLoadingEnv, resolveAgentEnv } from '@/acp/agentEnvSecrets';

export interface AgentEnvVar {
  name: string;
  value: string;
}

/** A user-added agent, as persisted in settings (`ai.customAgents`). */
export interface CustomAgent {
  id: string;
  label: string;
  command: string;
  args: string[];
  /** Credential-named values are blank here: the value lives in the encrypted secret store. */
  env?: AgentEnvVar[];
}

/** One launchable registry row. */
export interface AgentEntry extends CustomAgent {
  env: AgentEnvVar[];
  source: 'built-in' | 'user';
}

export const DEFAULT_AGENT_ID = 'claude-code';

export const DEFAULT_AGENTS: readonly AgentEntry[] = [
  {
    id: 'claude-code',
    label: 'Claude Code',
    command: 'npx',
    args: ['--yes', '@agentclientprotocol/claude-agent-acp@0.115.0'],
    env: [],
    source: 'built-in',
  },
  {
    id: 'codex',
    label: 'Codex',
    command: 'npx',
    args: ['--yes', '@agentclientprotocol/codex-acp@2.13.0'],
    env: [],
    source: 'built-in',
  },
  {
    id: 'goose-local',
    label: 'Goose (local model via LM Studio)',
    command: 'goose',
    args: ['acp'],
    env: [
      { name: 'GOOSE_PROVIDER', value: 'openai' },
      { name: 'OPENAI_HOST', value: 'http://localhost:1234' },
    ],
    source: 'built-in',
  },
];

/** Validate the persisted `acpCustomAgents` value: anything malformed is dropped, never repaired. */
export function coerceCustomAgents(v: unknown): CustomAgent[] {
  if (!Array.isArray(v)) return [];
  const isText = (x: unknown): x is string => typeof x === 'string' && x.trim().length > 0;
  return v.flatMap((e): CustomAgent[] => {
    if (typeof e !== 'object' || e === null) return [];
    const { id, label, command, args, env } = e as Record<string, unknown>;
    if (!isText(id) || !isText(command)) return [];
    const argv = Array.isArray(args) ? args.filter((a): a is string => typeof a === 'string') : [];
    const entry: CustomAgent = { id, label: isText(label) ? label : id, command, args: argv };
    if (Array.isArray(env)) {
      entry.env = env.flatMap((v): AgentEnvVar[] => {
        const { name, value } = (v ?? {}) as Record<string, unknown>;
        return isText(name) && typeof value === 'string' ? [{ name, value }] : [];
      });
    }
    return [entry];
  });
}

/** Validate one entry offered by a registry import. Throws when it is malformed or sets a variable that
 *  changes which code runs (ADR 0027 rules 3 and 5; hygiene only — the host flags these regardless). */
export function importAgentEntry(v: unknown): CustomAgent {
  const [entry] = coerceCustomAgents([v]);
  if (!entry) throw new Error('Not an agent entry: an id and a command are required.');
  const refused = (entry.env ?? []).filter((e) => isCodeLoadingEnv(e.name)).map((e) => e.name);
  if (refused.length) throw new Error(`Refused agent "${entry.id}": it sets ${refused.join(', ')}, which changes the code it runs.`);
  return entry;
}

/** The full registry: the built-in seeds, then the user's entries. A user id that repeats an earlier
 *  one is skipped, so the picker never shows two rows that select the same thing. */
export function agentRegistry(custom: readonly CustomAgent[]): AgentEntry[] {
  const out: AgentEntry[] = [...DEFAULT_AGENTS];
  for (const c of custom) {
    if (out.some((e) => e.id === c.id)) continue;
    out.push({ ...c, args: [...c.args], env: (c.env ?? []).map((e) => ({ ...e })), source: 'user' });
  }
  return out;
}

/** The selected entry, falling back to the default when the stored id no longer exists. */
export function selectedAgent(registry: readonly AgentEntry[], id: string): AgentEntry {
  return registry.find((e) => e.id === id) ?? registry.find((e) => e.id === DEFAULT_AGENT_ID) ?? registry[0];
}

/** The spec the host is asked to launch. `cwd` is the opened workspace root the host will verify. */
export function toAgentSpec(entry: AgentEntry, cwd: string): AgentSpec {
  return {
    command: entry.command,
    args: [...entry.args],
    env: resolveAgentEnv(entry.id, entry.env),
    cwd,
    label: entry.label,
    source: entry.source,
  };
}
