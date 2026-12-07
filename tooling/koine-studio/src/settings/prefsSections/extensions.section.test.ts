// @vitest-environment happy-dom
// Settings → Extensions (#1941, #2237): the section wires the gallery to the published registry index, so
// a registry entry shows up next to the bundled ones. gallery.test.tsx covers the gallery itself.
import { afterEach, describe, expect, it, vi } from "vitest";
import { waitFor } from "@testing-library/preact";
import { buildExtensionsSection } from "@/settings/prefsSections/extensions";
import { REGISTRY_INDEX_URL } from "@/extensions/catalogue";

afterEach(() => vi.unstubAllGlobals());

describe("buildExtensionsSection", () => {
    it("lists the registry index's entries next to the bundled catalogue", async () => {
        const index = {
            schemaVersion: 1,
            extensions: [
                {
                    id: "from-registry",
                    version: "1.0.0",
                    apiVersion: "0.1.0",
                    name: "From The Registry",
                    description: "published",
                    license: "MIT",
                    artifact: "artifacts/from-registry-1.0.0.zip",
                    sha256: "a".repeat(64),
                    capabilities: [],
                    contributes: {},
                },
            ],
        };
        const fetch = vi.fn(async () => new Response(JSON.stringify(index)));
        vi.stubGlobal("fetch", fetch);

        const { panel } = buildExtensionsSection({ canHostMcp: false });

        await waitFor(() => expect(panel.textContent).toContain("From The Registry"));
        expect(panel.textContent).toContain("Acme Dark"); // still the bundled catalogue too
        expect(fetch).toHaveBeenCalledWith(REGISTRY_INDEX_URL);
    });
});
