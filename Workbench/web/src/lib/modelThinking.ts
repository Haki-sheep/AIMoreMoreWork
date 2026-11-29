import type { WorkbenchAgentTarget } from '../../../../Source/Workbench/Contracts/workbench.v1'

const cursorSuffix = /-(extra-high|minimal|medium|xhigh|none|high|low|max|ultra)(?=(?:-(?:fast|thinking|[0-9]+[km]))*$)/i

export function baseModelSelection(target: WorkbenchAgentTarget | undefined, stored: string) {
  if (!target || !stored || (target.provider !== 'cursor' && target.provider !== 'antigravity')) return { model: stored, thinking: '' }
  const models = [...new Set([target.defaultModel, ...target.modelList].filter(Boolean))]
  const exact = models.find((model) => model.toLowerCase() === stored.toLowerCase())
  if (exact) return { model: exact, thinking: '' }
  const legacy = target.provider === 'cursor' ? stored.replace(/^claude-(\d+)(?:[.-](\d+))?-(opus|sonnet|haiku)(?=-|$)/i,
    (_, major: string, minor: string | undefined, family: string) => `claude-${family}-${major}${minor ? `-${minor}` : ''}`) : stored
  for (const model of models) {
    const thinking = allowedThinking(target, model).find((value) => {
      if (`${model}-${value}`.toLowerCase() === legacy.toLowerCase()) return true
      if (target.provider !== 'cursor') return false
      const match = cursorSuffix.exec(legacy)
      return match?.[1].toLowerCase() === value.toLowerCase() && legacy.replace(cursorSuffix, '').toLowerCase() === model.toLowerCase()
    })
    if (thinking) return { model, thinking }
  }
  return { model: models.find((model) => model.toLowerCase() === legacy.toLowerCase()) ?? stored, thinking: '' }
}

export function allowedThinking(target: WorkbenchAgentTarget | undefined, model: string) {
  if (!target?.capabilities.supportsThinking) return []
  const effectiveModel = model || target.defaultModel
  const dictionary = target.modelThinkingDict
  const entries = Object.entries(dictionary ?? {})
  if (!entries.length) return [...new Set(target.thinkingList.filter(Boolean))]
  const match = dictionary && Object.hasOwn(dictionary, effectiveModel) ? dictionary[effectiveModel]
    : entries.find(([name]) => name.toLowerCase() === effectiveModel.toLowerCase())?.[1]
  return [...new Set(match?.filter(Boolean))]
}

export function defaultThinkingForModel(target: WorkbenchAgentTarget | undefined, model: string) {
  if (!target) return undefined
  const effectiveModel = model || target.defaultModel
  return effectiveModel.toLowerCase() === target.defaultModel.toLowerCase() ? target.defaultThinking : undefined
}
