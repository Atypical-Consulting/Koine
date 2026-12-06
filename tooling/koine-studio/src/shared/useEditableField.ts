import type { RefObject, TargetedFocusEvent, TargetedKeyboardEvent } from 'preact';
import { useEffect, useRef } from 'preact/hooks';

// The shared "editable field" primitive for the UNCONTROLLED, implicit blur/Enter-commit family
// (PropertiesPanel's General Name/Description fields and its EditableRow property cells; issue #1385).
// PR #1341 (#992) re-implemented this pattern independently per field, and two of those copies shipped
// the same bug class — a field keyed on its own VALUE instead of the element's stable identity let a
// focus-retaining selection change to a different element skip the remount, so a later blur wrote one
// element's stale, uncommitted text to another. This hook owns the whole contract once:
//
//  - Enter blurs (the commit rides the blur); Escape resets the DOM value to the committed `value`
//    and blurs; blur trims, no-ops on an unchanged (or, unless `commitBlank`, blank) value — resetting
//    the DOM back to `value` — and otherwise calls `onCommit(trimmed)` exactly once.
//  - `key` (=== `identity`) MUST be spread onto the rendered element so a genuine identity change
//    remounts it with the fresh `defaultValue`.
//  - As a second line of defense, an `identity` change also imperatively resets `ref.current.value` —
//    so even a caller that forgets (or mis-derives) the key gets a correct reset instead of a silent
//    wrong-element write. That converts the historical bug class from "possible if a caller mis-keys"
//    to "structurally prevented by the hook".
//
// TWO MODES (#1396). By default the hook edits a PERSISTENT field (everything above): a mistaken/blank/
// unchanged edit resets the DOM value in place and the field stays. Passing `onCancel` opts into
// TRANSIENT-SESSION mode — the field is a temporary row (ExplorerPanel's inline create/rename editor)
// that must DISAPPEAR on cancel rather than reset. In session mode:
//   - `validate(trimmed)` gates the commit. On Enter an invalid value calls `onInvalid()` and KEEPS the
//     edit open (no blur); on blur an invalid (or blank, or unchanged) value calls `onCancel()`.
//   - Escape calls `onCancel()` (not a DOM-value reset — there's no persistent field to reset to).
//   - Blur on a valid, CHANGED value commits exactly once; every other blur outcome — blank, invalid,
//     unchanged, or a `!isConnected` element (the edited entry was removed upstream mid-edit) — cancels.
// The `isConnected` guard lives here (hoisted into `onBlur`) so every session caller is structurally
// protected from committing into an element Preact already unmounted.

export interface EditableFieldParams {
  /** The stable identity this field edits (e.g. `qualifiedName` or `qualifiedName:propertyName`) —
   *  NEVER the field's own value: two elements may share a value, but never an identity. */
  identity: string;
  /** The current committed value (normalized — callers pass it trimmed where trimming matters). */
  value: string;
  /** Called with the trimmed new value on a genuine change (see `commitBlank` for the blank case). */
  onCommit: (next: string) => void;
  /** Opt-in: let a cleared (blank) field commit `''` — e.g. deleting a Description is a real commit.
   *  Off by default: for names/types a blank value is invalid and resets instead. */
  commitBlank?: boolean;
  /** Session mode only (ignored without `onCancel`): return `false` to reject `trimmed`. On Enter this
   *  keeps the edit open and fires `onInvalid`; on blur it cancels the session instead of committing. */
  validate?: (trimmed: string) => boolean;
  /** Session mode only: an invalid commit ATTEMPT happened (a rejected Enter) — the caller shows its
   *  invalid mark and keeps the edit open. */
  onInvalid?: () => void;
  /** Transient-session mode switch: when provided, the field is a temporary session that ENDED without
   *  a commit — Escape, or a blur on a blank/invalid/unchanged value or a `!isConnected` element. */
  onCancel?: () => void;
}

export interface EditableFieldProps<T extends HTMLInputElement | HTMLTextAreaElement> {
  /** `=== identity`. Spread onto the rendered element so an identity change remounts it. */
  key: string;
  ref: RefObject<T | null>;
  defaultValue: string;
  /** Enter → blur (commit rides the blur); Escape → reset the DOM value to `value` + blur. */
  onKeyDown: (e: TargetedKeyboardEvent<T>) => void;
  /** Trim; no-op (reset) on unchanged/blank; otherwise `onCommit(trimmed)`. */
  onBlur: (e: TargetedFocusEvent<T>) => void;
}

export function useEditableField<T extends HTMLInputElement | HTMLTextAreaElement>(
  params: EditableFieldParams,
): EditableFieldProps<T> {
  const { identity, value, onCommit, commitBlank = false, validate, onInvalid, onCancel } = params;
  const ref = useRef<T>(null);
  // Session mode iff a caller opted in via `onCancel` (see the header note). In persistent mode every
  // branch below is byte-identical to the pre-#1396 hook — `validate`/`onInvalid` are inert.
  const session = onCancel !== undefined;

  // The identity-change safety net (see the header note). Runs after every render but only ACTS when
  // `identity` changed since the previous render — never on the field's own typing (uncontrolled typing
  // doesn't re-render at all) and never on a mere parent re-render, which must not clobber an
  // in-progress edit. When the caller spreads `key` correctly the element was already remounted with
  // the fresh `defaultValue`, making this write a harmless no-op.
  const prevIdentity = useRef(identity);
  useEffect(() => {
    if (prevIdentity.current === identity) return;
    prevIdentity.current = identity;
    if (ref.current) ref.current.value = value;
  });

  return {
    key: identity,
    ref,
    defaultValue: value,
    onKeyDown: (e) => {
      const el = e.currentTarget;
      if (e.key === 'Enter') {
        e.preventDefault();
        // Session mode: an invalid name keeps the edit open (report it, don't blur) so the user can fix
        // it in place; a valid one blurs and the commit rides the blur, exactly like persistent mode.
        if (session && validate && !validate(el.value.trim())) {
          onInvalid?.();
          return;
        }
        el.blur();
      } else if (e.key === 'Escape') {
        if (session) {
          // No persistent field to reset to — the whole session ends.
          e.preventDefault();
          onCancel();
        } else {
          el.value = value;
          el.blur();
        }
      }
    },
    onBlur: (e) => {
      const el = e.currentTarget;
      if (session) {
        // A transient session commits ONLY a valid, changed value; every other outcome cancels the
        // session (the row disappears) rather than resetting a DOM value in place.
        if (!el.isConnected) {
          // The edited entry was removed upstream mid-edit — Preact already unmounted this element.
          onCancel();
          return;
        }
        const next = el.value.trim();
        if ((!next && !commitBlank) || (validate && !validate(next)) || next === value) {
          onCancel();
          return;
        }
        onCommit(next);
        return;
      }
      const next = el.value.trim();
      if (next !== value && (next || commitBlank)) onCommit(next);
      else el.value = value;
    },
  };
}
