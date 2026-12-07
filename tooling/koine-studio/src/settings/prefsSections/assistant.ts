// The Assistant (AI) section (extracted from prefs.ts, #987 task 6), in two separate groups (#2229):
// - "Coding agent": the ACP agent the assistant chat launches (desktop only) and the approved launches.
// - "Inline completions": the ghost-text toggle and the endpoint it calls — provider/base-URL/API-key/
//   model and sampling temperature (#750). This endpoint feeds ONLY the editor's inline completions;
//   the chat never uses it.
//
// Two call sites route through ctx.onChange instead of ctx.commit, because both need something
// ctx.commit's single-field-patch shape doesn't expose:
// - aiProviderSelect's change handler calls the raw patchSettings() (imported directly, not through
//   ctx.commit) so it can read the just-switched provider's remembered model back off the RETURN VALUE
//   before reporting it — ctx.commit only reports via cb.onChange internally, it never hands the merged
//   Settings back to the caller.
// - aiKeyInput's change handler saves the secret through saveApiKey (the key lives in the encrypted
//   secret store, not the plaintext settings blob patchSettings writes) then reports the reloaded
//   Settings once the save resolves.
//
// backfillSecret() exposes the on-open secret back-fill that used to run inline in prefs.ts's
// applyOpenState: once whenSecretsReady() resolves, fill aiKeyInput from the decrypted store, UNLESS the
// user already started typing (a non-empty value would be clobbered mid-keystroke).
//
// This module must not import prefs.ts (no import cycles).
import {
    loadSettings,
    patchSettings,
    saveApiKey,
    whenSecretsReady,
    type Settings,
} from "@/settings/persistence";
import {
    row,
    panel,
    toggle,
    select,
    metricInput,
    textInput,
} from "@/settings/prefsControls";
import type { PrefsSection, SectionCtx } from "@/settings/prefsSections/types";
import { agentRegistry, selectedAgent } from "@/acp/registry";
import type { ApprovedAgent, Platform } from "@/host/types";

// Assistant temperature bounds (#750); mirrors the load-time clamp in persistence.ts.
const TEMP_MIN = 0;
const TEMP_MAX = 2;
const TEMP_STEP = 0.1;

export interface AssistantDeps {
    /** Whether this host can launch ACP coding agents (Platform.canHostAgents — the desktop only).
     *  When false or omitted the "Coding agent" picker is hidden. */
    canHostAgents?: boolean;
    /** The host's approved-launch list and revoke (ADR 0027). Omitted, or a host without them, hides the
     *  "Approved agents" row. There is no way to ADD an approval from here — only the host dialog can. */
    approvedAgents?: Pick<Platform, "listApprovedAgents" | "revokeApprovedAgent">;
}

export function buildAssistantSection(
    ctx: SectionCtx,
    deps: AssistantDeps = {},
): PrefsSection & { backfillSecret(): void } {
    // #1970: which ACP coding agent the desktop assistant launches — the three built-in seeds plus any
    // `ai.customAgents` from settings.json. Picking one launches nothing: the host asks for consent in a
    // native dialog at the first launch of each exact command line in each workspace (ADR 0027).
    const agentSelect = select<string>([]);
    agentSelect.addEventListener("change", () =>
        ctx.commit({ acpAgent: agentSelect.value }),
    );
    function fillAgents(s: Settings): void {
        const registry = agentRegistry(s.acpCustomAgents);
        agentSelect.replaceChildren(
            ...registry.map((e) => {
                const opt = document.createElement("option");
                opt.value = e.id;
                opt.textContent =
                    e.source === "user" ? `${e.label} (custom)` : e.label;
                return opt;
            }),
        );
        agentSelect.value = selectedAgent(registry, s.acpAgent).id;
    }
    const agentRow = row(
        "Coding agent",
        "The ACP agent the assistant runs. Studio asks before the first launch of each agent in each workspace. Add your own under ai.customAgents in settings.json.",
        agentSelect,
    );
    agentRow.hidden = !deps.canHostAgents;

    // ADR 0027 rule 2: the launches approved with "Always allow", each revocable. Read-only listing,
    // delete-only revoke; the label is the caller's own words, so it is shown beside what actually runs.
    const approved = deps.approvedAgents;
    const approvedList = document.createElement("ul");
    approvedList.className = "koi-acp-approved";
    approvedList.setAttribute("aria-label", "Approved agents");
    const approvedRow = row(
        "Approved agents",
        'Agent launches you allowed with "Always allow". Revoke one and Studio asks again at its next start.',
        approvedList,
    );
    approvedRow.hidden = !(approved?.listApprovedAgents && approved.revokeApprovedAgent);
    function approvedItem(a: ApprovedAgent): HTMLLIElement {
        const li = document.createElement("li");
        const text = document.createElement("span");
        text.textContent = `${a.label || "(unnamed)"} — ${a.program || "(unknown program)"} in ${a.root || "(unknown folder)"} · ${a.fingerprint.slice(0, 8)}`;
        const revoke = document.createElement("button");
        revoke.type = "button";
        revoke.className = "koi-set-danger";
        revoke.textContent = "Revoke";
        revoke.setAttribute("aria-label", `Revoke ${a.label || a.program || "approval"}`);
        revoke.addEventListener("click", () => {
            revoke.disabled = true;
            void Promise.resolve(approved?.revokeApprovedAgent?.(a.fingerprint))
                .catch(() => {})
                .then(refreshApproved);
        });
        li.append(text, revoke);
        return li;
    }
    // Each refresh supersedes the previous one, so a slow, older listing can never repaint a revoked row.
    let approvedGen = 0;
    async function refreshApproved(): Promise<void> {
        if (approvedRow.hidden || !approved?.listApprovedAgents) return;
        const gen = ++approvedGen;
        let items: ApprovedAgent[];
        try {
            items = await approved.listApprovedAgents();
        } catch {
            items = [];
        }
        if (gen !== approvedGen) return;
        if (items.length === 0) {
            const li = document.createElement("li");
            li.textContent = "None yet.";
            approvedList.replaceChildren(li);
        } else {
            approvedList.replaceChildren(...items.map(approvedItem));
        }
    }

    const aiProviderSelect = select([
        { value: "anthropic", label: "Anthropic (Claude)" },
        { value: "openai", label: "OpenAI-compatible" },
    ] as const);

    const aiBaseUrlInput = textInput({
        spellcheck: false,
        placeholder: "https://api.openai.com/v1",
        list: "koi-ai-base-presets",
    });
    const presets = document.createElement("datalist");
    presets.id = "koi-ai-base-presets";
    for (const url of [
        "https://api.openai.com/v1",
        "http://localhost:11434/v1",
        "http://localhost:1234/v1",
    ]) {
        const opt = document.createElement("option");
        opt.value = url;
        presets.appendChild(opt);
    }

    const aiKeyInput = textInput({
        type: "password",
        autocomplete: "off",
        placeholder: "sk-…  (blank for local Ollama / LM Studio)",
    });

    const aiModelInput = textInput({
        spellcheck: false,
        placeholder: "claude-opus-4-8",
    });

    const aiInlineCompletions = toggle("AI inline completions", (on) =>
        ctx.commit({ aiInlineCompletions: on }),
    );
    // Inline-completion sampling temperature (#750), clamped 0..2; sent to OpenAI-compatible endpoints.
    const temperatureInput = metricInput(
        TEMP_MIN,
        TEMP_MAX,
        TEMP_STEP,
        () => loadSettings().aiTemperature,
        (v) => ctx.commit({ aiTemperature: v }),
    );
    const temperatureRow = row(
        "Temperature",
        "Sampling temperature for OpenAI-compatible endpoints (0–2). Lower is steadier; higher is more varied. Claude models ignore it.",
        temperatureInput,
    );

    const baseUrlRow = row(
        "Base URL",
        "Endpoint for the OpenAI-compatible provider.",
        aiBaseUrlInput,
    );
    const inlineCompletionsRow = row(
        "AI inline completions",
        "Predict the next line as ghost text while you type; Tab accepts, Esc dismisses. Off by default — it sends the surrounding buffer to the endpoint below on each idle pause, so it spends tokens and no-ops without a configured endpoint.",
        aiInlineCompletions.el,
    );
    function syncProviderFields(): void {
        const isOpenai = aiProviderSelect.value === "openai";
        baseUrlRow.hidden = !isOpenai;
        aiModelInput.placeholder = isOpenai
            ? "gpt-4o  ·  qwen2.5-coder  ·  …"
            : "claude-opus-4-8";
    }

    aiProviderSelect.addEventListener("change", () => {
        const aiProvider =
            aiProviderSelect.value === "openai" ? "openai" : "anthropic";
        const merged = patchSettings({ aiProvider });
        // Swap the model field to the model remembered for the now-selected provider, so a Claude id is
        // never left sitting in front of an OpenAI endpoint (and vice-versa).
        aiModelInput.value =
            aiProvider === "openai" ? merged.aiModelOpenai : merged.aiModel;
        syncProviderFields();
        ctx.onChange(merged);
    });
    aiBaseUrlInput.addEventListener("change", () => {
        const url = aiBaseUrlInput.value.trim();
        ctx.commit({ aiBaseUrl: url || "https://api.openai.com/v1" });
    });
    // The key is a secret: it goes through the encrypted store, not the plaintext settings blob.
    aiKeyInput.addEventListener("change", () => {
        void saveApiKey(aiKeyInput.value.trim()).then(() =>
            ctx.onChange(loadSettings()),
        );
    });
    aiModelInput.addEventListener("change", () => {
        const model = aiModelInput.value.trim();
        ctx.commit(
            aiProviderSelect.value === "openai"
                ? { aiModelOpenai: model }
                : { aiModel: model },
        );
    });

    // Two visibly separate groups, each a role=group named by its heading (the keyboard section's #1421
    // pattern), so the agent and the completions endpoint never read as one configuration.
    function group(id: string, title: string, ...rows: HTMLElement[]): HTMLElement[] {
        const h = document.createElement("h3");
        h.className = "koi-set-label koi-set-subhead";
        h.id = id;
        h.textContent = title;
        const g = document.createElement("div");
        g.setAttribute("role", "group");
        g.setAttribute("aria-labelledby", id);
        g.append(...rows);
        return [h, g];
    }
    const agentGroup = group("koi-ai-agent-head", "Coding agent", agentRow, approvedRow);
    // The chat needs no agent group on a host that cannot launch agents.
    for (const el of agentGroup) el.hidden = agentRow.hidden && approvedRow.hidden;

    const assistantPanel = panel(
        "assistant",
        ...agentGroup,
        ...group(
            "koi-ai-inline-head",
            "Inline completions",
            inlineCompletionsRow,
            row("Provider", "Which API inline completions call.", aiProviderSelect),
            baseUrlRow,
            row(
                "API key",
                "Encrypted on this device and never leaves it — sent only to the endpoint you choose.",
                aiKeyInput,
            ),
            row("Model", "The model id inline completions request.", aiModelInput),
            temperatureRow,
        ),
        presets,
    );

    function populate(s: Settings): void {
        fillAgents(s);
        void refreshApproved();
        aiProviderSelect.value = s.aiProvider;
        aiBaseUrlInput.value = s.aiBaseUrl;
        aiKeyInput.value = s.aiApiKey;
        aiModelInput.value =
            s.aiProvider === "openai" ? s.aiModelOpenai : s.aiModel;
        temperatureInput.value = String(s.aiTemperature);
        aiInlineCompletions.set(s.aiInlineCompletions);
        syncProviderFields();
    }

    // On a very fast first paint the secret may still be decrypting; back-fill the key once it lands, but
    // never clobber a value the user has already started typing. Called from the assembler's
    // applyOpenState, at the same point the inline whenSecretsReady().then(...) block used to run.
    function backfillSecret(): void {
        void whenSecretsReady().then(() => {
            if (aiKeyInput.value === "")
                aiKeyInput.value = loadSettings().aiApiKey;
        });
    }

    return { panel: assistantPanel, populate, backfillSecret };
}
