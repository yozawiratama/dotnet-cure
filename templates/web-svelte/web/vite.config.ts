import { defineConfig } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';

// 'cure dev' starts the API first and passes its address here. The page calls /api and /live
// on its own origin, so the same code works when the front end is embedded into the program.
const api = process.env.CURE_API_URL ?? 'http://localhost:5000';

export default defineConfig({
  plugins: [svelte()],
  server: {
    proxy: {
      '/api': api,
      '/health': api,
      '/live': { target: api, ws: true },
    },
  },
});
