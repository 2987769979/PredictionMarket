<script setup lang="ts">
import { metrics, type Tree } from './data'
import { Plus, Trash2 } from 'lucide-vue-next'
const props = defineProps<{ tree: Tree; level: number }>()
/** 新增一个条件或新的嵌套条件组。 */
function append(group = false) {
  const leaf = { op: '>', key: 'r', value: 2 }
  props.tree.children!.push(group ? { op: 'all', children: [leaf], value: 0, key: '' } : leaf)
}
</script>
<template>
  <div class="tree">
    <div class="flex">
      <select v-model="tree.op">
        <option value="all">全部满足 AND</option>
        <option value="any">任一满足 OR</option>
      </select>
      <button v-if="level < 4" @click="append()"><Plus />条件</button
      ><button v-if="level < 3" @click="append(true)"><Plus />条件组</button>
    </div>
    <div v-for="(n, i) in tree.children" :key="i" class="flex condition">
      <TreeEditor v-if="n.children" :tree="n" :level="level + 1" />
      <template v-else
        ><select v-model="n.key">
          <option v-for="(name, k) in metrics" :key="k" :value="k">{{ name }}</option>
        </select>
        <select v-model="n.op">
          <option v-for="op in ['>', '>=', '<', '<=', '=', 'between']" :value="op">
            {{ op === 'between' ? '区间' : op }}
          </option>
        </select>
        <input type="number" step="any" v-model.number="n.value" /><input
          v-if="n.op === 'between'"
          type="number"
          step="any"
          placeholder="上限"
          v-model.number="n.upper"
        />
      </template>
      <button title="移除条件" @click="tree.children?.splice(i, 1)"><Trash2 /></button>
    </div>
  </div>
</template>
