// The capability section of an extension's detail page (issue #1939): the three-tier state, the list
// of what the extension reaches, and — for one that still needs approval — the AUTHOR's rationale.
// That rationale is attacker-controlled text the user reads to decide, so it is only ever rendered as
// a JSX text child (escaped by Preact, never markup) and attributed to the author, not to Koine.
import {
  capabilityState,
  describeCapability,
  ungrantedCapabilities,
  type CapabilityDeclaration,
  type CapabilityGrant,
} from '@/extensions/capabilities';

export interface CapabilityListExtension {
  id: string;
  name: string;
  author?: string;
  capabilities?: readonly CapabilityDeclaration[];
}

export interface CapabilityListProps {
  extension: CapabilityListExtension;
  /** The grants recorded for THIS extension (see loadExtensionGrants). */
  grants?: readonly CapabilityGrant[];
  /** Approve every capability this extension still needs. Omitted → no approve button. */
  onApprove?: () => void;
}

export function CapabilityList({ extension, grants = [], onApprove }: CapabilityListProps) {
  const state = capabilityState(extension, grants);
  if (state === 'no-access') {
    return (
      <section class="ext-capabilities" data-state={state}>
        <p class="ext-capabilities-status">Runs with no special access</p>
      </section>
    );
  }

  const pending = new Set(ungrantedCapabilities(extension, grants));
  const author = extension.author ?? `the author of ${extension.name}`;
  return (
    <section class="ext-capabilities" data-state={state}>
      <p class="ext-capabilities-status">
        {state === 'granted'
          ? 'Enabled with this access'
          : 'Needs your approval — disabled until you grant this access'}
      </p>
      <ul class="ext-capabilities-list">
        {(extension.capabilities ?? []).map((c, i) => (
          <li key={i} data-granted={pending.has(c) ? 'false' : 'true'}>
            <span class="ext-capability-scope">{describeCapability(c)}</span>
            {c.description ? (
              <blockquote class="ext-capability-rationale">
                <span class="ext-capability-attribution">{author} says (not verified by Koine):</span> {c.description}
              </blockquote>
            ) : null}
          </li>
        ))}
      </ul>
      {state === 'needs-approval' && onApprove ? (
        <button type="button" class="ext-capabilities-approve" onClick={onApprove}>
          Grant access to {extension.name}
        </button>
      ) : null}
    </section>
  );
}
