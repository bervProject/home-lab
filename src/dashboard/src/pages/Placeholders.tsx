import Typography from '@mui/material/Typography';

function Placeholder({ title }: { title: string }) {
  return (
    <section>
      <Typography variant="h5" component="h2" gutterBottom>{title}</Typography>
      <Typography>Coming soon.</Typography>
    </section>
  );
}

export { BrowserPage, DuplicatesPage, VolumesPage } from './DiskPages';
export { BucketPage } from './BucketPage';
export { RestorePage } from './RestorePage';
export { RulesPage } from './RulesPage';
export { SettingsPage } from './SettingsPage';
export const NotFoundPage = () => <Placeholder title="Page not found" />;
