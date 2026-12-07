// AI copilot client — streams a reply from the configured provider, token by token. Two providers
// are supported, both via their official SDK (dynamically imported so they only load when the
// assistant is actually used, keeping them out of the main bundle):
//
//   • 'anthropic'  — the Anthropic Messages API (Claude Opus 4.8, adaptive thinking).
//   • 'openai'     — any OpenAI-compatible Chat Completions endpoint, selected by base URL:
//                    OpenAI (https://api.openai.com/v1), Ollama (http://localhost:11434/v1),
//                    LM Studio (http://localhost:1234/v1), Groq, Together, OpenRouter, …
//
// Everything runs in the user's browser/desktop with THEIR OWN key (or no key for a local server),
// hence `dangerouslyAllowBrowser` — the key is the user's own, on their own machine, in a local
// developer tool, not a shared server key.
import type AnthropicSdk from '@anthropic-ai/sdk';
import type { ContentBlock, MessageParam, Tool, ToolResultBlockParam, ToolUseBlock } from '@anthropic-ai/sdk/resources/messages';
import type OpenAiSdk from 'openai';
import type { ChatCompletionMessageParam } from 'openai/resources/chat/completions';
import { KOINE_EDIT_TOOL_NAMES, koineToolDefs, summarizeForChip, toAnthropicTool, toOpenAiTool, type NeutralTool } from '@/ai/assistantTools';
import type { EditSession } from '@/ai/editSession';

/**
 * One tool call inside a turn (#990 Task 4, #1133): the state behind a `koi-assistant-tool` card.
 * Mirrors exactly what the imperative panel's card displays — nothing more.
 */
export interface ChatToolCall {
  /** The per-turn call id from ai.ts's ToolCallStart/End (1, 2, …) — the card correlation key. */
  readonly id: number;
  /** The ACP agent's own `toolCallId` (#2123), when an agent session opened this card: what a
   *  `tool_call_update` finds its card by. Absent on the legacy tool loop's cards. */
  readonly acpId?: string;
  readonly name: string;
  /** The raw argsJson the model produced (pretty-printed at render time, like the card's dataset.args). */
  readonly args: string;
  /** The card's data-state: pending on START, ok/error once the END event settles it. */
  readonly state: 'pending' | 'ok' | 'error';
  /** The chip text on the card's summary row (ToolCallEnd.summary); null while pending. */
  readonly summary: string | null;
  /**
   * The card body's Result text — the tool's resultText on success, the error message on failure
   * (the caller folds ToolCallEnd exactly as the imperative card did). Stored RAW; the renderer
   * clamps it to TOOL_RESULT_CLAMP with a "(truncated)" note. Null while pending.
   */
  readonly result: string | null;
  readonly durationMs: number | null;
}

/** A turn in the assistant transcript. */
export interface ChatMessage {
  role: 'user' | 'assistant';
  content: string;
  /**
   * Transcript-only metadata (stripped before the turn is sent to a provider): false on an
   * explanatory assistant turn whose reply must NOT offer "Apply to editor", so the suppression
   * survives a reload/replay. Absent ⇒ apply is offered as usual.
   */
  offerApply?: boolean;
  /**
   * The turn's settled tool-call cards (#1133), attached at commit time so a card the user
   * expanded survives the commit remount and a failed follow-up's rollback leaves it untouched.
   * Transcript-only — stripped before the turn is sent to a provider (both provider adapters
   * already map to `{role, content}`) and stripped again by `saveChat` (raw tool results are
   * unclamped and must not enter the persisted blob). Absent/empty ⇒ no cards for this message.
   */
  toolCalls?: readonly ChatToolCall[];
  /**
   * The committing turn's {@link ChatStreamingTurn.turnId} (#1286), carried alongside `toolCalls` so
   * a settled card's identity (Transcript.tsx) can be derived from this stable id rather than the
   * message's position in `messages` — a convention that's only correct because of an unenforced
   * append ordering. Assistant-only in practice; never set on a user message. Transcript-only,
   * stripped the same way as `toolCalls` (never sent to a provider, never persisted by `saveChat`).
   */
  turnId?: number;
}

/** Most tool round-trips the agentic loop will run before forcing a final text answer. */
export const MAX_TOOL_ROUNDS = 5;

/** The configured AI backend. */
export type AiProvider = 'anthropic' | 'openai';

/** Default models per provider (used when the model field is blank). */
export const DEFAULT_AI_MODEL = 'claude-opus-4-8';
export const DEFAULT_OPENAI_MODEL = 'gpt-4o';
/** Default base URL for the OpenAI-compatible provider. */
export const DEFAULT_OPENAI_BASE_URL = 'https://api.openai.com/v1';

/**
 * Whether a base URL points at a keyless local server (Ollama / LM Studio on loopback). This gates
 * whether an API key is required, so it lives in one place — both the chat panel and the inline
 * completion client share it rather than each keeping a copy of the regex that could drift apart.
 */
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

/** Emitted just before a tool executor runs, so the UI can open a live tool card. `id` is a per-turn
 *  sequence (1, 2, …); `argsJson` is the raw JSON arguments string the model produced. */
export interface ToolCallStart {
  id: number;
  name: string;
  argsJson: string;
}

/** Emitted after a tool executor settles (success OR failure), so the UI can close/finalize the card.
 *  On failure `ok` is false, `summary` is `'failed'`, `resultText` is empty, and `error` carries the
 *  message; on success `summary`/`resultText` describe the tool's output. `durationMs` times the exec. */
export interface ToolCallEnd {
  id: number;
  name: string;
  ok: boolean;
  summary: string;
  resultText: string;
  durationMs: number;
  error?: string;
}

export interface AssistantRequest {
  provider: AiProvider;
  apiKey: string;
  /** Base URL for the OpenAI-compatible provider (ignored for 'anthropic'). */
  baseUrl?: string;
  model?: string;
  /** Sampling temperature (Settings → Assistant → Temperature, #750). Sent to both providers when set. */
  temperature?: number;
  system: string;
  messages: ChatMessage[];
  /**
   * GBNF grammar to constrain decoding; attached to the OpenAI-compatible request body for
   * grammar-capable local backends (llama.cpp / Ollama / LM Studio). Ignored for Anthropic.
   */
  grammar?: string;
  /** Called with each streamed text delta. */
  onText: (delta: string) => void;
  /** Optional abort signal so the caller can cancel an in-flight request. */
  signal?: AbortSignal;
  /**
   * Execute a Koine compiler tool (validate/compile/format) by name with JSON args, resolving its
   * result as a string. When present, the assistant advertises the koine tools and runs an agentic
   * loop (both providers) so the model can call them; absent → plain chat.
   */
  runCompilerTool?: (name: string, argsJson: string) => Promise<string>;
  /**
   * The per-turn multi-file edit STAGING area, created by the caller from the open workspace files.
   * When present together with {@link runEditTool} (folder/workspace mode), the assistant also
   * advertises the list/read/write edit tools and routes them here, so the model can edit across the
   * workspace; the caller inspects `editSession.staged()` after the turn to review/apply. Absent ⇒ only
   * the single-file compiler tools are offered.
   */
  editSession?: EditSession;
  /**
   * Execute a host-local edit tool (koine_list_files/koine_read_file/koine_write_file) against the
   * per-turn {@link editSession}. Supplied by the host alongside {@link runCompilerTool}.
   */
  runEditTool?: (name: string, argsJson: string, session: EditSession) => Promise<string>;
  /**
   * Validate the WHOLE staged workspace ONCE, at the end of the agentic turn (host-supplied: the
   * browser runs WASM `DiagnoseWorkspace`, the desktop the MCP `koine_validate` sidecar, both over the
   * staged set). The loop calls it exactly once after the turn terminates, and only when the model
   * staged at least one write — replacing the former per-`koine_write_file` validation so a turn that
   * stages M files over an N-file workspace pays ONE whole-model compile (O(N)) instead of M (≈O(M×N),
   * issue #474). Absent ⇒ no end-of-turn validation (e.g. single-doc chats with no staging session).
   */
  validateStaged?: () => Promise<string>;
  /**
   * Notified once with the {@link validateStaged} diagnostics string when the turn staged edits, so the
   * change-set panel can surface them ("staged, N error(s)") for pre-apply review and the user/model
   * still see a write that broke the model. Fires only when {@link validateStaged} actually ran.
   */
  onStagedValidation?: (diagnostics: string) => void;
  /** Notified BEFORE each tool executor runs, for live transcript/tool-card visibility. */
  onToolCallStart?: (call: ToolCallStart) => void;
  /** Notified AFTER each tool executor settles (success or failure), to finalize the tool card. */
  onToolCallEnd?: (call: ToolCallEnd) => void;
}

/** Edit tools are offered only in workspace mode: the caller supplied BOTH a staging session and an
 *  edit executor. */
function editToolsActive(req: AssistantRequest): boolean {
  return !!req.editSession && !!req.runEditTool;
}

/** The tool defs to advertise this turn: the compiler tools always, the edit tools only in workspace
 *  mode (so single-doc chats never see list/read/write). */
function activeToolDefs(req: AssistantRequest): NeutralTool[] {
  const editActive = editToolsActive(req);
  return koineToolDefs().filter((d) => editActive || !(KOINE_EDIT_TOOL_NAMES as readonly string[]).includes(d.name));
}

/**
 * Stream a completion from the configured provider, forwarding text deltas to `onText` and
 * resolving with the full text. Throws on auth/network/API errors (the caller renders the message).
 */
export function runAssistant(req: AssistantRequest): Promise<string> {
  return req.provider === 'openai' ? runOpenAiCompatible(req) : runAnthropic(req);
}

// --- shared agentic tool loop ------------------------------------------------
// Both providers run the SAME bounded loop: advertise tools until the last round, stream a round, stop
// on a refusal / a final text answer / the round cap, otherwise execute the requested tools and feed
// the results back. Only the SDK-specific round streaming + turn shaping differs — captured by a
// ToolLoopAdapter — so the policy (cap, refusal, tool-error recovery, chip notifications) lives in one
// place and can't drift between providers.

/** A model's tool request, normalized across providers. `argsJson` is the JSON-stringified input. */
interface ToolCall {
  id: string;
  name: string;
  argsJson: string;
}

/** One streamed round, normalized: the text it produced and whether/which tools it asked for. */
interface ToolRound {
  /** Text streamed this round. A tool round's text is a "thinking" preamble — only the final wins. */
  text: string;
  toolCalls: ToolCall[];
  /** The round asked to run tools, so the loop should execute them and continue. */
  wantsTools: boolean;
  /** A safety-classifier refusal (Anthropic only); surfaced as an error when the round has no text. */
  refused: boolean;
  /** Provider-specific payload `recordToolRound` needs to echo the assistant turn back. */
  raw?: unknown;
}

interface ToolLoopAdapter {
  /** Stream one round, advertising tools when `offerTools`, forwarding text deltas to `onText`. */
  runRound(offerTools: boolean): Promise<ToolRound>;
  /** Append the assistant turn + the tool results to the provider's running message array. */
  recordToolRound(round: ToolRound, results: { id: string; content: string }[]): void;
}

/**
 * Drive a provider's adapter through the bounded agentic loop and resolve with the final text.
 * Intermediate tool turns stay in the adapter's local message array — only the terminating round's
 * text is returned, so the caller's transcript stays clean.
 */
async function runToolLoop(req: AssistantRequest, adapter: ToolLoopAdapter): Promise<string> {
  const compilerExec = req.runCompilerTool;
  const session = req.editSession;
  const editExec = editToolsActive(req) ? req.runEditTool! : undefined;
  // The loop runs whenever ANY executor is available; edit-tool names route to the edit executor
  // (against the per-turn session), everything else to the compiler executor.
  const exec: ((name: string, argsJson: string) => Promise<string>) | undefined =
    compilerExec || editExec
      ? (name, argsJson) =>
          editExec && (KOINE_EDIT_TOOL_NAMES as readonly string[]).includes(name)
            ? editExec(name, argsJson, session!)
            : compilerExec
              ? compilerExec(name, argsJson)
              : Promise.resolve(`Error: no executor available for tool ${name}.`)
      : undefined;
  let finalText = '';
  // Per-turn tool-call sequence: the first call this turn is id 1, incremented across ALL rounds so a
  // consumer (tool cards) can key each start/end pair uniquely for the whole turn.
  let toolCallSeq = 0;
  for (let round = 0; round <= MAX_TOOL_ROUNDS; round++) {
    // Offer tools until the last allowed round, where we drop them so the model must answer in text —
    // a hard stop against a model that would otherwise keep requesting tools forever.
    const r = await adapter.runRound(!!exec && round < MAX_TOOL_ROUNDS);

    // A refusal resolves normally (HTTP 200) with no usable text — surface it as an error so the UI
    // shows a message instead of a blank reply. Test this round's own (trimmed) text: a refusal can
    // land on a later round after a tool preamble, and an earlier round's text must not mask it.
    // (The turn is rolled back on this throw, so the staged set is discarded — no validation needed.)
    if (r.refused && !r.text.trim()) {
      throw new Error('The model declined to respond to this request.');
    }

    // No tool request (or no executor / final round) → this round's text IS the answer; stop looping.
    if (!r.wantsTools || !exec || round === MAX_TOOL_ROUNDS) {
      finalText = r.text;
      break;
    }

    const results: { id: string; content: string }[] = [];
    for (const c of r.toolCalls) {
      // Assign the per-turn id and announce the call BEFORE running it, so a tool card opens live.
      const id = ++toolCallSeq;
      req.onToolCallStart?.({ id, name: c.name, argsJson: c.argsJson });
      const started = performance.now();
      let result: string;
      try {
        result = await exec(c.name, c.argsJson);
        req.onToolCallEnd?.({
          id,
          name: c.name,
          ok: true,
          summary: summarizeForChip(c.name, result),
          resultText: result,
          durationMs: performance.now() - started,
        });
      } catch (e) {
        // Report the failure to the UI, then keep the loop's model-facing behavior unchanged: a failed
        // tool is recoverable, so hand the error back as the result so the model can adapt (NOT rethrow).
        req.onToolCallEnd?.({
          id,
          name: c.name,
          ok: false,
          summary: 'failed',
          resultText: '',
          error: String(e),
          durationMs: performance.now() - started,
        });
        result = `Error: ${e instanceof Error ? e.message : String(e)}`;
      }
      results.push({ id: c.id, content: result });
    }
    adapter.recordToolRound(r, results);
  }

  // End-of-turn validation (issue #474): validate the WHOLE staged workspace ONCE, here, instead of
  // after every koine_write_file — every normal exit (final text answer or the MAX_TOOL_ROUNDS cap)
  // funnels through this single point. Only when the model actually staged a write this turn (so
  // chat-only / compiler-only turns pay nothing); the diagnostics ride onStagedValidation to the
  // change-set panel rather than polluting the model's prose answer.
  // Await the compile FIRST, then surface — keep the two separate so the validation still runs when no
  // panel callback is wired (an `onStagedValidation?.(await validateStaged())` would short-circuit the
  // argument, skipping the compile, whenever the callback is absent). A validation FAILURE must NOT
  // sink the turn: the old per-write call was caught inside runEditToolStaging, so recover here too —
  // surface the failure as a diagnostics note and still return the model's answer, so the change set
  // (with its staged files) stays reviewable instead of being rolled back over a transient compile
  // hiccup (e.g. the desktop MCP sidecar briefly unreachable).
  if (session && req.validateStaged && session.staged().length > 0) {
    try {
      // Bind the result to a local BEFORE the optional callback: `onStagedValidation?.(await …)` would
      // short-circuit the argument and skip the compile entirely whenever no callback is wired.
      const diagnostics = await req.validateStaged();
      req.onStagedValidation?.(diagnostics);
    } catch (e) {
      req.onStagedValidation?.(
        `ok: false — could not validate the staged workspace: ${e instanceof Error ? e.message : String(e)}`,
      );
    }
  }
  return finalText;
}

/**
 * Anthropic Messages API path: top-level system prompt + adaptive thinking + streaming, over the
 * shared agentic tool loop. The koine tools use Anthropic's `{name, description, input_schema}` shape.
 */
async function runAnthropic(req: AssistantRequest): Promise<string> {
  const Anthropic = await loadAnthropic();
  const client = new Anthropic({ apiKey: req.apiKey, dangerouslyAllowBrowser: true });
  const messages: MessageParam[] = req.messages.map((m) => ({ role: m.role, content: m.content }));

  return runToolLoop(req, {
    async runRound(offerTools) {
      const stream = client.messages.stream(
        {
          model: req.model || DEFAULT_AI_MODEL,
          max_tokens: 8192,
          thinking: { type: 'adaptive' },
          system: req.system,
          messages,
          // Sampling temperature from Settings → Assistant (#750); omitted when unset so the SDK default applies.
          ...(req.temperature !== undefined ? { temperature: req.temperature } : {}),
          // The cast bridges the neutral `object` schema to the SDK's `Tool.InputSchema`.
          ...(offerTools ? { tools: activeToolDefs(req).map(toAnthropicTool) as Tool[] } : {}),
        },
        { signal: req.signal },
      );
      let text = '';
      stream.on('text', (delta) => {
        text += delta;
        req.onText(delta);
      });
      const final = await stream.finalMessage();
      const toolCalls = final.content
        .filter((b): b is ToolUseBlock => b.type === 'tool_use')
        .map((b) => ({ id: b.id, name: b.name, argsJson: JSON.stringify(b.input) }));
      return {
        text,
        toolCalls,
        wantsTools: final.stop_reason === 'tool_use',
        refused: final.stop_reason === 'refusal',
        raw: final.content,
      };
    },
    recordToolRound(round, results) {
      // Echo the assistant turn back verbatim — the API requires its thinking/text/tool_use blocks
      // returned unchanged before the matching tool_result turn.
      messages.push({ role: 'assistant', content: round.raw as ContentBlock[] });
      messages.push({
        role: 'user',
        content: results.map((r): ToolResultBlockParam => ({ type: 'tool_result', tool_use_id: r.id, content: r.content })),
      });
    },
  });
}

/**
 * OpenAI-compatible Chat Completions path. The Koine system prompt is folded in as the leading
 * `system` message (these APIs have no top-level system field). A blank key is replaced with a
 * placeholder so local servers (Ollama / LM Studio), which need no auth, still construct a client.
 */
async function runOpenAiCompatible(req: AssistantRequest): Promise<string> {
  const OpenAI = await loadOpenAi();
  const client = new OpenAI({
    apiKey: req.apiKey || 'not-needed',
    baseURL: req.baseUrl || DEFAULT_OPENAI_BASE_URL,
    dangerouslyAllowBrowser: true,
  });
  const messages: ChatCompletionMessageParam[] = [
    { role: 'system', content: req.system },
    ...req.messages.map((m) => ({ role: m.role, content: m.content })),
  ];

  return runToolLoop(req, {
    async runRound(offerTools) {
      const stream = await client.chat.completions.create(
        {
          model: req.model || DEFAULT_OPENAI_MODEL,
          stream: true,
          messages,
          // Sampling temperature from Settings → Assistant (#750); omitted when unset so the server default applies.
          ...(req.temperature !== undefined ? { temperature: req.temperature } : {}),
          ...(offerTools ? { tools: activeToolDefs(req).map(toOpenAiTool), tool_choice: 'auto' as const } : {}),
          // `grammar` is the llama.cpp-server / Ollama GBNF body field (issue #257): a local backend
          // that honours it can only decode tokens the grammar permits. Spread so the unknown-to-the-SDK
          // key passes through the request body untouched; it is a no-op on providers that ignore it.
          ...(req.grammar ? { grammar: req.grammar } : {}),
        },
        { signal: req.signal },
      );

      // Tool calls arrive as index-keyed delta fragments; the `arguments` pieces are NOT individually
      // valid JSON, so we concatenate per index and only parse once the stream completes.
      const calls = new Map<number, { id: string; name: string; args: string }>();
      let text = '';
      let finish: string | null = null;
      for await (const chunk of stream) {
        const choice = chunk.choices?.[0];
        if (!choice) continue;
        const delta = choice.delta;
        if (delta?.content) {
          text += delta.content;
          req.onText(delta.content);
        }
        for (const tc of delta?.tool_calls ?? []) {
          const cur = calls.get(tc.index) ?? { id: '', name: '', args: '' };
          if (tc.id) cur.id = tc.id;
          if (tc.function?.name) cur.name = tc.function.name;
          if (tc.function?.arguments) cur.args += tc.function.arguments;
          calls.set(tc.index, cur);
        }
        if (choice.finish_reason) finish = choice.finish_reason;
      }

      // Synthesize an id for any call whose streamed deltas carried none, so the assistant tool_calls
      // entry and its tool result stay paired (and unique) even on a non-compliant local backend.
      const ordered = [...calls.entries()]
        .sort((a, b) => a[0] - b[0])
        .map(([index, c]) => ({ ...c, id: c.id || `call_${index}` }));
      return {
        text,
        toolCalls: ordered.map((c) => ({ id: c.id, name: c.name, argsJson: c.args })),
        // Only treat the round as a tool request when the backend both flagged it AND emitted calls.
        wantsTools: finish === 'tool_calls' && calls.size > 0,
        refused: false,
        raw: ordered,
      };
    },
    recordToolRound(round, results) {
      const ordered = round.raw as { id: string; name: string; args: string }[];
      messages.push({
        role: 'assistant',
        content: round.text || null,
        tool_calls: ordered.map((c) => ({ id: c.id, type: 'function', function: { name: c.name, arguments: c.args } })),
      });
      for (const r of results) messages.push({ role: 'tool', tool_call_id: r.id, content: r.content });
    },
  });
}
