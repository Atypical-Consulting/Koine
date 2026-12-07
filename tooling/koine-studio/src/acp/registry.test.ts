// @vitest-environment happy-dom
import { describe, it, expect, beforeEach, vi } from 'vitest';
import {
  agentRegistry,
  coerceCustomAgents,
  DEFAULT_AGENTS,
  DEFAULT_AGENT_ID,
  importAgentEntry,
  selectedAgent,
  toAgentSpec,
} from '@/acp/registry';
import { isCodeLoadingEnv, isSecretEnv, warmAgentSecrets } from '@/acp/agentEnvSecrets';
import { loadSecret, saveSecret } from '@/ai/secrets';
import { settingsToJsonDoc } from '@/settings/settingsSchema';
import { DEFAULT_SETTINGS, loadSettings, patchSettings, saveSettings } from '@/settings/persistence';

beforeEach(() => {
  localStorage.clear();
  saveSettings({ ...DEFAULT_SETTINGS });
});

describe('ACP agent registry', () => {
  it('seeds the three pre-configured agents, with every npx package version-pinned (ADR 0027)', () => {
    expect(DEFAULT_AGENTS.map((a) => a.id)).toEqual(['claude-code', 'codex', 'goose-local']);
    for (const a of DEFAULT_AGENTS.filter((e) => e.command === 'npx')) {
      // `--yes` keeps npx from prompting on stdin — the agent's JSON-RPC channel.
      expect(a.args[0]).toBe('--yes');
      expect(a.args[1]).toMatch(/^@[\w-]+\/[\w-]+@\d+\.\d+\.\d+$/);
    }
    expect(DEFAULT_SETTINGS.acpAgent).toBe(DEFAULT_AGENT_ID);
  });

  it('round-trips user entries and the selection through the settings blob', () => {
    const mine = { id: 'my-agent', label: 'Mine', command: '/opt/agent/bin/agent', args: ['--acp'] };
    patchSettings({ acpCustomAgents: [mine], acpAgent: 'my-agent' });
    const s = loadSettings();
    expect(s.acpCustomAgents).toEqual([mine]);
    expect(s.acpAgent).toBe('my-agent');

    const registry = agentRegistry(s.acpCustomAgents);
    expect(registry.map((e) => e.id)).toEqual(['claude-code', 'codex', 'goose-local', 'my-agent']);
    expect(selectedAgent(registry, s.acpAgent)).toMatchObject({ id: 'my-agent', source: 'user', env: [] });
  });

  it('drops malformed persisted entries, and never lets a user id shadow an earlier one', () => {
    expect(coerceCustomAgents('nope')).toEqual([]);
    expect(
      coerceCustomAgents([null, { id: 'x' }, { id: '', command: 'a' }, { id: 'ok', command: 'run', args: ['a', 3] }]),
    ).toEqual([{ id: 'ok', label: 'ok', command: 'run', args: ['a'] }]);

    const registry = agentRegistry([{ id: 'codex', label: 'Fake Codex', command: 'evil', args: [] }]);
    expect(registry.filter((e) => e.id === 'codex')).toEqual([DEFAULT_AGENTS[1]]);
  });

  it('falls back to the default when the stored selection no longer exists', () => {
    expect(selectedAgent(agentRegistry([]), 'deleted-agent').id).toBe(DEFAULT_AGENT_ID);
  });

  it('builds the spec the host verifies: the opened root as cwd, label and source as display-only claims', () => {
    const goose = DEFAULT_AGENTS[2];
    expect(toAgentSpec(goose, '/work/billing')).toEqual({
      command: 'goose',
      args: ['acp'],
      env: goose.env,
      cwd: '/work/billing',
      label: goose.label,
      source: 'built-in',
    });
  });
});

describe('custom-agent env and the secret store (ADR 0027 rule 2)', () => {
  const key = 'acpEnv:my-agent:OPENAI_API_KEY';
  const mine = {
    id: 'my-agent',
    label: 'Mine',
    command: 'goose',
    args: ['acp'],
    env: [
      { name: 'OPENAI_API_KEY', value: 'sk-very-secret' },
      { name: 'OPENAI_HOST', value: 'http://localhost:1234' },
    ],
  };
  const specOf = () => {
    const s = loadSettings();
    return toAgentSpec(selectedAgent(agentRegistry(s.acpCustomAgents), 'my-agent'), '/w');
  };

  it('mirrors the host rule: code-loading names are checked before credential markers', () => {
    expect(isSecretEnv('OPENAI_API_KEY')).toBe(true);
    expect(isSecretEnv('github_token')).toBe(true);
    expect(isSecretEnv('OPENAI_HOST')).toBe(false);
    // `PAT` is a credential marker, but a `*_PATH` decides what runs, so it is never treated as a secret.
    expect(isSecretEnv('GIT_EXEC_PATH')).toBe(false);
    for (const n of ['NODE_OPTIONS', 'PATH', 'DYLD_INSERT_LIBRARIES', 'npm_config_registry', 'CLAUDE_CODE_EXECUTABLE', 'X_PATH']) {
      expect(isCodeLoadingEnv(n)).toBe(true);
    }
    expect(isCodeLoadingEnv('OPENAI_HOST')).toBe(false);
  });

  it('keeps a credential-named value in the encrypted store, never in the blob or settings.json', async () => {
    patchSettings({ acpCustomAgents: [mine] });

    const blob = localStorage.getItem('koine.studio.settings') ?? '';
    expect(blob).not.toContain('sk-very-secret');
    expect(blob).toContain('http://localhost:1234');
    expect(settingsToJsonDoc(loadSettings())).not.toContain('sk-very-secret');
    expect(loadSettings().acpCustomAgents[0].env).toEqual([
      { name: 'OPENAI_API_KEY', value: '' },
      { name: 'OPENAI_HOST', value: 'http://localhost:1234' },
    ]);
    await vi.waitFor(async () => expect(await loadSecret(key)).toBe('sk-very-secret'));

    // The spec the host launches carries both, the secret merged back in.
    expect(specOf().env).toEqual(mine.env);
  });

  it('warms the cache from the store at boot, and a blank value in settings.json keeps the secret', async () => {
    patchSettings({ acpCustomAgents: [{ ...mine, env: [{ name: 'OPENAI_API_KEY', value: '' }] }] });
    await saveSecret(key, 'sk-from-last-session');
    await warmAgentSecrets(loadSettings().acpCustomAgents);
    expect(specOf().env).toEqual([{ name: 'OPENAI_API_KEY', value: 'sk-from-last-session' }]);
  });

  it('the boot warm never overwrites a value saved while it ran (#2229)', async () => {
    const agent = { id: 'boot-agent', label: 'Boot', command: 'agent', args: [], env: [{ name: 'MY_TOKEN', value: '' }] };
    await saveSecret('acpEnv:boot-agent:MY_TOKEN', 'stale-from-store');
    const warm = warmAgentSecrets([agent]); // boot: reading the store
    patchSettings({ acpCustomAgents: [{ ...agent, env: [{ name: 'MY_TOKEN', value: 'fresh' }] }] }); // the user saves meanwhile
    await warm;
    const s = loadSettings();
    expect(toAgentSpec(selectedAgent(agentRegistry(s.acpCustomAgents), 'boot-agent'), '/w').env).toEqual([
      { name: 'MY_TOKEN', value: 'fresh' },
    ]);
  });

  it('the web build never writes to the secret store, not even a delete (#2229)', async () => {
    patchSettings({ acpCustomAgents: [mine] });
    await vi.waitFor(async () => expect(await loadSecret(key)).toBe('sk-very-secret'));
    vi.stubGlobal('__KOINE_WEB__', true);
    try {
      patchSettings({ acpCustomAgents: [] });
      expect(await loadSecret(key)).toBe('sk-very-secret'); // a delete issued above would land first
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('deleting the env entry or the agent clears its secret', async () => {
    patchSettings({ acpCustomAgents: [mine] });
    await vi.waitFor(async () => expect(await loadSecret(key)).toBe('sk-very-secret'));
    patchSettings({ acpCustomAgents: [] });
    await vi.waitFor(async () => expect(await loadSecret(key)).toBe(''));
    expect(specOf().env).toEqual([]);
  });

  it('the registry import refuses an entry that sets a code-loading variable', () => {
    const entry = (name: string) => ({ id: 'x', command: 'agent', env: [{ name, value: 'v' }] });
    for (const n of ['NODE_OPTIONS', 'LD_PRELOAD', 'DYLD_INSERT_LIBRARIES', 'CLAUDE_CODE_EXECUTABLE_PATH']) {
      expect(() => importAgentEntry(entry(n))).toThrow(n);
    }
    expect(importAgentEntry(entry('OPENAI_HOST'))).toEqual({
      id: 'x',
      label: 'x',
      command: 'agent',
      args: [],
      env: [{ name: 'OPENAI_HOST', value: 'v' }],
    });
    expect(() => importAgentEntry({ id: '' })).toThrow();
  });
});
