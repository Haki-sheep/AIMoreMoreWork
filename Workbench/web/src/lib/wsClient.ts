import type { WorkbenchClientWsMessage, WorkbenchServerWsMessage } from '../../../../Source/Workbench/Contracts/workbench.v1'

export type ConnectionState = 'connecting' | 'online' | 'reconnecting' | 'offline'

export function createWsClient(options: {
  url: () => string
  onState: (state: ConnectionState) => void
  onOpen: () => void
  onMessage: (message: WorkbenchServerWsMessage) => void
  onError: (error: string) => void
}) {
  let socket: WebSocket | undefined
  let retryTimer: ReturnType<typeof setTimeout> | undefined
  let heartbeat: ReturnType<typeof setInterval> | undefined
  let failures = 0
  let lastTraffic = 0

  function send(message: WorkbenchClientWsMessage) {
    if (socket?.readyState !== WebSocket.OPEN) return false
    socket.send(JSON.stringify(message))
    return true
  }

  function scheduleRetry() {
    clearInterval(heartbeat)
    options.onState('reconnecting')
    const delay = Math.min(20_000, 500 * 2 ** Math.min(failures++, 6))
    retryTimer = setTimeout(connect, delay)
  }

  function connect() {
    options.onState(failures ? 'reconnecting' : 'connecting')
    let next: WebSocket
    try {
      next = new WebSocket(options.url())
    } catch {
      scheduleRetry()
      return
    }
    socket = next
    next.onopen = () => {
      if (socket !== next) return
      lastTraffic = Date.now()
      options.onState('online')
      options.onOpen()
      heartbeat = setInterval(() => {
        if (Date.now() - lastTraffic > 50_000) next.close()
        else send({ type: 'ping', ts: Date.now() })
      }, 15_000)
    }
    next.onmessage = ({ data }) => {
      if (socket !== next) return
      let message: WorkbenchServerWsMessage
      try {
        message = JSON.parse(String(data)) as WorkbenchServerWsMessage
        if (!message || typeof message.type !== 'string') throw new Error('消息缺少类型')
      } catch {
        options.onError('收到无法解析的网关消息')
        return
      }
      lastTraffic = Date.now()
      failures = 0
      options.onMessage(message)
    }
    next.onclose = () => {
      if (socket !== next) return
      socket = undefined
      scheduleRetry()
    }
  }

  function stop() {
    clearTimeout(retryTimer)
    clearInterval(heartbeat)
    const old = socket
    socket = undefined
    old?.close()
    failures = 0
    options.onState('offline')
  }

  return {
    send,
    stop,
    start() {
      stop()
      connect()
    },
  }
}
