function Placeholder({ title }: { title: string }) {
  return (
    <section>
      <h2>{title}</h2>
      <p>Coming soon.</p>
    </section>
  );
}

export { BrowserPage, DuplicatesPage, VolumesPage } from './DiskPages';
export { BucketPage } from './BucketPage';
export { RestorePage } from './RestorePage';
export { RulesPage } from './RulesPage';
export { SettingsPage } from './SettingsPage';
export const NotFoundPage = () => <Placeholder title="Page not found" />;
