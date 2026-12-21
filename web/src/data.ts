import { ref, reactive } from 'vue'
import { ElMessage } from 'element-plus'
export type Data = Record<string, any>
/** 币安受理、实际成交和官方结算独立展示。 */
export const orderStates: Record<string, string> = {
  paper: '模拟待结算', submitting: '正在提交', submitted: '已受理', filled: '已成交',
  unfilled: '未成交', unknown: '待核对', reviewed: '已人工核对', settled: '已结算',
}
export type Tree = { key: string; op: string; value: number; upper?: number; children?: Tree[] }
export type Rule = { name: string; regime: string; up: Tree; down: Tree }
/** 固定 ID 与中文名称分离，历史任务和实时报告共用这些标签。 */
export const r2Groups: Record<string,string> = {
  R0: '原版方向', V2_CORE: '精选条件', D_RANGE: '震荡放量', J_SPOT: '现货确认',
}
export const r2Levels: Record<string,string> = {
  HIGH: '重点提醒', NORMAL: '普通提醒', LOG_ONLY: '仅记录', MUTED: '通知未开启',
  NONE: '未触发', INVALID: '数据异常', CONFLICT: '方向冲突',
}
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
/** 诊断与参数对比的单次跳转参数，避免覆盖普通回测的版本选择。 */
export const diagnosisVersion = ref(0)
export const comparisonVersion = ref(0)
/** 从策略列表或诊断界面跳转，使用原版本作为只读基准。 */
export function compareVersion(id: number) {
  comparisonVersion.value = id
  page.value = 2
}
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
  // 复制策略或搜索结果时不继承固定规则的分流身份。
  const { name, regime, up, down } = rule
  const r = await api('strategies', { sid, rule: { name, regime, up, down } })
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
