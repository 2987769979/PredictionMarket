<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Download } from 'lucide-vue-next'
import { type Data, date, download, fmt, pct, step } from './data'
import { parameterText, type Change } from './parameters'
import { useList } from './lists'
import Pager from './Pager.vue'
import SearchBox from './SearchBox.vue'

const props = defineProps<{ results: Data[]; request: Data; id: number }>()
const sort = ref('order')
const columns = computed(() => [...new Set((props.request.candidates as Change[][]).flat().map(c => c.index))])
/** 比率分母只含可判定信号。方案名称与提交顺序绑定，排序和筛选均保留原编号。 */
const all = computed(() => props.results.map((r,i) => {
  const s = r.groups['全部']
  return {
    name: i ? '方案 '+i : '原版', index:i, params:parameterText(r.rule, columns.value),
    score:s, stats:r.comparison, error:s.n ? (s.n-s.wins)/s.n : null,
    train:s.trainN ? s.trainWins/s.trainN : null, test:s.testN ? s.testWins/s.testN : null,
  }
}))
const maxHits = computed(() => Math.max(1,...all.value.map(r => r.stats.hits)))
const list = useList(() => [...all.value].sort((a,b) => {
  const score = (r:Data) => sort.value==='hits' ? r.stats.hits : sort.value==='test' ? r.test ?? -1 :
    sort.value==='accuracy' ? r.score.accuracy ?? -1 : -r.index
  return score(b)-score(a) || a.index-b.index
}), r => r.name+' '+r.params)
watch(sort,list.first)
/** 按连续五分钟窗口换算，未命中不跨越缺失行情或缺少指标的窗口。 */
function duration(n: number) {
  const minutes = n * step / 60000
  return (minutes>=60 ? Math.floor(minutes/60)+' 小时 ' : '') + (minutes%60)+' 分'
}
/** 导出所有符合当前筛选的行和原始分钟数，保留缺失与未判定的计数。 */
function exportRows() {
  const records = list.all.map(r => [
    r.name,r.params,r.stats.hits,r.score.n,r.score.wins,r.score.n-r.score.wins,pct(r.score.accuracy),pct(r.error),
    r.score.maxLoss,fmt(r.stats.perDay),r.stats.quietWindows*5,date(r.stats.quietStart,true),
    pct(r.train),pct(r.test),r.score.ties,r.score.conflicts,r.score.missing,date(props.request.start,true),date(props.request.end,true),
  ].map(v => '"' + String(v).replaceAll('"','""') + '"').join(','))
  download('参数对比-'+props.id+'.csv',[
    '方案,参数,触发,可判定,正确,错误,正确率,错误率,最长连错,日均触发,最长未触发分钟,未触发起点,前半段正确率,后半段正确率,平局,冲突,缺指标,开始,结束不含',
    ...records,
  ].join('\r\n'))
}
</script>
<template>
  <div v-if="all.length" class="comparison numeric">
    <div class="between wrap">
      <div>
        <b>{{ results[0].rule.name }} · v{{ results[0].rev }}</b>
        <small>有效行情 {{ all[0].score.total }} / {{ all[0].stats.expected }} 个窗口 · 同一份数据</small>
      </div>
      <div class="flex">
        <SearchBox v-model="list.keyword" placeholder="查询方案或阈值" />
        <select v-model="sort" aria-label="对比排序">
          <option value="order">按提交顺序</option><option value="hits">按触发次数</option>
          <option value="accuracy">按正确率</option><option value="test">按后半段正确率</option>
        </select>
        <button :disabled="!list.all.length" @click="exportRows"><Download />导出对比</button>
      </div>
    </div>
    <div class="scroll">
      <table>
        <thead><tr><th>方案与参数</th><th>触发次数</th><th>正确率 / 错误率</th><th>最长连错</th><th>日均触发</th><th>最长未触发</th><th>前半段 / 后半段</th></tr></thead>
        <tbody>
          <tr v-for="r in list.rows" :key="r.index" :class="{base:!r.index}">
            <td><b>{{ r.name }}</b><small>{{ r.params }}</small></td>
            <td><b>{{ r.stats.hits }}</b>
              <div class="track"><i :style="{ width: 100*r.stats.hits/maxHits+'%' }" /></div>
              <small>平 {{ r.score.ties }} · 冲突 {{ r.score.conflicts }} · 缺 {{ r.score.missing }}</small>
            </td>
            <td>
              <b class="up">{{ pct(r.score.accuracy) }}</b> / <b class="down">{{ pct(r.error) }}</b>
              <div class="track" :class="{split:r.score.n>0}"><i :style="{width:100*(r.score.accuracy??0)+'%'}" /></div>
              <small>正确 {{ r.score.wins }} · 错误 {{ r.score.n-r.score.wins }}</small>
            </td>
            <td>{{ r.score.maxLoss }} 次</td><td>{{ fmt(r.stats.perDay) }} 次</td>
            <td>{{ duration(r.stats.quietWindows) }}<small v-if="r.stats.quietStart">{{ date(r.stats.quietStart) }} 起</small></td>
            <td>{{ pct(r.train) }} / {{ pct(r.test) }}<small>样本 {{ r.score.trainN }} / {{ r.score.testN }}</small></td>
          </tr>
        </tbody>
      </table>
    </div>
    <p v-if="!list.rows.length" class="empty">没有匹配的方案</p>
    <Pager :info="list.pager" compact />
    <p class="hint">单窗口触发计一次，平局和双向冲突不计入正确率和错误率。日均按所选时长折算，最长未触发只累计连续有效的未命中窗口。前后半段按时间划分，样本少时请谨慎比较。</p>
  </div>
</template>
<style scoped>
.scroll { overflow:auto; }
th,td { white-space:nowrap; font-size:13px; padding:12px 9px; }
td:first-child { min-width:145px; max-width:290px; white-space:normal; overflow-wrap:anywhere; }
td small { white-space:normal; }
.base { background:#f0f9f8; }
.track { background:#e9eff5; height:7px; border-radius:4px; overflow:hidden; margin-top:6px; min-width:95px; }
.track i { display:block; height:100%; background:var(--main); }
.track.split { background:#d97780; }
</style>
