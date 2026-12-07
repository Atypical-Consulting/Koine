// Hand Koine's own MCP server to an ACP agent at `session/new` (#2123 Task 3, ADR 0022).
//
// This is what makes an arbitrary agent Koine-aware: it gets the compiler's validate/compile/format
// tools without Studio teaching it anything. The desktop's running `koine mcp --http` sidecar is
// reused through `Platform.mcpEndpoint()` (never a second one) when the agent declared HTTP MCP
// support; otherwise — no endpoint, a sidecar that failed to start, or a stdio-only agent — the agent
// gets the stdio form and launches `koine mcp` itself. Best-effort: it never throws, because a
// missing MCP server degrades the session, while a throw here would refuse it outright.
import type { McpServer } from '@agentclientprotocol/sdk';
import type { AgentCapabilities } from '@/acp/client';
import type { McpEndpoint } from '@/host/types';

export async function koineMcpServers(
  endpoint: () => Promise<McpEndpoint | null>,
  capabilities: Pick<NonNullable<AgentCapabilities>, 'mcpCapabilities'> | null | undefined,
): Promise<McpServer[]> {
  const url = await endpoint().then(
    (e) => e?.url ?? null,
    () => null,
  );
  if (url && capabilities?.mcpCapabilities?.http) return [{ type: 'http', name: 'koine', url, headers: [] }];
  return [{ name: 'koine', command: 'koine', args: ['mcp'], env: [] }];
}
