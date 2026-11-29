import react from '@vitejs/plugin-react'
import tailwind from '@tailwindcss/vite'
import { defineConfig, loadEnv, searchForWorkspaceRoot } from 'vite'
import type { ClientRequest, IncomingMessage } from 'node:http'
import { fileURLToPath } from 'node:url'

export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), 'WORKBENCH_')
  const target = process.env.WORKBENCH_GATEWAY_URL || env.WORKBENCH_GATEWAY_URL || 'http://127.0.0.1:47831'
  const gatewayOrigin = new URL(target).origin
  return {
    base: './',
    plugins: [react(), tailwind()],
    server: {
      host: '127.0.0.1',
      fs: {
        allow: [searchForWorkspaceRoot(process.cwd()), fileURLToPath(new URL('../../Source/Workbench/Contracts/', import.meta.url))],
      },
      proxy: {
        '/avatars/': { target, changeOrigin: true },
        '/attachments/': { target, changeOrigin: true },
        '/outputs/': { target, changeOrigin: true },
        '^/(?:api|ws)(?:/|$)': {
          target,
          ws: true,
          changeOrigin: true,
          configure(proxy) {
            function rewriteOrigin(outgoing: ClientRequest, incoming: IncomingMessage) {
              const host = incoming.headers.host
              if (host && /^(?:127\.0\.0\.1|localhost)(?::\d+)?$/.test(host) && incoming.headers.origin === `http://${host}`) {
                outgoing.setHeader('Origin', gatewayOrigin)
              }
            }
            proxy.on('proxyReq', rewriteOrigin)
            proxy.on('proxyReqWs', rewriteOrigin)
          },
        },
      },
    },
  }
})
