<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Plus, Download } from 'lucide-vue-next'
import { useList } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'
import TreeEditor from './TreeEditor.vue'
import {
  api,
  state,
  setAutoOrder,
  versions,
  label,
  kRules,
  r2Groups,
  r2Levels,
  metrics,
  compareVersion,
  draft,
  pct,
  refresh,
  regimes,
  page,
  selectedRun,
  download,
  type Data,
  type Rule,
} from './data'
const editor = ref(false),
  details = ref<Data>(),
  editing = ref(0),
  rule = ref<Rule>(),
  history = ref(false)
const rows = computed(() =>
  versions.value.filter((v, i, a) => history.value || v.active || a.findIndex((x) => x.sid === v.sid) === i),
)
const stage = ref(''),
  market = ref(''),
  notifyFilter = ref(''),
  orderFilter = ref(''),
  saving = ref(0)
const trading = computed(() => state.value.trading)
const follows = (v: Data) => v.active && (trading.value?.versions?.includes(v.id) ?? v.autoOrder)
onMounted(refresh)
/** 按当前生效状态、行情和通知资格筛选，旧版本可单独展开。 */
const list = useList(
  () =>
    rows.value.filter(
      (v) =>
        (!stage.value || stage.value === (v.active ? 'active' : v.tested ? 'tested' : 'draft')) &&
        (!market.value || market.value === v.rule.regime) &&
        (!notifyFilter.value || v.notify === (notifyFilter.value === 'yes')) &&
        (!orderFilter.value || follows(v) === (orderFilter.value === 'yes')),
    ),
  (v) => [label(v), v.rule.btc5K?.ruleSet, v.rule.btc5K?.code].join(' '),
)
watch([stage, market, notifyFilter, orderFilter, history], list.first)
/** 回到默认的当前版本列表。 */
function reset() {
  stage.value = market.value = notifyFilter.value = orderFilter.value = list.keyword = ''
  history.value = false
  list.first()
}
/** 展开规则副本，关闭编辑器不会影响正在运行的版本。 */
function edit(v?: Data, copy = false) {
  editing.value = copy ? 0 : v?.sid || 0
  const group = (op: string, value: number) => ({
    op: 'all',
    key: '',
    value: 0,
    children: [{ key: 'r', op, value }],
  })
  rule.value = v
    ? JSON.parse(JSON.stringify(v.rule))
    : { name: '', regime: '全部', up: group('<', 0.5), down: group('>', 2) }
  if (copy) rule.value!.name += ' 副本'
  editor.value = true
}
/** 写入新版本，旧版成绩和生效状态保持不变。 */
async function save() {
  await draft(editing.value, rule.value!)
  editor.value = false
}
/** 切换参与通知或发布版本，替换正在运行的版本需要用户明确选择。 */
async function toggle(v: Data, active: boolean | null, notify: boolean | null) {
  if (active && versions.value.some((x) => x.sid === v.sid && x.active)) {
    const ok = await ElMessageBox.confirm('原版本将停止运行并移出自动下单名单。新版本需单独开启自动下单。', '切换运行版本').then(
      () => true,
      () => false,
    )
    if (!ok) return
  }
  state.value.trading = await api('strategies/' + v.id + '/switch', { active, notify })
  await refresh()
  ElMessage.success('已更新')
}
/** 启用时按当前模式提示。实盘总开关运行中需要明确确认新增的真实下单额度。 */
async function follow(v: Data, enabled: boolean) {
  if (saving.value) return
  const s = trading.value
  saving.value = v.id
  try {
    let confirm = ''
    if (enabled && s.live && s.auto) {
      confirm = '加入实盘自动下单'
      const text = label(v) + ' 将从下一期起每次命中独立使用 ' + s.amount +
        ' USDT 真实资金。请输入“' + confirm + '”。'
      try {
        await ElMessageBox.prompt(text, confirm, {
          type: 'warning', closeOnClickModal: false, confirmButtonText: confirm, cancelButtonText: '取消',
          inputValidator: value => value === confirm || '确认文字不匹配',
        })
      } catch { return }
    }
    const badge = await setAutoOrder(v.id, enabled, s.revision, confirm)
    ElMessage.success(enabled
      ? badge.auto ? '已加入，下一期开始自动下单' : '已加入名单，请在预测市场开启自动下单'
      : s.auto && !badge.auto ? '名单已空，自动下单已停止' : '已移出自动下单名单')
  } catch (e) {
    ElMessage.error((e as Error).message)
    await Promise.all([refresh(), api('state').then(data => state.value = data)])
  } finally { saving.value = 0 }
}
/** 打开所选版本的回测配置。 */
function run(v: Data) {
  selectedRun.value = v.id
  page.value = 2
}
</script>
<template>
  <section class="card">
    <div class="between">
      <h3>
        策略版本 <small>{{ versions.filter((v) => v.active).length }} 个运行中</small>
      </h3>
      <div class="flex">
        <button @click="page = 4">预测市场 · 已选 {{ trading?.versions?.length ?? 0 }} 项</button>
        <label><input type="checkbox" v-model="history" /> 显示旧版本</label>
        <button @click="download('策略配置.json', JSON.stringify(versions, null, 2))">
          <Download />导出配置</button
        ><button class="primary" @click="edit()"><Plus />新建策略</button>
      </div>
    </div>
    <div class="filters">
      <SearchBox v-model="list.keyword" placeholder="查询策略名称或版本" />
      <select aria-label="策略状态" v-model="stage">
        <option value="">全部状态</option>
        <option value="active">运行中</option>
        <option value="tested">已回测</option>
        <option value="draft">草稿</option>
      </select>
      <select aria-label="适用行情" v-model="market">
        <option value="">不限行情</option>
        <option v-for="r in regimes" :value="r">{{ r === '全部' ? '适用全部行情' : r }}</option>
      </select>
      <select aria-label="参与通知" v-model="notifyFilter">
        <option value="">全部通知设置</option>
        <option value="yes">参与通知</option>
        <option value="no">不参与通知</option>
      </select>
      <select aria-label="自动下单筛选" v-model="orderFilter">
        <option value="">全部下单设置</option>
        <option value="yes">参与自动下单</option>
        <option value="no">不参与自动下单</option>
      </select>
      <button @click="reset">重置</button>
    </div>
    <table>
      <thead>
        <tr>
          <th>名称 / 版本</th>
          <th>适用行情</th>
          <th>回测准确率</th>
          <th>样本</th>
          <th>状态</th>
          <th>参与通知</th>
          <th>自动下单</th>
          <th>操作</th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="v in list.rows" :key="v.id">
          <td>
            <b>{{ label(v) }}</b>
            <small v-if="v.rule.r2">BTC5-R2 · {{ v.rule.r2.delivery === 'LOG_ONLY' ? '通知静默' : r2Levels[v.rule.r2.delivery] }}</small>
            <small v-if="v.rule.btc5K">BTC5-K · {{ v.rule.btc5K.code }}</small>
          </td>
          <td>{{ v.rule.regime }}</td>
          <td>{{ pct(v.tested?.accuracy) }}</td>
          <td>{{ v.tested?.n ?? '—' }}</td>
          <td>
            <span class="pill" :class="{ ok: v.active }">{{
              v.active ? '运行中' : v.tested ? '已回测' : '草稿'
            }}</span>
          </td>
          <td><span v-if="v.rule.r2?.delivery === 'LOG_ONLY'" class="pill">静默</span>
            <el-switch v-else :model-value="v.notify" :aria-label="v.rule.name+' 参与通知'" @change="toggle(v, null, !v.notify)" /></td>
          <td :title="v.active ? '同步到预测市场的自动下单名单' : '请先启用该策略版本'">
            <el-switch :model-value="follows(v)" :aria-label="label(v) + ' 自动下单'"
              :loading="saving === v.id" :disabled="!v.active || !!saving || !trading?.revision"
              @change="follow(v, !!$event)" />
          </td>
          <td>
            <div class="flex">
              <button v-if="v.rule.r2 || v.rule.btc5K" @click="details = v">规则</button>
              <button v-else @click="edit(v)">编辑</button><button v-if="!v.rule.btc5K" @click="edit(v, true)" :title="v.rule.r2 ? '复制为独立普通策略，不继承等级分流' : ''">复制</button
              ><button @click="run(v)">回测</button
              ><button
                :class="v.active ? 'danger' : 'primary'"
                :disabled="!v.tested"
                @click="toggle(v, !v.active, null)"
              >
                {{ v.active ? '停用' : '启用' }}
              </button>
            </div>
          </td>
        </tr>
      </tbody>
    </table>
    <div v-if="!list.rows.length" class="empty">没有匹配的策略版本</div>
    <Pager :info="list.pager" />
    <p class="hint">
      编辑会创建新草稿，正在运行的版本继续生效。每个策略只能启用一个版本，通知开关在同一策略的所有版本间共享。
      BTC5-R2 需分别启用。V2 与 S3 同向只计一票，优先重点提醒。S4 始终静默。复制会创建独立的普通策略。
      所有运行中的策略都能独立加入自动下单名单，包含 BTC5-K 和 S4。总开关在预测市场。停用或换版会移除原版本。
    </p>
  </section>
  <el-dialog :model-value="!!details" @close="details=undefined" :title="(details?.rule.btc5K ? 'BTC5-K' : 'BTC5-R2') + ' · 固定规则'" width="min(920px,92vw)" destroy-on-close>
    <template v-if="details?.rule.btc5K">
      <h3>{{ label(details) }} · {{ details.rule.btc5K.code }}</h3>
      <p>{{ kRules[details.rule.btc5K.code] }}</p>
      <template v-if="['FIRST_K','K'].includes(details.rule.btc5K.code)">
        <p>区间收回（BACK） · {{ kRules.BACK }}</p>
        <p>A 确认（R15） · {{ kRules.R15 }}</p>
        <p>B 确认（EDGE） · 布林带 %B ≤ 0.10 且 RSI6 ≤ 30 看涨，%B ≥ 0.90 且 RSI6 ≥ 70 看跌。带宽为零时跳过。</p>
        <p v-if="details.rule.btc5K.code === 'FIRST_K'">{{ kRules.K }} 只启用 K1 也会计算全部依赖项。</p>
      </template>
      <p class="hint">使用连续 21 根已收盘 BTCUSDT 永续 5 分钟 K 线，预测下一根方向。平盘单列。成交额仅用于 RUN3_Q。</p>
    </template>
    <template v-else-if="details">
      <div class="between"><h3>{{ label(details) }}</h3><span class="pill ok">通知 · {{ r2Levels[details.rule.r2.delivery] }}</span></div>
      <p>组内条件全部满足，组间任一命中即可。按下表顺序选取主来源，同时保存全部命中组。</p>
      <table>
        <thead><tr><th>条件组</th><th>预测上涨</th><th>预测下跌</th></tr></thead>
        <tbody><tr v-for="(g,i) in details.rule.r2.anyOf" :key="g">
          <td><b>{{ r2Groups[g] }}</b><small>{{ g }}</small></td>
          <td v-for="side in ['up','down']" :key="side">
            <div v-for="(c,j) in details.rule[side].children[i].children" :key="j">{{ metrics[c.key] }} {{ c.op }} {{ c.value }}</div>
          </td>
        </tr></tbody>
      </table>
      <p class="hint">百分数 0.2 表示 0.2%。单独运行 V2 只要求永续行情。联合运行 S3 或 S4 时要求同一时段现货已收盘。</p>
      <button class="primary" @click="compareVersion(details.id)">对比该版本参数</button>
    </template>
  </el-dialog>
  <el-dialog
    v-model="editor"
    :title="editing ? '编辑策略 · 保存为新版本' : '新建策略'"
    width="880px"
    top="5vh"
    destroy-on-close
  >
    <template v-if="rule"
      ><div class="flex">
        <input placeholder="策略名称" maxlength="64" v-model.trim="rule.name" style="flex: 1" /><select
          v-model="rule.regime"
        >
          <option v-for="r in regimes">{{ r }}</option>
        </select>
      </div>
      <h4 class="up">预测上涨</h4>
      <TreeEditor :level="0" :tree="rule.up" />
      <h4 class="down">预测下跌</h4>
      <TreeEditor :level="0" :tree="rule.down" />
      <p class="hint">
        周期为 5 分钟，百分比 0.2 表示 0.2%。区间包含两个端点。数据不足时跳过依赖该指标的策略。
      </p></template
    >
    <template #footer
      ><button @click="editor = false">取消</button>
      <button class="primary" @click="save">保存草稿</button></template
    >
  </el-dialog>
</template>
