import { useState } from 'react';
import { NavLink, Outlet } from 'react-router-dom';
import AppBar from '@mui/material/AppBar';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Drawer from '@mui/material/Drawer';
import IconButton from '@mui/material/IconButton';
import List from '@mui/material/List';
import ListItemButton from '@mui/material/ListItemButton';
import ListItemText from '@mui/material/ListItemText';
import Toolbar from '@mui/material/Toolbar';
import Typography from '@mui/material/Typography';
import useMediaQuery from '@mui/material/useMediaQuery';
import { useTheme } from '@mui/material/styles';
import MenuIcon from '@mui/icons-material/Menu';
import { useAuth } from './auth/AuthContext';
import { useLive } from './live/LiveContext';
import { ColorModeToggle } from './theme/ColorModeToggle';

export const NAV_ITEMS = [
  { to: '/', label: 'Overview', end: true },
  { to: '/jobs', label: 'Jobs' },
  { to: '/volumes', label: 'Volumes' },
  { to: '/browser', label: 'Browser' },
  { to: '/duplicates', label: 'Duplicates' },
  { to: '/rules', label: 'Rules' },
  { to: '/bucket', label: 'Bucket' },
  { to: '/restore', label: 'Restore' },
  { to: '/settings', label: 'Settings' },
];

const STATUS_TEXT = {
  connecting: 'Connecting…',
  connected: 'Live',
  reconnecting: 'Reconnecting…',
  disconnected: 'Disconnected',
} as const;

const STATUS_COLOR = {
  connecting: 'warning',
  connected: 'success',
  reconnecting: 'warning',
  disconnected: 'error',
} as const;

const DRAWER_WIDTH = 220;

export function Layout() {
  const { logout } = useAuth();
  const { status } = useLive();
  const theme = useTheme();
  const matches = useMediaQuery(theme.breakpoints.up('md'), { noSsr: true });
  // Without matchMedia (e.g. jsdom) fall back to the permanent drawer.
  const isDesktop =
    typeof window !== 'undefined' && typeof window.matchMedia !== 'function' ? true : matches;
  const [mobileOpen, setMobileOpen] = useState(false);

  const nav = (
    <Box component="nav" aria-label="Main">
      <List>
        {NAV_ITEMS.map((i) => (
          <ListItemButton
            key={i.to}
            component={NavLink}
            to={i.to}
            end={i.end}
            onClick={() => setMobileOpen(false)}
            sx={{ '&.active': { bgcolor: 'action.selected', fontWeight: 'bold' } }}
          >
            <ListItemText primary={i.label} />
          </ListItemButton>
        ))}
      </List>
    </Box>
  );

  return (
    <Box sx={{ display: 'flex' }}>
      <AppBar position="fixed" sx={{ zIndex: (t) => t.zIndex.drawer + 1 }}>
        <Toolbar sx={{ gap: 1 }}>
          {!isDesktop && (
            <IconButton
              color="inherit"
              edge="start"
              aria-label="Open navigation"
              onClick={() => setMobileOpen(true)}
            >
              <MenuIcon />
            </IconButton>
          )}
          <Typography variant="h6" component="strong" sx={{ flexGrow: 1 }}>
            Backup Manager
          </Typography>
          <Chip
            size="small"
            role="status"
            aria-label="Connection status"
            color={STATUS_COLOR[status]}
            label={STATUS_TEXT[status]}
          />
          <ColorModeToggle />
          <Button color="inherit" type="button" onClick={() => void logout()}>
            Sign out
          </Button>
        </Toolbar>
      </AppBar>
      <Drawer
        variant={isDesktop ? 'permanent' : 'temporary'}
        open={isDesktop || mobileOpen}
        onClose={() => setMobileOpen(false)}
        sx={{
          width: isDesktop ? DRAWER_WIDTH : undefined,
          flexShrink: 0,
          '& .MuiDrawer-paper': { width: DRAWER_WIDTH, boxSizing: 'border-box' },
        }}
      >
        <Toolbar />
        {nav}
      </Drawer>
      <Box component="main" sx={{ flexGrow: 1, p: 2, minWidth: 0 }}>
        <Toolbar />
        <Outlet />
      </Box>
    </Box>
  );
}
