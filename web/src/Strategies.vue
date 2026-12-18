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
          </td>
          <td>{{ v.rule.regime }}</td>
          <td>{{ pct(v.tested?.accuracy) }}</td>
          <td>{{ v.tested?.n ?? '—' }}</td>
          <td>
            <span class="pill" :class="{ ok: v.active }">{{
              v.active ? '运行中' : v.tested ? '已回测' : '草稿'
            }}</span>
          </td>
          <td><el-switch :model-value="v.notify" @change="toggle(v, null, !v.notify)" /></td>
          <td>
            <div class="flex">
              <button @click="edit(v)">编辑</button><button @click="edit(v, true)">复制</button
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
    </p>
  </section>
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
