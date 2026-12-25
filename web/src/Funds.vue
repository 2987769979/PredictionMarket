<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref, shallowRef, watch } from 'vue'
import { ChartNoAxesCombined, ChevronRight, RefreshCw, Info, CalendarDays } from 'lucide-vue-next'
import { api, state, date, pct, dir, orderStates } from './data'
import { recent, dateParams, useList, type DateSpan } from './lists'
import {
  account,
  fetchOrders,
  nextPeriod,
  paperOrders,
  startOf,
  summarize,
  units,
  type FundOrder,
  type Unit,
} from './funds'
import { money, periodLabel } from './fundDisplay'
import FundChart from './FundChart.vue'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'

const modes = [
  { key: false, label: '模拟' },
  { key: true, label: '实盘' },
]
const sources = { all: '全部来源', manual: '手动', auto: '自动', first: '自动首次', followup: '自动补单' }
const ranges = { all: '全部时间', today: '今天', week: '本周', month: '本月', recent: '近30天' }
const views = { net: '净盈亏', flow: '投入与回报', split: '盈利与亏损' }
const live = ref<boolean>(state.value.trading?.live ?? false)
const legacy = ref(false)
const modeName = computed(() => live.value ? '实盘' : legacy.value ? '旧版模拟' : '实时模拟')
const source = ref<keyof typeof sources>('all')
const range = ref<keyof typeof ranges | 'custom'>('all')
const span = reactive<DateSpan>({ from: '', to: '' })
const unit = ref<Unit>('hour'),
  view = ref<keyof typeof views>('net')
const rows = shallowRef<FundOrder[]>([])
const loading = ref(false),
  error = ref(''),
  updated = ref(0)
type DetailFilter = number | { version: number; name: string }
const inspected = ref<DetailFilter>()
const info = ref(false)
const bySource = ref(false)
const origins = ['manual', 'auto'] as const
const timeError = computed(() => span.from && span.to && span.from > span.to)
let timer = 0,
  request = 0
const manualUnit = ref(false)

/** 一次只查询一种交易模式。定时刷新保留已结算历史，手动刷新完整重读以便核对。 */
async function load(full = false) {
  const token = ++request
  loading.value = true
  try {
    const orders = await fetchOrders(
      live.value,
      async (path) => {
        if (token !== request) throw new Error('查询已取消')
        return await api(path)
      },
      full ? [] : rows.value,
    )
    if (token !== request) return
    // 未变动的定时轮询不打断图表缩放或鼠标悬浮。
    const old = rows.value
    if (
      full ||
      orders.length !== old.length ||
      orders.some(
        (o, i) =>
          o !== old[i] &&
          (o.id !== old[i].id ||
            o.status !== old[i].status ||
            o.payout !== old[i].payout ||
            o.filled_amount !== old[i].filled_amount ||
            o.filled_shares !== old[i].filled_shares),
      )
    )
      rows.value = orders
    updated.value = state.value.now || Date.now()
    error.value = ''
    if (range.value !== 'custom') setRange(range.value)
    if (!manualUnit.value) suggestUnit()
  } catch (e) {
    if (token === request) error.value = (e as Error).message
  } finally {
    if (token === request) loading.value = false
  }
}

/** 快捷范围在跨越北京时间零点后自动滚动，自定义日期始终保持所选值。 */
function setRange(key: keyof typeof ranges) {
  range.value = key
  const now = state.value.now || Date.now()
  const value = recent(now, key === 'all' ? 0 : key === 'recent' ? 30 : 1)
  if (key === 'week' || key === 'month') value.from = date(startOf(now, key), true).slice(0, 10)
  Object.assign(span, value)
}
/** 手动选择的日期不随午夜滚动。 */
function custom() {
  range.value = span.from || span.to ? 'custom' : 'all'
}

/** 清空来源及日期限制，保留模拟或实盘模式。 */
function clearFilters() {
  source.value = 'all'
  setRange('all')
}

/** 记住用户主动选择的时间粒度，后续刷新沿用该设置。 */
function selectUnit(key: Unit) {
  manualUnit.value = true
  unit.value = key
}

/** 只按下单时间和来源筛选，不受订单页面当前页码或关键字影响。 */
const filtered = computed(() => {
  const params = dateParams(span)
  const start = Number(params.get('start') ?? 0),
    end = Number(params.get('end') ?? Infinity)
  if (timeError.value) return []
  const orders = live.value ? rows.value : paperOrders(rows.value, legacy.value)
  return orders.filter(o => {
    if (o.created < start || o.created >= end) return false
    if (source.value === 'first' || source.value === 'followup')
      return o.origin === 'auto' && Boolean(o.is_followup) === (source.value === 'followup')
    return source.value === 'all' || o.origin === source.value
  })
})
/** 短历史按小时呈现更多细节。手动切换过的粒度不随后台刷新变化。 */
function suggestUnit() {
  const data = filtered.value
  const days = data.length ? (data[0].created - data[data.length - 1].created) / 86400000 : 0
  unit.value = days < 3 ? 'hour' : days <= 62 ? 'day' : days <= 370 ? 'week' : 'month'
}
const summary = computed(() => summarize(filtered.value, unit.value))
const total = computed(() => summary.value.total)
/** 同一刻度对照手动与自动订单的本金和回报，避免将两种来源各自归一化。 */
const sourceScale = computed(
  () => Math.max(...origins.flatMap((key) => [summary.value[key].cost, summary.value[key].proceeds])) || 1,
)
const points = computed(() => summary.value.points)
const spanText = computed(() => {
  const data = filtered.value
  if (!data.length) return ''
  const start = date(data[data.length - 1].created, true).slice(0, 10)
  const end = date(data[0].created, true).slice(0, 10)
  return start === end ? start : start + ' 至 ' + end
})
const donut = computed(() => {
  const s = total.value
  if (!s.count) return '#ecf1f5'
  const win = (s.wins / s.count) * 100,
    loss = ((s.wins + s.losses) / s.count) * 100
  return (
    'conic-gradient(#0d9e87 0 ' + win + '%, #de6475 ' + win + '% ' + loss + '%, #bcc9d6 ' + loss + '% 100%)'
  )
})

/** 卡片末端曲线使用整个筛选区间的累计值，长时间序列等距抽样并保留末值。 */
function spark(key: 'net' | 'cost' | 'proceeds' | 'profit' | 'loss') {
  const data = points.value
  const values = [0]
  const stride = Math.max(1, Math.ceil(data.length / 80))
  let sum = 0
  data.forEach((p, i) => {
    sum = key === 'net' ? p.cumulative : sum + p[key]
    if ((i + 1) % stride === 0 || i === data.length - 1) values.push(sum)
  })
  const min = Math.min(...values),
    max = Math.max(...values)
  return values
    .map(
      (v, i) =>
        (i ? 'L' : 'M') +
        (i * 140) / Math.max(1, values.length - 1) +
        ' ' +
        (max === min ? 24 : 27 - ((v - min) * 24) / (max - min)),
    )
    .join(' ')
}
const cards = computed(() => {
  const t = total.value
  return [
    {
      key: 'net',
      name: '净盈亏',
      value: money(t.net, true),
      color: t.net < 0 ? '#c5485c' : '#087e79',
      desc: '收益率 ' + pct(t.roi),
    },
    {
      key: 'cost',
      name: '总投入',
      value: money(t.cost),
      color: '#436fba',
      desc: '已成交 ' + (t.count + t.pending) + ' 笔',
    },
    {
      key: 'proceeds',
      name: '结算回报',
      value: money(t.proceeds),
      color: '#5371a2',
      desc: '已结算 ' + t.count + ' 笔',
    },
    {
      key: 'profit',
      name: '总盈利',
      value: money(t.profit),
      color: '#09896f',
      desc: '盈利 ' + t.wins + ' 笔',
    },
    { key: 'loss', name: '总亏损', value: money(t.loss), color: '#cf5366', desc: '亏损 ' + t.losses + ' 笔' },
  ] as const
})
const legend = computed(() =>
  view.value === 'net'
    ? [
        ['当期净盈利', '#0d9e87'],
        ['当期净亏损', '#de6475'],
        ['累计净盈亏', '#204d80'],
      ]
    : view.value === 'flow'
      ? [
          ['成交投入', '#5187dc'],
          ['结算回报', '#0d9e87'],
        ]
      : [
          ['盈利', '#0d9e87'],
          ['亏损', '#de6475'],
        ],
)

/** 分期明细只列出有订单的时段，搜索与翻页不改变上方汇总。 */
const periods = computed(() => points.value.filter((p) => p.count + p.pending + p.excluded > 0).reverse())
const peak = computed(() => periods.value.reduce((n, p) => Math.max(n, p.profit, p.loss), 0) || 1)
const table = useList(
  () => periods.value,
  (p) => periodLabel(p.start, unit.value),
)
const strategies = useList(
  () => summary.value.byStrategy,
  (r) => r.name + ' #' + r.version,
)
const detailTitle = computed(() => {
  const key = inspected.value
  if (key == null) return ''
  return modeName.value + '订单 · ' +
    (typeof key === 'number' ? periodLabel(key, unit.value) : key.name)
})
const detail = useList(
  () => {
    const key = inspected.value
    if (key == null) return []
    let orders: FundOrder[]
    if (typeof key === 'number') {
      const end = nextPeriod(key, unit.value)
      orders = filtered.value.filter((o) => o.created >= key && o.created < end)
    } else {
      orders = filtered.value.filter((o) => o.origin === 'auto' && (o.version_id || 0) === key.version)
    }
    return orders.map((o) => ({ ...o, item: account(o) }))
  },
  (o) =>
    [o.id, o.reasons, o.origin === 'auto' ? '自动' : '手动', dir(o.direction), orderStates[o.status]].join(
      ' ',
    ),
)
/** 时段和策略明细均沿用当前模式、来源和日期筛选。 */
function inspect(key: DetailFilter) {
  inspected.value = key
  detail.keyword = ''
  detail.first()
}
watch(live, () => {
  rows.value = []
  error.value = ''
  updated.value = 0
  load(true)
})
watch(source, () => {
  bySource.value = false
})
watch([source, legacy, () => span.from, () => span.to], () => {
  if (!manualUnit.value) suggestUnit()
})
watch([unit, live, legacy, source, () => span.from, () => span.to], () => {
  inspected.value = undefined
  strategies.keyword = ''
  strategies.first()
  table.keyword = ''
  table.first()
})
onMounted(() => {
  load(true)
  timer = window.setInterval(() => {
    if (!loading.value && !document.hidden) load()
  }, 15000)
})
onUnmounted(() => {
  request++
  clearInterval(timer)
})
</script>

<template>
  <div class="funds numeric">
    <section class="card controls">
      <div class="segments" aria-label="交易模式">
        <button v-for="m in modes" :key="m.label" :aria-pressed="live === m.key" @click="live = m.key">
          {{ m.label }}
        </button>
      </div>
      <select v-if="!live" v-model="legacy" aria-label="模拟数据来源">
        <option :value="false">实时模拟 · 币安</option>
        <option :value="true">旧版模拟 · 固定价</option>
      </select>
      <select v-model="source" aria-label="下单来源">
        <option v-for="(name, key) in sources" :key="key" :value="key">{{ name }}</option>
      </select>
      <div class="segments soft" aria-label="统计范围">
        <button v-for="(name, key) in ranges" :key="key" :aria-pressed="range === key" @click="setRange(key)">
          {{ name }}
        </button>
      </div>
      <div class="dates flex">
        <input type="date" aria-label="资金开始日期" v-model="span.from" @change="custom" />
        <small>至</small>
        <input type="date" aria-label="资金结束日期" v-model="span.to" @change="custom" />
      </div>
      <button :disabled="loading" class="refresh" title="完整刷新订单" @click="load(true)">
        <RefreshCw />刷新
      </button>
      <button class="link" title="统计口径" aria-label="统计口径" @click="info = true">
        <Info /><span>统计口径</span>
      </button>
    </section>
    <p v-if="timeError" class="notice alert">开始日期不能晚于结束日期</p>
    <p v-else-if="error" class="notice alert">{{ error }} <button @click="load(true)">重新加载</button></p>
    <section class="card empty" v-else-if="!filtered.length">
      <ChartNoAxesCombined />
      <p>{{ loading ? '正在汇总订单…' : '所选范围内没有' + modeName + '订单' }}</p>
      <button v-if="!loading && !live && !legacy && rows.some(o => o.topic == null)" @click="legacy = true">查看旧版模拟</button>
      <button
        v-if="!loading && (source !== 'all' || range !== 'all')"
        @click="clearFilters"
      >
        清空筛选
      </button>
      <small v-else-if="!loading">仅展示当前模式的订单，切换报表不会改变下单设置。</small>
    </section>
    <template v-else>
      <div class="kpis">
        <section class="card kpi" v-for="card in cards" :key="card.key" :style="{ '--accent': card.color }">
          <div class="between">
            <b>{{ card.name }}</b
            ><small>USDT</small>
          </div>
          <strong :title="card.value">{{ card.value }}</strong>
          <small>{{ card.desc }}</small>
          <svg viewBox="0 0 140 32" preserveAspectRatio="none" aria-hidden="true">
            <defs>
              <linearGradient :id="'fill-' + card.key" x1="0" x2="0" y1="0" y2="1">
                <stop offset="0" stop-color="currentColor" stop-opacity=".18" />
                <stop offset="1" stop-color="currentColor" stop-opacity=".01" />
              </linearGradient>
            </defs>
            <path :d="spark(card.key) + ' L140 32 L0 32 Z'" :fill="'url(#fill-' + card.key + ')'" />
            <path
              :d="spark(card.key)"
              stroke="currentColor"
              stroke-width="1.6"
              fill="none"
              vector-effect="non-scaling-stroke"
            />
          </svg>
        </section>
      </div>
      <p v-if="total.excluded" class="notice alert">
        本期有 {{ total.excluded }} 笔未成交、未确认或成交数据不完整的订单，已排除其金额。可在分期明细查看。
      </p>
      <div class="grid charts">
        <section class="card">
          <div class="between heading">
            <h3>
              资金走势<span class="pill" :class="live ? 'warn' : 'ok'">{{ modeName }}</span>
            </h3>
            <div class="segments soft" aria-label="汇总周期">
              <button
                v-for="(name, key) in units"
                :key="key"
                :aria-pressed="unit === key"
                @click="selectUnit(key)"
              >
                {{ name }}
              </button>
            </div>
          </div>
          <div class="between switching">
            <div class="tabs">
              <button
                v-for="(name, key) in views"
                :key="key"
                :aria-pressed="view === key"
                @click="view = key"
              >
                {{ name }}
              </button>
            </div>
            <div class="flex legend">
              <small v-for="[name, color] in legend" :key="name"
                ><i :style="{ background: color }"></i>{{ name }}</small
              >
            </div>
          </div>
          <FundChart :data="points" :view="view" :unit="unit" @inspect="inspect" />
          <div class="between notes">
            <small
              ><CalendarDays /> {{ spanText }} · {{ units[unit]
              }}{{ unit === 'week' ? '（周一起）' : '' }}</small
            >
            <small>点击柱形查看订单 · {{ date(updated, true).slice(11) }} 更新</small>
          </div>
        </section>
        <section class="card structure">
          <div class="between">
            <h3>{{ bySource ? '来源对比' : '结算分布' }}</h3>
            <button v-if="source === 'all'" class="link" @click="bySource = !bySource">
              {{ bySource ? '结算分布' : '来源对比' }}<ChevronRight />
            </button>
            <small v-else>{{ sources[source] }} · 已结算 {{ total.count }} 笔</small>
          </div>
          <template v-if="bySource">
            <div v-for="key in origins" :key="key" class="source-bars">
              <div class="between">
                <b>{{ sources[key] }}下单</b><small>{{ summary[key].count }} 笔已结算</small>
              </div>
              <div v-for="metric in ['cost', 'proceeds'] as const" :key="metric" class="source-line">
                <small>{{ metric === 'cost' ? '投入' : '回报' }}</small>
                <div class="track blank">
                  <div
                    :style="{
                      width: (summary[key][metric] / sourceScale) * 100 + '%',
                      background: metric === 'cost' ? '#5187dc' : '#0d9e87',
                    }"
                  ></div>
                </div>
                <b>{{ money(summary[key][metric]) }}</b>
              </div>
              <div class="between">
                <small>收益率 {{ pct(summary[key].roi) }}</small>
                <b :class="{ up: summary[key].net > 0, down: summary[key].net < 0 }"
                  >净盈亏 {{ money(summary[key].net, true) }}</b
                >
              </div>
            </div>
            <small>按实际成交统计，金额单位为 USDT。</small>
          </template>
          <template v-else>
            <div class="ring-area">
              <div
                class="ring"
                :style="{ background: donut }"
                role="img"
                :aria-label="
                  '盈利 ' + total.wins + ' 笔，亏损 ' + total.losses + ' 笔，持平 ' + total.flat + ' 笔'
                "
              >
                <div>
                  <strong>{{ total.count ? pct(total.wins / total.count) : '—' }}</strong
                  ><small>盈利订单占比</small>
                </div>
              </div>
              <div class="key">
                <div>
                  <i style="background: #0d9e87"></i>盈利<b>{{ total.wins }} 笔</b>
                </div>
                <div>
                  <i style="background: #de6475"></i>亏损<b>{{ total.losses }} 笔</b>
                </div>
                <div>
                  <i style="background: #bcc9d6"></i>持平<b>{{ total.flat }} 笔</b>
                </div>
              </div>
            </div>
            <div class="capital">
              <div class="between"><b>投入本金</b><small>USDT</small></div>
              <div class="track" :class="{ blank: !total.cost }">
                <div
                  :style="{ width: (total.cost ? (total.settledCost / total.cost) * 100 : 0) + '%' }"
                ></div>
              </div>
              <div class="between">
                <span><i style="background: #5187dc"></i>已结算本金</span
                ><b>{{ money(total.settledCost) }}</b>
              </div>
              <div class="between">
                <span><i style="background: #efb446"></i>待结算 · {{ total.pending }} 笔</span
                ><b>{{ money(total.pendingCost) }}</b>
              </div>
            </div>
            <small>净盈亏 = 结算回报 − 已结算本金</small>
          </template>
        </section>
      </div>
      <section v-if="summary.byStrategy.length" class="card">
        <div class="between heading">
          <h3>策略盈亏 <small>仅自动订单 · {{ modeName }} · USDT</small></h3>
          <SearchBox v-model="strategies.keyword" placeholder="查询策略或版本编号" />
        </div>
        <div class="strategy-scroll">
          <table class="breakdown">
            <thead>
              <tr>
                <th>策略 / 版本</th><th>总投入</th><th>待结算</th><th>赢 / 输 / 平</th><th>胜率</th>
                <th>盈利</th><th>亏损</th><th>净盈亏</th><th>收益率</th><th>订单</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="s in strategies.rows" :key="s.version">
                <td>{{ s.name }}<small v-if="s.version">版本编号 #{{ s.version }}</small></td>
                <td>{{ money(s.cost) }}</td>
                <td>{{ s.pending }} 笔</td>
                <td>{{ s.wins }} / {{ s.losses }} / {{ s.flat }}</td>
                <td>{{ pct(s.count ? s.wins / s.count : null) }}</td>
                <td>{{ money(s.profit) }}</td>
                <td>{{ money(s.loss) }}</td>
                <td :class="{ up: s.net > 0, down: s.net < 0 }"><b>{{ money(s.net, true) }}</b></td>
                <td>{{ pct(s.roi) }}</td>
                <td>
                  <button class="link" @click="inspect({ version: s.version, name: s.name })">
                    {{ s.count + s.pending + s.excluded }} 笔<ChevronRight />
                  </button>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="empty" v-if="!strategies.rows.length">没有符合条件的策略</p>
        <Pager :info="strategies.pager" />
        <small>胜率按已结算订单中的盈利笔数计算。历史自动订单保留原始盈亏，不拆分到各策略。</small>
      </section>
      <section class="card">
        <div class="between heading">
          <h3>
            分期明细 <small>{{ units[unit] }} · 仅列有订单的时段</small>
          </h3>
          <SearchBox v-model="table.keyword" placeholder="查找日期或时段" />
        </div>
        <table class="breakdown">
          <thead>
            <tr>
              <th>下单时段</th>
              <th>总投入</th>
              <th>待结算本金</th>
              <th>结算回报</th>
              <th>盈利</th>
              <th>亏损</th>
              <th class="center">亏损 / 盈利对比</th>
              <th>净盈亏</th>
              <th>收益率</th>
              <th>订单</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="p in table.rows" :key="p.start">
              <td>{{ periodLabel(p.start, unit) }}</td>
              <td>{{ money(p.cost) }}</td>
              <td>{{ money(p.pendingCost) }}</td>
              <td>{{ money(p.proceeds) }}</td>
              <td>{{ money(p.profit) }}</td>
              <td>{{ money(p.loss) }}</td>
              <td>
                <div class="balance">
                  <span :style="{ width: (p.loss / peak) * 50 + '%' }"></span
                  ><span :style="{ width: (p.profit / peak) * 50 + '%' }"></span>
                </div>
              </td>
              <td :class="{ up: p.net > 0, down: p.net < 0 }">
                <b>{{ money(p.net, true) }}</b>
              </td>
              <td>{{ pct(p.roi) }}</td>
              <td>
                <button class="link" @click="inspect(p.start)">
                  {{ p.count + p.pending + p.excluded }} 笔<ChevronRight />
                </button>
              </td>
            </tr>
          </tbody>
        </table>
        <p class="empty" v-if="!table.rows.length">没有匹配的时段</p>
        <Pager :info="table.pager" />
      </section>
      <small
        >按下单时间归属，回报含返还的本金。{{
          live
            ? '实盘按记录的成交额、成交份数和官方每份兑付计算，未另扣预估费用，回报不代表已领取。'
            : legacy ? '旧版按固定报价和永续 K 线模拟，单独统计。' : '按币安询价到手份数和官方每份兑付模拟。待结算单暂不计盈亏。'
        }}</small
      >
    </template>

    <el-dialog
      :model-value="inspected != null"
      @close="inspected = undefined"
      width="850px"
      :title="detailTitle"
    >
      <div class="between heading">
        <small>按下单时间倒序 · USDT</small
        ><SearchBox v-model="detail.keyword" placeholder="订单号、策略、方向或状态" />
      </div>
      <table>
        <thead>
          <tr>
            <th>订单 / 下单时间</th>
            <th>来源 / 策略</th>
            <th>状态</th>
            <th>成交投入</th>
            <th>结算回报</th>
            <th>净盈亏</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="o in detail.rows" :key="o.id">
            <td>
              #{{ o.id }} · {{ dir(o.direction) }}<small>{{ date(o.created, true) }}</small>
            </td>
            <td class="reason">
              {{ o.is_followup ? '自动补单' : o.origin === 'auto' ? '自动' : '手动' }}<small>{{ o.reasons }}</small>
            </td>
            <td>{{ orderStates[o.status] || o.status }}<small v-if="!o.item">未计入</small></td>
            <td>{{ o.item ? money(o.item.cost.toNumber()) : '—' }}</td>
            <td>{{ o.item?.proceeds != null ? money(o.item.proceeds.toNumber()) : '—' }}</td>
            <td>{{ o.item?.net != null ? money(o.item.net.toNumber(), true) : '—' }}</td>
          </tr>
        </tbody>
      </table>
      <p v-if="!detail.rows.length" class="empty">没有符合条件的订单</p>
      <Pager :info="detail.pager" />
    </el-dialog>
    <el-dialog v-model="info" title="资金统计口径" width="540px">
      <div class="rules">
        <p>
          按北京时间的下单时间分组，选定日期包含当天。每周从周一开始，跨期结算回填到原订单。累计曲线从所选范围起算。
        </p>
        <p>
          <b>总投入</b>
          包含已结算和待结算本金。模拟使用下单金额，实盘使用实际成交额。未确认、未成交或资料不完整的订单不计金额。
        </p>
        <p>
          <b>结算回报</b>
          是已结算份数乘以每份兑付，包含返还的本金。实时模拟使用币安返回的预计到手份数，不重复扣除预估费用。旧版模拟按固定价单列。实盘以钱包实际到账为准。
        </p>
        <p>
          <b>总盈利、总亏损</b>
          分别汇总每笔正收益和负收益的绝对值。净盈亏等于总盈利减总亏损，收益率等于净盈亏除以已结算本金。
        </p>
        <p>每个策略版本按独立订单统计。同一期多笔订单分别计算盈亏，旧版自动订单单独汇总。切换报表不会修改任何下单设置。</p>
      </div>
    </el-dialog>
  </div>
</template>

<style scoped>
/* 控件与图表沿用桌面控制台的主色，窄屏允许控件换行。 */
.funds {
  display: grid;
  gap: 16px;
  min-width: 0;
  grid-template-columns: minmax(0, 1fr);
}
.controls,
.segments,
.tabs,
.heading,
.switching,
.notes {
  display: flex;
  align-items: center;
}
.controls {
  padding: 14px 17px;
  flex-wrap: wrap;
  gap: 12px;
}
.controls select,
.controls input {
  font-size: 13px;
  padding: 5px 8px;
}
.segments {
  border: 1px solid #d7e3ed;
  border-radius: 7px;
  overflow: hidden;
}
.segments button,
.tabs button,
.link {
  border: 0;
  border-radius: 0;
  color: #557087;
  background: transparent;
}
.segments button {
  min-height: 34px;
  padding: 6px 12px;
}
.segments button + button {
  border-left: 1px solid #e4ebf0;
}
.segments button:hover,
.tabs button:hover,
.link:hover {
  color: var(--main);
  background: #f4faf9;
}
.segments [aria-pressed='true'] {
  background: var(--main);
  color: white;
  font-weight: 600;
}
.soft [aria-pressed='true'] {
  background: #e1f5f1;
  color: #06746d;
}
.refresh {
  margin-left: auto;
  min-height: 36px;
}
.link {
  color: var(--main);
  gap: 4px;
  padding: 4px;
  border-radius: 4px;
}
.kpis {
  display: grid;
  grid-template-columns: repeat(5, minmax(0, 1fr));
  gap: 13px;
}
.kpi {
  padding: 14px 18px 8px;
  overflow: hidden;
}
.kpi:first-child {
  background: linear-gradient(110deg, color-mix(in srgb, var(--accent) 7%, white), white);
  border-color: color-mix(in srgb, var(--accent) 26%, white);
}
.kpi > .between:first-child {
  margin-bottom: 2px;
}
.kpi .between b {
  font-size: 13px;
  color: #466079;
  font-weight: 500;
}
.kpi .between small {
  font-size: 10px;
  letter-spacing: 0.5px;
}
.kpi strong {
  display: block;
  font-size: clamp(21px, 1.9vw, 30px);
  letter-spacing: -0.4px;
  overflow-wrap: anywhere;
  line-height: 1.45;
  margin-bottom: 1px;
}
.kpi:is(:first-child, :nth-child(n + 4)) strong {
  color: var(--accent);
}
.kpi svg {
  width: 100%;
  height: 32px;
  color: var(--accent);
  display: block;
  margin-top: 8px;
}
.charts {
  grid-template-columns: minmax(0, 2.2fr) minmax(302px, 1fr);
}
.heading,
.switching,
.notes,
.legend {
  flex-wrap: wrap;
  gap: 9px;
}
.switching {
  padding-bottom: 12px;
}
.tabs {
  gap: 14px;
}
.tabs button {
  padding: 7px 0;
  border-bottom: 2px solid transparent;
}
.tabs [aria-pressed='true'] {
  font-weight: 600;
  border-color: var(--main);
  color: var(--main);
}
.legend {
  margin: 0;
}
.legend small {
  font-size: 11px;
}
i {
  display: inline-block;
  width: 9px;
  height: 9px;
  border-radius: 3px;
  margin-right: 6px;
}
.notes {
  margin-top: 4px;
}
.notes small {
  font-size: 11px;
}
.structure {
  display: flex;
  flex-direction: column;
}
.source-bars {
  flex: 1;
  display: grid;
  align-content: center;
  gap: 12px;
  font-size: 13px;
  padding: 10px 0 16px;
}
.source-bars + .source-bars {
  border-top: 1px solid var(--line);
}
.source-line {
  display: grid;
  align-items: center;
  grid-template-columns: 30px minmax(0, 1fr) minmax(50px, max-content);
  gap: 10px;
  text-align: right;
}
.source-line small {
  text-align: left;
}
.ring-area {
  display: flex;
  align-items: center;
  justify-content: space-around;
  gap: 14px;
  flex: 1;
  padding: 8px 0 17px;
}
.ring {
  display: grid;
  place-items: center;
  width: clamp(123px, 10vw, 166px);
  aspect-ratio: 1;
  border-radius: 50%;
}
.ring > div {
  width: 77%;
  aspect-ratio: 1;
  display: flex;
  flex-direction: column;
  justify-content: center;
  text-align: center;
  border-radius: 50%;
  background: white;
}
.ring strong {
  font-size: clamp(17px, 1.5vw, 24px);
}
.ring small {
  font-size: 11px;
}
.key {
  width: 39%;
  color: #526a82;
  font-size: 13px;
}
.key div {
  display: flex;
  align-items: center;
  gap: 2px;
  margin: 12px 0;
  white-space: nowrap;
}
.key b {
  margin-left: auto;
  color: #1b344a;
}
.capital {
  border-top: 1px solid var(--line);
  padding: 15px 0 11px;
  display: grid;
  gap: 9px;
  font-size: 13px;
}
.capital span {
  color: #536c82;
}
.track {
  border-radius: 5px;
  background: #efb446;
  height: 8px;
  overflow: hidden;
}
.track.blank {
  background: #ecf1f5;
}
.track div {
  background: #5187dc;
  height: 100%;
}
.strategy-scroll {
  overflow-x: auto;
}
.breakdown :is(th, td):not(:first-child, .center) {
  text-align: right;
}
.breakdown .center {
  text-align: center;
}
.breakdown td {
  white-space: nowrap;
}
.balance {
  height: 10px;
  min-width: 85px;
  position: relative;
}
.balance:after {
  content: '';
  position: absolute;
  left: 50%;
  height: 16px;
  top: -3px;
  width: 1px;
  background: #c4d1dc;
}
.balance span {
  position: absolute;
  height: 100%;
  border-radius: 3px 0 0 3px;
  background: #de6475;
  right: 50%;
}
.balance span + span {
  left: 50%;
  border-radius: 0 3px 3px 0;
  background: #0d9e87;
}
.reason {
  max-width: 220px;
  overflow-wrap: anywhere;
}
.rules {
  display: grid;
  gap: 12px;
  line-height: 1.8;
}
@media (max-width: 1350px) {
  .controls {
    gap: 8px;
  }
  .segments button {
    padding-inline: 9px;
  }
  .kpi {
    padding: 12px 12px 7px;
  }
  .kpis {
    gap: 9px;
  }
  .breakdown :is(th, td) {
    padding-inline: 6px;
  }
  .breakdown td {
    font-size: 12px;
  }
}
@media (max-width: 1230px) {
  .controls {
    padding: 12px;
    gap: 6px;
  }
  .controls .link span {
    display: none;
  }
  .controls .dates {
    gap: 4px;
  }
  .controls .dates input {
    width: 132px;
    padding-inline: 5px;
  }
  .controls .segments button,
  .refresh {
    padding-inline: 7px;
  }
}
</style>
