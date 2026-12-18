import { ref, reactive } from 'vue'
import { ElMessage } from 'element-plus'
export type Data = Record<string, any>
export type Tree = { key: string; op: string; value: number; upper?: number; children?: Tree[] }
export type Rule = { name: string; regime: string; up: Tree; down: Tree }
export const metrics: Record<string, string> = {
  r: '合约主动买卖比',
  boll: 'BOLL %B (20,2)',
  atr: 'ATR (14) %',
  rsi: 'RSI (6)',
  cvd: '合约 CVD 60m %',
  spot: '现货净额占比 %',
  trades: '成交笔数倍率',
  oi: 'OI 变化率 %',
  hour: '1 小时涨跌幅 %',
  spot15: '现货 CVD 15m %',
  top: '大户持仓比',
  close: '合约收盘价',
}
export const regimes = ['全部', '上涨', '下跌', '震荡']
export const session = reactive({ ready: false, logged: false, loaded: false })
export const state = ref<Data>({})
export const versions = ref<Data[]>([])
export const page = ref(0)
export const selectedRun = ref(0)
export const step = 300000
/** 请求同源 API，非只读操作要求自定义请求头，过期会话自动返回登录页。 */
export async function api(path: string, input?: unknown) {
  const response = await fetch('/api/' + path, {
    method: input === undefined ? 'GET' : 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Signal': '1' },
    body: input === undefined ? undefined : JSON.stringify(input),
  })
  const text = await response.text()
  const data = text ? JSON.parse(text) : null
  if (response.status === 401) session.logged = false
  if (!response.ok)
    throw new Error(
      data?.error ?? (response.status === 429 ? '操作过于频繁，稍后重试' : '接口异常 ' + response.status),
    )
  return data
}
/** 按北京时间显示，避免由操作系统时区导致跨天偏差。 */
export function date(t: number, full = false) {
  if (!t) return '—'
  return new Date(Number(t) + 28800000)
    .toISOString()
    .slice(full ? 0 : 5, full ? 19 : 16)
    .replace('T', ' ')
}
/** 包含开始、结束时刻的五分钟窗口。 */
export function windowText(t: number) {
  return date(t) + ' – ' + date(Number(t) + step).slice(-5)
}
/** 数值和百分数使用统一的无数据占位符。 */
export function fmt(v?: number | null, d = 2) {
  return v == null
    ? '—'
    : Number(v).toLocaleString('en-US', { minimumFractionDigits: d, maximumFractionDigits: d })
}
/** 以小数为输入，格式化准确率。 */
export function pct(v?: number | null) {
  return v == null ? '—' : fmt(v * 100) + '%'
}
/** 按约定方向枚举映射中文。 */
export function dir(v: number) {
  return v === 2 ? '双向冲突' : v === 1 ? '涨' : v === -1 ? '跌' : v === 0 ? '平局' : '待结算'
}
/** 刷新当前可发布和已启用的策略版本。 */
export async function refresh() {
  versions.value = await api('strategies')
}
/** 导出本机研究结果，取消可能触发电子表格公式的文本前缀。 */
export function download(name: string, content: string) {
  const url = URL.createObjectURL(new Blob(['\ufeff' + content], { type: 'text/plain;charset=utf-8' }))
  const link = document.createElement('a')
  link.href = url
  link.download = name
  link.click()
  setTimeout(() => URL.revokeObjectURL(url), 5000)
}
/** 新建或编辑规则后保存不可变草稿。 */
export async function draft(sid: number, rule: Rule) {
  const r = await api('strategies', { sid, rule })
  await refresh()
  ElMessage.success('已保存草稿，回测后可手动启用')
  return r.id
}
/** 找到指定版本的展示名称。 */
export function label(v: Data) {
  return v.rule.name + ' · v' + v.rev
}
/** 判断独立后台和桌面托盘的心跳是否仍在有效期。 */
export function healthy(key: string) {
  return state.value.now - Number(state.value.info?.[key] || 0) < 35000
}
