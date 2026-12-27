import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import CircularProgress from '@mui/material/CircularProgress';
import Container from '@mui/material/Container';
import Typography from '@mui/material/Typography';
import { Route, Routes } from 'react-router-dom';
import type { ApiClient } from './api/client';
import type { HubLike } from './api/hub';
import { AuthProvider, useAuth } from './auth/AuthContext';
import { Layout } from './Layout';
import { LiveProvider } from './live/LiveContext';
import { JobsPage } from './pages/JobsPage';
import { LoginPage } from './pages/LoginPage';
import { OverviewPage } from './pages/OverviewPage';
import {
  BrowserPage,
  BucketPage,
  DuplicatesPage,
  NotFoundPage,
  RestorePage,
  RulesPage,
  SettingsPage,
  VolumesPage,
} from './pages/Placeholders';

function Gate({ createConnection }: { createConnection?: () => HubLike }) {
  const { phase, error, retry } = useAuth();
  switch (phase) {
    case 'loading':
      return (
        <Box
          role="status"
          sx={{ minHeight: '100vh', display: 'flex', alignItems: 'center', justifyContent: 'center', gap: 2 }}
        >
          <CircularProgress size={24} aria-hidden="true" />
          <Typography component="span">Loading…</Typography>
        </Box>
      );
    case 'error':
      return (
        <Container
          component="main"
          maxWidth="xs"
          sx={{ minHeight: '100vh', display: 'flex', flexDirection: 'column', justifyContent: 'center', gap: 2 }}
        >
          <Alert severity="error" role="alert">{error}</Alert>
          <Button type="button" variant="contained" onClick={retry}>Retry</Button>
        </Container>
      );
    case 'setup':
    case 'login':
      return <LoginPage mode={phase} />;
    case 'authenticated':
      return (
        <LiveProvider createConnection={createConnection}>
          <Routes>
            <Route element={<Layout />}>
              <Route index element={<OverviewPage />} />
              <Route path="jobs/*" element={<JobsPage />} />
              <Route path="volumes" element={<VolumesPage />} />
              <Route path="browser" element={<BrowserPage />} />
              <Route path="duplicates" element={<DuplicatesPage />} />
              <Route path="rules" element={<RulesPage />} />
              <Route path="bucket" element={<BucketPage />} />
              <Route path="restore" element={<RestorePage />} />
              <Route path="settings" element={<SettingsPage />} />
              <Route path="*" element={<NotFoundPage />} />
            </Route>
          </Routes>
        </LiveProvider>
      );
  }
}

/** Renders inside a Router (BrowserRouter in main.tsx, MemoryRouter in tests). */
export function App({ api, createConnection }: { api?: ApiClient; createConnection?: () => HubLike }) {
  return (
    <AuthProvider api={api}>
      <Gate createConnection={createConnection} />
    </AuthProvider>
  );
}
