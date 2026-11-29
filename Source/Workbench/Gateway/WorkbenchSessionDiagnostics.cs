using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public enum eWorkbenchDiagnosisCategory
{
    AgentCommand,
    ShellEnvironment,
    DependencyUnavailable,
    ExternalService,
    Product,
    Unknown
}

public sealed record WorkbenchDiagnosis(eWorkbenchDiagnosisCategory Category, string Evidence, string Detail, string? ProductNote = null);

public sealed record WorkbenchToolFailure(
    string ItemId, string TurnId, string ToolName, DateTimeOffset RecordedAt, WorkbenchDiagnosis Diagnosis);

public sealed record WorkbenchRequestIssue(
    string ClientRequestId, string? TurnId, eWorkbenchCommandState State, DateTimeOffset RecordedAt, WorkbenchDiagnosis Diagnosis);

public sealed record WorkbenchSessionDeliveryLock(string OriginSeatId, string ClientRequestId, DateTimeOffset RecordedAt);

public sealed record WorkbenchSessionDiagnosticReport(
    string SeatId, string? ExternalSessionId, string SessionTitle, string ProjectTitle, string InstanceId,
    eWorkbenchProviderKind Provider, int ToolCount, int FailureCount, List<WorkbenchToolFailure> Failures,
    List<WorkbenchRequestIssue> RequestIssues, List<WorkbenchSessionDeliveryLock> DeliveryLocks);

public static class WorkbenchSessionDiagnostics
{
    private const string ReceiptMismatch = "供应商回执与发起请求不匹配";

    public static WorkbenchSessionDiagnosticReport Read(string Selector, string? Project = null, string? DatabasePath = null)
    {
        var Snapshot = WorkbenchSessionStore.ReadDiagnostics(Selector, Project, DatabasePath);
        var Seat = Snapshot.Seat;
        string title = Snapshot.Group.Kind == eWorkbenchGroupKind.Single ? Snapshot.Group.Title : Seat.Title;
        var FailureList = Snapshot.ToolItemList
            .Where(Item => Item.Status == eWorkbenchItemStatus.Failed || Item.Tool?.IsError == true)
            .Select(Item => new WorkbenchToolFailure(Item.ItemId, Item.TurnId, Item.Tool?.Name ?? "未知工具",
                Item.UpdatedAt, DiagnoseTool(Item.Tool)))
            .ToList();
        var RequestIssueList = Snapshot.ReceiptList
            .Where(Receipt => Receipt.State is eWorkbenchCommandState.Failed or eWorkbenchCommandState.DeliveryUnknown)
            .Select(Receipt => new WorkbenchRequestIssue(Receipt.ClientRequestId, Receipt.TurnId, Receipt.State,
                Receipt.UpdatedAt, DiagnoseReceipt(Receipt)))
            .ToList();
        var DeliveryLockList = Snapshot.DeliveryLockList.Select(Lock => new WorkbenchSessionDeliveryLock(
            Lock.SeatId, Lock.ClientRequestId, Lock.UpdatedAt)).ToList();
        return new(Seat.Id, Seat.ExternalSessionId, title, Snapshot.Workspace.Name, Seat.InstanceId, Seat.Provider,
            Snapshot.ToolItemList.Count, FailureList.Count, FailureList, RequestIssueList, DeliveryLockList);
    }

    private static WorkbenchDiagnosis DiagnoseTool(WorkbenchToolDetail? Tool)
    {
        if (Tool is null) return new(eWorkbenchDiagnosisCategory.Unknown, "失败状态", "工作台记录缺少工具详情");
        string output = Tool.OutputText;
        bool isShell = Tool.Name is "commandExecution" or "exec_command" or "shell_command" or "bash" or "Bash" or "runCommand";
        string kind = "";
        if (Tool.Name == "runCommand" && ReadJson(output).Text("full") is { Length: > 0 } fullOutput)
        {
            output = fullOutput;
            const string Marker = "Command output:";
            int start = output.LastIndexOf(Marker, StringComparison.Ordinal);
            if (start >= 0)
            {
                var Error = ReadJson(output[(start + Marker.Length)..]);
                kind = Error.Text("error_kind");
                if (Error.Text("error") is { Length: > 0 } message) output = message;
            }
        }
        if (isShell)
        {
            if (Has(output, "CommandNotFoundException") || Has(output, "is not recognized as an internal or external command"))
                return new(eWorkbenchDiagnosisCategory.ShellEnvironment, WithExitCode(Tool.InputJson, "命令找不到"),
                    "会话的 Shell 无法解析可执行命令，请检查命令名称、安装路径和当时的 PATH");
            if (Has(output, "ParserError") || Has(output, "ParameterBindingException") || Has(output, "NamedParameterNotFound"))
                return new(eWorkbenchDiagnosisCategory.AgentCommand, WithExitCode(Tool.InputJson, "Shell 解析或参数绑定失败"),
                    "命令在解析或绑定参数时失败，请核对 Shell 版本、参数名和引号");
            if (Has(Tool.InputJson, "-ErrorAction SilentlyContinue") && !Has(output, "Exception"))
                return new(eWorkbenchDiagnosisCategory.Unknown, WithExitCode(Tool.InputJson, "命令使用了 -ErrorAction SilentlyContinue"),
                    "历史记录里只有失败状态和可见输出，请核对命令传入的路径及被静默处理的错误");
        }

        if (Tool.Name.Contains("codex_with_chatgpt", StringComparison.OrdinalIgnoreCase) &&
            Has(output, "Mcp error: -32603: Internal error"))
            return new(eWorkbenchDiagnosisCategory.ExternalService, "ChatGPT 连接器返回 MCP -32603",
                "错误出在连接器调用，当前历史未记录连接器内部根因");

        string? notice = Tool.Name is ("agent_sessions" or "agent_projects" or "agent_instances") &&
            Has(output, "请确认管理器正在运行") && Has(output, "保留 request_id 重试")
            ? "只读查询收到派发重试提示，请按实际错误查找原因" : null;
        if (Tool.Name.StartsWith("agent_", StringComparison.Ordinal) || Tool.Name.StartsWith("dsh_", StringComparison.Ordinal) ||
            Tool.Name.StartsWith("relay_", StringComparison.Ordinal)) kind = ReadRelayErrorKind(output);
        var Diagnosis = DiagnoseFailure(output, kind);
        return Diagnosis with { Evidence = isShell ? WithExitCode(Tool.InputJson, Diagnosis.Evidence) : Diagnosis.Evidence, ProductNote = notice };
    }

    private static WorkbenchDiagnosis DiagnoseReceipt(WorkbenchCommandReceipt Receipt)
    {
        if (Receipt.State == eWorkbenchCommandState.DeliveryUnknown)
            return new(eWorkbenchDiagnosisCategory.Unknown, "工作台回执 DeliveryUnknown", "轮次结果待确认，请按原请求 ID 核对");
        if (Receipt.ErrorMessage == ReceiptMismatch)
            return new(eWorkbenchDiagnosisCategory.Product, ReceiptMismatch, "工作台校验返回的轮次回执时发现标识与请求不一致");
        return DiagnoseFailure(Receipt.ErrorMessage);
    }

    private static WorkbenchDiagnosis DiagnoseFailure(string Output, string Kind = "")
    {
        if (Has(Output, "没有找到匹配数据目录的 DSH 桌面后台进程") ||
            Has(Output, "DSH 本机服务尚未启动") ||
            Has(Output, "已找到 DSH 桌面后台进程 但尚无本机回环监听"))
            return new(eWorkbenchDiagnosisCategory.DependencyUnavailable, "DSH 桌面后台未就绪",
                "请检查 DeepSeek Harness 是否已启动，以及管理器选中的数据目录");
        if (Kind == RelayRequestException.ManagerUnavailable)
            return new(eWorkbenchDiagnosisCategory.DependencyUnavailable, "无法连接管理器服务", "工具尚未进入管理器服务，请检查管理器进程");
        if (Kind == RelayRequestException.DependencyUnavailable)
            return new(eWorkbenchDiagnosisCategory.DependencyUnavailable, "管理器报告依赖未就绪", "请核对工具所需的桌面端状态和连接配置");
        if (Kind == RelayRequestException.QueryFailed)
            return new(eWorkbenchDiagnosisCategory.Unknown, "没有取得工具查询结果", "请核对原查询的日志和依赖服务");
        if (Kind == RelayRequestException.DeliveryUncertain)
            return new(eWorkbenchDiagnosisCategory.Unknown, "管理器操作回执待确认", "请先按原请求核对操作结果");
        if (Kind == RelayRequestException.InvalidRequest)
            return new(eWorkbenchDiagnosisCategory.AgentCommand, "管理器请求超出输入限制", "请核对工具参数和请求大小");

        return new(eWorkbenchDiagnosisCategory.Unknown, "已有失败记录", "当前记录不足以区分命令、环境或产品故障");
    }

    private static string WithExitCode(string Input, string Evidence)
    {
        var Code = ReadJson(Input).Field("exitCode");
        return Code.ValueKind == JsonValueKind.Number && Code.TryGetInt32(out int exitCode)
            ? "进程退出码 " + exitCode + "；" + Evidence : Evidence;
    }

    private static string ReadRelayErrorKind(string Output)
    {
        var Error = ReadJson(Output);
        string kind = Error.Text("error_kind");
        if (kind.Length != 0) return kind;
        foreach (var Block in Error.Field("content").Elements())
        {
            if (Block.Text("type") != "text") continue;
            kind = ReadJson(Block.Text("text")).Text("error_kind");
            if (kind.Length != 0) return kind;
        }
        return "";
    }

    private static JsonElement ReadJson(string Text)
    {
        if (!Text.TrimStart().StartsWith('{')) return default;
        try
        {
            using var Document = JsonDocument.Parse(Text);
            return Document.RootElement.Clone();
        }
        catch (JsonException) { return default; }
    }

    private static bool Has(string Value, string Marker) => Value.Contains(Marker, StringComparison.OrdinalIgnoreCase);
}
