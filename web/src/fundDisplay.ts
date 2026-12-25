import { date, fmt } from './data'
import { nextPeriod, type Unit } from './funds'

/** USDT 通常展示两位小数，确有更小金额时保留精度，避免把小额盈亏显示为零。 */
export function money(v: number, signed = false) {
  const amount = Math.abs(v)
  const prefix = v < 0 ? '−' : signed && v > 0 ? '+' : ''
  if (amount && amount < 0.00000001) return prefix + '<0.00000001'
  return (
    prefix +
    (Number.isInteger(amount * 100)
      ? fmt(amount)
      : amount.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 8 }))
  )
}

/** 图表悬浮框、分期明细和订单弹窗使用一致的自然周期标题。 */
export function periodLabel(start: number, unit: Unit) {
  const full = date(start, true)
  if (unit === 'hour') return full.slice(0, 13) + ':00'
  if (unit === 'month') return full.slice(0, 7)
  if (unit === 'week')
    return full.slice(0, 10) + ' 至 ' + date(nextPeriod(start, unit) - 1, true).slice(0, 10)
  return full.slice(0, 10)
}
