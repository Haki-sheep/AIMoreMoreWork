# Antigravity 桌面联调

使用 `instance=antigravity`。桌面在线时使用其本机服务，关闭后使用当前用户目录下已安装并登录的官方 `agy` CLI，通过 ACP 按准确会话 ID 收发消息。工作台 ↗ 可打开桌面窗口。当前部署支持情况以 MCP 工具与 CLI 帮助为准，连接异常时用 `doctor --instance antigravity`。

`agent_sessions(instance="antigravity")` 或 `sessions --instance antigravity` 列出桌面会话。新建填 `create_title`，桌面模式可选 `cwd`，CLI 模式须提供存在的绝对工作目录。工作台手动新建时以标题发送首条消息。复用填 `session`，沿用原工作区和模型。任务声明 `workspace`，桌面的授权与工具审批照常生效。

管理器按会话 ID 与原任务消息读取终轮回报，桌面模式重启后可用 `resume` 接回原轮次，CLI 模式若在执行中重启须核对原会话。取消前校验活动轮次归属。回传桌面通知等主会话和后台任务都空闲再发送。结果一旦保存，可从主会话收件箱或任务状态取得。

分发 Skill 时在 `library-scan-skills` 核对目标 `antigravity`，用 `library-preview-agent-skills --agent antigravity` 预览。对应规则目标名为 `Antigravity / Gemini`，快照和应用步骤见 [运维与排障](../operations-and-troubleshooting.md)。
