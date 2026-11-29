import { memo, useLayoutEffect, useRef, useState } from 'react'
import { Markdown } from './Markdown'

export const TypewriterMarkdown = memo(function TypewriterMarkdown({ text, streaming, enabled, reveal }: {
  text: string; streaming: boolean; enabled: boolean; reveal: boolean
}) {
  const animate = streaming && enabled && !reveal && !window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
  const [visible, setVisible] = useState(() => animate ? '' : text)
  const shown = useRef(visible)
  const target = useRef(text)
  const animation = useRef(0)
  const lastTick = useRef(0)

  useLayoutEffect(() => {
    target.current = text
    function show(value: string) {
      shown.current = value
      setVisible(value)
    }
    if (!animate || !text.startsWith(shown.current)) {
      if (animation.current) cancelAnimationFrame(animation.current)
      animation.current = 0
      lastTick.current = 0
      show(text)
      return
    }
    function advance(now: number) {
      const next = target.current
      animation.current = 0
      if (!lastTick.current || now - lastTick.current >= 30) {
        lastTick.current = now
        const remaining = next.length - shown.current.length
        let end = shown.current.length + Math.ceil(remaining / 32)
        const last = next.charCodeAt(end - 1)
        if (last >= 0xD800 && last <= 0xDBFF) end++
        show(next.slice(0, end))
      }
      if (shown.current.length < next.length) animation.current = requestAnimationFrame(advance)
      else lastTick.current = 0
    }
    if (!animation.current && shown.current.length < text.length) animation.current = requestAnimationFrame(advance)
  }, [animate, text])

  useLayoutEffect(() => () => {
    if (animation.current) cancelAnimationFrame(animation.current)
    animation.current = 0
  }, [])

  return <Markdown text={animate ? visible : text} renderOutputs={!streaming} />
})
