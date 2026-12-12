/// <reference types="vitest/config" />
import stylex from '@stylexjs/unplugin'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
// StyleX compiler for our own stylex.create() code (and Astryx templates that use it).
// Astryx components themselves ship prebuilt CSS (@astryxdesign/core/astryx.css).
export default defineConfig({
  plugins: [stylex.vite(), react()],
  server: {
    // Local dev against a port-forwarded BFF (kubectl port-forward svc/bff 8080:8080 -n kentops).
    // In the cluster the ingress routes /bff to the BFF, so the web image has no proxy.
    proxy: {
      '/bff': {
        target: 'http://localhost:8080',
        ws: true,
        changeOrigin: true,
      },
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    include: ['src/**/*.test.{ts,tsx}'],
  },
})
