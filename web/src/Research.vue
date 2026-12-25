<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { Download, Play, Plus, History } from 'lucide-vue-next'
import RemoteList from './RemoteList.vue'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'
import ComparisonEditor from './ComparisonEditor.vue'
import ComparisonResults from './ComparisonResults.vue'
import R2Tiers from './R2Tiers.vue'
import { params } from './parameters'
import { useList } from './lists'
import { ElMessage } from 'element-plus'
import {
  state,
  versions,
  page,
  selectedRun,
  comparisonVersion,
  api,
  step,
  date,
  label,
  regimes,
  metrics,
  pct,
  fmt,
  refresh,
  download,
  draft,
  type Data,
} from './data'
const end = ref(Number(state.value.range.last) + step),
  start = ref(Math.max(end.value - 86400000 * 30, Number(state.value.range.first) + step * 20))
const ids = ref<number[]>(
  selectedRun.value
    ? [selectedRun.value]
    : versions.value.filter((v, i, a) => a.findIndex((x) => x.sid === v.sid) === i).map((x) => x.id),
)
const mode = ref<'regular' | 'search' | 'compare'>(comparisonVersion.value ? 'compare' : 'regular')
const search = computed(() => mode.value === 'search')
const compare = computed(() => mode.value === 'compare')
const adjustable = computed(() => versions.value.filter(v => !v.rule.btc5K))
const kVersions = computed(() => versions.value.filter(v => v.rule.btc5K).map(v => v.id))
const baseId = ref(comparisonVersion.value || adjustable.value.find(v => v.id === selectedRun.value)?.id ||
  adjustable.value.find(v => v.active)?.id || adjustable.value[0]?.id)
const base = computed(() => versions.value.find(v => v.id === baseId.value))
const editor = ref<InstanceType<typeof ComparisonEditor>>()
const submitting = ref(false),
  axes = ref<Data[]>([]),
  chooser = ref(false),
  run = ref<Data>(),
  rid = ref(0),
  results = ref<Data[]>([])
const group = ref('全部'),
  minimum = ref(0),
  stake = ref(10),
  cost = ref(0.51),
  sort = ref('accuracy')
const statuses: Record<string, string> = {
  queued: '排队中',
  running: '运行中',
  done: '已完成',
  failed: '失败',
}
/** 历史记录按不可变版本号还原任务中的策略清单。 */
function names(row: Data) {
  const ids: number[] = JSON.parse(row.request_json).ids
  return ids
    .map((id) => {
      const v = versions.value.find((v) => v.id === id)
      return v ? label(v) : '#' + id
    })
    .join('、')
}
const request = computed(() => (run.value ? JSON.parse(run.value.request_json) : null))
/** 按请求识别任务类型，旧任务不会被当作参数对比。 */
function kind(req: Data) {
  return req.candidates?.length ? '参数对比' : req.axes.length ? '参数搜索' : '策略回测'
}
const fields = computed(() => {
  const v = versions.value.find((v) => v.id === ids.value[0])
  return v ? params(v.rule) : []
})
const combos = computed(() =>
  axes.value.reduce(
    (a, x) => a * (x.step > 0 && x.max >= x.min ? 1 + Math.floor((x.max - x.min) / x.step + 1e-8) : 0),
    1,
  ),
)
/** 读取给定候选的参数组合摘要。 */
function summary(r: Data) {
  return request.value?.axes
    .map((a: Data) => {
      const n = params(r.rule)[a.index]!
      return n.side + metrics[n.key] + n.op + n.value
    })
    .join('，')
}
/** 固定成本情景仅用于历史研究，无下单和账户行为。 */
function profit(s: Data) {
  return cost.value > 0 && cost.value < 1 && stake.value >= 0
    ? fmt((s.wins / cost.value - s.n) * stake.value)
    : '—'
}
// 搜索时筛选和排序仅依赖前半段，不用后半段的数据打破并列。
const ranking = computed(() =>
  results.value
    .map((r) => ({ ...r, s: r.groups[group.value] }) as Data)
    .filter((r) => (sort.value === 'train' ? r.s.trainN : r.s.n) >= minimum.value)
    .sort((a, b) => {
      const score = (s: Data) =>
        sort.value === 'train' ? (s.trainN ? s.trainWins / s.trainN : -1) : (s.accuracy ?? -1)
      return score(b.s) - score(a.s) || (sort.value === 'train' ? b.s.trainN - a.s.trainN : b.s.n - a.s.n)
    }),
)
const list = useList(
  () => ranking.value,
  (r) => label(r) + ' ' + (summary(r) ?? ''),
  20,
)
watch([minimum, group, sort], list.first)
watch(ids, () => (axes.value = []))
/** 添加新的阈值范围。 */
function addAxis() {
  const index = fields.value.findIndex((_, i) => !axes.value.some((a) => a.index === i))
  if (index < 0) return
  const value = fields.value[index]!.value
  axes.value.push({ index, min: value, max: value, step: 0.1 })
}
/** 提交任务，搜索结果与独立的原始版本回测分开。 */
async function submit() {
  if (submitting.value) return
  if (search.value && (!axes.value.length || ids.value.length !== 1))
    return ElMessage.warning('参数搜索请选择一个版本，至少设置一个参数')
  if (compare.value && (!base.value || !editor.value)) return ElMessage.warning('请先选择基准版本')
  submitting.value = true
  try {
    const { id } = await api('runs', {
      start: start.value,
      end: end.value,
      ids: compare.value ? [baseId.value] : ids.value,
      axes: search.value ? axes.value : [],
      candidates: compare.value ? editor.value!.candidates() : undefined,
    })
    await choose(id)
  } finally { submitting.value = false }
}
/** 切换到历史任务，搜索默认以前半段排名。 */
async function read() {
  resetRanking()
  results.value = []
  if (run.value?.status === 'done') {
    const id = rid.value
    const rows = await api('runs/' + id)
    if (id === rid.value) results.value = rows
    await refresh()
  }
}
/** 恢复当前任务默认的排名规则和筛选项。 */
function resetRanking() {
  list.first()
  list.keyword = ''
  group.value = '全部'
  minimum.value = 0
  sort.value = request.value?.axes?.length ? 'train' : 'accuracy'
}
/** 从历史任务切换到相应模式，候选详情在结果区只读展示。 */
function openHistory(row: Data) {
  const req = JSON.parse(row.request_json)
  mode.value = req.candidates?.length ? 'compare' : req.axes.length ? 'search' : 'regular'
  if (compare.value) baseId.value = req.ids[0]
  return choose(row.id)
}
/** 切换模式后只展示同类任务。参数对比还要求基准版本一致。 */
function switchMode(next: typeof mode.value) {
  if (mode.value === next) return
  if (next === 'search') ids.value = ids.value.filter(id => !kVersions.value.includes(id))
  mode.value = next
  return choose(0)
}
watch(comparisonVersion, id => {
  if (!id) return
  comparisonVersion.value = 0
  mode.value = 'compare'
  baseId.value = id
  return choose(0)
})
/** 选择任务后单独刷新其进度，历史列表翻页不会影响当前任务。 */
async function choose(id: number) {
  chooser.value = false
  rid.value = id
  run.value = undefined
  results.value = []
  if (await load()) await read()
}
let loadTicket = 0
/** 初次打开时取对应类型的最新任务，运行中只跟踪当前编号，忽略过期响应。 */
async function load() {
  const id = rid.value
  const ticket = ++loadTicket
  const filter = compare.value ? 'compare&version=' + baseId.value : search.value ? 'search' : 'backtest'
  const { rows } = await api('runs?size=1' + (id ? '&id=' + id : '&kind=' + filter))
  if (ticket !== loadTicket || rid.value !== id) return false
  run.value = rows[0]
  if (run.value) rid.value = run.value.id
  return true
}
let timer = 0,
  polling = false
onMounted(async () => {
  selectedRun.value = 0
  comparisonVersion.value = 0
  timer = window.setInterval(async () => {
    if (polling || !['running', 'queued'].includes(run.value?.status)) return
    polling = true
    const id = rid.value
    try {
      if (await load() && id === rid.value && run.value?.status === 'done') await read()
    } finally {
      polling = false
    }
  }, 1800)
  if (await load()) await read()
})
onUnmounted(() => clearInterval(timer))
/** 选择一段已收盘历史区间。 */
function range(hours: number) {
  end.value = Number(state.value.range.last) + step
  start.value = end.value - hours * 3600000
}
/** 由本地日期输入框转换到北京时间，并对齐窗口。 */
function inputTime(e: Event) {
  const ms = Date.parse((e.target as HTMLInputElement).value + '+08:00')
  return Math.floor(ms / step) * step
}
/** 导出当前筛选的完整排行榜，名称防止 CSV 公式注入。 */
function exportCsv() {
  const rows = list.all.map((r) => [
    group.value,
    r.rule.name,
    'v' + r.rev,
    summary(r),
    r.s.n,
    r.s.wins,
    r.s.ties,
    pct(r.s.accuracy),
    r.s.trainN,
    r.s.trainWins,
    r.s.testN,
    r.s.testWins,
    r.rule.btc5K ? '—' : profit(r.s),
  ])
  const quote = (v: unknown) =>
    '"' +
    String(v ?? '')
      .replace(/^[=+@-]/, "'$&")
      .replaceAll('"', '""') +
    '"'
  download(
    '历史回测-' + rid.value + '.csv',
    [
      '行情,策略,版本,搜索参数,样本,正确,单列平盘,准确率,前段样本,前段正确,后段样本,后段正确,成本情景U',
      ...rows.map((row) => row.map(quote).join(',')),
    ].join('\r\n'),
  )
}
/** 将候选复制成独立草稿，必须重新回测再启用。 */
async function copy(r: Data) {
  await draft(0, { ...r.rule, name: r.rule.name.slice(0, 55) + ' · 候选' })
  page.value = 1
}
</script>
<template>
  <section class="card">
    <div class="between">
      <div class="flex">
        <button :class="{ primary: mode==='regular' }" @click="switchMode('regular')">策略回测</button>
        <button :class="{ primary: search }" @click="switchMode('search')">参数搜索</button>
        <button :class="{ primary: compare }" @click="switchMode('compare')">参数对比</button>
      </div>
      <div class="flex">
        <button v-for="h in [8, 24, 168, 720]" @click="range(h)">
          {{ h < 24 ? '近 8 小时' : '近 ' + h / 24 + ' 天' }}
        </button>
      </div>
    </div>
    <div class="flex wrap">
      <label
        >开始时间 · 北京时间<input
          type="datetime-local"
          :value="date(start, true).slice(0, 16).replace(' ', 'T')"
          @change="start = inputTime($event)"
      /></label>
      <label
        >结束时间 · 不包含<input
          type="datetime-local"
          :value="date(end, true).slice(0, 16).replace(' ', 'T')"
          @change="end = inputTime($event)"
      /></label>
      <div class="grow" v-if="compare">
        <small>基准策略版本</small>
        <el-select filterable v-model="baseId" aria-label="基准策略版本" @change="choose(0)">
          <el-option v-for="v in adjustable" :key="v.id" :value="v.id" :label="label(v)" />
        </el-select>
      </div>
      <div class="grow" v-else>
        <small>策略版本{{ search ? '（请选择一项）' : '' }}</small
        ><el-select
          v-model="ids"
          multiple
          filterable
          collapse-tags
          :max-collapse-tags="2"
          clearable
          placeholder="选择策略"
          ><el-option v-for="v in search ? adjustable : versions" :key="v.id" :value="v.id" :label="label(v)"
        /></el-select>
      </div>
      <button v-if="mode === 'regular' && kVersions.length" @click="ids = [...kVersions]">只选 BTC5-K 六项</button>
      <button v-if="!compare" class="primary" @click="submit" :disabled="submitting"><Play />开始{{ search ? '搜索' : '回测' }}</button>
    </div>
    <template v-if="compare && base">
      <ComparisonEditor ref="editor" :version="base" />
      <button class="primary" style="margin-top:16px" @click="submit" :disabled="submitting"><Play />开始参数对比</button>
    </template>
    <div v-if="search" class="tree">
      <div v-for="(a, i) in axes" :key="i" class="flex condition">
        <select v-model="a.index">
          <option v-for="(f, j) in fields" :value="j">
            {{ j + 1 }} · {{ f.side }} {{ metrics[f.key] }} {{ f.op }} {{ f.value }}
          </option></select
        >最小<input type="number" step="any" v-model.number="a.min" />最大<input
          type="number"
          step="any"
          v-model.number="a.max"
        />步长<input type="number" step="any" v-model.number="a.step" /><button @click="axes.splice(i, 1)">
          删除
        </button>
      </div>
      <div class="flex">
        <button @click="addAxis" :disabled="ids.length !== 1 || axes.length >= 6"><Plus />增加参数</button
        ><small>预计 {{ combos }} 个组合 · 最多 3,000 组，默认按前半段筛选</small>
      </div>
    </div>
  </section>
  <section class="card">
    <div class="between">
      <h3>{{ compare ? '参数对比结果' : '历史排名' }}</h3>
      <div class="flex">
        <small v-if="run"
          >#{{ run.id }} · {{ date(run.created, true) }} ·
          {{ kind(request) }}</small
        >
        <button @click="chooser = true"><History />查询历史任务</button>
        <button v-if="!compare" @click="exportCsv" :disabled="!list.all.length"><Download />导出 CSV</button>
      </div>
    </div>
    <div v-if="request && run" class="hint" :title="run.data_hash">
      目标窗口 {{ date(request.start, true) }} — {{ date(request.end, true) }} · 计算版本 1 · 数据
      {{ run.data_hash?.slice(0, 12) || '待处理' }}
    </div>
    <p v-if="run?.status === 'failed'" class="down">{{ run.error_msg }}</p>
    <el-progress v-else-if="run && run.status !== 'done'" :percentage="run.progress" />
    <p v-if="compare && !run" class="empty">该版本暂无参数对比任务。点击「开始参数对比」后，可在这里查看原版与各方案的结果。</p>
    <ComparisonResults v-else-if="request?.candidates" :key="rid" :results="results" :request="request" :id="rid" />
    <template v-else>
    <R2Tiers v-if="results[0]?.routes" :levels="results[0].routes" />
    <div class="between wrap">
      <div class="flex">
        <button v-for="r in regimes" @click="group = r" :class="{ selected: group === r }">{{ r }}</button>
      </div>
      <div class="flex tiny">
        <select v-model="sort">
          <option value="accuracy">全段排名</option>
          <option value="train">前半段排名</option></select
        >最少样本<input type="number" min="0" v-model.number="minimum" />成本 U<input
          type="number"
          step="0.01"
          min="0.01"
          max=".99"
          v-model.number="cost"
        />投入 U<input type="number" min="0" v-model.number="stake" />
      </div>
    </div>
    <div class="filters">
      <SearchBox v-model="list.keyword" placeholder="查询策略、版本或参数" />
      <button @click="resetRanking">重置筛选</button>
    </div>
    <table>
      <thead>
        <tr>
          <th>策略 / 参数</th>
          <th>正确 / 样本</th>
          <th>准确率</th>
          <th>前半段</th>
          <th>后半段</th>
          <th>覆盖率</th>
          <th>最长连对 / 错</th>
          <th>成本情景 U</th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="(r, i) in list.rows" :key="i">
          <td>
            <b>{{ label(r) }}</b
            ><small>{{ summary(r) }}</small
            ><button v-if="request?.axes.length" @click="copy(r)">存为草稿</button>
          </td>
          <td>
            {{ r.s.wins }} / {{ r.s.n
            }}<small>错误 {{ r.s.n - r.s.wins }} · 冲突 {{ r.s.conflicts }} · 缺失 {{ r.s.missing }}</small>
            <small v-if="r.rule.btc5K">平盘 {{ r.s.ties }} · 日均 {{ fmt(r.s.n * 86400000 / (request.end - request.start)) }}</small>
          </td>
          <td class="up">
            <b>{{ r.rule.btc5K && !r.s.n ? '无样本' : pct(r.s.accuracy) }}</b
            ><small v-if="r.s.wilson"
              >95% 区间<br />{{ pct(r.s.wilson[0]) }} – {{ pct(r.s.wilson[1]) }}</small
            >
          </td>
          <td>
            {{ r.s.trainN ? pct(r.s.trainWins / r.s.trainN) : '—'
            }}<small>{{ r.s.trainWins }} / {{ r.s.trainN }}</small>
          </td>
          <td>
            {{ r.s.testN ? pct(r.s.testWins / r.s.testN) : '—'
            }}<small>{{ r.s.testWins }} / {{ r.s.testN }}</small>
          </td>
          <td>{{ pct(r.s.coverage) }}</td>
          <td>{{ r.s.maxWin }} / {{ r.s.maxLoss }}</td>
          <td>{{ r.rule.btc5K ? '—' : profit(r.s) }}</td>
        </tr>
      </tbody>
    </table>
    <p v-if="!list.rows.length" class="empty">暂无符合条件的排名</p>
    <Pager :info="list.pager" />
    <p class="hint">
      仅按已收盘永续 K
      线方向统计。BTC5-K 单列平盘，日均按可判定次数折算，其他策略平盘计为错误。双向冲突不计入准确率。成本情景假设正确时每份结算 1
      U，未使用实际成交报价。
    </p>
    </template>
  </section>
  <el-dialog v-model="chooser" title="查询历史任务" width="min(1080px,92vw)" top="6vh" destroy-on-close>
    <RemoteList v-if="chooser" source="runs" :interval="5000" v-slot="{ rows }">
      <div style="max-height: 54vh; overflow: auto">
        <table>
          <thead>
            <tr>
              <th>编号</th>
              <th>创建时间 · 北京</th>
              <th>类型</th>
              <th>策略版本</th>
              <th>状态</th>
              <th>操作</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in rows" :key="r.id">
              <td>#{{ r.id }}</td>
              <td class="nowrap">{{ date(r.created, true) }}</td>
              <td class="nowrap">{{ kind(JSON.parse(r.request_json)) }}</td>
              <td style="max-width: 360px; overflow-wrap: anywhere">{{ names(r) }}</td>
              <td class="nowrap">{{ statuses[r.status] }}</td>
              <td>
                <button @click="openHistory(r)">{{ rid === r.id ? '当前任务' : '查看任务' }}</button>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </RemoteList>
  </el-dialog>
</template>
