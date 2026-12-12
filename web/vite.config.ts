import stylex from '@stylexjs/unplugin'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// https://vite.dev/config/
// StyleX compiler for our own stylex.create() code (and Astryx templates that use it).
// Astryx components themselves ship prebuilt CSS (@astryxdesign/core/astryx.css).
export default defineConfig({
  plugins: [stylex.vite(), react()],
})
