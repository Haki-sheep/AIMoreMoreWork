using System.Collections.Concurrent;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class CursorAcpVersionException(string Message) : Exception(Message);

internal sealed class CursorWorkbenchEndpoint(string CliPath, string ModeDetail, JsonRpcStdioClient? Rpc, JsonElement Capabilities) : IDisposable
{
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(12);
    public string CliPath { get; } = CliPath;
    public string ModeDetail { get; } = ModeDetail;
    public JsonRpcStdioClient? Rpc { get; } = Rpc;
    public bool IsHealthy => Rpc?.IsHealthy ?? true;
    public bool CanLoad => Capabilities.Flag("loadSession");
    public bool CanList => Capabilities.Field("sessionCapabilities").Has("list");
    public bool CanSendImages => Capabilities.Field("promptCapabilities").Flag("image");
    public bool CanSelectModel => Rpc is null || SessionConfigDict.Values.Any(Config => ModelConfig(Config).Has("id") || Config.Has("models"));
    public ConcurrentDictionary<string, JsonElement> SessionConfigDict { get; } = new(StringComparer.Ordinal);
    public CursorWorkbenchModels? Models { get; set; }

    public void Dispose() => Rpc?.Dispose();

    public static async Task<CursorWorkbenchEndpoint> StartAcpAsync(string PathValue, string Cwd, CancellationToken Cancellation,
        eWorkbenchPermissionMode Mode = eWorkbenchPermissionMode.Auto)
    {
        Cancellation.ThrowIfCancellationRequested();
        var Info = CursorCli.StartInfo(PathValue, Cwd, AcpArguments(Mode));
        var Client = new JsonRpcStdioClient(Info, "Cursor ACP", true);
        try
        {
            var Response = await Client.RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false },
                clientInfo = new { name = "aimoremorework_workbench", version = WorkbenchProtocol.Version }
            }, Cancellation, RpcTimeout).ConfigureAwait(false);
            var Version = Response.Field("protocolVersion");
            if (Version.ValueKind != JsonValueKind.Number || Version.GetInt32() != 1)
                throw new CursorAcpVersionException("Cursor ACP 握手未协商到协议版本 1 " + Version.Display());
            return new(PathValue, "ACP v1 · stdio", Client, Response.Field("agentCapabilities"));
        }
        catch { Client.Dispose(); throw; }
    }

    internal static string[] AcpArguments(eWorkbenchPermissionMode Mode) => Mode switch
    {
        eWorkbenchPermissionMode.Ask => ["--sandbox", "enabled", "acp"],
        eWorkbenchPermissionMode.Auto => ["acp"],
        eWorkbenchPermissionMode.Full => ["--force", "--sandbox", "disabled", "acp"],
        _ => throw new ArgumentOutOfRangeException(nameof(Mode))
    };

    public async Task SelectModelAsync(string SessionId, string Model, JsonElement Config, CancellationToken Cancellation)
    {
        if (Model.Length == 0) return;
        var Option = ModelConfig(Config);
        if (Option.Has("id"))
        {
            if (Model == "auto" && Option.Field("options").Elements().Any(Item => Item.Text("value") == "default")) Model = "default";
            if (Option.Text("currentValue") == Model) return;
            var Response = await Rpc!.RequestAsync("session/set_config_option", new { sessionId = SessionId, configId = Option.RequiredText("id"), value = Model },
                Cancellation, RpcTimeout).ConfigureAwait(false);
            if (Response.Has("configOptions")) SessionConfigDict[SessionId] = Response;
            return;
        }
        if (Config.Has("models"))
        {
            if (Model == "auto" && Config.Field("models").Field("availableModels").Elements().Any(Item => Item.Text("modelId") == "default")) Model = "default";
            if (Config.Field("models").Text("currentModelId") == Model) return;
            await Rpc!.RequestAsync("session/set_model", new { sessionId = SessionId, modelId = Model }, Cancellation, RpcTimeout).ConfigureAwait(false);
            return;
        }
        throw new NotSupportedException("当前 Cursor ACP 会话未提供模型选择 " + Model);
    }

    private static JsonElement ModelConfig(JsonElement Config)
        => Config.Field("configOptions").Elements().FirstOrDefault(Option => Option.Text("category") == "model" && Option.Text("type") == "select");
}
