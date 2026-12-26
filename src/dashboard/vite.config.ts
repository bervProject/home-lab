/// <reference types="vitest/config" />
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The host serves the built files as static content from its web root.
// Set DASHBOARD_OUT_DIR to point the build straight at the host's wwwroot.
const outDir = process.env.DASHBOARD_OUT_DIR ?? 'dist';

// Backend address used only by the dev server.
const backend = process.env.BACKEND_URL ?? 'http://127.0.0.1:5080';

export default defineConfig({
  plugins: [react()],
  // Absolute base so deep links like /jobs/42 still load assets from the host root.
  base: '/',
  build: {
    outDir,
    emptyOutDir: true,
    sourcemap: false,
  },
  server: {
    port: 5173,
    proxy: {
      '/api': { target: backend, changeOrigin: true },
      '/hubs': { target: backend, changeOrigin: true, ws: true },
    },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
    css: false,
    exclude: ['**/node_modules/**', '**/dist/**', 'e2e/**'],

  },
});

