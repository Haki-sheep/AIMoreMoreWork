using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static class NavigationUiTests
{
    public static int Run()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();
        string Root = Path.Combine(Path.GetTempPath(), "MmNavigationUi-" + Guid.NewGuid().ToString("N"));
        int Count = 0;
        try
        {
            Directory.CreateDirectory(Path.Combine(Root, "skills"));
            File.WriteAllText(Path.Combine(Root, "rules.md"), "navigation fixture");
            Count += VerifyBranding(Root);
            Count += VerifyDesktopEntryPoints();
            Count += VerifyOpeningIcons();
            foreach (bool Dark in new[] { true, false })
            {
                var Settings = new ManagerSettings
                {
                    DarkMode = Dark,
                    InstanceList = new() { new() { Id = "primary", IsPrimary = true, Name = "测试主实例", HomePath = Root } },
                    Library = new() { SkillSource = Path.Combine(Root, "skills"), RuleSource = Path.Combine(Root, "rules.md") }
                };
                using var Form = new MainForm(Settings, true) { Size = new Size(1160, 800) };
                Console.WriteLine("Navigation fixture created " + Dark);
                IntPtr StartupHandle = Form.Handle;
                if (Form.Visible || IsWindowVisible(StartupHandle)) throw new Exception("后台创建句柄时窗口必须隐藏");
                Form.ShowAgentPage();
                Form.HandleCommandAsync("legacy-manager").GetAwaiter().GetResult();
                Console.WriteLine("Navigation fixture shown");
                Application.DoEvents();
                var Navigation = Form.Controls.OfType<ThemeTabControl>().Single();
                Count += VerifyBackgroundLifetime(Form, Navigation);
                if (Form.Text != "MieDeck" || Navigation.BrandTitle != "MieDeck")
                    throw new Exception("主窗口与侧栏名称必须显示 MieDeck");
                Count++;
                var Agents = Navigation.SelectedTab!.Controls.OfType<AgentPage>().Single();
                var AgentList = Descendants(Agents).OfType<ListBox>().Single();
                if (!Agents.Visible || !AgentList.Visible || AgentList.Width == 0 || AgentList.Items.Count == 0 || Form.Handle != StartupHandle)
                    throw new Exception("从后台首次打开时必须用现有句柄显示已布局的 Agent 列表");
                Count += 2;
                NavigationPage Previous = Navigation.SelectedTab!;
                int Prepared = 0;
                Navigation.SelectedIndexChanged += (_, _) =>
                {
                    if (!IsWindowVisible(Navigation.Handle) || !IsWindowVisible(Previous.Handle))
                        throw new Exception("准备新页时导航和旧页的原生窗口可见性不能被重绘冻结清除");
                    if (Navigation.SelectedTab!.Visible || !Previous.Visible)
                        throw new Exception("新页准备期间必须隐藏且保留完整旧页");
                    if (Navigation.SelectedTab.Controls.Count == 0) throw new Exception("新页显示前必须完成内容创建");
                    Prepared++;
                };
                var Times = new List<double>();
                for (int Cycle = 0; Cycle < 4; Cycle++)
                foreach (var Page in Navigation.TabPages)
                {
                    if (Navigation.SelectedTab == Page) continue;
                    var Watch = Stopwatch.StartNew();

                    Navigation.SelectedTab = Page;
                    double SelectedMs = Watch.Elapsed.TotalMilliseconds;
                    Navigation.Update();
                    double UpdatedMs = Watch.Elapsed.TotalMilliseconds;
                    Application.DoEvents();
                    Watch.Stop();
                    Times.Add(Watch.Elapsed.TotalMilliseconds);
                    Console.WriteLine($"Navigation cycle={Cycle} page={Page.Text} select={SelectedMs:F1} update={UpdatedMs-SelectedMs:F1} events={Watch.Elapsed.TotalMilliseconds-UpdatedMs:F1}");
                    if (!Page.Visible || Previous.Visible || Navigation.TabPages.Count(Item => Item.Visible) != 1)
                        throw new Exception("切页后必须只显示完整目标页");
                    if (Page.Text == "Rule + Skill" && Descendants(Page).OfType<DataGridView>().Any(Grid => Grid.BackgroundColor != new AppTheme(Dark).Palette.Surface))
                        throw new Exception("列表出现默认白色首帧");
                    Previous = Page;
                    Count += 2;
                }
                if (Prepared != Times.Count || Descendants(Form).OfType<LibraryPage>().Count() != 1 || Descendants(Form).OfType<ManagerSettingsPage>().Count() != 1)
                    throw new Exception("重复切页不能反复创建页面");
                Count++;
                var SettingsPage = Descendants(Form).OfType<ManagerSettingsPage>().Single();
                if (Descendants(SettingsPage).OfType<CheckBox>().Single(Input => Input.Name == "ManagerAutoStart").Text != "开机自动启动 MieDeck" ||
                    !Descendants(SettingsPage).OfType<Label>().Any(Label => Label.Text.StartsWith("MieDeck  ·  版本 ", StringComparison.Ordinal)))
                    throw new Exception("设置页开机自启与关于应用文案必须显示 MieDeck");
                Count++;
                Navigation.SelectedTab = Navigation.TabPages[2];
                Application.DoEvents();
                using var Bitmap = new Bitmap(Form.Width, Form.Height);
                Form.DrawToBitmap(Bitmap, new Rectangle(Point.Empty, Bitmap.Size));
                Bitmap.Save(Path.Combine(AppContext.BaseDirectory, "navigation-library-" + (Dark ? "dark" : "light") + ".png"));
                Console.WriteLine($"Navigation dark={Dark} dpi={Form.DeviceDpi} switches={Times.Count} meanMs={Times.Average():F1} maxMs={Times.Max():F1}");
            }
            Console.WriteLine($"PASS navigation UI {Count} assertions");
            return 0;
        }
        finally
        {
            if (!ManagerPaths.IsUnder(Root, Path.GetTempPath())) throw new IOException("导航测试清理越界");
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private static int VerifyBackgroundLifetime(MainForm Form, ThemeTabControl Navigation)
    {
        var Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var Artwork = typeof(ThemeTabControl).GetField("BackgroundArtwork", Flags)!;
        var Cache = typeof(ThemeTabControl).GetField("BackgroundCache", Flags)!;
        Navigation.Refresh();
        if (Artwork.GetValue(Navigation) is null || Cache.GetValue(Navigation) is null)
            throw new Exception("显示旧管理页后应持有原始背景和绘制缓存");
        Form.Hide();
        if (Artwork.GetValue(Navigation) is not null || Cache.GetValue(Navigation) is not null)
            throw new Exception("隐藏旧管理窗口后应释放两张背景位图");
        Form.Show();
        Navigation.Refresh();
        if (Artwork.GetValue(Navigation) is null || Cache.GetValue(Navigation) is null)
            throw new Exception("重开旧管理窗口应重新绘制背景");
        return 3;
    }

    private static int VerifyBranding(string Root)
    {
        var Assembly = typeof(MainForm).Assembly;
        if (Assembly.GetName().Name != "CodexInstanceManager" ||
            Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product != "MieDeck" ||
            Assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title != "MieDeck")
            throw new Exception("程序集兼容名称与 MieDeck 产品属性不匹配");
        int count = 1;

        using (var Runtime = new WorkbenchRuntime(DatabasePath: Path.Combine(Root, "workbench.sqlite")))
        using (var Form = new WorkbenchForm(Runtime))
        {
            if (Form.Text != "MieDeck") throw new Exception("工作台窗口名称必须显示 MieDeck");
            count++;
        }

        using (var DefaultIcon = AppArtwork.CreateIcon())
        using (var Bitmap = DefaultIcon.ToBitmap())
        {
            VerifyBadge(Bitmap, 64);
            count++;
        }
        int[] SizeList = [16, 24, 32, 48, 64, 128];
        foreach (int size in SizeList)
        {
            using var Icon = AppArtwork.CreateIcon(size);
            using var Bitmap = Icon.ToBitmap();
            VerifyBadge(Bitmap, size);
            count++;
        }
        VerifyLargeIconFrame(Assembly);
        count++;

        using var AvatarStream = Assembly.GetManifestResourceStream("MmAgentWork.Avatar.app")
            ?? throw new Exception("缺少内嵌 MieDeck 头像");
        using var Avatar = new Bitmap(AvatarStream);
        VerifyBadge(Avatar, 256);
        return count + 1;
    }

    private static void VerifyLargeIconFrame(Assembly Assembly)
    {
        using var Stream = Assembly.GetManifestResourceStream("MmAgentWork.Icon")
            ?? throw new Exception("缺少内嵌 MieDeck ICO");
        using var Reader = new BinaryReader(Stream);
        if (Reader.ReadUInt16() != 0 || Reader.ReadUInt16() != 1 || Reader.ReadUInt16() != 7)
            throw new Exception("MieDeck ICO 必须包含七帧");
        Stream.Position = 6 + 6 * 16;
        if (Reader.ReadByte() != 0 || Reader.ReadByte() != 0)
            throw new Exception("MieDeck ICO 缺少 256 px 帧");
        Stream.Position += 6;
        int length = Reader.ReadInt32();
        Stream.Position = Reader.ReadInt32();
        using var Frame = new MemoryStream(Reader.ReadBytes(length));
        using var Bitmap = new Bitmap(Frame);
        VerifyBadge(Bitmap, 256);
    }

    private static int VerifyOpeningIcons()
    {
        var Day = new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Local);
        eAppIconPeriod[] PeriodList = [eAppIconPeriod.Midnight, eAppIconPeriod.Morning, eAppIconPeriod.Afternoon, eAppIconPeriod.Evening];
        var IconHashList = new HashSet<string>();
        int count = 0;
        for (int index = 0; index < PeriodList.Length; index++)
        {
            var Start = Day.AddHours(index * 6);
            if (AppArtwork.GetIconPeriod(Start) != PeriodList[index] ||
                AppArtwork.GetIconPeriod(Start.AddHours(6).AddTicks(-1)) != PeriodList[index])
                throw new Exception("应用图标的本地时段边界不正确");
            count += 2;
            foreach (int size in new[] { 24, 32 })
            {
                using var Icon = AppArtwork.CreateIcon(PeriodList[index], size);
                using var Bitmap = Icon.ToBitmap();
                VerifyBadge(Bitmap, size);
                if (size == 32 && !IconHashList.Add(IconHash(Icon))) throw new Exception("应用图标时段素材重复");
                count++;
            }
        }

        var Now = Day.AddHours(6).AddTicks(-1);
        using var Form = new MainForm(new ManagerSettings(), true, LocalNow: () => Now);
        using var Midnight = AppArtwork.CreateIcon(eAppIconPeriod.Midnight);
        using var Morning = AppArtwork.CreateIcon();
        if (IconHash(Form.Icon!) != IconHash(Midnight)) throw new Exception("启动时主窗口没有使用当前时段图标");
        Form.HandleCommandAsync("legacy-manager").GetAwaiter().GetResult();
        IntPtr FirstIcon = SendMessage(Form.Handle, 0x007F, (IntPtr)1, IntPtr.Zero);
        Now = Day.AddHours(6);
        Form.HandleCommandAsync("legacy-manager").GetAwaiter().GetResult();
        if (FirstIcon == IntPtr.Zero || SendMessage(Form.Handle, 0x007F, (IntPtr)1, IntPtr.Zero) != FirstIcon ||
            IconHash(Form.Icon!) != IconHash(Midnight)) throw new Exception("窗口打开期间不应更换原生图标");
        Form.Close();
        if (Form.Visible) throw new Exception("关闭主窗口时必须隐藏至托盘");
        Form.HandleCommandAsync("legacy-manager").GetAwaiter().GetResult();
        IntPtr NextIcon = SendMessage(Form.Handle, 0x007F, (IntPtr)1, IntPtr.Zero);
        if (NextIcon == IntPtr.Zero || NextIcon == FirstIcon || IconHash(Form.Icon!) != IconHash(Morning))
            throw new Exception("重新显示主窗口后，Windows 未收到新的时段图标");
        return count + 4;
    }

    private static int VerifyDesktopEntryPoints()
    {
        (string[] Arguments, string Command)[] CaseList =
        [
            ([], "workbench"), (["--launch", "show"], "workbench"), (["--workbench"], "workbench"),
            (["--legacy-manager"], "legacy-manager"), (["--launch", "primary"], "primary"), (["--agents"], "collaboration")
        ];
        foreach (var Case in CaseList)
            if (Program.ResolveDesktopCommand(Case.Arguments) != Case.Command)
                throw new Exception("桌面启动命令不匹配 " + string.Join(" ", Case.Arguments));

        using var Form = new MainForm(new ManagerSettings(), true);
        IntPtr Handle = Form.Handle;
        foreach (string command in new[] { "show", "workbench" })
        {
            Form.HandleCommandAsync(command).GetAwaiter().GetResult();
            if (Form.Visible || IsWindowVisible(Handle)) throw new Exception("工作台入口不应显示旧管理器窗口");
        }
        return CaseList.Length + 2;
    }

    private static string IconHash(Icon Icon)
    {
        using var Bitmap = Icon.ToBitmap();
        using var Stream = new MemoryStream();
        Bitmap.Save(Stream, System.Drawing.Imaging.ImageFormat.Png);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Stream.ToArray()));
    }

    private static void VerifyBadge(Bitmap Bitmap, int Size)
    {
        if (Bitmap.Size != new Size(Size, Size) || Bitmap.GetPixel(0, 0).A != 0 ||
            Bitmap.GetPixel(Size - 1, 0).A != 0 || Bitmap.GetPixel(0, Size - 1).A != 0 ||
            Bitmap.GetPixel(Size / 2, 0).A != 0 || Bitmap.GetPixel(0, Size / 2).A != 0 ||
            Bitmap.GetPixel(Size / 2, Size - 1).A != 0 || Bitmap.GetPixel(Size - 1, Size / 2).A != 0 ||
            Bitmap.GetPixel(Size - 1, Size - 1).A != 0 || Bitmap.GetPixel(Size / 2, Size / 2).A != 255)
            throw new Exception($"MieDeck {Size} px 图标尺寸或透明度不匹配");
    }

    private static IEnumerable<Control> Descendants(Control Root)
    {
        foreach (Control Child in Root.Controls)
        {
            yield return Child;
            foreach (var Nested in Descendants(Child)) yield return Nested;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr Window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr Window, uint Message, IntPtr WParam, IntPtr LParam);

}
