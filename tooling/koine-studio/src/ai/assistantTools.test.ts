import { describe, expect, test } from 'vitest';
import {
  formatValidate,
  formatMcpValidate,
  normalizeMcpValidate,
  stagedWorkspaceFiles,
  buildDisplayIndex,
} from '@/ai/assistantTools';
import { createEditSession, newFileKey } from '@/ai/editSession';

describe('formatValidate', () => {
  test('reports ok when there are no diagnostics', () => {
    const out = formatValidate([{ uri: 'file:///model.koi', diagnostics: [] }]);
    expect(out).toContain('ok: true');
    expect(out.toLowerCase()).toContain('no diagnostics');
  });

  test('lists errors with 1-based line:col and an ok:false header', () => {
    const out = formatValidate([
      {
        uri: 'file:///model.koi',
        diagnostics: [
          { range: { start: { line: 2, character: 4 }, end: { line: 2, character: 9 } }, severity: 1, code: 'K1', message: 'unknown type Mony' },
          { range: { start: { line: 5, character: 0 }, end: { line: 5, character: 3 } }, severity: 2, code: null, message: 'unused value' },
        ],
      },
    ]);
    expect(out).toContain('ok: false');
    expect(out).toContain('1 error');
    expect(out).toContain('1 warning');
    expect(out).toContain('3:5'); // 0-based 2:4 -> 1-based 3:5
    expect(out).toContain('unknown type Mony');
  });
});

describe('formatMcpValidate', () => {
  test('a clean MCP payload maps byte-for-byte to the browser ok:true string', () => {
    // The desktop koine_validate (MCP ValidateTool) payload must normalize to EXACTLY what the browser
    // formatValidate emits, so a single parseValidationOutcome reads either host (issue #445).
    const out = formatMcpValidate({ ok: true, errorCount: 0, warningCount: 0, diagnostics: [] });
    expect(out).toBe(formatValidate([{ uri: 'file:///model.koi', diagnostics: [] }]));
    expect(out).toBe('ok: true — no diagnostics. The model compiles.');
  });

  test('an error payload maps to the ok:false header with already-1-based line:col lines', () => {
    const out = formatMcpValidate({
      ok: false,
      errorCount: 1,
      warningCount: 1,
      // MCP DiagnosticInfo: string severity, 1-based line/column (NOT remapped, unlike the browser path).
      diagnostics: [
        { severity: 'error', code: 'KOI0201', message: 'unknown type Mony', line: 3, column: 5, endLine: 3, endColumn: 9, file: 'model.koi' },
        { severity: 'warning', code: 'KOI0500', message: 'unused value', line: 6, column: 1, endLine: 6, endColumn: 4, file: 'model.koi' },
      ],
    });
    expect(out).toBe(
      'ok: false — 1 error(s), 1 warning(s):\n- [error] 3:5 unknown type Mony\n- [warning] 6:1 unused value',
    );
  });

  test('a warnings-only payload keeps an ok:false header but reports 0 errors', () => {
    const out = formatMcpValidate({
      ok: true,
      errorCount: 0,
      warningCount: 1,
      diagnostics: [{ severity: 'warning', code: 'KOI0500', message: 'unused value', line: 6, column: 1, endLine: 6, endColumn: 4, file: 'model.koi' }],
    });
    expect(out).toBe('ok: false — 0 error(s), 1 warning(s):\n- [warning] 6:1 unused value');
  });
});

describe('normalizeMcpValidate', () => {
  test('parses the raw MCP JSON into the browser ok: string', () => {
    const raw = JSON.stringify({ ok: true, errorCount: 0, warningCount: 0, diagnostics: [] });
    expect(normalizeMcpValidate(raw)).toBe('ok: true — no diagnostics. The model compiles.');
  });

  test('fails closed on non-JSON text (returns it unchanged → not-parsing)', () => {
    const err = 'Error: the Koine MCP server is not available.';
    expect(normalizeMcpValidate(err)).toBe(err);
  });

  test('fails closed on a JSON value of an unexpected shape', () => {
    expect(normalizeMcpValidate('{"unexpected":true}')).toBe('{"unexpected":true}');
    expect(normalizeMcpValidate('42')).toBe('42');
  });
});

// buildDisplayIndex is memoized per session state (#1135): rebuilt only when the session's version()
// moves (a successful stage()/clear()), not on every call.
describe('buildDisplayIndex — memoized per session version (#1135)', () => {
  test('two calls with no mutation in between return the SAME index object', () => {
    const session = createEditSession({ 'a.koi': 'context A {}' });
    const first = buildDisplayIndex(session);
    const second = buildDisplayIndex(session);
    expect(second).toBe(first);
  });

  test('staging a new file busts the cache: the fresh index includes it', () => {
    const session = createEditSession({ 'a.koi': 'context A {}' });
    const before = buildDisplayIndex(session);

    session.stage(newFileKey('b.koi'), 'context B {}');

    const after = buildDisplayIndex(session);
    expect(after).not.toBe(before);
    expect([...after.displayFor.values()]).toEqual(['a.koi', 'b.koi']);
  });

  test('staging a colliding relPath refreshes the @n disambiguation', () => {
    const session = createEditSession(
      { 'mem://a/model.koi': 'context A {}' },
      { 'mem://a/model.koi': 'model.koi' },
    );
    const before = buildDisplayIndex(session);
    expect(before.ambiguous.size).toBe(0);

    session.stage('new:model.koi', 'context B {}');

    const after = buildDisplayIndex(session);
    expect(after).not.toBe(before);
    // Both colliding keys — the original and the newly-staged one — get disambiguated once the
    // collision exists; neither displays bare anymore.
    expect(after.ambiguous.get('model.koi')).toEqual(['model.koi@1', 'model.koi@2']);
  });

  test('clear() invalidates the cache', () => {
    const session = createEditSession({ 'a.koi': 'context A {}' });
    session.stage('b.koi', 'context B {}');
    const before = buildDisplayIndex(session);

    session.clear();

    const after = buildDisplayIndex(session);
    expect(after).not.toBe(before);
    expect(after.displayFor.size).toBe(1);
  });
});

// The ONE derivation both hosts' staged-workspace validation envelopes consume (#472): every session
// file as { display, text }, labelled by the SAME disambiguated display paths the change-set review uses
// (buildDisplayIndex) — unique by construction, so an envelope never carries duplicate uris/paths
// (Koine.Wasm's DiagnoseWorkspace throws on a duplicate Uri) and diagnostics name files with the
// labels the model and the review use.
describe('stagedWorkspaceFiles', () => {
  test('colliding relPaths across roots yield DISTINCT display labels, in session.list() order', () => {
    const session = createEditSession(
      { 'mem://a/model.koi': 'context A {}', 'mem://b/model.koi': 'context B {}' },
      { 'mem://a/model.koi': 'model.koi', 'mem://b/model.koi': 'model.koi' },
    );
    expect(stagedWorkspaceFiles(session)).toEqual([
      { display: 'model.koi@1', text: 'context A {}' },
      { display: 'model.koi@2', text: 'context B {}' },
    ]);
  });

  test('unique relPaths keep their bare labels, and staged bodies read through', () => {
    const session = createEditSession({ 'a.koi': 'context A {}', 'b.koi': 'context B {}' });
    session.stage('a.koi', 'context A2 {}');
    expect(stagedWorkspaceFiles(session)).toEqual([
      { display: 'a.koi', text: 'context A2 {}' },
      { display: 'b.koi', text: 'context B {}' },
    ]);
  });

  test('a brand-new staged file contributes its minted relPath, never its new: key', () => {
    const session = createEditSession(
      { 'mem://a/model.koi': 'context A {}' },
      { 'mem://a/model.koi': 'model.koi' },
    );
    session.stage(newFileKey('events.koi'), 'context E {}');
    expect(stagedWorkspaceFiles(session)).toEqual([
      { display: 'model.koi', text: 'context A {}' },
      { display: 'events.koi', text: 'context E {}' },
    ]);
  });
});
