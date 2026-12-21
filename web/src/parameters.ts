import { metrics, type Tree, type Data } from './data'

export type Change = { index: number; value: number; upper?: number | null }
/** 递归顺序与后端规则引擎相同，序号可区分同一指标的多个条件。 */
function leaves(tree: Tree): Tree[] {
  return tree.children ? tree.children.flatMap(leaves) : [tree]
}
export function params(r: Data) {
  return [
    ...leaves(r.up).map((x) => ({ ...x, side: '涨' })),
    ...leaves(r.down).map((x) => ({ ...x, side: '跌' })),
  ]
}

/** 结果只展示本次参与对比的字段，涨跌使用相同阈值时合并文字。 */
export function parameterText(rule: Data, indices: number[]) {
  const all = params(rule)
  const terms = new Map<string, string[]>()
  for (const index of indices) {
    const p = all[index]
    const value = p.op === 'between' ? '[' + p.value + ', ' + p.upper + ']' : p.op + ' ' + p.value
    const text = metrics[p.key] + ' ' + value
    const sides = terms.get(text) || []
    terms.set(text, [...sides, p.side])
  }
  return [...terms.entries()].map(([k,v]) => v.join('/') + ' ' + k).join('，')
}
