using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexInstanceManager.Workbench;

internal sealed class CursorWorkbenchModels
{
    private static readonly Regex VariantSuffix = new(
        @"-(extra-high|minimal|medium|xhigh|none|high|low|max|ultra)(?=(?:-(?:fast|thinking|[0-9]+[km]))*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LegacyClaudeId = new(
        @"^claude-(\d+)(?:\.(\d+))?-(opus|sonnet|haiku)(?=-|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly WorkbenchModelVariants Variants = new();
    private readonly HashSet<string> CliNativeIdHashList;

    public CursorWorkbenchModels(List<string> NativeIdList, JsonElement Catalog, string ConfiguredModel,
        string SelectedModel, string? SelectedThinking, string GeneralDefault)
    {
        CliNativeIdHashList = NativeIdList.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var EntryList = Catalog.Field("models").Elements().ToList();
        foreach (string id in NativeIdList)
        {
            var Selection = Normalize(id);
            Variants.Add(id, Selection.Model, Selection.Thinking);
        }
        foreach (var Entry in EntryList)
        {
            string model = Entry.Text("value");
            if (model.Length == 0) continue;
            if (NativeIdList.Count == 0) Variants.Add(model, model, "");
            string thinking = DefaultCatalogThinking(Entry);
            if (thinking.Length == 0) continue;
            foreach (string candidate in new[] { model, model + "-fast" })
            {
                if (Variants.FindNative(candidate) is { Thinking.Length: 0 } && Variants.Resolve(candidate, thinking) is null &&
                    Variants.HasEfforts(candidate))
                    Variants.Add(candidate, candidate, thinking);
                Variants.Prefer(candidate, thinking);
            }
        }
        if (SelectedThinking is not null) Variants.Prefer(SelectedModel, SelectedThinking);
        var Default = ConfiguredModel.Length != 0
            ? Variants.FindNative(ConfiguredModel) ?? Variants.FindDefault(ConfiguredModel)
            : Variants.FindDefault(SelectedModel) ?? Variants.FindNative(SelectedModel) ??
                Variants.FindNative(GeneralDefault) ?? Variants.FindDefault(GeneralDefault);
        if (Default is not null)
        {
            DefaultModel = Default.Model;
            DefaultThinking = CliWorkbenchJson.Optional(Default.Thinking);
        }
        else DefaultModel = ConfiguredModel;
    }

    public string DefaultModel { get; }
    public string? DefaultThinking { get; }
    public bool HasDirectory => Variants.ModelList.Count != 0;
    public bool HasCliDirectory => CliNativeIdHashList.Count != 0;
    public List<string> ModelList
    {
        get
        {
            var ModelList = Variants.ModelList;
            if (DefaultModel.Length != 0 && !ModelList.Contains(DefaultModel, StringComparer.OrdinalIgnoreCase))
                ModelList.Insert(0, DefaultModel);
            return ModelList;
        }
    }
    public List<string> ThinkingList => Variants.ThinkingList;
    public Dictionary<string, List<string>> ModelThinkingDict => Variants.ModelThinkingDict;
    public Dictionary<string, WorkbenchModelSelection> AliasDict => Variants.AliasDict;

    public string Resolve(string Model, string Thinking)
    {
        if (Model.Length == 0 && Thinking.Length == 0) return "";
        return ResolveVariant(Model, Thinking) ?? (Thinking.Length == 0 ? Model
            : throw new NotSupportedException($"Cursor 模型 {Model} 不支持思考档位 {Thinking}"));
    }

    public string? ResolveFormation(string Model, string Effort)
    {
        string? id = ResolveVariant(CliWorkbenchJson.Or(Model, DefaultModel), Effort);
        return id is not null && CliNativeIdHashList.Contains(id) ? id : null;
    }

    private string? ResolveVariant(string Model, string Thinking)
    {
        if (Variants.Resolve(Model, Thinking) is { } NativeId) return NativeId;
        var Selection = Normalize(Model);
        return Variants.Resolve(Selection.Model, CliWorkbenchJson.Or(Thinking, Selection.Thinking));
    }

    private static WorkbenchModelSelection Normalize(string NativeId)
    {
        var Match = VariantSuffix.Match(NativeId);
        string model = Match.Success ? NativeId.Remove(Match.Index, Match.Length) : NativeId;
        string thinking = Match.Success ? Match.Groups[1].Value.ToLowerInvariant() : "";
        model = LegacyClaudeId.Replace(model, Entry => "claude-" + Entry.Groups[3].Value + "-" + Entry.Groups[1].Value +
            (Entry.Groups[2].Success ? "-" + Entry.Groups[2].Value : ""));
        return new(model, thinking);
    }

    private static string DefaultCatalogThinking(JsonElement Entry)
    {
        var Option = Entry.Field("configOptions").Elements().FirstOrDefault(Value => Value.Text("category") == "thought_level" &&
            Value.Field("options").Elements().Any(Item => Item.Text("value") is not ("" or "true" or "false")));
        return Option.Text("currentValue") is "true" or "false" ? "" : Option.Text("currentValue");
    }
}
