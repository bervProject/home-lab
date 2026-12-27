import { describe, it, expect } from 'vitest';
import * as fc from 'fast-check';
import { parseColorMode, readStoredMode, COLOR_MODE_STORAGE_KEY } from './colorMode';

const VALID = ['light', 'dark', 'system'];

// Arbitrary values that are not one of the valid modes (strings, null, undefined, numbers, objects).
const invalidValue = fc
  .oneof(fc.string(), fc.constant(null), fc.constant(undefined), fc.integer(), fc.boolean(), fc.object())
  .filter((v) => !(typeof v === 'string' && VALID.includes(v)));

describe('Feature: dashboard-material-ui-theming, Property 3: Invalid or missing stored values fall back to system', () => {
  /** **Validates: Requirements 3.1, 5.3** */
  it('parseColorMode returns "system" for any invalid value', () => {
    fc.assert(
      fc.property(invalidValue, (v) => {
        expect(parseColorMode(v)).toBe('system');
      }),
      { numRuns: 100 },
    );
  });

  /** **Validates: Requirements 3.1, 5.3** */
  it('readStoredMode returns "system" for invalid or missing stored values', () => {
    fc.assert(
      fc.property(fc.oneof(invalidValue.filter((v) => typeof v === 'string' || v === null)), (v) => {
        const storage = {
          getItem: (key: string) => (key === COLOR_MODE_STORAGE_KEY ? (v as string | null) : null),
        };
        expect(readStoredMode(storage)).toBe('system');
      }),
      { numRuns: 100 },
    );
  });

  /** **Validates: Requirements 3.1, 5.3** */
  it('readStoredMode returns "system" when storage throws', () => {
    const storage = {
      getItem: () => {
        throw new Error('denied');
      },
    };
    expect(readStoredMode(storage)).toBe('system');
  });
});
