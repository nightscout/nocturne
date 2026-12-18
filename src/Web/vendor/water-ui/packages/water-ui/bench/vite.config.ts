import { resolve } from 'node:path';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { defineConfig, type Plugin } from 'vite';
import { EARLY_BOOT_SCRIPT } from '../src/api/capabilities';

/**
 * What an SSR host adds to its document head, for the pages that carry the markers:
 * `<!--engine-early-->` becomes the inline adapter/device script, `<!--engine-preload-->` the
 * preload hints for the wasm and its glue chunk.
 */
function engineHead(): Plugin {
  return {
    name: 'bench-engine-head',
    transformIndexHtml: {
      order: 'post',
      handler(html, ctx) {
        const files = Object.keys(ctx.bundle ?? {});
        const wasm = files.find((file) => /water_ui_bg.*\.wasm$/.test(file));
        const glue = files.find((file) => /water_ui-.*\.js$/.test(file));
        const preload = [
          glue ? `<link rel="modulepreload" href="./${glue}" />` : '',
          wasm ? `<link rel="preload" as="fetch" type="application/wasm" crossorigin href="./${wasm}" />` : '',
        ].join('');
        return html.replace('<!--engine-early-->', `<script>${EARLY_BOOT_SCRIPT}</script>`).replace('<!--engine-preload-->', preload);
      },
    },
  };
}

export default defineConfig({
  root: __dirname,
  base: './',
  plugins: [svelte({ configFile: resolve(__dirname, '../svelte.config.js') }), engineHead()],
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    target: 'esnext',
    assetsInlineLimit: 0,
    rollupOptions: { input: ['index.html', 'early.html', 'preload.html'].map((page) => resolve(__dirname, page)) },
  },
  server: { fs: { strict: false } },
});
