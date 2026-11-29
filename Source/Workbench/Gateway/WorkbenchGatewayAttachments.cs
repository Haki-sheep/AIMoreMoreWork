using System.Net;
using System.Text.Json;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchGatewayServer
{
    private const int MaxAttachmentBytes = 10 * 1024 * 1024;
    private const int MaxAttachmentRequestBytes = 16 * 1024 * 1024;
    private const int MaxAttachmentsPerMessage = 8;
    private static readonly byte[] PngSignatureList = [137, 80, 78, 71, 13, 10, 26, 10];

    private async Task<WorkbenchImageAttachment> UploadAttachmentAsync(HttpListenerRequest Request, string SeatId, CancellationToken Cancellation)
    {
        lock (SeatGate) RequireSeat(SeatId);
        if (Store is not WorkbenchSessionStore Database)
            throw new ApiError(503, "attachments_unavailable", "当前工作台没有附件存储");
        var Body = await ReadBodyAsync(Request, Cancellation, MaxBytes: MaxAttachmentRequestBytes).ConfigureAwait(false);
        string fileName = RequiredText(Body, "fileName");
        if (fileName.Length > 255 || fileName is "." or ".." || fileName.Any(Value => char.IsControl(Value) || Value is '/' or '\\' or ':'))
            throw BadRequest("图片文件名无效");
        string mimeType = RequiredText(Body, "mimeType").ToLowerInvariant();
        if (mimeType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
            throw new ApiError(400, "invalid_attachment_type", "只支持 PNG、JPEG、WebP 和 GIF 图片");
        string data = RequiredText(Body, "dataBase64");
        if (data.Length > (MaxAttachmentBytes + 2) / 3 * 4)
            throw new ApiError(400, "attachment_too_large", "单张图片超过 10 MiB");
        byte[] DataList;
        try { DataList = Convert.FromBase64String(data); }
        catch (FormatException) { throw BadRequest("图片 dataBase64 无效"); }
        if (DataList.Length > MaxAttachmentBytes)
            throw new ApiError(400, "attachment_too_large", "单张图片超过 10 MiB");
        if (!MatchesImageSignature(mimeType, DataList))
            throw new ApiError(400, "invalid_attachment_type", "图片文件头与 MIME 类型不匹配");
        lock (SeatGate)
        {
            RequireSeat(SeatId);
            return Database.SaveAttachment(SeatId, fileName, mimeType, DataList).ToWire();
        }
    }

    private static bool MatchesImageSignature(string MimeType, ReadOnlySpan<byte> Data) => MimeType switch
    {
        "image/png" => Data.StartsWith(PngSignatureList),
        "image/jpeg" => Data.Length >= 3 && Data[0] == 0xff && Data[1] == 0xd8 && Data[2] == 0xff,
        "image/webp" => Data.Length >= 12 && Data.StartsWith("RIFF"u8) && Data[8..].StartsWith("WEBP"u8),
        "image/gif" => Data.StartsWith("GIF87a"u8) || Data.StartsWith("GIF89a"u8),
        _ => false
    };

    private async Task ServeAttachmentAsync(HttpListenerContext Context, string Id, CancellationToken Cancellation)
    {
        var Request = Context.Request;
        if (Request.HttpMethod is not ("GET" or "HEAD"))
            throw new ApiError(405, "method_not_allowed", "附件预览仅支持 GET 和 HEAD");
        string authority = BaseUri.GetLeftPart(UriPartial.Authority);
        string? origin = Request.Headers["Origin"];
        string? referer = Request.Headers["Referer"];
        string? fetchSite = Request.Headers["Sec-Fetch-Site"];
        if ((origin is not null && !string.Equals(NormalizeOrigin(origin), authority, StringComparison.OrdinalIgnoreCase)) ||
            (referer is not null && (!Uri.TryCreate(referer, UriKind.Absolute, out var Source) ||
                !string.Equals(Source.GetLeftPart(UriPartial.Authority), authority, StringComparison.OrdinalIgnoreCase))) ||
            (fetchSite is not null && fetchSite is not ("same-origin" or "none")))
            throw new ApiError(403, "invalid_attachment_origin", "图片预览仅允许工作台同源访问");

        Context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        Context.Response.Headers["Cache-Control"] = "no-store";
        Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var Attachment = WorkbenchSessionStore.IsAttachmentId(Id) ? (Store as WorkbenchSessionStore)?.FindAttachment(Id) : null;
        if (Attachment is null) throw NotFound("图片附件不存在");
        FileStream FileStream;
        try { FileStream = Attachment.OpenRead(); }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException) { throw NotFound("图片附件不存在"); }
        await using (FileStream)
        {
            Context.Response.ContentType = Attachment.MimeType;
            Context.Response.ContentLength64 = Attachment.SizeBytes;
            if (Request.HttpMethod == "GET")
                await FileStream.CopyToAsync(Context.Response.OutputStream, Cancellation).ConfigureAwait(false);
        }
    }

    private static List<string> ReadAttachmentIds(JsonElement Body)
    {
        var ValueList = Field(Body, "attachmentIds");
        if (ValueList.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (ValueList.ValueKind != JsonValueKind.Array || ValueList.GetArrayLength() > MaxAttachmentsPerMessage)
            throw BadRequest("attachmentIds 必须是数组 每条消息最多 8 张图片");
        var IdList = new List<string>();
        foreach (var Value in ValueList.EnumerateArray())
        {
            if (Value.ValueKind != JsonValueKind.String || Value.GetString() is not { } Id ||
                !WorkbenchSessionStore.IsAttachmentId(Id) || IdList.Contains(Id, StringComparer.Ordinal))
                throw BadRequest("attachmentIds 含无效或重复附件 ID");
            IdList.Add(Id);
        }
        return IdList;
    }

    private IReadOnlyList<WorkbenchStoredAttachment> ResolveAttachments(string SeatId, List<string> IdList)
    {
        if (IdList.Count == 0) return [];
        var AttachmentList = new List<WorkbenchStoredAttachment>(IdList.Count);
        foreach (string Id in IdList)
        {
            var Attachment = (Store as WorkbenchSessionStore)?.FindAttachment(Id);
            if (Attachment is null || Attachment.SeatId != SeatId)
                throw new ApiError(400, "invalid_attachment", "图片附件不存在或不属于当前席位");
            try { using var Stream = Attachment.OpenRead(); }
            catch (IOException) { throw new ApiError(400, "invalid_attachment", "原始图片附件已无法读取"); }
            AttachmentList.Add(Attachment);
        }
        return AttachmentList;
    }
}
