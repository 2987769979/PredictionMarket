<script setup lang="ts">
import { computed, ref, onUnmounted } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { MessageCircle, ExternalLink, Send } from 'lucide-vue-next'
import { api, state } from './data'
import PushOptions from './PushOptions.vue'

/** 令牌只在输入时短暂存在，不写入浏览器存储，也不从服务端回填。 */
const info = computed(() => state.value.pushplus)
const token = ref(''),
  busy = ref(false),
  testing = ref(false)
const feedback = ref(''),
  failed = ref(false)
const emit = defineEmits<{ tested: [] }>()
let disposed = false
onUnmounted(() => {
  disposed = true
  token.value = ''
})

/** 保存新令牌只建立配置，管理员确认微信收件人后再单独开启推送。 */
async function change(action: 'save' | 'enable' | 'disable' | 'clear') {
  if (busy.value || testing.value) return
  if (action === 'clear' || (action === 'save' && info.value.configured)) {
    const clear = action === 'clear'
    const confirmed = await ElMessageBox.confirm(
      clear
        ? '移除本机保存的令牌，同时关闭自动推送并取消待发微信消息。'
        : '更换令牌后将关闭自动推送、清除查询密钥并取消待发微信消息，请重新测试。',
      clear ? '清除 PushPlus 令牌' : '更换 PushPlus 令牌',
      { confirmButtonText: clear ? '清除令牌' : '确认更换', cancelButtonText: '取消', type: 'warning' },
    ).then(
      () => true,
      () => false,
    )
    if (!confirmed) return
  }
  busy.value = true
  try {
    state.value.pushplus = await api(
      'pushplus',
      action === 'save' ? { action, token: token.value.trim() } : { action },
    )
    token.value = ''
    feedback.value = ''
    ElMessage.success(
      {
        save: '已加密保存，建议先测试微信',
        enable: '微信自动推送已开启',
        disable: '微信自动推送已关闭',
        clear: '已清除本机令牌',
      }[action],
    )
    emit('tested')
  } finally {
    busy.value = false
  }
}

/** 单次测试使用已保存的令牌。按消息编号查询最终受理结果，避免误报微信已收到。 */
async function test() {
  if (testing.value || busy.value) return
  testing.value = true
  failed.value = false
  feedback.value = '正在提交微信测试…'
  try {
    const { id } = await api('pushplus/test', {})
    emit('tested')
    for (let i = 0; i < 25; i++) {
      await new Promise((resolve) => setTimeout(resolve, 800))
      if (disposed) return
      const [row] = await api('messages?id=' + id)
      if (!row || ['queued', 'leased', 'retrying'].includes(row.pushplus_status)) continue
      failed.value = !['submitted', 'delivered'].includes(row.pushplus_status)
      feedback.value = failed.value
        ? row.pushplus_result || '测试失败，请检查消息记录'
        : row.pushplus_status === 'delivered' ? '平台投递成功，请在微信确认收件。' : 'PushPlus 已受理，请在消息记录查看详情。'
      emit('tested')
      return
    }
    feedback.value = '仍在等待结果，请稍后在消息记录中查看。'
  } catch (e) {
    failed.value = true
    feedback.value = (e as Error).message
  } finally {
    testing.value = false
  }
}
</script>
<template>
  <section class="card push" v-if="info">
    <div class="between">
      <h3>
        <MessageCircle /> PushPlus 微信推送
        <span class="pill" :class="{ ok: info.configured }">{{
          info.configured ? '令牌已保存' : '未配置'
        }}</span>
      </h3>
      <div class="flex">
        <b>{{ info.enabled ? '自动推送已开启' : '自动推送已关闭' }}</b>
        <el-switch
          aria-label="微信自动推送"
          :model-value="info.enabled"
          :disabled="!info.configured || busy || testing || (!info.enabled && !!token)"
          @change="(v: unknown) => change(v ? 'enable' : 'disable')"
        />
      </div>
    </div>
    <p class="hint">
      微信扫码登录，关注「pushplus 推送加」服务号并完成实名认证。复制一对一消息令牌，保存后即可单独测试。
      <a href="https://www.pushplus.plus/push1.html" target="_blank" rel="noopener noreferrer"
        >获取令牌 <ExternalLink
      /></a>
    </p>
    <form class="flex token" @submit.prevent="change('save')" autocomplete="off">
      <input
        v-model="token"
        type="password"
        aria-label="PushPlus 令牌"
        autocomplete="new-password"
        maxlength="256"
        :disabled="busy || testing"
        :placeholder="
          info.configured ? '令牌已加密保存，填入新令牌可更换' : '粘贴 PushPlus 消息令牌（Token）'
        "
      />
      <button type="submit" :disabled="!token.trim() || busy || testing" :class="{ primary: !!token.trim() }">
        {{ info.configured ? '更换令牌' : '保存令牌' }}
      </button>
      <button
        type="button"
        class="primary"
        :disabled="!info.configured || !!token || busy || testing"
        @click="test"
      >
        <Send />{{ testing ? '等待结果…' : '向微信发送测试' }}
      </button>
      <button
        type="button"
        v-if="info.configured"
        class="danger"
        :disabled="busy || testing"
        @click="change('clear')"
      >
        清除令牌
      </button>
    </form>
    <p class="hint note">
      开启后，符合规则的预测和结算内容（含策略名称与行情数据）及已启用的运行告警摘要会经 PushPlus
      发到令牌绑定的微信。请确认收件账号和平台转发规则。关闭自动推送仍可手动测试。
    </p>
    <p v-if="feedback" role="status" class="notice" :class="{ alert: failed }">{{ feedback }}</p>
    <p v-if="info.warning" class="notice alert">自动推送已暂停 · {{ info.warning }}。处理后可重新开启。</p>
    <PushOptions @saved="emit('tested')" />
  </section>
</template>
<style scoped>
.push h3 svg,
.push a {
  color: var(--main);
}
.push h3 svg {
  height: 21px;
  width: 21px;
}
.push a {
  font-weight: 600;
  white-space: nowrap;
  text-decoration: none;
}
.push a svg {
  width: 13px;
  height: 13px;
}
.push a:hover {
  text-decoration: underline;
}
.push .between b {
  font-size: 13px;
  color: #476177;
}
.token input {
  flex: 1;
  min-width: 180px;
}
.push .hint {
  color: #63798b;
}
.push .note {
  margin-bottom: 0;
}
.push .notice {
  margin-bottom: 0;
}
</style>
