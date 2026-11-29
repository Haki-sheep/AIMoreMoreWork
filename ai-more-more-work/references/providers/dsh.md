# DeepSeek Harness 桌面联调

使用 `instance=dsh` 连接本机 DeepSeek Harness，可复用桌面服务或由管理器按需启动后台。已确定目标就直接 `agent_start`，查询用 `agent_projects` / `agent_sessions` 或 `projects --instance dsh` / `sessions --instance dsh`。`project` 支持工作区 ID、名称、绝对路径和 `default`。新建未选工作区时用默认工作区，复用沿用原会话目录。桌面模型和推理等级在 DSH 模型选择器中设置。派发时省略 `cwd`、`model`、`thinking` 和 `cursor_cli_path`。

连接失败时运行 `doctor --instance dsh`，区分后台监听、认证与工作区问题。工作台或派发需要服务时，桌面离线会用已安装的 DeepSeek Harness 启动无窗口服务，并沿用桌面配置、模型与凭据，监听本机随机端口；管理器退出时回收自己启动的进程。↗ 可单独打开桌面窗口。管理器从运行进程识别数据目录和端口，也支持 `DSH_HOME` 和 `DSH_SERVER_URL`。`dsh-config --home <绝对路径|auto> --server-url <回环地址|auto>` 的保存值优先，清空后回到环境变量和自动发现。地址只接受回环 IP，多个服务或数据目录无法唯一选择时会要求指定。

直连 CLI 成功而 MCP 找不到服务时，检查管理器实际读取的配置。打包版 Codex 可能把 CLI 写入的 AppData 配置重定向到应用 LocalCache。用管理器连接设置，或在非打包终端填入实际监听地址，再用 MCP `agent_doctor` 检验。桌面认证通过后若模型应答失败，在 DSH 中检查供应商协议、凭据与会话选项，用实际模型执行一轮短消息。联调验收按任务 ID 核对会话和回报，分别验证新建与复用。

管理器从持久事件读取指定请求轮次及终轮回报。重启后 `resume` 接上同一请求的监测。取消时按请求归属取消活动轮次或移除待处理消息，失败时检查桌面现场。

用户只要求创建或聊天时，MCP 用 `dsh_create`、`dsh_rename`、`dsh_send`、`dsh_reply`。MCP 需要实际调用方和在线管理器。CLI 可用以下命令直接联系桌面后台。

- `dsh-create --request-id <稳定标识> --title <会话名> [--project <工作区>]`
- `dsh-rename --session-id <准确ID> --title <新名称>`
- `dsh-send --json-file <UTF-8文件>`，字段 `session_id`、`request_id`、`message`
- `dsh-reply --session-id <准确ID> --request-id <原请求标识>`，该轮结束才返回 `completed=true`

新建或发信重试沿用原请求 ID。CLI 返回 `accepted` 表示桌面已受理，按对应请求读取回复。查看新会话时在 DSH 工作区内按标题定位。
