import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render } from '@testing-library/preact';
import {
  capabilityState,
  loadExtensionGrants,
  saveExtensionGrants,
  toGrant,
  ungrantedCapabilities,
  type CapabilityDeclaration,
} from '@/extensions/capabilities';
import { CapabilityList, type CapabilityListExtension } from '@/extensions/CapabilityList';

const readModels: CapabilityDeclaration = {
  kind: 'fs:read',
  paths: ['models/**/*.koi'],
  description: 'reads your models',
};
const fetchSchemas: CapabilityDeclaration = {
  kind: 'net:fetch',
  hosts: ['schemas.example.com'],
};

const ext = (id: string, capabilities: CapabilityDeclaration[] = []): CapabilityListExtension => ({
  id,
  name: id,
  author: 'Acme Corp',
  capabilities,
});

const withRationale = (rationale: string) => ext('acme', [{ ...readModels, description: rationale }]);

describe('capabilityState (three tiers, default-deny)', () => {
  it('declares nothing → no special access', () => {
    expect(capabilityState(ext('plain'), [])).toBe('no-access');
  });

  it('declared and every one granted → granted', () => {
    expect(capabilityState(ext('a', [readModels]), [toGrant(readModels)])).toBe('granted');
  });

  it('declared but not granted → needs approval, listing exactly the ungranted ones', () => {
    const manifest = ext('a', [readModels, fetchSchemas]);
    expect(capabilityState(manifest, [toGrant(readModels)])).toBe('needs-approval');
    expect(ungrantedCapabilities(manifest, [toGrant(readModels)])).toEqual([fetchSchemas]);
  });

  it('treats a missing process:exec args as [] (like the C# ProcessExec)', () => {
    const exec: CapabilityDeclaration = { kind: 'process:exec', command: 'npx' };
    expect(capabilityState(ext('a', [exec]), [{ kind: 'process:exec', command: 'npx', args: [] }])).toBe('granted');
  });

  it('fails closed: an unscoped, stray-field or wildcard declaration is never granted, even by an equal grant', () => {
    const bad: CapabilityDeclaration[] = [
      { kind: 'fs:read' },
      { kind: 'fs:read', paths: ['**'] },
      { kind: 'net:fetch', hosts: ['* *'] },
      { kind: 'process:exec', command: 'node', paths: ['x'] },
      { kind: 'process:exec', command: '  ' },
    ];
    for (const c of bad) {
      expect(capabilityState(ext('a', [c]), [toGrant(c)])).toBe('needs-approval');
    }
  });

  it('a grant with a different scope does not cover the declaration', () => {
    expect(capabilityState(ext('a', [readModels]), [{ kind: 'fs:read', paths: ['models/a.koi'] }])).toBe(
      'needs-approval',
    );
  });
});

describe('grant persistence (per extension, Studio settings)', () => {
  beforeEach(() => localStorage.clear());

  it('persists grants per extension id, so granting A leaves B needing approval', () => {
    saveExtensionGrants('ext-a', [toGrant(readModels)]);

    const grants = loadExtensionGrants();
    expect(capabilityState(ext('ext-a', [readModels]), grants['ext-a'] ?? [])).toBe('granted');
    expect(capabilityState(ext('ext-b', [readModels]), grants['ext-b'] ?? [])).toBe('needs-approval');
  });

  it('revoking forgets only that extension', () => {
    saveExtensionGrants('ext-a', [toGrant(readModels)]);
    saveExtensionGrants('ext-b', [toGrant(fetchSchemas)]);
    saveExtensionGrants('ext-a', null);

    expect(loadExtensionGrants()).toEqual({
      'ext-b': [toGrant(fetchSchemas)],
    });
  });

  it('drops malformed persisted grants instead of trusting them', () => {
    localStorage.setItem(
      'koine.studio.extensionGrants',
      JSON.stringify({
        good: [toGrant(readModels)],
        bad: [{ kind: 'everything' }],
        junk: 'x',
      }),
    );

    expect(loadExtensionGrants()).toEqual({
      good: [toGrant(readModels)],
      bad: [],
    });
  });
});

describe('<CapabilityList />', () => {
  it('shows "Runs with no special access" for an extension that declares nothing', () => {
    const { container } = render(<CapabilityList extension={ext('plain')} />);
    expect(container.textContent).toContain('Runs with no special access');
  });

  it('shows the capability list when everything is granted', () => {
    const { container } = render(<CapabilityList extension={ext('a', [readModels])} grants={[toGrant(readModels)]} />);
    expect(container.querySelector('[data-state="granted"]')).not.toBeNull();
    expect(container.textContent).toContain('Read files: models/**/*.koi');
  });

  it('asks for approval, attributes the rationale to the author, and approves on click', () => {
    let approved = false;
    const { container, getByRole } = render(
      <CapabilityList extension={ext('a', [readModels])} onApprove={() => (approved = true)} />,
    );
    expect(container.textContent).toContain('Needs your approval');
    expect(container.textContent).toContain('Acme Corp says');
    fireEvent.click(getByRole('button'));
    expect(approved).toBe(true);
  });

  it('escapes an author-supplied rationale instead of rendering markup', () => {
    const { container } = render(<CapabilityList extension={withRationale('<img src=x onerror=alert(1)>')} />);
    expect(container.querySelector('img')).toBeNull();
    expect(container.textContent).toContain('<img src=x onerror=alert(1)>');
  });
});
