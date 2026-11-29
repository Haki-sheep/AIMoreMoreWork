using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private sealed record OutputTicket(string SeatId, string? Path, string? ItemId, DateTimeOffset ExpiresAt);

    private readonly object OutputGate = new();
    private readonly Dictionary<string, OutputTicket> OutputTicketDict = new(StringComparer.Ordinal);

    private object PrepareOutputPreview(string SeatId, JsonElement Body)
    {
        string path = ResolveOutput(SeatId, Body);
        if (OutputMimeType(path) is null) throw BadRequest("此文件类型不支持内嵌预览");
        var Now = DateTimeOffset.UtcNow;
        string id;
        lock (OutputGate)
        {
            foreach (var Entry in OutputTicketDict.Where(Entry => Entry.Value.ExpiresAt <= Now).ToArray())
                OutputTicketDict.Remove(Entry.Key);
            string? sourcePath = OptionalText(Body, "path");
            string? itemId = OptionalText(Body, "itemId");
            foreach (var Entry in OutputTicketDict)
            {
                if (Entry.Value.SeatId == SeatId && Entry.Value.Path == sourcePath && Entry.Value.ItemId == itemId)
                    return new { path, url = "/outputs/" + Entry.Key };
            }
            if (OutputTicketDict.Count >= 512)
                OutputTicketDict.Remove(OutputTicketDict.MinBy(Entry => Entry.Value.ExpiresAt).Key);
            id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            OutputTicketDict.Add(id, new(SeatId, sourcePath, itemId, Now.AddHours(8)));
        }
        return new { path, url = "/outputs/" + id };
    }

    private string ResolveOutput(string SeatId, JsonElement Body) =>
        ResolveOutput(SeatId, OptionalText(Body, "path"), OptionalText(Body, "itemId"));

    private string ResolveOutput(string SeatId, string? PathValue, string? ItemId)
    {
        if ((PathValue is null) == (ItemId is null)) throw BadRequest("必须指定一个输出路径或生成项目");
        WorkbenchSeatSession Seat;
        string root;
        lock (SeatGate)
        {
            Seat = RequireSeat(SeatId);
            root = RequireWorkspace(Seat.WorkspaceId).RootPath;
        }
        string? generatedRoot = GetGeneratedImageRoot(Seat);
        if (ItemId is not null)
        {
            if (generatedRoot is null || ItemId.Length > 100 ||
                !ItemId.All(Character => char.IsAsciiLetterOrDigit(Character) || Character is '-' or '_') ||
                FindItem(SeatId, ItemId) is not { Kind: eWorkbenchItemKind.ToolCall, Status: eWorkbenchItemStatus.Completed,
                    Tool: { Name: "imageGeneration", IsError: false } Tool })
                throw NotFound("此席位没有对应的生成图片");
            string? saved = Tool.OutputText.Length <= 2048 ? LocalOutputPath(Tool.OutputText, generatedRoot) : null;
            if (saved is not null && ManagerPaths.IsUnder(saved, generatedRoot) &&
                OutputMimeType(saved)?.StartsWith("image/", StringComparison.Ordinal) == true)
                return VerifyOutputPath(saved);
            return VerifyOutputPath(Path.Combine(generatedRoot, ItemId + ".png"));
        }

        string? path = LocalOutputPath(PathValue!, root);
        if (path is null || (!ManagerPaths.IsUnder(path, root) &&
            (generatedRoot is null || !ManagerPaths.IsUnder(path, generatedRoot) ||
                OutputMimeType(path)?.StartsWith("image/", StringComparison.Ordinal) != true)))
            throw new ApiError(403, "output_outside_workspace", "文件须位于当前工作区或此会话的生成图片目录");
        return VerifyOutputPath(path);
    }

    private string? GetGeneratedImageRoot(WorkbenchSeatSession Seat)
    {
        if (Seat.Provider != eWorkbenchProviderKind.Codex || !Guid.TryParseExact(Seat.ExternalSessionId, "D", out _)) return null;
        string? home = LoadSettings().InstanceList.Find(Profile => Profile.Id == Seat.InstanceId)?.HomePath;
        return LocalConfigPath(home) is { } path ? Path.Combine(path, "generated_images", Seat.ExternalSessionId!) : null;
    }

    private static string? LocalOutputPath(string Value, string Root)
    {
        if (Value.Length is 0 or > 2048 || Value.Any(Character => char.IsControl(Character) || Character is '"' or '<' or '>' or '|' or '?' or '*'))
            return null;
        string path = Value.Replace('/', '\\');
        bool absolute = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        string relative = absolute ? path[3..] : path;
        if (relative.Contains(':') || relative.StartsWith('\\') ||
            relative.Split('\\').Any(Part => Part.Length == 0 || Part != "." && (Part.EndsWith('.') || Part.EndsWith(' ')) ||
                IsWindowsDeviceName(Part)))
            return null;
        try { return Path.GetFullPath(path, Path.GetFullPath(Root)); }
        catch (Exception Error) when (Error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool IsWindowsDeviceName(string Part)
    {
        string name = Part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³');
    }

    private static string VerifyOutputPath(string PathValue)
    {
        if (!File.Exists(PathValue)) throw NotFound("输出文件不存在");
        try
        {
            return VerifyOutputPath(PathValue, ExplorerDesktopLaunch.ResolveExistingFile(PathValue));
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new ApiError(409, "output_unavailable", "无法读取输出文件 " + Error.Message);
        }
    }

    private static string VerifyOutputPath(string Expected, string Actual)
    {
        if (!string.Equals(Expected, Actual, StringComparison.OrdinalIgnoreCase))
            throw new ApiError(403, "output_link", "输出路径经过链接或指向其他文件");
        return Actual;
    }

    private static void RevealOutput(string PathValue)
    {
        var Start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = false };
        Start.ArgumentList.Add("/select,");
        Start.ArgumentList.Add(PathValue);
        using var Explorer = Process.Start(Start);
    }

    private async Task ServeOutputAsync(HttpListenerContext Context, string Id, CancellationToken Cancellation)
    {
        var Request = Context.Request;
        var Response = Context.Response;
        if (Request.HttpMethod is not ("GET" or "HEAD")) throw new ApiError(405, "method_not_allowed", "输出预览仅支持 GET 和 HEAD");
        if (Request.Headers["Sec-Fetch-Site"] is { } FetchSite && FetchSite is not ("same-origin" or "none"))
            throw new ApiError(403, "invalid_output_origin", "输出预览仅允许工作台同源访问");
        OutputTicket? Ticket;
        lock (OutputGate) OutputTicketDict.TryGetValue(Id, out Ticket);
        if (Ticket is null || Ticket.ExpiresAt <= DateTimeOffset.UtcNow) throw NotFound("输出预览已失效");

        string path = ResolveOutput(Ticket.SeatId, Ticket.Path, Ticket.ItemId);
        string mime = OutputMimeType(path) ?? throw NotFound("输出文件不可预览");
        await using var Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
        VerifyOutputPath(path, ExplorerDesktopLaunch.ResolveExistingFile(Stream.SafeFileHandle));
        long length = Stream.Length;
        long start = 0;
        long count = length;
        Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["Accept-Ranges"] = "bytes";
        if (Request.Headers["Range"] is { } Range)
        {
            if (!TryOutputRange(Range, length, out start, out count))
            {
                Response.StatusCode = 416;
                Response.Headers["Content-Range"] = FormattableString.Invariant($"bytes */{length}");
                Response.ContentLength64 = 0;
                return;
            }
            Response.StatusCode = 206;
            Response.Headers["Content-Range"] = FormattableString.Invariant($"bytes {start}-{start + count - 1}/{length}");
        }
        Response.ContentType = mime;
        Response.ContentLength64 = count;
        if (Request.HttpMethod == "HEAD" || count == 0) return;
        Stream.Position = start;
        var BufferList = new byte[64 * 1024];
        while (count > 0)
        {
            int read = await Stream.ReadAsync(BufferList.AsMemory(0, (int)Math.Min(count, BufferList.Length)), Cancellation).ConfigureAwait(false);
            if (read == 0) { Response.Abort(); return; }
            await Response.OutputStream.WriteAsync(BufferList.AsMemory(0, read), Cancellation).ConfigureAwait(false);
            count -= read;
        }
    }

    private static bool TryOutputRange(string Value, long Length, out long Start, out long Count)
    {
        Start = 0;
        Count = 0;
        if (Length == 0 || !Value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var Pair = Value[6..].Split('-', 2);
        if (Pair.Length != 2) return false;
        if (Pair[0].Length == 0)
        {
            if (!TryOffset(Pair[1], out long suffix) || suffix == 0) return false;
            Count = Math.Min(suffix, Length);
            Start = Length - Count;
            return true;
        }
        if (!TryOffset(Pair[0], out Start) || Start >= Length) return false;
        long end = Length - 1;
        if (Pair[1].Length != 0 && (!TryOffset(Pair[1], out end) || end < Start)) return false;
        Count = Math.Min(end, Length - 1) - Start + 1;
        return true;
    }

    private static bool TryOffset(string Text, out long Offset) =>
        long.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out Offset);

    private static string? OutputMimeType(string PathValue) => Path.GetExtension(PathValue).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".ogv" => "video/ogg",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" or ".oga" => "audio/ogg",
        ".m4a" => "audio/mp4",
        ".flac" => "audio/flac",
        _ => null
    };
}
