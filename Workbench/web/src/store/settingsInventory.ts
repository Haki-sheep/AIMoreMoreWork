import type { WorkbenchApi } from '../lib/api'

const freshnessMs = 30_000

function resource<T>(read: () => Promise<T>) {
  let data: T | undefined
  let expires = 0
  let pending: Promise<T> | undefined

  function update(value: T) {
    data = value
    expires = Date.now() + freshnessMs
    pending = undefined
  }

  return {
    peek: () => data,
    load() {
      if (pending) return pending
      if (data !== undefined && Date.now() < expires) return Promise.resolve(data)
      const request = read().then((value) => {
        if (pending === request) update(value)
        return value
      }).finally(() => {
        if (pending === request) pending = undefined
      })
      pending = request
      return request
    },
    update,
    invalidate() {
      expires = 0
      pending = undefined
    },
  }
}

export function createSettingsInventory(api: WorkbenchApi) {
  const settings = {
    agents: resource(() => api.settingsSection('agents')),
    skills: resource(() => api.settingsSection('skills')),
    mcp: resource(() => api.settingsSection('mcp')),
    rules: resource(() => api.settingsSection('rules')),
  }
  return {
    ...settings,
    preload: () => Promise.allSettled([settings.rules.load(), settings.skills.load()]),
  }
}
