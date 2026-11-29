import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App } from './App'
import { createWorkbench } from './store/workbenchStore'
import './styles.css'
import './motion.css'

const root = document.getElementById('root')
if (!root) throw new Error('工作台缺少根容器')

createRoot(root).render(<StrictMode><App workbench={createWorkbench()} /></StrictMode>)
