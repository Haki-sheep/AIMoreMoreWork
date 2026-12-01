using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexInstanceManager.Workbench;

public interface IOpenCodeCli
{
    string Path { get; }
    Task<Uri> ReadServiceAddressAsync(CancellationToken Cancellation);
    Task<string> CreatePairingCodeAsync(CancellationToken Cancellation);
}

public sealed class OpenCodeConnectionOptions
{
    public static OpenCodeConnectionOptions Default { get; } = new();
    public string CredentialPath { get; init; } = OpenCodeCredentialStore.DefaultPath;
    public Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
    public Func<CancellationToken, Task<IOpenCodeCli?>> LocateCli { get; init; } = OpenCodeCli.LocateAsync;
}

public sealed record OpenCodeConnectionSnapshot
{
    public required Uri Server { get; init; }
    internal string? Token { get; init; }
    public string ServerSource { get; init; } = "default";
    public string CredentialSource { get; init; } = "none";
    public bool HasCredential => Token is { Length: > 0 };
    public string? SavedServerUrl { get; init; }
    public string? CredentialError { get; init; }
    internal IOpenCodeCli? Cli { get; init; }
    internal Uri? CliServer { get; init; }
    public string? CliPath { get; init; }
    public string? CliDetail { get; init; }
    public DateTimeOffset? PairedAt { get; init; }
    public bool HasExplicitServer { get; init; }
}

internal sealed class OpenCodeException(int Status, string Code, string Message) : InvalidOperationException(Message)
{
    public int Status { get; } = Status;
    public string Code { get; } = Code;
}

internal static class OpenCodeConnectionResolver
{
    internal static readonly Uri DefaultServer = new("http://127.0.0.1:28894/");
    private static string? managerToken;

    internal static void CaptureManagerToken()
    {
        managerToken = Environment.GetEnvironmentVariable("MIEDECK_OPENCODE_TOKEN");
        Environment.SetEnvironmentVariable("MIEDECK_OPENCODE_TOKEN", null);
    }

    internal static async Task<OpenCodeConnectionSnapshot> ResolveAsync(OpenCodeConnectionOptions Options,
        CancellationToken Cancellation, bool IncludeCli = false)
    {
        string? explicitUrl = TrimToNull(Options.ReadEnvironment("MIEDECK_OPENCODE_URL"));
        string? environmentToken = managerToken ?? TrimToNull(Options.ReadEnvironment("MIEDECK_OPENCODE_TOKEN"));
        OpenCodeCredentialStore.StoredCredential? saved = null;
        string? credentialError = null;
        try
        {
            saved = OpenCodeCredentialStore.Load(Options.CredentialPath);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or CryptographicException or JsonException)
        {
            credentialError = Error.Message;
        }

        bool needsCli = explicitUrl is null && saved is null;
        IOpenCodeCli? cli = null;
        Uri? cliServer = null;
        string? cliDetail = null;
        if (IncludeCli || needsCli)
        {
            try
            {
                cli = await Options.LocateCli(Cancellation).ConfigureAwait(false);
                if (cli is null) cliDetail = "未找到 OpenCode CLI，无法自动配对";
                else
                {
                    try { cliServer = await cli.ReadServiceAddressAsync(Cancellation).ConfigureAwait(false); }
                    catch (Exception Error) when (!Cancellation.IsCancellationRequested)
                    {
                        cliDetail = "OpenCode CLI 服务地址探测失败：" + SafeError(Error);
                    }
                }
            }
            catch (Exception Error) when (!Cancellation.IsCancellationRequested)
            {
                cliDetail = "OpenCode CLI 探测失败：" + SafeError(Error);
            }
        }

        Uri server;
        string serverSource;
        if (explicitUrl is not null)
        {
            server = NormalizeServer(explicitUrl, "MIEDECK_OPENCODE_URL");
            serverSource = "env";
        }
        else if (saved is not null)
        {
            server = saved.Server;
            serverSource = "saved";
        }
        else if (cliServer is not null)
        {
            server = cliServer;
            serverSource = "cli";
        }
        else
        {
            server = DefaultServer;
            serverSource = "default";
        }

        string? token = null;
        string credentialSource = "none";
        if (environmentToken is not null && (explicitUrl is not null || SameServer(server, DefaultServer)))
        {
            token = environmentToken;
            credentialSource = "environment";
        }
        else if (saved is not null && SameServer(server, saved.Server))
        {
            token = saved.Token;
            credentialSource = "saved";
        }

        return new()
        {
            Server = server,
            Token = token,
            ServerSource = serverSource,
            CredentialSource = credentialSource,
            SavedServerUrl = saved?.Server.AbsoluteUri,
            CredentialError = credentialError,
            Cli = cli,
            CliServer = cliServer,
            CliPath = cli?.Path,
            CliDetail = cliDetail,
            PairedAt = saved?.UpdatedAt,
            HasExplicitServer = explicitUrl is not null
        };
    }

    internal static Uri NormalizeServer(string Value, string Name)
    {
        string input = Value.Trim();
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException(Name + " 必须是本机 HTTP(S) 服务根地址");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    internal static bool SameServer(Uri Left, Uri Right) => string.Equals(
        Left.GetLeftPart(UriPartial.Authority), Right.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    private static string? TrimToNull(string? Value) => string.IsNullOrWhiteSpace(Value) ? null : Value.Trim();

    private static string SafeError(Exception Error)
    {
        string detail = Error.Message.ReplaceLineEndings(" ").Trim();
        return detail.Length <= 180 ? detail : detail[..180] + "…";
    }
}

internal static class OpenCodeCredentialStore
{
    internal static string DefaultPath => Path.Combine(ManagerPaths.Root, "opencode", "connection.dat");

    internal sealed record StoredCredential(Uri Server, string Token, DateTimeOffset UpdatedAt);

    private sealed class CredentialFile
    {
        public string Server { get; set; } = "";
        public string Token { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
    }

    internal static StoredCredential? Load(string FilePath)
    {
        if (!File.Exists(FilePath)) return null;
        byte[] plain;
        try
        {
            plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidDataException("OpenCode 已保存凭据无法读取，请重新连接", Error);
        }
        try
        {
            CredentialFile? row;
            try { row = JsonSerializer.Deserialize<CredentialFile>(plain); }
            catch (JsonException Error) { throw new InvalidDataException("OpenCode 已保存凭据格式无效，请重新连接", Error); }
            if (row is null || string.IsNullOrWhiteSpace(row.Token)) throw new InvalidDataException("OpenCode 已保存凭据格式无效，请重新连接");
            ValidateToken(row.Token);
            return new(OpenCodeConnectionResolver.NormalizeServer(row.Server, "OpenCode 已保存服务地址"), row.Token, row.UpdatedAt);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static void Save(string FilePath, Uri Server, string Token)
    {
        ValidateToken(Token);
        var row = new CredentialFile { Server = Server.AbsoluteUri, Token = Token, UpdatedAt = DateTimeOffset.UtcNow };
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(row);
        try { SettingsStore.AtomicWrite(FilePath, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void ValidateToken(string Token)
    {
        if (string.IsNullOrWhiteSpace(Token) || Token.Length > 8192 || Token.Any(char.IsControl))
            throw new InvalidDataException("OpenCode 返回的会话令牌格式无效");
    }
}

internal static class OpenCodeCli
{
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(15);

    internal static Task<IOpenCodeCli?> LocateAsync(CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        string? explicitPath = Environment.GetEnvironmentVariable("MIEDECK_OPENCODE_CLI");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(explicitPath.Trim());
            if (!Path.IsPathFullyQualified(expanded) || !File.Exists(expanded))
                throw new FileNotFoundException("MIEDECK_OPENCODE_CLI 指向的 OpenCode CLI 不存在");
            return Task.FromResult<IOpenCodeCli?>(new ProcessOpenCodeCli(Path.GetFullPath(expanded)));
        }

        foreach (string candidate in PathCandidates())
        {
            Cancellation.ThrowIfCancellationRequested();
            if (File.Exists(candidate)) return Task.FromResult<IOpenCodeCli?>(new ProcessOpenCodeCli(candidate));
        }

        try
        {
            string desktop = DesktopAppLauncher.FindExecutable("OpenCode", "OpenCode.exe", "ai.opencode.desktop",
                path => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "resources", "opencode-cli.exe")));
            string companion = Path.Combine(Path.GetDirectoryName(desktop)!, "resources", "opencode-cli.exe");
            if (File.Exists(companion)) return Task.FromResult<IOpenCodeCli?>(new ProcessOpenCodeCli(companion));
        }
        catch (Exception Error) when (Error is FileNotFoundException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }

        foreach (string candidate in SelfUpdateCandidates())
        {
            Cancellation.ThrowIfCancellationRequested();
            if (File.Exists(candidate)) return Task.FromResult<IOpenCodeCli?>(new ProcessOpenCodeCli(candidate));
        }
        return Task.FromResult<IOpenCodeCli?>(null);
    }

    private static IEnumerable<string> SelfUpdateCandidates()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ai.opencode.desktop", "cli");
        if (!Directory.Exists(root)) yield break;
        var rows = new List<(string Path, Version? Version, string Name)>();
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string candidate = Path.Combine(directory, "opencode-cli.exe");
                if (!File.Exists(candidate)) continue;
                string name = Path.GetFileName(directory);
                string versionText = name.EndsWith("-x64", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
                rows.Add((candidate, Version.TryParse(versionText, out var version) ? version : null, name));
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var row in rows.OrderByDescending(row => row.Version).ThenByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase))
            yield return row.Path;
    }

    private static IEnumerable<string> PathCandidates()
    {
        string? pathValue = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathValue)) yield break;
        var extensionList = new[] { ".exe", ".cmd", ".bat", "" }
            .Concat((Environment.GetEnvironmentVariable("PATHEXT") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => value.StartsWith('.') || value.Length == 0 ? value : "." + value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(entry) || entry.StartsWith(@"\\", StringComparison.Ordinal) || !seen.Add(entry)) continue;
            foreach (string extension in extensionList)
            {
                string candidate;
                try { candidate = Path.Combine(entry, "opencode" + extension); }
                catch (ArgumentException) { continue; }
                yield return candidate;
            }
        }
    }

    private sealed class ProcessOpenCodeCli(string Executable) : IOpenCodeCli
    {
        private static readonly Regex AnsiPattern = new("\\x1B\\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
        private static readonly Regex UrlPattern = new("https?://\\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        public string Path { get; } = Executable;

        public async Task<Uri> ReadServiceAddressAsync(CancellationToken Cancellation)
        {
            string output = StripAnsi(await RunAsync(Path, ["service", "status"], Cancellation).ConfigureAwait(false));
            var match = UrlPattern.Match(output);
            if (!match.Success) throw new InvalidDataException("opencode service status 未输出服务地址");
            return OpenCodeConnectionResolver.NormalizeServer(match.Value.TrimEnd('.', ',', ';', ')', ']'), "opencode service status");
        }

        public async Task<string> CreatePairingCodeAsync(CancellationToken Cancellation)
        {
            string output = StripAnsi(await RunAsync(Path, ["api", "POST", "/api/pair", "--data", "{}"], Cancellation).ConfigureAwait(false));
            using var document = JsonDocument.Parse(output.Trim());
            string code = document.RootElement.DesktopText("code");
            if (code.Length == 0 || code.Length > 512 || code.Any(char.IsControl) || code.Any(char.IsWhiteSpace))
                throw new InvalidDataException("OpenCode CLI 未返回有效配对码");
            return code;
        }

        private static string StripAnsi(string Value) => AnsiPattern.Replace(Value, "");
    }

    private static async Task<string> RunAsync(string Executable, string[] ArgumentList, CancellationToken Cancellation)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Executable)!
        };
        if (Path.GetExtension(Executable) is ".exe" or ".com")
        {
            info.FileName = Executable;
            foreach (string argument in ArgumentList) info.ArgumentList.Add(argument);
        }
        else
        {
            info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/s");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("call");
            info.ArgumentList.Add(Executable);
            foreach (string argument in ArgumentList) info.ArgumentList.Add(argument);
        }
        info.Environment.Remove("MIEDECK_OPENCODE_TOKEN");

        using var child = new Process { StartInfo = info };
        child.Start();
        var stdoutTask = child.StandardOutput.ReadToEndAsync(Cancellation);
        var stderrTask = child.StandardError.ReadToEndAsync(Cancellation);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(CliTimeout);
        try
        {
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { child.Kill(true); } catch (InvalidOperationException) { }
            Cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException("OpenCode CLI 执行超时");
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        if (child.ExitCode != 0)
        {
            _ = stderr;
            throw new InvalidOperationException("OpenCode CLI 退出码 " + child.ExitCode);
        }
        return stdout;
    }
}
