import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/preact';
import { axe } from 'vitest-axe';
import { loadExtensionGrants } from '@/extensions/capabilities';
import { installedContributions, withContributions } from '@/extensions/contributions';
import { BUNDLED_CATALOGUE } from '@/extensions/catalogue';
import { GalleryPage } from '@/extensions/GalleryPage';
import {
  compatibility,
  installExtension,
  loadInstalled,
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
    expect(compatibility(future, desktop)).toEqual({ status: 'incompatible', requiredApi: '0.2.0' });
  });

  it('marks an MCP-server extension unsupported where the host cannot run MCP', () => {
    expect(compatibility(mcp, browser)).toEqual({ status: 'unsupported', kind: 'mcpServers' });
    expect(compatibility(mcp, desktop)).toEqual({ status: 'installable' });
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

describe('GalleryPage', () => {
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
