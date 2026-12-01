using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexInstanceManager.Workbench;

internal static class DesktopAppLauncher
{
    internal static void Open(string name, string installDirectory, Func<string, bool> Match)
    {
        string executable = FindExecutable(name, name + ".exe", installDirectory, Match);
        using var Child = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        });
    }

    internal static string FindExecutable(string AppName, string ExecutableName, string InstallDirectory, Func<string, bool> IsDesktopExecutable) =>
        TryFindExecutable(AppName, ExecutableName, InstallDirectory, IsDesktopExecutable, out string? executable)
            ? executable!
            : throw new FileNotFoundException("未找到已安装的 " + AppName + " 桌面程序 " + ExecutableName);

    internal static bool TryFindExecutable(string AppName, string ExecutableName, string InstallDirectory, Func<string, bool> IsDesktopExecutable,
        out string? Executable)
    {
        Executable = null;
        bool IsMatch(string Value) => Path.IsPathFullyQualified(Value)
            && Path.GetFileName(Value).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase)
            && File.Exists(Value) && IsDesktopExecutable(Value);

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string root in new[]
        {
            Path.Combine(local, "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        })
        {
            if (root.Length == 0) continue;
            string PathValue = Path.Combine(root, InstallDirectory, ExecutableName);
            if (IsMatch(PathValue)) { Executable = PathValue; return true; }
        }

        foreach (var eFolder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            string Root = Environment.GetFolderPath(eFolder);
            if (!Directory.Exists(Root)) continue;
            foreach (string ShortcutPath in Directory.EnumerateFiles(Root, AppName + ".lnk", SearchOption.AllDirectories))
            {
                string Target = ShortcutTarget(ShortcutPath);
                if (IsMatch(Target)) { Executable = Target; return true; }
            }
        }
        return false;
    }

    private static string ShortcutTarget(string ShortcutPath)
    {
        var ShellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        var Shell = Activator.CreateInstance(ShellType)!;
        try
        {
            object Shortcut = ((dynamic)Shell).CreateShortcut(ShortcutPath);
            try { return Environment.ExpandEnvironmentVariables((string)((dynamic)Shortcut).TargetPath); }
            finally { Marshal.ReleaseComObject(Shortcut); }
        }
        finally { Marshal.ReleaseComObject(Shell); }
    }
}
