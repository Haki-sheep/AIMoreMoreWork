import type { WorkbenchClientWsMessage, WorkbenchServerWsMessage } from '../../../../Source/Workbench/Contracts/workbench.v1'

export class TestSocket {
  static OPEN = 1
  static connections: TestSocket[] = []
  readyState = 0
  sent: WorkbenchClientWsMessage[] = []
  onopen?: () => void
  onclose?: () => void
  onmessage?: (event: { data: string }) => void

  constructor() { TestSocket.connections.push(this) }
  send(value: string) { this.sent.push(JSON.parse(value) as WorkbenchClientWsMessage) }
  open() { this.readyState = TestSocket.OPEN; this.onopen?.() }
  close() { this.readyState = 3; this.onclose?.() }
  receive(message: WorkbenchServerWsMessage) { this.onmessage?.({ data: JSON.stringify(message) }) }
}
