<script setup lang="ts">
import { onUnmounted, ref, computed } from 'vue'
import { api, date, type Data } from './data'

const routes: Record<string, string> = { direct: '直接连接', system: '系统代理', custom: '自定义代理' }
const labels: Record<string, string> = {
  queued: '等待发送', leased: '发送中', retrying: '等待重试', submitted: 'PushPlus 已受理',
  unknown: '受理状态未知', failed: '发送失败', rejected: '平台投递失败', delivered: '平台投递成功',
  expired: '已过期', skipped: '已跳过',
}
const visible = ref(false), row = ref<Data>(), log = ref<Data>()
let timer = 0, generation = 0
/** 发送耗时包括两次尝试间的排队时间，排除平台回执等待。 */
const duration = computed(() => {
  const list = log.value?.attempts
  const last = list?.at(-1)
  return last?.elapsed == null ? '—' : ((last.started + last.elapsed - list[0].started) / 1000).toFixed(2) + ' 秒'
})

/** 关闭后丢弃在途结果，快速切换消息也不会串行显示。 */
function stop() {
  generation++
  clearTimeout(timer)
}
onUnmounted(stop)

/** 详情仅在请求和查询仍未结束时刷新，旧记录直接读取原始日志。 */
async function open(message: Data) {
  stop()
  const current = generation
  visible.value = true
  row.value = message
  log.value = undefined
  async function load() {
    const [data, [updated]] = await Promise.all([
      api('pushplus/history/' + message.id), api('messages?id=' + message.id),
    ])
    if (current !== generation || !visible.value) return
    log.value = data
    row.value = updated || message
    if (['queued', 'leased', 'retrying'].includes(row.value!.pushplus_status) || data.receipt?.next_check)
      timer = window.setTimeout(load, 2000)
  }
  await load()
}
defineExpose({ open })
</script>
<template>
  <el-dialog v-model="visible" title="微信投递详情" width="760px" top="8vh" append-to-body @close="stop">
    <div class="history" v-if="row">
      <div class="between">
        <b>{{ row.title }}</b>
        <span class="pill" :class="['delivered', 'submitted'].includes(row.pushplus_status) ? 'ok' : ['failed','rejected'].includes(row.pushplus_status) ? 'bad' : 'warn'">
          {{ labels[row.pushplus_status] }}
        </span>
      </div>
      <p class="hint">{{ date(row.created, true) }} 北京时间 · 尝试 {{ row.pushplus_attempts }} 次 · 累计耗时 {{ duration }}</p>
      <p v-if="row.pushplus_result && !['leased','delivered','rejected'].includes(row.pushplus_status)">{{ row.pushplus_result }}</p>
      <p v-if="row.pushplus_next && ['retrying','queued'].includes(row.pushplus_status)">下次尝试 {{ date(row.pushplus_next, true) }}</p>
      <template v-if="log">
        <h4>发送记录</h4>
        <table v-if="log.attempts.length">
          <thead><tr><th>次序</th><th>开始时间</th><th>线路</th><th>耗时</th><th>结果</th></tr></thead>
          <tbody>
            <tr v-for="a in log.attempts" :key="a.attempt">
              <td>第 {{ a.attempt }} 次</td><td>{{ date(a.started, true).slice(11) }}</td>
              <td>{{ routes[a.route] || '旧记录' }}</td><td>{{ a.elapsed == null ? '—' : a.elapsed + ' ms' }}</td>
              <td>{{ a.detail }}<small v-if="a.retry_at">计划重试 {{ date(a.retry_at, true).slice(11) }}</small></td>
            </tr>
          </tbody>
        </table>
        <small v-else>暂无发送记录</small>
        <h4>平台回执</h4>
        <template v-if="log.receipt">
          <p>流水号 {{ log.receipt.code || '未取得' }} · 已查询 {{ log.receipt.checks }} 次</p>
          <div class="kv" v-for="(c, i) in log.checks" :key="i">
            <span>{{ date(c.ts, true).slice(11) }} · {{ c.elapsed }} ms</span><b>{{ c.detail }}</b>
          </div>
          <small v-if="log.receipt.next_check">下次查询 {{ date(log.receipt.next_check, true) }}</small>
        </template>
        <small v-else>没有可查询的流水号。超时后仍可能收到微信，补发可能产生重复提醒。</small>
      </template>
      <p v-else class="hint">正在读取投递记录…</p>
    </div>
  </el-dialog>
</template>
<style scoped>
.history { max-height: 65vh; overflow-y: auto; }
.history table { margin-bottom: 18px; }
.history td, .history th { padding: 10px 8px; font-size: 13px; }
.history td:not(:last-child) { white-space: nowrap; }
.history td:last-child { width: 45%; }
.history h4 { margin: 18px 0 8px; }
</style>
