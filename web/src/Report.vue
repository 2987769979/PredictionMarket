<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, reactive, watch, type CSSProperties } from 'vue'
import { RefreshCw, ArrowUpRight, ChartColumnBig } from 'lucide-vue-next'
import { api, state, page, versions, pct, fmt, date, type Data } from './data'
import R2Tiers from './R2Tiers.vue'
import { dateParams, signalFilter, recent, useList, type DateSpan } from './lists'
import SearchBox from './SearchBox.vue'
import Pager from './Pager.vue'

/** 默认汇总当前启用版本的全部实时数据，时间按预测窗口开始时刻计算。 */
const periods = [
  [0, '全部时间'],
  [1, '今天'],
  [7, '近 7 天'],
  [30, '近 30 天'],
] as const
const days = ref(0)
const span = reactive<DateSpan>({ from: '', to: '' })
const data = ref<Data[]>([])
const family = ref<{levels: Data[]; cohorts: Data[]}>({ levels: [], cohorts: [] })
const familyIds = computed(() => new Set(versions.value.filter(v => v.rule.r2).map(v => v.id)))
const loading = ref(false),
  error = ref(''),
  updated = ref(0)
const sort = ref('total')
let ticket = 0,
  timer = 0
/** 仅应用最后一次请求的结果，避免旧区间覆盖刚选中的日期。 */
async function load() {
  const current = ++ticket
  loading.value = true
  try {
    if (span.from && span.to && span.from > span.to) throw new Error('开始日期不能晚于结束日期')
    const range = dateParams(span)
    const [rows, report] = await Promise.all([api('statistics?active=true&' + range), api('statistics/r2?' + range)])
    if (ticket !== current) return
    data.value = rows
    family.value = report
    updated.value = state.value.now
    error.value = ''
  } catch (e) {
    if (ticket === current) error.value = (e as Error).message
  } finally {
    if (ticket === current) loading.value = false
  }
}
/** 排序使用未四舍五入的比率，尚无可判定样本的版本排在最后。 */
const list = useList(
  () =>
    [...data.value].sort(
      (a, b) =>
        (b[sort.value] ?? -1) - (a[sort.value] ?? -1) || b.total - a.total || a.version_id - b.version_id,
    ),
  (r) => r.name + ' v' + r.rev,
)
watch(sort, list.first)
/** 还原默认报表范围和命中次数排序。 */
function resetReport() {
  list.keyword = ''
  sort.value = 'total'
  applyRange(0)
}
/** 切换日期区间时清除旧数据，避免在新日期下短暂显示旧结果。 */
function applyRange(n: number) {
  days.value = n
  if (n >= 0) Object.assign(span, recent(state.value.now, n))
  list.first()
  data.value = []
  family.value = { levels: [], cohorts: [] }
  load()
}
/** 当前筛选范围内按样本数加权汇总，统计不随图表翻页改变。 */
const totals = computed(() => {
  let total = 0,
    wins = 0,
    losses = 0,
    ties = 0,
    pending = 0,
    conflicts = 0
  // 对 R2 命中版本集合取并集，任意关键词筛选后仍只计算一次。独立策略统计行保留全部命中。
  const included = new Set(list.all.map(r => r.version_id))
  const ordinary = list.all.filter(r => !familyIds.value.has(r.version_id))
  const groups = family.value.cohorts.filter(c => c.ids.split(',').some((id: string) => included.has(Number(id))))
  for (const r of [...ordinary, ...groups]) {
    total += r.total
    wins += r.wins
    losses += r.losses
    ties += r.ties
    pending += r.pending
    conflicts += r.conflicts
  }
  const n = wins + losses
  return {
    total,
    wins,
    losses,
    ties,
    pending,
    conflicts,
    n,
    accuracy: n ? wins / n : null,
    errorRate: n ? losses / n : null,
  }
})
const maxHits = computed(() => list.all.reduce((max, r) => Math.max(max, r.total), 1))
/** 用相同数值尺度绘制各页柱条，小样本也保留明确的数字。 */
function width(value: number): CSSProperties {
  return { width: value * 100 + '%' }
}
/** 直达同一统计区间与版本的原始窗口，点击对错次数还能限定判定类型。 */
function inspect(row: Data, status = '') {
  signalFilter.value = { ...span, version: row.version_id, status }
  page.value = 3
}
onMounted(() => {
  load()
  timer = window.setInterval(() => {
    if (loading.value) return
    if (days.value > 0 && span.to !== recent(state.value.now, days.value).to) applyRange(days.value)
    else load()
  }, 15000)
})
onUnmounted(() => {
  ticket++
  clearInterval(timer)
})
</script>

<template>
  <div class="report numeric">
    <section class="card toolbar">
      <div class="filters">
        <div class="flex ranges">
          <button
            v-for="[n, text] in periods"
            :key="n"
            :class="{ selected: days === n }"
            @click="applyRange(n)"
          >
            {{ text }}
          </button>
        </div>
        <div class="dates flex" title="北京时间，包含所选日期">
          <input type="date" aria-label="报表开始日期" v-model="span.from" @change="applyRange(-1)" />
          <small>至</small>
          <input type="date" aria-label="报表结束日期" v-model="span.to" @change="applyRange(-1)" />
        </div>
        <SearchBox v-model="list.keyword" placeholder="筛选策略名称或版本" />
        <button @click="resetReport">重置</button>
        <button :disabled="loading" @click="load" title="刷新报表"><RefreshCw />刷新</button>
      </div>
    </section>

    <section class="card" v-if="!error && (family.levels.length || data.some(r => familyIds.has(r.version_id)))">
      <R2Tiers live :levels="family.levels" />
    </section>
    <p v-if="error" class="notice alert">{{ error }}</p>
    <section v-else-if="!data.length" class="card empty">
      <ChartColumnBig />
      <p>{{ loading ? '正在计算策略表现…' : '还没有启用的策略' }}</p>
      <button v-if="!loading" @click="page = 1">前往策略管理</button>
    </section>
    <section class="card empty" v-else-if="!list.all.length">
      没有符合搜索条件的启用策略。<button @click="list.keyword = ''">清空搜索</button>
    </section>
    <template v-else>
      <div class="summary">
        <div class="metric">
          <small>策略命中总次数</small><strong>{{ fmt(totals.total, 0) }}</strong>
          <small>{{ list.all.length }} 个启用版本 · 含待结算</small>
          <small v-if="list.all.some(r => familyIds.has(r.version_id))">BTC5-R2 同期只计一次</small>
        </div>
        <div class="metric">
          <small>可判定次数</small><strong>{{ fmt(totals.n, 0) }}</strong>
          <small>待结算 {{ totals.pending }} · 冲突 {{ totals.conflicts }} · 单列平盘 {{ totals.ties }}</small>
        </div>
        <div class="metric">
          <small><span class="key win" />整体正确率</small
          ><strong class="up">{{ pct(totals.accuracy) }}</strong>
          <small>正确 {{ fmt(totals.wins, 0) }} 次</small>
        </div>
        <div class="metric">
          <small><span class="key loss" />整体错误率</small
          ><strong class="down">{{ pct(totals.errorRate) }}</strong>
          <small>错误 {{ fmt(totals.losses, 0) }} 次</small>
        </div>
        <svg
          class="ring"
          viewBox="0 0 110 110"
          role="img"
          :aria-label="'可判定样本中正确率 ' + pct(totals.accuracy) + '，错误率 ' + pct(totals.errorRate)"
        >
          <circle
            cx="55"
            cy="55"
            r="45"
            fill="none"
            :stroke="totals.n ? 'var(--loss)' : '#e3ebf1'"
            stroke-width="11"
          />
          <circle
            v-if="totals.n"
            cx="55"
            cy="55"
            r="45"
            fill="none"
            stroke="var(--win)"
            stroke-width="11"
            transform="rotate(-90 55 55)"
            pathLength="100"
            :stroke-dasharray="(totals.accuracy || 0) * 100 + ' 100'"
          />
          <text x="55" y="51" text-anchor="middle" fill="#70839a" font-size="12">正确率</text>
          <text x="55" y="70" text-anchor="middle" fill="#1b3c50" font-size="15" font-weight="600">
            {{ pct(totals.accuracy) }}
          </text>
        </svg>
      </div>

      <section class="card">
        <div class="between">
          <h3>策略表现对比 <span class="pill ok">实时信号</span></h3>
          <div class="flex">
            <small>{{ date(updated, true).slice(11) }} 更新</small>
            <select aria-label="报表排序" v-model="sort">
              <option value="total">按命中次数</option>
              <option value="accuracy">按正确率</option>
              <option value="errorRate">按错误率</option>
              <option value="n">按可判定次数</option>
            </select>
          </div>
        </div>
        <p v-if="!totals.total" class="notice">该时段还没有实时命中，图表将随新信号自动更新。</p>
        <div class="compare axis">
          <span>启用策略 / 版本</span>
          <span><span class="key volume" />命中次数</span>
          <div class="between">
            <span><span class="key win" />正确率</span><span><span class="key loss" />错误率</span>
          </div>
        </div>
        <button
          v-for="r in list.rows"
          class="compare barrow"
          :key="r.version_id"
          @click="inspect(r)"
          :title="r.name + ' v' + r.rev + ' · 查看 ' + r.total + ' 次命中的信号明细'"
        >
          <span class="strategy"
            ><b>{{ r.name }}</b
            ><small>v{{ r.rev }}</small
            ><ArrowUpRight
          /></span>
          <span class="count">
            <span class="track"><span class="volume" :style="width(r.total / maxHits)" /></span>
            <b>{{ fmt(r.total, 0) }}</b>
          </span>
          <span class="split" v-if="r.n">
            <b class="up">{{ pct(r.accuracy) }}</b>
            <span class="track"
              ><span class="win" :style="width(r.accuracy)" /><span class="loss" :style="width(r.errorRate)"
            /></span>
            <b class="down">{{ pct(r.errorRate) }}</b>
          </span>
          <small v-else class="none">暂无可判定样本</small>
        </button>
        <Pager :info="list.pager" />
        <small class="foot"
          >每个策略每个窗口最多计一次命中。BTC5-K 平盘单列，其他策略平盘计为错误。待结算和冲突不计入正确率和错误率。策略命中次数与合并后的通知条数分开统计。</small
        >
      </section>

      <section class="card">
        <div class="between">
          <h3>判定明细</h3>
          <small>与图表同步翻页 · 点击次数核对信号</small>
        </div>
        <table>
          <thead>
            <tr>
              <th>策略 / 版本</th>
              <th>命中</th>
              <th>可判定</th>
              <th>正确</th>
              <th>错误</th>
              <th>单列平盘</th>
              <th>待结算</th>
              <th>冲突</th>
              <th>正确率</th>
              <th>错误率</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in list.rows" :key="r.version_id">
              <td>{{ r.name }} v{{ r.rev }}</td>
              <td>
                <button class="link" @click="inspect(r)">{{ r.total }}</button>
              </td>
              <td>{{ r.n }}</td>
              <td
                v-for="[key, filter] in [
                  ['wins', 'win'],
                  ['losses', 'loss'],
                  ['ties', 'tie'],
                  ['pending', 'pending'],
                  ['conflicts', 'conflict'],
                ]"
                :key="key"
              >
                <button class="link" :disabled="!r[key]" @click="inspect(r, filter)">{{ r[key] }}</button>
              </td>
              <td class="up">{{ pct(r.accuracy) }}</td>
              <td class="down">{{ pct(r.errorRate) }}</td>
            </tr>
          </tbody>
        </table>
        <Pager v-if="list.pager.total > list.pager.size" :info="list.pager" />
        <small class="foot"
          >按 BTCUSDT 永续合约 5 分钟 K
          线结算，仅统计当前启用版本的实时记录。通知开关不影响统计。整体比率按全部可判定次数计算。</small
        >
      </section>
    </template>
  </div>
</template>
<style scoped>
.report {
  --win: #109581;
  --loss: #e56272;
  --volume: #547cd5;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 16px;
}
.toolbar {
  padding-block: 14px;
}
.toolbar .filters {
  margin: 0;
}
.ranges {
  gap: 3px;
  background: #f0f4f7;
  padding: 3px;
  border-radius: 8px;
}
.ranges button {
  padding: 4px 10px;
  min-height: 30px;
  color: #557087;
  border-color: transparent;
  background: none;
}
.ranges button.selected,
.ranges button:hover {
  background: white;
  box-shadow: 0 1px 3px #1b384a20;
  color: var(--main);
}
.summary {
  display: grid;
  grid-template-columns: 1fr 1.28fr 1fr 1fr 110px;
  align-items: center;
  background: white;
  padding: 18px 22px;
  border-radius: 11px;
  border: 1px solid var(--line);
}
.metric {
  min-width: 0;
  display: grid;
  gap: 5px;
  padding-inline: clamp(10px, 1.7vw, 32px);
}
.metric:first-child {
  padding-left: 0;
}
.metric + .metric {
  border-left: 1px solid var(--line);
}
.metric strong {
  font-size: clamp(22px, 2vw, 32px);
  font-weight: 650;
  line-height: 1.35;
  letter-spacing: -0.5px;
}
.metric small:first-child {
  font-size: 13px;
  color: #526b81;
}
.ring {
  width: 100px;
  height: 100px;
  justify-self: center;
}
.key {
  display: inline-block;
  width: 9px;
  height: 9px;
  border-radius: 3px;
  margin-right: 7px;
}
.win {
  background: var(--win);
}
.loss {
  background: var(--loss);
}
.volume {
  background: var(--volume);
}
.compare {
  width: 100%;
  display: grid;
  grid-template-columns: minmax(150px, 1fr) minmax(150px, 1.45fr) minmax(290px, 2fr);
  gap: clamp(22px, 3vw, 55px);
  text-align: left;
  align-items: center;
  padding: 12px;
}
.axis {
  background: #f5f8fb;
  font-size: 12px;
  color: #5b738a;
  border-radius: 6px;
}
.barrow {
  border: none;
  border-bottom: 1px solid #edf1f5;
  min-height: 49px;
  border-radius: 0;
}
.barrow:hover,
.barrow:focus-visible {
  background: #f2faf9;
}
.barrow b {
  font-weight: 600;
}
.strategy,
.count,
.split {
  display: flex;
  align-items: center;
  gap: 9px;
  min-width: 0;
}
.strategy b {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.strategy svg {
  color: #91a8b8;
  width: 14px;
}
.strategy small {
  font-size: 11px;
  background: #f2f6f9;
  border-radius: 4px;
  padding: 1px 5px;
}
.count b {
  min-width: 3.3em;
  text-align: right;
}
.split b {
  min-width: 4em;
}
.split b:last-child {
  text-align: right;
}
.track {
  background: #ecf1f7;
  overflow: hidden;
  border-radius: 5px;
  height: 14px;
  display: flex;
  flex: 1;
}
.track > span {
  height: 100%;
}
.track > .volume {
  border-radius: 5px;
}
.none {
  background: #f7f9fb;
  text-align: center;
  color: #74889a;
  padding: 3px;
  border-radius: 6px;
}
.foot {
  margin-top: 14px;
  line-height: 1.8;
}
.link {
  border: 0;
  font-size: 13px;
  color: var(--main);
  padding: 4px 7px;
  background: #f0f8f7;
}
.link:hover:not(:disabled) {
  text-decoration: underline;
}
.link:disabled {
  background: none;
  color: #6c7d8a;
}
td:first-child {
  overflow-wrap: anywhere;
  max-width: 220px;
}
@media (max-width: 1300px) {
  .summary {
    padding: 15px;
    grid-template-columns: 0.95fr 1.35fr 1fr 1fr 92px;
  }
  .metric {
    padding-inline: 13px;
  }
  .ring {
    width: 86px;
    height: 86px;
  }
  .compare {
    gap: 24px;
  }
}
</style>
