// One gallery tile (issue #1941), reusing the template gallery's card look (koi-welcome-example).
// Manifest text is author-controlled: it is only ever rendered as JSX text children (escaped).
import type { Compatibility, GalleryEntry, InstalledExtension } from '@/extensions/gallery';

export interface ExtensionCardProps {
  entry: GalleryEntry;
  compat: Compatibility;
  installed?: InstalledExtension;
  selected: boolean;
  onSelect: () => void;
}

/** The short status a card shows: installed state first, else why it cannot be installed. */
export function statusLabel(compat: Compatibility, installed?: InstalledExtension): string {
  if (installed) return installed.enabled ? 'Enabled' : 'Disabled';
  if (compat.status === 'incompatible') return 'Incompatible';
  if (compat.status === 'unsupported') return 'Unsupported here';
  return 'Not installed';
}

export function ExtensionCard({ entry, compat, installed, selected, onSelect }: ExtensionCardProps) {
  return (
    <button
      type="button"
      class="koi-welcome-example koi-ext-card"
      aria-pressed={selected}
      data-status={installed ? 'installed' : compat.status}
      onClick={onSelect}
    >
      {entry.icon ? (
        <span class="koi-welcome-example-icon" aria-hidden="true">
          {entry.icon}
        </span>
      ) : null}
      <span class="koi-welcome-example-body">
        <span class="koi-welcome-example-name">
          {entry.name} <span class="koi-ext-version">{installed?.entry.version ?? entry.version}</span>
        </span>
        <span class="koi-welcome-example-blurb">{entry.description}</span>
        <span class="koi-ext-status">{statusLabel(compat, installed)}</span>
      </span>
    </button>
  );
}
