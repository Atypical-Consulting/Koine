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

describe("buildAssistantSection — panel shape", () => {
    it("builds the koi-settings-panel-assistant tabpanel", () => {
        const ctx = buildCtx();
        const section = buildAssistantSection(ctx);
        expect(section.panel.id).toBe("koi-settings-panel-assistant");
        expect(section.panel.getAttribute("role")).toBe("tabpanel");
    });
});

// #2229: the coding agent and the inline-completions endpoint are two separate groups — the endpoint
// feeds only ghost text, so nothing may read as "the assistant's provider".
describe("buildAssistantSection — agent and inline-completions groups", () => {
    const groups = (panel: HTMLElement) =>
        [...panel.querySelectorAll<HTMLElement>('[role="group"]')].map((g) => ({
            name: document.getElementById(g.getAttribute("aria-labelledby")!)?.textContent,
            hidden: g.hidden,
            text: g.textContent ?? "",
        }));

    it("puts the agent picker and the endpoint fields in separately named groups", () => {
        const section = buildAssistantSection(buildCtx(), { canHostAgents: true });
        document.body.appendChild(section.panel);
        section.populate(loadSettings());
        const [agent, inline] = groups(section.panel);
        expect(agent).toMatchObject({ name: "Coding agent", hidden: false });
        expect(inline.name).toBe("Inline completions");
        expect(inline.text).toContain("API key");
        expect(inline.text).toContain("AI inline completions");
        expect(agent.text).not.toContain("API key");
        expect(inline.text).not.toContain("Coding agent");
    });

    it("hides the agent group on a host that cannot launch agents", () => {
        const section = buildAssistantSection(buildCtx());
        document.body.appendChild(section.panel);
        expect(groups(section.panel)[0]).toMatchObject({ name: "Coding agent", hidden: true });
    });

    it("no longer offers the raw-chat toggles (compiler tools, grammar constraint)", () => {
        const section = buildAssistantSection(buildCtx(), { canHostAgents: true });
        expect(section.panel.querySelector('.koi-switch[aria-label="Compiler tools"]')).toBeNull();
        expect(section.panel.querySelector('.koi-switch[aria-label="Constrain AI output to the Koine grammar"]')).toBeNull();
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
