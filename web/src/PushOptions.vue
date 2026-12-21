<script setup lang="ts">
import { computed, ref } from 'vue'
import { SlidersHorizontal } from 'lucide-vue-next'
import { ElMessage } from 'element-plus'
import { api, state } from './data'

type Timing = { timeout: number; delays: number[] }
type Options = {
  network: 'system' | 'direct' | 'custom'
  proxy: string
  autoRetry: boolean
  retryUnknown: boolean
  rateLimit: boolean
  dailyLimit: number
  track: boolean
  signal: Timing
  settle: Timing
}
const info = computed(() => state.value.pushplus)
const names = { system: '系统代理', direct: '直接连接', custom: '自定义代理' } as const
const rules = [
  { key: 'signal', label: '预测通知' },
  { key: 'settle', label: '结算、告警及测试' },
] as const
const options = ref<Options>()
const delays = ref({ signal: '', settle: '' })
const counts = ref({ signal: 0, settle: 0 })
const visible = ref(false), busy = ref(false), secret = ref(''), clear = ref(false)
const saved = computed<Options>(() => info.value.options)
const emit = defineEmits<{ saved: [] }>()

/** 只在打开时复制已保存配置，避免仪表盘轮询覆盖正在编辑的值。 */
function edit() {
  options.value = JSON.parse(JSON.stringify(saved.value)) as Options
  for (const { key } of rules) {
    delays.value[key] = saved.value[key].delays.join(', ')
    counts.value[key] = saved.value[key].delays.length
  }
  clear.value = false
  secret.value = ''
  visible.value = true
}

/** 次数减少时舍弃末尾间隔，增加时补齐合理初始值，仍允许逐项修改。 */
function resize(key: 'signal' | 'settle') {
  const parts = delays.value[key].split(/[,，]/).map(v => v.trim()).filter(Boolean)
  const defaults = key === 'signal' ? [1, 3, 5, 10, 20] : [5, 15, 30, 60, 90]
  delays.value[key] = defaults.slice(0, counts.value[key]).map((v, i) => parts[i] || v).join(', ')
}

/** 应用设置前验证时间、重试次数和密钥。令牌和 SecretKey 永不回填。 */
async function save() {
  const value = options.value
  if (!value || busy.value) return
  for (const { key, label } of rules) {
    const list = delays.value[key].trim() ? delays.value[key].split(/[,，]/).map(Number) : []
    const t = value[key].timeout
    if (!Number.isInteger(t) || t < 1 || t > 30) return ElMessage.error(label + '超时应为 1–30 秒')
    if (list.length !== counts.value[key] || list.some(n => !Number.isInteger(n) || n < 1 || n > 300))
      return ElMessage.error(label + '请按重试次数填写间隔，每项 1–300 秒')
    value[key].delays = list
  }
  if (value.track && (!info.value.configured || clear.value || (!secret.value.trim() && !info.value.secretConfigured)))
    return ElMessage.error('请先保存用户令牌，并填写开放接口 SecretKey')
  busy.value = true
  try {
    state.value.pushplus = await api('pushplus/options', {
      options: value, secretKey: clear.value ? '' : secret.value.trim(), clearSecret: clear.value,
    })
    secret.value = ''
    visible.value = false
    ElMessage.success('微信高级设置已生效')
    emit('saved')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div v-if="saved" class="between summary">
    <div class="flex">
      <b>{{ names[saved.network] }}</b>
      <span>{{ saved.autoRetry ? '预测重试 ' + saved.signal.delays.length + ' 次 · 结算重试 ' + saved.settle.delays.length + ' 次' : '自动重试已关闭' }}</span>
      <span>{{ saved.track ? '投递查询已开启' : '投递查询未开启' }}</span>
    </div>
    <button @click="edit"><SlidersHorizontal />高级设置</button>
  </div>
  <el-dialog v-model="visible" width="720px" top="6vh" title="微信推送高级设置" :close-on-click-modal="false"
    @closed="secret = ''" destroy-on-close>
    <div class="advanced" v-if="options">
      <h3>网络连接</h3>
      <div class="network">
        <label>微信专用线路
          <select v-model="options.network">
            <option v-for="(name, key) in names" :value="key" :key="key">{{ name }}</option>
          </select>
        </label>
        <label v-if="options.network === 'custom'">代理地址（不含账号密码）
          <input v-model.trim="options.proxy" maxlength="256" placeholder="http://127.0.0.1:7890" />
        </label>
        <small v-else>只影响微信推送和回执查询，币安行情连接保持原样。</small>
      </div>
      <div class="between">
        <h3>自动重试</h3>
        <el-switch v-model="options.autoRetry" aria-label="自动重试" />
      </div>
      <div class="timing" v-for="{ key, label } in rules" :key="key">
        <b>{{ label }}</b>
        <label>超时（秒）<input v-model.number="options[key].timeout" type="number" min="1" max="30" /></label>
        <label>重试次数<select v-model="counts[key]" @change="resize(key)" :disabled="!options.autoRetry">
          <option v-for="n in 6" :key="n" :value="n-1">{{ n-1 }} 次</option>
        </select></label>
        <label>每次失败后等待（秒）
          <input v-model="delays[key]" :disabled="!options.autoRetry || !counts[key]" maxlength="32" placeholder="用逗号分隔" />
        </label>
      </div>
      <el-checkbox v-model="options.retryUnknown" :disabled="!options.autoRetry">超时或受理状态未知时再次发送，可能重复收到</el-checkbox>
      <small>预测从开盘起 {{ state.policy.ttl }} 秒内有效，结算从收盘起 5 分钟内有效。已受理或过期后立即停止重试。</small>
      <div class="between block">
        <el-checkbox v-model="options.rateLimit">启用分钟和每日限额（每分钟 5 次）</el-checkbox>
        <div class="flex">每日请求上限 <input type="number" min="1" max="2000" v-model.number="options.dailyLimit"
          :disabled="!options.rateLimit" aria-label="每日请求上限" /></div>
      </div>
      <small>频率保护按本机请求计数，北京时间零点重置每日上限。相同内容每小时最多 3 次，限流等待不占重试次数。</small>
      <div class="between block">
        <h3>查询最终投递结果</h3>
        <el-switch v-model="options.track" aria-label="查询最终投递结果" :disabled="!info.configured || clear" />
      </div>
      <small>可选。请使用 PushPlus 用户令牌，在
        <a href="https://www.pushplus.plus/doc/guide/openApi.html" target="_blank" rel="noopener noreferrer">开放接口设置说明</a>
        中核对 SecretKey 和出口安全 IP。仅消息令牌无法查询。查询失败不影响发送。</small>
      <div class="flex secret" v-if="options.track || info.secretConfigured">
        <input v-model="secret" type="password" autocomplete="new-password" aria-label="开放接口 SecretKey"
          :disabled="clear" maxlength="256" :placeholder="info.secretConfigured ? 'SecretKey 已加密，留空沿用' : '输入 SecretKey，在本机加密保存'" />
        <el-checkbox v-if="info.secretConfigured" v-model="clear" @change="clear && (options.track = false)">清除密钥</el-checkbox>
      </div>
    </div>
    <template #footer>
      <button :disabled="busy" @click="visible = false">取消</button>
      <button class="primary" :disabled="busy" @click="save">保存高级设置</button>
    </template>
  </el-dialog>
</template>
<style scoped>
.summary { margin-top: 14px; padding-top: 12px; border-top: 1px solid var(--line); color: #5c7086; font-size: 13px; }
.summary b, a { color: var(--main); }
.summary span { border-left: 1px solid var(--line); padding-left: 14px; }
.advanced { max-height: 64vh; overflow-y: auto; padding: 3px 12px 6px 2px; }
.network, .timing { display: grid; grid-template-columns: 175px 1fr; gap: 14px; align-items: center; margin: 12px 0; }
.timing { grid-template-columns: 140px 110px 100px 1fr; padding: 12px; background: #f5f9fa; border-radius: 8px; }
.timing b { font-size: 13px; }
.advanced small { line-height: 1.8; }
.block { margin: 14px 0 6px; border-top: 1px solid var(--line); padding-top: 12px; }
.block input { width: 90px; }
.secret { margin-top: 8px; }
.secret input { flex: 1; }
button + button { margin-left: 10px; }
</style>
