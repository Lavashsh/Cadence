import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  server: {
    proxy: {
      '/api': { target: 'http://localhost:5000', changeOrigin: true },
      '/hubs': { target: 'http://localhost:5000', changeOrigin: true, ws: true },
      '/notifications': {
        target: 'http://localhost:5001', changeOrigin: true, ws: true,
        rewrite: path => path.replace(/^\/notifications/, ''),
      },
    },
  },
})
