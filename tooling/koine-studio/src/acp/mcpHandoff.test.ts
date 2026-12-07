import { describe, it, expect, vi } from 'vitest';
import { koineMcpServers } from '@/acp/mcpHandoff';

const HTTP_AGENT = { mcpCapabilities: { http: true } };
const STDIO = { name: 'koine', command: 'koine', args: ['mcp'], env: [] };

describe('koineMcpServers', () => {
  it('hands the running sidecar over HTTP to an agent that declared HTTP MCP support', async () => {
    const endpoint = vi.fn(async () => ({ url: 'http://127.0.0.1:8123/mcp', fallback: false }));
    await expect(koineMcpServers(endpoint, HTTP_AGENT)).resolves.toEqual([
      { type: 'http', name: 'koine', url: 'http://127.0.0.1:8123/mcp', headers: [] },
    ]);
    expect(endpoint).toHaveBeenCalledOnce(); // the one sidecar, never a second
  });

  it('falls back to the stdio form when no endpoint resolves, or the agent cannot speak HTTP MCP', async () => {
    await expect(koineMcpServers(async () => null, HTTP_AGENT)).resolves.toEqual([STDIO]);
    await expect(koineMcpServers(async () => ({ url: 'http://x/mcp', fallback: false }), {})).resolves.toEqual([STDIO]);
    await expect(koineMcpServers(async () => ({ url: 'http://x/mcp', fallback: false }), null)).resolves.toEqual([STDIO]);
  });

  it('never throws when the sidecar cannot start', async () => {
    await expect(
      koineMcpServers(async () => {
        throw new Error('spawn koine ENOENT');
      }, HTTP_AGENT),
    ).resolves.toEqual([STDIO]);
  });
});
