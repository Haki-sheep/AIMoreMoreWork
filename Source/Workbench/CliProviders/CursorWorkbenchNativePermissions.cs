using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexInstanceManager.Workbench;

internal static class CursorWorkbenchNativePermissions
{
    internal static Task<bool> HasPersistedFullPermissionAsync(string ExternalSessionId, CancellationToken Cancellation)
        => HasPersistedFullPermissionAsync(ExternalSessionId, ConfigRoot(), Cancellation);

    internal static async Task<bool> HasPersistedFullPermissionAsync(string ExternalSessionId, string ConfigRoot,
        CancellationToken Cancellation) => await ReadAcpSessionPermissionAsync(ExternalSessionId, ConfigRoot, Cancellation).ConfigureAwait(false) == true;

    private static async Task<bool?> ReadAcpSessionPermissionAsync(string ExternalSessionId, string ConfigRoot,
        CancellationToken Cancellation)
    {
        if (ExternalSessionId is not { Length: 36 } || !Guid.TryParseExact(ExternalSessionId, "D", out _) ||
            !Path.IsPathFullyQualified(ConfigRoot))
            throw new InvalidDataException("Cursor 原生会话标识或配置目录无效");

        string path = Path.Combine(ConfigRoot, "acp-sessions", ExternalSessionId, "store.db");
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var Token = Deadline.Token;
        try
        {
            return await Task.Run(() => ReadFullPermission(path, Token), Token).WaitAsync(Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException Error) when (!Cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("读取 Cursor 原生会话权限超时", Error);
        }
    }

    internal static async Task<bool> VerifyRelaySessionPermissionAsync(string ExternalSessionId, string Cwd, string ConfigRoot,
        bool RequirePrintIdentity, CancellationToken Cancellation)
    {
        var Acp = await ReadAcpSessionPermissionAsync(ExternalSessionId, ConfigRoot, Cancellation).ConfigureAwait(false);
        if (Acp == true) throw FullPermissionError();
        var Print = await ReadPrintSessionPermissionAsync(ExternalSessionId, Cwd, ConfigRoot, Cancellation).ConfigureAwait(false);
        if (Print == true) throw FullPermissionError();
        return Print.HasValue || (!RequirePrintIdentity && Acp.HasValue);
    }

    private static InvalidOperationException FullPermissionError() =>
        new("该 Cursor 工作台会话已启用过完全访问权限，请选择其他会话用于联调");

    internal static async Task<bool?> ReadPrintSessionPermissionAsync(string ExternalSessionId, string Cwd, string ConfigRoot,
        CancellationToken Cancellation)
    {
        if (!Guid.TryParseExact(ExternalSessionId, "D", out var Id) || !Path.IsPathFullyQualified(Cwd) ||
            !Path.IsPathFullyQualified(ConfigRoot)) return null;
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        Deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var Token = Deadline.Token;
        return await Task.Run(async () =>
        {
            string chatsPath = Path.Combine(ConfigRoot, "chats");
            if (!IsRegularDirectory(chatsPath)) return (bool?)null;
            bool? permission = null;
            foreach (string WorkspacePath in Directory.EnumerateDirectories(chatsPath))
            {
                Token.ThrowIfCancellationRequested();
                if (!IsRegularDirectory(WorkspacePath)) continue;
                string sessionPath = Path.Combine(WorkspacePath, Id.ToString("D"));
                if (!IsRegularDirectory(sessionPath)) continue;
                string metadataPath = Path.Combine(sessionPath, "meta.json");
                if (!IsRegularFile(metadataPath)) continue;
                await using var MetadataStream = File.Open(metadataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var Metadata = await JsonDocument.ParseAsync(MetadataStream, cancellationToken: Token).ConfigureAwait(false);
                string nativeCwd = Metadata.RootElement.Text("cwd");
                if (!Metadata.RootElement.Flag("hasConversation") || !Path.IsPathFullyQualified(nativeCwd) ||
                    !CliWorkbenchJson.MatchesCwd(nativeCwd, Cwd)) continue;
                if (permission.HasValue) throw new InvalidDataException("Cursor 本机存在重复的会话和目录记录");
                permission = ReadFullPermission(Path.Combine(sessionPath, "store.db"), Token, Id.ToString("D"));
            }
            return permission;
        }, Token).WaitAsync(Token).ConfigureAwait(false);
    }

    private static bool? ReadFullPermission(string PathValue, CancellationToken Cancellation, string? ExpectedId = null)
    {
        if (!IsRegularFile(PathValue))
        {
            if (ExpectedId is not null) throw new FileNotFoundException("Cursor 原生会话缺少数据库", PathValue);
            return null;
        }

        string walPath = PathValue + "-wal";
        bool hasWal = IsRegularFile(walPath);
        bool isFull;
        if (hasWal)
        {
            // 持有现存 WAL 文件与共享内存的读句柄 防止读期间重新创建 SQLite 旁文件
            string sharedMemoryPath = PathValue + "-shm";
            if (!IsRegularFile(sharedMemoryPath))
                throw new IOException("Cursor 原生会话的 SQLite WAL 缺少共享内存文件");
            using var Wal = File.Open(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var SharedMemory = File.Open(sharedMemoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            isFull = ReadMetadata(PathValue, Cancellation, ExpectedId);
        }
        else
        {
            // 无 WAL 时使用不可变读取 避免 SQLite 给已关闭的原生会话创建旁文件
            isFull = ReadMetadata(new Uri(PathValue).AbsoluteUri + "?immutable=1", Cancellation, ExpectedId);
            if (IsRegularFile(walPath))
                throw new IOException("读取期间 Cursor 原生会话被打开，请重试");
        }
        return isFull;
    }

    private static bool ReadMetadata(string DataSource, CancellationToken Cancellation, string? ExpectedId)
    {
        Cancellation.ThrowIfCancellationRequested();
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DataSource,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 1,
            Pooling = false
        }.ToString();
        try
        {
            using var Database = new SqliteConnection(connectionString);
            Database.Open();
            using var Command = Database.CreateCommand();
            Command.CommandText = "SELECT value FROM meta WHERE key = '0'";
            if (Command.ExecuteScalar() is not string encoded)
                throw new InvalidDataException("Cursor 原生会话缺少权限记录");
            Cancellation.ThrowIfCancellationRequested();

            using var Metadata = JsonDocument.Parse(Convert.FromHexString(encoded));
            var Record = Metadata.RootElement;
            if (Record.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Cursor 原生会话权限记录格式无效");
            if (ExpectedId is not null && !Record.Text("agentId").Equals(ExpectedId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Cursor 原生数据库的会话 ID 与目录不一致");
            bool legacyFull = Record.TryGetProperty("mode", out var Mode) &&
                Mode.ValueKind == JsonValueKind.String && Mode.GetString() == "auto-run";
            if (Record.TryGetProperty("isRunEverything", out var Flag) &&
                Flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return legacyFull || Flag.GetBoolean();
            if (legacyFull && Flag.ValueKind == JsonValueKind.Undefined) return true;
            throw new InvalidDataException("Cursor 原生会话权限字段无效");
        }
        catch (SqliteException Error)
        {
            throw new IOException("无法读取 Cursor 原生会话权限", Error);
        }
        catch (Exception Error) when (Error is FormatException or JsonException)
        {
            throw new InvalidDataException("Cursor 原生会话权限记录格式无效", Error);
        }
    }

    private static bool IsRegularFile(string PathValue)
    {
        try
        {
            var Attributes = File.GetAttributes(PathValue);
            if ((Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Cursor 原生会话文件路径无效");
            return true;
        }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool IsRegularDirectory(string PathValue)
    {
        try
        {
            return (File.GetAttributes(PathValue) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception Error) when (Error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static string ConfigRoot()
    {
        string? root = Environment.GetEnvironmentVariable("CURSOR_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(root)) return root;
        root = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(root)) return Path.Combine(root, "cursor");
        root = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        return Path.Combine(string.IsNullOrEmpty(root) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : root, ".cursor");
    }
}
