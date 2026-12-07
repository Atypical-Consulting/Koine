import type { Meta, StoryObj } from '@storybook/preact-vite';
import { GalleryPage } from '@/extensions/GalleryPage';
import { installExtension, type GalleryEntry } from '@/extensions/gallery';

// The extension gallery (#1941) in each state its detail view can show: installable with a capability
// disclosure, incompatible (newer extension API), unsupported on this host (an MCP server in the
// browser), installed with its access granted, and installed but still needing approval. Each story
// seeds the installed store in localStorage before rendering; the Storybook/Chromium project runs axe.

const entry = (over: Partial<GalleryEntry> & Pick<GalleryEntry, 'id' | 'name'>): GalleryEntry => ({
  version: '1.0.0',
  apiVersion: '0.1.0',
  description: 'A worked example extension.',
  license: 'MIT',
  author: 'Acme',
  icon: '🧩',
  ...over,
});

const syncer = entry({
  id: 'acme-sync',
  name: 'Acme Sync',
  description: 'Syncs your palette with the Acme cloud.',
  capabilities: [{ kind: 'net:fetch', hosts: ['api.acme.dev'], description: 'Downloads your shared palette.' }],
});
const future = entry({ id: 'acme-next', name: 'Acme Next', apiVersion: '0.2.0' });
const mcp = entry({
  id: 'acme-mcp',
  name: 'Acme MCP',
  contributes: { mcpServers: [{ id: 'acme', label: 'Acme', command: 'npx', args: ['-y', '@acme/mcp'] }] },
});

const meta: Meta<typeof GalleryPage> = {
  title: 'Extensions/GalleryPage',
  component: GalleryPage,
  args: { host: { canHostMcp: false } },
};
export default meta;
type Story = StoryObj<typeof GalleryPage>;

/** Render with a fresh installed store, after `seed` has run. */
const seeded = (seed: () => void = () => {}) => (args: Parameters<typeof GalleryPage>[0]) => {
  localStorage.clear();
  seed();
  return <GalleryPage {...args} />;
};

export const Installable: Story = { args: { catalogue: [syncer, future, mcp] }, render: seeded() };

export const Incompatible: Story = { args: { catalogue: [future, syncer] }, render: seeded() };

export const UnsupportedOnThisHost: Story = { args: { catalogue: [mcp, syncer] }, render: seeded() };

export const InstalledWithAccessGranted: Story = {
  args: { catalogue: [syncer] },
  render: seeded(() => installExtension(syncer, true)),
};

export const InstalledNeedsApproval: Story = {
  args: { catalogue: [syncer] },
  render: seeded(() => installExtension(syncer)),
};
