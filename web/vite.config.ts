import { defineConfig, loadEnv } from 'vite';
import react from '@vitejs/plugin-react';

/**
 * 开发（vite dev）与本地预览（vite preview）都把 /v1 代理到后端。
 * 默认目标 http://localhost:5080，可用环境变量 VITE_API_PROXY_TARGET 覆盖
 * （进程环境变量或 web/.env.local 均可）。
 */
export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), '');
  const proxyTarget = env.VITE_API_PROXY_TARGET || 'http://localhost:5080';
  const proxy = {
    '/v1': {
      target: proxyTarget,
      changeOrigin: true,
    },
  };

  return {
    plugins: [react()],
    server: { proxy },
    preview: { proxy },
    test: {
      environment: 'jsdom',
      setupFiles: './src/test/setup.ts',
      css: false,
      restoreMocks: true,
      clearMocks: true,
    },
  };
});
