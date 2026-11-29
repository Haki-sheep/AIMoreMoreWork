// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, it } from 'vitest'
import { PlanCard } from './PlanCard'
import type { PlanStep } from './PlanCard'

afterEach(cleanup)

const steps: PlanStep[] = [
  { id: 'read', text: '读取现有样式', status: 'completed' },
  { id: 'write', text: '编写计划卡片', status: 'in_progress' },
  { id: 'test', text: '跑回归测试', status: 'pending' },
]

it('renders step progress with accessible states and collapses the list', () => {
  const { container, rerender } = render(<PlanCard steps={steps} />)
  const card = within(screen.getByRole('region', { name: '计划' }))
  expect(card.getByText('1/3')).toBeTruthy()
  expect(container.querySelector<HTMLElement>('.plan-progress > i')?.style.width).toBe(`${1 / 3 * 100}%`)
  expect(card.getByRole('listitem', { current: 'step' }).textContent).toContain('编写计划卡片')
  expect(card.getAllByRole('listitem').map((entry) => entry.textContent)).toEqual(['读取现有样式已完成', '编写计划卡片进行中', '跑回归测试待开始'])
  expect(container.querySelector('.plan-card')?.classList.contains('plan-active')).toBe(true)

  const toggle = card.getByRole('button', { name: /计划/ })
  fireEvent.click(toggle)
  expect(toggle.getAttribute('aria-expanded')).toBe('false')
  expect(screen.queryByRole('listitem')).toBeNull()
  fireEvent.click(toggle)

  rerender(<PlanCard title="本轮计划" steps={steps.map((step) => ({ ...step, status: 'completed' }))} />)
  expect(screen.getByRole('region', { name: '本轮计划' }).classList.contains('plan-finished')).toBe(true)
  expect(screen.getByText('3/3')).toBeTruthy()
})

it('freezes the in-progress step and marks the plan stopped once the turn is no longer running', () => {
  const { container, rerender } = render(<PlanCard steps={steps} live={false} />)
  const card = within(screen.getByRole('region', { name: '计划' }))
  expect(container.querySelector('.plan-badge')?.textContent).toBe('已停止')
  expect(card.queryByRole('listitem', { current: 'step' })).toBeNull()
  expect(card.getAllByRole('listitem')[1].textContent).toBe('编写计划卡片已停止')
  expect(container.querySelector('.plan-card')?.classList.contains('plan-active')).toBe(false)
  rerender(<PlanCard steps={steps.map((step) => ({ ...step, status: 'completed' }))} live={false} />)
  expect(container.querySelector('.plan-badge')).toBeNull()
})
