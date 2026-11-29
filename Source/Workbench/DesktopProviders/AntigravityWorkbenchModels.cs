using System.Text.Json;

namespace CodexInstanceManager.Workbench;

internal sealed class AntigravityWorkbenchModels
{
    private static readonly string[] ThinkingSuffixList = ["extra-high", "minimal", "medium", "xhigh", "none", "high", "low", "max"];
    private readonly Dictionary<string, JsonElement> NativeDict = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageCapabilities> ImageDict = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkbenchModelVariants Variants = new();
    private sealed record ImageCapabilities(bool SupportsImages, HashSet<string> MimeTypeHashList);

    public AntigravityWorkbenchModels(JsonElement Config)
    {
        foreach (var Entry in Config.DesktopField("clientModelConfigs").ArrayItems())
        {
            string id = Entry.DesktopText("modelId");
            if (id.Length != 0 && Entry.DesktopField("modelOrAlias").ValueKind == JsonValueKind.Object && NativeDict.TryAdd(id, Entry))
                ImageDict.Add(id, ReadImageCapabilities(Entry));
        }
        var Groups = Config.DesktopField("groupedModels");
        var GroupedVariantDict = new Dictionary<string, WorkbenchModelSelection>(StringComparer.OrdinalIgnoreCase);
        if (Groups.ValueKind == JsonValueKind.Object)
        {
            foreach (var Group in Groups.EnumerateObject())
            {
                foreach (var Level in Group.Value.DesktopField("supportedThinkingLevels").ArrayItems())
                {
                    string thinking = Level.DesktopText("thinkingSuffix");
                    string variant = Group.Name + "-" + thinking;
                    if (thinking.Length != 0 && NativeDict.ContainsKey(variant)) GroupedVariantDict.TryAdd(variant, new(Group.Name, thinking));
                }
            }
        }
        foreach (string id in NativeDict.Keys)
        {
            if (GroupedVariantDict.TryGetValue(id, out var Grouped)) Variants.Add(id, Grouped.Model, Grouped.Thinking);
            else
            {
                string? suffix = ThinkingSuffixList.FirstOrDefault(Value => id.EndsWith("-" + Value, StringComparison.Ordinal));
                string model = suffix is null ? id : id[..^(suffix.Length + 1)];
                if (suffix is not null && !GroupedVariantDict.Values.Any(Entry => Entry.Model.Equals(model, StringComparison.OrdinalIgnoreCase)))
                    Variants.Add(id, model, suffix);
                else Variants.Add(id, id, "");
            }
        }
        foreach (string model in Variants.ModelList) Variants.Prefer(model, "high");
        string nativeDefault = FindModelId(Config.DesktopField("defaultOverrideModelConfig").DesktopField("modelOrAlias")) ?? "";
        Variants.PreferNative(nativeDefault);
        var Default = Variants.FindNative(nativeDefault);
        DefaultModel = Default?.Model ?? "";
        DefaultThinking = string.IsNullOrEmpty(Default?.Thinking) ? null : Default.Thinking;
    }

    public string DefaultModel { get; }
    public string? DefaultThinking { get; }
    public bool SupportsImages => ImageDict.Values.Any(Capabilities => Capabilities.SupportsImages);
    public List<string> ModelList => Variants.ModelList;
    public List<string> ThinkingList => Variants.ThinkingList;
    public Dictionary<string, List<string>> ModelThinkingDict => Variants.ModelThinkingDict;
    public Dictionary<string, WorkbenchModelSelection> AliasDict => Variants.AliasDict;

    public string ModelId(JsonElement Alias) => FindModelId(Alias)
        ?? throw new InvalidOperationException("当前 Antigravity 会话模型不在可用目录中，请先选择模型");

    public JsonElement Resolve(string Model, string Thinking)
    {
        var Alias = FindVariant(Model, Thinking);
        return Alias.ValueKind == JsonValueKind.Object ? Alias : throw new InvalidOperationException(Thinking.Length == 0
            ? $"Antigravity 模型 {Model} 不可用"
            : $"Antigravity 模型 {Model} 不支持思考档位 {Thinking}");
    }

    public JsonElement FindVariant(string Model, string Thinking) =>
        Variants.Resolve(Model, Thinking) is { } Id ? NativeDict[Id].DesktopField("modelOrAlias") : default;

    public WorkbenchAttachmentValidationError? ValidateImages(JsonElement Alias, IEnumerable<string> MimeTypeList)
    {
        string? id = FindModelId(Alias);
        if (id is null || !ImageDict[id].SupportsImages)
            return new("model_images_not_supported", id is null ? "无法确认当前 Antigravity 模型支持图片" : $"Antigravity 模型 {id} 不支持图片");
        foreach (string MimeType in MimeTypeList)
            if (!ImageDict[id].MimeTypeHashList.Contains(MimeType))
                return new("unsupported_image_format", $"Antigravity 模型 {id} 不支持图片格式 {MimeType}");
        return null;
    }

    private static ImageCapabilities ReadImageCapabilities(JsonElement Entry)
    {
        var MimeTypes = Entry.DesktopField("supportedMimeTypes");
        var MimeTypeList = MimeTypes.ValueKind switch
        {
            JsonValueKind.Object => MimeTypes.EnumerateObject().Where(Entry => Entry.Value.ValueKind == JsonValueKind.True).Select(Entry => Entry.Name),
            JsonValueKind.Array => MimeTypes.ArrayItems().Where(Value => Value.ValueKind == JsonValueKind.String).Select(Value => Value.GetString()!),
            _ => Enumerable.Empty<string>()
        };
        return new(Entry.DesktopField("supportsImages").ValueKind == JsonValueKind.True, MimeTypeList.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private string? FindModelId(JsonElement Alias)
    {
        if (Alias.ValueKind != JsonValueKind.Object) return null;
        foreach (var Entry in NativeDict)
        {
            var Candidate = Entry.Value.DesktopField("modelOrAlias");
            if (Candidate.EnumerateObject().All(Property => Alias.TryGetProperty(Property.Name, out var Value) &&
                Value.GetRawText() == Property.Value.GetRawText()) && Candidate.EnumerateObject().Count() == Alias.EnumerateObject().Count())
                return Entry.Key;
        }
        return null;
    }
}
