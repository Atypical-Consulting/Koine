// @vitest-environment happy-dom
// Unit tests for the Assistant section module (extracted from prefs.ts, #987 task 6). Drives
// buildAssistantSection() in isolation — no mountPreferencesPane — against the REAL
// @/settings/persistence module backed by happy-dom's localStorage, matching output.section.test.ts's
// established pattern for these section-module tests.
import { describe, it, expect, beforeEach, vi } from "vitest";
import type { ApprovedAgent } from "@/host/types";
import { buildAssistantSection } from "@/settings/prefsSections/assistant";
import { buildCtx } from "@/settings/prefsSections/testSupport";
import {
    DEFAULT_SETTINGS,
    saveSettings,
    loadSettings,
} from "@/settings/persistence";

beforeEach(() => {
    document.body.innerHTML = "";
    localStorage.clear();
    saveSettings({ ...DEFAULT_SETTINGS });
});

const toolsToggle = (panel: HTMLElement) =>
    panel.querySelector<HTMLButtonElement>(
        '.koi-switch[aria-label="Compiler tools"]',
    )!;
const grammarToggle = (panel: HTMLElement) =>
    panel.querySelector<HTMLButtonElement>(
        '.koi-switch[aria-label="Constrain AI output to the Koine grammar"]',
    )!;

describe("buildAssistantSection — panel shape", () => {
    it("builds the koi-settings-panel-assistant tabpanel", () => {
        const ctx = buildCtx();
        const section = buildAssistantSection(ctx);
        expect(section.panel.id).toBe("koi-settings-panel-assistant");
        expect(section.panel.getAttribute("role")).toBe("tabpanel");
    });
});

// #447: mirrors prefs.test.ts's "Settings → Assistant: Compiler-tools / grammar mutual exclusion"
// legacy-both-on case, pinned again here at the section-module level so the normalization can't silently
// regress if this module's populate() drifts from what prefs.ts's inline code used to do.
describe("buildAssistantSection.populate — #447 mutual exclusion normalization", () => {
    it("normalizes a legacy both-on state to grammar-wins (tools off) and persists the correction", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            aiAgenticTools: true,
            aiConstrainGrammar: true,
        });
        const ctx = buildCtx();
        const section = buildAssistantSection(ctx);
        document.body.appendChild(section.panel);

        section.populate(loadSettings());

        expect(
            grammarToggle(section.panel).getAttribute("aria-checked"),
        ).toBe("true");
        expect(toolsToggle(section.panel).getAttribute("aria-checked")).toBe(
            "false",
        );
        expect(toolsToggle(section.panel).disabled).toBe(true); // greyed by syncAiExclusivity()
        // The correction is persisted (via the raw patchSettings import), not just reflected in the DOM.
        expect(loadSettings().aiAgenticTools).toBe(false);
        expect(loadSettings().aiConstrainGrammar).toBe(true);
    });

    it("leaves a legal state (only one of the two on) untouched", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            aiAgenticTools: true,
            aiConstrainGrammar: false,
        });
        const ctx = buildCtx();
        const section = buildAssistantSection(ctx);
        document.body.appendChild(section.panel);

        section.populate(loadSettings());

        expect(toolsToggle(section.panel).getAttribute("aria-checked")).toBe(
            "true",
        );
        expect(loadSettings().aiAgenticTools).toBe(true);
        expect(loadSettings().aiConstrainGrammar).toBe(false);
    });
});

describe("buildAssistantSection — provider switch reports via ctx.onChange", () => {
    it("switching provider reads back patchSettings' merged Settings (not ctx.commit) and reports it", () => {
        const ctx = buildCtx();
        const section = buildAssistantSection(ctx);
        document.body.appendChild(section.panel);
        section.populate(loadSettings());

        // The provider select is the one offering "openai" (the coding-agent picker, #1970, precedes it).
        const providerSelect = section.panel
            .querySelector<HTMLOptionElement>('.koi-select option[value="openai"]')!
            .closest("select")!;
        providerSelect.value = "openai";
        providerSelect.dispatchEvent(new Event("change"));

        expect(loadSettings().aiProvider).toBe("openai");
        expect(ctx.onChange).toHaveBeenCalled();
        const last = ctx.onChange.mock.calls.at(-1)![0];
        expect(last.aiProvider).toBe("openai");
    });
});

describe("buildAssistantSection — coding-agent picker (#1970)", () => {
    const agentSelect = (panel: HTMLElement) =>
        panel
            .querySelector<HTMLOptionElement>('option[value="claude-code"]')!
            .closest("select")!;

    it("lists the built-in agents plus custom ones and commits the choice", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            acpCustomAgents: [
                { id: "mine", label: "Mine", command: "mine-acp", args: [] },
            ],
        });
        const section = buildAssistantSection(buildCtx(), {
            canHostAgents: true,
        });
        section.populate(loadSettings());
        const sel = agentSelect(section.panel);
        expect([...sel.options].map((o) => o.value)).toEqual([
            "claude-code",
            "codex",
            "goose-local",
            "mine",
        ]);
        expect(sel.closest<HTMLElement>(".koi-set-row")!.hidden).toBe(false);
        sel.value = "codex";
        sel.dispatchEvent(new Event("change"));
        expect(loadSettings().acpAgent).toBe("codex");
    });

    it("lists approved launches without env values and revoke removes one", async () => {
        // A fake host pin store: the listing carries display fields only, and the only mutation the
        // section can reach is a delete.
        let pins: ApprovedAgent[] = [
            { fingerprint: "fp1", label: "Claude Code", program: "/usr/bin/npx", root: "/work" },
            { fingerprint: "fp2", label: "Goose", program: "/opt/goose", root: "/work" },
        ];
        const api = {
            listApprovedAgents: async () => pins.map((p) => ({ ...p })),
            revokeApprovedAgent: async (fp: string) => {
                pins = pins.filter((p) => p.fingerprint !== fp);
            },
        };
        const section = buildAssistantSection(buildCtx(), {
            canHostAgents: true,
            approvedAgents: api,
        });
        section.populate(loadSettings());
        const list = () =>
            section.panel.querySelector<HTMLUListElement>(
                'ul[aria-label="Approved agents"]',
            )!;
        await vi.waitFor(() => expect(list().children).toHaveLength(2));
        expect(list().textContent).toContain("/usr/bin/npx");
        expect(list().textContent).toContain("/work");

        list()
            .querySelector<HTMLButtonElement>('button[aria-label="Revoke Goose"]')!
            .click();
        await vi.waitFor(() => expect(list().children).toHaveLength(1));
        expect(pins.map((p) => p.fingerprint)).toEqual(["fp1"]);
        expect(list().textContent).not.toContain("Goose");
    });

    it("hides the approvals list on a host without the listing", () => {
        const section = buildAssistantSection(buildCtx(), {
            canHostAgents: true,
        });
        expect(
            section.panel
                .querySelector('ul[aria-label="Approved agents"]')!
                .closest<HTMLElement>(".koi-set-row")!.hidden,
        ).toBe(true);
    });

    it("is hidden on a host that cannot launch agents", () => {
        const section = buildAssistantSection(buildCtx());
        section.populate(loadSettings());
        expect(
            agentSelect(section.panel).closest<HTMLElement>(".koi-set-row")!
                .hidden,
        ).toBe(true);
    });
});
