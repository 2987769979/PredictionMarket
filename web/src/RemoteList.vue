<script setup lang="ts">
import { onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import { Search, RotateCcw } from 'lucide-vue-next'
import { api, versions, label, orderStates, type Data } from './data'
import { dateParams, signalFilter, type PageInfo } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'

/** 日期、筛选、轮询和翻页共用一个查询状态，不干扰页面中的编辑表单。 */
const props = defineProps<{ source: 'signals' | 'messages' | 'logs' | 'runs' | 'orders' | 'monitor-history'; interval?: number; target?: number }>()
const hint = {
  signals: '策略名称或通知决策',
  messages: '标题、正文或投递结果',
  logs: '分类或事件内容',
  runs: '任务编号或策略名称',
  orders: '订单号、策略、方向或结果',
  'monitor-history': '策略、场次或监控事件',
}
const kinds: Record<string, Record<string, string>> = {
  orders: { manual: '手动', auto: '自动', paper: '模拟', live: '实盘' },
  'monitor-history': {
    first_quote: '首次询价', watching: '进入监控', retry_scheduled: '等待重试', retry_waiting: '继续监控',
    retry_success: '补单成功', monitor_cutoff: '监控截止', binance_failed: '币安失败', retry_skipped: '重试跳过'
  },
  messages: { signal: '预测', settle: '结算', health: '运行告警', test: '测试' },
  runs: { backtest: '策略回测', search: '参数搜索', compare: '参数对比' },
}
const states: Record<string, Record<string, string>> = {
  orders: orderStates,
  signals: { win: '正确', loss: '错误', tie: '平盘（BTC5-K）', conflict: '冲突', pending: '待结算' },
  messages: {
    queued: '排队中',
    leased: '投递中',
    submitted: '已提交 / 显示 / 受理',
    retrying: '微信 · 等待重试',
    unknown: '微信 · 受理状态未知',
    delivered: '微信 · 平台投递成功',
    rejected: '微信 · 平台投递失败',
    partial: '部分成功',
    failed: '失败',
    expired: '已过期',
    skipped: '已跳过',
  },
  runs: { done: '已完成', running: '运行中', queued: '排队中', failed: '失败' },
}
const categories = ref<string[]>([])
const blank = { q: '', from: '', to: '', kind: '', status: '', version: 0 }
const filter = reactive({ ...blank, ...(props.source === 'signals' ? signalFilter.value : undefined) })
const pager = reactive<PageInfo>({ size: 10, page: 1, total: 0 })
const rows = ref<Data[]>([])
// 表格展示已返回数据对应的筛选条件，输入新关键词期间沿用原快照。
const applied = ref({ ...filter })
const busy = ref(false),
  error = ref('')
let generation = 0,
  delay = 0,
  timer = 0
/** 忽略已经过期的查询响应，后台自动刷新不清空正在查看的结果。 */
async function reload() {
  clearTimeout(delay)
  delay = 0
  const ticket = ++generation
  busy.value = true
  try {
    if (filter.from && filter.to && filter.from > filter.to) throw new Error('开始日期不能晚于结束日期')
    const selected = { ...filter }
    const params = dateParams(selected)
    params.set('page', String(pager.page))
    params.set('size', String(pager.size))
    if (props.target) params.set('target', String(props.target))
    for (const key of ['q', 'status', 'kind', 'version'] as const) {
      if (filter[key]) params.set(key, String(filter[key]).trim())
    }
    const result = await api(props.source + '?' + params)
    if (ticket !== generation) return
    applied.value = selected
    rows.value = result.rows
    pager.total = result.total
    pager.page = result.page
    error.value = ''
  } catch (e) {
    if (ticket === generation) error.value = (e as Error).message
  } finally {
    if (ticket === generation) busy.value = false
  }
}
/** 刷新或测试通知后查看第一页。 */
function search() {
  pager.page = 1
  reload()
}
/** 清除时间、分类和版本，不改变用户选定的每页条数。 */
function reset() {
  Object.assign(filter, blank)
  search()
}
/** 新输入使在途请求失效，连续输入只触发最后一次检索。 */
function schedule(ms: number) {
  generation++
  clearTimeout(delay)
  delay = window.setTimeout(reload, ms)
}
watch(
  filter,
  () => {
    pager.page = 1
    schedule(280)
  },
  { flush: 'sync' },
)
watch(
  () => [pager.page, pager.size],
  () => schedule(0),
  { flush: 'sync' },
)
watch(
  () => props.target,
  () => { pager.page = 1; schedule(0) },
  { flush: 'sync' },
)
onMounted(() => {
  if (props.source === 'signals') signalFilter.value = undefined
  if (props.source === 'logs')
    api('log-categories')
      .then((v) => (categories.value = v))
      .catch((e) => (error.value = e.message))
  reload()
  if (props.interval)
    timer = window.setInterval(() => {
      if (!busy.value && !delay) reload()
    }, props.interval)
})
onUnmounted(() => {
  generation++
  clearTimeout(delay)
  clearInterval(timer)
})
defineExpose({ reload, search })
</script>
<template>
  <form class="filters" @submit.prevent="search">
    <SearchBox :placeholder="hint[source]" v-model="filter.q" />
    <el-select
      v-if="source === 'signals' || source === 'orders' || source === 'monitor-history'"
      style="width: 190px"
      filterable
      aria-label="策略版本"
      v-model="filter.version"
    >
      <el-option :value="0" :label="source === 'orders' ? '全部订单' : '所有策略版本'" />
      <el-option v-for="v in versions" :key="v.id" :value="v.id" :label="label(v)" />
    </el-select>
    <select v-if="kinds[source] || source === 'logs'" aria-label="筛选类型" v-model="filter.kind">
      <option value="">全部类型</option>
      <option v-for="(v, k) in kinds[source]" :key="k" :value="k">{{ v }}</option>
      <option v-for="v in categories" :key="v" :value="v">{{ v }}</option>
    </select>
    <select v-if="states[source]" aria-label="筛选结果" v-model="filter.status">
      <option value="">{{ source === 'signals' ? '全部结果' : '全部状态' }}</option>
      <option v-for="(v, k) in states[source]" :key="k" :value="k">{{ v }}</option>
    </select>
    <div class="dates flex" title="北京时间，包含起止当天">
      <input type="date" aria-label="开始日期" v-model="filter.from" /><small>至</small>
      <input type="date" aria-label="结束日期" v-model="filter.to" />
    </div>
    <button type="submit" class="primary"><Search />查询</button>
    <button type="button" @click="reset"><RotateCcw />重置</button>
  </form>
  <p v-if="error" class="notice alert">{{ error }}</p>
  <div v-else :aria-busy="busy">
    <slot :rows="rows" :filter="applied" />
    <p v-if="!rows.length" class="empty">{{ busy ? '正在查询…' : '没有符合条件的记录' }}</p>
    <Pager :info="pager" />
  </div>
</template>
