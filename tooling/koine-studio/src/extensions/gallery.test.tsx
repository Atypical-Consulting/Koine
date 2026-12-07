import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/preact';
import { axe } from 'vitest-axe';
import { loadExtensionGrants } from '@/extensions/capabilities';
import { installedContributions, withContributions } from '@/extensions/contributions';
import { BUNDLED_CATALOGUE, MAX_ARCHIVE_BYTES, fetchRegistryCatalogue, parseRegistryIndex, verifyArtifact } from '@/extensions/catalogue';
import { GalleryPage } from '@/extensions/GalleryPage';
import {
  compareVersions,
  compatibility,
  installExtension,
  kindsOf,
  loadInstalled,
  matchesQuery,
  setExtensionEnabled,
  uninstallExtension,
  updateExtension,
  type GalleryEntry,
} from '@/extensions/gallery';

const entry = (over: Partial<GalleryEntry> & Pick<GalleryEntry, 'id'>): GalleryEntry => ({
  name: over.id,
  version: '1.0.0',
  apiVersion: '0.1.0',
  description: `${over.id} description`,
  license: 'MIT',
  ...over,
});

const netFetch = { kind: 'net:fetch' as const, hosts: ['api.acme.dev'], description: 'syncs your palette' };
const theme = entry({ id: 'acme-theme', contributes: { themes: [{ id: 'acme', label: 'Acme', path: './t.json' }] } });
const fetcher = entry({ id: 'fetcher', capabilities: [netFetch] });
const future = entry({ id: 'future', apiVersion: '0.2.0' });
const mcp = entry({ id: 'mcp-ext', contributes: { mcpServers: [{ id: 'm', label: 'M', command: 'npx', args: [] }] } });

const browser = { canHostMcp: false };
const desktop = { canHostMcp: true };

beforeEach(() => localStorage.clear());

describe('compatibility', () => {
  it('names the required API for an extension newer than this host', () => {
    expect(compatibility(future, desktop)).toEqual({ status: 'incompatible', requiredApi: '0.2.0', reason: 'newer' });
  });

  it('refuses an extension below the never-raised API floor, as the compiler does', () => {
    const ancient = entry({ id: 'ancient', apiVersion: '0.0.9' });

    expect(compatibility(ancient, desktop)).toEqual({ status: 'incompatible', requiredApi: '0.0.9', reason: 'older' });
    render(<GalleryPage catalogue={[ancient]} host={desktop} />);
    expect(screen.getByRole('note').textContent).toContain('older than the oldest');
    expect(screen.queryByRole('button', { name: /install/i })).toBeNull();
  });

  it('marks an MCP-server extension unsupported where the host cannot run MCP', () => {
    expect(compatibility(mcp, browser)).toEqual({ status: 'unsupported', kind: 'mcpServers' });
    expect(compatibility(mcp, desktop)).toEqual({ status: 'installable' });
  });
});

describe('matchesQuery', () => {
  it('skips a stored field that is not a string instead of throwing', () => {
    const stored = { id: 'old-record', name: 'Old', version: '1.0.0', apiVersion: '0.1.0' } as unknown as GalleryEntry;
    localStorage.setItem('koine.studio.extensions', JSON.stringify({ 'old-record': { entry: stored, enabled: true } }));

    expect(matchesQuery(stored, 'old')).toBe(true);
    expect(matchesQuery(stored, 'description')).toBe(false);
    render(<GalleryPage catalogue={[]} host={desktop} />);
    fireEvent.input(screen.getByRole('searchbox', { name: 'Search extensions' }), { target: { value: 'zzz' } });
    expect(screen.getByText(/No extensions match/)).toBeTruthy();
  });
});

describe('compareVersions', () => {
  it('ranks a pre-release below its release', () => {
    expect(compareVersions('1.0.0-beta.1', '1.0.0')).toBeLessThan(0);
    expect(compareVersions('1.2.0', '1.10.0')).toBeLessThan(0);
    expect(compareVersions('2.0.0', '2.0.0+build')).toBe(0);
  });
});

describe('the installed store', () => {
  it('installs a capability-free extension enabled and feeds its contributions to the registries', () => {
    installExtension(theme);

    expect(loadInstalled()['acme-theme'].enabled).toBe(true);
    expect(withContributions('themes', [{ id: 'dark', label: 'Dark' }]).map((t) => t.id)).toEqual(['dark', 'acme']);
  });

  it('withdraws contributions on disable but keeps the record', () => {
    installExtension(theme);
    setExtensionEnabled('acme-theme', false);

    expect(withContributions('themes', []).length).toBe(0);
    expect(installedContributions()).toHaveLength(1);
  });

  it('installs a capability-declaring extension disabled until the user grants access', () => {
    expect(installExtension(fetcher).enabled).toBe(false);
    expect(setExtensionEnabled('fetcher', true)).toBe(false);

    expect(setExtensionEnabled('fetcher', true, true)).toBe(true);
    expect(loadExtensionGrants().fetcher).toEqual([{ kind: 'net:fetch', hosts: ['api.acme.dev'] }]);
  });

  it('never applies an update that adds a capability without approval', () => {
    installExtension(entry({ id: 'fetcher' }));

    expect(updateExtension({ ...fetcher, version: '2.0.0' })).toBe('needs-approval');
    expect(loadInstalled().fetcher.entry.version).toBe('1.0.0');
    expect(updateExtension({ ...fetcher, version: '2.0.0' }, true)).toBe('updated');
    expect(updateExtension({ ...fetcher, version: '2.0.0' })).toBe('up-to-date');
  });

  it('uninstall removes the record and the grants', () => {
    installExtension(fetcher, true);
    uninstallExtension('fetcher');

    expect(loadInstalled()).toEqual({});
    expect(loadExtensionGrants()).toEqual({});
  });
});

describe('installed contributions reach their registries', () => {
  it('maps a command to the existing command it runs, and an MCP server verbatim', () => {
    installExtension(
      entry({
        id: 'acme',
        contributes: {
          commands: [{ id: 'acme.check', title: 'Acme: Check', runs: 'check' }],
          mcpServers: [{ id: 'acme-mcp', label: 'Acme MCP', command: 'npx', args: ['-y', '@acme/mcp'] }],
        },
      }),
    );

    expect(withContributions('commands', [])[0]).toMatchObject({ id: 'acme.check', title: 'Acme: Check', cmdId: 'check' });
    expect(withContributions('mcpServers', [])).toEqual([
      { id: 'acme-mcp', label: 'Acme MCP', command: 'npx', args: ['-y', '@acme/mcp'] },
    ]);
  });

  it('lets an unapproved extension take a same-capability update, still disabled', () => {
    installExtension(fetcher);

    expect(updateExtension({ ...fetcher, version: '1.1.0' })).toBe('updated');
    expect(loadInstalled().fetcher).toMatchObject({ enabled: false, entry: { version: '1.1.0' } });
  });
});

describe('GalleryPage', () => {
  it('never offers an update this host cannot run', () => {
    installExtension(theme);
    render(<GalleryPage catalogue={[{ ...theme, version: '2.0.0', apiVersion: '0.2.0' }]} host={desktop} />);

    expect(screen.queryByRole('button', { name: /update/i })).toBeNull();
  });

  it('updates through the detail view, approving the capabilities the new version adds', () => {
    installExtension(entry({ id: 'fetcher' }));
    render(<GalleryPage catalogue={[{ ...fetcher, version: '2.0.0' }]} host={desktop} />);

    fireEvent.click(screen.getByRole('button', { name: 'Grant access and update to 2.0.0' }));

    expect(loadInstalled().fetcher.entry.version).toBe('2.0.0');
    expect(loadExtensionGrants().fetcher).toEqual([{ kind: 'net:fetch', hosts: ['api.acme.dev'] }]);
  });

  it('renders declared capabilities before any install action is offered', () => {
    const { container } = render(<GalleryPage catalogue={[fetcher]} host={desktop} />);

    const capabilities = container.querySelector('.ext-capabilities')!;
    const install = screen.getByRole('button', { name: 'Grant access and install' });
    expect(capabilities.textContent).toContain('Fetch from: api.acme.dev');
    expect(capabilities.compareDocumentPosition(install) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('shows an incompatible extension with its required API version and no install action', () => {
    render(<GalleryPage catalogue={[future]} host={desktop} />);

    expect(screen.getByRole('note').textContent).toContain('needs extension API 0.2.0');
    expect(screen.queryByRole('button', { name: /install/i })).toBeNull();
  });

  it('shows an extension the host cannot run as unsupported rather than installable', () => {
    render(<GalleryPage catalogue={[mcp]} host={browser} />);

    expect(screen.getByRole('note').textContent).toContain('Unsupported on this host');
    expect(screen.queryByRole('button', { name: /install/i })).toBeNull();
  });

  it('installs, toggles and uninstalls through the detail view', () => {
    render(<GalleryPage catalogue={[theme]} host={browser} />);

    fireEvent.click(screen.getByRole('button', { name: 'Install' }));
    const toggle = screen.getByRole('switch', { name: 'Enable acme-theme' });
    expect(toggle.getAttribute('aria-checked')).toBe('true');
    fireEvent.click(toggle);
    expect(loadInstalled()['acme-theme'].enabled).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Uninstall' }));
    expect(loadInstalled()).toEqual({});
  });

  it('bundles the repository example extensions as its local catalogue', () => {
    expect(BUNDLED_CATALOGUE.map((e) => e.id)).toContain('acme-dark');
  });

  it('has no accessibility violations', async () => {
    const { container } = render(<GalleryPage catalogue={[fetcher, future, mcp, theme]} host={browser} />);

    expect(await axe(container)).toHaveNoViolations();
  });
});

describe('the registry source (#2237)', () => {
  const sha256 = 'a'.repeat(64);
  const indexEntry = (id: string, over: Record<string, unknown> = {}) => ({
    id,
    version: '2.0.0',
    apiVersion: '0.1.0',
    name: `${id} remote`,
    description: 'from the registry',
    license: 'MIT',
    artifact: `artifacts/${id}-2.0.0.zip`,
    sha256,
    capabilities: [netFetch],
    kinds: ['mcpServers'],
    contributes: { mcpServers: [{ id: 'm', label: 'M', command: 'npx', args: [] }] },
    ...over,
  });
  const without = (id: string, field: string) => {
    const e: Record<string, unknown> = indexEntry(id);
    delete e[field];
    return e;
  };

  it('parses entries carrying capabilities, apiVersion and sha256, and drops the rest', () => {
    const parsed = parseRegistryIndex({
      schemaVersion: 1,
      extensions: [indexEntry('good'), without('a', 'capabilities'), without('b', 'sha256'), without('c', 'apiVersion'), 42, null],
    });

    expect(parsed.map((e) => e.id)).toEqual(['good']);
    expect(parsed[0].capabilities).toEqual([netFetch]);
    expect(kindsOf(parsed[0])).toEqual(['mcpServers']);
  });

  it('refuses what the CLI refuses, so a malformed entry can never reach the gallery', () => {
    const bad = [
      indexEntry('Bad_Id'),
      indexEntry('not-semver', { apiVersion: 'latest' }),
      indexEntry('off-folder', { artifact: 'https://raw.githubusercontent.com/attacker/x/main/evil.zip' }),
      indexEntry('not-archive', { artifact: 'artifacts/x' }),
      indexEntry('null-cap', { capabilities: [null] }),
      indexEntry('string-scope', { capabilities: [{ kind: 'fs:read', paths: 'docs' }] }),
      indexEntry('object-contribution', { contributes: { themes: {} } }),
    ];
    const parsed = parseRegistryIndex({ extensions: [...bad, indexEntry('good'), indexEntry('good', { version: '9.0.0' })] });

    expect(parsed.map((e) => [e.id, e.version])).toEqual([['good', '2.0.0']]); // a repeated id keeps its first entry
  });

  it('reads nothing from a malformed index', () => {
    expect(parseRegistryIndex(null)).toEqual([]);
    expect(parseRegistryIndex({ extensions: {} })).toEqual([]);
  });

  it('lists remote entries next to bundled ones, the remote version winning by id', async () => {
    const remote = async () => parseRegistryIndex({ extensions: [indexEntry('acme-theme'), indexEntry('remote-only')] });
    render(<GalleryPage catalogue={[theme, fetcher]} host={browser} remote={remote} />);

    expect(await screen.findByText('remote-only remote')).toBeTruthy();
    const cards = within(screen.getByRole('list', { name: 'Extensions' })).getAllByRole('listitem').map((li) => li.textContent);
    expect(cards).toHaveLength(3);
    expect(cards.some((c) => c?.includes('acme-theme remote'))).toBe(true);
  });

  it('treats a remote entry exactly like a local one: unsupported here, capabilities before install', async () => {
    const remote = async () => parseRegistryIndex({ extensions: [indexEntry('remote-only')] });
    const { container } = render(<GalleryPage catalogue={[]} host={browser} remote={remote} />);

    fireEvent.click(await screen.findByText('remote-only remote'));
    expect(screen.getByRole('note').textContent).toContain('Unsupported on this host');
    expect(container.querySelector('.ext-capabilities')!.textContent).toContain('Fetch from: api.acme.dev');
    expect(screen.queryByRole('button', { name: /install/i })).toBeNull();
  });

  it('keeps the bundled catalogue usable and says so when the registry cannot be reached', async () => {
    const remote = async (): Promise<GalleryEntry[]> => {
      throw new Error('offline');
    };
    render(<GalleryPage catalogue={[theme]} host={browser} remote={remote} />);

    await screen.findByText(/registry could not be reached/i);
    fireEvent.click(screen.getByRole('button', { name: 'Install' }));
    expect(loadInstalled()['acme-theme']).toBeTruthy();
  });

  it('fetches the index over fetch and refuses a non-OK response', async () => {
    const ok = async () => new Response(JSON.stringify({ extensions: [indexEntry('remote-only')] }));
    const down = async () => new Response('nope', { status: 503 });

    expect((await fetchRegistryCatalogue('https://registry.test/index.json', ok)).map((e) => e.id)).toEqual(['remote-only']);
    await expect(fetchRegistryCatalogue('https://registry.test/index.json', down)).rejects.toThrow('503');
  });
});

describe('registry install integrity (#2257)', () => {
  // SHA-256('abc'), the FIPS 180-2 test vector — an independent expected value, not one recomputed here.
  const ABC = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad';
  const url = 'https://raw.githubusercontent.com/Atypical-Consulting/koine-extensions/main/artifacts/signed-2.0.0.zip';
  const published = (sha256: string) =>
    parseRegistryIndex({
      extensions: [
        {
          id: 'signed',
          version: '2.0.0',
          apiVersion: '0.1.0',
          name: 'Signed',
          license: 'MIT',
          artifact: 'artifacts/signed-2.0.0.zip',
          sha256,
          capabilities: [netFetch],
        },
      ],
    })[0];
  const serving = (body: BodyInit | null, status = 200) =>
    vi.fn(async (input: RequestInfo | URL) => {
      if (input !== url) throw new TypeError("not the entry's artifact URL");
      return new Response(body, { status });
    });

  afterEach(() => vi.unstubAllGlobals());

  it('keeps the artifact URL, resolved against the index, and the pinned digest', () => {
    expect(published(ABC)).toMatchObject({ artifact: url, sha256: ABC });
  });

  it('accepts an archive whose SHA-256 matches the index, in either case', async () => {
    await expect(verifyArtifact(published(ABC), serving('abc'))).resolves.toBeUndefined();
    await expect(verifyArtifact(published(ABC.toUpperCase()), serving('abc'))).resolves.toBeUndefined();
  });

  it('refuses a mismatched archive with the CLI\'s integrity message', async () => {
    await expect(verifyArtifact(published(ABC), serving('abd'))).rejects.toThrow(
      `Integrity check failed: '${url}' has SHA-256 a52d159f262b2c6ddb724a61840befc36eb30c88877a4030b65cbe86298449c9, expected ${ABC}.`,
    );
  });

  it('refuses an unreachable archive and a non-OK response, as the CLI does', async () => {
    const offline = vi.fn(async () => {
      throw new TypeError('Failed to fetch');
    });
    await expect(verifyArtifact(published(ABC), offline)).rejects.toThrow(`Downloading '${url}' failed: Failed to fetch`);
    await expect(verifyArtifact(published(ABC), serving('gone', 404))).rejects.toThrow(`Downloading '${url}' failed: HTTP 404.`);
  });

  it('refuses an archive over the CLI\'s size cap without reading it', async () => {
    const huge = vi.fn(async () => new Response('x', { headers: { 'content-length': String(129 * 1024 * 1024) } }));
    await expect(verifyArtifact(published(ABC), huge)).rejects.toThrow('larger than the 134217728-byte limit');
  });

  it('refuses an archive over the cap that sends no content-length, without reading it to the end', async () => {
    const chunk = new Uint8Array(16 * 1024 * 1024); // up to 32 × 16 MiB = 512 MiB, one buffer re-sent
    let sent = 0;
    const body = new ReadableStream<Uint8Array>({ pull: (c) => (sent++ < 32 ? c.enqueue(chunk) : c.close()) });
    const chunked = vi.fn(async () => new Response(body));

    await expect(verifyArtifact(published(ABC), chunked)).rejects.toThrow(`larger than the ${MAX_ARCHIVE_BYTES}-byte limit`);
    expect(sent).toBeLessThan(16); // it stops just past 128 MiB, never draining the stream
  });

  it('updates a registry extension only once its archive verifies', async () => {
    installExtension({ ...published(ABC), version: '1.0.0' });
    vi.stubGlobal('fetch', serving('tampered'));
    render(<GalleryPage catalogue={[]} host={desktop} remote={async () => [published(ABC)]} />);

    fireEvent.click(await screen.findByText('Signed'));
    fireEvent.click(screen.getByRole('button', { name: /update to 2\.0\.0/i }));

    expect((await screen.findByText(/Integrity check failed/)).textContent).toContain('Nothing changed.');
    expect(loadInstalled().signed.entry.version).toBe('1.0.0');
  });

  it('starts one download however often the install button is clicked', async () => {
    const fetchSpy = serving('abc');
    vi.stubGlobal('fetch', fetchSpy);
    render(<GalleryPage catalogue={[]} host={desktop} remote={async () => [published(ABC)]} />);

    fireEvent.click(await screen.findByText('Signed'));
    const install = screen.getByRole('button', { name: 'Install disabled' });
    fireEvent.click(install);
    fireEvent.click(install);

    await screen.findByText(/Installed Signed/);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it('writes nothing from the gallery when the archive does not match', async () => {
    vi.stubGlobal('fetch', serving('tampered'));
    render(<GalleryPage catalogue={[]} host={desktop} remote={async () => [published(ABC)]} />);

    fireEvent.click(await screen.findByText('Signed'));
    fireEvent.click(screen.getByRole('button', { name: 'Install disabled' }));

    expect((await screen.findByText(/Integrity check failed/)).textContent).toContain('Nothing was installed.');
    expect(loadInstalled()).toEqual({});
    expect(loadExtensionGrants()).toEqual({});
  });

  it('writes nothing from the gallery when the archive cannot be downloaded', async () => {
    vi.stubGlobal('fetch', serving('gone', 503));
    render(<GalleryPage catalogue={[]} host={desktop} remote={async () => [published(ABC)]} />);

    fireEvent.click(await screen.findByText('Signed'));
    fireEvent.click(screen.getByRole('button', { name: 'Install disabled' }));

    expect((await screen.findByText(/failed: HTTP 503/)).textContent).toContain('Nothing was installed.');
    expect(loadInstalled()).toEqual({});
  });

  it('lands a verified remote install disabled, enabling it only once the user consents', async () => {
    vi.stubGlobal('fetch', serving('abc'));
    render(<GalleryPage catalogue={[]} host={desktop} remote={async () => [published(ABC)]} />);

    fireEvent.click(await screen.findByText('Signed'));
    expect(screen.queryByRole('button', { name: 'Grant access and install' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Install disabled' }));

    await screen.findByText(/Installed Signed, disabled until you grant its access/);
    expect(loadInstalled().signed.enabled).toBe(false);
    expect(loadExtensionGrants()).toEqual({});

    fireEvent.click(screen.getByRole('button', { name: 'Grant access to Signed' }));
    expect(loadInstalled().signed.enabled).toBe(true);
    expect(loadExtensionGrants().signed).toEqual([{ kind: 'net:fetch', hosts: ['api.acme.dev'] }]);
  });

  it('never enables a registry entry at install, even a capability-free one or with a grant', () => {
    const plain = { ...published(ABC), id: 'plain', capabilities: [] };
    expect(installExtension(plain).enabled).toBe(false);
    expect(installExtension(published(ABC), true).enabled).toBe(false);
    expect(loadExtensionGrants()).toEqual({});
    expect(setExtensionEnabled('plain', true)).toBe(true);
  });
});
