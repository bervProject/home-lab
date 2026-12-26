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
      return <p role="status">Loading…</p>;
    case 'error':
      return (
        <main>
          <p role="alert">{error}</p>
          <button type="button" onClick={retry}>Retry</button>
        </main>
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
