import { describe, it, expect } from 'vitest';
import * as fc from 'fast-check';
import { resolveScheme, type ColorMode } from './colorMode';

// Feature: dashboard-material-ui-theming, Property 1: Scheme resolution
describe('Feature: dashboard-material-ui-theming, Property 1: Scheme resolution', () => {
  it('resolves any mode and system preference to the expected scheme', () => {
    // **Validates: Requirements 3.2, 3.3, 4.3, 4.4, 4.5**
    const modeArb = fc.constantFrom<ColorMode>('light', 'dark', 'system');
    fc.assert(
      fc.property(modeArb, fc.boolean(), (mode, systemPrefersDark) => {
        const expected =
          mode === 'light' ? 'light' : mode === 'dark' ? 'dark' : systemPrefersDark ? 'dark' : 'light';
        expect(resolveScheme(mode, systemPrefersDark)).toBe(expected);
      }),
      { numRuns: 100 },
    );
  });
});
