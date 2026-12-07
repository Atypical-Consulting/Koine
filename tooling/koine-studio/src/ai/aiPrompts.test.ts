import { describe, expect, test } from 'vitest';
import { buildExplainPrompt } from '@/ai/aiPrompts';

describe('buildExplainPrompt', () => {
  const SELECTION = 'value Money { amount: Decimal\n  invariant amount >= 0 "non-negative" }';
  const FILE = 'context Sales {\n  value Money { amount: Decimal }\n}';

  test('a non-blank selection is the code explained, wrapped in a ```koine block', () => {
    const out = buildExplainPrompt(SELECTION, FILE);
    // Plain-language, domain-expert framing.
    expect(out.toLowerCase()).toContain('plain language');
    expect(out.toLowerCase()).toContain("doesn't code");
    // Explicitly explanatory, not generative.
    expect(out.toLowerCase()).toContain('do not output');
    expect(out.toLowerCase()).toContain('explanation only');
    // The SELECTION is the wrapped code, not the whole file.
    expect(out).toContain('```koine\n' + SELECTION + '\n```');
    expect(out).not.toContain(FILE);
  });

  test('null selection falls back to the whole file source', () => {
    const out = buildExplainPrompt(null, FILE);
    expect(out).toContain('```koine\n' + FILE + '\n```');
    expect(out.toLowerCase()).toContain('explanation only');
    expect(out.toLowerCase()).toContain('do not output');
  });

  test('a blank/whitespace selection falls back to the whole file source', () => {
    const out = buildExplainPrompt('   \n  ', FILE);
    expect(out).toContain('```koine\n' + FILE + '\n```');
  });
});
