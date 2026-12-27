import { useState, type FormEvent } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Checkbox from '@mui/material/Checkbox';
import FormControlLabel from '@mui/material/FormControlLabel';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { RestoreRequest } from '../api/adminTypes';
import { useAuth } from '../auth/AuthContext';
import { useAction } from './useAction';

export function RestorePage() {
  const { api } = useAuth();
  const [objectKey, setObjectKey] = useState('');
  const [outputPath, setOutputPath] = useState('');
  const [encrypted, setEncrypted] = useState(true);
  const [masterKey, setMasterKey] = useState('');
  const [restoredTo, setRestoredTo] = useState<string | null>(null);
  const action = useAction();

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setRestoredTo(null);
    const body: RestoreRequest = { objectKey: objectKey.trim(), outputPath: outputPath.trim(), encrypted };
    if (encrypted && masterKey.trim() !== '') body.masterKey = masterKey.trim();
    const result = await action.run(() => api.post<{ path: string }>('/api/restore', body));
    // The key is write-only: never keep it after the request.
    setMasterKey('');
    if (result) setRestoredTo(result.path);
  };

  return (
    <section>
      <Typography variant="h5" component="h2" gutterBottom>Restore</Typography>
      <form onSubmit={onSubmit} aria-label="Restore form">
        <Stack spacing={2} sx={{ maxWidth: 560, alignItems: 'flex-start' }}>
          <TextField
            label="Object key"
            value={objectKey}
            onChange={(e) => setObjectKey(e.target.value)}
            slotProps={{ htmlInput: { required: true } }}
            fullWidth
          />
          <TextField
            label="Destination path (new file inside a known volume)"
            value={outputPath}
            onChange={(e) => setOutputPath(e.target.value)}
            slotProps={{ htmlInput: { required: true } }}
            fullWidth
          />
          <FormControlLabel
            control={<Checkbox checked={encrypted} onChange={(e) => setEncrypted(e.target.checked)} />}
            label="Object is client-side encrypted"
          />
          {encrypted && (
            <TextField
              label="Master key (leave empty to use the stored key)"
              type="password"
              autoComplete="off"
              value={masterKey}
              onChange={(e) => setMasterKey(e.target.value)}
              fullWidth
            />
          )}
          <Button type="submit" variant="contained" disabled={action.busy}>Restore</Button>
        </Stack>
      </form>
      {action.error && <Alert severity="error" role="alert" sx={{ mt: 2 }}>{action.error}</Alert>}
      {restoredTo && <Alert severity="success" role="status" sx={{ mt: 2 }}>Restored to {restoredTo}</Alert>}
    </section>
  );
}
