import Decimal from 'decimal.js'

/** 订单记录接口的统计字段。不使用报价估算实际成交或以永续行情重算历史订单。 */
export interface FundOrder {
  id: number
  topic: number | null
  live: boolean
  origin: 'manual' | 'auto'
  is_followup?: boolean
  version_id: number
  created: number
  status: string
  amount: number
  shares: number
  filled_amount: number | null
  filled_shares: number | null
  payout: number | null
  direction: number
  reasons: string
}
/** 升级前固定价模拟没有预测市场场次。两类样本分开统计。 */
export function paperOrders(rows: FundOrder[], legacy: boolean) {
  return rows.filter(o => !o.live && (o.topic == null) === legacy)
}
export type Unit = 'hour' | 'day' | 'week' | 'month'
export const units: Record<Unit, string> = { hour: '每小时', day: '每日', week: '每周', month: '每月' }
export const dayMs = 86400000
const offset = dayMs / 3
const Money = Decimal.clone({ precision: 48 })
const zero = new Money(0)

/** 复用管理员订单接口并校验分页完整性。后台轮询只读到上一轮最后一笔仍可能变化的订单。 */
export async function fetchOrders(
  live: boolean,
  read: (path: string) => Promise<{ page: number; total: number; rows: FundOrder[] }>,
  cached: FundOrder[] = [],
) {
  const size = 100
  const mutable = cached.reduce(
    (last, row, i) => (['settled', 'reviewed', 'unfilled'].includes(row.status) ? last : i),
    -1,
  )
  for (let attempt = 0; attempt < 2; attempt++) {
    const rows: FundOrder[] = []
    let total = 0
    for (let page = 1; ; page++) {
      const data = await read('orders?kind=' + (live ? 'live' : 'paper') + '&size=' + size + '&page=' + page)
      if (page === 1) total = data.total
      // 插入新单会移动后续页的边界。丢弃本次结果并重读，避免重计或少计。
      if (
        data.total !== total ||
        data.page !== page ||
        data.rows.length !== Math.min(size, total - rows.length)
      )
        break
      if (
        data.rows.some(
          (r, i) =>
            Boolean(r.live) !== live || r.id >= (i ? data.rows[i - 1].id : (rows.at(-1)?.id ?? Infinity)),
        )
      )
        break
      rows.push(...data.rows)
      if (rows.length === total) return rows
      const consumed = rows.length - (total - cached.length)
      if (consumed > 0 && consumed > mutable && cached[consumed - 1]?.id === rows.at(-1)?.id)
        return rows.concat(cached.slice(consumed))
    }
  }
  throw new Error('订单记录正在变化，未取得完整数据，请刷新重试')
}

/** 全天以北京时间划分，周一零点为每周起点，月初零点为每月起点。 */
export function startOf(ms: number, unit: Unit) {
  const local = new Date(ms + offset)
  if (unit === 'hour') local.setUTCMinutes(0, 0, 0)
  else local.setUTCHours(0, 0, 0, 0)
  if (unit === 'week') local.setUTCDate(local.getUTCDate() - ((local.getUTCDay() + 6) % 7))
  if (unit === 'month') local.setUTCDate(1)
  return local.getTime() - offset
}

/** 下一个自然周期的开始，同时也是当前周期不包含的上界。 */
export function nextPeriod(start: number, unit: Unit) {
  if (unit !== 'month') return start + (unit === 'hour' ? 3600000 : unit === 'week' ? 7 * dayMs : dayMs)
  const local = new Date(start + offset)
  local.setUTCMonth(local.getUTCMonth() + 1)
  return local.getTime() - offset
}

/** 有成交的待结算订单只占用本金。未成交、未确认及数据不全的记录不进入资金统计。 */
export function account(order: FundOrder) {
  const paid = order.live ? order.filled_amount : order.amount
  const qty = order.live ? order.filled_shares : order.shares
  const settled = order.status === 'settled'
  const pending = order.status === (order.live ? 'filled' : 'paper')
  if (
    (!settled && !pending) ||
    paid == null ||
    !Number.isFinite(paid) ||
    paid <= 0 ||
    qty == null ||
    !Number.isFinite(qty) ||
    qty <= 0
  )
    return null
  const cost = new Money(paid)
  if (pending) return { cost, proceeds: null, net: null }
  if (order.payout == null || !Number.isFinite(order.payout) || order.payout < 0 || order.payout > 1)
    return null
  const proceeds = new Money(qty).times(order.payout)
  return { cost, proceeds, net: proceeds.minus(cost) }
}

/** 逐笔拆分盈利与亏损，保留十进制精度到图表展示阶段。 */
class Ledger {
  cost = zero
  settledCost = zero
  proceeds = zero
  profit = zero
  loss = zero
  wins = 0
  losses = 0
  flat = 0
  pending = 0
  excluded = 0

  /** 汇总一笔已分类订单，不对待结算本金预判盈亏。 */
  add(item: ReturnType<typeof account>) {
    if (!item) {
      this.excluded++
      return
    }
    this.cost = this.cost.plus(item.cost)
    if (item.net === null) {
      this.pending++
      return
    }
    this.settledCost = this.settledCost.plus(item.cost)
    this.proceeds = this.proceeds.plus(item.proceeds)
    if (item.net.gt(0)) {
      this.profit = this.profit.plus(item.net)
      this.wins++
    } else if (item.net.lt(0)) {
      this.loss = this.loss.minus(item.net)
      this.losses++
    } else this.flat++
  }

  /** 收益率只使用已结算本金。未产生结算时不显示虚假的 0% 收益率。 */
  result() {
    const net = this.profit.minus(this.loss)
    const count = this.wins + this.losses + this.flat
    return {
      cost: this.cost.toNumber(),
      settledCost: this.settledCost.toNumber(),
      pendingCost: this.cost.minus(this.settledCost).toNumber(),
      proceeds: this.proceeds.toNumber(),
      profit: this.profit.toNumber(),
      loss: this.loss.toNumber(),
      net: net.toNumber(),
      roi: count ? net.div(this.settledCost).toNumber() : null,
      wins: this.wins,
      losses: this.losses,
      flat: this.flat,
      pending: this.pending,
      excluded: this.excluded,
      count,
    }
  }
}

export type Summary = ReturnType<Ledger['result']>
export type FundPoint = Summary & { start: number; cumulative: number }

/** 以订单创建时间归属周期，迟到的结算回填原周期。中间空白时间补零，累计盈亏延续上一期。 */
export function summarize(orders: FundOrder[], unit: Unit) {
  const total = new Ledger()
  const groups = new Map<number, Ledger>()
  const sources = { manual: new Ledger(), auto: new Ledger() }
  const strategies = new Map<number, { name: string; ledger: Ledger }>()
  let first = Infinity,
    last = -Infinity
  for (const row of orders) {
    const item = account(row)
    const key = startOf(row.created, unit)
    first = Math.min(first, key)
    last = Math.max(last, key)
    const bucket = groups.get(key) ?? new Ledger()
    groups.set(key, bucket)
    bucket.add(item)
    total.add(item)
    sources[row.origin].add(item)
    // 旧单可能由多个策略共同触发，缺少版本编号时不按名称拆分或猜测归属。
    if (row.origin === 'auto') {
      const version = row.version_id || 0
      let strategy = strategies.get(version)
      if (!strategy) {
        strategy = { name: version ? row.reasons : '历史自动订单', ledger: new Ledger() }
        strategies.set(version, strategy)
      }
      strategy.ledger.add(item)
    }
  }
  const points: FundPoint[] = []
  let cumulative = zero
  const empty = new Ledger().result()
  for (let start = first; start <= last; start = nextPeriod(start, unit)) {
    const group = groups.get(start)
    if (group) cumulative = cumulative.plus(group.profit).minus(group.loss)
    points.push({ start, ...(group?.result() ?? empty), cumulative: cumulative.toNumber() })
  }
  const byStrategy = [...strategies].map(([version, { name, ledger }]) => ({
    version, name, ...ledger.result(),
  })).sort((a, b) => (a.version || Infinity) - (b.version || Infinity))
  return { total: total.result(), points, manual: sources.manual.result(), auto: sources.auto.result(), byStrategy }
}
