# Cursor CLI 联调

使用 `instance=cursor`。首次或故障时用 `doctor --instance cursor` 核对 CLI 版本与登录。通过 Cursor 官方 CLI 登录，命令名冲突时指定实际 `cursor-agent` 完整路径。无需启动 Cursor 编辑器。

新建填 `create_title` 与存在的绝对 `cwd`，后者可使用实例管理中的 Cursor 默认目录。可加 `model` 或绝对路径 `cursor_cli_path`，复用时沿用登记的目录、模型和 CLI。`sessions --instance cursor [--session <准确ID或完整名称>]` 只查管理器登记的 CLI 会话。

只读任务用 Cursor ask 模式，写入任务用 `--force` 自动执行授权范围内的操作。使用 `workspace` 声明，项目的写入隔离约定照常生效。管理器在 CLI 初始化事件确认会话 ID 后上报开工并读取终轮回报，无需执行端回调。

实例管理中可设置自动弹出只读日志窗口，关闭后任务继续。`.log` 为可读日志，`.jsonl` 保存原始事件，两者在联调记录清理后保留。

`open --instance cursor --session-id <ID>` 打开已登记会话的交互终端，运行中的会话需先释放。`cancel`、超时或管理器退出会关闭其启动的进程树并保留产物。重启后原执行记录显示阻塞，先核查历史和产物，再用 `resume --task-id <原ID>` 续跑。
