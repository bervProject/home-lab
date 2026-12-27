import { useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Container from '@mui/material/Container';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import { ApiError } from '../api/client';
import { useAuth } from '../auth/AuthContext';

export const MIN_PASSWORD_LENGTH = 12;

export function LoginPage({ mode }: { mode: 'setup' | 'login' }) {
  const { setup, login } = useAuth();
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const isSetup = mode === 'setup';

  async function submit(e: FormEvent) {
    e.preventDefault();
    setError(null);
    if (isSetup) {
      if (password.length < MIN_PASSWORD_LENGTH) {
        setError(`Password must be at least ${MIN_PASSWORD_LENGTH} characters.`);
        return;
      }
      if (password !== confirm) {
        setError('Passwords do not match.');
        return;
      }
    }
    setBusy(true);
    try {
      await (isSetup ? setup(password) : login(password));
    } catch (err) {
      setError(err instanceof ApiError || err instanceof Error ? err.message : 'Sign-in failed.');
      setBusy(false);
    }
  }

  return (
    <Container component="main" maxWidth="xs" sx={{ minHeight: '100vh', display: 'flex', alignItems: 'center', py: 4 }}>
      <Paper sx={{ p: 4, width: '100%' }} elevation={3}>
        <Typography component="h1" variant="h4" gutterBottom>
          Backup Manager
        </Typography>
        <Box component="form" onSubmit={submit} aria-label={isSetup ? 'Set password' : 'Sign in'}>
          <Stack spacing={2}>
            <Typography component="h2" variant="h6">
              {isSetup ? 'Create a password' : 'Sign in'}
            </Typography>
            {isSetup && (
              <Typography variant="body2" color="text.secondary">
                Choose a password of at least {MIN_PASSWORD_LENGTH} characters to protect this dashboard.
              </Typography>
            )}
            <TextField
              label="Password"
              type="password"
              autoComplete={isSetup ? 'new-password' : 'current-password'}
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              slotProps={{ htmlInput: { required: true } }}
              fullWidth
            />
            {isSetup && (
              <TextField
                label="Confirm password"
                type="password"
                autoComplete="new-password"
                value={confirm}
                onChange={(e) => setConfirm(e.target.value)}
                slotProps={{ htmlInput: { required: true } }}
                fullWidth
              />
            )}
            {error && (
              <Alert severity="error" role="alert">
                {error}
              </Alert>
            )}
            <Button type="submit" variant="contained" disabled={busy}>
              {isSetup ? 'Set password' : 'Sign in'}
            </Button>
          </Stack>
        </Box>
      </Paper>
    </Container>
  );
}
