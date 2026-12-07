// Settings → Extensions (issue #1941): mounts the Preact extension gallery into the category rail's
// panel chrome. The gallery owns its own state (the installed store), so populate() is a no-op.
//
// This module must not import prefs.ts (no import cycles).
import { h, render } from "preact";
import { panel } from "@/settings/prefsControls";
import type { PrefsSection } from "@/settings/prefsSections/types";
import { GalleryPage } from "@/extensions/GalleryPage";
import { BUNDLED_CATALOGUE } from "@/extensions/catalogue";
import type { HostSupport } from "@/extensions/gallery";

export function buildExtensionsSection(host: HostSupport): PrefsSection {
    const root = document.createElement("div");
    render(h(GalleryPage, { catalogue: BUNDLED_CATALOGUE, host }), root);
    return { panel: panel("extensions", root), populate: () => {} };
}
