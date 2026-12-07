import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import { KOINE_PRIMER } from '@/ai/assistantTools';
import { CURSOR_MARKER, requestInline } from './inlineCompletionClient';
import type { Settings } from '@/settings/persistence';

// The client runs the REAL completions call (ai.ts + the provider SDK) against a stubbed `fetch`, so
// these tests see the actual request that would leave the machine and the endpoint's raw reply. Only
// the persisted settings are mocked, to drive the "configured / not configured" branches.
const h = vi.hoisted(() => ({ settings: null as Settings | null }));
vi.mock('@/settings/persistence', () => ({ loadSettings: () => h.settings }));

function configured(over: Partial<Settings> = {}): Settings {
  return {
    aiProvider: 'openai',
    aiBaseUrl: 'http://localhost:1234/v1',
    aiApiKey: '',
    aiModel: 'claude-opus-4-8',
    aiModelOpenai: 'gpt-4o',
    aiTemperature: 0.2,
    ...over,
  } as Settings;
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
const openAiReply = (text: string) =>
  json({ id: 'c1', object: 'chat.completion', created: 0, model: 'gpt-4o', choices: [{ index: 0, finish_reason: 'stop', message: { role: 'assistant', content: text } }] });
const anthropicReply = (text: string) =>
  json({ id: 'm1', type: 'message', role: 'assistant', model: 'claude-opus-4-8', stop_reason: 'end_turn', content: [{ type: 'text', text }], usage: { input_tokens: 1, output_tokens: 1 } });

let fetchStub: Mock<(url: string, init?: RequestInit) => Promise<Response>>;
/** The JSON body of the n-th request the client sent. */
const sent = (n = 0): Record<string, unknown> => JSON.parse(fetchStub.mock.calls[n][1]?.body as string) as Record<string, unknown>;

const ctx = { before: 'value Money {\n  amount: ', after: '\n}', uri: 'file:///m.koi' };
const signal = () => new AbortController().signal;

describe('inline-completion client', () => {
  beforeEach(() => {
    h.settings = configured();
    fetchStub = vi.fn(() => Promise.resolve(openAiReply('Decimal')));
    vi.stubGlobal('fetch', fetchStub);
  });
  afterEach(() => vi.unstubAllGlobals());

  it('returns the continuation from the completions endpoint, in a plain request with no tools', async () => {
    await expect(requestInline(ctx, signal())).resolves.toBe('Decimal');
    expect(String(fetchStub.mock.calls[0][0])).toBe('http://localhost:1234/v1/chat/completions');
    const body = sent();
    expect(body.model).toBe('gpt-4o');
    expect(body.temperature).toBe(0.2); // the endpoint's configured temperature (#750)
    expect(body).not.toHaveProperty('tools');
    expect(body).not.toHaveProperty('tool_choice');
    expect(body.stream).toBeFalsy();
  });

  it('builds a prompt that carries the Koine primer and a cursor marker around the buffer', async () => {
    await requestInline(ctx, signal());
    const [system, user] = sent().messages as { role: string; content: string }[];
    expect(system.content).toContain(KOINE_PRIMER);
    expect(user.content).toBe(`${ctx.before}${CURSOR_MARKER}${ctx.after}`);
  });

  it('asks Anthropic with the Claude model id, no tools and no temperature (current Claude models reject one)', async () => {
    h.settings = configured({ aiProvider: 'anthropic', aiApiKey: 'sk-test' });
    fetchStub.mockResolvedValueOnce(anthropicReply('Decimal'));
    await expect(requestInline(ctx, signal())).resolves.toBe('Decimal');
    expect(sent().model).toBe('claude-opus-4-8');
    expect(sent()).not.toHaveProperty('tools');
    expect(sent()).not.toHaveProperty('temperature');
  });

  it('returns null (and never calls the endpoint) when no key is configured for a provider that needs one', async () => {
    h.settings = configured({ aiProvider: 'anthropic', aiApiKey: '' });
    await expect(requestInline(ctx, signal())).resolves.toBeNull();
    expect(fetchStub).not.toHaveBeenCalled();
  });

  it('returns null when the request was aborted', async () => {
    const c = new AbortController();
    c.abort();
    await expect(requestInline(ctx, c.signal)).resolves.toBeNull();
  });

  it('resolves null, never throws, on an HTTP error or a network failure', async () => {
    fetchStub.mockResolvedValueOnce(json({ error: { message: 'boom' } }, 500));
    await expect(requestInline(ctx, signal())).resolves.toBeNull();
    fetchStub.mockRejectedValueOnce(new TypeError('Failed to fetch'));
    await expect(requestInline(ctx, signal())).resolves.toBeNull();
  });

  it('unwraps a fenced block and trims trailing whitespace the model may add', async () => {
    fetchStub.mockResolvedValueOnce(openAiReply('```koine\norder: Order\n```\n'));
    await expect(requestInline(ctx, signal())).resolves.toBe('order: Order');
  });

  it('returns null when the model produces only whitespace', async () => {
    fetchStub.mockResolvedValueOnce(openAiReply('   \n  '));
    await expect(requestInline(ctx, signal())).resolves.toBeNull();
  });
});
