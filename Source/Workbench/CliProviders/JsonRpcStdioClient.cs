using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace CodexInstanceManager.Workbench;

internal sealed class CliRpcException(string Method, int Code, string Message) : IOException(Method + " " + Code + " " + Message)
{
    public int CodeValue { get; } = Code;
}

public sealed class JsonRpcStdioClient : IDisposable
{
    private readonly record struct PendingRequest(string Method, TaskCompletionSource<JsonElement> Result);
    public sealed record Message(string Method, JsonElement Params, JsonElement Id);

    private readonly Process Child;
    private readonly SafeFileHandle Job;
    private readonly bool UseJsonRpcVersion;
    private readonly string Agent;
    private readonly SemaphoreSlim WriteGate = new(1);
    private readonly ConcurrentDictionary<long, PendingRequest> PendingDict = new();
    private readonly ConcurrentDictionary<Subscription, Func<Message, bool>> SubscriptionDict = new();
    private readonly TaskCompletionSource<Exception> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder ErrorText = new();
    private long nextId;
    private int disposed;

    public bool IsHealthy
    {
        get
        {
            if (Closed.Task.IsCompleted || Volatile.Read(ref disposed) != 0) return false;
            try { return !Child.HasExited; }
            catch (InvalidOperationException) when (Volatile.Read(ref disposed) != 0) { return false; }
        }
    }

    public sealed class Subscription : IDisposable
    {
        private readonly JsonRpcStdioClient Owner;
        private readonly Channel<Message> Messages = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true });

        public ChannelReader<Message> Reader => Messages.Reader;

        internal Subscription(JsonRpcStdioClient Owner) => this.Owner = Owner;
        internal bool Post(Message Value) => Messages.Writer.TryWrite(Value);
        internal void Close(Exception? Error = null) => Messages.Writer.TryComplete(Error);

        public void Dispose()
        {
            Owner.SubscriptionDict.TryRemove(this, out _);
            Close();
        }
    }

    #region Process
    public JsonRpcStdioClient(ProcessStartInfo Info, string Agent, bool UseJsonRpcVersion)
    {
        this.Agent = Agent;
        this.UseJsonRpcVersion = UseJsonRpcVersion;
        ConfigureStdio(Info);
        Child = new Process { StartInfo = Info };
        try
        {
            if (!Child.Start()) throw new IOException("无法启动 " + Agent);
            Job = RelayProcessJob.Attach(Child, Agent);
        }
        catch
        {
            Child.Dispose();
            throw;
        }
        _ = ReadOutputAsync();
        _ = ReadErrorAsync();
    }

    public static void ConfigureStdio(ProcessStartInfo Info)
    {
        var Utf8 = new UTF8Encoding(false);
        Info.UseShellExecute = false;
        Info.CreateNoWindow = true;
        Info.RedirectStandardInput = Info.RedirectStandardOutput = Info.RedirectStandardError = true;
        Info.StandardInputEncoding = Info.StandardOutputEncoding = Info.StandardErrorEncoding = Utf8;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Close(new ObjectDisposedException(Agent));
        Job.Dispose();
        Child.Dispose();
    }

    internal async Task CloseInputAndWaitAsync(TimeSpan Timeout)
    {
        using var Deadline = new CancellationTokenSource(Timeout);
        try
        {
            await CloseInputAndWaitAsync(Deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Deadline.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
        {
            Job.Dispose();
            using var ReapDeadline = new CancellationTokenSource(Timeout);
            await Child.WaitForExitAsync(ReapDeadline.Token).ConfigureAwait(false);
        }
        finally { Dispose(); }
    }

    internal async Task CloseInputAndWaitAsync(CancellationToken Cancellation)
    {
        await WriteGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) == 0) Child.StandardInput.Close();
        }
        finally { WriteGate.Release(); }
        if (Volatile.Read(ref disposed) == 0)
            await Child.WaitForExitAsync(Cancellation).ConfigureAwait(false);
    }

    internal void TerminateChild() => Job.Dispose();

    internal async Task TerminateAndWaitAsync(TimeSpan Timeout)
    {
        try
        {
            if (Volatile.Read(ref disposed) != 0) return;
            TerminateChild();
            using var Deadline = new CancellationTokenSource(Timeout);
            await Child.WaitForExitAsync(Deadline.Token).ConfigureAwait(false);
        }
        finally { Dispose(); }
    }

    public Subscription Subscribe(Func<Message, bool> Filter)
    {
        var Result = new Subscription(this);
        SubscriptionDict.TryAdd(Result, Filter);
        if (Closed.Task.IsCompletedSuccessfully) Result.Close(Closed.Task.Result);
        return Result;
    }

    private void Close(Exception Error)
    {
        if (!Closed.TrySetResult(Error)) return;
        foreach (var Entry in PendingDict) Entry.Value.Result.TrySetException(Error);
        foreach (var Entry in SubscriptionDict) Entry.Key.Close(Error);
    }
    #endregion

    #region Messages
    public async Task<JsonElement> RequestAsync(string Method, object Params, CancellationToken Cancellation, TimeSpan? Timeout = null)
    {
        long id = Interlocked.Increment(ref nextId);
        var Result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingDict.TryAdd(id, new(Method, Result));
        using var Deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        if (Timeout is { } Limit) Deadline.CancelAfter(Limit);
        try
        {
            await WriteAsync(new { jsonrpc = Version, id, method = Method, @params = Params }, Deadline.Token).ConfigureAwait(false);
            return await Result.Task.WaitAsync(Deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!Cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(Agent + " 未按时响应 " + Method);
        }
        finally
        {
            PendingDict.TryRemove(id, out _);
            if (Result.Task.IsFaulted) _ = Result.Task.Exception;
        }
    }

    public Task NotifyAsync(string Method, object? Params, CancellationToken Cancellation)
        => WriteAsync(new { jsonrpc = Version, method = Method, @params = Params }, Cancellation);

    public Task RespondAsync(JsonElement Id, object Result, CancellationToken Cancellation)
        => WriteAsync(new { jsonrpc = Version, id = Id, result = Result }, Cancellation);

    public Task RejectAsync(JsonElement Id, int Code, string Message, CancellationToken Cancellation)
        => WriteAsync(new { jsonrpc = Version, id = Id, error = new { code = Code, message = Message } }, Cancellation);

    private string? Version => UseJsonRpcVersion ? "2.0" : null;

    private async Task WriteAsync(object Message, CancellationToken Cancellation)
    {
        string line = JsonSerializer.Serialize(Message, WorkbenchWireJson.Options);
        await WriteGate.WaitAsync(Cancellation).ConfigureAwait(false);
        try
        {
            Cancellation.ThrowIfCancellationRequested();
            if (Closed.Task.IsCompletedSuccessfully) throw Closed.Task.Result;
            await Child.StandardInput.WriteLineAsync(line.AsMemory(), Cancellation).ConfigureAwait(false);
            await Child.StandardInput.FlushAsync(Cancellation).ConfigureAwait(false);
        }
        catch (Exception Error) when (Error is IOException or InvalidOperationException)
        {
            Close(Error);
            throw;
        }
        finally { WriteGate.Release(); }
    }

    private async Task ReadOutputAsync()
    {
        try
        {
            var Output = Child.StandardOutput;
            while (await Output.ReadLineAsync().ConfigureAwait(false) is { } Line)
            {
                if (string.IsNullOrWhiteSpace(Line)) continue;
                using var Document = JsonDocument.Parse(Line);
                var Data = Document.RootElement;
                var Id = Data.Field("id");
                if (Data.Text("method") is { Length: > 0 } Method)
                {
                    var Event = new Message(Method, Data.Field("params").CloneIfDefined(), Id.CloneIfDefined());
                    bool routed = false;
                    foreach (var Entry in SubscriptionDict)
                        if (Entry.Value(Event)) routed |= Entry.Key.Post(Event);
                    if (!routed && Event.Id.ValueKind != JsonValueKind.Undefined)
                        await RejectAsync(Event.Id, -32601, "Unsupported client request " + Method, CancellationToken.None).ConfigureAwait(false);
                }
                else if (Id.ValueKind == JsonValueKind.Number && Id.TryGetInt64(out long id) && PendingDict.TryGetValue(id, out var Pending))
                {
                    if (Data.Field("error") is { ValueKind: JsonValueKind.Object } Error)
                        Pending.Result.TrySetException(new CliRpcException(Pending.Method, Error.GetProperty("code").GetInt32(), Error.Text("message")));
                    else Pending.Result.TrySetResult(Data.Field("result").CloneIfDefined());
                }
            }
            string diagnostic;
            lock (ErrorText) diagnostic = ErrorText.ToString().Trim();
            Close(new EndOfStreamException(Agent + " stdio 已关闭" + (diagnostic.Length == 0 ? "" : " " + diagnostic)));
        }
        catch (Exception Error) { Close(new IOException(Agent + " JSON-RPC 连接中断", Error)); }
    }

    private async Task ReadErrorAsync()
    {
        try
        {
            var BufferList = new char[1024];
            var Error = Child.StandardError;
            int count;
            while ((count = await Error.ReadAsync(BufferList.AsMemory()).ConfigureAwait(false)) != 0)
            {
                lock (ErrorText)
                {
                    ErrorText.Append(BufferList, 0, count);
                    if (ErrorText.Length > 4096) ErrorText.Remove(0, ErrorText.Length - 4096);
                }
            }
        }
        catch (Exception Error) when (Error is ObjectDisposedException or IOException)
        {
            if (Volatile.Read(ref disposed) == 0) Close(Error);
        }
    }
    #endregion
}
