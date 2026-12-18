import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
// 前端构建产物和 API 同源，开发代理仅监听本机。
export default defineConfig({
  plugins: [vue()],
  build: { outDir: '../src/Api/wwwroot', emptyOutDir: true },
  server: {
    host: '127.0.0.1',
    proxy: { '/api': 'http://127.0.0.1:5288', '/live': { target: 'http://127.0.0.1:5288', ws: true } },
  },
})
