import { createTheme, type ThemeOptions } from '@mui/material/styles';

/** Options shared by both themes: brand colors, typography, shape, component defaults. */
const shared: ThemeOptions = {
  palette: {
    primary: { main: '#1976d2' },
    secondary: { main: '#9c27b0' },
  },
  typography: {
    fontFamily: '"Roboto", "Helvetica", "Arial", sans-serif',
  },
  shape: { borderRadius: 8 },
  components: {
    MuiButton: { defaultProps: { disableElevation: true } },
    MuiTextField: { defaultProps: { size: 'small' } },
    MuiTable: { defaultProps: { size: 'small' } },
  },
};

/** Neutral values per mode. Body text contrast is at least 4.5:1 (see the contrast test). */
const neutrals = {
  light: {
    background: { default: '#f5f7fa', paper: '#ffffff' },
    text: { primary: '#1f2933', secondary: '#4b5563' },
  },
  dark: {
    background: { default: '#121212', paper: '#1e1e1e' },
    text: { primary: '#e8eaed', secondary: '#b0b4ba' },
  },
} as const;

function build(mode: 'light' | 'dark') {
  return createTheme({
    ...shared,
    palette: { ...shared.palette, mode, ...neutrals[mode] },
  });
}

export const lightTheme = build('light');
export const darkTheme = build('dark');
