import { createApp } from 'vue'
import ElementPlus from 'element-plus'
import zhCn from 'element-plus/es/locale/lang/zh-cn'
import 'element-plus/dist/index.css'
import './style.css'
import App from './App.vue'
import { ElMessage } from 'element-plus'
// 统一展示交互过程中的网络或参数异常。
const app = createApp(App)
app.config.errorHandler = (error) => ElMessage.error(error instanceof Error ? error.message : '操作失败')
app.use(ElementPlus, { locale: zhCn }).mount('#app')
