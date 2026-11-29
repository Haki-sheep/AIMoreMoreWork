using System.Net;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private static readonly Dictionary<string, Lazy<byte[]>> AvatarDict = new[] { "codex", "claude", "deepseek", "gemini", "grok" }
        .Concat(Enum.GetValues<eAppIconPeriod>().Select(AppArtwork.AvatarName))
        .ToDictionary(Name => "/avatars/" + Name + ".png", Name => new Lazy<byte[]>(() => ReadAvatar(Name)), StringComparer.Ordinal);

    private static byte[] ReadAvatar(string Name)
    {
        using var Source = typeof(WorkbenchGatewayServer).Assembly.GetManifestResourceStream("MmAgentWork.Avatar." + Name)
            ?? throw new InvalidDataException("缺少内置头像 " + Name);
        using var Output = new MemoryStream();
        Source.CopyTo(Output);
        return Output.ToArray();
    }

    private static async Task ServeAvatarAsync(HttpListenerContext Context, string PathValue, CancellationToken Cancellation)
    {
        if (Context.Request.HttpMethod is not ("GET" or "HEAD")) throw new ApiError(405, "method_not_allowed", "头像仅接受 GET 和 HEAD");
        if (!AvatarDict.TryGetValue(PathValue, out var Avatar)) throw NotFound("头像不存在");
        byte[] ContentList = Avatar.Value;
        Context.Response.ContentType = "image/png";
        Context.Response.ContentLength64 = ContentList.Length;
        Context.Response.Headers["Cache-Control"] = "public, max-age=86400";
        Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (Context.Request.HttpMethod == "GET")
            await Context.Response.OutputStream.WriteAsync(ContentList.AsMemory(), Cancellation).ConfigureAwait(false);
    }
}
