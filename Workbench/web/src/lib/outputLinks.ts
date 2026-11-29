export type MediaKind = 'image' | 'video' | 'audio'
export type OutputLink = { path: string } | { url: string }

const absolutePath = /^[a-z]:[/\\]/i
const apparentFile = /(?:^|[/\\])[^/\\]+\.[a-z0-9][a-z0-9._-]*$/i

export function outputLink(href: string): OutputLink | undefined {
  if (/^https?:\/\//i.test(href)) {
    try {
      const url = new URL(href)
      if (!url.username && !url.password) return { url: url.href }
    } catch { return }
    return
  }

  let path = href
  if (/^file:/i.test(path)) {
    if (!/^file:\/\/\/[a-z]:\//i.test(path)) return
    path = path.slice(8)
  } else if (/^\/[a-z]:\//i.test(path)) path = path.slice(1)
  try { path = decodeURIComponent(path) } catch { return }
  path = path.replace(/(?:#L\d+(?:-L\d+)?|:\d+(?::\d+)?)$/i, '')
  const local = absolutePath.test(path)
  const relative = !/^[\\/]/.test(path) && !path.includes(':') &&
    (apparentFile.test(path) || /^\.[/\\]/.test(path))
  if ((local || relative) && !/[\x00-\x1f\x7f"<>|?*]/.test(path) && path.length <= 2048) return { path }
}

export function outputCodePath(text: string) {
  return /^(?:file:|\/?[a-z]:[/\\]|\.[/\\])/i.test(text) ? outputLink(text) : undefined
}

export function mediaKind(link: OutputLink): MediaKind | undefined {
  const path = 'path' in link ? link.path : new URL(link.url).pathname
  if (/\.(?:png|gif|jpe?g|webp|avif|bmp|svg)$/i.test(path)) return 'image'
  if (/\.(?:mp4|m4v|mov|webm|ogv)$/i.test(path)) return 'video'
  if (/\.(?:mp3|wav|ogg|oga|m4a|flac)$/i.test(path)) return 'audio'
}

export function openWebOutput(url: string) {
  window.open(url, '_blank', 'noopener,noreferrer')
}
