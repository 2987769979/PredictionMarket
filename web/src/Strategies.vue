<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Plus, Download } from 'lucide-vue-next'
import { useList } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'
import TreeEditor from './TreeEditor.vue'
import {
  api,
  versions,
  label,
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
  notifyFilter = ref('')
/** 按当前生效状态、行情和通知资格筛选，旧版本可单独展开。 */
const list = useList(
  () =>
    rows.value.filter(
      (v) =>
        (!stage.value || stage.value === (v.active ? 'active' : v.tested ? 'tested' : 'draft')) &&
        (!market.value || market.value === v.rule.regime) &&
        (!notifyFilter.value || v.notify === (notifyFilter.value === 'yes')),
    ),
  label,
)
watch([stage, market, notifyFilter, history], list.first)
/** 回到默认的当前版本列表。 */
function reset() {
  stage.value = market.value = notifyFilter.value = list.keyword = ''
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
    const ok = await ElMessageBox.confirm('发布该版本后，同一策略原有版本会停止运行。', '切换运行版本').then(
      () => true,
      () => false,
    )
    if (!ok) return
  }
  await api('strategies/' + v.id + '/switch', { active, notify })
  await refresh()
  ElMessage.success('已更新')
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
          <th>操作</th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="v in list.rows" :key="v.id">
          <td>
            <b>{{ label(v) }}</b>
            <small v-if="v.rule.r2">BTC5-R2 · {{ r2Levels[v.rule.r2.delivery] }}</small>
          </td>
          <td>{{ v.rule.regime }}</td>
          <td>{{ pct(v.tested?.accuracy) }}</td>
          <td>{{ v.tested?.n ?? '—' }}</td>
          <td>
            <span class="pill" :class="{ ok: v.active }">{{
              v.active ? '运行中' : v.tested ? '已回测' : '草稿'
            }}</span>
          </td>
          <td><span v-if="v.rule.r2?.delivery === 'LOG_ONLY'" class="pill">仅记录</span>
            <el-switch v-else :model-value="v.notify" :aria-label="v.rule.name+' 参与通知'" @change="toggle(v, null, !v.notify)" /></td>
          <td>
            <div class="flex">
              <button v-if="v.rule.r2" @click="details = v">规则</button>
              <button v-else @click="edit(v)">编辑</button><button @click="edit(v, true)" :title="v.rule.r2 ? '复制为独立普通策略，不继承等级分流' : ''">复制</button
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
    </p>
  </section>
  <el-dialog :model-value="!!details" @close="details=undefined" title="BTC5-R2 · 固定规则" width="min(920px,92vw)" destroy-on-close>
    <template v-if="details">
      <div class="between"><h3>{{ label(details) }}</h3><span class="pill ok">{{ r2Levels[details.rule.r2.delivery] }}</span></div>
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
