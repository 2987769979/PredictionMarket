import test from 'node:test'
import assert from 'node:assert/strict'
import { account, fetchOrders, nextPeriod, paperOrders, startOf, summarize, dayMs } from '../src/funds.ts'

/** 构造只含统计所需字段的订单，不连接交易账户或写入数据库。 */
const time = (local) => Date.parse(local + '+08:00')
const start = time('2026-12-21T00:00:00')
const paper = (id, changes = {}) => ({
  id,
  live: false,
  origin: 'auto',
  status: 'settled',
  created: start + id * 300000,
  amount: 1,
  shares: 2,
  payout: 1,
  filled_amount: null,
  filled_shares: null,
  ...changes,
})
const live = (id, changes = {}) =>
  paper(id, { live: true, filled_amount: 1.25, filled_shares: 2.7, ...changes })

test('币安模拟按到手份数兑付，报价费用不重复扣，未结算及旧版实盘分开', () => {
  const rows = [
    paper(1, { topic: 55, shares: 2.45, fee: 0.05, payout: 1 }),
    paper(2, { topic: 56, shares: 1.8, payout: 0.5 }),
    paper(3, { topic: 57, shares: 2.1, payout: 0 }),
    paper(4, { topic: 58, shares: 2.55, payout: null, status: 'paper' }),
    paper(5, { topic: null }), live(6, { topic: 60 }),
  ]
  const { total } = summarize(paperOrders(rows, false), 'day')
  assert.deepEqual([total.cost, total.proceeds, total.profit, total.loss, total.net, total.pending],
    [4, 3.35, 1.45, 1.1, 0.35, 1])
  assert.deepEqual(paperOrders(rows, true).map(o => o.id), [5])
})

test('逐单计算总盈利与总亏损，旧版合并订单只计一次', () => {
  const rows = Array.from({ length: 50 }, (_, i) => paper(i, { payout: i < 27 ? 1 : 0, reasons: 'A、B' }))
  rows.push(paper(51, { origin: 'manual', amount: 2, shares: 4, payout: 0 }))
  for (const unit of ['hour', 'day', 'week', 'month']) {
    const { total, points, manual, auto } = summarize(rows, unit)
    assert.deepEqual(
      [total.cost, total.proceeds, total.profit, total.loss, total.net, total.count],
      [52, 54, 27, 25, 2, 51],
    )
    assert.equal(total.roi, 2 / 52)
    assert.equal(points.at(-1).cumulative, total.net)
    assert.equal(manual.net, -2)
    assert.equal(auto.net, 4)
  }
})

test('同一期多策略独立归属，按版本区分同名策略，旧单与手动单不分摊', () => {
  const orders = [
    paper(1, { version_id: 6, reasons: '原始多空比 v1', created: start }),
    paper(2, { version_id: 8, reasons: 'S3 v1', created: start }),
    paper(3, { version_id: 11, reasons: 'S3 v1', created: start }),
    paper(4, { version_id: 8, reasons: 'S3 v1', payout: 0 }),
    paper(5, { version_id: 6, reasons: '原始多空比 v1', status: 'paper', payout: null }),
    paper(6, { origin: 'manual', version_id: 0, payout: 0 }),
    paper(7, { version_id: 0, reasons: 'A、B', payout: 0 }),
  ]
  const { total, auto, byStrategy } = summarize(orders, 'day')
  assert.deepEqual(byStrategy.map(s => [s.version, s.wins, s.losses, s.pending, s.net]), [
    [6, 1, 0, 1, 1], [8, 1, 1, 0, 0], [11, 1, 0, 0, 1], [0, 0, 1, 0, -1],
  ])
  assert.equal(byStrategy.at(-1).name, '历史自动订单')
  assert.equal(byStrategy.reduce((sum, s) => sum + s.cost, 0), auto.cost)
  assert.equal(byStrategy.reduce((sum, s) => sum + s.net, 0), auto.net)
  assert.equal(total.net, 0)
  assert.equal(auto.net, 1)
  assert.deepEqual(summarize([orders[5]], 'day').byStrategy, [])
})

test('实盘按实际成交与每份兑付计算，待结算不计亏损，未知单不计本金', () => {
  const { total } = summarize(
    [
      live(1, { fee: 0.1, payout: 0.5 }),
      live(2, { status: 'filled', payout: null }),
      live(3, { payout: 0 }),
      live(4, { filled_amount: null }),
      live(5, { filled_shares: null }),
      live(6, { payout: null }),
      ...['unknown', 'submitting', 'submitted', 'reviewed', 'unfilled'].map((status, i) =>
        live(7 + i, { status }),
      ),
    ],
    'hour',
  )
  assert.deepEqual(
    [total.cost, total.pendingCost, total.settledCost, total.proceeds],
    [3.75, 1.25, 2.5, 1.35],
  )
  assert.deepEqual([total.profit, total.loss, total.net, total.roi], [0.1, 1.25, -1.15, -0.46])
  assert.deepEqual([total.count, total.pending, total.excluded], [2, 1, 8])
})

test('没有结算时收益率为空，保留历史持平结果与精确的小数金额', () => {
  const pending = summarize([paper(1, { status: 'paper', payout: null })], 'day').total
  assert.equal(pending.roi, null)
  assert.equal(pending.loss, 0)
  assert.equal(account(paper(3, { amount: 0.03, shares: 0.1, payout: 0.3 })).net.toNumber(), 0)
  assert.equal(summarize([paper(5, { payout: 0.5 })], 'day').total.flat, 1)
  assert.deepEqual(summarize([], 'day').points, [])
})

test('北京时间整点、周一、闰年二月和跨年边界连续且不重复', () => {
  const cases = [
    ['hour', '2026-12-20T23:00:00', '2026-12-21T00:00:00'],
    ['day', '2026-12-31T00:00:00', '2027-01-01T00:00:00'],
    ['week', '2026-12-28T00:00:00', '2027-01-04T00:00:00'],
    ['month', '2024-02-01T00:00:00', '2024-03-01T00:00:00'],
  ]
  for (const [unit, a, b] of cases) {
    assert.equal(startOf(time(b) - 1, unit), time(a))
    assert.equal(startOf(time(b), unit), time(b))
    assert.equal(nextPeriod(time(a), unit), time(b))
    const { points } = summarize([paper(1, { created: time(b) - 1 }), paper(2, { created: time(b) })], unit)
    assert.deepEqual(
      points.map((p) => p.count),
      [1, 1],
    )
  }
  const { points } = summarize(
    [paper(1, { created: start, resolved: start + dayMs }), paper(2, { created: start + 2 * dayMs })],
    'day',
  )
  assert.deepEqual(
    points.map((p) => p.cumulative),
    [1, 1, 2],
  )
})

test('超过两页时读全历史，轮询只刷新未完成记录及其前面的页面', async () => {
  let rows = Array.from({ length: 230 }, (_, i) => paper(230 - i))
  const calls = []
  const read = async (path) => {
    const args = new URL(path, 'http://localhost').searchParams
    assert.equal(args.get('kind'), 'paper')
    const page = Number(args.get('page'))
    calls.push(page)
    return { page, total: rows.length, rows: rows.slice((page - 1) * 100, page * 100) }
  }
  rows[150] = paper(80, { status: 'paper', payout: null })
  const first = await fetchOrders(false, read)
  assert.equal(summarize(first, 'day').total.pending, 1)
  assert.deepEqual(calls, [1, 2, 3])
  calls.length = 0
  rows[150] = paper(80)
  rows.unshift(paper(231))
  const refreshed = await fetchOrders(false, read, first)
  assert.deepEqual(calls, [1, 2])
  assert.deepEqual(refreshed, rows)
  calls.length = 0
  assert.deepEqual(await fetchOrders(false, read, refreshed), rows)
  assert.deepEqual(calls, [1])
})

test('翻页期间插入订单时重读，拒绝混入其他模式和不完整分页', async () => {
  const rows = Array.from({ length: 106 }, (_, i) => live(106 - i))
  let reads = 0
  const orders = await fetchOrders(true, async (path) => {
    const page = Number(new URL(path, 'http://localhost').searchParams.get('page'))
    if (++reads === 2) rows.unshift(live(107))
    return { page, total: rows.length, rows: rows.slice((page - 1) * 100, page * 100) }
  })
  assert.deepEqual(orders, rows)
  await assert.rejects(fetchOrders(true, async () => ({ page: 1, total: 1, rows: [paper(1)] })))
  await assert.rejects(fetchOrders(false, async () => ({ page: 1, total: 2, rows: [paper(1)] })))
})
