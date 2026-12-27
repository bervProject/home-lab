import { describe, it, expect } from 'vitest';
import * as fc from 'fast-check';
import { readStoredMode, writeStoredMode, type ColorMode } from './colorMode';

function memoryStorage() {
  const map = new Map<string, string>();
  return {
    getItem: (k: string) => (map.has(k) ? map.get(k)! : null),
    setItem: (k: string, v: string) => {
      map.set(k, v);
    },
  };
}

describe('colorMode stored mode round trip', () => {
  // Feature: dashboard-material-ui-theming, Property 2: Stored mode round trip
  // **Validates: Requirements 5.1, 5.2**
  it('readStoredMode returns the mode written by writeStoredMode', () => {
    fc.assert(
      fc.property(fc.constantFrom<ColorMode>('light', 'dark', 'system'), (mode) => {
        const storage = memoryStorage();
        expect(writeStoredMode(mode, storage)).toBe(true);
        expect(readStoredMode(storage)).toBe(mode);
      }),
      { numRuns: 100 },
    );
  });
});
