import { computed, reactive, ref, watch } from 'vue'
import { date, type Data } from './data'

/** 本地列表与数据库列表共用的页码状态。 */
export type PageInfo = { page: number; size: number; total: number }
export type DateSpan = { from: string; to: string }
/** 报表跳转时携带所选版本和北京时间范围，只使用一次。 */
export const signalFilter = ref<DateSpan & { version: number; status: string }>()

/** 把用户选中的自然日转为北京时间左闭右开的毫秒区间。 */
export function dateParams(span: DateSpan) {
  const params = new URLSearchParams()
  if (span.from) params.set('start', String(Date.parse(span.from + 'T00:00:00+08:00')))
  if (span.to) params.set('end', String(Date.parse(span.to + 'T00:00:00+08:00') + 86400000))
  return params
}

/** 生成北京时间的当前自然日或最近若干天，含当天。 */
export function recent(now: number, days: number): DateSpan {
  const day = (offset: number) => date(now - offset * 86400000, true).slice(0, 10)
  return days ? { from: day(days - 1), to: day(0) } : { from: '', to: '' }
}

/** 本地已完整加载的策略、排名和统计，在筛选排序后分页，不截断导出内容。 */
export function useList(source: () => Data[], describe: (row: Data) => string, size = 10) {
  const keyword = ref('')
  const pager = reactive<PageInfo>({ page: 1, size, total: 0 })
  const all = computed(() => {
    const q = keyword.value.trim().toLowerCase()
    const data = source()
    return q ? data.filter((r) => describe(r).toLowerCase().includes(q)) : data
  })
  const rows = computed(() => all.value.slice((pager.page - 1) * pager.size, pager.page * pager.size))
  /** 关键词或筛选条件改变时，从第一条匹配记录开始展示。 */
  function first() {
    pager.page = 1
  }
  watch(keyword, first)
  watch(
    () => all.value.length,
    (n) => {
      pager.total = n
      pager.page = Math.min(pager.page, Math.max(1, Math.ceil(n / pager.size)))
    },
    { immediate: true },
  )
  return reactive({ keyword, pager, rows, all, first })
}
