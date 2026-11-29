const calendar = new Intl.DateTimeFormat('zh-CN', { month: 'numeric', day: 'numeric' })

export function relativeTime(value: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  const minutes = Math.max(0, Math.floor((Date.now() - date.getTime()) / 60_000))
  if (minutes < 1) return '刚刚'
  if (minutes < 60) return `${minutes}m`
  if (minutes < 1_440) return `${Math.floor(minutes / 60)}h`
  if (minutes < 2_880) return '昨天'
  return calendar.format(date)
}
