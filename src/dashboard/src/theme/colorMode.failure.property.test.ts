import { describe, it, expect } from 'vitest';
import * as fc from 'fast-check';
import { readStoredMode, writeStoredMode, type ColorMode } from './colorMode';

const modeArb = fc.constantFrom<ColorMode>('light', 'dark', 'system');

const throwingStorage = {
  getItem: (): string | null => {
    throw new Error('storage unavailable');
  },
  setItem: (): void => {
    throw new Error('storage unavailable');
  },
};

describe('colorMode storage failure', () => {
  // Feature: dashboard-material-ui-theming, Property 4: Storage failure is contained
  it('contains storage failures on read and write', () => {
    // **Validates: Requirements 5.4**
    fc.assert(
      fc.property(modeArb, (mode) => {
        expect(() => readStoredMode(throwingStorage)).not.toThrow();
        expect(() => writeStoredMode(mode, throwingStorage)).not.toThrow();
        expect(readStoredMode(throwingStorage)).toBe('system');
        expect(writeStoredMode(mode, throwingStorage)).toBe(false);
      }),
      { numRuns: 100 },
    );
  });
});
