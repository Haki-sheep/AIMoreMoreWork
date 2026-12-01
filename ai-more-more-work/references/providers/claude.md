# Claude Code 联调

`instance=claude` 通过本机 Claude Code CLI 和已配置的 Claude Desktop 网关执行。连接未知或失败时用 `doctor --instance claude` 检查 CLI 路径与网关。新建提供 `create_title` 和存在的绝对 `cwd`，可用 `model` 选网关支持的模型，默认 `claude-opus-5-5`。复用用登记的 `session`，沿用原目录和模型。

工作台探测模型目录收到 HTTP 401 时显示「需登录」。在 CC Switch 的 Claude Desktop 页更新当前网关凭据，再刷新「本机 Agent」。模型目录暂时不可用时，工作台显示本机配置的模型。

`sessions --instance claude` 只查管理器已登记的 Claude Code CLI 会话。用户指定 Claude Desktop 原对话时，若无法查到，保留用户指定的会话目标。恢复原线程需要真实的会话匹配、能复用该会话的入口，以及原进程释放会话。

只读任务开放读取和搜索，写入任务按 `workspace.write_paths` 开放文件编辑，依赖终端的检查由主会话另行验证。CLI 初始化后，管理器记录开工并负责读取最终回报。取消或超时停止管理器启动的进程树，重启后以原任务记录为准。

Claude Code 用作主会话时，可在 Bash 里将 `wait --task-ids '<ID,ID>'` 以 `run_in_background` 运行，退出事件唤醒后按 [四步联调](../../SKILL.md) 验收。
