import { defineConfig } from 'vite';

export default defineConfig({
  server: {
    host: '127.0.0.1',
    proxy: {
      '/health': {
        target: 'http://127.0.0.1:5083',
        changeOrigin: false,
      },
    },
  },
});
