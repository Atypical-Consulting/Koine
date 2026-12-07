// The extension gallery (issue #1941): search + a grid of cards (the template gallery's idiom) + the
// selected extension's detail. All state changes go through gallery.ts's installed store; this
// component only re-reads it. Settings → Extensions hosts it (prefsSections/extensions.ts).
import { useEffect, useState } from 'preact/hooks';
import { ExtensionCard } from '@/extensions/ExtensionCard';
import { ExtensionDetail } from '@/extensions/ExtensionDetail';
import { loadExtensionGrants } from '@/extensions/capabilities';
import { mergeCatalogues } from '@/extensions/catalogue';
import {
  compatibility,
  installExtension,
  loadInstalled,
  matchesQuery,
  setExtensionEnabled,
  uninstallExtension,
  updateExtension,
  type GalleryEntry,
  type HostSupport,
} from '@/extensions/gallery';

export interface GalleryPageProps {
  /** The catalogue to browse: every source's entries, already validated by the compiler in CI. */
  catalogue: readonly GalleryEntry[];
  host: HostSupport;
  /** The registry source (#2237): fetched once on mount, merged by id with the remote entry winning. A
   *  failure leaves {@link catalogue} usable and says so. Fetching never installs anything. */
  remote?: () => Promise<readonly GalleryEntry[]>;
}

export function GalleryPage({ catalogue: local, host, remote }: GalleryPageProps) {
  const [published, setPublished] = useState<readonly GalleryEntry[]>([]);
  const catalogue = mergeCatalogues(local, published);
  const [query, setQuery] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(catalogue[0]?.id ?? null);
  const [installed, setInstalled] = useState(loadInstalled);
  const [grants, setGrants] = useState(loadExtensionGrants);
  const [notice, setNotice] = useState('');

  useEffect(() => {
    let live = true;
    remote?.().then(
      (entries) => live && setPublished(entries),
      () => live && setNotice('The extension registry could not be reached; showing the bundled extensions only.'),
    );
    return () => {
      live = false;
    };
  }, [remote]);

  // An installed extension the catalogue no longer lists still shows, from its own recorded manifest.
  const orphans = Object.values(installed)
    .map((r) => r.entry)
    .filter((e) => !catalogue.some((c) => c.id === e.id));
  const entries = [...catalogue, ...orphans].filter((e) => matchesQuery(e, query));
  const selected = entries.find((e) => e.id === selectedId);

  // Every action goes through the store, then re-reads it: this view is the only writer while it is open.
  const act = (message: string, ok = true) => {
    setInstalled(loadInstalled());
    setGrants(loadExtensionGrants());
    setNotice(ok ? `${message} Some contributions apply after a reload.` : message);
  };

  return (
    <div class="koi-ext-gallery">
      <input
        type="search"
        class="koi-welcome-search-input"
        placeholder="Search extensions"
        aria-label="Search extensions"
        value={query}
        onInput={(e) => setQuery(e.currentTarget.value)}
      />
      {entries.length === 0 ? (
        <p class="koi-welcome-gallery-empty">No extensions match “{query}”.</p>
      ) : (
        <div class="koi-welcome-gallery-grid" role="list" aria-label="Extensions">
          {entries.map((entry) => (
            <div role="listitem" key={entry.id}>
              <ExtensionCard
                entry={entry}
                compat={compatibility(entry, host)}
                installed={installed[entry.id]}
                selected={entry.id === selectedId}
                onSelect={() => setSelectedId(entry.id)}
              />
            </div>
          ))}
        </div>
      )}
      <p class="koi-ext-notice" role="status">
        {notice}
      </p>
      {selected ? (
        <ExtensionDetail
          entry={selected}
          compat={compatibility(selected, host)}
          installed={installed[selected.id]}
          grants={grants[selected.id] ?? []}
          onInstall={(grant) => {
            const rec = installExtension(selected, grant);
            act(rec.enabled ? `Installed ${selected.name}.` : `Installed ${selected.name}, disabled until you grant its access.`);
          }}
          onUninstall={() => {
            uninstallExtension(selected.id);
            act(`Uninstalled ${selected.name}.`);
          }}
          onToggle={(on) =>
            setExtensionEnabled(selected.id, on)
              ? act(`${on ? 'Enabled' : 'Disabled'} ${selected.name}.`)
              : act(`Grant ${selected.name} its access before enabling it.`, false)
          }
          onApprove={() => {
            setExtensionEnabled(selected.id, true, true);
            act(`Granted access to ${selected.name} and enabled it.`);
          }}
          onUpdate={(grant) => {
            const outcome = updateExtension(selected, grant);
            act(
              outcome === 'needs-approval'
                ? `The new version of ${selected.name} asks for more access; nothing changed.`
                : `Updated ${selected.name} to ${selected.version}.`,
              outcome === 'updated',
            );
          }}
        />
      ) : null}
    </div>
  );
}
