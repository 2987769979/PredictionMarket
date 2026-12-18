<script setup lang="ts">
import { Search } from 'lucide-vue-next'
/** 支持中文输入、回车提交和一键清空的列表关键词框。 */
defineProps<{ placeholder: string }>()
const value = defineModel<string>({ required: true })
</script>
<template>
  <label class="searchbox"
    ><Search /><input
      type="search"
      v-model="value"
      maxlength="120"
      :aria-label="placeholder"
      :placeholder="placeholder"
  /></label>
</template>
<style scoped>
.searchbox {
  position: relative;
  display: block;
  min-width: 135px;
  max-width: 300px;
  flex: 1 1 180px;
}
.searchbox svg {
  position: absolute;
  top: 10px;
  left: 10px;
  color: #728a9c;
}
.searchbox input[type='search'] {
  margin: 0;
  padding-left: 32px;
  width: 100%;
}
</style>
