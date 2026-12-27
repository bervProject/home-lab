import ToggleButton from '@mui/material/ToggleButton';
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup';
import LightModeIcon from '@mui/icons-material/LightMode';
import DarkModeIcon from '@mui/icons-material/DarkMode';
import SettingsBrightnessIcon from '@mui/icons-material/SettingsBrightness';
import { useColorMode } from './AppThemeProvider';
import type { ColorMode } from './colorMode';

export function ColorModeToggle() {
  const { mode, setMode } = useColorMode();

  return (
    <ToggleButtonGroup
      exclusive
      size="small"
      aria-label="Color mode"
      value={mode}
      onChange={(_event, next: ColorMode | null) => {
        if (next !== null) setMode(next);
      }}
    >
      <ToggleButton value="light" aria-label="Light">
        <LightModeIcon fontSize="small" />
      </ToggleButton>
      <ToggleButton value="dark" aria-label="Dark">
        <DarkModeIcon fontSize="small" />
      </ToggleButton>
      <ToggleButton value="system" aria-label="System">
        <SettingsBrightnessIcon fontSize="small" />
      </ToggleButton>
    </ToggleButtonGroup>
  );
}
