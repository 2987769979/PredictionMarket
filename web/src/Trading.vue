<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowUpRight, ArrowDownRight, Clock3, Play, Square, Wallet, Settings2, RefreshCw, ChartPie } from 'lucide-vue-next'
import { api, date, fmt, orderStates, page, setAutoOrder, state, step, windowText, type Data } from './data'
import RemoteList from './RemoteList.vue'
import { account, type FundOrder } from './funds'

const desk = ref<Data>(), round = ref<Data>(), pending = ref<Data>()
const history = ref<InstanceType<typeof RemoteList>>()
const busy = ref(false), error = ref(''), roundError = ref(''), loadingRound = ref(false)
const now = ref(Date.now()), amount = ref<number>(2), direction = ref(1)
const walletOpen = ref(false), keys = ref({ key: '', secret: '', address: '' })
const planOpen = ref(false), plan = ref<Data>({})
const mode = computed(() => desk.value?.live ? '实盘' : '模拟')
const count = computed(() => desk.value?.strategies.length ?? 0)
const maxPerRound = computed(() => count.value * (desk.value?.plan.amount ?? 0))
const conditions = computed(() => {
  const p = desk.value?.plan
  if (!p) return ''
  const first = p.limitAutoProfit ? '首次 ≥ ' + p.minProfitPct + '%' : '首次不限盈利率'
  return first + (p.monitorEnabled
    ? ' · 补单 ≥ ' + p.monitorProfitPct + '% · 每 ' + p.pollSeconds + ' 秒检查，收盘前 ' + p.stopBeforeSeconds + ' 秒截止'
    : ' · 补单已关闭') +
    (p.retryFailedEnabled ? ' · FAILED 零成交重试，等待 ' + p.retryDelaySeconds + ' 秒' : ' · FAILED 重试已关闭')
})
const statusNames: Record<string, string> = { ready: '等待询价', watching: '等待补单', skipped: '已跳过' }
function slotLabel(row: Data) {
  if (row.state !== 'placed') return statusNames[row.state]
  return (row.followup ? '补单' : '首次') + (desk.value?.live ? '已提交' : '模拟成交')
}
function profitText(n: number | null) {
  return n == null ? '—' : fmt(n, 2) + '%'
}
function orderProfit(order: Data) {
  return account(order as FundOrder)?.net?.toNumber()
}
function retryLabel(order: Data) {
  if (order.is_followup) return ''
  if (order.retry_count > 0) return '已产生 ' + order.retry_count + ' 次补单尝试，最新 #' + order.retry_order_id
  if (order.retry_state === 'scheduled') return '等待自动重试'
  if (order.retry_state === 'submitting') return '正在自动重试'
  if (order.retry_state === 'submitted') return '补单已提交'
  if (order.retry_state === 'failed') return '补单已失败'
  if (order.retry_state === 'unknown') return '补单待核对'
  if (order.retry_state === 'skipped') return '未补单'
  return order.status === 'unfilled' ? '未产生补单' : ''
}
const monitorEventNames: Record<string, string> = {
  first_quote: '首次询价', watching: '进入监控', retry_scheduled: '等待重试', retry_waiting: '继续监控',
  retry_success: '补单成功', monitor_cutoff: '监控截止', binance_failed: '币安失败', retry_skipped: '重试跳过'
}
const seconds = computed(() => Math.max(0, Math.ceil(((desk.value?.target ?? 0) + step - now.value) / 1000)))
const remaining = computed(() => Math.max(0, Math.floor(((pending.value?.quote?.expires ?? 0) - now.value) / 1000)))
const prices = computed(() => {
  const r = round.value
  return r && r.target === desk.value?.target && seconds.value > 0 && now.value - r.at < 12000 ? r : undefined
})
const locked = computed(() => !desk.value || !!error.value || desk.value.taken || seconds.value <= 10 ||
  !desk.value.wallet || (desk.value.live && (desk.value.blocked || !prices.value)))
const reference = computed(() => {
  if (!prices.value || !pending.value || pending.value.topic !== prices.value.topic) return null
  return pending.value.direction === 1 ? prices.value.up : prices.value.down
})
let offset = 0, timer = 0, generation = 0, nextRound = 0, reading = false
/** 查询展示用的官方参考价，丢弃跨场次、切换模式前的响应。 */
async function refreshRound() {
  const d = desk.value
  if (!d?.wallet || loadingRound.value) return
  loadingRound.value = true
  nextRound = Date.now() + 4000
  try {
    const r = await api('market/round?revision=' + d.revision)
    if (desk.value?.revision === d.revision && r.target === desk.value?.target) {
      round.value = r
      roundError.value = ''
    }
  } catch (e) {
    if (desk.value?.revision === d.revision) {
      round.value = undefined
      roundError.value = (e as Error).message
    }
  } finally { loadingRound.value = false }
}
/** 以服务端已保存的名单为准，其他页面修改后同步刷新。 */
async function load(force = false) {
  if (reading && !force) return
  const n = ++generation
  reading = true
  try {
    const d = await api('market')
    if (n !== generation) return
    const reset = d.revision !== desk.value?.revision
    if (reset || d.target !== desk.value?.target) {
      round.value = undefined
      roundError.value = ''
      nextRound = 0
      pending.value = undefined
    }
    if (reset) {
      amount.value = d.plan.amount
      planOpen.value = false
      walletOpen.value = false
    }
    desk.value = d
    state.value.trading = { live: d.live, auto: d.auto, revision: d.revision, amount: d.plan.amount, versions: d.plan.versions ?? [] }
    offset = d.now - Date.now()
    now.value = d.now
    error.value = ''
    if (Date.now() >= nextRound) refreshRound()
  } catch (e) {
    if (n === generation) error.value = (e as Error).message
  } finally { if (n === generation) reading = false }
}
onMounted(() => {
  load()
  let since = 0
  timer = window.setInterval(() => {
    now.value = Date.now() + offset
    if (++since % (desk.value?.auto ? Math.min(4, desk.value.plan.pollSeconds) : 4) === 0 || seconds.value === 0) load()
  }, 1000)
})
onUnmounted(() => { generation++; clearInterval(timer) })

async function remove(v: Data) {
  if (busy.value) return
  const d = desk.value!
  busy.value = true
  try {
    const badge = await setAutoOrder(v.id, false, d.revision)
    ElMessage.success(d.auto && !badge.auto ? '名单已空，自动下单已停止' : '已移除，可在策略管理重新开启')
  } catch (e) {
    ElMessage.error((e as Error).message)
  } finally {
    await load(true)
    busy.value = false
  }
}

/** 防止双击提交。连接中断后只刷新记录，不自动重发。 */
async function execute(path: string, payload: Data, success?: string) {
  if (busy.value) return
  busy.value = true
  try {
    const result = await api('market/' + path, payload)
    if (path === 'preview') pending.value = result
    else if (result?.status === 'unknown') ElMessage.error(result.detail)
    else ElMessage.success(success || result?.detail || '操作成功')
  } catch (e) {
    ElMessage.error((e as Error).message + (path === 'confirm' ? '，请核对订单记录' : ''))
  } finally {
    busy.value = false
    await load(true)
    if (path !== 'preview') history.value?.reload()
  }
}
/** 所有实盘开启动作都需要输入完整确认文字。 */
async function acknowledge(text: string, warning: string) {
  try {
    await ElMessageBox.prompt(warning + ' 请输入“' + text + '”。', text, {
      inputValidator: value => value === text || '确认文字不匹配',
      confirmButtonText: text, cancelButtonText: '取消', type: 'warning', closeOnClickModal: false,
    })
    return true
  } catch { return false }
}

/** 变更只针对点击时的配置版本，防止确认期间被另一窗口替换。 */
async function change(action: string, extra: Data = {}) {
  const d = desk.value!
  let confirm = ''
  if (action === 'live') {
    confirm = '开启实盘'
    if (!await acknowledge(confirm, '钱包 ' + d.wallet + ' 将使用真实 USDT，下单可能损失全部本金。自动下单保持关闭。')) return
  }
  if (action === 'start') {
    confirm = '开启' + mode.value + '逐策略自动下单'
    const names = d.strategies.map((v: Data) => v.name + ' v' + v.rev)
    const message = '跟随 ' + names.join('、') + '。每个同向命中的策略独立下单 ' + fmt(d.plan.amount) +
      ' USDT，单期最多 ' + names.length + ' 笔，合计 ' + fmt(maxPerRound.value) + ' USDT。每日本金上限 ' + d.plan.daily +
      ' USDT，每份最高成本 ' + d.plan.maxPrice + ' USDT。按获胜时的预计净盈利率判断，' + conditions.value +
      '。仅未提交的策略可补单，每期每策略最多一笔。从下一期起，关闭网页后仍会运行。'
    if (d.live) {
      if (!await acknowledge(confirm, message + ' 将使用 ' + d.wallet + ' 的真实资金，可能损失全部本金。')) return
    } else {
      try { await ElMessageBox.confirm(message, confirm, { confirmButtonText: '开启模拟', cancelButtonText: '取消' }) }
      catch { return }
    }
  }
  if (action === 'clear') {
    try { await ElMessageBox.confirm('清除本机钱包凭据后，仍保留历史订单。', '清除钱包', { type: 'warning' }) }
    catch { return }
  }
  await execute('change', { revision: d.revision, action, confirm, ...extra })
}
/** 后台生成一次性票据，客户端仅回传票据和用户确认的模式。 */
async function confirmOrder() {
  const p = pending.value!
  pending.value = undefined
  await execute('confirm', { revision: desk.value!.revision, ticket: p.ticket, live: p.live })
}
/** 只能人工核对未知单，不提供重发入口。 */
async function review(id: number) {
  const confirm = '已核对币安订单'
  if (await acknowledge(confirm, '请先在币安核实该笔订单。解锁后该场次及当日本金仍占用。'))
    await execute('review', { id, confirm }, '已记录核对结果')
}
/** 清空弹窗中的敏感输入。 */
function resetKeys() { keys.value = { key: '', secret: '', address: '' } }
/** 从最近一次已保存的限制建立独立草稿。 */
function editPlan() { plan.value = { ...desk.value!.plan }; planOpen.value = true }
</script>

<template>
  <p v-if="error" class="notice alert">{{ error }}　<button @click="load(true)">重试</button></p>
  <template v-if="desk">
    <section class="card overview" :class="{ real: desk.live }">
      <div>
        <small>当前模式</small>
        <strong :class="desk.live ? 'down' : 'up'">{{ mode }}交易</strong>
        <small>{{ desk.live ? '真实资金 · ' + desk.wallet : '币安行情 · 本机模拟，不扣款' }}</small>
      </div>
      <div>
        <small>今日已用 / 上限（USDT）</small>
        <strong>{{ fmt(desk.used) }} <span>/ {{ fmt(desk.plan.daily) }}</span></strong>
        <small>手动和自动合计 · 北京时间零点重置</small>
      </div>
      <div>
        <small>单笔上限（USDT）</small>
        <strong>{{ fmt(desk.plan.perOrder) }}</strong>
        <small>最高成本 {{ desk.plan.maxPrice }} / 份 · 滑点 {{ fmt(desk.plan.slippageBps / 100) }}%</small>
      </div>
      <div class="actions">
        <button :disabled="busy" @click="editPlan"><Settings2 />下单参数</button>
        <button :disabled="busy" @click="walletOpen = true"><Wallet />{{ desk.wallet ? '钱包管理' : '绑定钱包' }}</button>
        <button v-if="desk.live" class="primary" :disabled="busy" @click="change('paper')">停止实盘并切回模拟</button>
        <button v-else class="danger" :disabled="busy || desk.auto" @click="desk.wallet ? change('live') : walletOpen = true">开启实盘</button>
      </div>
    </section>
    <div v-if="desk.blocked" class="notice alert">有实盘订单尚未确认，实盘下单已锁定。请对照币安钱包历史订单，在下方记录中完成核对。</div>
    <div v-if="!desk.wallet" class="notice between">
      <span>模拟成交已暂停。绑定币安预测钱包后即可获取实时行情、询价和结算结果，无需开启实盘。</span>
      <button :disabled="busy" @click="walletOpen = true"><Wallet />配置行情</button>
    </div>
    <div class="trade-grid">
      <section class="card ticket">
        <div class="between">
          <h3>手动下单 <span class="pill" :class="desk.live ? 'warn' : 'ok'">{{ mode }}</span></h3>
          <button v-if="desk.wallet" :disabled="loadingRound" @click="refreshRound"><RefreshCw />刷新报价</button>
          <small v-else>等待绑定钱包</small>
        </div>
        <div class="between">
          <strong>{{ windowText(desk.target) }}</strong>
          <span class="clock numeric"><Clock3 /> {{ Math.floor(seconds / 60) }}:{{ String(seconds % 60).padStart(2, '0') }}</span>
        </div>
        <div v-if="prices" class="between">
          <small>币安参考价 · USDT / 份 · {{ date(prices.at, true).slice(11) }} 更新</small>
          <small v-if="prices.startPrice != null">BTC 起始价 {{ fmt(prices.startPrice) }}</small>
        </div>
        <small v-else-if="desk.wallet" :class="{ down: roundError || round }">
          {{ roundError || (round ? '行情已过期，等待刷新' : '正在获取币安本期参考价…') }}
        </small>
        <small v-else>暂无实时参考价</small>
        <details v-if="prices"><summary>查看本期官方规则 · #{{ prices.topic }}</summary>{{ prices.title }}<br />{{ prices.rule || '平台未返回规则说明' }}</details>
        <div class="sides">
          <button v-for="side in [1, -1]" :key="side" :class="[side === 1 ? 'rise' : 'fall', { picked: direction === side }]"
            :aria-pressed="direction === side" @click="direction = side">
            <component :is="side === 1 ? ArrowUpRight : ArrowDownRight" />
            {{ side === 1 ? '上涨' : '下跌' }}
            <b>{{ fmt(side === 1 ? prices?.up : prices?.down, 4) }}</b>
          </button>
        </div>
        <label>下单金额（USDT）<input v-model.number="amount" type="number" min="0.01" step="0.01" :max="desk.plan.perOrder" /></label>
        <small v-if="!desk.live">预览不锁价。点击确认时按金额获取币安最新买入价，收盘后按官方结果结算。</small>
        <small v-if="desk.plan.limitManualProfit">手动单要求获胜时预计净盈利率 ≥ {{ desk.plan.minProfitPct }}%，不自动补单。</small>
        <small>手动每期最多一单，与自动单互斥。模拟与实盘不能同期开单。收盘前 10 秒停止接单。</small>
        <button class="primary full" :disabled="locked || !prices || busy || !(amount > 0)" @click="execute('preview', { revision: desk.revision, target: desk.target, amount, direction })">
          {{ desk.taken ? '本期已有订单' : seconds <= 10 ? '等待下一期' : '预览' + mode + '订单 · 买' + (direction === 1 ? '涨' : '跌') }}
        </button>
      </section>

      <section class="card ticket">
        <div class="between">
          <h3>自动下单 <span class="pill" :class="desk.auto ? 'ok' : ''">{{ desk.auto ? '运行中' : '已关闭' }}</span></h3>
          <button @click="page = 1">管理策略</button>
        </div>
        <div class="between"><strong>每策略 {{ fmt(desk.plan.amount) }} USDT</strong>
          <small>已选 {{ count }} 个版本 · 单期最多 {{ fmt(maxPerRound) }} USDT</small></div>
        <div class="threshold"><b>获胜时预计净盈利率</b><small>{{ conditions }}</small></div>
        <small>开盘后 30 秒内逐策略首次询价，方向冲突整期跳过。未达标报价继续监控，币安明确 FAILED 且零成交时按设置间隔继续重试，直到成功或收盘前截止。每个策略只允许一笔成功成交。</small>
        <div v-if="count" class="choices">
          <label v-for="v in desk.strategies" :key="v.id" class="chosen" title="取消勾选并移出自动下单名单">
            <input type="checkbox" checked :disabled="busy" @click.prevent="remove(v)" />
            {{ v.name }} v{{ v.rev }}
          </label>
        </div>
        <div v-else class="notice">暂无参与自动下单的策略。请到“管理策略”，为运行中的版本打开“自动下单”。</div>
        <small>暂停通知不会停止自动下单。关闭浏览器后继续运行，服务重启后返回模拟并关闭自动下单。</small>
        <div class="between bottom">
          <small>{{ desk.autoNote }}</small>
          <button v-if="desk.auto" class="danger" :disabled="busy" @click="change('stop')"><Square />停止自动下单</button>
          <button v-else class="primary" :disabled="busy || !!error || !count || !desk.wallet || (desk.live && desk.blocked)" @click="change('start')"><Play />开启{{ mode }}自动下单</button>
        </div>
      </section>
    </div>
    <section v-if="desk.monitor?.length" class="card">
      <div class="between">
        <h3>本期下单监控 <span class="pill" :class="desk.live ? 'warn' : 'ok'">{{ mode }}</span></h3>
        <small>{{ windowText(desk.target) }} · 每策略最多一单</small>
      </div>
      <div class="watch-table">
        <table class="numeric">
          <thead><tr><th>策略 / 方向</th><th>最近检查</th><th>询价均价 / 最少到手</th><th>获胜时预计净盈利率</th><th>状态</th><th>原因</th></tr></thead>
          <tbody>
            <tr v-for="r in desk.monitor" :key="r.version">
              <td>{{ r.name }} v{{ r.rev }} <b :class="r.direction === 1 ? 'up' : 'down'">{{ r.direction === 1 ? '涨' : '跌' }}</b></td>
              <td>{{ r.at ? date(r.at, true).slice(11) : '—' }}</td>
              <td>{{ fmt(r.price, 4) }} / {{ fmt(r.minimum, 4) }} 份</td>
              <td>{{ profitText(r.profitPct) }}</td>
              <td><span class="pill" :class="{ ok: r.state === 'placed', warn: r.state === 'watching' }">{{ slotLabel(r) }}</span></td>
              <td>{{ r.detail }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <small>按最低到手份数和获胜每份兑付 1 USDT 估算，实际盈亏以结算为准。等待补单期间不占用下单额度。</small>
    </section>
    <section class="card">
      <div class="between">
        <h3>当前周期监控历史</h3>
        <small>{{ desk.target ? windowText(desk.target) : '' }} · 记录首次询价、监控、失败回告和补单结果</small>
      </div>
      <RemoteList source="monitor-history" :target="desk.target" :interval="8000" v-slot="{ rows }">
        <div class="watch-table">
          <table>
            <thead><tr><th>时间 / 场次</th><th>模式 / 策略</th><th>事件</th><th>价格 / 最少到手</th><th>结果与币安信息</th></tr></thead>
            <tbody>
              <tr v-for="r in rows" :key="r.id">
                <td class="nowrap">{{ date(r.created, true) }}<small>{{ windowText(r.target) }}</small></td>
                <td><span class="pill" :class="r.live ? 'warn' : 'ok'">{{ r.live ? '实盘' : '模拟' }}</span>
                  <small>{{ r.name || ('版本 #' + r.version_id) }} v{{ r.rev }}</small></td>
                <td><span class="pill" :class="{ warn: r.event === 'binance_failed', ok: r.event === 'retry_success' }">{{ monitorEventNames[r.event] || r.event }}</span></td>
                <td>{{ r.price == null ? '—' : fmt(r.price, 4) }}<small v-if="r.minimum != null">最少 {{ fmt(r.minimum, 4) }} 份 · {{ profitText(r.profit_pct) }}</small></td>
                <td>{{ r.detail }}<small v-if="r.external_order">币安 {{ r.external_order }}</small>
                  <small v-if="r.failure_code || r.failure_reason">失败 {{ r.failure_code || '—' }} · {{ r.failure_reason || '—' }}</small></td>
              </tr>
            </tbody>
          </table>
        </div>
      </RemoteList>
    </section>
    <section class="card">
      <div class="between">
        <h3>订单记录</h3>
        <div class="flex">
          <button @click="page = 10"><ChartPie />资金报表</button>
          <button v-if="desk.wallet" :disabled="busy" @click="execute('sync', {}, '已查询币安订单')"><RefreshCw />同步实盘结果</button>
        </div>
      </div>
      <p v-if="desk.syncNote" class="notice alert">{{ desk.syncNote }}</p>
      <p v-if="desk.paperNote" class="notice">{{ desk.paperNote }}</p>
      <RemoteList ref="history" source="orders" :interval="5000" v-slot="{ rows }">
        <table>
          <thead><tr><th>下单时间 / 场次</th><th>来源 / 策略</th><th>方向</th><th>本金 / 报价</th><th>状态 / 订单号</th><th>成交与结算</th></tr></thead>
          <tbody>
            <tr v-for="o in rows" :key="o.id">
              <td class="nowrap">{{ date(o.created, true) }}<small>{{ windowText(o.target) }}</small></td>
              <td><span class="pill" :class="o.live ? 'warn' : 'ok'">{{ o.live ? '实盘' : o.topic ? '实时模拟' : '旧版模拟' }} · {{ o.origin === 'auto' ? (o.version_id ? '自动' : '历史自动') : '手动' }}</span>
                <span v-if="o.is_followup" class="pill warn">补单</span>
                <small>{{ o.reasons }}</small></td>
              <td><b :class="o.direction === 1 ? 'up' : 'down'">{{ o.direction === 1 ? '涨' : '跌' }}</b></td>
              <td>{{ fmt(o.amount) }} USDT<small>{{ fmt(o.price, 4) }} / 份</small>
                <small v-if="o.quoted_at">询价 {{ date(o.quoted_at, true).slice(11) }} · 预估费 {{ fmt(o.fee, 6) }} 份</small>
                <small v-if="o.min_shares != null">最少 {{ fmt(o.min_shares, 4) }} 份 · 若获胜 {{ profitText((o.min_shares / o.amount - 1) * 100) }}</small>
              </td>
              <td>{{ orderStates[o.status] }} · #{{ o.id }}<small v-if="o.external_order">币安 {{ o.external_order }}</small>
                <small>{{ o.detail }}</small>
                <small v-if="o.failure_code || o.failure_reason">失败 {{ o.failure_code || '—' }} · {{ o.failure_reason || '—' }}</small>
                <small v-if="retryLabel(o)">补单状态 · {{ retryLabel(o) }}</small>
                <small v-if="o.topic">场次 #{{ o.topic }}</small>
                <button v-if="['unknown','submitting'].includes(o.status)" :disabled="busy || now - o.created < 60000" @click="review(o.id)">核对结果</button>
              </td>
              <td>
                {{ fmt(o.live ? o.filled_shares : o.shares, 4) }} 份
                <small v-if="o.live && o.filled_amount != null">实际成交 {{ fmt(o.filled_amount, 4) }} USDT</small>
                <small v-if="o.start_price != null || o.end_price != null">BTC {{ fmt(o.start_price) }} → {{ fmt(o.end_price) }}</small>
                <small v-if="o.payout != null">每份兑付 {{ fmt(o.payout, 4) }} USDT</small>
                <small v-if="o.status === 'settled'">{{ o.live ? '净盈亏' : '模拟盈亏' }} {{ fmt(orderProfit(o), 4) }} USDT</small>
              </td>
            </tr>
          </tbody>
        </table>
      </RemoteList>
    </section>

    <el-dialog title="下单参数" v-model="planOpen" width="min(640px,94vw)" top="5vh" destroy-on-close>
      <p v-if="desk.auto" class="notice">自动下单运行中，仅可查看。请先停止自动下单再修改参数。</p>
      <fieldset :disabled="desk.auto || busy" class="plan-fields">
      <div class="fields">
        <label>自动每策略每笔（USDT）<input type="number" v-model.number="plan.amount" min="0.01" step="0.01" /></label>
        <label>单笔上限（USDT）<input type="number" v-model.number="plan.perOrder" min="0.01" step="0.01" /></label>
        <label>每日下单本金上限（USDT）<input type="number" min="0.01" step="0.01" v-model.number="plan.daily" /></label>
        <label>每份最高成本（USDT）<input type="number" min="0.0001" max="0.9999" step="0.01" v-model.number="plan.maxPrice" /></label>
        <label>滑点（基点）<input type="number" min="1" max="500" v-model.number="plan.slippageBps" /></label>
        <label>首次最低净盈利率（%）<input type="number" min="0" max="100000" step="0.01" v-model.number="plan.minProfitPct" /></label>
      </div>
      <div class="profit-switches">
        <label><input type="checkbox" v-model="plan.limitAutoProfit" /> 限制自动首单盈利率</label>
        <label><input type="checkbox" v-model="plan.limitManualProfit" /> 限制手动单盈利率</label>
      </div>
      <div class="watch-options">
        <label class="watch-switch"><input type="checkbox" v-model="plan.monitorEnabled" /> 启用自动补单监控</label>
        <small>报价不达标时不提交订单，继续沿用原方向和金额 {{ fmt(plan.amount) }} USDT 监控。每期每策略只允许一笔成功成交，明确零成交失败后才会进入下一轮。</small>
        <div class="fields">
          <label>补单最低净盈利率（%）<input type="number" min="0" max="100000" step="0.01" v-model.number="plan.monitorProfitPct" :disabled="!plan.monitorEnabled" /></label>
          <label>监控间隔（秒）<input type="number" min="1" max="60" step="1" v-model.number="plan.pollSeconds" :disabled="!plan.monitorEnabled" /></label>
          <label>收盘前停止补单（秒）<input type="number" min="10" max="270" step="1" v-model.number="plan.stopBeforeSeconds" :disabled="!plan.monitorEnabled" /></label>
          <label>FAILED 零成交重试间隔（秒）<input type="number" min="1" max="60" step="1" v-model.number="plan.retryDelaySeconds" :disabled="!plan.retryFailedEnabled || !plan.monitorEnabled" /></label>
        </div>
        <label class="watch-switch"><input type="checkbox" v-model="plan.retryFailedEnabled" :disabled="!plan.monitorEnabled" /> 币安明确 FAILED 且零成交时继续自动重试</label>
        <small>每轮等待上一笔订单的明确回告后再计时。收到零成交 FAILED 后继续下一轮，成功成交、未知结果、超时、余额或权限异常会停止。</small>
      </div>
      </fieldset>
      <p class="hint">按最低到手份数、获胜每份兑付 1 USDT 估算。投入 1 USDT，至少到手 3 份对应 200% 净盈利率。费用和滑点按询价结果计入，仍须满足最高成本。</p>
      <small>手动和自动合计占用每日额度，模拟和实盘分别统计。修改参数后需重新开启自动下单。</small>
      <template #footer>
        <button @click="planOpen = false">{{ desk.auto ? '关闭' : '取消' }}</button>
        <button v-if="!desk.auto" class="primary" :disabled="busy" @click="change('plan', { plan })">保存参数</button>
      </template>
    </el-dialog>
    <el-dialog title="币安预测钱包" v-model="walletOpen" width="510px" @closed="resetKeys" destroy-on-close>
      <p v-if="desk.wallet">已绑定 {{ desk.wallet }}</p>
      <p class="hint">仅适用于已开通预测账户和 API 交易授权的用户。请使用 HMAC 类型的 API Key，启用预测交易权限。密钥仅在本机加密保存，不需要助记词或私钥。</p>
      <p v-if="desk.auto || desk.live" class="notice">请先停止自动下单并返回模拟，再变更钱包。</p>
      <form v-else @submit.prevent="change('bind', { keys })" autocomplete="off">
        <label>API Key<input required type="password" autocomplete="new-password" v-model.trim="keys.key" /></label>
        <label>Secret Key<input required type="password" autocomplete="new-password" v-model.trim="keys.secret" /></label>
        <label>预测钱包地址（多个钱包时必填）<input placeholder="0x…" v-model.trim="keys.address" /></label>
        <p class="hint">绑定后模拟模式只请求市场行情、报价和结算数据，不会向币安提交买单。实盘需另行开启。</p>
        <div class="between">
          <button type="button" v-if="desk.wallet" class="danger" :disabled="busy" @click="change('clear')">清除凭据</button>
          <button type="submit" class="primary" :disabled="busy">验证并保存</button>
        </div>
      </form>
    </el-dialog>
    <el-dialog :model-value="!!pending" @close="pending = undefined" :title="'确认' + mode + '下单'" width="480px" :close-on-click-modal="false">
      <template v-if="pending">
        <p class="notice" :class="{ alert: pending.live }">{{ pending.live ? '将使用真实钱包余额买入，可能损失本金。市价全成或撤销。' : '仅模拟成交，不使用钱包资金。' }}</p>
        <p class="hint">{{ pending.title }} · #{{ pending.topic }} <span v-if="pending.live">· {{ desk.wallet }}</span><br />{{ pending.rule }}</p>
        <div class="kv">{{ windowText(pending.target) }}<b>{{ pending.direction === 1 ? '买涨' : '买跌' }}</b></div>
        <div class="kv">本金<b>{{ fmt(pending.amount) }} USDT</b></div>
        <template v-if="pending.live">
          <div class="kv">均价 / 预估费用<b>{{ fmt(pending.quote.price, 4) }} USDT / {{ fmt(pending.quote.fee, 6) }} 份</b></div>
          <div class="kv">预计份数 / 最少收到<b>{{ fmt(pending.quote.shares, 4) }} / {{ fmt(pending.quote.minimum, 4) }}</b></div>
          <div class="kv">获胜时预计净盈利率<b>{{ profitText(pending.quote.profitPct) }}</b></div>
        </template>
        <template v-else>
          <div class="kv">当前参考价<b>{{ fmt(reference, 4) }} USDT / 份</b></div>
          <div class="kv">最高成本<b>{{ fmt(desk.plan.maxPrice, 4) }} USDT / 份</b></div>
          <p class="hint">确认时实时取价，成交均价和到手份数可能随盘口变化。超出最高成本或取价失败时不成交。收盘前 10 秒停止接单。</p>
        </template>
      </template>
      <template #footer>
        <div class="between">
          <button @click="pending = undefined">取消</button>
          <button v-if="pending?.live" class="danger" :disabled="busy || locked || remaining <= 1" @click="confirmOrder">{{ remaining > 1 ? '确认实盘下单（' + remaining + ' 秒）' : '实盘报价已过期' }}</button>
          <button v-else-if="pending" class="primary" :disabled="busy || locked" @click="confirmOrder">{{ seconds <= 10 ? '本期已停止接单' : '确认模拟下单' }}</button>
        </div>
      </template>
    </el-dialog>
  </template>
</template>

<style scoped>
/* 沿用控制台的桌面栅格，模式及额度固定放在操作前。 */
.overview, .trade-grid, .sides, .choices, .fields { display:grid; gap:16px }
.overview { grid-template-columns:auto auto auto auto; align-items:center; border-left:4px solid var(--main) }
.overview.real { border-left-color:#bb4153 }
.overview strong { display:block; font-size:21px; margin:3px 0 }
.overview strong span { font-size:15px; font-weight:500; color:#63778c }
.actions { display:flex; gap:8px; flex-wrap:wrap; justify-content:flex-end }
.trade-grid, .sides, .choices, .fields { grid-template-columns:repeat(2,minmax(0,1fr)) }
.ticket { display:flex; flex-direction:column; gap:13px }
.ticket > .between:first-child { margin:0; min-height:36px }
.ticket strong { font-size:19px }
.clock { color:#567083 }
details { font-size:12px; overflow-wrap:anywhere; color:#567083 }
summary { cursor:pointer; color:var(--main) }
.sides { gap:10px }
.sides button { font-size:15px; padding:12px; border-radius:8px }
.sides b { margin-left:auto; font-size:17px }
.rise { color:#087e69 }
.fall { color:#bd3d52 }
.picked { box-shadow:inset 0 0 0 1px currentColor; border-color:currentColor }
.rise.picked { background:#e6f7f1 }
.fall.picked { background:#fff0f1 }
.choices { gap:8px; max-height:204px; overflow:auto }
.choices label { display:flex; align-items:center; gap:6px; padding:8px; border:1px solid var(--line); border-radius:6px; cursor:pointer; overflow-wrap:anywhere }
.choices .chosen { color:var(--main); background:#edf9f6; border-color:#91d3c5 }
.full, .bottom { margin-top:auto; min-height:40px }
.plan-fields { border:0; padding:0; margin:0; min-width:0 }
.threshold, .watch-options { border:1px solid #c2e5e1; background:#f2fbfa; padding:12px 14px; border-radius:8px }
.threshold b, .watch-switch { color:var(--main); font-weight:600 }
.threshold small, .watch-options small { display:block; margin-top:5px }
.profit-switches { display:flex; gap:16px; flex-wrap:wrap; margin:15px 0 }
.profit-switches label, .watch-switch { display:flex; align-items:center; gap:6px; cursor:pointer }
.watch-options .fields { grid-template-columns:repeat(auto-fit,minmax(145px,1fr)); gap:12px; margin-top:12px }
.watch-table { overflow-x:auto; margin-bottom:10px }
.watch-table table { min-width:810px }
.watch-table td:last-child { max-width:310px }
form label { margin-top:12px }
td { overflow-wrap:anywhere }
@media(max-width:1350px) {
  .overview { grid-template-columns: 1fr 1.25fr 1.5fr }
  .actions { grid-column:1/-1; justify-content:flex-start }
}
</style>
