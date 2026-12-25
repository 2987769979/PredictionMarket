<script setup lang="ts">
import { computed, onUnmounted, reactive, ref, watch, nextTick } from 'vue'
import { ArrowRight, RefreshCw, ChartNoAxesColumn, ListFilter } from 'lucide-vue-next'
import { api, state, versions, step, date, windowText, diagnosisVersion, compareVersion,
  metrics, r2Groups, label, fmt, dir, type Data } from './data'
import { useList } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'

const choices = computed(() => [...versions.value].sort((a,b) => Number(b.active) - Number(a.active)))
const version = ref(diagnosisVersion.value || choices.value[0]?.id || 0)
diagnosisVersion.value = 0
const selected = computed(() => choices.value.find(v => v.id === version.value))
const onlyActive = ref(!!selected.value?.active)
const days = ref(1), from = ref(''), to = ref('')
const filter = ref(''), blocker = ref(''), target = ref(0)
const busy = ref(false), error = ref(''), data = ref<Data>()
const pager = reactive({ page: 1, size: 10, total: 0 })
const panel = ref<HTMLElement>(), historyPanel = ref<HTMLElement>()
const focus = computed(() => data.value?.focus)
const sides = ['up','down'] as const
const statuses = { hit: '规则命中', recorded: '实盘有信号', near: '只差一项', miss: '未命中', missing: '数据不足', replay: '非启用或未知' }
const sources: Record<string,string> = { log: '发布日志推断', snapshot: '决策快照', hit: '实际信号', unknown: '无启用记录' }
let ticket = 0

/** 取包含最新决策的滚动范围，手动选择的开始、结束窗口均包含在内。 */
function range(n: number) {
  days.value = n
  const last = state.value.decision?.target || Math.floor(state.value.now / step) * step
  const field = (time: number) => date(time, true).slice(0,16).replace(' ','T')
  from.value = field(last + step - n * 86400000)
  to.value = field(last)
}
range(1)

/** 切换版本时清除跨版本条件路径。仅在新决策到来时自动刷新，历史定位不受轮询干扰。 */
function reset() {
  filter.value = ''
  blocker.value = ''
  target.value = 0
  pager.page = 1
  chart.keyword = ''
  chart.first()
}
function period(n: number) {
  range(n)
  reset()
  load()
}
watch(version, () => {
  onlyActive.value = !!selected.value?.active
  reset()
  load()
})
watch(() => state.value.decision?.target, (t, old) => {
  if (days.value && t && t !== old && !target.value && pager.page === 1) {
    range(days.value)
    load()
  }
})
/** 按页查询，使用序号防止迟到的响应覆盖新选择。 */
async function load(keep = false) {
  const id = ++ticket
  if (!keep) data.value = undefined
  busy.value = true
  error.value = ''
  try {
    if (!version.value) throw new Error('请先选择策略版本')
    if (!from.value || !to.value || from.value > to.value) throw new Error('请选有效的起止时间')
    const stamp = (s: string) => Date.parse(s + '+08:00')
    const query = new URLSearchParams({
      version: String(version.value), start: String(stamp(from.value)), end: String(stamp(to.value) + step),
      activeOnly: String(onlyActive.value), page: String(pager.page), size: String(pager.size),
      status: filter.value, blocker: blocker.value,
    })
    if (target.value) query.set('target', String(target.value))
    const result = await api('diagnostics?' + query)
    if (id !== ticket) return
    pager.total = result.matched
    if (result.page !== pager.page) {
      pager.page = result.page
      if (!result.focus && result.matched) { target.value = 0; await load(); return }
    }
    data.value = result
  } catch (e) {
    if (id === ticket) error.value = (e as Error).message
  } finally {
    if (id === ticket) busy.value = false
  }
}
onUnmounted(() => ticket++)
watch(() => [pager.page, pager.size], () => {
  if (!busy.value) { target.value = 0; load(true) }
})
/** 图表下钻仅过滤历史列表，统计分母保持当前区间不变。 */
async function narrow(key = '') {
  blocker.value = key
  if (key) filter.value = 'near'
  target.value = 0
  pager.page = 1
  await load(true)
  await nextTick()
  historyPanel.value?.scrollIntoView({ behavior: 'smooth', block: 'start' })
}
async function inspect(time: number) {
  target.value = time
  await load(true)
  await nextTick()
  panel.value?.scrollIntoView({ behavior: 'smooth', block: 'start' })
}
/** 直接按未舍入的判定显示结果，数值和阈值使用同一单位。 */
function verdict(d: number | null) { return d == null ? '数据不足' : d === 0 ? '未命中' : dir(d) }
function unit(key: string) { return ['atr','cvd','spot','spot15','oi','hour'].includes(key) ? '%' : key === 'trades' ? ' 倍' : '' }
function goal(c: Data) { return (c.op === 'between' ? '[' + c.value + ', ' + c.upper + ']' : c.op + ' ' + c.value) + unit(c.key) }
function title(path: string) {
  if (path === 'regime') return '行情为' + selected.value?.rule.regime
  const field = data.value?.labels[path]
  const group = selected.value?.rule.r2?.anyOf[Number(path.split('.')[1])-1]
  return field ? (path.startsWith('up') ? '涨 · ' : '跌 · ') + (group ? r2Groups[group]+' · ' : '') + (metrics[field.key] ?? field.key) + ' ' + goal(field) : path
}
const chart = useList(() => Object.entries(data.value?.counts || {}).map(([key, n]) =>
  ({ key, ...n as Data } as Data)).sort((a,b) => b.blocked - a.blocked || b.failed - a.failed), c => title(c.key), 10)
const ratio = (n: number, total: number) => ({ width: (100 * n / Math.max(total,1)) + '%' })
load()
</script>

<template>
  <div class="diagnostics numeric">
    <section class="card">
      <div class="between">
        <div class="flex">
          <el-select v-model="version" filterable aria-label="诊断策略版本" style="width: 290px">
            <el-option v-for="v in choices" :key="v.id" :label="label(v) + (v.active ? ' · 已启用' : '')" :value="v.id" />
          </el-select>
          <el-checkbox v-model="onlyActive" @change="reset(); load()">只看启用期间</el-checkbox>
        </div>
        <span v-if="selected?.rule.btc5K" class="pill">BTC5-K · 固定规则</span>
        <button v-else class="primary" :disabled="!version" @click="compareVersion(version)">对比该版本参数 <ArrowRight /></button>
      </div>
      <div class="filters">
        <button v-for="n in [1, 7, 30]" :class="{selected:days===n}" @click="period(n)">{{ n===1 ? '近 24 小时' : '近 '+n+' 天' }}</button>
        <input aria-label="开始窗口" type="datetime-local" v-model="from" step="300" @change="days=0" />
        <small>至</small>
        <input aria-label="结束窗口" type="datetime-local" v-model="to" step="300" @change="days=0" />
        <button :disabled="busy" @click="reset(); load()"><RefreshCw />查询</button>
      </div>
      <small>北京时间，含结束窗口。{{ onlyActive ? '只统计此版本参与决策的窗口。' : '按所选版本回放全部快照，含未启用期间。' }}
        <template v-if="data?.inferred">其中 {{ data.inferred }} 个旧窗口的启用状态由发布日志推断。</template>
      </small>
    </section>
    <p v-if="error" class="notice alert">{{ error }}</p>
    <section class="card empty" v-else-if="!data?.total">{{ busy ? '正在读取决策快照…' : data?.available ? '这段时间内没有启用记录。取消「只看启用期间」可回放全部快照。' : '当前范围内没有决策快照，请更换日期。' }}</section>
    <template v-else>
      <div class="facts card">
        <div><small>诊断窗口</small><b>{{ data.total }}</b></div>
        <div><small>实盘有信号</small><b class="up">{{ data.recorded }}</b></div>
        <div><small>回放命中</small><b>{{ data.hits }}</b></div>
        <div><small>只差一项</small><button @click="filter='near'; narrow()">{{ data.near }} <ListFilter /></button></div>
        <div><small>数据不足</small><b>{{ data.missing }}</b></div>
      </div>
      <section class="card" ref="panel" v-if="focus">
        <div class="between">
          <h3>{{ target || filter || pager.page > 1 ? '窗口明细' : '最近窗口' }} · {{ windowText(focus.row.target) }}
            <span class="pill" :class="focus.row.direction ? 'ok' : 'warn'">{{ verdict(focus.row.direction) }}</span>
          </h3>
          <button v-if="target || filter || pager.page>1" @click="reset(); load()">返回最近窗口</button>
        </div>
        <p class="hint">
          {{ focus.row.active === true ? '已启用' : focus.row.active === false ? '当时未启用 · 仅回放' : '启用状态未知 · 仅回放' }}
          （{{ sources[focus.row.source] }}） · 实际信号 {{ focus.row.recorded ? dir(focus.row.recorded) : '无' }}
          · 窗口通知决策 {{ focus.row.reason }} · 行情 {{ focus.row.regime }}
          <span v-if="selected?.rule.regime !== '全部'" class="pill" :class="focus.result.regimePassed ? 'ok':'bad'">
            要求{{ selected?.rule.regime }} · {{ focus.result.regimePassed ? '满足' : '不满足' }}
          </span>
        </p>
        <div class="sides">
          <article v-for="side in sides" :key="side">
            <div class="between">
              <b>预测{{ side==='up' ? '涨':'跌' }} · 条件{{ focus.result[side].passed == null ? '缺数据' : focus.result[side].passed ? '通过' : '未通过' }}</b>
              <span>满足 {{ focus.result[side].matched }} / {{ focus.result[side].total }}</span>
            </div>
            <div class="track"><i :style="ratio(focus.result[side].matched, focus.result[side].total)"></i></div>
            <div class="line head"><span>指标</span><span>实际值</span><span>要求</span><span>结果</span></div>
            <template v-for="c in focus.result[side].checks" :key="c.path">
              <div class="group-line" v-if="c.isGroup" :style="{paddingLeft: c.depth*9+'px'}">
                <b v-if="selected?.rule.r2 && c.key">{{ r2Groups[c.key] }} · </b>
                {{ c.op==='all' ? '全部满足 AND' : '任一满足 OR' }} · {{ c.passed == null ? '数据不足' : c.passed ? '通过' : '未通过' }}
              </div>
              <div v-else class="line" :class="{almost:c.blocks}">
                <span :style="{paddingLeft: Math.max(0,c.depth-1)*9+'px'}">{{ metrics[c.key] ?? c.key }}</span>
                <b :title="String(c.actual ?? '缺少指标')">{{ c.actual == null ? '—' : fmt(c.actual,4)+unit(c.key) }}</b>
                <span>{{ goal(c) }}</span>
                <span :class="c.passed == null ? '' : c.passed ? 'up':'down'">{{ c.passed == null ? '缺数据' : c.passed ? '满足' : c.blocks ? '差此项' : '未满足' }}</span>
              </div>
            </template>
          </article>
        </div>
        <p class="hint">进度按已满足的指标项计数，行情门槛单独判断。最终判定遵守条件组逻辑，使用原始精度。悬停数值可看更多小数位。</p>
      </section>

      <section class="card">
        <div class="between wrap">
          <h3><ChartNoAxesColumn />条件拦截统计</h3>
          <SearchBox v-model="chart.keyword" placeholder="查询指标或方向" />
        </div>
        <div class="bar-row head"><span>方向与条件</span><span>未满足次数 / 诊断窗口</span><span>未满足</span><span>缺数据</span><span>单项阻断</span></div>
        <div class="bar-row" v-for="c in chart.rows" :key="c.key">
          <span>{{ title(c.key) }}</span>
          <div class="track"><i :style="ratio(c.failed,data.total)"></i><em :style="ratio(c.blocked,data.total)"></em></div>
          <b>{{ c.failed }}</b><span>{{ c.missing }}</span>
          <button :disabled="!c.blocked" @click="narrow(c.key)">{{ c.blocked }} <ArrowRight v-if="c.blocked" /></button>
        </div>
        <Pager v-if="chart.pager.total > 10 || chart.pager.page>1 || chart.pager.size!==10" :info="chart.pager" compact />
        <p class="hint">浅色表示未满足，深色表示只需让这一项通过即可产生信号。各项可能重叠，点击单项阻断次数查看相应窗口。</p>
      </section>

      <section class="card" ref="historyPanel">
        <div class="between wrap">
          <h3>历史窗口</h3>
          <div class="flex">
            <button v-if="blocker" class="selected" @click="filter=''; narrow()">{{ title(blocker) }} ×</button>
            <select v-model="filter" aria-label="诊断状态" @change="narrow()">
              <option value="">全部窗口</option>
              <option v-for="(text,key) in statuses" :value="key" :disabled="key==='replay' && onlyActive">{{ text }}</option>
            </select>
          </div>
        </div>
        <table>
          <thead><tr><th>预测窗口</th><th>行情</th><th>涨 / 跌满足项数</th><th>规则判定</th><th>实际信号</th><th>单项阻断</th><th>详情</th></tr></thead>
          <tbody>
            <tr v-for="w in data.rows" :key="w.target" :class="{current:focus?.row.target===w.target}">
              <td>{{ windowText(w.target) }}</td><td>{{ w.regime }}</td>
              <td>{{ w.up }} / {{ w.down }}</td>
              <td>{{ verdict(w.direction) }}</td>
              <td>{{ w.recorded ? dir(w.recorded) : w.active ? '无' : w.active===false ? '未启用' : '未知' }}</td>
              <td>{{ w.blockers.map(title).join('、') || '—' }}</td>
              <td><button @click="inspect(w.target)">逐项查看</button></td>
            </tr>
          </tbody>
        </table>
        <p v-if="!data.rows.length" class="empty">没有符合筛选的窗口</p>
        <Pager :info="pager" />
      </section>
    </template>
  </div>
</template>
<style scoped>
.diagnostics { display: grid; gap:16px; min-width:0; }
.facts { display:grid; grid-template-columns:repeat(5,1fr); }
.facts div { padding: 0 16px; border-left:1px solid var(--line); }
.facts div:first-child { border:0; padding-left:0; }
.facts b,.facts button { display:flex; gap:8px; color:var(--main); font-size:23px; font-weight:650; padding:0; border:none; margin-top:4px; }
.sides { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:16px; }
article { padding:15px; border:1px solid var(--line); border-radius:10px; font-size:13px; }
article .between span,.head,.group-line { color:#63798b; font-size:12px; }
.track { height:10px; background:#edf2f6; border-radius:5px; position:relative; overflow:hidden; }
.track i,.track em { position:absolute; inset:0 auto 0 0; background:#b2dcd8; border-radius:4px; }
.track em,article .track i { background:var(--main); }
article .track { margin:10px 0; height:6px; }
.line,.bar-row { display:grid; grid-template-columns:1.35fr 1fr 1fr 54px; align-items:center; padding:8px 4px; gap:7px; border-bottom:1px solid #edf2f5; overflow-wrap:anywhere; }
.group-line { padding:6px; background:#f6f9fb; }
.line span:last-child { text-align:right; }
.almost { background:#fff7ec; }
.bar-row { grid-template-columns: minmax(230px,1fr) 2fr 64px 64px 90px; font-size:13px; gap:14px; text-align:right; }
.bar-row span:first-child,.bar-row span:nth-child(2) { text-align:left; }
.bar-row button { color:var(--main); padding:3px; }
.bar-row button:disabled { border-color:transparent; }
.current { background:#eef9f7; }
section { scroll-margin:18px; }
td:nth-child(6) { max-width:230px; overflow-wrap:anywhere; }
</style>
