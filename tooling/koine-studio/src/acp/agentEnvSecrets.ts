// Custom-agent env values that look like credentials (#2229, ADR 0027 rule 2).
//
// `ai.customAgents[].env` is persisted in the plaintext settings blob and shown in settings.json, so a
// credential-named value never stays there: saving moves it into the encrypted secret store
// (`@/ai/secrets`, keyed `acpEnv:<agentId>:<NAME>`) and persists the entry with the value blanked. A blank
// credential value therefore means "use the stored secret"; removing the env row or the agent deletes it.
// `toAgentSpec` is synchronous, so the secrets live in an in-memory cache warmed at boot and on save;
// a launch awaits `agentSecretsReady()` first, so one issued during the boot warm still gets its value.
//
// The name lists MIRROR the host's (`src-tauri/src/acp.rs`: CREDENTIAL_MARKERS, CODE_LOADING_ENV,
// CODE_LOADING_PREFIXES, is_code_loading, is_credential_name) — keep them in step. The host stays the
// authority: it masks and flags on its own whatever this module decides.
import { loadSecret, saveSecret } from '@/ai/secrets';
import type { AgentEnvVar, CustomAgent } from '@/acp/registry';

const CREDENTIAL_MARKERS = ['KEY', 'TOKEN', 'SECRET', 'PASS', 'PWD', 'PAT', 'AUTH', 'CREDENTIAL'];

const CODE_LOADING_ENV = new Set([
  'NODE_OPTIONS', 'NODE_PATH', 'LD_PRELOAD', 'LD_LIBRARY_PATH', 'PYTHONPATH', 'PYTHONHOME', 'PYTHONSTARTUP',
  'RUBYOPT', 'PERL5OPT', 'BASH_ENV', 'JAVA_TOOL_OPTIONS', 'DOTNET_STARTUP_HOOKS', 'PATH', 'PIP_INDEX_URL',
  'PIP_EXTRA_INDEX_URL', 'UV_INDEX_URL', 'UV_EXTRA_INDEX_URL', 'UV_DEFAULT_INDEX', 'PERL5LIB', 'RUBYLIB',
  'NODE_EXTRA_CA_CERTS', 'LD_AUDIT', 'GIT_ASKPASS', 'SSH_ASKPASS', 'GIT_SSH_COMMAND',
]);
const CODE_LOADING_PREFIXES = ['DYLD_', 'NPM_CONFIG_'];

/** A variable that changes which code runs or where a package runner fetches it from. */
export function isCodeLoadingEnv(name: string): boolean {
  const upper = name.toUpperCase();
  return (
    CODE_LOADING_ENV.has(upper) ||
    CODE_LOADING_PREFIXES.some((p) => upper.startsWith(p)) ||
    upper.endsWith('_PATH') ||
    upper.includes('EXECUTABLE')
  );
}

/** A credential-named variable. Code-loading is tested first, as on the host, so `PAT` never claims a `*_PATH`. */
export function isSecretEnv(name: string): boolean {
  if (isCodeLoadingEnv(name)) return false;
  const upper = name.toUpperCase();
  return CREDENTIAL_MARKERS.some((m) => upper.includes(m));
}

const secretKey = (agentId: string, name: string) => `acpEnv:${agentId}:${name}`;

// Decrypted values by secret key. Only keys known here (warmed or saved this session) are ever deleted.
const cache = new Map<string, string>();

// The boot warm in flight, awaited before a launch reads the cache (`agentSecretsReady`).
let warming: Promise<void> = Promise.resolve();

/** Decrypt the stored secrets the persisted agents reference into the cache. Started (not awaited) at
 *  boot; a launch waits for it through {@link agentSecretsReady}. A key already cached — a value saved
 *  while the warm ran — is newer than the stored one and is never overwritten. */
export function warmAgentSecrets(agents: readonly CustomAgent[]): Promise<void> {
  if (__KOINE_WEB__) return warming; // the web build hosts no agent (#1970)
  const keys = agents.flatMap((a) => (a.env ?? []).filter((e) => isSecretEnv(e.name)).map((e) => secretKey(a.id, e.name)));
  warming = Promise.all(
    keys.map(async (k) => {
      const v = await loadSecret(k);
      if (v && !cache.has(k)) cache.set(k, v);
    }),
  ).then(() => {});
  return warming;
}

/** Resolves once the boot warm has filled the cache (at once when none was started, and on web). */
export function agentSecretsReady(): Promise<void> {
  return warming;
}

/**
 * The agents as they may be persisted: every credential value blanked. A non-blank one is moved into the
 * encrypted store first, and a cached secret whose env row or agent is gone is deleted. Writes are
 * fire-and-forget, like the rest of the best-effort secret store.
 */
export function stashAgentSecrets(agents: readonly CustomAgent[]): CustomAgent[] {
  const live = new Set<string>();
  const out = agents.map((a) => {
    if (!a.env) return a;
    const env = a.env.map((e): AgentEnvVar => {
      if (!isSecretEnv(e.name)) return e;
      const k = secretKey(a.id, e.name);
      live.add(k);
      if (e.value && cache.get(k) !== e.value) {
        cache.set(k, e.value);
        if (!__KOINE_WEB__) void saveSecret(k, e.value);
      }
      return { name: e.name, value: '' };
    });
    return { ...a, env };
  });
  for (const k of [...cache.keys()].filter((k) => !live.has(k))) {
    cache.delete(k);
    if (!__KOINE_WEB__) void saveSecret(k, '');
  }
  return out;
}

/** The env the host is asked to launch with: a blank credential value filled from the cache. */
export function resolveAgentEnv(agentId: string, env: readonly AgentEnvVar[]): AgentEnvVar[] {
  return env.map((e) => ({
    name: e.name,
    value: e.value === '' && isSecretEnv(e.name) ? (cache.get(secretKey(agentId, e.name)) ?? '') : e.value,
  }));
}
