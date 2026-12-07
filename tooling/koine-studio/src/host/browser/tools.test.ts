import { describe, expect, test, vi } from 'vitest';

// Mock the WASM loader so the validation is testable without booting the .NET runtime. The export is
// a spy that returns canned JSON in the camelCase shape CompilerInterop emits.
const api = vi.hoisted(() => ({
  DiagnoseWorkspace: vi.fn<(f: string) => string>(),
}));
vi.mock('@/host/browser/wasm', () => ({ loadWasmApi: () => Promise.resolve(api) }));

import { validateStagedWorkspace } from '@/host/browser/tools';
import { createEditSession, newFileKey } from '@/ai/editSession';

describe('validateStagedWorkspace', () => {
  test('validates the WHOLE staged workspace once (turn-scoped, issue #474)', async () => {
    api.DiagnoseWorkspace.mockClear(); // the shared spy accumulates across tests — isolate this count
    api.DiagnoseWorkspace.mockReturnValue(JSON.stringify([{ uri: 'file:///a.koi', diagnostics: [] }]));
    const session = createEditSession({ 'a.koi': 'context A {}', 'b.koi': 'context B {}' });

    session.stage('a.koi', 'context A2 {}');
    const out = await validateStagedWorkspace(session);

    // The validate call carried the FULL staged workspace: every relPath the session knows, with the
    // staged body for the written file (a.koi) and the initial body for the untouched one (b.koi).
    expect(api.DiagnoseWorkspace).toHaveBeenCalledTimes(1);
    const sentFiles = JSON.parse(api.DiagnoseWorkspace.mock.calls[0][0]) as { uri: string; text: string }[];
    expect(sentFiles).toEqual([
      { uri: 'file:///a.koi', text: 'context A2 {}' },
      { uri: 'file:///b.koi', text: 'context B {}' },
    ]);
    expect(out).toContain('ok: true');
  });

  test('labels the envelope by relPath, not by opaque session key (#472)', async () => {
    api.DiagnoseWorkspace.mockClear();
    api.DiagnoseWorkspace.mockReturnValue(JSON.stringify([{ uri: 'file:///model.koi', diagnostics: [] }]));
    // A uri-keyed session (multi-root, #472) plus a brand-new file staged under a `new:`-prefixed key:
    // the envelope must carry each file's RELPATH label, never the key.
    const session = createEditSession({ 'mem://a/model.koi': 'context A {}' }, { 'mem://a/model.koi': 'model.koi' });
    session.stage(newFileKey('events.koi'), 'context E {}');

    await validateStagedWorkspace(session);
    const sentFiles = JSON.parse(api.DiagnoseWorkspace.mock.calls[0][0]) as { uri: string; text: string }[];
    expect(sentFiles).toEqual([
      { uri: 'file:///model.koi', text: 'context A {}' },
      { uri: 'file:///events.koi', text: 'context E {}' },
    ]);
  });

  test('disambiguates colliding relPaths — two DISTINCT envelope uris (#472)', async () => {
    api.DiagnoseWorkspace.mockClear();
    api.DiagnoseWorkspace.mockReturnValue(JSON.stringify([{ uri: 'file:///model.koi@1', diagnostics: [] }]));
    // Two roots hold the SAME relPath: labelling both entries `file:///model.koi` would send duplicate
    // uris, which Koine.Wasm's DiagnoseWorkspace rejects (files.ToDictionary(f => f.Uri) throws) — so
    // every multi-root staged validation would crash into a "(validation failed)" diagnostic. The
    // envelope must carry the disambiguated display paths instead.
    const session = createEditSession(
      { 'file:///wsA/model.koi': 'context A {}', 'file:///wsB/model.koi': 'context B {}' },
      { 'file:///wsA/model.koi': 'model.koi', 'file:///wsB/model.koi': 'model.koi' },
    );
    await validateStagedWorkspace(session);
    const sentFiles = JSON.parse(api.DiagnoseWorkspace.mock.calls[0][0]) as { uri: string; text: string }[];
    expect(sentFiles).toEqual([
      { uri: 'file:///model.koi@1', text: 'context A {}' },
      { uri: 'file:///model.koi@2', text: 'context B {}' },
    ]);
  });
});
