import { describe, expect, it } from 'vitest';
import { darkTheme, lightTheme } from './themes';

function channel(v: number): number {
  const c = v / 255;
  return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
}

function luminance(hex: string): number {
  const m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(hex);
  if (!m) throw new Error(`Expected #rrggbb color, got ${hex}`);
  const [r, g, b] = [m[1], m[2], m[3]].map((h) => channel(parseInt(h, 16)));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

describe('theme text contrast (WCAG AA)', () => {
  const themes = { lightTheme, darkTheme };

  for (const [name, theme] of Object.entries(themes)) {
    for (const surface of ['default', 'paper'] as const) {
      it(`${name}: text.primary on background.${surface} is at least 4.5:1`, () => {
        const ratio = contrast(
          theme.palette.text.primary,
          theme.palette.background[surface],
        );
        expect(ratio).toBeGreaterThanOrEqual(4.5);
      });
    }
  }
});
