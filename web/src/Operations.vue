<script setup lang="ts">
import { computed, ref, onMounted, onUnmounted, nextTick } from 'vue'
import { ElMessage } from 'element-plus'
import { Save, Plus } from 'lucide-vue-next'
import Desktop from './Desktop.vue'
import PushPlus from './PushPlus.vue'
import PushHistory from './PushHistory.vue'
import Trading from './Trading.vue'
import RemoteList from './RemoteList.vue'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'
import { useList } from './lists'
import {
  api,
  state,
  page,
  versions,
  date,
  dir,
  verdict,
  windowText,
  healthy,
  fmt,
  pct,
  metrics,
  r2Groups,
  r2Levels,
  type Data,
} from './data'
const p = ref<Data>({
  ...structuredClone(JSON.parse(JSON.stringify(state.value.policy))),
  combos: state.value.policy.combos?.map((x: number[]) => [...x]) ?? [],
})
const unique = computed(() =>
  versions.value.filter(
    (v, i, a) =>
      v.rule.r2?.delivery !== 'LOG_ONLY' && (v.active || (!a.some((x) => x.sid === v.sid && x.active) && a.findIndex((x) => x.sid === v.sid) === i)),
  ),
)
const stats = ref<Data[]>([]),
  detail = ref<Data>()
const messages = ref<InstanceType<typeof RemoteList>>()
const history = ref<InstanceType<typeof PushHistory>>()
/** 组合编辑始终使用原数组下标，筛选、翻页后删除和编辑仍作用于正确的组。 */
const groups = useList(
  () => p.value.combos.map((ids: number[], index: number) => ({ index, ids })),
  (g) =>
    '组合 ' +
    (g.index + 1) +
    ' ' +
    unique.value
      .filter((v) => g.ids.includes(v.sid))
      .map((v) => v.rule.name)
      .join(' '),
  5,
)
/** 添加空组后定位到末页，不会被原来的关键词隐藏。 */
async function addGroup() {
  groups.keyword = ''
  p.value.combos.push([])
  await nextTick()
  groups.pager.page = Math.ceil(groups.all.length / groups.pager.size)
}
const cards = useList(
  () => stats.value,
  (s) => s.name + ' v' + s.rev,
  5,
)
const delivery: Record<string, string> = {
  queued: '排队中',
  leased: '投递中',
  retrying: '等待重试',
  unknown: '受理状态未知',
  delivered: '平台投递成功',
  rejected: '平台投递失败',
  expired: '已过期',
  skipped: '已跳过',
  submitted: '已提交',
  partial: '部分成功',
  failed: '失败',
}
const kinds: Record<string, string> = { signal: '预测', settle: '结算', test: '测试', health: '健康告警' }
/** 只提交当前编辑的参数，保留顶部按钮最新的暂停状态。 */
async function save() {
  await api('policy', { ...p.value, paused: state.value.policy.paused })
  state.value = await api('state')
  ElMessage.success('配置已保存')
}
/** 区分旧版记录、未选中的通道和已实际执行的投递。 */
function channelStatus(r: Data, channel: 'native' | 'floating' | 'pushplus') {
  const status = r[channel + '_status']
  if (!status) return '—'
  if (channel === 'pushplus' && status === 'submitted') return 'PushPlus 已受理'
  if (status === 'submitted') return channel === 'native' ? '已提交 Windows' : '已显示'
  return delivery[status] || status
}
/** 概览保留已停用版本的记录，报表单独展示当前启用版本。 */
let timer = 0,
  ticket = 0
async function updateStats() {
  const current = ++ticket
  const values = await api('statistics')
  if (ticket === current) stats.value = values
}
onMounted(() => {
  if (page.value === 3) {
    updateStats()
    timer = window.setInterval(updateStats, 15000)
  }
})
onUnmounted(() => {
  ticket++
  clearInterval(timer)
})
/** 窗口内仅展示符合版本和判定条件的命中，其余信息仍保留在决策快照中。 */
function hits(s: Data, filter: Data): Data[] {
  const results: Record<string, string> = {
    win: '正确',
    loss: '错误',
    tie: '平盘',
    pending: '待结算',
    conflict: '冲突',
  }
  return (JSON.parse(s.hits) as Data[]).filter(
    (h) =>
      (!filter.version || h.version === filter.version) &&
      (!filter.status || verdict(h.direction, s.outcome, h.kCode) === results[filter.status]),
  )
}
/** 解析最新快照，缺失指标显示为不可用。 */
const snapshot = computed(() => (detail.value ? JSON.parse(detail.value.snapshot) : null))
const kValues = computed(() => snapshot.value?.frame.values)
const kLevels: Record<string, string> = {
  NONE: '未触发', LOG_ONLY: '仅记录', READY: '参与通知', REPLAY: '补数仅记录', CONFLICT: '方向冲突',
}
function signalText(d: number | null) {
  return d == null ? '不可用' : d === 0 ? '未触发' : dir(d)
}
</script>
<template>
  <template v-if="page === 3">
    <section class="card" v-if="stats.length">
      <div class="between">
        <h3>各版本实时正确率 · 永续代理</h3>
        <SearchBox v-model="cards.keyword" placeholder="查询策略或版本" />
        <button @click="page = 8">查看策略报表</button>
      </div>
      <div class="signal-cards">
        <div class="box" v-for="s in cards.rows" :key="s.version_id">
          <b>{{ s.name }} v{{ s.rev }}</b>
          <strong>{{ s.n ? pct(s.wins / s.n) : '—' }}</strong
          ><small
            >{{ s.wins }} / {{ s.n }} · 错误 {{ s.losses }} · 待结算 {{ s.pending }} · 冲突
            {{ s.conflicts }}<template v-if="s.ties"> · 单列平盘 {{ s.ties }}</template></small
          >
        </div>
      </div>
      <small v-if="!cards.rows.length">没有匹配的版本</small>
      <Pager :info="cards.pager" />
    </section>
    <section class="card" id="signal-windows">
      <h3>逐窗口信号</h3>
      <RemoteList source="signals" :interval="5000" v-slot="{ rows, filter }">
        <table>
          <thead>
            <tr>
              <th>预测窗口</th>
              <th>命中策略 / 结果</th>
              <th>实际走势</th>
              <th>通知决策</th>
              <th>详情</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="s in rows" :key="s.target">
              <td>{{ windowText(s.target) }}</td>
              <td>
                <div
                  v-for="h in hits(s, filter)"
                  :key="h.version"
                  :style="{ fontWeight: filter.version === h.version ? 700 : 400 }"
                >
                  {{ h.name }} v{{ h.rev }} · {{ dir(h.direction) }} · {{ verdict(h.direction, s.outcome, h.kCode) }}
                  <small v-if="h.r2">主来源 {{ r2Groups[h.r2.primary] }} · {{ h.r2.groups.join(' / ') }}</small>
                </div>
              </td>
              <td>{{ dir(s.outcome) }}</td>
              <td>{{ s.reason }}<small v-if="JSON.parse(s.snapshot).r2">BTC5-R2 · {{ r2Levels[JSON.parse(s.snapshot).r2.level] }}</small></td>
              <td><button @click="detail = s">查看快照</button></td>
            </tr>
          </tbody>
        </table>
      </RemoteList>
    </section>
    <el-dialog :model-value="!!detail" @close="detail = undefined" title="决策快照 · 永续代理" width="600px">
      <template v-if="detail"
        ><p>
          {{ windowText(detail.target) }} · {{ snapshot.frame.regime }} · 决策延迟
          {{ detail.decided - detail.target }} ms
        </p>
        <p>
          目标开盘 {{ fmt(detail.open_price) }}　目标收盘 {{ fmt(detail.close_price) }}　{{
            dir(detail.outcome)
          }}
        </p>
        <p>结算来源 · BTCUSDT 永续代理　通知队列 · {{ delivery[detail.queue_status] || '未入队' }}</p>
        <p class="message">{{ detail.body }}</p>
        <template v-if="snapshot.btc5K">
          <h4>BTC5-K · {{ kLevels[snapshot.btc5K.level] }}</h4>
          <div v-for="s in snapshot.btc5K.signals" :key="s.code" class="kv">
            <b>{{ s.code === 'FIRST_K' ? 'K1' : s.code }} · {{ signalText(s.direction) }}</b>
            <span>{{ s.reason || detail.reason }}</span>
          </div>
          <p>BACK {{ signalText(kValues.BACK) }} · A（R15）{{ signalText(kValues.R15) }} · B（EDGE）{{ signalText(kValues.EDGE) }}</p>
          <p>上期 K {{ signalText(kValues.prevK) }} · 本期 K {{ signalText(kValues.K) }} · 首次 K1 {{ signalText(kValues.FIRST_K) }}</p>
          <div class="kv"><span>前 12 根下界 / 上界</span><b>{{ fmt(kValues.channelLow) }} / {{ fmt(kValues.channelHigh) }}</b></div>
          <div class="kv"><span>15 分钟价差 / ATR14（USDT）</span><b>{{ fmt(kValues.delta15) }} / {{ fmt(kValues.atr14, 4) }}</b></div>
          <div class="kv"><span>%B / RSI6</span><b>{{ fmt(kValues.percentB, 6) }} / {{ fmt(kValues.rsi6, 4) }}</b></div>
          <div class="kv"><span>报价成交额倍率</span><b>{{ fmt(kValues.volumeMultiple, 4) }}</b></div>
        </template>
        <template v-if="snapshot.r2">
          <h4>BTC5-R2 · {{ r2Levels[snapshot.r2.level] }}</h4>
          <div v-for="s in snapshot.r2.signals" :key="s.code" class="kv">
            <b>{{ s.code }} · {{ s.direction == null ? '数据异常' : s.direction ? dir(s.direction) : '未触发' }}</b>
            <span>{{ s.groups.join(' / ') || '—' }}</span>
          </div>
        </template>
        <div class="kv" v-for="(name, k) in metrics">
          <span>{{ name }}</span
          ><b>{{ fmt(snapshot.frame.values[k], 4) }}</b>
        </div>
        <p v-if="snapshot.skipped.length">缺少数据而跳过 {{ snapshot.skipped.join('、') }}</p></template
      ></el-dialog
    >
  </template>
  <Trading v-if="page === 4" />
  <template v-if="page === 5">
    <Desktop @tested="messages?.search()" />
    <PushPlus @tested="messages?.search()" />
    <section class="card">
      <h3>信号触发规则</h3>
      <div class="flex wrap">
        <label
          >触发方式<select v-model="p.mode">
            <option value="count">达到同向数量</option>
            <option value="combo">匹配指定组合</option>
            <option value="either">同向数量或组合任一满足</option>
          </select></label
        >
        <label v-if="p.mode !== 'combo'"
          >最少同向策略数<input type="number" v-model.number="p.minimum" min="1"
        /></label>
        <label><input type="checkbox" v-model="p.settle" /> 原预测结算后通知</label>
        <label><input type="checkbox" v-model="p.alerts" /> 运行异常告警</label>
      </div>
      <template v-if="p.mode !== 'count'"
        ><h4>指定同向组合</h4>
        <div class="filters">
          <SearchBox v-model="groups.keyword" placeholder="查询组合编号或策略名称" />
          <button @click="addGroup"><Plus />添加组合</button>
        </div>
        <div class="flex condition" v-for="{ index: i } in groups.rows" :key="i">
          <span>组合 {{ Number(i) + 1 }}</span
          ><el-select
            style="width: 70%"
            filterable
            multiple
            v-model="p.combos[i]"
            placeholder="选择至少两个策略"
          >
            <el-option
              v-for="v in unique"
              :label="
                v.rule.name +
                (versions.some((x) => x.sid === v.sid && x.active && x.notify) ? '' : '（未参与）')
              "
              :value="v.sid"
          /></el-select>
          <button @click="p.combos.splice(i, 1)">移除</button>
        </div>
        <small v-if="!groups.rows.length">没有匹配的组合</small>
        <Pager :info="groups.pager"
      /></template>
      <p class="hint">
        同一组内需要全部同向，不同组满足任一组即可。只有启用并参与通知的策略计票。V2 和 S3 同窗合计一票，同一组合只能选其一。
        涉及 BTC5-R2 提醒的方向冲突只记录，其他策略仍按原规则发送冲突提醒。
        BTC5-K 同向合并，出现反向时只记录 BTC5-K 信号，已有策略照常判断。
      </p>
      <button class="primary" @click="save"><Save />保存触发规则</button>
    </section>
    <section class="card">
      <h3>消息记录</h3>
      <RemoteList source="messages" ref="messages" :interval="5000" v-slot="{ rows }">
        <table>
          <thead>
            <tr>
              <th>时间</th>
              <th>类型</th>
              <th>通知内容</th>
              <th>系统通知</th>
              <th>悬浮窗</th>
              <th>微信推送</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in rows" :key="r.id">
              <td>{{ date(r.created, true) }}</td>
              <td>{{ kinds[r.kind] }}</td>
              <td>
                <b>{{ r.title }}</b
                ><small class="message">{{ r.body }}</small>
              </td>
              <td v-if="!r.native_status && !r.floating_status && !r.pushplus_status" colspan="3">
                旧版气泡 · {{ delivery[r.status] }}<small v-if="r.status === 'failed'">{{ r.result }}</small>
              </td>
              <template v-else>
                <td v-for="channel in ['native', 'floating', 'pushplus'] as const" :key="channel">
                  <span
                    :class="{
                      up: ['submitted', 'delivered'].includes(r[channel + '_status']),
                      down: ['failed', 'rejected'].includes(r[channel + '_status']),
                      uncertain: ['unknown', 'retrying'].includes(r[channel + '_status']),
                    }"
                    >{{ channelStatus(r, channel) }}</span
                  >
                  <small v-if="r[channel + '_attempts']">尝试 {{ r[channel + '_attempts'] }} 次</small>
                  <small v-if="!['submitted','delivered','leased'].includes(r[channel + '_status'])">{{ r[channel + '_result'] }}</small>
                  <template v-if="channel === 'pushplus' && r.pushplus_status">
                    <small v-if="['queued','retrying'].includes(r.pushplus_status) && r.pushplus_next">
                      下次尝试 {{ date(r.pushplus_next, true).slice(11) }}
                    </small>
                    <small v-if="r.pushplus_status === 'submitted' && (r.pushplus_check || r.pushplus_result?.includes('查询'))">
                      {{ r.pushplus_result }}
                    </small>
                    <button class="push-link" @click="history?.open(r)">投递详情</button>
                  </template>
                </td>
              </template>
            </tr>
          </tbody>
        </table>
      </RemoteList>
      <p class="hint">
        状态可匹配整条消息或其中一种投递方式。“—”表示未使用该方式。系统通知受 Windows
        通知权限和勿扰设置影响。PushPlus 受理后异步投递，平台回执无法确认微信是否已读。
      </p>
      <PushHistory ref="history" />
    </section>
  </template>
  <section v-if="page === 6" class="card">
    <div class="between">
      <h3>时间与频率</h3>
      <span class="pill" :class="state.policy.paused ? 'warn' : 'ok'">{{
        !state.desktop.native && !state.desktop.floating && !state.pushplus.enabled
          ? '所有通知已关闭'
          : state.policy.paused
            ? '方向通知已暂停'
            : '通知已启用'
      }}</span>
    </div>
    <div class="grid3">
      <label>行情最大延迟（1–60 秒）<input v-model.number="p.maxAge" type="number" min="1" max="60" /></label>
      <label>信号有效期（1–300 秒）<input v-model.number="p.ttl" type="number" min="1" max="300" /></label>
      <label
        >每日方向通知上限（0 不限）<input v-model.number="p.daily" type="number" min="0" max="288"
      /></label>
      <label>桌面失败重试（0–8 次）<input type="number" v-model.number="p.retries" min="0" max="8" /></label>
      <label>通知冷却（秒）<input type="number" min="0" max="86400" v-model.number="p.cooldown" /></label>
    </div>
    <p class="hint">
      暂停仅阻止新的方向通知，行情、结算和健康告警继续运行。按北京时间零点重置每日上限，不补发过期预测。数据库长期保留历史记录。
    </p>
    <button class="primary" @click="save"><Save />保存设置</button>
  </section>
  <template v-if="page === 7">
    <section class="card">
      <h3>采集与服务</h3>
      <div class="grid3">
        <div class="box" v-for="k in ['F', 'S']">
          <b>币安 {{ k === 'F' ? 'USDⓈ-M 永续' : '现货' }} WebSocket</b
          ><strong>{{
            state.now - JSON.parse(state.info['stream' + k] || '{}').now < 20000 ? '在线' : '等待数据'
          }}</strong
          ><small>最后更新 {{ date(JSON.parse(state.info['stream' + k] || '{}').now, true) }}</small>
        </div>
        <div class="box">
          <b>本地 MySQL {{ state.mysql }}</b
          ><strong>{{ fmt(state.range.n, 0) }} 根</strong
          ><small>永续历史从 {{ date(state.range.first, true) }}</small>
        </div>
        <div v-for="k in ['worker', 'tray']" class="box">
          <b>{{ k === 'worker' ? '行情 Worker' : 'Windows 托盘' }}</b
          ><strong>{{ healthy(k) ? '运行中' : '离线' }}</strong
          ><small>心跳 {{ date(+state.info[k], true) }}</small>
        </div>
        <div class="box">
          <b>交易所校时 · 待发 {{ state.queue }} 条</b><strong>{{ state.info.clock ?? '—' }} ms</strong
          ><small
            >最新决策延迟
            {{ state.decision ? state.decision.decided - state.decision.target : '—' }} ms</small
          >
        </div>
      </div>
    </section>
    <section class="card">
      <h3>运行与操作日志</h3>
      <RemoteList source="logs" :interval="5000" v-slot="{ rows }">
        <table>
          <thead>
            <tr>
              <th>北京时间</th>
              <th>分类</th>
              <th>事件</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in rows" :key="r.id">
              <td>{{ date(r.ts, true) }}</td>
              <td>{{ r.category }}</td>
              <td>{{ r.detail }}</td>
            </tr>
          </tbody>
        </table></RemoteList
      >
    </section>
  </template>
</template>
<style scoped>
.uncertain { color: #98600c; }
.push-link { border: 0; padding: 3px 0; background: transparent; color: var(--main); font-size: 12px; }
.push-link:hover { text-decoration: underline; }
</style>
