<script setup lang="ts">
import { computed, ref, watch, nextTick } from 'vue'
import { Plus, RotateCcw } from 'lucide-vue-next'
import { type Data, metrics } from './data'
import { params, type Change } from './parameters'
import { useList } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'

const props = defineProps<{ version: Data }>()
const fields = computed(() => params(props.version.rule))
const selected = ref<number[]>([])
const variants = ref<Change[][]>([])
const isAtr = computed(() => fields.value.some(p => p.key === 'atr' && p.op === '<' && p.value === 0.2))
const rows = useList(() => variants.value.map((values, i) => ({ values, i })),
  r => '方案 ' + (r.i+1) + ' ' + (r.values as Change[]).filter(c => selected.value.includes(c.index))
    .map(c => metrics[fields.value[c.index].key] + ' ' + c.value + ' ' + (c.upper ?? '')).join(' '))
/** 仅复制数值字段，输入过程不会改变策略树或其他方案。 */
function original() {
  return fields.value.map((p,index) => ({ index, value:p.value, upper:p.op === 'between' ? p.upper : null }))
}
/** 默认生成两个方向同步变化的候选。基准版固定展示，后台按原版内容复算。 */
function reset() {
  const all = fields.value
  const key = isAtr.value ? 'atr' : all.find(p => p.key === 'cvd' || p.key === 'trades')?.key || all[0].key
  selected.value = all.flatMap((p,i) => p.key === key && (!isAtr.value || p.op === '<' && p.value === .2) ? [i] : [])
  variants.value = (isAtr.value ? [0.25,0.30,0.35] : [0.9,1.1]).map(factor => {
    const copy = original()
    for (const i of selected.value) {
      const c = copy[i]
      c.value = isAtr.value ? factor : c.value === 0 ? (factor < 1 ? -0.1 : 0.1) : Number((c.value * factor).toPrecision(12))
      if (c.upper != null) c.upper = Number((c.upper * factor).toPrecision(12))
    }
    return copy
  })
  rows.keyword = ''
  rows.first()
}
watch(() => props.version.id, reset, { immediate:true })
/** 新行从原始阈值开始，直接定位至最后一页。 */
async function add() {
  rows.keyword = ''
  variants.value.push(original())
  await nextTick()
  rows.pager.page = Math.ceil(variants.value.length / rows.pager.size)
}
/** 只提交当前勾选的字段，隐藏列不参与回测。 */
function candidates() {
  if (!selected.value.length || !variants.value.length) throw new Error('请至少选择一个参数并保留一个方案')
  return variants.value.map((row,i) => selected.value.map(j => {
    const c = row[j]
    if (!Number.isFinite(c.value) || (fields.value[j].op === 'between' &&
      (c.upper == null || !Number.isFinite(c.upper) || c.upper < c.value)))
      throw new Error('请检查方案 ' + (i+1) + ' 的阈值和区间')
    return { ...c }
  }))
}
defineExpose({ candidates })
</script>
<template>
  <div class="editor">
    <div class="between wrap">
      <label class="grow">选择对比参数 · 涨跌方向可同时调整
        <el-select multiple filterable collapse-tags :max-collapse-tags="3" v-model="selected" placeholder="选择一个或多个阈值">
          <el-option v-for="(f,i) in fields" :key="i" :value="i" :label="(i+1)+' · '+f.side+' '+metrics[f.key]+' '+f.op+' '+f.value" />
        </el-select>
      </label>
      <button @click="reset"><RotateCcw />恢复示例</button>
      <button @click="add" :disabled="variants.length>=32"><Plus />添加方案</button>
    </div>
    <div class="between" v-if="variants.length>5">
      <SearchBox v-model="rows.keyword" placeholder="查询方案编号或阈值" />
      <small>已添加 {{ variants.length }} / 32 个方案</small>
    </div>
    <div class="scroll">
      <table>
        <thead><tr><th>方案</th><th v-for="i in selected" :key="i">{{ i+1 }} · {{ fields[i].side }} {{ metrics[fields[i].key] }} {{ fields[i].op==='between' ? '区间' : fields[i].op }}</th><th>操作</th></tr></thead>
        <tbody>
          <tr class="base"><td><b>原版</b></td>
            <td v-for="i in selected" :key="i">{{ fields[i].value }}{{ fields[i].op==='between' ? ' – '+fields[i].upper : '' }}</td>
            <td><span class="pill ok">只读</span></td>
          </tr>
          <tr v-for="r in rows.rows" :key="r.i">
            <td>方案 {{ r.i+1 }}</td>
            <td v-for="i in selected" :key="i">
              <input type="number" step="any" v-model.number="r.values[i].value" :aria-label="'方案 '+(r.i+1)+' '+fields[i].side+metrics[fields[i].key]" />
              <template v-if="fields[i].op==='between'"> 至 <input type="number" step="any" v-model.number="r.values[i].upper" aria-label="区间上限" /></template>
            </td>
            <td><button @click="variants.splice(r.i,1)">移除</button></td>
          </tr>
        </tbody>
      </table>
    </div>
    <Pager v-if="variants.length>5" :info="rows.pager" compact />
    <small>原版与 {{ variants.length }} 个候选使用同一时段的行情，只保存对比任务。百分数填写 0.25 表示 0.25%。示例参数可编辑，未勾选的条件保持原值。</small>
  </div>
</template>
<style scoped>
.editor { border-top:1px solid var(--line); margin-top:14px; }
.editor :deep(.el-select) { display:block; margin-top:5px; }
.scroll { overflow:auto; margin:12px 0; }
td,th { white-space:nowrap; padding:7px 12px; }
td:first-child, td:last-child { width:108px; }
input { width:116px; }
.base { background:#eff9f7; color:var(--main); }
</style>
