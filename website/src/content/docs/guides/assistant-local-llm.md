---
title: "Inline completions"
description: "Ghost-text completions in Koine Studio Desktop's editor, from a local model (LM Studio, Ollama) or a hosted API, configured apart from the coding agent."
---

Koine Studio Desktop can predict the next line as you type in a `.koi` buffer and show it as **dimmed
ghost text** after the caret. The suggestions come from an LLM endpoint you configure: a **local
model** served by [LM Studio](https://lmstudio.ai) or [Ollama](https://ollama.com), so nothing leaves
your machine, or a hosted API (Anthropic, OpenAI, or any OpenAI-compatible service).

:::note[Not the Assistant chat]
The **Assistant** tab runs a coding agent over ACP, configured under **Settings → Assistant → Coding
agent**. It does not use this endpoint, and this endpoint is not used for anything but inline
completions. To run the chat against a local model, use the built-in **Goose (local model via LM
Studio)** agent. See [Coding agents in Studio](/Koine/guides/studio-coding-agents/).

This is also separate from pointing **LM Studio's own chat** at the Koine **MCP server**, covered in
[MCP server → Over HTTP](/Koine/guides/mcp-server/#over-http-lm-studio-any-client-by-url).
:::

Inline completions are desktop only, like the Assistant: the web edition holds no API key and makes no
LLM request.

## Setup with LM Studio

### 1. Load a model

Load a coding model in LM Studio (for example **Qwen2.5-Coder** or **Devstral**) and note its model
id, for example `mistralai/devstral-small-2-2512`. Completions are short, so a small, fast model is
usually the better choice.

### 2. Start the LM Studio server with CORS

The request comes from Studio's web view, so LM Studio must send CORS headers:

```bash
lms server start --cors --port 1234
```

You can also turn on **Enable CORS** in LM Studio's **Developer → Server** settings. Then check the
endpoint is up:

```bash
curl http://localhost:1234/v1/models
```

### 3. Point inline completions at it

Open **Settings → Assistant**. In the **Inline completions** group, set:

| Field | Value |
| --- | --- |
| **AI inline completions** | on |
| **Provider** | `OpenAI-compatible` |
| **Base URL** | `http://localhost:1234/v1` (Ollama: `http://localhost:11434/v1`) |
| **API key** | *(blank: a local server needs none)* |
| **Model** | the model id you loaded |
| **Temperature** | optional, 0 to 2. Lower is steadier. |

For a hosted API, pick **Anthropic (Claude)** or set the base URL of the OpenAI-compatible service,
and enter its API key. The key is encrypted on this device and sent only to that endpoint. Claude
models ignore the temperature.

## Inline completions (ghost text)

With the toggle on (it ships off), after a short pause in typing:

- **Tab** accepts the suggestion, as a normal, undoable edit. **Esc**, or more typing, dismisses it.
- It stays clear of the LSP completion popup: while that popup is open, no ghost text appears.
- Every edit aborts the request in flight, so a suggestion never lands late.
- The request is primed with a short description of Koine, so suggestions keep `.koi` shape.

:::caution[What is sent, and why it is off by default]
Each suggestion sends the **text around your caret** to the endpoint you configured, and predicting on
every idle pause spends tokens. The toggle therefore defaults to **off**, and it does nothing when no
endpoint is configured. With a local model, the buffer never leaves your machine.
:::

## Troubleshooting

- **No ghost text appears.** Check that the toggle is on, that the model id is right, and that
  `curl http://localhost:1234/v1/models` answers. A failed request never interrupts typing, so the only
  symptom is no suggestion.
- **Requests are blocked.** LM Studio was started without CORS. Restart it with `--cors`.
- **Suggestions are slow.** Use a smaller model; inline completions need a quick answer more than a
  deep one.
