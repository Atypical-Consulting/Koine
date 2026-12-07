// @vitest-environment happy-dom
// #1970 Task 12: the web build ships NO assistant. `__KOINE_WEB__` is a build-time define (vite.config.ts);
// vitest maps it to `globalThis.__KOINE_WEB__ === true`, so these tests flip it per test. The bundle half
// of the guarantee (no `@anthropic-ai/sdk` / `openai` in `dist/`) is proven by `npm run build:web`.
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { mountPreferencesPane } from '@/settings/prefs';
import { DEFAULT_SETTINGS, loadSettings, saveSettings } from '@/settings/persistence';
import { initSecrets, saveApiKey } from '@/settings/secrets';
import { requestInline } from '@/ai/inlineCompletionClient';

const noopCb = { onChange: () => {}, onClose: () => {} };

beforeEach(() => {
  document.body.innerHTML = '';
  localStorage.clear();
  saveSettings({ ...DEFAULT_SETTINGS });
});
afterEach(() => vi.unstubAllGlobals());

function settingsCategories(): string[] {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mountPreferencesPane(host, noopCb);
  return [...host.querySelectorAll('[id^="koi-settings-panel-"]')].map((p) => p.id.replace('koi-settings-panel-', ''));
}

describe('the web build has no assistant (#1970)', () => {
  it('desktop keeps the Assistant settings category', () => {
    expect(settingsCategories()).toContain('assistant');
  });

  it('web drops the Assistant settings category, and with it the API-key field', () => {
    vi.stubGlobal('__KOINE_WEB__', true);
    const categories = settingsCategories();
    expect(categories).not.toContain('assistant');
    expect(categories).toContain('mcp');
    expect(document.querySelector('input[type="password"]')).toBeNull();
  });

  it('web stores no LLM API key in the browser secret store', async () => {
    vi.stubGlobal('__KOINE_WEB__', true);
    await initSecrets();
    await saveApiKey('sk-should-not-be-kept');
    expect(loadSettings().aiApiKey).toBe('');
  });

  it('web never calls an inline-completion provider, even with one configured', async () => {
    vi.stubGlobal('__KOINE_WEB__', true);
    const fetchSpy = vi.spyOn(globalThis, 'fetch');
    saveSettings({ ...DEFAULT_SETTINGS, aiProvider: 'openai', aiBaseUrl: 'http://localhost:1234/v1' });
    await expect(requestInline({ before: 'context A {', after: '}' } as never, new AbortController().signal)).resolves.toBeNull();
    expect(fetchSpy).not.toHaveBeenCalled();
  });
});
