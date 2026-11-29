import { createElement, useContext, useMemo, useState } from 'react'
import type { KeyboardEvent, MouseEvent, ReactNode } from 'react'
import DOMPurify from 'dompurify'
import { Marked, Renderer } from 'marked'
import type { Tokens } from 'marked'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { mediaKind, openWebOutput, outputCodePath, outputLink } from '../lib/outputLinks'
import type { MediaKind, OutputLink } from '../lib/outputLinks'
import { ChatOutputContext, openOutputMenu, outputLinkActions, OutputMedia, OutputMenu } from './ChatOutput'
import type { OutputMenuState } from './ChatOutput'

function escapeHtml(value: string) {
  return value.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;')
}

const markdown = new Marked({ gfm: true })
type MediaSlot = { link: OutputLink; kind: MediaKind; label: string }

class OutputRenderer extends Renderer {
  readonly links: OutputLink[] = []
  readonly media: MediaSlot[] = []

  constructor(private readonly renderOutputs: boolean) { super() }

  html({ text }: Tokens.HTML | Tokens.Tag) { return escapeHtml(text) }

  code({ text, lang }: Tokens.Code) {
    return `<div class="code-block"><div class="code-bar"><span>${escapeHtml(lang || '纯文本')}</span><button type="button" data-copy-code="">复制</button></div><pre><code>${escapeHtml(text)}</code></pre></div>`
  }

  private mediaSlot(link: OutputLink, kind: MediaKind, label: string) {
    const index = this.media.push({ link, kind, label }) - 1
    return `<span data-output-media="${index}"></span>`
  }

  private anchor(link: OutputLink, label: string) {
    const index = this.links.push(link) - 1
    const title = 'url' in link ? link.url : link.path
    const href = 'url' in link ? link.url : '#'
    return `<a data-output-link="${index}" class="${'path' in link ? 'markdown-file' : 'markdown-url'}" href="${escapeHtml(href)}" title="${escapeHtml(title)}">${label}</a>`
  }

  link(token: Tokens.Link) {
    const link = outputLink(token.href)
    if (!link) return super.link(token)
    const label = this.parser.parseInline(token.tokens)
    if ((!this.renderOutputs && 'path' in link) || token.tokens.some((part) => part.type === 'image')) return label
    const kind = this.renderOutputs ? mediaKind(link) : undefined
    return this.anchor(link, label) + (kind ? this.mediaSlot(link, kind, token.text) : '')
  }

  image(token: Tokens.Image) {
    const link = outputLink(token.href)
    const label = token.text || '图片'
    return link && this.renderOutputs ? this.mediaSlot(link, mediaKind(link) ?? 'image', label) : escapeHtml(label)
  }

  codespan(token: Tokens.Codespan) {
    const link = this.renderOutputs ? outputCodePath(token.text) : undefined
    if (link && 'path' in link) {
      const kind = mediaKind(link)
      return this.anchor(link, escapeHtml(token.text)) + (kind ? this.mediaSlot(link, kind, token.text) : '')
    }
    return super.codespan(token)
  }
}

const sanitizeOptions = {
  ALLOWED_TAGS: ['div', 'span', 'button', 'p', 'br', 'a', 'ul', 'ol', 'li', 'em', 'strong', 'del', 'blockquote',
    'hr', 'pre', 'code', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'table', 'thead', 'tbody', 'tr', 'th', 'td', 'input'],
  ALLOWED_ATTR: ['class', 'href', 'title', 'start', 'type', 'checked', 'disabled', 'data-copy-code', 'data-output-link', 'data-output-media'],
  ALLOWED_URI_REGEXP: /^(?:https?:\/\/|mailto:|#)/i,
  ADD_URI_SAFE_ATTR: ['data-output-link', 'data-output-media'],
  ALLOW_DATA_ATTR: false,
}

function markdownNode(node: Node, key: number, media: MediaSlot[]): ReactNode {
  if (node.nodeType === Node.TEXT_NODE) return node.textContent
  if (!(node instanceof HTMLElement)) return null
  const slot = node.getAttribute('data-output-media')
  if (slot !== null) return <OutputMedia key={key + ':' + slot} {...media[Number(slot)]} />
  const props: Record<string, string | number | boolean> = { key }
  for (const attr of node.attributes) {
    if (attr.name === 'class') props.className = attr.value
    else if (attr.name === 'checked') props.defaultChecked = true
    else if (attr.name === 'disabled') props.disabled = true
    else props[attr.name] = attr.value
  }
  return createElement(node.tagName.toLowerCase(), props, ...Array.from(node.childNodes, (child, index) => markdownNode(child, index, media)))
}

export function Markdown({ text, renderOutputs = true }: { text: string; renderOutputs?: boolean }) {
  const context = useContext(ChatOutputContext)
  const [status, setStatus] = useState('')
  const [menu, setMenu] = useState<OutputMenuState>()
  const { links, content, html } = useMemo(() => {
    const renderer = new OutputRenderer(renderOutputs)
    const parsed = markdown.parse(text, { async: false, renderer })
    if (!renderer.media.length)
      return { links: renderer.links, html: DOMPurify.sanitize(parsed, sanitizeOptions) }
    const fragment = DOMPurify.sanitize(parsed, { ...sanitizeOptions, RETURN_DOM_FRAGMENT: true })
    return { links: renderer.links, content: Array.from(fragment.childNodes, (node, key) => markdownNode(node, key, renderer.media)) }
  }, [text, renderOutputs])

  function findLink(event: MouseEvent | KeyboardEvent) {
    const anchor = event.target instanceof Element ? event.target.closest('a[data-output-link]') : null
    if (anchor instanceof HTMLAnchorElement) {
      const link = links[Number(anchor.dataset.outputLink)]
      if (link) return { anchor, link }
    }
  }

  async function reveal(link: OutputLink) {
    if (!('path' in link)) return
    if (!context) throw new Error('此处没有可用的工作区')
    await context.api.revealOutput(context.seatId, { path: link.path })
  }

  function onContextMenu(event: MouseEvent | KeyboardEvent) {
    const selected = findLink(event)
    if (!selected) return
    const opened = openOutputMenu(event, selected.anchor, outputLinkActions(selected.link, () => reveal(selected.link)))
    if (opened) setMenu(opened)
  }

  async function interact(event: MouseEvent<HTMLDivElement>) {
    const selected = findLink(event)
    if (selected) {
      event.preventDefault()
      setStatus('')
      try {
        if ('url' in selected.link) openWebOutput(selected.link.url)
        else await reveal(selected.link)
      } catch (error) { setStatus(errorText(error)) }
      return
    }
    if (!(event.target instanceof HTMLElement)) return
    const button = event.target.closest('button[data-copy-code]')
    const code = button?.closest('.code-block')?.querySelector('code')
    if (!button || !code) return
    try {
      await copyText(code.textContent ?? '')
      button.textContent = '已复制'
      setStatus('代码已复制')
    } catch (error) {
      setStatus(`复制失败 · ${errorText(error)}`)
    }
  }

  return <>
    <div className="markdown" onClick={(event) => void interact(event)} onContextMenu={onContextMenu} onKeyDown={onContextMenu}
      dangerouslySetInnerHTML={html === undefined ? undefined : { __html: html }}>{content}</div>
    {menu && <OutputMenu menu={menu} close={() => setMenu(undefined)} onError={(error) => setStatus(errorText(error))} />}
    {status && <span className={status === '代码已复制' ? 'sr-only' : 'copy-error'} role="status">{status}</span>}
  </>
}
