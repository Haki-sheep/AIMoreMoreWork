import { mkdirSync, readFileSync, writeFileSync, renameSync, unlinkSync } from 'node:fs'
import { dirname, join } from 'node:path'

export const name = 'miedeck-caller-context'
export const inject = ['tools']

const toolPrefix = 'mcp__AIMoreMoreWork__'

function validKey(value) {
  return typeof value === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(value)
}

function writeAtomic(file, text) {
  mkdirSync(dirname(file), { recursive: true })
  const temporary = file + '.' + process.pid + '.' + Math.random().toString(16).slice(2) + '.tmp'
  writeFileSync(temporary, text, 'utf8')
  renameSync(temporary, file)
}

function removeIfSame(file, token) {
  try {
    const current = JSON.parse(readFileSync(file, 'utf8'))
    if (current.token === token) unlinkSync(file)
  } catch {
    // The next serialized call overwrites the state file; removal is only a stale-file optimization.
  }
}

export function apply(ctx, config = {}) {
  const stateDir = typeof config.stateDir === 'string' ? config.stateDir : ''
  const callerKey = validKey(config.callerKey) ? config.callerKey : 'default'
  if (stateDir.length === 0) throw new Error('miedeck-caller-context: stateDir is required')
  const stateFile = join(stateDir, callerKey + '.current.json')
  let queue = Promise.resolve()

  ctx.on('tools/execute', (exec, next) => {
    if (typeof exec?.name !== 'string' || !exec.name.startsWith(toolPrefix)) return next()
    const sessionId = exec.agent?.session?.id
    if (typeof sessionId !== 'string' || sessionId.length === 0) return next()

    const run = queue.then(async () => {
      const token = process.pid + ':' + Date.now() + ':' + Math.random().toString(16).slice(2)
      const args = exec.arguments && typeof exec.arguments === 'object' ? exec.arguments : {}
      writeAtomic(stateFile, JSON.stringify({
        version: 1,
        token,
        thread_id: sessionId,
        tool: exec.name,
        request_id: typeof args.request_id === 'string' ? args.request_id : '',
        created_at: Date.now(),
      }))
      try {
        return await next()
      } finally {
        removeIfSame(stateFile, token)
      }
    })
    queue = run.catch(() => {})
    return run
  })
}
