// An extension's detail view (issue #1941). The capability disclosure (#1939's CapabilityList) renders
// FIRST, above every action, so a user sees what an extension will reach before they can install it.
// Incompatible / unsupported entries get the reason and no install action at all. Nothing here runs
// an extension: install records it; a capability-declaring one stays disabled until approved.
import { CapabilityList } from '@/extensions/CapabilityList';
import type { CapabilityGrant } from '@/extensions/capabilities';
import {
  compareVersions,
  escalates,
  EXTENSION_API_MIN,
  type Compatibility,
  type GalleryEntry,
  type InstalledExtension,
} from '@/extensions/gallery';

export interface ExtensionDetailProps {
  entry: GalleryEntry;
  compat: Compatibility;
  installed?: InstalledExtension;
  grants: readonly CapabilityGrant[];
  onInstall: (grant: boolean) => void;
  onUninstall: () => void;
  onToggle: (enabled: boolean) => void;
  onApprove: () => void;
  /** `grant`: the update adds capabilities and the user approved them by choosing this action. */
  onUpdate: (grant: boolean) => void;
}

const KIND_LABEL: Record<string, string> = { mcpServers: 'an MCP server' };

function Blocked({ compat }: { compat: Compatibility }) {
  if (compat.status === 'incompatible') {
    return compat.reason === 'older' ? (
      <p class="koi-ext-blocked" role="note">
        Incompatible: targets extension API {compat.requiredApi}, older than the oldest this Koine Studio supports (
        {EXTENSION_API_MIN}).
      </p>
    ) : (
      <p class="koi-ext-blocked" role="note">
        Incompatible: needs extension API {compat.requiredApi}, newer than this Koine Studio supports. Update Koine
        Studio to install it.
      </p>
    );
  }
  if (compat.status === 'unsupported') {
    return (
      <p class="koi-ext-blocked" role="note">
        Unsupported on this host: it contributes {KIND_LABEL[compat.kind] ?? compat.kind}, which this host cannot run.
      </p>
    );
  }
  return null;
}

export function ExtensionDetail(props: ExtensionDetailProps) {
  const { entry, compat, installed, grants } = props;
  const declares = (entry.capabilities ?? []).length > 0;
  // An update is offered only when this host can run the newer version.
  const newer = installed && compat.status === 'installable' && compareVersions(entry.version, installed.entry.version) > 0;
  const asksMore = installed !== undefined && escalates(entry, installed);
  return (
    <section class="koi-ext-detail" aria-label={`${entry.name} details`}>
      <h3 class="koi-ext-detail-name">
        {entry.name} <span class="koi-ext-version">{installed?.entry.version ?? entry.version}</span>
      </h3>
      <p class="koi-ext-detail-meta">
        {entry.author ? `by ${entry.author} · ` : ''}
        {entry.license} · extension API {entry.apiVersion}
      </p>
      <p class="koi-ext-detail-description">{entry.description}</p>

      {/* Approve grants what the INSTALLED version declares, so that is the list shown with it. */}
      <CapabilityList
        extension={installed?.entry ?? entry}
        grants={grants}
        onApprove={installed && !installed.enabled ? props.onApprove : undefined}
      />
      {newer && asksMore ? (
        <section class="koi-ext-update-access" aria-label={`What ${entry.name} ${entry.version} asks for`}>
          <p class="koi-ext-detail-meta">Version {entry.version} asks for more access:</p>
          <CapabilityList extension={entry} grants={grants} />
        </section>
      ) : null}

      <div class="koi-ext-actions">
        {installed ? (
          <>
            <span class="koi-ext-toggle">
              <button
                type="button"
                class="koi-switch"
                role="switch"
                aria-checked={installed.enabled}
                aria-label={`Enable ${entry.name}`}
                onClick={() => props.onToggle(!installed.enabled)}
              >
                <span class="koi-switch-thumb" />
              </button>
              {installed.enabled ? 'Enabled' : 'Disabled'}
            </span>
            {newer ? (
              <button type="button" class="koi-confirm-btn" onClick={() => props.onUpdate(asksMore)}>
                {asksMore ? 'Grant access and update' : 'Update'} to {entry.version}
              </button>
            ) : null}
            <button type="button" class="koi-confirm-btn" onClick={props.onUninstall}>
              Uninstall
            </button>
          </>
        ) : compat.status !== 'installable' ? (
          <Blocked compat={compat} />
        ) : entry.sha256 ? (
          // A registry extension installs disabled; consent comes after, from the list above (#2257).
          <button type="button" class="koi-confirm-btn koi-confirm-btn-primary" onClick={() => props.onInstall(false)}>
            Install disabled
          </button>
        ) : declares ? (
          <>
            <button type="button" class="koi-confirm-btn koi-confirm-btn-primary" onClick={() => props.onInstall(true)}>
              Grant access and install
            </button>
            <button type="button" class="koi-confirm-btn" onClick={() => props.onInstall(false)}>
              Install disabled
            </button>
          </>
        ) : (
          <button type="button" class="koi-confirm-btn koi-confirm-btn-primary" onClick={() => props.onInstall(false)}>
            Install
          </button>
        )}
      </div>
    </section>
  );
}
