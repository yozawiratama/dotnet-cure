import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// 'cure dev' starts the API first and passes its address here. The page calls /api and /live
// on its own origin, so the same code works when the front end is embedded into the program.
const api = process.env.CURE_API_URL ?? 'http://localhost:5000';

export default defineConfig({
  plugins: [react()],
  server: {
    proxy: {
      '/api': api,
      '/health': api,
      '/live': { target: api, ws: true },
    },
  },
});
