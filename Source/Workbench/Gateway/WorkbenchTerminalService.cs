using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace CodexInstanceManager.Workbench;

public sealed class WorkbenchTerminalService : IWorkbenchTerminalService
{
    private readonly object Gate = new();
    private readonly Dictionary<string, Terminal> TerminalDict = new(StringComparer.Ordinal);
    private bool disposed;

    public event Action<string, string>? OutputReceived;
    public event Action<string, int>? Exited;

    #region Terminal operations

    public WorkbenchTerminalInfo Create(string WorkspaceId, string Cwd, int Columns, int Rows)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) throw new PlatformNotSupportedException("终端需要支持 ConPTY 的 Windows");
        ArgumentException.ThrowIfNullOrWhiteSpace(WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Cwd);
        var Size = ValidateSize(Columns, Rows);
        string FullPath = Path.GetFullPath(Cwd);
        if (!Directory.Exists(FullPath)) throw new DirectoryNotFoundException(FullPath);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var Info = new WorkbenchTerminalInfo(Guid.NewGuid().ToString("N"), WorkspaceId, FullPath, Columns, Rows, true, null);
            var Session = StartTerminal(Info, Size);
            TerminalDict.Add(Info.TerminalId, Session);
            Session.Begin(PublishOutput, PublishExit);
            return Info;
        }
    }

    public IReadOnlyList<WorkbenchTerminalInfo> List(string? WorkspaceId = null)
    {
        lock (Gate)
            return TerminalDict.Values.Select(Session => Session.GetInfo()).Where(Info => WorkspaceId is null || Info.WorkspaceId == WorkspaceId).ToList();
    }

    public void WriteInput(string TerminalId, string Data)
    {
        ArgumentNullException.ThrowIfNull(Data);
        if (Data.Length > 64 * 1024) throw new ArgumentException("终端输入超过 64 Ki 字符", nameof(Data));
        RequireTerminal(TerminalId).WriteInput(Data);
    }

    public void Resize(string TerminalId, int Columns, int Rows) => RequireTerminal(TerminalId).Resize(ValidateSize(Columns, Rows));

    public void Close(string TerminalId)
    {
        Terminal Session;
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!TerminalDict.Remove(TerminalId, out var Removed)) throw new KeyNotFoundException(TerminalId);
            Session = Removed;
            Session.RequestClose();
        }
        if (!Session.InCallback) Session.Completion.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        List<Terminal> SessionList;
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            SessionList = TerminalDict.Values.ToList();
            TerminalDict.Clear();
        }
        foreach (var Session in SessionList) Session.RequestClose();
        foreach (var Session in SessionList)
            if (!Session.InCallback) Session.Completion.GetAwaiter().GetResult();
    }

    private Terminal RequireTerminal(string TerminalId)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return TerminalDict.GetValueOrDefault(TerminalId) ?? throw new KeyNotFoundException(TerminalId);
        }
    }

    private void PublishOutput(string TerminalId, string Data) => Invoke(OutputReceived, TerminalId, Data);

    private void PublishExit(string TerminalId, int ExitCode) => Invoke(Exited, TerminalId, ExitCode);

    private static void Invoke<T>(Action<string, T>? Handler, string TerminalId, T Value)
    {
        if (Handler is null) return;
        foreach (Action<string, T> Callback in Handler.GetInvocationList())
        {
            try { Callback(TerminalId, Value); }
            catch (Exception Error) { Trace.TraceError("Workbench terminal {0}: {1}", TerminalId, Error); }
        }
    }

    private static Coord ValidateSize(int Columns, int Rows)
    {
        if (Columns is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(Columns));
        if (Rows is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(Rows));
        return new() { X = (short)Columns, Y = (short)Rows };
    }

    #endregion

    #region Process startup

    private static Terminal StartTerminal(WorkbenchTerminalInfo Info, Coord Size)
    {
        SafeFileHandle? InputReader = null;
        SafeFileHandle? InputWriter = null;
        SafeFileHandle? OutputReader = null;
        SafeFileHandle? OutputWriter = null;
        FileStream? Input = null;
        StreamReader? Output = null;
        IntPtr ConsoleHandle = IntPtr.Zero;
        try
        {
            if (!CreatePipe(out InputReader, out InputWriter, IntPtr.Zero, 0) ||
                !CreatePipe(out OutputReader, out OutputWriter, IntPtr.Zero, 0)) throw NativeError("创建 ConPTY 管道");
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(Size, InputReader, OutputWriter, 0, out ConsoleHandle));
            InputReader.Dispose();
            OutputWriter.Dispose();
            Input = new FileStream(InputWriter, FileAccess.Write, bufferSize: 1);
            Output = new StreamReader(new FileStream(OutputReader, FileAccess.Read), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
            var (Child, Job) = StartShell(Info.Cwd, ConsoleHandle);
            var Session = new Terminal(Info, ConsoleHandle, Child, Job, Input, Output);
            ConsoleHandle = IntPtr.Zero;
            Input = null;
            Output = null;
            InputWriter = null;
            OutputReader = null;
            return Session;
        }
        finally
        {
            Input?.Dispose();
            Output?.Dispose();
            InputReader?.Dispose();
            InputWriter?.Dispose();
            OutputReader?.Dispose();
            OutputWriter?.Dispose();
            if (ConsoleHandle != IntPtr.Zero) ClosePseudoConsole(ConsoleHandle);
        }
    }

    private static (Process Child, SafeFileHandle Job) StartShell(string Cwd, IntPtr ConsoleHandle)
    {
        UIntPtr AttributeSize = UIntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref AttributeSize);
        if (AttributeSize == UIntPtr.Zero) throw NativeError("读取 ConPTY 启动属性大小");
        IntPtr AttributeList = Marshal.AllocHGlobal(checked((nint)AttributeSize.ToUInt64()));
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(AttributeList, 1, 0, ref AttributeSize)) throw NativeError("初始化 ConPTY 启动属性");
            initialized = true;
            if (!UpdateProcThreadAttribute(AttributeList, 0, new UIntPtr(0x00020016), ConsoleHandle, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw NativeError("设置 ConPTY 启动属性");
            const uint StartfUseStdHandles = 0x00000100;
            var Startup = new StartupInfoEx
            {
                Startup = new()
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = IntPtr.Zero,
                    StandardOutput = IntPtr.Zero,
                    StandardError = IntPtr.Zero
                },
                AttributeList = AttributeList
            };
            string Executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var CommandLine = new StringBuilder("\"" + Executable + "\" -NoLogo");
            const uint ExtendedStartupInfoPresent = 0x00080000;
            const uint CreateSuspended = 0x00000004;
            if (!CreateProcessW(Executable, CommandLine, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfoPresent | CreateSuspended,
                IntPtr.Zero, Cwd, ref Startup, out var ProcessInfo)) throw NativeError("启动工作台 PowerShell");

            using var ProcessHandle = new SafeFileHandle(ProcessInfo.Process, ownsHandle: true);
            using var ThreadHandle = new SafeFileHandle(ProcessInfo.Thread, ownsHandle: true);
            Process? Child = null;
            SafeFileHandle? Job = null;
            try
            {
                Child = Process.GetProcessById(ProcessInfo.ProcessId);
                Job = RelayProcessJob.Attach(Child, "Workbench PowerShell");
                if (ResumeThread(ThreadHandle) == uint.MaxValue) throw NativeError("恢复工作台 PowerShell");
                return (Child, Job);
            }
            catch
            {
                TerminateProcess(ProcessHandle, 1);
                Job?.Dispose();
                Child?.Dispose();
                throw;
            }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(AttributeList);
            Marshal.FreeHGlobal(AttributeList);
        }
    }

    private static Win32Exception NativeError(string Action) => new(Marshal.GetLastWin32Error(), Action + "失败");

    #endregion

    #region Terminal lifetime and I/O

    private sealed class Terminal(WorkbenchTerminalInfo Info, IntPtr ConsoleHandle, Process Child,
        SafeFileHandle Job, FileStream Input, StreamReader Output)
    {
        private readonly object Gate = new();
        private readonly Channel<string> InputQueue = Channel.CreateBounded<string>(64);
        private readonly string TerminalId = Info.TerminalId;
        private WorkbenchTerminalInfo Current = Info;
        private IntPtr Handle = ConsoleHandle;
        private volatile bool stopping;
        private Task OutputTask = Task.CompletedTask;
        private Task InputTask = Task.CompletedTask;
        private int exitCallbackThread;

        public Task Completion { get; private set; } = Task.CompletedTask;
        public bool InCallback => Task.CurrentId == OutputTask.Id || Environment.CurrentManagedThreadId == Volatile.Read(ref exitCallbackThread);

        public void Begin(Action<string, string> OnOutput, Action<string, int> OnExit)
        {
            OutputTask = Task.Factory.StartNew(() => ReadOutput(OnOutput), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            InputTask = Task.Factory.StartNew(DrainInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Completion = Task.Run(() => ObserveAsync(OnExit));
        }

        public WorkbenchTerminalInfo GetInfo()
        {
            lock (Gate) return Current;
        }

        public void WriteInput(string Data)
        {
            lock (Gate)
            {
                if (stopping) throw new InvalidOperationException("终端已退出");
                if (!InputQueue.Writer.TryWrite(Data)) throw new InvalidOperationException("终端输入队列已满");
            }
        }

        public void Resize(Coord Size)
        {
            lock (Gate)
            {
                if (stopping) throw new InvalidOperationException("终端已退出");
                Marshal.ThrowExceptionForHR(ResizePseudoConsole(Handle, Size));
                Current = Current with { Columns = Size.X, Rows = Size.Y };
            }
        }

        public void RequestClose()
        {
            IntPtr consoleToClose;
            lock (Gate)
            {
                if (stopping) return;
                stopping = true;
                InputQueue.Writer.TryComplete();
                consoleToClose = Handle;
                Handle = IntPtr.Zero;
                Job.Dispose();
            }
            try { if (!Child.HasExited) Child.Kill(true); } catch { }
            if (consoleToClose != IntPtr.Zero) ClosePseudoConsole(consoleToClose);
        }

        private async Task ObserveAsync(Action<string, int> OnExit)
        {
            int exitCode = -1;
            try
            {
                await Child.WaitForExitAsync().ConfigureAwait(false);
                exitCode = Child.ExitCode;
            }
            catch (Exception Error) { Trace.TraceError("Workbench terminal {0}: {1}", TerminalId, Error); }
            finally
            {
                RequestClose();
                try { await Task.WhenAll(OutputTask, InputTask).ConfigureAwait(false); }
                finally
                {
                    Output.Dispose();
                    Input.Dispose();
                    Child.Dispose();
                    lock (Gate) Current = Current with { Running = false, ExitCode = exitCode };
                    Volatile.Write(ref exitCallbackThread, Environment.CurrentManagedThreadId);
                    try { OnExit(TerminalId, exitCode); }
                    finally { Volatile.Write(ref exitCallbackThread, 0); }
                }
            }
        }

        private void ReadOutput(Action<string, string> OnOutput)
        {
            var BufferList = new char[4096];
            string Carry = "";
            try
            {
                int count;
                while ((count = Output.Read(BufferList, 0, BufferList.Length)) > 0)
                {
                    string Chunk = Carry + new string(BufferList, 0, count);
                    Carry = char.IsHighSurrogate(Chunk[^1]) ? Chunk[^1..] : "";
                    if (Chunk.Length > Carry.Length) OnOutput(TerminalId, Chunk[..(Chunk.Length - Carry.Length)]);
                }
            }
            catch (IOException Error)
            {
                if (!stopping) Trace.TraceError("Workbench terminal {0}: {1}", TerminalId, Error);
                Output.Dispose();
                RequestClose();
            }
        }

        private void DrainInput()
        {
            try
            {
                while (InputQueue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    while (!stopping && InputQueue.Reader.TryRead(out string? Data)) Input.Write(Encoding.UTF8.GetBytes(Data));
                    if (stopping) break;
                }
            }
            catch (IOException Error)
            {
                if (!stopping) Trace.TraceError("Workbench terminal {0}: {1}", TerminalId, Error);
                RequestClose();
            }
        }
    }

    #endregion

    #region Win32 interop

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort ReservedSize;
        public IntPtr ReservedBuffer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Startup;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle Read, out SafeFileHandle Write, IntPtr Attributes, uint Size);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord Size, SafeFileHandle Input, SafeFileHandle Output, uint Flags, out IntPtr Handle);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr Handle, Coord Size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr Handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr List, int Count, uint Flags, ref UIntPtr Size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr List, uint Flags, UIntPtr Attribute, IntPtr Value, UIntPtr Size, IntPtr Previous, IntPtr ReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr List);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string Application, StringBuilder CommandLine, IntPtr ProcessAttributes, IntPtr ThreadAttributes,
        bool InheritHandles, uint CreationFlags, IntPtr Environment, string Directory, ref StartupInfoEx Startup, out ProcessInformation Result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle Thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle Process, uint ExitCode);

    #endregion
}
