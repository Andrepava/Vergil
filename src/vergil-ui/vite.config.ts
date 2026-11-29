import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import path from 'node:path';

export default defineConfig({
  plugins: [react()],
  base: './',
  build: {
    outDir: path.resolve(__dirname, '../Vergil.Desktop/wwwroot'),
    emptyOutDir: true
  },
  server: {
    port: 5173,
    strictPort: true
  }
});
