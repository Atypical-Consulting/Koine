import { describe, expect, it } from 'vitest';
import {
  NO_CONTRIBUTIONS,
  installedContributions,
  mergeContributions,
  withContributions,
  type ContributedSet,
  type ExtensionContributionSet,
} from '@/extensions/contributions';
import type { FieldDef } from '@/settings/settingsSchema';

const builtIns: ExtensionContributionSet = {
  ...NO_CONTRIBUTIONS,
  settings: [
    { runtimeKey: 'theme', group: 'appearance', docKey: 'theme' },
    { runtimeKey: 'fontSize', group: 'editor', docKey: 'fontSize' },
  ],
  themes: [{ id: 'dark', label: 'Dark' }],
};

// An extension-contributed setting: the runtime key is the extension's own namespaced key, which the
// built-in `Settings` type cannot name — hence the cast (a real loader lands with the Stage 3 gallery).
const acmeSetting = { runtimeKey: 'acme.compactMode', group: 'appearance', docKey: 'acme.compactMode' } as unknown as FieldDef;

const acmeContributions: ContributedSet = {
  extensionId: 'acme',
  enabled: true,
  contributes: {
    settings: [acmeSetting],
    themes: [{ id: 'acme-dark', label: 'Acme Dark' }],
    commands: [{ id: 'ext:acme.check', cat: 'action', title: 'Acme: Check', cmdId: 'check' }],
  },
};

describe('mergeContributions', () => {
  it('appends contributed settings after built-ins and preserves built-in order', () => {
    const merged = mergeContributions(builtIns, [acmeContributions]);
    expect(merged.settings.slice(0, builtIns.settings.length)).toEqual(builtIns.settings);
    expect(merged.settings.at(-1)?.docKey).toBe('acme.compactMode');
  });

  it('drops every contribution of a disabled extension', () => {
    const merged = mergeContributions(builtIns, [{ ...acmeContributions, enabled: false }]);
    expect(merged).toEqual(builtIns);
  });

  it('orders contributions by extension id, whatever order they were installed in', () => {
    const zeta: ContributedSet = { extensionId: 'zeta', enabled: true, contributes: { themes: [{ id: 'zeta', label: 'Zeta' }] } };
    const merged = mergeContributions(builtIns, [zeta, acmeContributions]);
    expect(merged.themes.map((t) => t.id)).toEqual(['dark', 'acme-dark', 'zeta']);
  });

  it('is additive only: a kind an extension does not contribute is untouched', () => {
    const merged = mergeContributions(builtIns, [acmeContributions]);
    expect(merged.mcpServers).toEqual([]);
    expect(merged.commands.map((c) => c.cmdId)).toEqual(['check']);
  });

  it('cannot shadow a built-in or an earlier extension: a colliding id is dropped', () => {
    const shadow: ContributedSet = {
      extensionId: 'zeta',
      enabled: true,
      contributes: { themes: [{ id: 'dark', label: 'Not dark' }, { id: 'acme-dark', label: 'Again' }] },
    };
    const merged = mergeContributions(builtIns, [shadow, acmeContributions]);
    expect(merged.themes).toEqual([
      { id: 'dark', label: 'Dark' },
      { id: 'acme-dark', label: 'Acme Dark' },
    ]);
  });

  it('does not mutate the built-ins', () => {
    const before = structuredClone(builtIns);
    mergeContributions(builtIns, [acmeContributions]);
    expect(builtIns).toEqual(before);
  });
});

describe('withContributions', () => {
  it('returns the built-ins unchanged while nothing is installed (Stage 0 has no installer)', () => {
    expect(installedContributions()).toEqual([]);
    expect(withContributions('settings', builtIns.settings)).toEqual(builtIns.settings);
  });
});
