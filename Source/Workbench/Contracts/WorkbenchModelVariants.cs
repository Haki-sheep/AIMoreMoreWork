namespace CodexInstanceManager.Workbench;

internal sealed class WorkbenchModelVariants
{
    private static readonly string[] EffortOrderList = ["none", "minimal", "low", "medium", "high", "xhigh", "extra-high", "max", "ultra"];
    private readonly Dictionary<string, Dictionary<string, string>> ModelDict = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> DefaultDict = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Id, WorkbenchModelSelection Selection)> NativeDict = new(StringComparer.OrdinalIgnoreCase);

    public List<string> ModelList => ModelDict.Keys.ToList();
    public List<string> ThinkingList => OrderEfforts(ModelDict.Values.SelectMany(ValueDict => ValueDict.Keys));
    public Dictionary<string, List<string>> ModelThinkingDict =>
        ModelDict.ToDictionary(Entry => Entry.Key, Entry => OrderEfforts(Entry.Value.Keys), StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, WorkbenchModelSelection> AliasDict => NativeDict.Where(Entry => !ModelDict.ContainsKey(Entry.Key))
        .ToDictionary(Entry => Entry.Key, Entry => Entry.Value.Selection, StringComparer.OrdinalIgnoreCase);

    public void Add(string NativeId, string Model, string Thinking)
    {
        NativeDict[NativeId] = (NativeId, new(Model, Thinking));
        if (!ModelDict.TryGetValue(Model, out var VariantDict))
        {
            VariantDict = new(StringComparer.Ordinal);
            ModelDict.Add(Model, VariantDict);
        }
        if (Thinking.Length != 0) VariantDict.TryAdd(Thinking, NativeId);
        if (!DefaultDict.ContainsKey(Model) || NativeId.Equals(Model, StringComparison.OrdinalIgnoreCase))
            DefaultDict[Model] = NativeId;
    }

    public WorkbenchModelSelection? FindNative(string NativeId) =>
        NativeDict.TryGetValue(NativeId, out var Native) ? Native.Selection : null;

    public bool HasEfforts(string Model) => ModelDict.TryGetValue(Model, out var VariantDict) && VariantDict.Count > 0;

    public void Prefer(string Model, string Thinking)
    {
        if (ModelDict.TryGetValue(Model, out var VariantDict) && VariantDict.TryGetValue(Thinking, out string? id))
            DefaultDict[Model] = id;
    }

    public void PreferNative(string NativeId)
    {
        if (NativeDict.TryGetValue(NativeId, out var Native)) DefaultDict[Native.Selection.Model] = Native.Id;
    }

    public WorkbenchModelSelection? FindDefault(string Model) =>
        DefaultDict.TryGetValue(Model, out string? id) ? FindNative(id) : null;

    public string? Resolve(string Model, string Thinking)
    {
        if (NativeDict.TryGetValue(Model, out var Legacy) && !ModelDict.ContainsKey(Model))
        {
            if (Thinking.Length == 0 || Thinking == Legacy.Selection.Thinking)
                return Legacy.Id;
            Model = Legacy.Selection.Model;
        }
        if (Thinking.Length == 0) return DefaultDict.GetValueOrDefault(Model);
        return ModelDict.GetValueOrDefault(Model)?.GetValueOrDefault(Thinking);
    }

    private static List<string> OrderEfforts(IEnumerable<string> ValueList) => ValueList.Distinct(StringComparer.Ordinal)
        .OrderBy(Value => EffortOrder(Value))
        .ThenBy(Value => Value, StringComparer.Ordinal).ToList();

    private static int EffortOrder(string Value)
    {
        int index = Array.IndexOf(EffortOrderList, Value);
        return index >= 0 ? index : EffortOrderList.Length;
    }
}
