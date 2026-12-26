import { NavLink, Outlet } from 'react-router-dom';
import { useAuth } from './auth/AuthContext';
import { useLive } from './live/LiveContext';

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

export function Layout() {
  const { logout } = useAuth();
  const { status } = useLive();
  return (
    <div className="app">
      <header>
        <strong>Backup Manager</strong>
        <span role="status" aria-label="Connection status">{STATUS_TEXT[status]}</span>
        <button type="button" onClick={() => void logout()}>
          Sign out
        </button>
      </header>
      <nav aria-label="Main">
        {NAV_ITEMS.map((i) => (
          <NavLink key={i.to} to={i.to} end={i.end}>
            {i.label}
          </NavLink>
        ))}
      </nav>
      <main>
        <Outlet />
      </main>
    </div>
  );
}
