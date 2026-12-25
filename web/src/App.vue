<script setup lang="ts">
import { ref, computed, onMounted, watch, defineAsyncComponent } from 'vue'
import {
  Activity,
  LayoutDashboard,
  SlidersHorizontal,
  ChartNoAxesCombined,
  ChartColumnBig,
  ScanSearch,
  ScanLine,
  Layers3,
  ChartPie,
  Bell,
  ShieldCheck,
  Database,
  LogOut,
  Pause,
  Play,
  ArrowRight,
  Monitor,
  LockKeyhole,
  RefreshCw,
} from 'lucide-vue-next'
import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'
import { ElMessage } from 'element-plus'
import {
  state,
  session,
  page,
  api,
  versions,
  refresh,
  healthy,
  fmt,
  pct,
  date,
  windowText,
  metrics,
  diagnosisVersion,
  comparisonVersion,
  dir,
  verdict,
  type Data,
} from './data'
import { useList, signalFilter } from './lists'
import PushHistory from './PushHistory.vue'
const pushHistory = ref<InstanceType<typeof PushHistory>>()
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'
import Report from './Report.vue'
import MarketChart from './MarketChart.vue'
import Strategies from './Strategies.vue'
import Research from './Research.vue'
import Diagnostics from './Diagnostics.vue'
import Operations from './Operations.vue'
// 资金图表包仅在打开报表时加载，避免影响实时监控首屏。
const Funds = defineAsyncComponent(() => import('./Funds.vue'))
const nav = [
  '实时监控',
  '策略管理',
  '历史回测',
  '信号与结算',
  '预测市场',
  '消息通知',
  '运行与告警',
  '数据源与日志',
  '策略报表',
  '策略诊断',
  '资金报表',
]
const icons = [
  LayoutDashboard,
  SlidersHorizontal,
  ChartNoAxesCombined,
  ScanLine,
  Layers3,
  Bell,
  ShieldCheck,
  Database,
  ChartColumnBig,
  ScanSearch,
  ChartPie,
]
const subtitles = [
  '查看最新行情、已收盘指标与策略信号',
  '管理独立版本、发布状态与通知参与方式',
  '按目标窗口回放历史行情与搜索条件参数',
  '按策略版本追踪真实运行记录',
  '币安钱包 · BTC 5 分钟涨跌 · 北京时间',
  '合并同窗口方向提示，跟踪通知与结算',
  '管理方向通知的延迟和频率',
  '查看行情连接、后台心跳和操作记录',
  '按当前启用版本统计实时命中和结算表现 · 北京时间',
  '用决策时的指标逐项核对涨跌条件 · BTCUSDT 5 分钟',
  '预测市场订单 · 按下单时间统计 · 北京时间 · 单位 USDT',
]
const password = ref(''),
  again = ref(''),
  loading = ref(false),
  err = ref('')
const vals = computed(() => state.value.current?.values || {})
const stream = computed(() => JSON.parse(state.value.info?.streamF || '{}'))
const fresh = computed(() => state.value.now - stream.value.now < 20000)
const rows = computed(() =>
  versions.value.filter(
    (v, i, a) =>
      v.active || (!a.some((x) => x.sid === v.sid && x.active) && a.findIndex((x) => x.sid === v.sid) === i),
  ),
)
const active = computed(() => rows.value.filter((v) => v.active).length)
/** 策略实时状态保留独立搜索和分页。 */
const live = useList(
  () => rows.value,
  (v) => v.rule.name + ' v' + v.rev + ' ' + status(v),
)
/** 最新信号展示同一窗口全部匹配项，搜索后也不截断。 */
const recentHits = useList(
  () => (state.value.latest ? JSON.parse(state.value.latest.hits) : []),
  (h) => h.name + ' v' + h.rev + ' ' + dir(h.direction),
)
const message = ref<Data>()
/** 通知链接只携带消息编号。登录后再从本机读取详情，兼容已打开的控制台。 */
async function openLink() {
  if (!session.logged || !state.value.policy) return
  const hash = window.location.hash
  const match = /^#message\/(\d{1,18})$/.exec(hash)
  if (!['#notifications', '#reports', '#diagnostics', '#compare', '#strategies', '#research', '#market', '#funds'].includes(hash) && !match) return
  if (hash === '#compare') comparisonVersion.value = versions.value.find(v => v.active && !v.rule.btc5K)?.id ||
    versions.value.find(v => !v.rule.btc5K)?.id || -1
  page.value = hash === '#funds' ? 10 : hash === '#market' ? 4 : hash === '#strategies' ? 1 : hash === '#reports' ? 8 : hash === '#diagnostics' ? 9 :
    hash === '#compare' || hash === '#research' ? 2 : 5
  message.value = undefined
  if (match) {
    const [item] = await api('messages?id=' + match[1])
    if (!session.logged || hash !== window.location.hash) return
    if (item) message.value = item
    else ElMessage.warning('未找到对应消息')
  }
  history.replaceState(null, '', location.pathname + location.search)
}
const hub = new HubConnectionBuilder()
  .withUrl('/live')
  .configureLogging(LogLevel.Error)
  .withAutomaticReconnect()
  .build()
/** 读取聚合状态；网络中断时保留最后一次有效快照并标明离线。 */
async function update() {
  if (!session.logged || loading.value) return
  loading.value = true
  const revision = state.value.trading?.revision
  try {
    const next = await api('state')
    // 轮询期间若用户刚调整名单，不让较早的响应覆盖已确认的开关状态。
    if (revision !== state.value.trading?.revision) next.trading = state.value.trading
    state.value = next
    err.value = ''
  } catch (e) {
    err.value = (e as Error).message
  } finally {
    loading.value = false
  }
}
/** 登录成功后启动 SignalR 和回退轮询。 */
async function connect() {
  await Promise.all([update(), refresh()])
  await openLink()
  if (hub.state === 'Disconnected') await hub.start().catch(() => {})
}
/** 只在首次使用时创建密码，服务器仅接受本机管理员。 */
async function login() {
  if (!session.ready && password.value !== again.value) return ElMessage.warning('两次密码不一致')
  await api('login', { password: password.value, create: !session.ready })
  password.value = again.value = ''
  session.ready = session.logged = true
  await connect()
}
/** 登出后中止实时连接并清除当前页数据。 */
async function logout() {
  await api('logout', {})
  await hub.stop()
  session.logged = false
  message.value = undefined
  signalFilter.value = undefined
  live.keyword = recentHits.keyword = ''
  state.value = {}
  versions.value = []
  page.value = 0
}
/** 单独暂停方向通知，按当前已保存配置切换。 */
async function pause() {
  await api('policy', { ...state.value.policy, paused: !state.value.policy.paused })
  await update()
}
/** 获取首次设置状态和已登录会话。 */
async function init() {
  try {
    Object.assign(session, await api('session'), { loaded: true })
    if (session.logged) await connect()
  } catch (e) {
    err.value = (e as Error).message
  }
}
/** 展示最近已完成决策中指定版本的命中方向。 */
function status(v: Data) {
  if (!v.active) return v.tested ? '待启用' : '待回测'
  const d = state.value.decision
  if (!d || d.target !== state.value.current?.target) return '等待收盘'
  const snapshot = JSON.parse(d.snapshot)
  if (snapshot.activeVersions && !snapshot.activeVersions.includes(v.id)) return '等待收盘'
  const hit = JSON.parse(d.hits).find((h: Data) => h.version === v.id)
  return hit
    ? dir(hit.direction)
    : snapshot.skipped.includes(v.rule.name)
      ? '数据不足'
      : '未命中'
}
onMounted(() => {
  window.addEventListener('hashchange', () => openLink().catch((e) => ElMessage.error(e.message)))
  hub.on('tick', update)
  init()
  window.setInterval(() => {
    if (hub.state !== 'Connected') update()
  }, 6000)
})
watch(page, () => window.scrollTo(0, 0))
</script>
<template>
  <div v-if="!session.logged" class="login">
    <form class="loginCard" @submit.prevent="login">
      <div class="brand">
        <div class="logo"><Activity /></div>
        <b>Signal Lab</b>
      </div>
      <h1>{{ session.loaded ? (session.ready ? '登录控制台' : '设置管理员密码') : '正在连接本机服务' }}</h1>
      <p>{{ session.ready ? 'BTC 预测实验室 · 本机管理员' : '首次使用请为本机管理员 admin 设置密码。' }}</p>
      <template v-if="session.loaded">
        <label>管理员<input value="admin" autocomplete="username" readonly /></label>
        <label
          >密码<input
            required
            type="password"
            minlength="10"
            maxlength="128"
            :autocomplete="session.ready ? 'current-password' : 'new-password'"
            placeholder="至少 10 个字符"
            v-model="password"
        /></label>
        <label v-if="!session.ready"
          >确认密码<input
            required
            type="password"
            autocomplete="new-password"
            placeholder="再次输入密码"
            v-model="again"
        /></label>
        <button class="primary">
          <LockKeyhole />{{ session.ready ? '登录' : '设置密码并进入' }}
        </button></template
      >
      <p v-if="err" class="down">{{ err }} <button type="button" @click="init">重试</button></p>
      <small><Monitor /> 仅本机访问　·　行情研究与通知</small>
    </form>
  </div>
  <template v-else-if="state.policy">
    <aside>
      <div class="brand">
        <div class="logo"><Activity /></div>
        <div><b>Signal Lab</b><small>BTC 预测实验室</small></div>
      </div>
      <template v-for="i in [0, 1, 9, 2, 3, 8, 4, 10, 5, 6, 7]" :key="i">
        <div class="group" v-if="i === 0 || i === 4">
          {{ i === 0 ? 'WORKSPACE　工作台' : 'OPERATIONS　运维' }}
        </div>
        <button class="nav" :class="{ active: page === i }" @click="page = i">
          <component :is="icons[i]" />{{ nav[i] }}<small v-if="i === 4">{{ state.trading?.live ? '实盘' : '模拟' }}</small>
        </button>
      </template>
      <footer>
        <i :class="{ online: healthy('worker') }"></i> {{ healthy('worker') ? '后台运行中' : '后台离线'
        }}<small>BTCUSDT · 5 分钟</small><small>北京时间 UTC+08:00</small>
      </footer>
    </aside>
    <main>
      <header class="between">
        <div class="flex"><b>BTCUSDT</b><span>永续合约 / 方向预测</span></div>
        <div class="flex">
          <button :class="state.trading?.live ? 'danger' : ''" @click="page = 4">
            {{ state.trading?.live ? '实盘' : '模拟' }} · {{ state.trading?.auto ? '自动下单中' : '自动已关' }}
          </button
          ><span>{{
            !state.desktop.native && !state.desktop.floating && !state.pushplus.enabled
              ? '所有通知已关闭'
              : state.policy.paused
                ? '方向通知已暂停'
                : '通知已启用'
          }}</span
          ><button :class="state.policy.paused ? 'primary' : 'danger'" @click="pause">
            <component :is="state.policy.paused ? Play : Pause" />{{
              state.policy.paused ? '恢复方向通知' : '暂停方向通知'
            }}</button
          ><button title="退出登录" @click="logout"><LogOut /></button>
        </div>
      </header>
      <div class="content">
        <div class="between">
          <div>
            <h1>{{ nav[page] }}</h1>
            <small>{{ subtitles[page] }}</small>
          </div>
          <button v-if="page === 0" @click="update">
            <RefreshCw />更新于 {{ date(state.now, true).slice(11) }}
          </button>
          <button v-if="page === 10" @click="page = 4"><Layers3 />预测市场</button>
        </div>
        <p v-if="err || !healthy('worker') || !fresh" class="notice alert">
          {{
            err ||
            (!healthy('worker')
              ? '行情后台离线，请运行启动脚本。'
              : '实时价格暂不可用，当前显示最后收盘行情。')
          }}
        </p>
        <template v-if="page === 0">
          <div v-if="!active" class="notice between">
            尚未启用策略。内置策略完成回测后，可手动选择参与预测和通知的版本。<button @click="page = 1">
              管理策略 <ArrowRight />
            </button>
          </div>
          <div class="stats">
            <div class="box">
              <small>BTC 永续价格 · USDT</small><strong>{{ fmt(fresh ? stream.price : vals.close) }}</strong
              ><span :class="vals.hour >= 0 ? 'up' : 'down'"
                >{{ vals.hour > 0 ? '+' : '' }}{{ fmt(vals.hour) }}%　最近 1 小时</span
              >
            </div>
            <div class="box">
              <small>当前市场状态</small
              ><strong
                >{{ vals.atr != null && vals.atr < 0.2 ? '低波动' : ''
                }}{{ state.current?.regime || '预热中' }}</strong
              ><span>ATR {{ fmt(vals.atr, 4) }}% · 5 分钟</span>
            </div>
            <div class="box">
              <small>当前预测窗口 · 北京时间</small
              ><strong>{{ state.current ? windowText(state.current.target).slice(6) : '—' }}</strong
              ><span>{{ state.decision?.reason || '等待收盘' }} · 永续代理</span>
            </div>
            <div class="box">
              <small>Windows 桌面通知</small
              ><strong :class="healthy('tray') ? 'up' : 'down'">{{
                healthy('tray') ? '托盘在线' : '托盘离线'
              }}</strong
              ><span>{{ active }} 个运行策略 · {{ state.queue }} 条待发</span>
            </div>
          </div>
          <div class="grid">
            <section class="card">
              <div class="between">
                <h3>BTC 5 分钟 K 线与布林带</h3>
                <small>仅已收盘</small>
              </div>
              <div class="flex legend">
                <span style="color: #c18825">━ 上轨</span><span class="up">━ 中轨</span
                ><span style="color: #8674c5">━ 下轨</span>
              </div>
              <MarketChart v-if="state.chart.length" :rows="state.chart" />
              <div v-else class="empty">等待首批收盘行情</div>
            </section>
            <section class="card">
              <div class="between">
                <h3>指标快照</h3>
                <small>{{ date(state.current?.target) }}</small>
              </div>
              <div class="kv" v-for="k in ['r', 'boll', 'rsi', 'atr', 'oi', 'spot15']">
                <span>{{ metrics[k] }}</span
                ><b
                  >{{ fmt(vals[k], k === 'atr' ? 4 : 2)
                  }}{{ ['atr', 'oi', 'spot15'].includes(k) && vals[k] != null ? '%' : '' }}</b
                >
              </div>
            </section>
          </div>
          <div class="grid">
            <section class="card">
              <div class="between">
                <h3>策略实时状态</h3>
                <SearchBox v-model="live.keyword" placeholder="策略名称或状态" />
                <button @click="page = 1">管理策略</button>
              </div>
              <table>
                <thead>
                  <tr>
                    <th>策略</th>
                    <th>历史准确率</th>
                    <th>样本</th>
                    <th>当前条件</th>
                    <th>诊断</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="v in live.rows" :key="v.id">
                    <td>{{ v.rule.name }}</td>
                    <td>
                      <b>{{ pct(v.tested?.accuracy) }}</b>
                    </td>
                    <td>{{ v.tested?.n ?? '—' }}</td>
                    <td>
                      <span
                        class="pill"
                        :class="{
                          ok: status(v) === '涨',
                          warn: status(v) === '双向冲突',
                          bad: status(v) === '跌',
                        }"
                        >{{ status(v) }}</span
                      >
                    </td>
                    <td><button @click="diagnosisVersion = v.id; page = 9">查看</button></td>
                  </tr>
                </tbody>
              </table>
              <div v-if="!live.rows.length" class="empty">没有匹配的策略</div>
              <Pager compact :info="live.pager" />
            </section>
            <section class="card">
              <div class="between">
                <h3>最新信号</h3>
                <span class="pill">永续代理</span>
              </div>
              <template v-if="state.latest"
                ><h2>{{ windowText(state.latest.target) }}</h2>
                <div class="filters">
                  <SearchBox v-model="recentHits.keyword" placeholder="查询策略或方向" />
                </div>
                <div v-for="h in recentHits.all" :key="h.version" class="kv">
                  {{ h.name }} v{{ h.rev }} <small v-if="h.r2">{{ h.r2.primary }}</small>
                  <b>{{ dir(h.direction) }}<template v-if="state.latest.outcome != null"> · {{ verdict(h.direction, state.latest.outcome, h.kCode) }}</template></b>
                </div>
                <small v-if="!recentHits.all.length">没有匹配的策略</small>
                <p>{{ state.latest.reason }} · {{ dir(state.latest.outcome) }}</p></template
              >
              <div v-else class="empty">
                <ScanLine />
                <p>暂无实时信号</p>
                <small>{{ active ? '下一次收盘后自动检查策略' : '启用策略后开始记录' }}</small>
              </div>
              <div class="flex">
                <button @click="page = 3">信号明细</button><button @click="page = 5">通知记录</button>
              </div>
            </section>
          </div>
          <small
            >策略统计使用永续 K 线方向，实盘结算请查看预测市场订单。图表由
            <a href="https://www.tradingview.com/lightweight-charts/" rel="noreferrer" target="_blank"
              >TradingView Lightweight Charts</a
            >
            提供。</small
          >
        </template>
        <Strategies v-else-if="page === 1" /><Research v-else-if="page === 2" /><Report
          v-else-if="page === 8"
        /><Diagnostics v-else-if="page === 9" /><Funds v-else-if="page === 10" /><Operations v-else :key="page" />
      </div>
    </main>
    <el-dialog :model-value="!!message" @close="message = undefined" title="消息详情" width="540px">
      <template v-if="message">
        <h3>{{ message.title }}</h3>
        <small>{{ date(message.created, true) }} · 北京时间</small>
        <p class="message" style="margin: 18px 0">{{ message.body }}</p>
        <div v-if="message.native_status" class="kv">
          Windows 系统通知<b>{{ message.native_result || '正在投递' }}</b>
        </div>
        <div v-if="message.floating_status" class="kv">
          桌面悬浮窗<b>{{ message.floating_result || '正在投递' }}</b>
        </div>
        <div v-if="message.pushplus_status" class="kv">
          微信推送<b>{{ message.pushplus_result || '正在投递' }}</b>
          <button @click="pushHistory?.open(message)">投递详情</button>
        </div>
      </template>
    </el-dialog>
    <PushHistory ref="pushHistory" />
  </template>
  <div v-else class="login">
    {{ err || '正在读取历史数据…' }}<button v-if="err" @click="init">重新连接</button>
  </div>
</template>
