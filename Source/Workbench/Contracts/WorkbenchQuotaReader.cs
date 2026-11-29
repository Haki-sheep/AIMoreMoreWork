using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal static class WorkbenchQuotaReader
{
    public static WorkbenchTargetQuota? ReadCodex(JsonElement Account, JsonElement Limits, DateTimeOffset Now)
    {
        var Snapshot = Limits.Field("rateLimitsByLimitId").Field("codex");
        if (Snapshot.ValueKind != JsonValueKind.Object) Snapshot = Limits.Field("rateLimits");
        string planType = Account.Field("account").Text("planType");
        if (planType is "" or "unknown") planType = Snapshot.Text("planType");
        string plan = planType switch
        {
            "free" => "Free",
            "go" => "Go",
            "plus" => "Plus",
            "pro" or "prolite" => "Pro",
            "team" => "Team",
            "business" or "self_serve_business_usage_based" => "Business",
            "enterprise" or "enterprise_cbp_usage_based" => "Enterprise",
            "edu" => "Edu",
            "unknown" => "",
            _ => planType
        };
        var WindowList = new List<WorkbenchQuotaWindow>();
        AddWindow(Snapshot.Field("primary"), "主要限额");
        AddWindow(Snapshot.Field("secondary"), "次要限额");
        return Build(plan, WindowList, Now);

        void AddWindow(JsonElement Window, string Label)
        {
            var Used = Window.Field("usedPercent");
            if (Used.ValueKind != JsonValueKind.Number || !Used.TryGetInt32(out int used) || used is < 0 or > 100) return;
            var Duration = Window.Field("windowDurationMins");
            string label = Duration.ValueKind == JsonValueKind.Number && Duration.TryGetInt32(out int minutes) && minutes > 0
                ? WindowLabel(minutes) : Label;
            var Reset = Window.Field("resetsAt");
            DateTimeOffset? ResetAt = Reset.ValueKind == JsonValueKind.Number && Reset.TryGetInt64(out long unix) &&
                unix is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
            var Item = new WorkbenchQuotaWindow(label, null, 100 - used, ResetAt);
            if (!WindowList.Contains(Item)) WindowList.Add(Item);
        }
    }

    public static WorkbenchTargetQuota? ReadAntigravity(JsonElement Status, JsonElement Summary, JsonElement Config, DateTimeOffset Now)
    {
        string plan = CliWorkbenchJson.Or(Status.Field("userTier").Text("name"), Status.Field("planStatus").Field("planInfo").Text("planName"));
        var Response = Summary.Field("response");
        var WindowList = new List<WorkbenchQuotaWindow>();
        var IdHashList = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Group in Response.Field("groups").Elements())
        {
            string group = Group.Text("displayName");
            foreach (var Bucket in Group.Field("buckets").Elements()) AddBucket(Bucket, group);
        }
        foreach (var Bucket in Response.Field("buckets").Elements()) AddBucket(Bucket, "");
        if (WindowList.Count == 0)
        {
            if (Config.ValueKind != JsonValueKind.Object) Config = Status.Field("cascadeModelConfigData");
            var QuotaGroupDict = new Dictionary<(int Remaining, DateTimeOffset? ResetAt), List<string>>();
            var Groups = Config.Field("groupedModels");
            var ModelGroupDict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Groups.ValueKind == JsonValueKind.Object)
            {
                foreach (var Group in Groups.EnumerateObject())
                {
                    foreach (var Level in Group.Value.Field("supportedThinkingLevels").Elements())
                    {
                        string suffix = Level.Text("thinkingSuffix");
                        if (suffix.Length != 0) ModelGroupDict.TryAdd(Group.Name + "-" + suffix,
                            CliWorkbenchJson.Or(Group.Value.Text("displayName"), Group.Name));
                    }
                }
            }
            foreach (var Model in Config.Field("clientModelConfigs").Elements())
            {
                var Quota = Model.Field("quotaInfo");
                if (!TryFraction(Quota, out int remaining)) continue;
                string model = Model.Text("modelId");
                string name = ModelGroupDict.GetValueOrDefault(model) ?? CliWorkbenchJson.Or(Model.Text("label"), model);
                var Key = (remaining, ReadReset(Quota));
                if (!QuotaGroupDict.TryGetValue(Key, out var NameList)) QuotaGroupDict.Add(Key, NameList = []);
                if (name.Length != 0 && !NameList.Contains(name, StringComparer.Ordinal)) NameList.Add(name);
            }
            foreach (var (Key, NameList) in QuotaGroupDict)
                WindowList.Add(new("模型额度", CliWorkbenchJson.Optional(string.Join(" / ", NameList)), Key.Remaining, Key.ResetAt));
        }
        return Build(plan, WindowList, Now);

        void AddBucket(JsonElement Bucket, string Group)
        {
            if (Bucket.Flag("disabled") || !TryFraction(Bucket, out int remaining)) return;
            string id = Bucket.Text("bucketId");
            if (id.Length != 0 && !IdHashList.Add(id)) return;
            string window = Bucket.Text("window");
            string label = window.ToLowerInvariant() switch
            {
                "weekly" or "quota_window_weekly" or "quota_summary_window_weekly" => "Weekly",
                "5h" or "five_hours" or "quota_window_five_hours" or "quota_summary_window_five_hours" => "5h",
                _ => CliWorkbenchJson.Or(Bucket.Text("displayName"), window)
            };
            if (label.Length != 0)
                WindowList.Add(new(label, CliWorkbenchJson.Optional(Group), remaining, ReadReset(Bucket)));
        }
    }

    private static string WindowLabel(int Minutes) => Minutes switch
    {
        10_080 => "Weekly",
        _ => Minutes % 60 == 0 ? FormattableString.Invariant($"{Minutes / 60}h") : FormattableString.Invariant($"{Minutes}m")
    };

    private static DateTimeOffset? ReadReset(JsonElement Value)
    {
        var Reset = Value.Field("resetTime");
        return Reset.ValueKind == JsonValueKind.String && Reset.TryGetDateTimeOffset(out var ResetAt) ? ResetAt : null;
    }

    private static bool TryFraction(JsonElement Value, out int Remaining)
    {
        var Fraction = Value.Field("remainingFraction");
        if (Fraction.ValueKind == JsonValueKind.Number && Fraction.TryGetDouble(out double fraction) && fraction is >= 0 and <= 1)
        {
            Remaining = (int)Math.Round(fraction * 100, MidpointRounding.AwayFromZero);
            return true;
        }
        Remaining = 0;
        return false;
    }

    private static WorkbenchTargetQuota? Build(string Plan, List<WorkbenchQuotaWindow> WindowList, DateTimeOffset Now)
    {
        if (Plan.Length == 0 && WindowList.Count == 0) return null;
        int? primary = WindowList.Where(Window => Window.Label == "Weekly").Select(Window => (int?)Window.RemainingPercent).Min() ??
            WindowList.Select(Window => (int?)Window.RemainingPercent).Min();
        return new(Plan, primary, WindowList, UpdatedAt: Now);
    }
}
