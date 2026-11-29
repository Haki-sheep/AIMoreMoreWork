using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace CodexInstanceManager.Workbench;

internal sealed class DshWorkbenchFollow : IDisposable
{
    private readonly ClientWebSocket Socket = new();
    private readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });
    private readonly string StreamId = Guid.NewGuid().ToString("D");
    private readonly byte[] BufferList = new byte[16384];

    public async Task OpenAsync(DshConnection Connection, string SessionId, CancellationToken Cancellation)
    {
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var Origin = DshDiscovery.ValidateOrigin(Connection.Origin.AbsoluteUri);
        var Endpoint = new UriBuilder(Origin)
        {
            Scheme = Origin.Scheme == "https" ? "wss" : "ws",
            Path = "/api/remote.mux"
        }.Uri;
        Socket.Options.SetRequestHeader("Origin", Origin.GetLeftPart(UriPartial.Authority));
        Socket.Options.SetRequestHeader("Cookie", ReadCookie(Connection));
        await Socket.ConnectAsync(Endpoint, Transport, Timeout.Token);
        var DataList = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "open",
            streamId = StreamId,
            endpoint = "session/follow",
            payload = new { args = new { request = new { address = new { kind = "session", sessionId = SessionId }, assistantStream = true, maxMessages = 100 } } }
        });
        await Socket.SendAsync(DataList.AsMemory(), WebSocketMessageType.Text, true, Timeout.Token);
    }

    public async Task<JsonElement> ReadAsync(CancellationToken Cancellation)
    {
        using var Frame = new MemoryStream();
        while (true)
        {
            var Result = await Socket.ReceiveAsync(BufferList.AsMemory(), Cancellation);
            if (Result.MessageType != WebSocketMessageType.Text) throw new IOException("DSH follow WebSocket 已关闭或返回了非文本帧");
            Frame.Write(BufferList, 0, Result.Count);
            if (Frame.Length > 32 * 1024 * 1024) throw new InvalidDataException("DSH follow 帧超过 32 MiB");
            if (Result.EndOfMessage) break;
        }

        Frame.Position = 0;
        using var Document = await JsonDocument.ParseAsync(Frame, cancellationToken: Cancellation);
        var Envelope = Document.RootElement;
        if (Envelope.DesktopText("streamId") != StreamId) throw new InvalidDataException("DSH follow 返回了其他逻辑流的帧");
        var Value = Envelope.DesktopField("value");
        if (Envelope.DesktopText("type") == "item" && Value.ValueKind == JsonValueKind.Object) return Value.Clone();
        var Error = Envelope.DesktopField("error");
        throw new IOException("DSH follow 已结束 " + Error.DesktopText("code") + " " + Error.DesktopText("message"));
    }

    public void Dispose()
    {
        Socket.Dispose();
        Transport.Dispose();
    }

    // 与 DshDesktopClient.ReadCookie 使用相同的回环认证格式
    private static string ReadCookie(DshConnection Connection)
    {
        var Yaml = new YamlStream();
        using var Reader = File.OpenText(Path.Combine(Connection.HomePath, ".credentials.yaml"));
        Yaml.Load(Reader);
        var Root = (YamlMappingNode)Yaml.Documents.Single().RootNode;
        YamlNode Child(YamlNode Parent, string Name) => ((YamlMappingNode)Parent).Children.TryGetValue(new YamlScalarNode(Name), out var Node)
            ? Node : throw new InvalidDataException("DSH 认证记录缺少 " + Name);
        string Scalar(YamlNode Parent, string Name) => ((YamlScalarNode)Child(Parent, Name)).Value ?? throw new InvalidDataException("DSH 认证字段为空 " + Name);
        if (Scalar(Root, "version") != "1") throw new InvalidDataException("不支持的 DSH 凭据文档版本");
        var Record = Child(Child(Root, "records"), "client-connection/browser-session");
        var Payload = Child(Record, "payload");
        if (Scalar(Record, "kind") != "grant" || Scalar(Payload, "version") != "1") throw new InvalidDataException("不支持的 DSH 桌面认证记录版本");
        string secret = Scalar(Payload, "secret");
        byte[] SecretList = Convert.FromBase64String(secret.Replace('-', '+').Replace('_', '/') + new string('=', (4 - secret.Length % 4) % 4));
        try
        {
            if (SecretList.Length != 32) throw new InvalidDataException("DSH 桌面认证凭据长度错误");
            string authority = Connection.Origin.Authority.ToLowerInvariant();
            string audience = Connection.Origin.Scheme == "https" ? "https://" + authority : authority;
            long issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000;
            string body = Base64(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, authority = audience, issuedAt, expiresAt = issuedAt + 60_000 }));
            return "dsh-auth-" + Base64(SHA256.HashData(Encoding.UTF8.GetBytes(audience))) + "=v1." + body + "." +
                Base64(HMACSHA256.HashData(SecretList, Encoding.UTF8.GetBytes(body)));
        }
        finally { CryptographicOperations.ZeroMemory(SecretList); }
    }

    private static string Base64(byte[] ValueList) => Convert.ToBase64String(ValueList).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
