using System.Text.Json;
using RotmgTrackerV1.Core.Enums;

namespace RotmgTrackerV1.Core.Services;

/// <summary>Small persistent per-machine UI flags (ui_settings.json next to the database).</summary>
public class UiSettings
{
    private const string FileName = "ui_settings.json";
    public static readonly string[] DefaultCharacterBarOrder = ["fame", "exalt", "stars", "gold", "season", "pass"];
    public static readonly string[] ValidThemes = ["dark", "light", "obsidian", "emerald"];
    public static readonly BagType[] ConfigurableBagTypes =
    [
        BagType.WhiteBag,
        BagType.OrangeBag,
        BagType.RedBag,
        BagType.GoldBag,
        BagType.BlueBag,
        BagType.CyanBag,
        BagType.EggBag,
        BagType.PurpleBag
    ];

    private readonly object _sync = new();
    private readonly string _path;
    private bool _showLegacyOpenings;
    private bool _debugMode;
    private bool _soundOnWhiteBag = true;
    private bool _soundOnDreamSet = true;
    private bool _includeVaultInCollection = true;
    private string _theme = "dark";
    private string _seasonEndDate = string.Empty;
    private string _passEndDate = string.Empty;
    private List<string> _characterBarOrder = new(DefaultCharacterBarOrder);
    private HashSet<BagType> _trackedBags = new(ConfigurableBagTypes);

    public event Action? Changed;

    public UiSettings()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RotmgTracker");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, FileName);
        Load();
    }

    public bool ShowLegacyOpenings
    {
        get { lock (_sync) return _showLegacyOpenings; }
        set
        {
            bool changed = false;
            lock (_sync)
            {
                if (_showLegacyOpenings != value)
                {
                    _showLegacyOpenings = value;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public bool DebugMode
    {
        get { lock (_sync) return _debugMode; }
        set
        {
            bool changed = false;
            lock (_sync)
            {
                if (_debugMode != value)
                {
                    _debugMode = value;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public bool SoundOnWhiteBag
    {
        get { lock (_sync) return _soundOnWhiteBag; }
        set
        {
            bool changed = false;
            lock (_sync)
            {
                if (_soundOnWhiteBag != value)
                {
                    _soundOnWhiteBag = value;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public bool SoundOnDreamSet
    {
        get { lock (_sync) return _soundOnDreamSet; }
        set
        {
            bool changed = false;
            lock (_sync)
            {
                if (_soundOnDreamSet != value)
                {
                    _soundOnDreamSet = value;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public bool IncludeVaultInCollection
    {
        get { lock (_sync) return _includeVaultInCollection; }
        set
        {
            bool changed = false;
            lock (_sync)
            {
                if (_includeVaultInCollection != value)
                {
                    _includeVaultInCollection = value;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public string Theme
    {
        get { lock (_sync) return _theme; }
        set
        {
            string normalized = ValidThemes.Contains(value, StringComparer.OrdinalIgnoreCase)
                ? value.ToLowerInvariant()
                : "dark";
            bool changed = false;
            lock (_sync)
            {
                if (!string.Equals(_theme, normalized, StringComparison.Ordinal))
                {
                    _theme = normalized;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public void CycleTheme()
    {
        string cur = Theme;
        int idx = Array.IndexOf(ValidThemes, cur);
        Theme = ValidThemes[(idx + 1) % ValidThemes.Length];
    }

    public string SeasonEndDate
    {
        get { lock (_sync) return _seasonEndDate; }
        set
        {
            string clean = (value ?? string.Empty).Trim();
            bool changed = false;
            lock (_sync)
            {
                if (!string.Equals(_seasonEndDate, clean, StringComparison.Ordinal))
                {
                    _seasonEndDate = clean;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public string PassEndDate
    {
        get { lock (_sync) return _passEndDate; }
        set
        {
            string clean = (value ?? string.Empty).Trim();
            bool changed = false;
            lock (_sync)
            {
                if (!string.Equals(_passEndDate, clean, StringComparison.Ordinal))
                {
                    _passEndDate = clean;
                    Save();
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }
    }

    public void ResetCharacterBarOrder() => SetCharacterBarOrder(DefaultCharacterBarOrder);

    public IReadOnlyList<string> CharacterBarOrder
    {
        get { lock (_sync) return _characterBarOrder.ToList(); }
    }

    public void SetCharacterBarOrder(IEnumerable<string> order)
    {
        var normalized = NormalizeOrder(order);
        bool changed = false;
        lock (_sync)
        {
            if (!_characterBarOrder.SequenceEqual(normalized))
            {
                _characterBarOrder = normalized;
                Save();
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    public bool IsBagTracked(BagType bag)
    {
        lock (_sync) return _trackedBags.Contains(bag);
    }

    public void SetBagTracked(BagType bag, bool enabled)
    {
        bool changed = false;
        lock (_sync)
        {
            changed = enabled ? _trackedBags.Add(bag) : _trackedBags.Remove(bag);
            if (changed) Save();
        }
        if (changed) Changed?.Invoke();
    }

    public void ResetTrackedBags()
    {
        bool changed = false;
        lock (_sync)
        {
            if (_trackedBags.Count != ConfigurableBagTypes.Length)
            {
                _trackedBags = new HashSet<BagType>(ConfigurableBagTypes);
                Save();
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private static List<string> NormalizeOrder(IEnumerable<string>? raw)
    {
        var result = new List<string>();
        if (raw != null)
        {
            foreach (var item in raw)
            {
                if (DefaultCharacterBarOrder.Contains(item) && !result.Contains(item))
                    result.Add(item);
            }
        }
        foreach (var def in DefaultCharacterBarOrder)
        {
            if (!result.Contains(def))
                result.Add(def);
        }
        return result;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            var root = doc.RootElement;

            if (root.TryGetProperty("ShowLegacyOpenings", out var v) &&
                (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                _showLegacyOpenings = v.GetBoolean();

            if (root.TryGetProperty("DebugMode", out var d) &&
                (d.ValueKind == JsonValueKind.True || d.ValueKind == JsonValueKind.False))
                _debugMode = d.GetBoolean();

            if (root.TryGetProperty("SoundOnWhiteBag", out var sw) &&
                (sw.ValueKind == JsonValueKind.True || sw.ValueKind == JsonValueKind.False))
                _soundOnWhiteBag = sw.GetBoolean();

            if (root.TryGetProperty("SoundOnDreamSet", out var sd) &&
                (sd.ValueKind == JsonValueKind.True || sd.ValueKind == JsonValueKind.False))
                _soundOnDreamSet = sd.GetBoolean();

            if (root.TryGetProperty("IncludeVaultInCollection", out var iv) &&
                (iv.ValueKind == JsonValueKind.True || iv.ValueKind == JsonValueKind.False))
                _includeVaultInCollection = iv.GetBoolean();

            if (root.TryGetProperty("Theme", out var th) && th.ValueKind == JsonValueKind.String)
            {
                string t = (th.GetString() ?? "dark").ToLowerInvariant();
                if (ValidThemes.Contains(t))
                    _theme = t;
            }

            if (root.TryGetProperty("SeasonEndDate", out var se) && se.ValueKind == JsonValueKind.String)
                _seasonEndDate = (se.GetString() ?? string.Empty).Trim();

            if (root.TryGetProperty("PassEndDate", out var pe) && pe.ValueKind == JsonValueKind.String)
                _passEndDate = (pe.GetString() ?? string.Empty).Trim();

            if (root.TryGetProperty("CharacterBarOrder", out var ord) && ord.ValueKind == JsonValueKind.Array)
            {
                var list = ord.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()!)
                    .ToList();
                _characterBarOrder = NormalizeOrder(list);
            }

            if (root.TryGetProperty("TrackedBags", out var tb) && tb.ValueKind == JsonValueKind.Array)
            {
                var parsed = new HashSet<BagType>();
                foreach (var el in tb.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<BagType>(el.GetString(), ignoreCase: true, out var bt) &&
                        ConfigurableBagTypes.Contains(bt))
                    {
                        parsed.Add(bt);
                    }
                }
                _trackedBags = parsed;
            }
        }
        catch { }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(
                new
                {
                    ShowLegacyOpenings = _showLegacyOpenings,
                    DebugMode = _debugMode,
                    SoundOnWhiteBag = _soundOnWhiteBag,
                    SoundOnDreamSet = _soundOnDreamSet,
                    IncludeVaultInCollection = _includeVaultInCollection,
                    Theme = _theme,
                    SeasonEndDate = _seasonEndDate,
                    PassEndDate = _passEndDate,
                    CharacterBarOrder = _characterBarOrder,
                    TrackedBags = ConfigurableBagTypes.Where(b => _trackedBags.Contains(b)).Select(b => b.ToString()).ToList()
                },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_path, json);
        }
        catch { }
    }
}
