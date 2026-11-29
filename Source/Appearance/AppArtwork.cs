namespace CodexInstanceManager;

public enum eAppIconPeriod { Midnight, Morning, Afternoon, Evening }

public static class AppArtwork
{
    public static eAppIconPeriod GetIconPeriod(DateTime LocalTime) => (eAppIconPeriod)(LocalTime.Hour / 6);

    internal static string AvatarName(eAppIconPeriod Period) => Period switch
    {
        eAppIconPeriod.Midnight => "app-midnight",
        eAppIconPeriod.Morning => "app",
        eAppIconPeriod.Afternoon => "app-afternoon",
        eAppIconPeriod.Evening => "app-evening",
        _ => throw new ArgumentOutOfRangeException(nameof(Period))
    };

    internal static string AvatarUrl(eAppIconPeriod Period) => "/avatars/" + AvatarName(Period) + ".png";

    /// <summary>
    /// 返回独立图标副本 由调用方释放
    /// </summary>
    public static Icon CreateIcon(int Size = 64) => CreateIcon(eAppIconPeriod.Morning, Size);

    public static Icon CreateIcon(eAppIconPeriod Period, int Size = 64)
    {
        string resource = Period == eAppIconPeriod.Morning ? "MmAgentWork.Icon" : "MmAgentWork.Icon." + AvatarName(Period);
        using var Stream = typeof(AppArtwork).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("缺少应用图标资源 " + resource);
        using var Source = new Icon(Stream, Size, Size);
        return (Icon)Source.Clone();
    }

    /// <summary>
    /// 返回独立背景位图 由调用方释放
    /// </summary>
    public static Bitmap CreateBackground()
    {
        using var Stream = typeof(AppArtwork).Assembly.GetManifestResourceStream("MmAgentWork.Background")
            ?? throw new InvalidDataException("缺少 AIMoreMoreWork 背景资源");
        using var Source = Image.FromStream(Stream);
        return new Bitmap(Source);
    }
}
