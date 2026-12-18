<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'
import {
  createChart,
  CandlestickSeries,
  LineSeries,
  ColorType,
  LineStyle,
  type IChartApi,
  type UTCTimestamp,
} from 'lightweight-charts'
import type { Data } from './data'
const props = defineProps<{ rows: Data[] }>()
const el = ref<HTMLElement>()
let chart: IChartApi | undefined
// 用同一交易时间轴叠加蜡烛图与上下轨、中轨，更新数据不重置缩放。
onMounted(() => {
  chart = createChart(el.value!, {
    autoSize: true,
    layout: { background: { type: ColorType.Solid, color: '#fff' }, textColor: '#8190a1', fontSize: 11 },
    grid: { vertLines: { visible: false }, horzLines: { color: '#edf1f5' } },
    rightPriceScale: { borderVisible: false },
    timeScale: { timeVisible: true, secondsVisible: false, borderVisible: false },
    localization: { locale: 'zh-CN' },
  })
  const candles = chart.addSeries(CandlestickSeries, {
    upColor: '#139e80',
    downColor: '#cf5264',
    wickUpColor: '#139e80',
    wickDownColor: '#cf5264',
    borderVisible: false,
    priceLineStyle: LineStyle.Dashed,
  })
  const lines = ['#d89d3e', '#2b9893', '#9187cd'].map((color) =>
    chart!.addSeries(LineSeries, {
      color,
      lineWidth: 1,
      priceLineVisible: false,
      lastValueVisible: false,
      crosshairMarkerVisible: false,
    }),
  )
  const time = (x: Data) => (x.t / 1000 + 28800) as UTCTimestamp
  watch(
    () => props.rows,
    (rows) => {
      candles.setData(rows.map((x) => ({ time: time(x), open: x.o, high: x.h, low: x.l, close: x.c })))
      ;['upper', 'ma', 'lower'].forEach((key, i) =>
        lines[i]!.setData(rows.filter((x) => x[key] != null).map((x) => ({ time: time(x), value: x[key] }))),
      )
    },
    { immediate: true },
  )
  chart.timeScale().applyOptions({ barSpacing: 9 })
})
onUnmounted(() => chart?.remove())
</script>
<template><div class="chart" ref="el"></div></template>
