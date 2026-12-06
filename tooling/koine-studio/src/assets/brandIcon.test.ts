// The bundle icon (koine-app-icon.svg) is the brand tile inset to Apple's icon grid.
// A comment is not a check: this fails if the artwork drifts apart (#1918).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const read = (name: string) =>
  readFileSync(join(process.cwd(), 'src/assets/brand', name), 'utf8'); // cwd = tooling/koine-studio

// Inner markup of the root <svg>, comments stripped, whitespace collapsed.
const inner = (svg: string) =>
  svg
    .replace(/<!--[\s\S]*?-->/g, '')
    .replace(/^\s*<svg[^>]*>/, '')
    .replace(/<\/svg>\s*$/, '')
    .replace(/\s+/g, ' ')
    .trim();

describe('brand icons', () => {
  it('koine-app-icon.svg is the tile artwork inset to 83.6%', () => {
    const wrapper = /^<g transform="translate\(9\.84, 9\.84\) scale\(0\.836\)">(.*)<\/g>$/;
    const match = wrapper.exec(inner(read('koine-app-icon.svg')));
    expect(match, 'app icon must wrap the tile in the 83.6% inset <g>').not.toBeNull();
    expect(match![1].trim()).toBe(inner(read('koine-icon-tile.svg')));
  });
});
