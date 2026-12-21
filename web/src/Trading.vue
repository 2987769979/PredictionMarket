<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowUpRight, ArrowDownRight, Clock3, Play, Square, Wallet, Settings2, RefreshCw } from 'lucide-vue-next'
import { api, date, fmt, orderStates, page, state, step, windowText, type Data } from './data'
import RemoteList from './RemoteList.vue'

const desk = ref<Data>(), round = ref<Data>(), pending = ref<Data>()
const history = ref<InstanceType<typeof RemoteList>>()
const busy = ref(false), error = ref(''), roundError = ref(''), loadingRound = ref(false)
const now = ref(Date.now()), amount = ref<number>(2), direction = ref(1)
const walletOpen = ref(false), keys = ref({ key: '', secret: '', address: '' })
const planOpen = ref(false), plan = ref<Data>({}), selected = ref<number[]>([])
const mode = computed(() => desk.value?.live ? '实盘' : '模拟')
const invalid = computed(() => selected.value.filter(id => !desk.value?.strategies.some((v: Data) => v.id === id)))
const changed = computed(() => JSON.stringify(selected.value) !== JSON.stringify(desk.value?.plan.versions ?? []))
const seconds = computed(() => Math.max(0, Math.ceil(((desk.value?.target ?? 0) + step - now.value) / 1000)))
const remaining = computed(() => Math.max(0, Math.floor(((pending.value?.quote.expires ?? 0) - now.value) / 1000)))
const locked = computed(() => !desk.value || !!error.value || desk.value.taken || seconds.value <= 10 ||
  (desk.value.live && desk.value.blocked))
let offset = 0, timer = 0, generation = 0, nextRound = 0, reading = false
/** 查询展示用的官方参考价，丢弃跨场次、切换模式前的响应。 */
async function refreshRound() {
  const d = desk.value
  if (!d?.live || loadingRound.value) return
  loadingRound.value = true
  nextRound = Date.now() + 15000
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
/** 以服务器时钟计算剩余时长，轮询时保留尚未保存的策略选择。 */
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
      selected.value = [...(d.plan.versions ?? [])]
      amount.value = d.plan.amount
      planOpen.value = false
      walletOpen.value = false
    }
    desk.value = d
    state.value.trading = { live: d.live, auto: d.auto }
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
    if (++since % 4 === 0 || seconds.value === 0) load()
  }, 1000)
})
onUnmounted(() => { generation++; clearInterval(timer) })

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
    confirm = '开启' + mode.value + '自动下单'
    const names = d.strategies.filter((v: Data) => selected.value.includes(v.id)).map((v: Data) => v.name + ' v' + v.rev)
    const message = '跟随 ' + names.join('、') + '。每笔 ' + d.plan.amount + ' USDT，每日本金上限 ' + d.plan.daily +
      ' USDT，每份最高成本 ' + d.plan.maxPrice + ' USDT。从下一期起，关闭网页后仍会运行。'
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
        <small>{{ desk.live ? '真实资金 · ' + desk.wallet : '仅本机演练，不扣款' }}</small>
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
        <button :disabled="busy || desk.auto" @click="editPlan"><Settings2 />下单参数</button>
        <button :disabled="busy" @click="walletOpen = true"><Wallet />{{ desk.wallet ? '钱包管理' : '绑定钱包' }}</button>
        <button v-if="desk.live" class="primary" :disabled="busy" @click="change('paper')">停止实盘并切回模拟</button>
        <button v-else class="danger" :disabled="busy || desk.auto" @click="desk.wallet ? change('live') : walletOpen = true">开启实盘</button>
      </div>
    </section>
    <div v-if="desk.blocked" class="notice alert">有实盘订单尚未确认，实盘下单已锁定。请对照币安钱包历史订单，在下方记录中完成核对。</div>
    <div v-if="desk.live" class="notice alert">实盘使用预测钱包余额，可能损失全部本金。仅买入本期方向份额，不会自动转账或领取。停止后已提交的订单仍有效。</div>
    <div class="trade-grid">
      <section class="card ticket">
        <div class="between">
          <h3>手动下单 <span class="pill" :class="desk.live ? 'warn' : 'ok'">{{ mode }}</span></h3>
          <button v-if="desk.live" :disabled="loadingRound" @click="refreshRound"><RefreshCw />刷新报价</button>
          <small v-else>BTC · 5 分钟</small>
        </div>
        <div class="between">
          <strong>{{ windowText(desk.target) }}</strong>
          <span class="clock numeric"><Clock3 /> {{ Math.floor(seconds / 60) }}:{{ String(seconds % 60).padStart(2, '0') }}</span>
        </div>
        <small v-if="!desk.live">模拟价固定为每份 0.50 USDT，零费用，按本期永续 K 线结算。</small>
        <small v-else>{{ roundError || round?.title || '正在获取官方参考价…' }}</small>
        <details v-if="desk.live && round"><summary>查看本期官方规则 · #{{ round.topic }}</summary>{{ round.rule || '平台未返回规则说明' }}</details>
        <div class="sides">
          <button v-for="side in [1, -1]" :key="side" :class="[side === 1 ? 'rise' : 'fall', { picked: direction === side }]"
            :aria-pressed="direction === side" @click="direction = side">
            <component :is="side === 1 ? ArrowUpRight : ArrowDownRight" />
            {{ side === 1 ? '上涨' : '下跌' }}
            <b>{{ desk.live ? fmt(side === 1 ? round?.up : round?.down, 3) : '0.50' }}</b>
          </button>
        </div>
        <label>下单金额（USDT）<input v-model.number="amount" type="number" min="0.01" step="0.01" :max="desk.plan.perOrder" /></label>
        <small>每期最多一单，模拟与实盘共用。收盘前 10 秒停止接单。</small>
        <button class="primary full" :disabled="locked || busy || !(amount > 0)" @click="execute('preview', { revision: desk.revision, target: desk.target, amount, direction })">
          {{ desk.taken ? '本期已有订单' : seconds <= 10 ? '等待下一期' : '预览' + mode + '订单 · 买' + (direction === 1 ? '涨' : '跌') }}
        </button>
      </section>

      <section class="card ticket">
        <div class="between">
          <h3>自动下单 <span class="pill" :class="desk.auto ? 'ok' : ''">{{ desk.auto ? '运行中' : '已关闭' }}</span></h3>
          <button @click="page = 1">管理策略</button>
        </div>
        <div class="between"><strong>每笔 {{ fmt(desk.plan.amount) }} USDT</strong>
          <small>已选 {{ selected.length }} 个版本</small></div>
        <small>开盘后 30 秒内，勾选的策略至少一个命中，且命中方向一致才下单。冲突时跳过。</small>
        <div v-if="desk.strategies.length || invalid.length" class="choices">
          <label v-for="v in desk.strategies" :key="v.id" :class="{ chosen: selected.includes(v.id) }">
            <input type="checkbox" v-model="selected" :value="v.id" :disabled="desk.auto || busy" />
            {{ v.name }} v{{ v.rev }}
          </label>
          <label v-for="id in invalid" :key="id" class="down"><input type="checkbox" v-model="selected" :value="id" :disabled="desk.auto" />已停用版本 #{{ id }}，请取消勾选</label>
        </div>
        <div v-else class="notice">请先在策略管理中启用已回测的策略。S4 仅记录，不参与自动下单。</div>
        <small>暂停通知不会停止自动下单。关闭浏览器后继续运行，服务重启后返回模拟并关闭自动下单。</small>
        <div class="between bottom">
          <small>{{ desk.auto && invalid.length ? '所选版本已停用，停止自动下单后请重新选择。' : desk.autoNote }}</small>
          <button v-if="desk.auto" class="danger" :disabled="busy" @click="change('stop')"><Square />停止自动下单</button>
          <button v-else-if="changed" class="primary" :disabled="busy || !!invalid.length" @click="change('plan', { plan: { ...desk.plan, versions: selected } })">保存策略选择</button>
          <button v-else class="primary" :disabled="busy || !!error || !selected.length || !!invalid.length || (desk.live && desk.blocked)" @click="change('start')"><Play />开启{{ mode }}自动下单</button>
        </div>
      </section>
    </div>
    <section class="card">
      <div class="between">
        <h3>订单记录</h3>
        <button v-if="desk.wallet" :disabled="busy" @click="execute('sync', {}, '已查询币安订单')"><RefreshCw />同步实盘结果</button>
      </div>
      <p v-if="desk.syncNote" class="notice alert">{{ desk.syncNote }}</p>
      <RemoteList ref="history" source="orders" :interval="5000" v-slot="{ rows }">
        <table>
          <thead><tr><th>下单时间 / 场次</th><th>来源 / 策略</th><th>方向</th><th>本金 / 报价</th><th>状态 / 订单号</th><th>成交与结算</th></tr></thead>
          <tbody>
            <tr v-for="o in rows" :key="o.id">
              <td class="nowrap">{{ date(o.created, true) }}<small>{{ windowText(o.target) }}</small></td>
              <td><span class="pill" :class="o.live ? 'warn' : 'ok'">{{ o.live ? '实盘' : '模拟' }} · {{ o.origin === 'auto' ? '自动' : '手动' }}</span>
                <small>{{ o.reasons }}</small></td>
              <td><b :class="o.direction === 1 ? 'up' : 'down'">{{ o.direction === 1 ? '涨' : '跌' }}</b></td>
              <td>{{ fmt(o.amount) }} USDT<small>{{ fmt(o.price, 4) }} / 份</small></td>
              <td>{{ orderStates[o.status] }} · #{{ o.id }}<small v-if="o.external_order">币安 {{ o.external_order }}</small>
                <small>{{ o.detail }}</small>
                <button v-if="['unknown','submitting'].includes(o.status)" :disabled="busy || now - o.created < 60000" @click="review(o.id)">核对结果</button>
              </td>
              <td>
                {{ fmt(o.live ? o.filled_shares : o.shares, 4) }} 份
                <small v-if="o.live && o.filled_amount != null">实际成交 {{ fmt(o.filled_amount, 4) }} USDT</small>
                <small v-if="o.payout != null">{{ o.live ? '每份兑付' : '模拟盈亏' }} {{ fmt(o.live ? o.payout : o.shares * o.payout - o.amount, 4) }} USDT</small>
              </td>
            </tr>
          </tbody>
        </table>
      </RemoteList>
    </section>

    <el-dialog title="下单参数" v-model="planOpen" width="500px" destroy-on-close>
      <div class="fields">
        <label>自动每笔（USDT）<input type="number" v-model.number="plan.amount" min="0.01" step="0.01" /></label>
        <label>单笔上限（USDT）<input type="number" v-model.number="plan.perOrder" min="0.01" step="0.01" /></label>
        <label>每日下单本金上限（USDT）<input type="number" min="0.01" step="0.01" v-model.number="plan.daily" /></label>
        <label>每份最高成本（USDT）<input type="number" min="0.0001" max="0.9999" step="0.01" v-model.number="plan.maxPrice" /></label>
        <label>实盘滑点（基点）<input type="number" min="1" max="500" v-model.number="plan.slippageBps" /></label>
      </div>
        <p class="hint">100 基点为 1%。限制适用于手动和自动，按最少到手份数核算成本。每日额度按提交本金累计，未成交、待核对的订单也占用额度。两个模式共用参数，额度分别统计。</p>
      <template #footer><button class="primary" :disabled="busy" @click="change('plan', { plan: { ...plan, versions: selected } })">保存参数及策略</button></template>
    </el-dialog>
    <el-dialog title="币安预测钱包" v-model="walletOpen" width="510px" @closed="resetKeys" destroy-on-close>
      <p v-if="desk.wallet">已绑定 {{ desk.wallet }}</p>
      <p class="hint">仅适用于已开通预测账户和 API 交易授权的用户。请使用 HMAC 类型的 API Key，启用预测交易权限。密钥仅在本机加密保存，不需要助记词或私钥。</p>
      <p v-if="desk.auto || desk.live" class="notice">请先停止自动下单并返回模拟，再变更钱包。</p>
      <form v-else @submit.prevent="change('bind', { keys })" autocomplete="off">
        <label>API Key<input required type="password" autocomplete="new-password" v-model.trim="keys.key" /></label>
        <label>Secret Key<input required type="password" autocomplete="new-password" v-model.trim="keys.secret" /></label>
        <label>预测钱包地址（多个钱包时必填）<input placeholder="0x…" v-model.trim="keys.address" /></label>
        <p class="hint">绑定仅查询官方钱包列表，实盘需另行开启。</p>
        <div class="between">
          <button type="button" v-if="desk.wallet" class="danger" :disabled="busy" @click="change('clear')">清除凭据</button>
          <button type="submit" class="primary" :disabled="busy">验证并保存</button>
        </div>
      </form>
    </el-dialog>
    <el-dialog :model-value="!!pending" @close="pending = undefined" :title="'确认' + mode + '下单'" width="480px" :close-on-click-modal="false">
      <template v-if="pending">
        <p class="notice" :class="{ alert: pending.live }">{{ pending.live ? '将使用真实钱包余额买入，可能损失本金。市价全成或撤销。' : '仅模拟成交，不使用钱包资金。' }}</p>
        <p v-if="pending.live" class="hint">{{ pending.title }} · #{{ pending.topic }} · {{ desk.wallet }}<br />{{ pending.rule }}</p>
        <div class="kv">{{ windowText(pending.quote.target) }}<b>{{ pending.quote.direction === 1 ? '买涨' : '买跌' }}</b></div>
        <div class="kv">本金<b>{{ fmt(pending.quote.amount) }} USDT</b></div>
        <div class="kv">均价 / 预估费用<b>{{ fmt(pending.quote.price, 4) }} / {{ fmt(pending.quote.fee, 6) }} USDT</b></div>
        <div class="kv">预计份数 / 最少收到<b>{{ fmt(pending.quote.shares, 4) }} / {{ fmt(pending.quote.minimum, 4) }}</b></div>
      </template>
      <template #footer>
        <div class="between">
          <button @click="pending = undefined">取消</button>
          <button :class="desk.live ? 'danger' : 'primary'" :disabled="busy || locked || remaining <= 1" @click="confirmOrder">{{ remaining > 1 ? '确认' + mode + '下单（' + remaining + ' 秒）' : '报价已过期' }}</button>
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
form label { margin-top:12px }
td { overflow-wrap:anywhere }
@media(max-width:1350px) {
  .overview { grid-template-columns: 1fr 1.25fr 1.5fr }
  .actions { grid-column:1/-1; justify-content:flex-start }
}
</style>
