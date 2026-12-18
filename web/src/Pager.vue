<script setup lang="ts">
import type { PageInfo } from './lists'
const props = defineProps<{ info: PageInfo; compact?: boolean }>()
/** 改变页容量时回到第一页，避免停留在不存在的页码。 */
function resize(e: Event) {
  props.info.page = 1
  props.info.size = Number((e.target as HTMLSelectElement).value)
}
</script>
<template>
  <div class="pager between" :class="{ compact }">
    <div class="flex">
      <small>共 {{ info.total.toLocaleString('zh-CN') }} 条</small>
      <select aria-label="每页条数" :value="info.size" @change="resize">
        <option v-for="n in [5, 10, 20, 50, 100]" :key="n" :value="n">{{ n }} 条 / 页</option>
      </select>
    </div>
    <el-pagination
      :small="compact"
      :pager-count="5"
      :layout="compact ? 'prev, pager, next' : 'prev, pager, next, jumper'"
      v-model:current-page="info.page"
      :page-size="info.size"
      :total="info.total"
    />
  </div>
</template>
<style scoped>
.pager {
  margin-top: 14px;
  flex-wrap: wrap;
  gap: 6px;
}
.pager select {
  height: 30px;
  font-size: 12px;
  padding: 3px 6px;
}
.pager :deep(.el-input__inner) {
  height: 26px;
  width: 35px;
}
.pager :deep(.el-input__wrapper) {
  height: 30px;
}
.compact :deep(.el-pagination) {
  flex-wrap: wrap;
}
.compact select {
  height: 26px;
}
</style>
