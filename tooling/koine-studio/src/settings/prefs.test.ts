// @vitest-environment happy-dom
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import { EditorView } from "@codemirror/view";
import {
    mountPreferencesPane,
    segmented,
    startMcpSidecarIfEnabled,
    stringListInput,
    wrapIndex,
    type PrefsCallbacks,
    type PrefsPaneHandle,
} from "@/settings/prefs";
import {
    DEFAULT_SETTINGS,
    loadSettings,
    saveSettings,
    workspaceKeyOf,
    loadWorkspaceOverrides,
    loadKeybindingOverrides,
    resolveKeybindings,
    saveKeybindingOverride,
} from "@/settings/persistence";
import { DEFAULT_BINDINGS } from "@/editor/keybindings";
import { BUILTIN_EMIT_TARGETS } from "@/shared/emitTargets";
import { MCP_CLIENTS } from "@/mcp/mcp";
import type { McpEndpoint } from "@/host/types";

// Flush queued microtasks + timers so the panel's async steps (mcpEndpoint, mcpStop, probe) settle.
const flush = () => new Promise((r) => setTimeout(r, 0));
async function settle(): Promise<void> {
    for (let i = 0; i < 6; i++) await flush();
}

const URL = "http://127.0.0.1:51000/mcp";
// Mirrors the placeholder used by mountPreferencesPane when no live endpoint has resolved (prefs.ts).
const MCP_URL_PLACEHOLDER = "http://127.0.0.1:PORT/mcp";

// Mount the preferences pane (the same two-pane form the gear-launched Settings page embeds) into a fresh
// host appended to the body, then open it. The legacy createPreferences modal was retired (#731), so these
// tests drive the pane the overlay actually mounts. "Open" reproduces the center page's on-show path: a
// repaint (refresh) followed by the explicit MCP sidecar (re)start (startMcpSidecar) — refresh is
// repaint-only since #735 lifted the start out of it. Returns the pane handle for the few tests that drive
// refresh/suspend.
function openPrefs(
    over: Partial<PrefsCallbacks> = {},
): ReturnType<typeof mountPreferencesPane> {
    const host = document.createElement("div");
    document.body.appendChild(host);
    const pane = mountPreferencesPane(host, {
        onChange: () => {},
        mcpEndpoint: async () => ({ url: URL, fallback: false }),
        mcpStop: async () => {},
        mcpHostable: true,
        ...over,
    });
    pane.refresh(); // open: repaint from the live Settings, focus the active tab
    pane.startMcpSidecar(); // ...then (re)start the sidecar on show (issue #735), as the center page does
    return pane;
}

describe("Extensions category (#1941)", () => {
    it("mounts the gallery and passes the host's MCP support to it", () => {
        const pane = openPrefs({ mcpHostable: false });
        const panel = document.getElementById("koi-settings-panel-extensions")!;
        expect(document.getElementById("koi-settings-tab-extensions")).not.toBeNull();
        expect(panel.querySelector('input[aria-label="Search extensions"]')).not.toBeNull();
        // acme-dark contributes an MCP server, which a host without MCP cannot run.
        const acme = panel.querySelector('.koi-ext-card[data-status="unsupported"]');
        expect(acme?.textContent).toContain("Acme Dark");
        pane.destroy();
    });
});

const mcpToggle = () =>
    document.querySelector<HTMLButtonElement>(
        '.koi-switch[aria-label="Enable MCP server"]',
    )!;
const mcpClientSelect = () =>
    document.querySelector<HTMLSelectElement>(
        "#koi-settings-panel-mcp .koi-select",
    )!;
const snippet = () =>
    document.querySelector<HTMLDivElement>(".koi-mcp-snippet")!;
const status = () => document.querySelector<HTMLElement>(".koi-mcp-status")!;
const endpointUrl = () =>
    document.querySelector<HTMLInputElement>(".koi-mcp-control .koi-text")!;
const testBtn = () =>
    [
        ...document.querySelectorAll<HTMLButtonElement>(
            "#koi-settings-panel-mcp .koi-set-action",
        ),
    ].find((b) => b.textContent === "Test connection")!;

describe("Settings → MCP panel", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    it("starts disabled, server off, with the LM Studio HTTP recipe (placeholder URL)", async () => {
        openPrefs();
        await settle();
        expect(mcpToggle().getAttribute("aria-checked")).toBe("false");
        expect(status().dataset.state).toBe("off");
        // Disabled ⇒ no endpoint started ⇒ the HTTP snippet carries the placeholder, not a live URL.
        expect(snippet().textContent).toContain('"url"');
        expect(snippet().textContent).toContain("PORT");
    });

    it("the MCP endpoint URL input carries a non-empty id and name and keeps its aria-label", async () => {
        // This input is appended directly (it bypasses row(), which is what assigns id/name elsewhere),
        // so Chrome's "form field should have an id or name attribute" check flags it. See issue #642.
        openPrefs();
        await settle();
        const url = endpointUrl();
        expect(url.id).toBeTruthy();
        expect(url.getAttribute("name")).toBeTruthy();
        expect(url.getAttribute("aria-label")).toBe("Koine MCP endpoint URL");
    });

    it("enabling starts the sidecar and the snippet picks up the live URL", async () => {
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        openPrefs({ mcpEndpoint });
        await settle();
        mcpToggle().click();
        await settle();
        expect(mcpEndpoint).toHaveBeenCalled();
        expect(endpointUrl().value).toBe(URL);
        expect(snippet().textContent).toContain(URL);
    });

    it("opening Settings with MCP already enabled (re)starts the sidecar and shows the live URL (#735)", async () => {
        // The on-show path is the "open Settings to revive the sidecar" affordance — it must survive the start
        // being lifted out of applyOpenState into an explicit on-show call.
        saveSettings({ ...DEFAULT_SETTINGS, mcpEnabled: true });
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        openPrefs({ mcpEndpoint });
        await settle();
        expect(mcpEndpoint).toHaveBeenCalled();
        expect(endpointUrl().value).toBe(URL);
    });

    it("a disable during the on-open (re)start drops the stale resolve (mcpGen guard) (#735)", async () => {
        // Open with MCP enabled so startMcpSidecar launches; before its endpoint resolves, the user disables
        // MCP. The mcpGen staleness guard must discard the in-flight resolve so it can't repaint a live URL
        // over the just-disabled "Server off" state. A manually-controlled promise makes the race deterministic.
        saveSettings({ ...DEFAULT_SETTINGS, mcpEnabled: true });
        let resolveEndpoint!: (e: McpEndpoint) => void;
        const mcpEndpoint = vi.fn(
            () => new Promise<McpEndpoint>((res) => (resolveEndpoint = res)),
        );
        openPrefs({ mcpEndpoint });
        // The on-open start is in flight (endpoint promise still pending). Disable MCP now.
        mcpToggle().click();
        await settle();
        // The stale on-open endpoint resolves AFTER the disable — the guard must drop it.
        resolveEndpoint({ url: URL, fallback: false });
        await settle();
        expect(status().dataset.state).toBe("off");
        expect(endpointUrl().value).toBe("");
    });

    it("disabling stops the sidecar", async () => {
        const mcpStop = vi.fn(async () => {});
        openPrefs({ mcpStop });
        await settle();
        mcpToggle().click(); // on
        await settle();
        mcpToggle().click(); // off
        await settle();
        expect(mcpStop).toHaveBeenCalled();
        expect(status().dataset.state).toBe("off");
    });

    it("switching to Claude Desktop shows the stdio command recipe", async () => {
        openPrefs();
        await settle();
        const sel = mcpClientSelect();
        sel.value = "claude-desktop";
        sel.dispatchEvent(new Event("change"));
        await settle();
        expect(snippet().textContent).toContain("koine-mcp");
        expect(snippet().textContent).not.toContain('"url"');
    });

    it("Test connection reports the tool count from a stubbed server", async () => {
        const TOOLS = [
            "koine_validate",
            "koine_compile",
            "koine_format",
            "koine_reference",
            "koine_examples",
        ];
        const fetchStub = vi.fn((_url: string, init?: RequestInit) => {
            // `RequestInit['body']` is the whole `BodyInit` union, so stringifying it would risk a
            // default `[object Object]`; this stub is only ever sent a JSON string.
            const body = JSON.parse(init?.body as string) as { method?: string };
            const payload =
                body.method === "initialize"
                    ? { result: { serverInfo: { name: "koine" } } }
                    : { result: { tools: TOOLS.map((name) => ({ name })) } };
            return Promise.resolve(
                new Response(JSON.stringify(payload), {
                    status: 200,
                    headers: { "content-type": "application/json" },
                }),
            );
        });
        const orig = globalThis.fetch;
        globalThis.fetch = fetchStub as unknown as typeof fetch;
        try {
            openPrefs();
            await settle();
            mcpToggle().click(); // enable so the endpoint resolves
            await settle();
            testBtn().click();
            await settle();
            expect(status().dataset.state).toBe("ok");
            expect(status().textContent).toContain("5 tools");
        } finally {
            globalThis.fetch = orig;
        }
    });

    it("on a non-hostable (web) host the toggle is disabled but recipes still render", async () => {
        openPrefs({ mcpHostable: false });
        await settle();
        expect(mcpToggle().disabled).toBe(true);
        expect(snippet().textContent).toContain('"url"');
    });

    it("enabling when the sidecar fails to start surfaces a failure status", async () => {
        openPrefs({ mcpEndpoint: async () => null });
        await settle();
        mcpToggle().click();
        await settle();
        expect(endpointUrl().value).toBe("");
        expect(status().dataset.state).toBe("fail");
    });

    it("renders the recipe as a highlighted CodeMirror view and Copy writes the exact snippet", async () => {
        // The recipe is now a read-only CodeMirror view (.koi-mcp-snippet .cm-editor), not a bare <pre>.
        // Copy must round-trip the exact snippet JSON through the view, preserving JSON.parse for clients.
        const writeText = vi.fn(() => Promise.resolve());
        Object.defineProperty(navigator, "clipboard", {
            value: { writeText },
            configurable: true,
        });

        openPrefs();
        await settle();
        const sel = mcpClientSelect();
        sel.value = "lm-studio";
        sel.dispatchEvent(new Event("change"));
        await settle();

        expect(
            document.querySelector(".koi-mcp-snippet .cm-editor"),
        ).not.toBeNull();

        const expected = MCP_CLIENTS.find((c) => c.id === "lm-studio")!.snippet(
            MCP_URL_PLACEHOLDER,
        );
        const copyBtn = [
            ...document.querySelectorAll<HTMLButtonElement>(
                "#koi-settings-panel-mcp .koi-set-action",
            ),
        ].find((b) => b.textContent === "Copy")!;
        copyBtn.click();
        await settle();

        expect(writeText).toHaveBeenCalledWith(expected);
    });
});

// The representation-independent (re)start concern extracted in #735: a DOM-free helper the Settings
// page calls on show for BOTH the Visual and JSON representations (the JSON one mounts no preferences
// pane, so it can't rely on the pane's open path). It only asks the host to (lazily) (re)spawn the
// sidecar; reflecting the endpoint in the MCP panel stays the Visual pane's job.
describe("startMcpSidecarIfEnabled (#735)", () => {
    const ENABLED = { ...DEFAULT_SETTINGS, mcpEnabled: true };
    const DISABLED = { ...DEFAULT_SETTINGS, mcpEnabled: false };

    beforeEach(() => {
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    it("(re)starts the sidecar on a hostable desktop host when MCP is enabled", async () => {
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        const endpoint = await startMcpSidecarIfEnabled(
            { onChange: () => {}, mcpEndpoint, mcpHostable: true },
            ENABLED,
        );
        expect(mcpEndpoint).toHaveBeenCalledTimes(1);
        expect(endpoint).toEqual({ url: URL, fallback: false });
    });

    it("does nothing when MCP is disabled", async () => {
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        const endpoint = await startMcpSidecarIfEnabled(
            { onChange: () => {}, mcpEndpoint, mcpHostable: true },
            DISABLED,
        );
        expect(mcpEndpoint).not.toHaveBeenCalled();
        expect(endpoint).toBeNull();
    });

    it("does nothing on a non-hostable (browser) host even when enabled", async () => {
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        const endpoint = await startMcpSidecarIfEnabled(
            { onChange: () => {}, mcpEndpoint, mcpHostable: false },
            ENABLED,
        );
        expect(mcpEndpoint).not.toHaveBeenCalled();
        expect(endpoint).toBeNull();
    });

    it("reads loadSettings() when no snapshot is passed", async () => {
        saveSettings({ ...DEFAULT_SETTINGS, mcpEnabled: true });
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        await startMcpSidecarIfEnabled({
            onChange: () => {},
            mcpEndpoint,
            mcpHostable: true,
        });
        expect(mcpEndpoint).toHaveBeenCalledTimes(1);
    });

    it("treats an omitted mcpHostable as hostable (desktop default)", async () => {
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        await startMcpSidecarIfEnabled(
            { onChange: () => {}, mcpEndpoint },
            ENABLED,
        );
        expect(mcpEndpoint).toHaveBeenCalledTimes(1);
    });
});

describe("Settings → Output panel", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    const langOpts = () => [
        ...document.querySelectorAll<HTMLButtonElement>(
            "#koi-settings-panel-output .koi-lang-opt",
        ),
    ];

    it("renders one option per built-in emit target with C# selected by default", () => {
        openPrefs();
        const opts = langOpts();
        // Derived from the shared emit-target list (issue #282), not a hardcoded set, so it tracks the
        // registry — the picker offers exactly the backend's targets (built-ins when offline).
        expect(opts.map((b) => b.dataset.value)).toEqual(
            BUILTIN_EMIT_TARGETS.map((t) => t.id),
        );
        const checked = opts.find(
            (b) => b.getAttribute("aria-checked") === "true",
        );
        expect(checked?.dataset.value).toBe("csharp");
    });

    it("selecting a language commits previewTarget and reports it via onChange", () => {
        const onChange = vi.fn();
        openPrefs({ onChange });
        langOpts()
            .find((b) => b.dataset.value === "python")!
            .click();
        expect(onChange).toHaveBeenCalled();
        const last = onChange.mock.calls[onChange.mock.calls.length - 1][0] as { previewTarget: string };
        expect(last.previewTarget).toBe("python");
        expect(loadSettings().previewTarget).toBe("python");
    });

    it("reflects the persisted target when reopened", () => {
        saveSettings({ ...DEFAULT_SETTINGS, previewTarget: "php" });
        openPrefs();
        const checked = langOpts().find(
            (b) => b.getAttribute("aria-checked") === "true",
        );
        expect(checked?.dataset.value).toBe("php");
    });
});

describe("Settings → About panel", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    it("renders About as the last category tab with the wordmark and four links", () => {
        openPrefs();
        const tabs = [
            ...document.querySelectorAll<HTMLButtonElement>(
                ".koi-settings-tab",
            ),
        ];
        expect(tabs[tabs.length - 1]?.id).toBe("koi-settings-tab-about");
        const panel = document.querySelector("#koi-settings-panel-about")!;
        expect(
            panel.querySelector(".koi-about-wordmark")?.textContent,
        ).toContain("Koine");
        const labels = [...panel.querySelectorAll(".koi-about-link-label")].map(
            (n) => n.textContent,
        );
        expect(labels).toEqual(["GitHub", "Home", "Docs", "Blog"]);
    });

    it('refresh("about") lands directly on the About tab', () => {
        const host = document.createElement("div");
        document.body.appendChild(host);
        const pane = mountPreferencesPane(host, {
            onChange: () => {},
            mcpEndpoint: async () => ({ url: URL, fallback: false }),
            mcpStop: async () => {},
            mcpHostable: true,
        });
        // The deep-link path the Settings overlay uses for the About command (#731): refresh with a category id.
        pane.refresh("about");
        const tab = document.querySelector<HTMLButtonElement>(
            "#koi-settings-tab-about",
        )!;
        expect(tab.getAttribute("aria-selected")).toBe("true");
        expect(
            document.querySelector<HTMLElement>("#koi-settings-panel-about")!
                .hidden,
        ).toBe(false);
    });

    it("fills the build chip on open", async () => {
        openPrefs();
        await settle();
        const chip = document.querySelector<HTMLElement>(
            "#koi-settings-panel-about .koi-about-chip",
        )!;
        expect(chip.hidden).toBe(false);
        expect(chip.textContent).toMatch(/^v/);
    });
});

describe("Settings → User/Workspace scope toggle", () => {
    const ROOTS = ["/Users/me/projects/billing"];
    const KEY = workspaceKeyOf(ROOTS);

    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    // The scope segmented for a given field's accessible label (e.g. "Word wrap scope").
    const scopeGroup = (label: string) =>
        document.querySelector<HTMLElement>(
            `.koi-segmented[aria-label="${label}"]`,
        )!;
    const scopeBtn = (label: string, value: "user" | "workspace") =>
        scopeGroup(label).querySelector<HTMLButtonElement>(
            `.koi-seg[data-value="${value}"]`,
        )!;
    // The Word wrap value toggle (role=switch) — distinct from the scope segmented.
    const wordWrapToggle = () =>
        document.querySelector<HTMLButtonElement>(
            '.koi-switch[aria-label="Word wrap"]',
        )!;
    const formatOnSaveToggle = () =>
        document.querySelector<HTMLButtonElement>(
            '.koi-switch[aria-label="Format on save"]',
        )!;
    const WORD_WRAP_SCOPE = "Word wrap scope";

    it("hides/disables every scope control when no workspace is open", () => {
        openPrefs({ workspaceKey: () => null });
        for (const label of [
            "Output language scope",
            "Format on save scope",
            "Word wrap scope",
            "Language server trace scope",
        ]) {
            const group = scopeGroup(label);
            // Unambiguous, testable state: aria-disabled on the group and disabled on its option buttons.
            expect(group.getAttribute("aria-disabled")).toBe("true");
            for (const b of group.querySelectorAll<HTMLButtonElement>(
                ".koi-seg",
            )) {
                expect(b.disabled).toBe(true);
            }
        }
    });

    it("enables the scope control when a workspace is open, defaulting to User", () => {
        openPrefs({ workspaceKey: () => KEY });
        const group = scopeGroup(WORD_WRAP_SCOPE);
        expect(group.getAttribute("aria-disabled")).toBe("false");
        expect(
            scopeBtn(WORD_WRAP_SCOPE, "user").getAttribute("aria-checked"),
        ).toBe("true");
        expect(
            scopeBtn(WORD_WRAP_SCOPE, "workspace").getAttribute("aria-checked"),
        ).toBe("false");
    });

    it("flipping a row to Workspace persists the current value as an override, leaving the user value untouched", () => {
        saveSettings({ ...DEFAULT_SETTINGS, wordWrap: false });
        const onChange = vi.fn();
        openPrefs({ workspaceKey: () => KEY, onChange });

        // Flip the Word wrap row's scope to Workspace.
        scopeBtn(WORD_WRAP_SCOPE, "workspace").click();

        // The current value (false) is now an explicit workspace override...
        expect(loadWorkspaceOverrides(KEY)).toHaveProperty("wordWrap", false);
        // ...and the user/global value is unchanged.
        expect(loadSettings().wordWrap).toBe(false);
        expect(
            scopeBtn(WORD_WRAP_SCOPE, "workspace").getAttribute("aria-checked"),
        ).toBe("true");
    });

    it("editing the value while scope=Workspace writes to the override, NOT the user settings", () => {
        saveSettings({ ...DEFAULT_SETTINGS, wordWrap: false });
        const onChange = vi.fn();
        openPrefs({ workspaceKey: () => KEY, onChange });

        scopeBtn(WORD_WRAP_SCOPE, "workspace").click();
        onChange.mockClear();
        // Turn word wrap on — this must hit the workspace override, not the user blob.
        wordWrapToggle().click();

        expect(loadWorkspaceOverrides(KEY)).toHaveProperty("wordWrap", true);
        expect(loadSettings().wordWrap).toBe(false); // user value stays put
        // The host is notified with the UNCHANGED user settings (it re-applies effective behaviors itself).
        expect(onChange).toHaveBeenCalled();
        const last = onChange.mock.calls[onChange.mock.calls.length - 1][0] as { wordWrap: boolean };
        expect(last.wordWrap).toBe(false);
    });

    it("editing the value while scope=User writes to the user settings (the existing path)", () => {
        saveSettings({ ...DEFAULT_SETTINGS, wordWrap: false });
        const onChange = vi.fn();
        openPrefs({ workspaceKey: () => KEY, onChange });

        // Scope defaults to User; toggling commits to the global blob.
        wordWrapToggle().click();
        expect(loadSettings().wordWrap).toBe(true);
        expect(loadWorkspaceOverrides(KEY)).not.toHaveProperty("wordWrap");
        const last = onChange.mock.calls[onChange.mock.calls.length - 1][0] as { wordWrap: boolean };
        expect(last.wordWrap).toBe(true);
    });

    it("flipping back to User clears the override and restores the user value in the control", () => {
        saveSettings({ ...DEFAULT_SETTINGS, formatOnSave: true });
        openPrefs({ workspaceKey: () => KEY });
        const FOS_SCOPE = "Format on save scope";

        // Go to Workspace, change the override to false.
        scopeBtn(FOS_SCOPE, "workspace").click();
        formatOnSaveToggle().click(); // override now false
        expect(loadWorkspaceOverrides(KEY)).toHaveProperty(
            "formatOnSave",
            false,
        );

        // Flip back to User: the override is cleared and the control resets to the user value (true).
        scopeBtn(FOS_SCOPE, "user").click();
        expect(loadWorkspaceOverrides(KEY)).not.toHaveProperty("formatOnSave");
        expect(loadSettings().formatOnSave).toBe(true); // user value never moved
        expect(formatOnSaveToggle().getAttribute("aria-checked")).toBe("true");
        expect(scopeBtn(FOS_SCOPE, "user").getAttribute("aria-checked")).toBe(
            "true",
        );
    });

    it("on reopen, a row with an existing override shows Workspace scope and the override value", () => {
        // Seed an override directly, then open with the workspace key.
        saveSettings({ ...DEFAULT_SETTINGS, wordWrap: false });
        const pane = openPrefs({ workspaceKey: () => KEY });
        // No override yet → User.
        expect(
            scopeBtn(WORD_WRAP_SCOPE, "user").getAttribute("aria-checked"),
        ).toBe("true");
        // Create the override, then reopen the pane (refresh re-syncs every control from the live state).
        scopeBtn(WORD_WRAP_SCOPE, "workspace").click();
        wordWrapToggle().click(); // override = true
        pane.refresh();
        expect(
            scopeBtn(WORD_WRAP_SCOPE, "workspace").getAttribute("aria-checked"),
        ).toBe("true");
        // The value control shows the EFFECTIVE (override) value, not the user value.
        expect(wordWrapToggle().getAttribute("aria-checked")).toBe("true");
    });
});

// Task 1 (#732): the shared segmented() control gained roving tabindex + arrow/Home/End keyboard
// navigation (focus follows selection). Exercised here through the Theme toggle (a plain segmented) and
// a disabled scope toggle (no workspace open) so the skip-disabled edge case is pinned.
describe("Settings → segmented() keyboard navigation (#732)", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    const themeGroup = () =>
        document.querySelector<HTMLElement>(
            '.koi-segmented[aria-label="Theme"]',
        )!;
    const themeBtn = (value: "dark" | "light") =>
        themeGroup().querySelector<HTMLButtonElement>(
            `.koi-seg[data-value="${value}"]`,
        )!;
    const press = (el: HTMLElement, key: string): void => {
        el.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true }));
    };

    it("seeds exactly one tabbable option: the checked button is tabindex=0, the other -1", () => {
        saveSettings({ ...DEFAULT_SETTINGS, theme: "dark" });
        openPrefs();
        expect(themeBtn("dark").getAttribute("aria-checked")).toBe("true");
        expect(themeBtn("dark").getAttribute("tabindex")).toBe("0");
        expect(themeBtn("light").getAttribute("tabindex")).toBe("-1");
    });

    it("ArrowRight selects + focuses the next option, moving the roving tabindex and firing onSelect", () => {
        saveSettings({ ...DEFAULT_SETTINGS, theme: "dark" });
        const onChange = vi.fn();
        openPrefs({ onChange });
        press(themeBtn("dark"), "ArrowRight");
        expect(themeBtn("light").getAttribute("aria-checked")).toBe("true");
        expect(themeBtn("light").getAttribute("tabindex")).toBe("0");
        expect(themeBtn("dark").getAttribute("aria-checked")).toBe("false");
        expect(themeBtn("dark").getAttribute("tabindex")).toBe("-1");
        expect(document.activeElement).toBe(themeBtn("light"));
        expect(loadSettings().theme).toBe("light"); // onSelect committed via setTheme
        expect(onChange).toHaveBeenCalled();
    });

    it("ArrowDown also moves to the next option", () => {
        saveSettings({ ...DEFAULT_SETTINGS, theme: "dark" });
        openPrefs();
        press(themeBtn("dark"), "ArrowDown");
        expect(themeBtn("light").getAttribute("aria-checked")).toBe("true");
    });

    it("ArrowLeft / ArrowUp select the previous option, wrapping around the ends", () => {
        saveSettings({ ...DEFAULT_SETTINGS, theme: "dark" });
        openPrefs();
        // From the first option, ArrowLeft wraps to the last.
        press(themeBtn("dark"), "ArrowLeft");
        expect(themeBtn("light").getAttribute("aria-checked")).toBe("true");
        // ArrowUp from the last wraps back to the first.
        press(themeBtn("light"), "ArrowUp");
        expect(themeBtn("dark").getAttribute("aria-checked")).toBe("true");
    });

    it("Home selects the first option, End the last (each moving focus + tabindex)", () => {
        saveSettings({ ...DEFAULT_SETTINGS, theme: "light" });
        openPrefs();
        press(themeBtn("light"), "Home");
        expect(themeBtn("dark").getAttribute("aria-checked")).toBe("true");
        expect(themeBtn("dark").getAttribute("tabindex")).toBe("0");
        expect(document.activeElement).toBe(themeBtn("dark"));
        press(themeBtn("dark"), "End");
        expect(themeBtn("light").getAttribute("aria-checked")).toBe("true");
        expect(document.activeElement).toBe(themeBtn("light"));
    });

    it("arrow navigation skips disabled options: a no-workspace scope toggle stays inert", () => {
        const onChange = vi.fn();
        openPrefs({ workspaceKey: () => null, onChange });
        const group = document.querySelector<HTMLElement>(
            '.koi-segmented[aria-label="Word wrap scope"]',
        )!;
        const workspace = group.querySelector<HTMLButtonElement>(
            '.koi-seg[data-value="workspace"]',
        )!;
        const user = group.querySelector<HTMLButtonElement>(
            '.koi-seg[data-value="user"]',
        )!;
        onChange.mockClear();
        press(user, "ArrowRight");
        // Every option is disabled (no workspace), so arrow nav finds no target: nothing selects, nothing
        // gains tabindex=0, nothing commits.
        expect(workspace.getAttribute("aria-checked")).toBe("false");
        expect(workspace.getAttribute("tabindex")).toBe("-1");
        expect(onChange).not.toHaveBeenCalled();
    });
});

// Task 1 (#791): the shared segmented() control now exposes a group-level setDisabled so
// callers (makeScopeBinding.applyEnabled and the JSON scope toggle) share a single implementation.
describe("segmented().setDisabled (#791)", () => {
    it("setDisabled(true) sets aria-disabled on the group, adds is-disabled class, disables every button", () => {
        const container = document.createElement("div");
        document.body.appendChild(container);
        const seg = segmented<"a" | "b">(
            "Test scope",
            [
                { value: "a", label: "A" },
                { value: "b", label: "B" },
            ],
            () => {},
        );
        container.appendChild(seg.el);

        seg.setDisabled(true);

        expect(seg.el.getAttribute("aria-disabled")).toBe("true");
        expect(seg.el.classList.contains("is-disabled")).toBe(true);
        for (const b of seg.el.querySelectorAll<HTMLButtonElement>(
            ".koi-seg",
        )) {
            expect(b.disabled).toBe(true);
        }
    });

    it("setDisabled(false) reverses aria-disabled, is-disabled class, and re-enables every button", () => {
        const container = document.createElement("div");
        document.body.appendChild(container);
        const seg = segmented<"a" | "b">(
            "Test scope",
            [
                { value: "a", label: "A" },
                { value: "b", label: "B" },
            ],
            () => {},
        );
        container.appendChild(seg.el);

        // First disable, then re-enable.
        seg.setDisabled(true);
        seg.setDisabled(false);

        expect(seg.el.getAttribute("aria-disabled")).toBe("false");
        expect(seg.el.classList.contains("is-disabled")).toBe(false);
        for (const b of seg.el.querySelectorAll<HTMLButtonElement>(
            ".koi-seg",
        )) {
            expect(b.disabled).toBe(false);
        }
    });

    it("setDisabled is safe to call before any set() selection", () => {
        const seg = segmented<"x">(
            "Label",
            [{ value: "x", label: "X" }],
            () => {},
        );
        // Should not throw even though no set() has been called.
        expect(() => seg.setDisabled(true)).not.toThrow();
        expect(() => seg.setDisabled(false)).not.toThrow();
    });
});

// chordFromEvent + prettyChord moved to shared/platform.ts (beside formatChord) and are unit-tested
// there in platform.test.ts. The keyboard-settings tests below still exercise their behavior through
// the dialog (e.g. the 'Ctrl+S' / 'Unbound' chord-display assertions, which run prettyChord).
describe("keyboard settings", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    // A test that intentionally leaves a row armed (the min-modifier guard) would leak its document-level
    // keydown listener into the next test. Escape disarms an armed recorder and is a harmless no-op
    // otherwise, so dispatch it between tests to guarantee no listener survives.
    afterEach(() => {
        document.dispatchEvent(
            new KeyboardEvent("keydown", { key: "Escape", bubbles: true }),
        );
    });

    const rows = () => [
        ...document.querySelectorAll<HTMLElement>(
            "#koi-settings-panel-keyboard .koi-kbd-row",
        ),
    ];
    const rowFor = (id: string) =>
        document.querySelector<HTMLElement>(
            `#koi-settings-panel-keyboard .koi-kbd-row[data-binding-id="${id}"]`,
        )!;
    const chordOf = (id: string) =>
        rowFor(id).querySelector<HTMLElement>(".koi-kbd-chord")!;
    const recordBtn = (id: string) =>
        rowFor(id).querySelector<HTMLButtonElement>(".koi-kbd-record")!;
    const resetBtn = (id: string) =>
        rowFor(id).querySelector<HTMLButtonElement>(".koi-kbd-reset")!;
    const conflictOf = (id: string) =>
        rowFor(id).querySelector<HTMLElement>(".koi-kbd-conflict")!;
    const reassignBtn = (id: string) =>
        rowFor(id).querySelector<HTMLButtonElement>(".koi-kbd-reassign")!;

    // Simulate the recording flow: arm the row, then deliver a keydown to the document-level listener.
    function record(id: string, init: KeyboardEventInit): void {
        recordBtn(id).click();
        document.dispatchEvent(
            new KeyboardEvent("keydown", { bubbles: true, ...init }),
        );
    }

    it("lists all rebindable commands (editor + global), each showing its resolved key", () => {
        openPrefs();
        // Six editor-scope rows + two global-scope rows (command palette, save all) after #432.
        expect(rows()).toHaveLength(8);
        // happy-dom is a non-mac platform, so "Mod" renders as "Ctrl"; F12 has no modifier.
        expect(chordOf("goToDefinition").textContent).toBe("F12");
        expect(chordOf("format").textContent).toBe("Ctrl+S");
        // The three commands #432 folded into the registry (call hierarchy = editor; palette + save-all = global).
        expect(chordOf("callHierarchy").textContent).toBe("Ctrl+Alt+H");
        expect(chordOf("commandPalette").textContent).toBe("Ctrl+K");
        expect(chordOf("saveAll").textContent).toBe("Ctrl+Alt+S");
    });

    it("recording a chord persists the override, updates the display, and fires onKeybindingsChanged", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("format", { key: "j", ctrlKey: true });
        expect(loadKeybindingOverrides().format).toBe("Mod-j");
        expect(onKeybindingsChanged).toHaveBeenCalled();
        expect(chordOf("format").textContent).toBe("Ctrl+J");
    });

    it("per-row Reset restores the default and fires onKeybindingsChanged", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("format", { key: "j", ctrlKey: true });
        expect(loadKeybindingOverrides().format).toBe("Mod-j");

        onKeybindingsChanged.mockClear();
        resetBtn("format").click();
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(resolveKeybindings().format).toBe("Mod-s");
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it("a chord already bound to another command surfaces a conflict and defers the save until confirmed", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        // F12 is go-to-definition's default — recording it onto rename collides.
        record("rename", { key: "F12" });

        const conflict = conflictOf("rename");
        expect(conflict.hidden).toBe(false);
        expect(conflict.getAttribute("role")).toBe("alert");
        expect(conflict.textContent).toContain("Go to definition");
        // Until confirmed, nothing is written.
        expect(loadKeybindingOverrides().rename).toBeUndefined();

        onKeybindingsChanged.mockClear();
        reassignBtn("rename").click();
        expect(loadKeybindingOverrides().rename).toBe("F12");
        // The prior owner is now explicitly unbound ('').
        expect(loadKeybindingOverrides().goToDefinition).toBe("");
        expect(chordOf("goToDefinition").textContent).toBe("Unbound");
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it("Reset all clears every override and fires onKeybindingsChanged", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("format", { key: "j", ctrlKey: true });
        expect(loadKeybindingOverrides().format).toBe("Mod-j");

        onKeybindingsChanged.mockClear();
        document
            .querySelector<HTMLButtonElement>(
                "#koi-settings-panel-keyboard .koi-kbd-reset-all",
            )!
            .click();
        expect(loadKeybindingOverrides()).toEqual({});
        expect(resolveKeybindings()).toEqual(DEFAULT_BINDINGS);
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it('Advanced "Reset to defaults" also clears keybinding overrides', () => {
        saveKeybindingOverride("format", "Mod-d");
        openPrefs();
        const danger = document.querySelector<HTMLButtonElement>(
            "#koi-settings-panel-advanced .koi-set-danger",
        )!;
        danger.click(); // arm
        danger.click(); // confirm
        expect(loadKeybindingOverrides()).toEqual({});
        expect(resolveKeybindings()).toEqual(DEFAULT_BINDINGS);
    });

    it("ignores a modifier-less printable key (binding it would make the character un-typeable)", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("format", { key: "g" }); // a bare letter, no modifier — must be rejected
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(onKeybindingsChanged).not.toHaveBeenCalled();
        expect(chordOf("format").textContent).toBe("Ctrl+S"); // unchanged
    });

    it("warns before letting a remap shadow a reserved editor shortcut, then applies on confirm", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        // Mod-f (Find) is a loaded built-in the registry compartment would shadow — not a rebindable command.
        record("format", { key: "f", ctrlKey: true });
        const conflict = conflictOf("format");
        expect(conflict.hidden).toBe(false);
        expect(conflict.textContent).toContain("Find");
        expect(loadKeybindingOverrides().format).toBeUndefined(); // deferred until confirmed

        reassignBtn("format").click();
        expect(loadKeybindingOverrides().format).toBe("Mod-f");
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it("warns before shadowing a loaded built-in the old hand table missed (Mod-/ = toggleComment)", () => {
        // Mod-/ (toggleComment) is in defaultKeymap but was NOT in the old four-entry RESERVED_CHORDS —
        // this is the exact drift the exhaustive live-keymap derivation fixes.
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("format", { key: "/", ctrlKey: true }); // Mod-/
        const conflict = conflictOf("format");
        expect(conflict.hidden).toBe(false);
        expect(conflict.textContent).toContain("Toggle comment");
        expect(loadKeybindingOverrides().format).toBeUndefined(); // deferred until confirmed

        reassignBtn("format").click();
        expect(loadKeybindingOverrides().format).toBe("Mod-/");
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it("recording a command’s own default drops the override instead of persisting a redundant one", () => {
        openPrefs();
        record("format", { key: "j", ctrlKey: true }); // override away from the default
        expect(loadKeybindingOverrides().format).toBe("Mod-j");
        record("format", { key: "s", ctrlKey: true }); // record the default (Mod-s) back
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(resolveKeybindings().format).toBe("Mod-s");
    });

    // The Reassign flow can hand a command's DEFAULT chord to another command (the prior owner
    // becomes Unbound). Recording that default back — or resetting to it — must then re-run the
    // conflict scan rather than silently double-binding the chord on two rows.
    it("recording a command's own default re-prompts when another command now owns it (post-Reassign)", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        // Give format's default (Mod-s) to rename via the Reassign flow: format becomes Unbound.
        record("rename", { key: "s", ctrlKey: true });
        reassignBtn("rename").click();
        expect(resolveKeybindings().rename).toBe("Mod-s");
        expect(resolveKeybindings().format).toBe("");

        // Recording Mod-s back onto format clashes with rename — defer, don't silently double-bind.
        onKeybindingsChanged.mockClear();
        record("format", { key: "s", ctrlKey: true });
        const conflict = conflictOf("format");
        expect(conflict.hidden).toBe(false);
        expect(conflict.textContent).toContain("Rename symbol");
        expect(loadKeybindingOverrides().format).toBe(""); // still unbound until confirmed
        expect(onKeybindingsChanged).not.toHaveBeenCalled();

        // Confirm: rename unbinds and format's override is DROPPED (default wins, store stays clean).
        reassignBtn("format").click();
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(resolveKeybindings().format).toBe("Mod-s");
        expect(loadKeybindingOverrides().rename).toBe("");
        expect(chordOf("rename").textContent).toBe("Unbound");
        expect(onKeybindingsChanged).toHaveBeenCalled();
    });

    it("per-row Reset re-prompts when another command now owns this command's default (post-Reassign)", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        record("rename", { key: "s", ctrlKey: true });
        reassignBtn("rename").click();

        // Reset targets format's default Mod-s, which rename now owns — prompt, no silent write.
        onKeybindingsChanged.mockClear();
        resetBtn("format").click();
        expect(conflictOf("format").hidden).toBe(false);
        expect(loadKeybindingOverrides().format).toBe(""); // unchanged until confirmed
        expect(onKeybindingsChanged).not.toHaveBeenCalled();

        reassignBtn("format").click();
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(resolveKeybindings().format).toBe("Mod-s");
        expect(loadKeybindingOverrides().rename).toBe("");
    });

    it("suspend disarms the recorder, so no leaked listener rebinds a hidden row", () => {
        const onKeybindingsChanged = vi.fn();
        const pane = openPrefs({ onKeybindingsChanged });
        recordBtn("format").click(); // arm, but never deliver a key
        pane.suspend(); // the page's close-path cleanup
        // The post-suspend keystroke must be ignored — the document listener was torn down on suspend.
        document.dispatchEvent(
            new KeyboardEvent("keydown", {
                key: "k",
                ctrlKey: true,
                bubbles: true,
            }),
        );
        expect(loadKeybindingOverrides().format).toBeUndefined();
        expect(onKeybindingsChanged).not.toHaveBeenCalled();
    });
});

// The raw keybindings.json editor lives in the Advanced panel (#434) but round-trips with the
// Keyboard panel's graphical recorder above — proving that end-to-end (not just the section-level
// pin in advanced.section.test.ts) is the point of this block: Apply must repaint the Keyboard rows,
// a cross-section fan-out only the assembler (prefs.ts) can wire.
describe("Settings → Advanced: raw keybindings.json editor (#434)", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
    });

    const advancedTab = () =>
        document.querySelector<HTMLButtonElement>("#koi-settings-tab-advanced")!;
    const kbdJsonEditor = () =>
        document.querySelector<HTMLElement>(
            "#koi-settings-panel-advanced .koi-kbdjson-editor .cm-editor",
        )!;
    const kbdJsonApply = () =>
        document.querySelector<HTMLButtonElement>(
            "#koi-settings-panel-advanced .koi-kbdjson-apply",
        )!;
    const chordOf = (id: string) =>
        document.querySelector<HTMLElement>(
            `#koi-settings-panel-keyboard .koi-kbd-row[data-binding-id="${id}"] .koi-kbd-chord`,
        )!;

    function typeKbdJson(text: string): void {
        const view = EditorView.findFromDOM(kbdJsonEditor())!;
        view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: text } });
    }

    it("Apply persists the edited overrides, repaints the Keyboard panel, and fires onKeybindingsChanged", () => {
        const onKeybindingsChanged = vi.fn();
        openPrefs({ onKeybindingsChanged });
        advancedTab().click();

        typeKbdJson('{"format": "Mod-j"}');
        kbdJsonApply().click();

        expect(loadKeybindingOverrides()).toEqual({ format: "Mod-j" });
        expect(resolveKeybindings().format).toBe("Mod-j");
        expect(onKeybindingsChanged).toHaveBeenCalledTimes(1);

        // The graphical row (Keyboard panel), never touched directly, reflects the new chord.
        expect(chordOf("format").textContent).toBe("Ctrl+J");
    });
});

// #447: the two Assistant toggles — "Compiler tools" (the agentic loop) and "Constrain AI output to
// the Koine grammar" — are mutually exclusive: a GBNF that only accepts `.koi` cannot also emit the
// tool-call JSON the agentic loop needs, so with both on the grammar silently disables the tools.
// They must exclude each other in the UI (grammar wins), and a legacy persisted both-on state must
// normalize to grammar-on/tools-off on open.
describe("Settings → Assistant: Compiler-tools / grammar mutual exclusion (#447)", () => {
    const toolsToggle = () =>
        document.querySelector<HTMLButtonElement>(
            '.koi-switch[aria-label="Compiler tools"]',
        )!;
    const grammarToggle = () =>
        document.querySelector<HTMLButtonElement>(
            '.koi-switch[aria-label="Constrain AI output to the Koine grammar"]',
        )!;

    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
    });

    it("default (grammar on): the Compiler-tools toggle is disabled so it can never be on alongside", () => {
        saveSettings({ ...DEFAULT_SETTINGS }); // aiConstrainGrammar: true, aiAgenticTools: false
        openPrefs();
        expect(grammarToggle().getAttribute("aria-checked")).toBe("true");
        expect(toolsToggle().getAttribute("aria-checked")).toBe("false");
        expect(toolsToggle().disabled).toBe(true);
    });

    it("enabling grammar disables (and clears) the Compiler-tools toggle", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            aiAgenticTools: false,
            aiConstrainGrammar: false,
        });
        openPrefs();
        expect(toolsToggle().disabled).toBe(false);
        grammarToggle().click(); // grammar on
        expect(grammarToggle().getAttribute("aria-checked")).toBe("true");
        expect(toolsToggle().disabled).toBe(true);
        expect(toolsToggle().getAttribute("aria-checked")).toBe("false");
        expect(loadSettings().aiConstrainGrammar).toBe(true);
        expect(loadSettings().aiAgenticTools).toBe(false);
    });

    it("enabling Compiler-tools disables (and clears) the grammar toggle", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            aiAgenticTools: false,
            aiConstrainGrammar: false,
        });
        openPrefs();
        toolsToggle().click(); // tools on
        expect(toolsToggle().getAttribute("aria-checked")).toBe("true");
        expect(grammarToggle().disabled).toBe(true);
        expect(grammarToggle().getAttribute("aria-checked")).toBe("false");
        expect(loadSettings().aiAgenticTools).toBe(true);
        expect(loadSettings().aiConstrainGrammar).toBe(false);
    });

    it("clicking the disabled (greyed) toggle is a no-op — the both-on state can never be set", () => {
        saveSettings({ ...DEFAULT_SETTINGS }); // grammar on → tools toggle disabled
        openPrefs();
        expect(toolsToggle().disabled).toBe(true);
        // A real user click on a native-disabled <button> dispatches no click event; emulate that contract
        // by firing click() and asserting nothing changed (the native `disabled` is the actual safety net).
        toolsToggle().click();
        expect(toolsToggle().getAttribute("aria-checked")).toBe("false");
        expect(grammarToggle().getAttribute("aria-checked")).toBe("true");
        expect(loadSettings().aiAgenticTools).toBe(false);
        expect(loadSettings().aiConstrainGrammar).toBe(true);
    });

    it("loading a legacy both-on state normalizes to grammar-on / tools-off (and persists it)", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            aiAgenticTools: true,
            aiConstrainGrammar: true,
        });
        openPrefs();
        expect(grammarToggle().getAttribute("aria-checked")).toBe("true");
        expect(toolsToggle().getAttribute("aria-checked")).toBe("false");
        expect(toolsToggle().disabled).toBe(true);
        // The correction is persisted, not just reflected in the DOM.
        expect(loadSettings().aiAgenticTools).toBe(false);
        expect(loadSettings().aiConstrainGrammar).toBe(true);
    });
});

describe("Settings → Display name (#479)", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
    });

    const displayNameInput = () =>
        document.querySelector<HTMLInputElement>("#koi-set-display-name")!;

    it("renders a Display name text input in the Appearance panel, bound to settings.displayName", () => {
        saveSettings({ ...DEFAULT_SETTINGS, displayName: "Ada Lovelace" });
        openPrefs();
        const input = displayNameInput();
        expect(input).not.toBeNull();
        expect(input.type).toBe("text");
        // It lives in the Appearance panel and is populated from the stored display name on open.
        expect(input.closest("#koi-settings-panel-appearance")).not.toBeNull();
        expect(input.value).toBe("Ada Lovelace");
    });

    it("editing the field commits displayName via patchSettings and reports it through onChange", () => {
        const onChange = vi.fn();
        openPrefs({ onChange });
        const input = displayNameInput();
        input.value = "Grace Hopper";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().displayName).toBe("Grace Hopper");
        expect(onChange).toHaveBeenCalled();
        const last = onChange.mock.calls[onChange.mock.calls.length - 1][0] as { displayName: string };
        expect(last.displayName).toBe("Grace Hopper");
    });

    it("trims surrounding whitespace when committing the display name", () => {
        openPrefs();
        const input = displayNameInput();
        input.value = "   Alan Turing   ";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().displayName).toBe("Alan Turing");
    });
});

// mountPreferencesPane is the prefs FORM mounted into an arbitrary container — the gear-launched Settings
// center page (#center-panel-settings) is its only consumer now that the legacy modal is retired (#731).
// It builds the two-pane category rail + control pane and appends it straight into the given container —
// no modal chrome / backdrop — and returns a destroy() that tears the form (and its child CodeMirror
// editors) back down.
describe("Settings → new namespaced controls (#750): Tab size / Editor font / Temperature", () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
    });

    const tabSizeInput = () =>
        document.querySelector<HTMLInputElement>("#koi-set-tab-size")!;
    const editorFontInput = () =>
        document.querySelector<HTMLInputElement>("#koi-set-editor-font")!;
    const temperatureInput = () =>
        document.querySelector<HTMLInputElement>("#koi-set-temperature")!;

    it("Editor → Tab size commits tabSize and lives in the Editor panel", () => {
        openPrefs();
        const input = tabSizeInput();
        expect(input).not.toBeNull();
        expect(input.closest("#koi-settings-panel-editor")).not.toBeNull();
        input.value = "4";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().tabSize).toBe(4);
    });

    it("Appearance → Editor font commits fontFamily and lives in the Appearance panel", () => {
        openPrefs();
        const input = editorFontInput();
        expect(input.type).toBe("text");
        expect(input.closest("#koi-settings-panel-appearance")).not.toBeNull();
        input.value = "JetBrains Mono";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().fontFamily).toBe("JetBrains Mono");
    });

    it("Assistant → Temperature commits aiTemperature and lives in the Assistant panel", () => {
        openPrefs();
        const input = temperatureInput();
        expect(input.closest("#koi-settings-panel-assistant")).not.toBeNull();
        input.value = "0.7";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().aiTemperature).toBe(0.7);
    });

    it("clamps an out-of-range Tab size to 8 on commit", () => {
        openPrefs();
        const input = tabSizeInput();
        input.value = "99";
        input.dispatchEvent(new Event("change"));
        expect(loadSettings().tabSize).toBe(8);
    });

    it("repaints all three controls from settings on open", () => {
        saveSettings({
            ...DEFAULT_SETTINGS,
            tabSize: 6,
            fontFamily: "Fira Code",
            aiTemperature: 1.1,
        });
        openPrefs();
        expect(tabSizeInput().value).toBe("6");
        expect(editorFontInput().value).toBe("Fira Code");
        expect(temperatureInput().value).toBe("1.1");
    });

    it("reports the committed value through onChange", () => {
        const onChange = vi.fn();
        openPrefs({ onChange });
        const input = temperatureInput();
        input.value = "0.9";
        input.dispatchEvent(new Event("change"));
        const last = onChange.mock.calls[
            onChange.mock.calls.length - 1
        ][0] as { aiTemperature: number };
        expect(last.aiTemperature).toBe(0.9);
    });
});

describe("mountPreferencesPane", () => {
    let host: HTMLElement;

    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
        saveSettings({ ...DEFAULT_SETTINGS });
        host = document.createElement("div");
        document.body.appendChild(host);
    });

    // onChange is the only required PrefsCallbacks member; the rest are optional host capabilities a bare
    // mount can omit (no MCP sidecar, no workspace scoping). A no-op cb exercises the pure-form path.
    const noopCb: PrefsCallbacks = { onChange: () => {} };

    it("renders the two-pane form into the provided container (no modal/backdrop)", () => {
        const handle: PrefsPaneHandle = mountPreferencesPane(host, noopCb);
        // Every category rail label renders straight into the container...
        expect(host.textContent).toContain("Appearance");
        expect(host.textContent).toContain("Editor");
        expect(host.textContent).toContain("About");
        // ...as the two-pane layout, mounted in-container rather than as a global modal overlay.
        expect(host.querySelector(".koi-settings-layout")).not.toBeNull();
        expect(document.querySelector(".koi-modal-backdrop")).toBeNull();
        handle.destroy();
    });

    it("populates controls from the current Settings on mount", () => {
        saveSettings({ ...DEFAULT_SETTINGS, displayName: "Ada Lovelace" });
        const handle = mountPreferencesPane(host, noopCb);
        const input = host.querySelector<HTMLInputElement>(
            "#koi-set-display-name",
        )!;
        expect(input.value).toBe("Ada Lovelace");
        handle.destroy();
    });

    it("a bare mount never spawns the sidecar; startMcpSidecar is what (re)starts it on show (#735)", async () => {
        // The modal mounts this pane at app init (long before its first open), so the opt-in server must NOT
        // spawn until the surface is actually shown. The (re)start moved to the explicit startMcpSidecar call.
        saveSettings({ ...DEFAULT_SETTINGS, mcpEnabled: true });
        const mcpEndpoint = vi.fn(async () => ({ url: URL, fallback: false }));
        const handle = mountPreferencesPane(host, {
            onChange: () => {},
            mcpEndpoint,
            mcpHostable: true,
        });
        await settle();
        expect(mcpEndpoint).not.toHaveBeenCalled(); // mounted but never shown → no spawn
        handle.startMcpSidecar(); // the on-show hook
        await settle();
        expect(mcpEndpoint).toHaveBeenCalledTimes(1);
        handle.destroy();
    });

    it("forwards the host's approved-agent list to the Assistant section (ADR 0027)", async () => {
        const listApprovedAgents = vi.fn(async () => [
            { fingerprint: "fp123456789", label: "Goose", program: "/opt/goose", root: "/work" },
        ]);
        const handle = mountPreferencesPane(host, {
            onChange: () => {},
            canHostAgents: true,
            approvedAgents: { listApprovedAgents, revokeApprovedAgent: async () => {} },
        });
        await settle();
        const list = host.querySelector<HTMLUListElement>('ul[aria-label="Approved agents"]')!;
        expect(list.closest<HTMLElement>(".koi-set-row")!.hidden).toBe(false);
        await vi.waitFor(() => expect(list.textContent).toContain("/opt/goose"));
        handle.destroy();
    });

    it("destroy clears the container and tears down the MCP code view", () => {
        const handle = mountPreferencesPane(host, noopCb);
        // The MCP recipe is a read-only CodeMirror view (createJsonView) mounted inside the pane.
        expect(
            host.querySelector(".koi-mcp-snippet .cm-editor"),
        ).not.toBeNull();
        handle.destroy();
        expect(host.children.length).toBe(0);
        expect(
            document.querySelector(".koi-mcp-snippet .cm-editor"),
        ).toBeNull();
    });
});

describe("wrapIndex — pure roving-tabindex wrap arithmetic", () => {
    it("advances forward by 1 in a 3-element list", () => {
        expect(wrapIndex(0, 1, 3)).toBe(1);
    });

    it("wraps forward past the last element", () => {
        expect(wrapIndex(2, 1, 3)).toBe(0);
    });

    it("wraps backward past the first element", () => {
        expect(wrapIndex(0, -1, 3)).toBe(2);
    });

    it("wraps a single-element list to itself in both directions", () => {
        expect(wrapIndex(0, 1, 1)).toBe(0);
        expect(wrapIndex(0, -1, 1)).toBe(0);
    });

    it("returns -1 when length is 0 (empty-guard)", () => {
        expect(wrapIndex(0, 1, 0)).toBe(-1);
    });
});

describe("Settings → Editor: default canvas zoom (#762)", () => {
    beforeEach(() => localStorage.clear());
    afterEach(() => {
        document.body.innerHTML = "";
        vi.restoreAllMocks();
    });

    const zoomInput = () =>
        document.querySelector<HTMLInputElement>(
            "#koi-set-default-canvas-zoom",
        )!;

    it("renders a number control in the Editor panel reflecting the saved defaultCanvasZoom", () => {
        saveSettings({ ...DEFAULT_SETTINGS, defaultCanvasZoom: 150 });
        openPrefs();
        const input = zoomInput();
        expect(input).not.toBeNull();
        expect(input.closest("#koi-settings-panel-editor")).not.toBeNull();
        expect(input.value).toBe("150");
    });

    it("carries an associated <label> and a name/id for accessibility", () => {
        openPrefs();
        const input = zoomInput();
        const label = document.querySelector<HTMLLabelElement>(
            `label[for="${input.id}"]`,
        );
        expect(label?.textContent).toContain("Default canvas zoom");
        expect(input.getAttribute("name")).toBe(input.id);
    });

    it("commits a clamped value through the settings save path on change (9999 → 800)", () => {
        const onChange = vi.fn();
        openPrefs({ onChange });
        const input = zoomInput();
        input.value = "9999";
        input.dispatchEvent(new Event("change"));
        expect(input.value).toBe("800");
        expect(loadSettings().defaultCanvasZoom).toBe(800);
        expect(onChange).toHaveBeenCalled();
    });

    it("clamps a too-small value up to the floor (5 → 10)", () => {
        openPrefs();
        const input = zoomInput();
        input.value = "5";
        input.dispatchEvent(new Event("change"));
        expect(input.value).toBe("10");
        expect(loadSettings().defaultCanvasZoom).toBe(10);
    });
});

describe('Settings → Appearance: "On startup" control (#770)', () => {
    beforeEach(() => {
        document.body.innerHTML = "";
        localStorage.clear();
    });

    afterEach(() => {
        document.body.innerHTML = "";
    });

    const startupSelect = () =>
        document.querySelector<HTMLSelectElement>("#koi-set-on-startup")!;

    it('renders a select in the Appearance panel defaulting to "home"', () => {
        saveSettings({ ...DEFAULT_SETTINGS, startupView: "home" });
        openPrefs();
        const sel = startupSelect();
        expect(sel).not.toBeNull();
        expect(sel.closest("#koi-settings-panel-appearance")).not.toBeNull();
        expect(sel.value).toBe("home");
    });

    it('reflects a stored "lastWorkspace" on open', () => {
        saveSettings({ ...DEFAULT_SETTINGS, startupView: "lastWorkspace" });
        openPrefs();
        expect(startupSelect().value).toBe("lastWorkspace");
    });

    it("has an associated <label> for accessibility", () => {
        openPrefs();
        const sel = startupSelect();
        const label = document.querySelector<HTMLLabelElement>(
            `label[for="${sel.id}"]`,
        );
        expect(label?.textContent).toContain("On startup");
    });

    it('persists "lastWorkspace" and fires onChange when selecting Last workspace', () => {
        const onChange = vi.fn();
        openPrefs({ onChange });
        const sel = startupSelect();
        sel.value = "lastWorkspace";
        sel.dispatchEvent(new Event("change"));
        expect(loadSettings().startupView).toBe("lastWorkspace");
        expect(onChange).toHaveBeenCalled();
    });

    it('persists "home" when switching back to Home screen', () => {
        saveSettings({ ...DEFAULT_SETTINGS, startupView: "lastWorkspace" });
        const onChange = vi.fn();
        openPrefs({ onChange });
        const sel = startupSelect();
        sel.value = "home";
        sel.dispatchEvent(new Event("change"));
        expect(loadSettings().startupView).toBe("home");
        expect(onChange).toHaveBeenCalled();
    });
});

// ---------------------------------------------------------------------------
// stringListInput — reusable string-list control (#785)
// ---------------------------------------------------------------------------

describe("stringListInput — reusable string-list control (#785)", () => {
    it("set() renders one chip per value", () => {
        const { el, set } = stringListInput("Shell args", vi.fn());
        set(["-l", "-i"]);
        const chips = el.querySelectorAll(".koi-chip");
        expect(chips).toHaveLength(2);
        expect(chips[0].querySelector("span")!.textContent).toBe("-l");
        expect(chips[1].querySelector("span")!.textContent).toBe("-i");
    });

    it("set([]) renders no chips", () => {
        const { el, set } = stringListInput("Shell args", vi.fn());
        set([]);
        expect(el.querySelectorAll(".koi-chip")).toHaveLength(0);
    });

    it("adding a blank token is a no-op (no commit, no chip)", () => {
        const onCommit = vi.fn();
        const { el, set } = stringListInput("Shell args", onCommit);
        set(["-l"]);
        const input = el.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        input.value = "   ";
        el.querySelector<HTMLButtonElement>(".koi-string-list-add")!.click();
        expect(onCommit).not.toHaveBeenCalled();
        expect(el.querySelectorAll(".koi-chip")).toHaveLength(1);
    });

    it("adding a token commits the full array", () => {
        const onCommit = vi.fn();
        const { el, set } = stringListInput("Shell args", onCommit);
        set(["-l", "-i"]);
        const input = el.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        input.value = "-x";
        el.querySelector<HTMLButtonElement>(".koi-string-list-add")!.click();
        expect(onCommit).toHaveBeenCalledWith(["-l", "-i", "-x"]);
        expect(el.querySelectorAll(".koi-chip")).toHaveLength(3);
    });

    it("token value is trimmed before commit", () => {
        const onCommit = vi.fn();
        const { el } = stringListInput("Shell args", onCommit);
        const input = el.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        input.value = "  -l  ";
        el.querySelector<HTMLButtonElement>(".koi-string-list-add")!.click();
        expect(onCommit).toHaveBeenCalledWith(["-l"]);
    });

    it("removing a chip commits the remaining array", () => {
        const onCommit = vi.fn();
        const { el, set } = stringListInput("Shell args", onCommit);
        set(["-l", "-i", "-x"]);
        // Remove the second chip
        const removeBtns =
            el.querySelectorAll<HTMLButtonElement>(".koi-chip button");
        removeBtns[1].click();
        expect(onCommit).toHaveBeenCalledWith(["-l", "-x"]);
        expect(el.querySelectorAll(".koi-chip")).toHaveLength(2);
    });

    it("chip remove buttons have accessible aria-label", () => {
        const { el, set } = stringListInput("Shell args", vi.fn());
        set(["-l"]);
        const removeBtn =
            el.querySelector<HTMLButtonElement>(".koi-chip button")!;
        expect(removeBtn.getAttribute("aria-label")).toBe("Remove -l");
    });

    it("add input carries the aria-label", () => {
        const { el } = stringListInput("My label", vi.fn());
        const input = el.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        expect(input.getAttribute("aria-label")).toBe("My label");
    });

    it("pressing Enter in the add input commits the token", () => {
        const onCommit = vi.fn();
        const { el } = stringListInput("Shell args", onCommit);
        const input = el.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        input.value = "-x";
        input.dispatchEvent(
            new KeyboardEvent("keydown", { key: "Enter", bubbles: true }),
        );
        expect(onCommit).toHaveBeenCalledWith(["-x"]);
    });
});

// ---------------------------------------------------------------------------
// Settings → Advanced: terminal shell args row (#785)
// ---------------------------------------------------------------------------

describe("Settings → Advanced: terminal shell args row (#785)", () => {
    let container: HTMLElement;

    function openPrefsWithTerminal(
        extra: Partial<PrefsCallbacks> = {},
        hasIntegratedTerminal = true,
    ): ReturnType<typeof mountPreferencesPane> {
        container = document.createElement("div");
        document.body.append(container);
        const onChange = vi.fn();
        const pane = mountPreferencesPane(container, {
            onChange,
            hasIntegratedTerminal,
            ...extra,
        });
        pane.refresh();
        return pane;
    }

    afterEach(() => {
        container?.remove();
    });

    function shellArgsListEl(): HTMLElement | null {
        return container.querySelector<HTMLElement>(".koi-string-list");
    }

    function shellArgsParentRow(): HTMLElement | null {
        return shellArgsListEl()?.closest<HTMLElement>(".koi-set-row") ?? null;
    }

    it("renders the Terminal shell args row when hasIntegratedTerminal is true", () => {
        openPrefsWithTerminal({}, true);
        expect(shellArgsListEl()).not.toBeNull();
        expect(shellArgsParentRow()?.hidden).toBeFalsy();
    });

    it("shell args row is hidden when hasIntegratedTerminal is false", () => {
        openPrefsWithTerminal({}, false);
        const row = shellArgsParentRow();
        expect(row).not.toBeNull();
        expect(row?.hidden).toBe(true);
    });

    it("shell args row is hidden when hasIntegratedTerminal is omitted", () => {
        // omit hasIntegratedTerminal entirely — defaults to hidden
        container = document.createElement("div");
        document.body.append(container);
        const pane = mountPreferencesPane(container, { onChange: vi.fn() });
        pane.refresh();
        const row = container
            .querySelector<HTMLElement>(".koi-string-list")
            ?.closest<HTMLElement>(".koi-set-row");
        // row exists (in the DOM) but is hidden
        expect(row).not.toBeNull();
        expect(row?.hidden).toBe(true);
    });

    it("populate() repaints the chip list from persisted terminalShellArgs", () => {
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: ["-l", "-i"] });
        openPrefsWithTerminal({}, true);
        const chips = container.querySelectorAll(".koi-chip");
        expect(chips.length).toBeGreaterThanOrEqual(2);
        const texts = Array.from(chips).map(
            (c) => c.querySelector("span")!.textContent,
        );
        expect(texts).toContain("-l");
        expect(texts).toContain("-i");
    });

    it("adding a token commits via patchSettings and fires onChange", () => {
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: [] });
        const onChange = vi.fn();
        openPrefsWithTerminal({ onChange }, true);

        const input = container.querySelector<HTMLInputElement>(
            ".koi-string-list-input",
        )!;
        const addBtn = container.querySelector<HTMLButtonElement>(
            ".koi-string-list-add",
        )!;
        input.value = "-x";
        addBtn.click();

        expect(loadSettings().terminalShellArgs).toContain("-x");
        expect(onChange).toHaveBeenCalled();
    });

    it("removing a chip commits via patchSettings and fires onChange", () => {
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: ["-l", "-i"] });
        const onChange = vi.fn();
        openPrefsWithTerminal({ onChange }, true);

        const removeBtns =
            container.querySelectorAll<HTMLButtonElement>(".koi-chip button");
        removeBtns[0].click();

        const saved = loadSettings().terminalShellArgs;
        expect(saved).not.toContain("-l");
        expect(onChange).toHaveBeenCalled();
    });

    it("populate() re-syncs the chip list on refresh", () => {
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: ["-l"] });
        const pane = openPrefsWithTerminal({}, true);

        // Change backing store and re-open
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: ["-x", "-y"] });
        pane.refresh();

        const chips = container.querySelectorAll(".koi-chip");
        const texts = Array.from(chips).map(
            (c) => c.querySelector("span")!.textContent,
        );
        expect(texts).toContain("-x");
        expect(texts).toContain("-y");
        expect(texts).not.toContain("-l");
    });

    it("Reset clears terminalShellArgs to []", () => {
        saveSettings({ ...DEFAULT_SETTINGS, terminalShellArgs: ["-l", "-i"] });
        openPrefsWithTerminal({}, true);

        // Arm the reset button (first click arms, second resets)
        const resetBtn = Array.from(
            container.querySelectorAll<HTMLButtonElement>("button"),
        ).find((b) => b.textContent === "Reset to defaults")!;
        resetBtn.click(); // arm
        resetBtn.click(); // confirm

        expect(loadSettings().terminalShellArgs).toEqual([]);
    });
});
