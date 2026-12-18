<script setup lang="ts">
import { computed, ref } from 'vue'
import { Bell, PanelsTopLeft, Send } from 'lucide-vue-next'
import { ElMessage } from 'element-plus'
import { api, healthy, state } from './data'

/** 与本机 API 的桌面通知参数一一对应，独立于预测触发规则。 */
type Options = {
  native: boolean
  floating: boolean
  historyHours: number
  floatSeconds: number
  topMost: boolean
  sound: boolean
  countdown: boolean
}
const emit = defineEmits<{ tested: [] }>()
const options = computed<Options>(() => state.value.desktop)
const busy = ref(false)
const enabled = computed(() => Number(options.value.native) + Number(options.value.floating))
const online = computed(() => healthy('tray'))

/** 仅在保存成功后更新开关，避免失败时将临时值显示为已生效。 */
async function save(change: Partial<Options>) {
  if (busy.value) return
  busy.value = true
  try {
    const saved = await api('desktop', { ...options.value, ...change })
    state.value.desktop = saved
    ElMessage.success('桌面通知设置已保存')
  } finally {
    busy.value = false
  }
}

/** 可以测试一个指定通道，或按当前配置发送一条共用的测试消息。 */
async function test(channel?: 'native' | 'floating') {
  if (busy.value) return
  busy.value = true
  try {
    await api('test' + (channel ? '?channel=' + channel : ''), {})
    emit('tested')
    ElMessage.success('测试已排队，可在下方消息记录查看投递结果')
  } finally {
    busy.value = false
  }
}
</script>
<template>
  <section class="card desktop">
    <div class="between">
      <h3>
        桌面通知<span class="pill" :class="online ? 'ok' : 'warn'">{{
          online ? '托盘在线' : '托盘离线'
        }}</span>
      </h3>
      <small>已开启 {{ enabled }} / 2 · 更改后自动保存</small>
    </div>
    <div class="channels">
      <article :class="{ enabled: options.native }">
        <div class="between">
          <b class="flex"><Bell /> Windows 系统通知</b>
          <el-switch
            aria-label="Windows 系统通知"
            :model-value="options.native"
            :disabled="busy"
            @change="(v: unknown) => save({ native: !!v })"
          />
        </div>
        <p class="hint">横幅消失后，按 Win + N 查看通知中心。实际保留时间受 Windows 设置和清理影响。</p>
        <div class="between">
          <label
            >通知中心保留时长
            <select
              :value="options.historyHours"
              :disabled="busy || !options.native"
              @change="save({ historyHours: Number(($event.target as HTMLSelectElement).value) })"
            >
              <option v-for="n in [1, 6, 12, 24, 48, 72, 168]" :key="n" :value="n">{{ n }} 小时</option>
            </select>
          </label>
          <button :disabled="busy || !online || !options.native" @click="test('native')">测试系统通知</button>
        </div>
      </article>
      <article :class="{ enabled: options.floating }">
        <div class="between">
          <b class="flex"><PanelsTopLeft /> 桌面悬浮窗</b>
          <el-switch
            aria-label="桌面悬浮窗"
            :model-value="options.floating"
            :disabled="busy"
            @change="(v: unknown) => save({ floating: !!v })"
          />
        </div>
        <p class="hint">在屏幕右上角显示。可单独固定提醒，等到结算时在原窗口查看结果。</p>
        <div class="between">
          <label
            >悬浮窗显示时长
            <select
              :value="options.floatSeconds"
              :disabled="busy || !options.floating"
              @change="save({ floatSeconds: Number(($event.target as HTMLSelectElement).value) })"
            >
              <option v-for="n in [5, 10, 30, 60, 300, 0]" :key="n" :value="n">
                {{ n ? n + ' 秒' : '手动关闭' }}
              </option>
            </select>
          </label>
          <button :disabled="busy || !online || !options.floating" @click="test('floating')">
            测试悬浮窗
          </button>
        </div>
        <div class="flex flags">
          <el-checkbox
            :model-value="options.topMost"
            :disabled="busy || !options.floating"
            @change="(v: unknown) => save({ topMost: !!v })"
            >窗口置顶</el-checkbox
          >
          <el-checkbox
            :model-value="options.countdown"
            :disabled="busy || !options.floating"
            @change="(v: unknown) => save({ countdown: !!v })"
            >预测倒计时</el-checkbox
          >
        </div>
      </article>
    </div>
    <div class="between">
      <div class="flex">
        <el-checkbox
          :model-value="options.sound"
          :disabled="busy || !enabled"
          @change="(v: unknown) => save({ sound: !!v })"
          >提示音</el-checkbox
        >
        <small>{{
          !enabled
            ? '桌面通知已关闭，微信推送由下方开关独立控制。'
            : !online
              ? '请启动本机桌面托盘后再测试。'
              : '同一条消息只请求一次提示音。'
        }}</small>
      </div>
      <button class="primary" :disabled="busy || !online || !enabled" @click="test()">
        <Send />测试已开启的桌面通知
      </button>
    </div>
  </section>
</template>
<style scoped>
.channels {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 16px;
  margin: 16px 0;
}
article {
  background: #f7f9fb;
  border: 1px solid var(--line);
  border-radius: 10px;
  padding: 14px 18px;
}
article.enabled {
  border-color: #b4dcd6;
  background: #f6fcfb;
}
article.enabled b svg {
  color: var(--main);
}
article .hint {
  min-height: 42px;
  margin: 6px 0 12px;
  color: #5c7086;
}
article label {
  display: flex;
  align-items: center;
  gap: 10px;
}
article label select {
  width: auto;
  margin: 0;
}
.flags {
  margin-top: 10px;
}
.flags :deep(.el-checkbox) {
  margin-right: 10px;
}
</style>
