using System.Diagnostics;
using System.Security.Cryptography;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchSessionStore
{
    private bool attachmentCleanupPending;

    internal static bool IsAttachmentId(string Id)
        => Id.Length == 32 && Id.All(Value => Value is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal WorkbenchStoredAttachment SaveAttachment(string SeatId, string FileName, string MimeType, byte[] DataList)
    {
        lock (Gate)
        {
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string path = AttachmentPath(SeatId, id, MimeType);
            string folder = Path.GetDirectoryName(path)!;
            WorkbenchStoredAttachment.VerifyPath(path);
            Directory.CreateDirectory(folder);
            WorkbenchStoredAttachment.VerifyPath(path);
            using (var Stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try { Stream.Write(DataList); Stream.Flush(flushToDisk: true); }
                catch { Stream.Dispose(); File.Delete(path); throw; }
            }
            try
            {
                Execute("INSERT INTO workbench_attachments VALUES($id, $seat, $name, $mime, $size)",
                    ("$id", id), ("$seat", SeatId), ("$name", FileName), ("$mime", MimeType), ("$size", DataList.LongLength));
                return Attachment(SeatId, id, FileName, MimeType, DataList.LongLength);
            }
            catch { File.Delete(path); throw; }
        }
    }

    internal WorkbenchStoredAttachment? FindAttachment(string Id) => Read(
        "SELECT seat_id, file_name, mime_type, size_bytes FROM workbench_attachments WHERE attachment_id=$id",
        Reader => Attachment(Reader.GetString(0), Id, Reader.GetString(1), Reader.GetString(2), Reader.GetInt64(3)),
        [("$id", Id)]).SingleOrDefault();

    private WorkbenchStoredAttachment Attachment(string SeatId, string Id, string FileName, string MimeType, long SizeBytes)
        => new(Id, SeatId, FileName, MimeType, AttachmentPath(SeatId, Id, MimeType), SizeBytes, "/attachments/" + Id);

    private string AttachmentPath(string SeatId, string Id, string MimeType)
    {
        if (SeatId.Length == 0 || !SeatId.All(Value => char.IsAsciiLetterOrDigit(Value) || Value is '_' or '-') || !IsAttachmentId(Id))
            throw new InvalidDataException("图片附件的席位或附件 ID 无效");
        string extension = MimeType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => throw new InvalidDataException("图片附件的 MIME 类型无效")
        };
        return Path.Combine(Path.GetDirectoryName(DatabasePath)!, "attachments", SeatId, Id + extension);
    }

    private void DeleteWithAttachments(string Sql, string Id)
    {
        lock (Gate)
        {
            Execute(Sql, ("$id", Id));
            attachmentCleanupPending = true;
            if (Transaction is null) DrainAttachmentCleanupIfPending();
        }
    }

    private void DrainAttachmentCleanupIfPending()
    {
        if (attachmentCleanupPending) DrainAttachmentCleanup();
    }

    private void DrainAttachmentCleanup()
    {
        attachmentCleanupPending = false;
        var EntryList = Read("SELECT attachment_id, seat_id, mime_type FROM workbench_attachment_cleanup",
            Reader => (Id: Reader.GetString(0), Path: AttachmentPath(Reader.GetString(1), Reader.GetString(0), Reader.GetString(2))), []);
        foreach (var Entry in EntryList)
        {
            try
            {
                WorkbenchStoredAttachment.VerifyPath(Entry.Path);
                if (Directory.Exists(Path.GetDirectoryName(Entry.Path)!)) File.Delete(Entry.Path);
                Execute("DELETE FROM workbench_attachment_cleanup WHERE attachment_id=$id", ("$id", Entry.Id));
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Workbench attachment cleanup {0}: {1}", Entry.Id, Error.Message);
            }
        }
    }
}
