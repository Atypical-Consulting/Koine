// The inline-completions endpoint client (#2229, ADR 0022 item 7). The desktop assistant chat is an ACP
// coding agent (src/acp); this module is what is left of the raw-LLM path: ONE plain, tool-less request
// for the editor's ghost text, against the endpoint configured under Settings → Assistant → Inline
// completions. Two providers, both via their official SDK (dynamically imported so they only load when
// a completion is actually requested, keeping them out of the main bundle):
//
//   • 'anthropic'  — the Anthropic Messages API.
//   • 'openai'     — any OpenAI-compatible Chat Completions endpoint, selected by base URL:
//                    OpenAI (https://api.openai.com/v1), Ollama (http://localhost:11434/v1),
//                    LM Studio (http://localhost:1234/v1), Groq, Together, OpenRouter, …
//
// Everything runs on the user's desktop with THEIR OWN key (or no key for a local server), hence
// `dangerouslyAllowBrowser` — the key is the user's own, on their own machine, in a local developer
// tool, not a shared server key.
import type AnthropicSdk from '@anthropic-ai/sdk';
import type OpenAiSdk from 'openai';

/** The configured completions backend. */
export type AiProvider = 'anthropic' | 'openai';

/** Default models per provider (used when the model field is blank). */
export const DEFAULT_AI_MODEL = 'claude-opus-4-8';
export const DEFAULT_OPENAI_MODEL = 'gpt-4o';
/** Default base URL for the OpenAI-compatible provider. */
export const DEFAULT_OPENAI_BASE_URL = 'https://api.openai.com/v1';

/** Whether a base URL points at a keyless local server (Ollama / LM Studio on loopback): such a server
 *  needs no API key. */
export function isLocalProviderUrl(baseUrl: string): boolean {
  return /^https?:\/\/(localhost|127\.0\.0\.1|\[::1\])(:|\/|$)/i.test(baseUrl);
}

let anthropicPromise: Promise<typeof AnthropicSdk> | null = null;
let openaiPromise: Promise<typeof OpenAiSdk> | null = null;

/** The web build hosts no assistant (#1970, ADR 0022). Each loader below checks `__KOINE_WEB__` before
 *  its `import()`, so the web bundle contains neither SDK — the check folds to a constant at build time. */
const NO_WEB_ASSISTANT = 'The web build of Koine Studio has no AI assistant; use Studio Desktop.';

async function loadAnthropic(): Promise<typeof AnthropicSdk> {
  if (__KOINE_WEB__) throw new Error(NO_WEB_ASSISTANT);
  if (!anthropicPromise) {
    anthropicPromise = import('@anthropic-ai/sdk').then((m) => m.default);
    // Don't cache a rejected import — null it so a retry re-imports (e.g. after the network recovers).
    anthropicPromise.catch(() => {
      anthropicPromise = null;
    });
  }
  return anthropicPromise;
}

async function loadOpenAi(): Promise<typeof OpenAiSdk> {
  if (__KOINE_WEB__) throw new Error(NO_WEB_ASSISTANT);
  if (!openaiPromise) {
    openaiPromise = import('openai').then((m) => m.default);
    openaiPromise.catch(() => {
      openaiPromise = null;
    });
  }
  return openaiPromise;
}

export interface CompletionRequest {
  provider: AiProvider;
  apiKey: string;
  /** Base URL for the OpenAI-compatible provider (ignored for 'anthropic'). */
  baseUrl?: string;
  model?: string;
  /** Sampling temperature, OpenAI-compatible endpoints only: current Claude models reject one. */
  temperature?: number;
  system: string;
  /** The single user turn. */
  prompt: string;
  signal?: AbortSignal;
}

/**
 * One tool-less completion from the configured endpoint, resolving with its text. No retries: a ghost
 * text that arrives seconds late is stale anyway. Throws on auth/network/API errors — the caller decides
 * (the inline client swallows them).
 */
export async function runAssistant(req: CompletionRequest): Promise<string> {
  if (req.provider === 'openai') {
    const OpenAI = await loadOpenAi();
    // A blank key becomes a placeholder so a keyless local server still gets a client.
    const client = new OpenAI({
      apiKey: req.apiKey || 'not-needed',
      baseURL: req.baseUrl || DEFAULT_OPENAI_BASE_URL,
      dangerouslyAllowBrowser: true,
      maxRetries: 0,
    });
    const res = await client.chat.completions.create(
      {
        model: req.model || DEFAULT_OPENAI_MODEL,
        messages: [
          { role: 'system', content: req.system },
          { role: 'user', content: req.prompt },
        ],
        ...(req.temperature !== undefined ? { temperature: req.temperature } : {}),
      },
      { signal: req.signal },
    );
    return res.choices[0]?.message?.content ?? '';
  }
  const Anthropic = await loadAnthropic();
  const client = new Anthropic({ apiKey: req.apiKey, dangerouslyAllowBrowser: true, maxRetries: 0 });
  const msg = await client.messages.create(
    {
      model: req.model || DEFAULT_AI_MODEL,
      max_tokens: 1024,
      system: req.system,
      messages: [{ role: 'user', content: req.prompt }],
    },
    { signal: req.signal },
  );
  return msg.content.map((b) => (b.type === 'text' ? b.text : '')).join('');
}
