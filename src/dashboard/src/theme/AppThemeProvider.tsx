import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import CssBaseline from '@mui/material/CssBaseline';
import useMediaQuery from '@mui/material/useMediaQuery';
import { ThemeProvider } from '@mui/material/styles';
import { readStoredMode, resolveScheme, writeStoredMode, type ColorMode, type Scheme } from './colorMode';
import { darkTheme, lightTheme } from './themes';

export interface ColorModeContextValue {
  mode: ColorMode;
  scheme: Scheme;
  setMode: (mode: ColorMode) => void;
}

export const ColorModeContext = createContext<ColorModeContextValue>({
  mode: 'system',
  scheme: 'light',
  setMode: () => {},
});

export function useColorMode(): ColorModeContextValue {
  return useContext(ColorModeContext);
}

export function AppThemeProvider({ children }: { children: ReactNode }) {
  const [mode, setModeState] = useState<ColorMode>(() => readStoredMode());
  const systemPrefersDark = useMediaQuery('(prefers-color-scheme: dark)', { noSsr: true });
  const scheme = resolveScheme(mode, systemPrefersDark);

  const setMode = useCallback((next: ColorMode) => {
    setModeState(next);
    writeStoredMode(next);
  }, []);

  const value = useMemo(() => ({ mode, scheme, setMode }), [mode, scheme, setMode]);

  return (
    <ColorModeContext.Provider value={value}>
      <ThemeProvider theme={scheme === 'dark' ? darkTheme : lightTheme}>
        <CssBaseline enableColorScheme />
        {children}
      </ThemeProvider>
    </ColorModeContext.Provider>
  );
}
