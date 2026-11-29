import { useLayoutEffect } from 'react'
import type { WorkbenchPreferences } from '../types/workbench'
import { fontSizeLimits } from './preferences'

export const fontStorageKey = 'workbench.fonts'
export const defaultTerminalFontStack = 'Cascadia Mono, Consolas, monospace'

export const recommendedSansFonts = [
  'Segoe UI Variable',
  'Microsoft YaHei UI',
  'PingFang SC',
  'Noto Sans SC',
  'Source Han Sans SC',
  'HarmonyOS Sans SC',
  'LXGW WenKai',
  'Inter',
  'SimHei',
  'KaiTi',
] as const

export const recommendedMonoFonts = [
  'Cascadia Code',
  'Cascadia Mono',
  'JetBrains Mono',
  'Maple Mono',
  'Fira Code',
  'Consolas',
  'Sarasa Mono SC',
  'Source Code Pro',
] as const

const invalidFontChars = /^@|[\u0000-\u001F\u007F-\u009F\u2028\u2029;{}'"\\<>]/

export function sanitizeFontFamily(value?: string) {
  const trimmed = typeof value === 'string' ? value.trim() : ''
  if (!trimmed || trimmed.length > 100 || invalidFontChars.test(trimmed)) return ''
  return trimmed
}

export function clampFontSize(value?: number) {
  if (typeof value !== 'number' || !Number.isFinite(value)) return fontSizeLimits.initial
  const rounded = Math.round(value)
  return Math.max(fontSizeLimits.min, Math.min(fontSizeLimits.max, rounded))
}

export function buildSansFontStack(fontFamily?: string) {
  const safe = sanitizeFontFamily(fontFamily)
  return safe ? `"${safe}", var(--font-sans-default)` : 'var(--font-sans-default)'
}

export function buildMonoFontStack(monoFontFamily?: string) {
  const safe = sanitizeFontFamily(monoFontFamily)
  return safe ? `"${safe}", var(--font-mono-default)` : 'var(--font-mono-default)'
}

export function buildTerminalFontFamily(monoFontFamily?: string) {
  const safe = sanitizeFontFamily(monoFontFamily)
  return safe ? `"${safe}", ${defaultTerminalFontStack}` : defaultTerminalFontStack
}

export function terminalFontSize(fontSize?: number) {
  return Math.max(11, Math.min(18, clampFontSize(fontSize) - 1))
}

export function applyWorkbenchFonts(fonts: Partial<Pick<WorkbenchPreferences, 'fontFamily' | 'monoFontFamily' | 'fontSize'>>) {
  const fontFamily = sanitizeFontFamily(fonts.fontFamily)
  const monoFontFamily = sanitizeFontFamily(fonts.monoFontFamily)
  const fontSize = clampFontSize(fonts.fontSize)
  const style = document.documentElement.style
  style.setProperty('--font-sans', buildSansFontStack(fontFamily))
  style.setProperty('--mono', buildMonoFontStack(monoFontFamily))
  style.setProperty('--font-size', `${fontSize}px`)
  try {
    window.localStorage.setItem(fontStorageKey, JSON.stringify({ fontFamily, monoFontFamily, fontSize }))
  } catch {
    // 受限存储环境下忽略本地缓存写入
  }
}

export function useWorkbenchFonts(preferences: WorkbenchPreferences, ready: boolean) {
  const { fontFamily, monoFontFamily, fontSize } = preferences
  useLayoutEffect(() => {
    if (ready) applyWorkbenchFonts({ fontFamily, monoFontFamily, fontSize })
  }, [ready, fontFamily, monoFontFamily, fontSize])
}
