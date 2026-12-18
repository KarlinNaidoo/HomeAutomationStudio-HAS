/// <reference types="vitest/config" />
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// In development the UI talks to the sandbox service on :8070 through the Vite proxy.
const gateway = process.env.HAS_SANDBOX ?? 'http://localhost:8070'

export default defineConfig({
  build: { chunkSizeWarningLimit: 800 },
  plugins: [react()],
  server: {
    port: 5174,
    proxy: {
      '/api': gateway,
      '/ws': { target: gateway.replace(/^http/, 'ws'), ws: true },
    },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test-setup.ts'],
  },
})
