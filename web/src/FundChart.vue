<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'
import { init, use, type EChartsType, type EChartsCoreOption } from 'echarts/core'
import { BarChart, LineChart } from 'echarts/charts'
import { GridComponent, TooltipComponent, DataZoomComponent } from 'echarts/components'
import { CanvasRenderer } from 'echarts/renderers'
import { date } from './data'
import { money, periodLabel } from './fundDisplay'
import type { FundPoint, Unit } from './funds'

use([BarChart, LineChart, GridComponent, TooltipComponent, DataZoomComponent, CanvasRenderer])
const props = defineProps<{ data: FundPoint[]; unit: Unit; view: 'net' | 'flow' | 'split' }>()
const emit = defineEmits<{ inspect: [start: number] }>()
const surface = ref<HTMLDivElement>()
const positive = '#0d9e87',
  negative = '#de6475',
  blue = '#5187dc',
  curve = '#204d80'
let plot: EChartsType | undefined, resize: ResizeObserver | undefined
let previous = ''

/** 横坐标保留日界线。浮层和详情页使用包含年份的完整标签。 */
function axisText(value: string) {
  const time = date(Number(value), true)
  if (props.unit === 'hour') return time.slice(5, 10) + '\n' + time.slice(11, 16)
  return props.unit === 'month' ? time.slice(0, 7) : time.slice(5, 10)
}

/** 仅插入本地日期和金额，浮层显示同一周期的所有金额，方便横向核对。 */
function tooltip(items: { dataIndex: number }[]) {
  const p = props.data[items[0]?.dataIndex]
  if (!p) return ''
  const lines = [
    ['成交投入', money(p.cost)],
    ['结算回报', money(p.proceeds)],
    ['盈利', money(p.profit)],
    ['亏损', money(p.loss)],
    ['净盈亏', money(p.net, true)],
    ['累计净盈亏', money(p.cumulative, true)],
    ['待结算本金', money(p.pendingCost)],
  ]
  return (
    '<b>' +
    periodLabel(p.start, props.unit) +
    '</b>' +
    lines
      .map(
        ([name, value]) =>
          '<div style="display:flex;justify-content:space-between;gap:24px"><span>' +
          name +
          '</span><b>' +
          value +
          '</b></div>',
      )
      .join('')
  )
}

/** 对比金额使用同一纵轴。亏损柱在零轴下方，金额汇总以正数展示。 */
function draw() {
  if (!plot) return
  const points = props.data
  const zoom = points.length > 64
  const key = [props.unit, props.view, points[0]?.start, zoom].join('/')
  const reset = key !== previous
  previous = key
  const bar = (name: string, color: string, values: number[], invert = false) => ({
    name,
    type: 'bar',
    barMaxWidth: 34,
    itemStyle: { color, borderRadius: invert ? [0, 0, 3, 3] : [3, 3, 0, 0] },
    data: values,
  })
  const series =
    props.view === 'flow'
      ? [
          bar(
            '成交投入',
            blue,
            points.map((p) => p.cost),
          ),
          bar(
            '结算回报',
            positive,
            points.map((p) => p.proceeds),
          ),
        ]
      : props.view === 'split'
        ? [
            {
              ...bar(
                '盈利',
                positive,
                points.map((p) => p.profit),
              ),
              stack: 'income',
            },
            {
              ...bar(
                '亏损',
                negative,
                points.map((p) => -p.loss),
                true,
              ),
              stack: 'income',
            },
          ]
        : [
            {
              ...bar('净盈亏', positive, []),
              data: points.map((p) =>
                p.net < 0
                  ? { value: p.net, itemStyle: { color: negative, borderRadius: [0, 0, 3, 3] } }
                  : p.net,
              ),
            },
            {
              type: 'line',
              name: '累计净盈亏',
              symbol: 'circle',
              symbolSize: 6,
              showSymbol: points.length <= 16,
              lineStyle: { color: curve, width: 2.5 },
              itemStyle: { color: curve, borderWidth: 1.5, borderColor: '#fff' },
              areaStyle: { origin: 0, color: 'rgba(55,110,163,.065)' },
              data: points.map((p) => p.cumulative),
            },
          ]
  const options: EChartsCoreOption = {
    animation: false,
    textStyle: { fontFamily: 'Segoe UI, Microsoft YaHei, sans-serif', fontSize: 12 },
    grid: { top: 12, bottom: zoom ? 52 : 7, left: 6, right: 14, containLabel: true },
    tooltip: {
      trigger: 'axis',
      confine: true,
      transitionDuration: 0,
      formatter: tooltip,
      textStyle: { fontSize: 12, color: '#284058' },
      borderColor: '#d6e1eb',
      axisPointer: { type: 'shadow', shadowStyle: { color: '#859eb118' } },
    },
    xAxis: {
      type: 'category',
      data: points.map((p) => String(p.start)),
      axisTick: { show: false },
      axisLine: { onZero: false, lineStyle: { color: '#dae5ec' } },
      axisLabel: { color: '#6f8499', formatter: axisText, hideOverlap: true, lineHeight: 16, margin: 10 },
    },
    yAxis: {
      type: 'value',
      splitNumber: 5,
      axisLabel: { color: '#6f8499' },
      splitLine: { lineStyle: { color: '#e7edf3' } },
    },
    series,
  }
  if (zoom && reset)
    options.dataZoom = [
      {
        type: 'slider',
        startValue: points.length - 48,
        endValue: points.length - 1,
        height: 21,
        bottom: 8,
        borderColor: '#e3ebf2',
        fillerColor: '#148d7e18',
        showDetail: false,
        brushSelect: false,
        minValueSpan: 1,
        moveHandleSize: 0,
      },
    ]
  plot.setOption(options, { notMerge: reset })
}
onMounted(() => {
  plot = init(surface.value!)
  plot.on('click', (e) => {
    const p = props.data[e.dataIndex]
    if (p) emit('inspect', p.start)
  })
  resize = new ResizeObserver(() => plot?.resize())
  resize.observe(surface.value!)
  draw()
})
watch(() => [props.data, props.unit, props.view], draw, { flush: 'post' })
onUnmounted(() => {
  resize?.disconnect()
  plot?.dispose()
})
</script>

<template>
  <div ref="surface" class="trend" role="img" aria-label="按时段对比资金变化，具体数值见下方分期明细"></div>
</template>

<style scoped>
.trend {
  width: 100%;
  height: 265px;
  min-width: 0;
}
</style>
