// @vitest-environment happy-dom
import { describe, it, expect, beforeEach } from 'vitest';
import {
  agentRegistry,
  coerceCustomAgents,
  DEFAULT_AGENTS,
  DEFAULT_AGENT_ID,
  selectedAgent,
  toAgentSpec,
} from '@/acp/registry';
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
