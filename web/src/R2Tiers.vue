<script setup lang="ts">
import { computed } from 'vue'
import { pct, r2Levels, type Data } from './data'
const props = defineProps<{ levels: Data[]; live?: boolean }>()

/** 统一展示实时分流和历史模拟，只保留互斥的等级行。零样本不显示虚假的正确率。 */
const rows = computed(() => ['HIGH','NORMAL','LOG_ONLY','MUTED'].map(level => {
  const found = props.levels.find(x => (x.levelCode ?? x.level) === level)
  return { level, total:0, wins:0, losses:0, ties:0, ...found } as Data
}).filter(r => r.level !== 'MUTED' || r.total))
const candidates = computed(() => rows.value[0].total + rows.value[1].total)
const max = computed(() => Math.max(1,...rows.value.map(r => r.total)))
const exclusions = computed(() => props.levels.filter(x => ['NONE','INVALID','CONFLICT'].includes(x.levelCode ?? x.level))
  .map(x => r2Levels[x.levelCode ?? x.level]+' '+x.total).join(' · '))
/** 仅按该通道实际生成的投递记录计算，微信缺成功回执时保持未确认。 */
function rate(n: number, total: number) { return total ? (n+' / '+total+' · '+pct(n/total)) : '—' }
</script>
<template>
  <div class="tiers">
    <div class="between">
      <h3>BTC5-R2 · {{ live ? '实时提醒等级' : '历史提醒分流' }}</h3>
      <span class="pill ok">重点 + 普通 {{ candidates }} 期</span>
    </div>
    <div class="scroll">
      <table>
        <thead>
          <tr><th>等级</th><th>窗口数</th><th>正确 / 错误</th><th>正确率</th><th>平局{{ live ? ' / 待结算' : '' }}</th>
            <template v-if="live"><th>入队</th><th>提交系统</th><th>悬浮窗显示</th><th>微信确认送达</th></template>
          </tr>
        </thead>
        <tbody>
          <tr v-for="r in rows" :key="r.level">
            <td><b>{{ r2Levels[r.level] }}</b></td>
            <td>{{ r.total }}<div class="bar"><i :style="{width:r.total/max*100+'%'}" /></div></td>
            <td>{{ r.wins }} / {{ r.losses }}</td>
            <td class="up">{{ pct(r.wins+r.losses ? r.wins/(r.wins+r.losses) : null) }}</td>
            <td>{{ r.ties }}{{ live ? ' / '+(r.pending || 0) : '' }}</td>
            <template v-if="live">
              <td>{{ ['HIGH','NORMAL'].includes(r.level) ? r.queued || 0 : '—' }}</td>
              <td>{{ rate(r.nativeSubmitted,r.nativeCount) }}</td>
              <td>{{ rate(r.shown,r.floatingCount) }}</td>
              <td>{{ rate(r.delivered,r.wechatCount) }}</td>
            </template>
          </tr>
        </tbody>
      </table>
    </div>
    <p class="hint" v-if="exclusions">{{ exclusions }}</p>
    <p class="hint">每期只归入一个等级。
      <template v-if="live">按所选日期和当时的订阅统计，含已停用版本，不受策略名称筛选影响。暂停、限额等会影响入队数。各通道以入队任务为分母，微信只计成功回执，未确认不代表失败。</template>
      <template v-else>模拟三套全开和默认通知设置。普通提醒已扣除重点提醒，触发次数不代表实际发送次数。</template>
    </p>
  </div>
</template>
<style scoped>
.tiers { margin: 14px 0; }
.scroll { overflow-x:auto; }
th,td { padding:10px 8px; font-size:13px; white-space:nowrap; }
.bar { background:#e9eff5; height:6px; border-radius:4px; margin-top:4px; min-width:74px; }
.bar i { display:block; height:100%; border-radius:4px; background:var(--main); }
tr:first-child i { background:#cb8c35; }
tr:nth-child(n+3) i { background:#94a8bd; }
</style>
