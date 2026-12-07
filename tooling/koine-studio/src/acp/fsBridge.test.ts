import { describe, it, expect, vi } from 'vitest';
import { createFsBridge } from '@/acp/fsBridge';
import { createEditSession, newFileKeyInRoot } from '@/ai/editSession';

const URI = 'file:///w/billing.koi';

function setup() {
  const workspace = { [URI]: 'context Billing {}' };
  const session = createEditSession(workspace, { [URI]: 'billing.koi' });
  const readFile = vi.fn(async (path: string) => `disk:${path}`);
  const bridge = createFsBridge({
    roots: ['/w'],
    snapshot: { files: workspace, displayPath: { [URI]: 'billing.koi' }, rootOf: { [URI]: '/w' } },
    session,
    readFile,
  });
  return { workspace, session, readFile, bridge };
}

describe('createFsBridge', () => {
  it('a write STAGES into the turn session — the workspace text is unchanged until Apply', async () => {
    const { workspace, session, bridge } = setup();
    await bridge.write({ sessionId: 's', path: '/w/billing.koi', content: 'context Billing { v2 }' });

    expect(workspace[URI]).toBe('context Billing {}');
    expect(session.staged()).toEqual([{ key: URI, relPath: 'billing.koi', body: 'context Billing { v2 }', isNew: false }]);
    // …and the agent reads its own staged write back, not the stale workspace text.
    await expect(bridge.read({ sessionId: 's', path: '/w/billing.koi' })).resolves.toBe('context Billing { v2 }');
  });

  it('a write to a path no buffer holds stages a NEW file under the root that contains it', async () => {
    const { session, readFile, bridge } = setup();
    readFile.mockRejectedValueOnce(new Error('not found')); // not on disk: genuinely new
    await bridge.write({ sessionId: 's', path: '/w/sub/orders.koi', content: 'context Orders {}' });
    expect(session.staged()).toEqual([
      { key: newFileKeyInRoot('/w', 'sub/orders.koi'), relPath: 'sub/orders.koi', body: 'context Orders {}', isNew: true },
    ]);
  });

  it('refuses a ../ escape and a path outside every opened root, staging nothing', async () => {
    const { session, readFile, bridge } = setup();
    await expect(bridge.write({ sessionId: 's', path: '/w/../etc/x.koi', content: 'x' })).rejects.toThrow(/parent traversal/);
    await expect(bridge.write({ sessionId: 's', path: '/elsewhere/x.koi', content: 'x' })).rejects.toThrow(/outside/);
    await expect(bridge.write({ sessionId: 's', path: '/wx/x.koi', content: 'x' })).rejects.toThrow(/outside/);
    await expect(bridge.read({ sessionId: 's', path: '/etc/passwd' })).rejects.toThrow(/outside/);
    expect(session.staged()).toEqual([]);
    expect(readFile).not.toHaveBeenCalled();
  });

  it('refuses a write to a file on disk that no buffer holds — applying it as a new file would fail', async () => {
    const { session, readFile, bridge } = setup();
    readFile.mockResolvedValueOnce('context Late {}'); // the host finds it on disk
    await expect(bridge.write({ sessionId: 's', path: '/w/late.koi', content: 'x' })).rejects.toThrow(/not loaded in Studio/);
    expect(session.staged()).toEqual([]);
  });

  it('a read of a file no buffer holds goes through the host, sliced by line/limit', async () => {
    const { readFile, bridge } = setup();
    readFile.mockResolvedValueOnce('a\nb\nc\nd');
    await expect(bridge.read({ sessionId: 's', path: '/w/README.md', line: 2, limit: 2 })).resolves.toBe('b\nc');
    expect(readFile).toHaveBeenCalledWith('/w/README.md');
  });
});
