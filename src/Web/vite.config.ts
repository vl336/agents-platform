import { fileURLToPath, URL } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vite'

const controlPlaneTarget =
  process.env['services__control-plane__http__0'] ??
  process.env['services__control-plane__https__0'] ??
  process.env.CONTROL_PLANE_URL ??
  'http://localhost:5272'

const devPort = Number(process.env.PORT ?? 5173)

export default defineConfig({
  plugins: [vue(), tailwindcss()],
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  server: {
    host: true,
    port: Number.isFinite(devPort) && devPort > 0 ? devPort : 5173,
    proxy: {
      '/api': {
        target: controlPlaneTarget,
        changeOrigin: true,
      },
    },
  },
})
