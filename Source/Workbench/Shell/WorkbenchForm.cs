using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CodexInstanceManager.Workbench;

public sealed partial class WorkbenchForm : Form
{
    private static readonly Color DarkBackground = Color.FromArgb(0x1F, 0x1E, 0x1D);
    private static readonly Color LightBackground = Color.FromArgb(0xF5, 0xF4, 0xED);
    private static readonly Color DarkText = Color.FromArgb(0xF5, 0xF4, 0xEE);
    private static readonly Color LightText = Color.FromArgb(0x14, 0x14, 0x13);
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCLIENT = 1;
    private const int HTCAPTION = 2;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int SM_CXPADDEDBORDER = 92;
    private const int SM_CYFRAME = 33;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    /// <summary> 去掉系统标题栏后保留给顶边缩放的高度 逻辑像素 </summary>
    private const int TopResizeStrip = 5;
    private readonly WorkbenchRuntime Runtime;
    private readonly AppTheme Theme;
    private Icon WindowIcon;
    private eAppIconPeriod eIconPeriod;
    private readonly Func<DateTime> LocalNow;
    private readonly WebView2 Browser = new() { Dock = DockStyle.Fill };
    private readonly Panel FallbackPanel = new() { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(36) };
    private readonly Label FallbackTitle = new() { AutoSize = true, Text = "工作台界面初始化失败" };
    private readonly Label FallbackDetail = new() { AutoSize = true, MaximumSize = new Size(760, 0) };
    private readonly StudioButton OpenBrowserButton = new() { Text = "在默认浏览器中打开工作台", Kind = eButtonKind.Primary, Width = 220, Height = 38 };
    private readonly StudioButton RetryButton = new() { Text = "重试加载", Kind = eButtonKind.Secondary, Width = 120, Height = 38 };
    private bool initialized;
    private bool initializing;
    private bool allowClose;
    private bool pickingFolder;
    private bool lastMaximized;
    private long lastDragTicks;
    private Point lastDragPoint;
    private Uri? ActiveBaseUri;

    public WorkbenchForm(WorkbenchRuntime Runtime, bool DarkMode = true, Func<DateTime>? LocalNow = null, Action<Action>? RestartForUpdate = null)
    {
        this.Runtime = Runtime;
        this.RestartForUpdate = RestartForUpdate;
        this.LocalNow = LocalNow ?? (() => DateTime.Now);
        Theme = new AppTheme(DarkMode);
        eIconPeriod = AppArtwork.GetIconPeriod(this.LocalNow());
        WindowIcon = AppArtwork.CreateIcon(eIconPeriod);
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = MainForm.AppTitle;
        Icon = WindowIcon;
        ClientSize = new Size(1380, 880);
        MinimumSize = new Size(1024, 680);
        StartPosition = FormStartPosition.CenterScreen;

        BuildFallbackLayout();
        Controls.Add(Browser);
        Controls.Add(FallbackPanel);

        HandleCreated += (_, _) =>
        {
            ApplyWorkbenchTitleBar();
            _ = SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER);
        };
        Resize += (_, _) => SyncWindowFrame();
        Shown += async (_, _) => await EnsureInitializedAsync();
        FormClosing += (_, Event) =>
        {
            if (!allowClose && Event.CloseReason == CloseReason.UserClosing)
            {
                Event.Cancel = true;
                Hide();
            }
        };
        ResumeLayout(false);
        PerformAutoScale();
        PerformLayout();
        ApplyWorkbenchTheme(DarkMode);
        Runtime.SetFolderPicker(PickFolderAsync);
    }

    public void ForceClose()
    {
        allowClose = true;
        Close();
    }

    public void ShowAndFocus()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        ShowIfHidden();
        Activate();
        BringToFront();
        if (!initialized && !initializing) _ = EnsureInitializedAsync();
    }

    private void ShowIfHidden()
    {
        if (Visible) return;
        var ePeriod = AppArtwork.GetIconPeriod(LocalNow());
        if (ePeriod != eIconPeriod)
        {
            var NextIcon = AppArtwork.CreateIcon(ePeriod);
            var PreviousIcon = WindowIcon;
            Icon = NextIcon;
            WindowIcon = NextIcon;
            eIconPeriod = ePeriod;
            PreviousIcon.Dispose();
            PostWindowState();
        }
        Show();
    }

    private void BuildFallbackLayout()
    {
        FallbackTitle.Font = new Font(StudioFonts.Strong.FontFamily, 14f, FontStyle.Bold);
        FallbackDetail.ForeColor = Color.FromArgb(170, 178, 196);
        FallbackDetail.Font = StudioFonts.Body;
        FallbackDetail.Margin = new Padding(0, 12, 0, 20);

        var Stack = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        var Actions = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        OpenBrowserButton.Click += (_, _) => OpenInExternalBrowser();
        RetryButton.Click += async (_, _) => await EnsureInitializedAsync();
        Actions.Controls.Add(OpenBrowserButton);
        Actions.Controls.Add(RetryButton);
        Stack.Controls.Add(FallbackTitle);
        Stack.Controls.Add(FallbackDetail);
        Stack.Controls.Add(Actions);
        FallbackPanel.Controls.Add(Stack);
    }

    private async Task EnsureInitializedAsync()
    {
        if (initialized || initializing || IsDisposed) return;
        initializing = true;
        try
        {
            FallbackPanel.Visible = false;
            Browser.Visible = true;
            var Server = await Runtime.EnsureStartedAsync();
            if (IsDisposed) return;
            ActiveBaseUri = Server.BaseUri;
            string theme = Server.ReadTheme();
            ApplyWorkbenchTheme(theme == "dark");

            string? runtimeVersion;
            try { runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { runtimeVersion = null; }
            if (string.IsNullOrWhiteSpace(runtimeVersion))
            {
                ShowFallback("本机未检测到 Microsoft Edge WebView2 Runtime。可先点击下方按钮用默认浏览器打开工作台，或安装 Evergreen WebView2 Runtime 后重试。");
                return;
            }

            string userDataDir = Path.Combine(ManagerPaths.Root, "workbench", "webview2");
            Directory.CreateDirectory(userDataDir);
            var EnvironmentOptions = new CoreWebView2EnvironmentOptions();
            var WebEnv = await CoreWebView2Environment.CreateAsync(null, userDataDir, EnvironmentOptions);
            if (IsDisposed) return;
            await Browser.EnsureCoreWebView2Async(WebEnv);
            if (IsDisposed) return;

            var Core = Browser.CoreWebView2;
            Core.Settings.IsStatusBarEnabled = false;
            Core.Settings.AreDefaultContextMenusEnabled = true;
            Core.Settings.AreDevToolsEnabled = true;

            string exactOrigin = Server.BaseUri.GetLeftPart(UriPartial.Authority);
            string configJson = JsonSerializer.Serialize(new
            {
                token = Server.SessionToken,
                baseUrl = exactOrigin,
                protocolVersion = WorkbenchProtocol.Version,
                theme,
                titleBar = "custom",
                appAvatarUrl = AppArtwork.AvatarUrl(eIconPeriod)
            });
            string originLiteral = JsonSerializer.Serialize(exactOrigin);
            // 仅允许精确回环 origin 的顶层文档读取配置 阻止子 frame 与外部文档获取网关凭据
            await Core.AddScriptToExecuteOnDocumentCreatedAsync(
                $"(() => {{ if (window === window.top && window.location.origin === {originLiteral}) {{ Object.defineProperty(window, '__WORKBENCH_CONFIG__', {{ value: Object.freeze({configJson}), writable: false, configurable: false }}); }} }})();");

            Core.NewWindowRequested += (_, Args) =>
            {
                Args.Handled = true;
                OpenExternalUrl(Args.Uri);
            };
            Core.NavigationStarting += (_, Args) =>
            {
                if (IsSameOrigin(Args.Uri)) return;
                Args.Cancel = true;
                OpenExternalUrl(Args.Uri);
            };
            Core.FrameNavigationStarting += (_, Args) =>
            {
                if (IsSameOrigin(Args.Uri)) return;
                Args.Cancel = true;
            };
            Core.WebMessageReceived += OnWebMessageReceived;
            Core.NavigationCompleted += (_, _) => PostWindowState();

            Core.Navigate(Server.BaseUri.AbsoluteUri);
            initialized = true;
            VisibleChanged += OnWorkbenchVisibilityChanged;
            if (!Visible) OnWorkbenchVisibilityChanged(this, EventArgs.Empty);
        }
        catch (Exception Error)
        {
            Program.LogError(Error);
            ShowFallback("工作台窗口初始化出错：" + Error.Message);
        }
        finally
        {
            initializing = false;
        }
    }

    private void OnWorkbenchVisibilityChanged(object? Sender, EventArgs Args)
    {
        if (allowClose) return;
        try
        {
            Browser.CoreWebView2.MemoryUsageTargetLevel = Visible
                ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch (NotImplementedException Error)
        {
            VisibleChanged -= OnWorkbenchVisibilityChanged;
            Trace.TraceWarning("当前 WebView2 Runtime 不支持切换托盘内存目标 {0}", Error.Message);
        }
    }

    private bool IsSameOrigin(string Url)
    {
        if (ActiveBaseUri is null || !Uri.TryCreate(Url, UriKind.Absolute, out var Target)) return false;
        return Uri.Compare(Target, ActiveBaseUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private void OnWebMessageReceived(object? Sender, CoreWebView2WebMessageReceivedEventArgs Args)
    {
        if (!IsSameOrigin(Args.Source)) return;
        try
        {
            using var Message = JsonDocument.Parse(Args.WebMessageAsJson);
            var Body = Message.RootElement;
            if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("type", out var Type) || Type.ValueKind != JsonValueKind.String) return;
            switch (Type.GetString())
            {
                case "theme":
                    if (Body.TryGetProperty("theme", out var Selected) && Selected.ValueKind == JsonValueKind.String &&
                        Selected.GetString() is { } Mode && Mode is "dark" or "light") ApplyWorkbenchTheme(Mode == "dark");
                    break;
                case "window":
                    if (Body.TryGetProperty("action", out var Action) && Action.ValueKind == JsonValueKind.String) HandleWindowAction(Action.GetString());
                    break;
                case "appUpdate":
                    if (Body.TryGetProperty("action", out var UpdateAction) && UpdateAction.ValueKind == JsonValueKind.String)
                        HandleUpdateAction(UpdateAction.GetString());
                    break;
            }
        }
        catch (JsonException) { }
        catch (Exception Error) { Trace.TraceError("Workbench web message: {0}", Error); }
    }

    private void HandleWindowAction(string? Action)
    {
        switch (Action)
        {
            case "minimize": WindowState = FormWindowState.Minimized; break;
            case "maximize": ToggleMaximized(); break;
            case "close": Close(); break;
            case "drag": BeginWindowDrag(); break;
        }
    }

    private void ToggleMaximized() => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    // 网页按下后宿主才收到消息 用系统双击间隔与位移阈值区分双击最大化和拖动
    private void BeginWindowDrag()
    {
        if ((MouseButtons & MouseButtons.Left) == 0) return;
        var CursorPoint = Cursor.Position;
        long now = Environment.TickCount64;
        var Threshold = SystemInformation.DoubleClickSize;
        bool doubleClick = now - lastDragTicks <= SystemInformation.DoubleClickTime &&
            Math.Abs(CursorPoint.X - lastDragPoint.X) <= Threshold.Width && Math.Abs(CursorPoint.Y - lastDragPoint.Y) <= Threshold.Height;
        lastDragTicks = doubleClick ? 0 : now;
        lastDragPoint = CursorPoint;
        if (doubleClick)
        {
            ToggleMaximized();
            return;
        }
        _ = ReleaseCapture();
        _ = SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    private void SyncWindowFrame()
    {
        bool maximized = WindowState == FormWindowState.Maximized;
        int strip = maximized ? 0 : LogicalToDeviceUnits(TopResizeStrip);
        if (Padding.Top != strip) Padding = new Padding(0, strip, 0, 0);
        if (maximized == lastMaximized) return;
        lastMaximized = maximized;
        PostWindowState();
    }

    private void PostWindowState()
    {
        if (Browser.CoreWebView2 is not { } Core) return;
        Core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "windowState", maximized = WindowState == FormWindowState.Maximized, appAvatarUrl = AppArtwork.AvatarUrl(eIconPeriod) }));
    }

    // 保留 WS_CAPTION 以维持系统阴影 Snap 与动画 仅把标题栏区域并入客户区交给网页绘制
    protected override void WndProc(ref Message Msg)
    {
        if (Msg.Msg == WM_NCCALCSIZE && Msg.WParam != IntPtr.Zero)
        {
            var Before = Marshal.PtrToStructure<NativeRect>(Msg.LParam);
            base.WndProc(ref Msg);
            var After = Marshal.PtrToStructure<NativeRect>(Msg.LParam);
            After.Top = Before.Top + (IsZoomed(Handle) ? MaximizedFrameInset() : 0);
            Marshal.StructureToPtr(After, Msg.LParam, false);
            Msg.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref Msg);
        if (Msg.Msg != WM_NCHITTEST || (int)Msg.Result != HTCLIENT || IsZoomed(Handle)) return;
        long packed = (long)Msg.LParam;
        var ClientPoint = PointToClient(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
        int strip = LogicalToDeviceUnits(TopResizeStrip);
        if (ClientPoint.Y >= strip) return;
        Msg.Result = (IntPtr)(ClientPoint.X < strip * 2 ? HTTOPLEFT : ClientPoint.X >= ClientSize.Width - strip * 2 ? HTTOPRIGHT : HTTOP);
    }

    private int MaximizedFrameInset()
    {
        uint dpi = GetDpiForWindow(Handle);
        return GetSystemMetricsForDpi(SM_CYFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr Window);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr Window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int Index, uint Dpi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr Window, IntPtr InsertAfter, int X, int Y, int Width, int Height, uint Flags);

    private void ApplyWorkbenchTheme(bool DarkMode)
    {
        Theme.SetDark(DarkMode);
        Theme.Apply(FallbackPanel);
        BackColor = DarkMode ? DarkBackground : LightBackground;
        Browser.DefaultBackgroundColor = BackColor;
        FallbackPanel.BackColor = BackColor;
        FallbackTitle.ForeColor = DarkMode ? DarkText : LightText;
        ApplyWorkbenchTitleBar();
    }

    private void ApplyWorkbenchTitleBar()
    {
        if (!IsHandleCreated || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        int immersiveDark = Theme.IsDark ? 1 : 0;
        int caption = ColorRef(Theme.IsDark ? DarkBackground : LightBackground);
        int text = ColorRef(Theme.IsDark ? DarkText : LightText);
        try
        {
            Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(Handle, 20, ref immersiveDark, sizeof(int)));
            Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int)));
            Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int)));
        }
        catch (Exception Error)
        {
            Trace.TraceWarning("Workbench DWM: {0}", Error.Message);
            try
            {
                int systemDefault = -1;
                int darkDefault = 0;
                _ = DwmSetWindowAttribute(Handle, 20, ref darkDefault, sizeof(int));
                _ = DwmSetWindowAttribute(Handle, 35, ref systemDefault, sizeof(int));
                _ = DwmSetWindowAttribute(Handle, 36, ref systemDefault, sizeof(int));
            }
            catch (Exception ResetError) { Trace.TraceWarning("Workbench DWM reset: {0}", ResetError.Message); }
        }
    }

    private static int ColorRef(Color Value) => Value.R | Value.G << 8 | Value.B << 16;

    private async Task<string?> PickFolderAsync(CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (!IsHandleCreated || IsDisposed) return null;
        var Result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            if (Cancellation.IsCancellationRequested) { Result.TrySetCanceled(Cancellation); return; }
            if (IsDisposed) { Result.TrySetResult(null); return; }
            if (pickingFolder) { Result.TrySetException(new InvalidOperationException("工作区目录选择窗口已打开")); return; }
            pickingFolder = true;
            try
            {
                ShowIfHidden();
                Activate();
                using var Dialog = new FolderBrowserDialog
                {
                    Description = "选择项目工作区目录", UseDescriptionForTitle = true, ShowNewFolderButton = true
                };
                Result.TrySetResult(Dialog.ShowDialog(this) == DialogResult.OK ? Dialog.SelectedPath : null);
            }
            catch (Exception Error) { Result.TrySetException(Error); }
            finally { pickingFolder = false; }
        });
        return await Result.Task.WaitAsync(Cancellation).ConfigureAwait(false);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr Window, int Attribute, ref int Value, int Size);

    private void ShowFallback(string Message)
    {
        if (IsDisposed) return;
        FallbackDetail.Text = Message;
        Browser.Visible = false;
        FallbackPanel.Visible = true;
        OpenBrowserButton.Enabled = ActiveBaseUri is not null && Runtime.IsRunning;
    }

    private void OpenInExternalBrowser()
    {
        if (ActiveBaseUri is null || !Runtime.IsRunning) return;
        string code = Runtime.IssueOneTimeExchangeCode();
        string url = $"{ActiveBaseUri.AbsoluteUri.TrimEnd('/')}/?code={Uri.EscapeDataString(code)}";
        OpenExternalUrl(url);
    }

    private static void OpenExternalUrl(string Url)
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var Target) || Target.Scheme is not ("http" or "https")) return;
        using var Process = System.Diagnostics.Process.Start(new ProcessStartInfo(Target.AbsoluteUri) { UseShellExecute = true });
    }

    protected override void Dispose(bool Disposing)
    {
        if (Disposing && !IsDisposed)
        {
            UpdateLifetime.Cancel();
            UpdateLifetime.Dispose();
            Runtime.SetFolderPicker(null);
            VisibleChanged -= OnWorkbenchVisibilityChanged;
            if (Browser.CoreWebView2 is { } Core) Core.WebMessageReceived -= OnWebMessageReceived;
            Browser.Dispose();
            WindowIcon.Dispose();
        }
        base.Dispose(Disposing);
    }
}
