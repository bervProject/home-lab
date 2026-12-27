export type ColorMode = 'light' | 'dark' | 'system';
export type Scheme = 'light' | 'dark';

export const COLOR_MODE_STORAGE_KEY = 'backup-manager.colorMode';

/** Returns the value if it is a valid ColorMode, otherwise 'system'. */
export function parseColorMode(raw: unknown): ColorMode {
  return raw === 'light' || raw === 'dark' || raw === 'system' ? raw : 'system';
}

/** Maps a mode and the OS preference to the scheme to render. */
export function resolveScheme(mode: ColorMode, systemPrefersDark: boolean): Scheme {
  if (mode === 'light') return 'light';
  if (mode === 'dark') return 'dark';
  return systemPrefersDark ? 'dark' : 'light';
}

/** Reads the stored mode. Returns 'system' when absent, invalid, or storage throws. */
export function readStoredMode(storage?: Pick<Storage, 'getItem'>): ColorMode {
  try {
    const target = storage ?? window.localStorage;
    return parseColorMode(target.getItem(COLOR_MODE_STORAGE_KEY));
  } catch {
    return 'system';
  }
}

/** Writes the mode. Returns false instead of throwing when storage is unavailable. */
export function writeStoredMode(mode: ColorMode, storage?: Pick<Storage, 'setItem'>): boolean {
  try {
    const target = storage ?? window.localStorage;
    target.setItem(COLOR_MODE_STORAGE_KEY, mode);
    return true;
  } catch {
    return false;
  }
}
