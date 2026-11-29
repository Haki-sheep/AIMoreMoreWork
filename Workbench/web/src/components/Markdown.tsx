import { useMemo, useState } from 'react'
import type { MouseEvent } from 'react'
import DOMPurify from 'dompurify'
import { Marked } from 'marked'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'

function escapeHtml(value: string) {
  return value.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;')
}

const markdown = new Marked({
  gfm: true,
  renderer: {
    html: ({ text }) => escapeHtml(text),
    code: ({ text, lang }) => `<div class="code-block"><div class="code-bar"><span>${escapeHtml(lang || '纯文本')}</span><button type="button" data-copy-code="">复制</button></div><pre><code>${escapeHtml(text)}</code></pre></div>`,
  },
})

export function Markdown({ text }: { text: string }) {
  const [status, setStatus] = useState('')
  const html = useMemo(() => DOMPurify.sanitize(markdown.parse(text, { async: false }), {
    ALLOWED_TAGS: ['div', 'span', 'button', 'p', 'br', 'a', 'ul', 'ol', 'li', 'em', 'strong', 'del', 'blockquote',
      'hr', 'pre', 'code', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'table', 'thead', 'tbody', 'tr', 'th', 'td', 'input'],
    ALLOWED_ATTR: ['class', 'href', 'title', 'start', 'type', 'checked', 'disabled', 'data-copy-code'],
    ALLOWED_URI_REGEXP: /^(?:https?:\/\/|mailto:|#)/i,
  }), [text])

  async function interact(event: MouseEvent<HTMLDivElement>) {
    if (!(event.target instanceof HTMLElement)) return
    const link = event.target.closest('a[href]')
    if (link instanceof HTMLAnchorElement && /^https?:\/\//i.test(link.href)) {
      event.preventDefault()
      window.open(link.href, '_blank', 'noopener,noreferrer')
      return
    }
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
    <div className="markdown" onClick={(event) => void interact(event)} dangerouslySetInnerHTML={{ __html: html }} />
    {status && <span className={status === '代码已复制' ? 'sr-only' : 'copy-error'} role="status">{status}</span>}
  </>
}
