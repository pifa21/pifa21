/// <reference types="vitest/config" />
// The React operator panel is served at /panel/ from the embedded Resources/panel/ folder.
import { fileURLToPath } from 'node:url';
import { existsSync } from 'node:fs';
import { defineConfig, type ProxyOptions } from 'vite';
import react from '@vitejs/plugin-react';

// Generated frontend files only: downloaded card images live in the separate panel-assets folder.
// The upstream layout (ultimateteam/server/src) or the Anti Revival copy, whose solution sits beside ultimateteam (src).
const upstreamOut = fileURLToPath(new URL('../server/src/AntiRevival21.UltimateTeam.Server/Resources/panel', import.meta.url));
const flattenedOut = fileURLToPath(new URL('../../src/AntiRevival21.UltimateTeam.Server/Resources/panel', import.meta.url));
const outDir = existsSync(fileURLToPath(new URL('../server/src', import.meta.url))) ? upstreamOut : flattenedOut;

// Development only: a running local panel (loopback). Its access checks refuse a request whose Origin differs from
// its Host, so the proxy presents the panel's own origin, and it adds no X-Forwarded-* headers (xfwd stays off).
const panel = process.env.AURORA21_PANEL_URL ?? 'http://127.0.0.1:18448';
const toPanel: ProxyOptions = {
  target: panel,
  changeOrigin: true,
  configure: (proxy) => {
    proxy.on('proxyReq', (request, incoming) => {
      if (incoming.headers.origin) request.setHeader('origin', new URL(panel).origin);
    });
  },
};

export default defineConfig({
  base: '/panel/',
  plugins: [react()],
  server: {
    host: '127.0.0.1',
    port: 5173,
    strictPort: true,
    proxy: { '/panel/api': toPanel, '/panel/assets': toPanel, '/panel/heads': toPanel },
  },
  build: {
    outDir,
    emptyOutDir: true,
    // /panel/app/*: never under /panel/assets/, which is the downloaded card images.
    assetsDir: 'app',
    // No data: URIs: the page's CSP allows fonts and scripts from 'self' only.
    assetsInlineLimit: 0,
    sourcemap: false,
    modulePreload: { polyfill: false },
    target: 'es2023',
  },
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.{ts,tsx}'],
    setupFiles: ['test/setup.ts'],
  },
});
