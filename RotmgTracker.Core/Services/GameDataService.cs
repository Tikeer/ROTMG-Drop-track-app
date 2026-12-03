using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RotmgTrackerV1.Core.Enums;

namespace RotmgTrackerV1.Core.Services;

public record ItemMetadata(
    int ItemId,
    string Name,
    DropType Quality,
    int Tier,
    bool IsShiny = false,
    int BagTypeId = 0,
    int SlotType = 0,
    string ForgeTier = "",
    string TextureFile = "",
    int TextureIndex = 0,
    int FeedPower = 0,
    int FameBonus = 0,
    bool IsReskin = false,
    bool IsLegacy = false,
    string SetName = "",
    int MinDamage = 0,
    int MaxDamage = 0,
    int NumProjectiles = 1,
    double RateOfFire = 1.0,
    bool ArmorPiercing = false)
{
    public bool IsWeapon => SlotType is 1 or 2 or 3 or 8 or 17 or 24;
    public bool IsArmor => SlotType is 6 or 7 or 14;
    public bool IsRing => SlotType == 9;
    public bool IsAbility => SlotType > 0 && !IsWeapon && !IsArmor && !IsRing;
    public bool IsWeaponOrArmor => IsWeapon || IsArmor;
    public bool IsAbilityOrRing => IsAbility || IsRing;
}

public record EnemyMetadata(
    int ObjectType,
    string IdName,
    string DisplayName,
    bool IsBoss,
    int MaxHp,
    string TextureFile = "",
    int TextureIndex = 0,
    string Category = "",   // "", "DungeonBoss", "AdeptEncounter", "VeteranEncounter"
    int Defense = 0);

public record PortalMetadata(
    int ObjectType,
    string PortalId,
    string DungeonName,
    double GraveDifficulty,
    string TextureFile = "",
    int TextureIndex = 0);

public record MarkMetadata(
    int ItemId,
    string MarkName,
    string BossName,
    string DungeonName,
    string TextureFile = "",
    int TextureIndex = 0);

public record BagSpriteMetadata(
    int ObjectType,
    BagType BagType,
    bool IsFat,
    string TextureFile,
    int TextureIndex);

public record ClassSpriteMetadata(
    RotmgClass Class,
    int ObjectType,
    string TextureFile,
    int TextureIndex);

public record SkinSpriteMetadata(
    int SkinId,
    string Name,
    string TextureFile,
    int TextureIndex);

public record SpriteRef(string TextureFile, int TextureIndex);

public record EnchantmentMetadata(int Id, string Name, string Description);

public class GameDataService
{
    private sealed record ForgeXmlEntry(
        int LegendaryDismantle,
        int RareDismantle,
        int CommonDismantle,
        bool IsRealmWhite);

    private readonly string _appDataDir;
    private readonly string _itemCatalogPath;
    private readonly string _enemyCatalogPath;
    private readonly string _portalCatalogPath;
    private readonly string _markCatalogPath;
    private readonly string _lootOnlyCatalogPath;
    private readonly string _visualCatalogPath;
    private readonly string _enchantCatalogPath;
    private readonly object _catalogLock = new();

    private readonly Dictionary<int, ItemMetadata> _items = new();
    private readonly Dictionary<int, EnemyMetadata> _enemies = new();
    private readonly Dictionary<string, PortalMetadata> _portalsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, PortalMetadata> _portalsByType = new();
    private readonly Dictionary<int, MarkMetadata> _marks = new();
    private readonly Dictionary<int, EnchantmentMetadata> _enchantments = new();
    private readonly Dictionary<int, ItemMetadata> _lootOnlyItems = new();
    private readonly Dictionary<int, RotmgClass> _playerClasses = new();
    private readonly Dictionary<int, BagSpriteMetadata> _bagSprites = new();
    private readonly Dictionary<RotmgClass, ClassSpriteMetadata> _classSprites = new();
    private readonly Dictionary<int, SkinSpriteMetadata> _skinSprites = new();
    private readonly List<string> _bossReasons = new();

    private readonly Dictionary<int, BagType> _bagContainers = new()
    {
        // Zwykłe worki (potwierdzone 100% w resources.assets XML: "Loot Bag 0..9")
        { 0x0500, BagType.BrownBag },  // Loot Bag 0
        { 0x0506, BagType.PinkBag },   // Loot Bag 1
        { 0x0507, BagType.PurpleBag }, // Loot Bag 2
        { 0x0508, BagType.EggBag },    // Loot Bag 3
        { 0x0509, BagType.CyanBag },   // Loot Bag 4
        { 0x050B, BagType.BlueBag },   // Loot Bag 5
        { 0x050C, BagType.WhiteBag },  // Loot Bag 6
        { 0x050E, BagType.GoldBag },   // Loot Bag 7
        { 0x050F, BagType.OrangeBag }, // Loot Bag 8 (ST)
        { 0x06AC, BagType.RedBag },    // Loot Bag 9 (Tops)

        // Worki Boost / fat (potwierdzone 100% w resources.assets XML: "Loot Bag 0..9 Boost")
        { 0x06AD, BagType.BrownBag },  // Loot Bag 0 Boost
        { 0x06AE, BagType.PinkBag },   // Loot Bag 1 Boost
        { 0x06BA, BagType.PurpleBag }, // Loot Bag 2 Boost
        { 0x06BB, BagType.EggBag },    // Loot Bag 3 Boost
        { 0x06BD, BagType.CyanBag },   // Loot Bag 4 Boost
        { 0x06BE, BagType.BlueBag },   // Loot Bag 5 Boost
        { 0x0510, BagType.WhiteBag },  // Loot Bag 6 Boost (fat white bag!)
        { 0x06BC, BagType.GoldBag },   // Loot Bag 7 Boost (fat gold bag!)
        { 0x06BF, BagType.OrangeBag }, // Loot Bag 8 Boost (fat orange/ST bag!)
        { 0x06C0, BagType.RedBag }     // Loot Bag 9 Boost (fat red bag!)
    };

    private static readonly HashSet<int> FatBagObjectTypes =
    [
        0x0510, 0x06AD, 0x06AE, 0x06BA, 0x06BB, 0x06BC, 0x06BD, 0x06BE, 0x06BF, 0x06C0
    ];

    private static readonly HashSet<int> ValidEquipmentSlotTypes =
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9,
        11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25,
        27, 28, 29, 30, 31, 32, 33, 34
    ];

    private static readonly string[] ExcludedItemKeywords =
    [
        "Rehearsal", "(Rehearsal)", "Admin", "Test ", " Test", "Cheat",
        "Deprecated", "Placeholder", "Shard", "Token", "Mark of ",
        "Mystery ", "Skin", "Pet Stone", "Dye", "Cloth", "Key",
        "Tincture", "Effusion", "Elixir", "Drake Egg", " Shot "
    ];

    private static readonly string[] ExcludedPortalKeywords =
    [
        "Rehearsal", "Legacy ", "(Heroic)", "Arena", "Test",
        "Treasure Room", "Consolation", "Gates", "Graves",
        "Final Battle", "Wine Cellar Short", "Cowardice",
        "Glowing Realm", "Snowball", "Encounter", "Oryxmania",
        "Oryx Mania", "LOD Rock Dragon", "Chicken Chamber"
    ];

    public string ExtractionStatus { get; private set; } = "Not initialized";
    private int _rescanRunning;
    public bool IsRescanning => Volatile.Read(ref _rescanRunning) == 1;

    /// <summary>Runs resources.assets scan on a dedicated background thread so UI never stalls.</summary>
    public Task<int> RescanGameFilesAsync(string? customResourcesAssetsPath = null)
    {
        if (Interlocked.CompareExchange(ref _rescanRunning, 1, 0) != 0)
            return Task.FromResult(0);

        return Task.Factory.StartNew(() =>
        {
            try
            {
                return TryAutoExtractFromInstalledGame(customResourcesAssetsPath);
            }
            finally
            {
                Volatile.Write(ref _rescanRunning, 0);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public GameDataService()
    {
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RotmgTracker");
        Directory.CreateDirectory(_appDataDir);

        // Podbicie wersji katalogu itemów (v12: staty broni MinDamage/MaxDamage/RoF/NumProjectiles/ArmorPiercing) i bossów (v10: Defense)
        _itemCatalogPath = Path.Combine(_appDataDir, "item_catalog_v12.json");
        _enemyCatalogPath = Path.Combine(_appDataDir, "enemy_catalog_v10.json");
        _portalCatalogPath = Path.Combine(_appDataDir, "portal_catalog_v4.json");
        _markCatalogPath = Path.Combine(_appDataDir, "mark_catalog_v4.json");
        _lootOnlyCatalogPath = Path.Combine(_appDataDir, "loot_only_catalog_v1.json");
        _visualCatalogPath = Path.Combine(_appDataDir, "visual_catalog_v2.json");
        _enchantCatalogPath = Path.Combine(_appDataDir, "enchant_catalog_v1.json");
    }

    private bool _initialized;

    /// <summary>Ciężki start (katalogi z dysku, ewentualny skan gry). Wołane raz z AppStartup w tle.</summary>
    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        LoadCachedCatalogs();

        // Brak któregokolwiek katalogu (w tym enchant_catalog_v1.json) wymusza jednorazowy rescan przy pierwszym starcie
        if (_items.Count == 0 || _enemies.Count == 0 || _portalsByName.Count == 0 || _marks.Count == 0 || _lootOnlyItems.Count == 0 || _classSprites.Count == 0 || _bagSprites.Count == 0 || _enchantments.Count == 0)
        {
            TryAutoExtractFromInstalledGame();
        }
    }

    public bool TryGetEnchantment(int enchantId, out EnchantmentMetadata enchantment) =>
        _enchantments.TryGetValue(enchantId, out enchantment!);

    public List<EnchantmentMetadata> ResolveEnchantments(string? enchantmentsCsv)
    {
        var result = new List<EnchantmentMetadata>();
        if (string.IsNullOrWhiteSpace(enchantmentsCsv)) return result;

        foreach (var part in enchantmentsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out int id))
            {
                if (_enchantments.TryGetValue(id, out var meta))
                    result.Add(meta);
                else
                    result.Add(new EnchantmentMetadata(id, $"Enchant #{id}", string.Empty));
            }
        }
        return result;
    }

    private IReadOnlyCollection<ItemMetadata>? _itemsCache;
    private IReadOnlyCollection<EnemyMetadata>? _bossesCache;
    private IReadOnlyCollection<string>? _dungeonNamesCache;

    private void InvalidateCollectionCaches()
    {
        _itemsCache = null;
        _bossesCache = null;
        _dungeonNamesCache = null;
    }

    public IReadOnlyCollection<ItemMetadata> GetAllKnownItems()
    {
        var cache = _itemsCache;
        if (cache != null) return cache;

        cache = _items.Values.ToArray();
        _itemsCache = cache;
        return cache;
    }

    public IReadOnlyCollection<EnemyMetadata> GetAllKnownBosses()
    {
        var cache = _bossesCache;
        if (cache != null) return cache;

        cache = _enemies.Values.Where(e => e.IsBoss).ToArray();
        _bossesCache = cache;
        return cache;
    }

    public IReadOnlyCollection<MarkMetadata> GetAllKnownMarks() => _marks.Values;
    public IReadOnlyCollection<PortalMetadata> GetAllKnownPortals() => _portalsByName.Values;

    public IReadOnlyCollection<string> GetAllKnownDungeons()
    {
        var cache = _dungeonNamesCache;
        if (cache != null) return cache;

        cache = _portalsByName.Keys.ToArray();
        _dungeonNamesCache = cache;
        return cache;
    }

    public bool TryResolvePlayerClass(int objectType, out RotmgClass rotmgClass) =>
        _playerClasses.TryGetValue(objectType, out rotmgClass);

    public bool TryResolveEnemy(int objectType, out EnemyMetadata enemy) =>
        _enemies.TryGetValue(objectType, out enemy!);

    public bool TryResolveMark(int itemId, out MarkMetadata mark) =>
        _marks.TryGetValue(itemId, out mark!);

    public bool TryGetBagSprite(int bagObjectType, BagType fallbackBagType, out BagSpriteMetadata bagSprite)
    {
        if (bagObjectType > 0 && _bagSprites.TryGetValue(bagObjectType, out bagSprite!))
            return true;

        bagSprite = _bagSprites.Values
            .OrderBy(b => b.IsFat)
            .FirstOrDefault(b => b.BagType == fallbackBagType)!;
        return bagSprite != null;
    }

    public bool TryGetClassSprite(RotmgClass rotmgClass, out ClassSpriteMetadata classSprite) =>
        _classSprites.TryGetValue(rotmgClass, out classSprite!);

    public bool TryGetSkinSprite(int skinId, out SkinSpriteMetadata skinSprite) =>
        _skinSprites.TryGetValue(skinId, out skinSprite!);

    public PortalMetadata? ResolvePortalByObjectType(int objectType) =>
        objectType > 0 ? _portalsByType.GetValueOrDefault(objectType) : null;

    public EnemyMetadata? ResolveEnemyByName(string bossName)
    {
        if (string.IsNullOrWhiteSpace(bossName)) return null;
        return _enemies.Values
            .Where(e =>
                string.Equals(e.DisplayName, bossName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.IdName, bossName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => !string.IsNullOrWhiteSpace(e.TextureFile) && !e.TextureFile.Equals("invisible", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => e.IsBoss)
            .ThenByDescending(e => e.MaxHp)
            .FirstOrDefault();
    }

    public string? FindResourcesAssetsPath() => FindRotmgResourcesAssetsPath();

    /// <summary>Deduplicated set of all (TextureFile, TextureIndex) referenced by catalogs.</summary>
    public List<SpriteRef> GetAllRequiredSpriteRefs()
    {
        lock (_catalogLock)
        {
            var seen = new HashSet<(string File, int Index)>();
            var list = new List<SpriteRef>();

            void Add(string file, int index)
            {
                if (string.IsNullOrWhiteSpace(file)) return;
                if (seen.Add((file, index)))
                    list.Add(new SpriteRef(file, index));
            }

            foreach (var i in _items.Values) Add(i.TextureFile, i.TextureIndex);
            foreach (var i in _lootOnlyItems.Values) Add(i.TextureFile, i.TextureIndex);
            foreach (var m in _marks.Values) Add(m.TextureFile, m.TextureIndex);
            foreach (var p in _portalsByName.Values) Add(p.TextureFile, p.TextureIndex);
            foreach (var e in _enemies.Values) Add(e.TextureFile, e.TextureIndex);
            foreach (var b in _bagSprites.Values) Add(b.TextureFile, b.TextureIndex);
            foreach (var c in _classSprites.Values) Add(c.TextureFile, c.TextureIndex);
            foreach (var s in _skinSprites.Values) Add(s.TextureFile, s.TextureIndex);

            // Always include standard dark-grey Nexus Realm Portal (lofiEnvironment:0x7b) and 8/8 Gravestone (lofiChar216x16:0x16)
            Add("lofiEnvironment", 0x7b);
            Add("lofiChar216x16", 0x16);

            return list;
        }
    }

    public BagType ResolveBagType(int containerObjectType) =>
        _bagContainers.GetValueOrDefault(containerObjectType, BagType.BrownBag); // wcześniej domyślnie White
    
    // Kolor worka wynikający z <BagType> przedmiotu w XML (7 i 8 potwierdzone w capture, 9 hipoteza)
    public BagType ResolveBagTypeFromItem(int xmlBagType, BagType fallback) => xmlBagType switch
    {
        0 => BagType.BrownBag,
        1 => BagType.PinkBag,
        2 => BagType.PurpleBag,
        3 => BagType.EggBag,
        4 => BagType.CyanBag,
        5 => BagType.BlueBag,
        6 => BagType.WhiteBag,
        7 => BagType.GoldBag,
        8 => BagType.OrangeBag,
        9 => BagType.RedBag,
        _ => fallback
    };

    // Zwraca false dla przedmiotow, ktorych nie ma w katalogu (nie zgadujemy ich jakosci).
    // Szuka w kolekcji oraz w katalogu "loot-only" (potki, jajka, smieci - tylko nazwy do Loot History).
    public bool TryGetItem(int itemId, out ItemMetadata item) =>
        _items.TryGetValue(itemId, out item!) || _lootOnlyItems.TryGetValue(itemId, out item!);

    public ItemMetadata ResolveItem(int itemId)
    {
        if (TryGetItem(itemId, out var meta))
            return meta;

        return new ItemMetadata(itemId, $"Unknown Item (0x{itemId:X4})", DropType.Other, -1);
    }
    
    // Przedmioty spoza kolekcji (potki, jajka, śmieci) - tylko nazwy do Loot History, nie trafiają do GetAllKnownItems()
    private void RegisterLootOnlyItem(int objectType, string displayName, XElement obj, string texFile, int texIndex)
    {
        int.TryParse(obj.Element("SlotType")?.Value, out int slotType);
        int.TryParse(obj.Element("BagType")?.Value, out int xmlBagType);

        _lootOnlyItems[objectType] = new ItemMetadata(
            objectType,
            displayName,
            DropType.Other,
            -1,
            false,
            xmlBagType,
            slotType,
            string.Empty,
            texFile,
            texIndex);
    }

    public PortalMetadata? ResolvePortalByDungeonName(string dungeonName)
    {
        if (string.IsNullOrWhiteSpace(dungeonName)) return null;
        string normalized = dungeonName.Trim().Replace('’', '\'');
        return _portalsByName.GetValueOrDefault(normalized);
    }

    public double ResolveKnownGraveFallback(string dungeonName)
    {
        if (string.IsNullOrWhiteSpace(dungeonName)) return 0;
        string normalized = dungeonName.Trim().Replace('’', '\'').ToLowerInvariant();
        return normalized switch
        {
            "wine cellar" => 6.0,
            "oryx's chamber" => 4.5,
            "oryx's castle" => 4.5,
            "oryx's sanctuary" => 9.5,
            "forax" or "katalund" or "malogia" or "untaris" => 5.0,
            "neo forax" or "neo katalund" or "neo malogia" or "neo untaris" => 8.0,
            "stromwell's rift" or "stromwell's rift iii" => 8.5,
            "white snake invasion" or "white snake invasion iii" => 7.5,
            _ => 0
        };
    }

    public double ResolveDungeonGraveDifficulty(string dungeonName, double mapInfoDifficulty = 0)
    {
        if (!string.IsNullOrWhiteSpace(dungeonName))
        {
            string normalized = dungeonName.Trim().Replace('’', '\'');
            if (_portalsByName.TryGetValue(normalized, out var portal) && portal.GraveDifficulty > 0)
            {
                return Math.Max(portal.GraveDifficulty, mapInfoDifficulty);
            }

            // Portale Oryxa i część portali eventowych/Alien mają w XML DungeonDifficulty=0 mimo rzeczywistych graves z MapInfo
            double knownFallback = ResolveKnownGraveFallback(normalized);
            if (knownFallback > 0)
                return Math.Max(knownFallback, mapInfoDifficulty);
        }

        return mapInfoDifficulty > 0 ? mapInfoDifficulty : 3.0;
    }

    public DungeonDifficultyTier ResolveDungeonDifficulty(string dungeonName, double mapInfoDifficulty = 0)
    {
        double graves = ResolveDungeonGraveDifficulty(dungeonName, mapInfoDifficulty);
        return RarityScoreEngine.GraveCountToTier(graves);
    }

    public int TryAutoExtractFromInstalledGame(string? customResourcesAssetsPath = null)
    {
        string? assetsPath = customResourcesAssetsPath ?? FindRotmgResourcesAssetsPath();
        if (string.IsNullOrWhiteSpace(assetsPath) || !File.Exists(assetsPath))
        {
            ExtractionStatus = "RotMG installation not found";
            return 0;
        }

        try
        {
            byte[] rawBytes = File.ReadAllBytes(assetsPath);
            byte[] startPattern = "<Objects>"u8.ToArray();
            byte[] endPattern = "</Objects>"u8.ToArray();

            var xmlDocuments = new List<XDocument>();
            int searchIndex = 0;

            while (searchIndex < rawBytes.Length)
            {
                int startIdx = rawBytes.AsSpan(searchIndex).IndexOf(startPattern);
                if (startIdx < 0) break;
                startIdx += searchIndex;

                int endIdx = rawBytes.AsSpan(startIdx).IndexOf(endPattern);
                if (endIdx < 0) break;
                endIdx += startIdx + endPattern.Length;

                int length = endIdx - startIdx;
                if (length is > 20 and < 25_000_000)
                {
                    string xmlChunk = Encoding.UTF8.GetString(rawBytes, startIdx, length);
                    string sanitized = Regex.Replace(
                        xmlChunk,
                        @"&(?!(?:amp|lt|gt|apos|quot|#\d+|#x[0-9a-fA-F]+);)",
                        "&amp;");

                    try
                    {
                        var doc = XDocument.Parse(sanitized);
                        if (doc.Root != null)
                            xmlDocuments.Add(doc);
                    }
                    catch { }
                }

                searchIndex = endIdx;
            }

            // Extract <Enchantments>...</Enchantments> blocks for full enchant name/description lookup
            var extractedEnchants = ExtractEnchantmentsFromRawAssets(rawBytes);

            lock (_catalogLock)
            {
                _items.Clear();
                _enemies.Clear();
                _portalsByName.Clear();
                _portalsByType.Clear();
                _marks.Clear();
                _lootOnlyItems.Clear();
                _bagSprites.Clear();
                _classSprites.Clear();
                _skinSprites.Clear();
                _bossReasons.Clear();
                _enchantments.Clear();
                foreach (var en in extractedEnchants)
                    _enchantments[en.Id] = en;

                var forgeMap = new Dictionary<int, ForgeXmlEntry>();
                var xmlGraveMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                foreach (var doc in xmlDocuments)
                {
                    foreach (var fp in doc.Root!.Elements("ForgeProperties"))
                    {
                        string? typeHex = fp.Attribute("type")?.Value;
                        if (string.IsNullOrWhiteSpace(typeHex) || !TryParseHexOrDec(typeHex, out int itemType))
                            continue;

                        var dismantle = fp.Element("DismantleRequirements");
                        int leg = 0, rare = 0, com = 0;
                        if (dismantle != null)
                        {
                            int.TryParse(dismantle.Attribute("legendary")?.Value, out leg);
                            int.TryParse(dismantle.Attribute("rare")?.Value, out rare);
                            int.TryParse(dismantle.Attribute("common")?.Value, out com);
                        }

                        bool isRealmWhite = fp.Elements("RequireDismantleWithLabel")
                            .Any(e => string.Equals(e.Value.Trim(), "REALMWHITE", StringComparison.OrdinalIgnoreCase));

                        forgeMap[itemType] = new ForgeXmlEntry(leg, rare, com, isRealmWhite);
                    }

                    foreach (var obj in doc.Root.Elements("Object"))
                    {
                        foreach (var cd in obj.Elements("CommonDungeon"))
                        {
                            string dungName = cd.Value.Trim().Replace('’', '\'');
                            string? diffAttr = cd.Attribute("diff")?.Value;
                            if (!string.IsNullOrWhiteSpace(dungName) &&
                                !string.IsNullOrWhiteSpace(diffAttr) &&
                                double.TryParse(diffAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double cdGraves) &&
                                cdGraves > 0)
                            {
                                if (!xmlGraveMap.TryGetValue(dungName, out double prev) || cdGraves > prev)
                                    xmlGraveMap[dungName] = cdGraves;
                            }
                        }

                        if (obj.Element("Key") != null)
                        {
                            string? diffStr = obj.Element("DungeonDifficulty")?.Value;
                            if (!string.IsNullOrWhiteSpace(diffStr) &&
                                double.TryParse(diffStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double keyGraves) &&
                                keyGraves > 0)
                            {
                                var createPortalNode = obj.Elements("Activate")
                                    .FirstOrDefault(a => string.Equals(a.Value.Trim(), "CreatePortal", StringComparison.OrdinalIgnoreCase));

                                string? targetPortalId = createPortalNode?.Attribute("id")?.Value;
                                if (!string.IsNullOrWhiteSpace(targetPortalId))
                                {
                                    xmlGraveMap[targetPortalId.Trim()] = keyGraves;
                                    string cleanFromPortal = targetPortalId.Replace(" Portal", "", StringComparison.OrdinalIgnoreCase).Trim();
                                    xmlGraveMap[cleanFromPortal] = keyGraves;
                                }

                                string? keyId = obj.Attribute("id")?.Value;
                                if (!string.IsNullOrWhiteSpace(keyId))
                                {
                                    string cleanFromKey = keyId
                                        .Replace(" Solo Key", "", StringComparison.OrdinalIgnoreCase)
                                        .Replace(" Key", "", StringComparison.OrdinalIgnoreCase)
                                        .Trim();
                                    xmlGraveMap[cleanFromKey] = keyGraves;
                                }
                            }
                        }
                    }
                }

                foreach (var doc in xmlDocuments)
                {
                    foreach (var obj in doc.Root!.Elements("Object"))
                    {
                        ParseGameObjectElement(obj, forgeMap, xmlGraveMap);
                    }
                }

                if (_items.Count > 0)
                {
                    SaveCachedCatalogs();
                    int bossCount = _enemies.Values.Count(e => e.IsBoss);
                    int shinyCount = _items.Values.Count(i => i.IsShiny);
                    ExtractionStatus = $"Extracted {_items.Count} items ({shinyCount} shinies), {bossCount} bosses, {_portalsByName.Count} portals & {_marks.Count} marks from XML";
                }
            }

            return _items.Count;
        }
        catch (Exception ex)
        {
            ExtractionStatus = $"Extraction error: {ex.Message}";
            return 0;
        }
    }

        private void ParseGameObjectElement(
    XElement obj,
    Dictionary<int, ForgeXmlEntry> forgeMap,
    Dictionary<string, double> xmlGraveMap)
{
    string? typeHex = obj.Attribute("type")?.Value;
    string? idName = obj.Attribute("id")?.Value?.Trim();
    if (string.IsNullOrWhiteSpace(typeHex) || string.IsNullOrWhiteSpace(idName))
        return;

    if (!TryParseHexOrDec(typeHex, out int objectType))
        return;

    string displayName = (obj.Element("DisplayId")?.Value ?? idName).Trim();
    (string texFile, int texIndex) = ExtractTextureInfo(obj);

    string? classTag = obj.Element("Class")?.Value?.Trim();

    // 1. Klasy postaci (<Player /> lub <Class>Player</Class>)
    if ((obj.Element("Player") != null || string.Equals(classTag, "Player", StringComparison.OrdinalIgnoreCase)) &&
        Enum.TryParse<RotmgClass>(idName, true, out var parsedClass))
    {
        _playerClasses[objectType] = parsedClass;
        if (!string.IsNullOrWhiteSpace(texFile))
            _classSprites[parsedClass] = new ClassSpriteMetadata(parsedClass, objectType, texFile, texIndex);
        return;
    }

    // 1b. Skiny postaci (<Skin /> lub <Class>Skin</Class>)
    if (obj.Element("Skin") != null || string.Equals(classTag, "Skin", StringComparison.OrdinalIgnoreCase))
    {
        if (!string.IsNullOrWhiteSpace(texFile))
            _skinSprites[objectType] = new SkinSpriteMetadata(objectType, displayName, texFile, texIndex);
        return;
    }

    // 1c. Kontenery worków lootu (zwykłe + Boost/fat, 0x0500..0x06C0)
    if (_bagContainers.TryGetValue(objectType, out var knownBagType))
    {
        if (!string.IsNullOrWhiteSpace(texFile))
        {
            bool isFat = FatBagObjectTypes.Contains(objectType) || idName.EndsWith(" Boost", StringComparison.OrdinalIgnoreCase);
            _bagSprites[objectType] = new BagSpriteMetadata(objectType, knownBagType, isFat, texFile, texIndex);
        }
        return;
    }

    // 2. Portale dungeonów (<DungeonPortal />)
    if (obj.Element("DungeonPortal") != null)
    {
        string? dungName = obj.Element("DungeonName")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(dungName))
            return;

        string cleanDung = dungName.Replace(" Portal", "", StringComparison.OrdinalIgnoreCase).Trim().Replace('’', '\'');
        if (cleanDung is "Nexus" or "Vault" or "Daily Quest Room" or "Pet Yard" or "Guild Hall" or "Cloth Bazaar")
            return;

        foreach (var excluded in ExcludedPortalKeywords)
        {
            if (idName.Contains(excluded, StringComparison.OrdinalIgnoreCase) ||
                cleanDung.Contains(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        double graves = 0;
        string? portalDiffStr = obj.Element("DungeonDifficulty")?.Value ?? obj.Element("Difficulty")?.Value;
        if (!string.IsNullOrWhiteSpace(portalDiffStr))
            double.TryParse(portalDiffStr, NumberStyles.Float, CultureInfo.InvariantCulture, out graves);

        if (graves <= 0 && xmlGraveMap.TryGetValue(idName, out double gFromId))
            graves = gFromId;
        if (graves <= 0 && xmlGraveMap.TryGetValue(cleanDung, out double gFromName))
            graves = gFromName;

        if (!_portalsByName.TryGetValue(cleanDung, out var existingPortal) || graves > existingPortal.GraveDifficulty)
        {
            var portalMeta = new PortalMetadata(objectType, idName, cleanDung, graves, texFile, texIndex);
            _portalsByName[cleanDung] = portalMeta;
            _portalsByType[objectType] = portalMeta;
        }
        return;
    }

    // 3. Bossowie i Przeciwnicy (<Enemy />)
    if (obj.Element("Enemy") != null)
    {
        if (idName.Contains("Rehearsal", StringComparison.OrdinalIgnoreCase))
            return;

        int maxHp = 0;
        int.TryParse(obj.Element("MaxHitPoints")?.Value, out maxHp);
        int defense = 0;
        int.TryParse(obj.Element("Defense")?.Value, out defense);

        string labels = obj.Element("Labels")?.Value ?? obj.Attribute("labels")?.Value ?? string.Empty;
        var enemyLabels = labels
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool hasHealthBar = obj.Element("HealthBarBoss") != null;
        bool excluded = enemyLabels.Contains("BEACON_GUARDIAN")
                     || enemyLabels.Contains("LEGIONQUEST")
                     || idName.StartsWith("Retro ", StringComparison.OrdinalIgnoreCase);

        string category = string.Empty;
        if (!excluded)
        {
            if (hasHealthBar && enemyLabels.Contains("VETERAN_ENCOUNTER")) category = "VeteranEncounter";
            else if (hasHealthBar && enemyLabels.Contains("ADEPT_ENCOUNTER")) category = "AdeptEncounter";
            else if (obj.Element("Oryx") != null)
                category = "DungeonBoss";
            else if (enemyLabels.Contains("MINIBOSS"))
                category = "MiniBoss"; // kill i DPS liczą się, ale NIE kończy dungeonu (wielopoziomowe dungeony)
            else if (enemyLabels.Contains("BOSSFIGHT")
                     || (hasHealthBar && enemyLabels.Contains("BOSS")))
                category = "DungeonBoss";
        }

        bool isBoss = category.Length > 0;

        if (isBoss || maxHp >= 5000)
        {
            _enemies[objectType] = new EnemyMetadata(
                objectType,
                idName,
                displayName,
                isBoss,
                maxHp,
                texFile,
                texIndex,
                category,
                defense);
        }

        if (isBoss)
        {
            _bossReasons.Add($"{displayName} | 0x{objectType:X4} | hp={maxHp} | cat={category} | labels={labels}");
        }

        return;
    }

    // 4. Marki u Tinkerera (<Mark />) oraz Przedmioty (<Item />)
    if (obj.Element("Item") != null)
    {
        string labels = obj.Element("Labels")?.Value ?? string.Empty;
        var labelTokens = labels
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 4A. Mark u Tinkerera (<Mark /> lub etykieta MARK)
        if (obj.Element("Mark") != null || labelTokens.Contains("MARK"))
        {
            (string bossName, string dungeonName) = ParseMarkDropLocationFromXml(obj, displayName);
            _marks[objectType] = new MarkMetadata(objectType, displayName, bossName, dungeonName, texFile, texIndex);
            return;
        }

        // 4B. Ekwipunek i Blueprinty; reszta (potki, jajka, śmieci) trafia do katalogu loot-only
        if (!IsValidCollectibleEquipment(obj, idName, displayName, labelTokens, out int slotType, out int xmlBagType))
        {
            RegisterLootOnlyItem(objectType, displayName, obj, texFile, texIndex);
            return;
        }

        bool isShiny = labelTokens.Contains("SHINY") ||
                       (texFile.Contains("Shiny", StringComparison.OrdinalIgnoreCase) && idName.EndsWith(" Shiny", StringComparison.OrdinalIgnoreCase));

        bool isReskin = !isShiny && (
            labelTokens.Contains("RESKIN") ||
            idName.StartsWith("Retro ", StringComparison.OrdinalIgnoreCase) ||
            idName.Contains("- Midas", StringComparison.OrdinalIgnoreCase));

        string setName = obj.Attribute("setName")?.Value?.Trim() ?? string.Empty;

        string finalItemName = displayName;
        if (isShiny)
        {
            string baseClean = displayName.Replace(" Shiny", "", StringComparison.OrdinalIgnoreCase).Trim();
            finalItemName = baseClean.StartsWith("Shiny ", StringComparison.OrdinalIgnoreCase)
                ? baseClean
                : $"Shiny {baseClean}";
        }
        else if (isReskin && !Regex.IsMatch(idName, @"^(?:H|S\d+)?[A-Za-z]+ST\d$", RegexOptions.IgnoreCase))
        {
            // Keep human-readable displayName when idName is an internal code like HDruidST0 / S15WizardST0
            finalItemName = idName;
        }

        bool isLegacy = labelTokens.Contains("LEGACY") ||
                        finalItemName.StartsWith("Legacy ", StringComparison.OrdinalIgnoreCase) ||
                        finalItemName.EndsWith(" Legacy", StringComparison.OrdinalIgnoreCase) ||
                        setName.StartsWith("Legacy ", StringComparison.OrdinalIgnoreCase);

        int tier = -1;
        string? tierStr = obj.Element("Tier")?.Value;
        if (!string.IsNullOrWhiteSpace(tierStr) && int.TryParse(tierStr, out int parsedTier))
            tier = parsedTier;

        int feedPower = int.TryParse(obj.Element("feedPower")?.Value, out int fp) ? fp : 0;
        int fameBonus = int.TryParse(obj.Element("XPBonus")?.Value, out int xp)
            ? xp
            : (int.TryParse(obj.Element("FameBonus")?.Value, out int fb) ? fb : 0);

        forgeMap.TryGetValue(objectType, out var forgeEntry);
        string forgeTier = ResolveItemForgeTier(forgeEntry, labelTokens);
        DropType quality = DetermineDropQuality(obj, xmlBagType, tier, isShiny, forgeEntry, forgeTier, labelTokens, finalItemName);

        // Parse weapon projectile & rate-of-fire metadata for live own-DPS estimation and Theoretical DPS Calculator
        int minDmg = 0;
        int maxDmg = 0;
        int numProj = int.TryParse(obj.Element("NumProjectiles")?.Value, out int np) && np > 0 ? np : 1;
        double rof = double.TryParse(obj.Element("RateOfFire")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double rf) && rf > 0 ? rf : 1.0;
        bool armorPiercing = false;

        var proj = obj.Element("Projectile");
        if (proj != null)
        {
            if (int.TryParse(proj.Element("MinDamage")?.Value, out int mn)) minDmg = mn;
            if (int.TryParse(proj.Element("MaxDamage")?.Value, out int mx)) maxDmg = mx;
            if (maxDmg == 0 && int.TryParse(proj.Element("Damage")?.Value, out int dmg))
            {
                minDmg = dmg;
                maxDmg = dmg;
            }
            armorPiercing = proj.Element("ArmorPiercing") != null;
        }

        // Exalt subattack weapons (e.g. Flails, Spellblades, Longbows) sometimes put NumProjectiles / RateOfFire on Subattack
        var subAttacks = obj.Elements("Subattack").ToList();
        if (subAttacks.Count > 0 && proj != null)
        {
            int subProjSum = 0;
            double subRofWeight = 0;
            foreach (var sa in subAttacks)
            {
                int sp = int.TryParse(sa.Attribute("numProjectiles")?.Value ?? sa.Element("NumProjectiles")?.Value, out int snp) && snp > 0 ? snp : 1;
                double sr = double.TryParse(sa.Attribute("rateOfFire")?.Value ?? sa.Element("RateOfFire")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double srf) && srf > 0 ? srf : rof;
                subProjSum += sp;
                subRofWeight += sp * sr;
            }
            if (subProjSum > 0)
            {
                numProj = subProjSum;
                rof = subRofWeight / subProjSum;
            }
        }

        _items[objectType] = new ItemMetadata(
            objectType,
            finalItemName,
            quality,
            tier,
            isShiny,
            xmlBagType,
            slotType,
            forgeTier,
            texFile,
            texIndex,
            feedPower,
            fameBonus,
            isReskin,
            isLegacy,
            setName,
            minDmg,
            maxDmg,
            numProj,
            Math.Round(rof, 3),
            armorPiercing);
    }
}

    private static (string BossName, string DungeonName) ParseMarkDropLocationFromXml(XElement markObj, string markName)
    {
        var dropLocationNode = markObj.Element("ExtraTooltipData")?
            .Elements("EffectInfo")
            .FirstOrDefault(e => string.Equals(e.Attribute("name")?.Value, "Drop location", StringComparison.OrdinalIgnoreCase));

        string? desc = dropLocationNode?.Attribute("description")?.Value;
        if (!string.IsNullOrWhiteSpace(desc))
        {
            var match = Regex.Match(desc, @"defeating\s+(?<boss>.+?)\s+in\s+(?:the\s+)?(?<dungeon>.+?)\.?$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                string boss = match.Groups["boss"].Value.Trim();
                string dungeon = match.Groups["dungeon"].Value.Trim().Replace('’', '\'');
                return (boss, dungeon);
            }
        }

        string fallbackBoss = markName.Replace("Mark of ", "", StringComparison.OrdinalIgnoreCase).Trim();
        return (fallbackBoss, "Unknown Dungeon");
    }

    private static string ResolveItemForgeTier(ForgeXmlEntry? forge, HashSet<string> labelTokens)
    {
        if (forge != null)
        {
            if (forge.LegendaryDismantle >= 15) return "S";
            if (forge.RareDismantle >= 30) return "A";
            if (forge.RareDismantle >= 15) return "B";
            if (forge.RareDismantle >= 5) return "C";
            if (forge.CommonDismantle >= 15) return "D";
        }

        if (labelTokens.Contains("POWERTIER_SS") || labelTokens.Contains("POWERTIER_S")) return "S";
        if (labelTokens.Contains("POWERTIER_A")) return "A";
        if (labelTokens.Contains("POWERTIER_B")) return "B";
        if (labelTokens.Contains("POWERTIER_C")) return "C";
        if (labelTokens.Contains("POWERTIER_D")) return "D";

        return string.Empty;
    }

    private static readonly HashSet<int> RingSlotTypes = [9];
    private static readonly HashSet<int> AbilitySlotTypes = [4, 5, 11, 12, 13, 15, 16, 18, 19, 20, 21, 22, 23, 25];

    private static DropType DetermineDropQuality(
        XElement obj,
        int xmlBagType,
        int tier,
        bool isShiny,
        ForgeXmlEntry? forge,
        string forgeTier,
        HashSet<string> labelTokens,
        string name)
    {
        if (isShiny) return DropType.Shiny;

        if (xmlBagType == 7 ||
            name.Contains("Schematic", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Blueprint", StringComparison.OrdinalIgnoreCase))
            return DropType.BPs;

        if (xmlBagType == 8 || labelTokens.Contains("TAB_ST") || labelTokens.Contains("ST") || obj.Attribute("setName") != null)
            return DropType.ST;

        if (xmlBagType == 6)
        {
            // Usunięto sztuczne wymuszenie REALMWHITE -> Event White (pozostaje do decyzji sniffera na podstawie mapy)
            if (forgeTier == "S")
                return DropType.LegendaryWhite;

            return DropType.RegularWhite;
        }

        // Tops: tylko bronie/armory T14 oraz ringi i abilities T7
        int slotType = int.TryParse(obj.Element("SlotType")?.Value, out int st) ? st : 0;
        bool isWeaponOrArmor = slotType is 1 or 2 or 3 or 6 or 7 or 8 or 14 or 17 or 24;

        if (isWeaponOrArmor)
        {
            if (tier >= 14)
                return DropType.Tops;
        }
        else if (tier == 7)
        {
            return DropType.Tops;
        }

        // Pozostały gear z tierem (w tym T0 starter gear) nie jest UT; itemy bez tieru (tier < 0) to UT
        if (tier >= 0)
            return DropType.Other;

        return DropType.UT;
    }

    private static (string File, int Index) ExtractTextureInfo(XElement obj)
    {
        var texNode = obj.Element("Texture") ?? obj.Element("AnimatedTexture");
        if (texNode == null) return (string.Empty, 0);

        string file = texNode.Element("File")?.Value ?? string.Empty;
        string? indexHex = texNode.Element("Index")?.Value;
        int index = 0;
        if (!string.IsNullOrWhiteSpace(indexHex))
            TryParseHexOrDec(indexHex, out index);

        return (file, index);
    }

    private static bool IsValidCollectibleEquipment(
        XElement obj,
        string idName,
        string displayName,
        HashSet<string> labelTokens,
        out int slotType,
        out int xmlBagType)
    {
        slotType = 0;
        xmlBagType = 0;

        // Odrzucamy przedmioty testowe / dev DECA (Testiken*, Testing *, *1Rarity..4Rarity, Trick *)
        // oraz warianty specjalne z myślnikiem (- Chaos, - Midas, - Jade, - Overcharged).
        // UWAGA: etykieta BASETYPE oznacza klasyczne bronie (Sword/Dagger/Bow/Wand/Staff/Katana, w tym Sword of Majesty) — NIE wolno jej odrzucać!
        if (idName.StartsWith("Testiken", StringComparison.OrdinalIgnoreCase) ||
            idName.StartsWith("Testing ", StringComparison.OrdinalIgnoreCase) ||
            displayName.StartsWith("Testing ", StringComparison.OrdinalIgnoreCase) ||
            idName.StartsWith("Trick ", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(idName, @"\d+Rarity$", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(displayName, @"\s-\s*(?:Chaos|Midas|Jade|Overcharged)\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(idName, @"\s-\s*(?:Chaos|Midas|Jade|Overcharged)\b", RegexOptions.IgnoreCase))
        {
            return false;
        }

        // Odrzucamy paczki schematiców w stosach (np. "Schematic x5")
        if (Regex.IsMatch(displayName, @"Schematic\s*x\d+", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(idName, @"Schematic\s*x\d+", RegexOptions.IgnoreCase))
        {
            return false;
        }

        bool isBlueprintOrSchematic = displayName.Contains("Blueprint", StringComparison.OrdinalIgnoreCase) ||
                                      displayName.Contains("Schematic", StringComparison.OrdinalIgnoreCase);

        if (!int.TryParse(obj.Element("SlotType")?.Value, out slotType))
            return false;

        // Każdy prawdziwy przedmiot w grze musi mieć <BagType> > 0 oraz niepusty <Description>
        if (!int.TryParse(obj.Element("BagType")?.Value, out xmlBagType) || xmlBagType <= 0)
            return false;

        if (string.IsNullOrWhiteSpace(obj.Element("Description")?.Value))
            return false;

        // Blueprinty ignorują blokadę na Consumable, ale pozostałe przedmioty jej podlegają
        if (obj.Element("Quantity") != null ||
            (!isBlueprintOrSchematic && obj.Element("Consumable") != null) ||
            obj.Element("Key") != null ||
            obj.Element("Mark") != null ||
            obj.Element("PetFood") != null ||
            obj.Element("Treasure") != null)
        {
            return false;
        }

        if (Regex.IsMatch(displayName, @"^x\d+\s", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(idName, @"^x\d+\s", RegexOptions.IgnoreCase))
        {
            return false;
        }

        foreach (var keyword in ExcludedItemKeywords)
        {
            if (idName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Blueprinty pomijają etykietę CONSUMABLE
        if (labelTokens.Contains("PET") || 
            (!isBlueprintOrSchematic && labelTokens.Contains("CONSUMABLE")) ||
            labelTokens.Contains("TOKEN") || 
            labelTokens.Contains("MARK") || 
            labelTokens.Contains("KEY"))
        {
            return false;
        }

        if (!isBlueprintOrSchematic && !ValidEquipmentSlotTypes.Contains(slotType))
            return false;

        // Odrzucamy T0 starter gear oraz nieosiągalne w grze itemy T8+ (abilities/rings) i T15+ (weapons/armors)
        if (int.TryParse(obj.Element("Tier")?.Value, out int parsedTier))
        {
            if (parsedTier == 0)
                return false;

            bool isWeaponOrArmor = slotType is 1 or 2 or 3 or 6 or 7 or 8 or 14 or 17 or 24;
            if (!isWeaponOrArmor && parsedTier >= 8)
                return false;
            if (isWeaponOrArmor && parsedTier >= 15)
                return false;
        }

        return true;
    }

        private static string? FindRotmgResourcesAssetsPath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidateRealmRoots = new List<string>();

        // 1. Katalog uruchomionej gry (Windows: "RotMG Exalt.exe") - najpewniejsze źródło
        try
        {
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName("RotMG Exalt"))
            {
                try
                {
                    string? dir = Path.GetDirectoryName(proc.MainModule?.FileName);
                    if (!string.IsNullOrWhiteSpace(dir))
                        candidateRealmRoots.Add(dir);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        // 2. Standardowe lokalizacje
        candidateRealmRoots.AddRange(
        [
            Path.Combine(localAppData, "RealmOfTheMadGod"),
            Path.Combine(home, ".local", "share", "RealmOfTheMadGod"),
            Path.Combine(home, "Documents", "RealmOfTheMadGod"),
            Path.Combine(docs, "RealmOfTheMadGod"),
            Path.Combine(home, "OneDrive", "Documents", "RealmOfTheMadGod"),
            Path.Combine(home, "OneDrive", "Dokumenty", "RealmOfTheMadGod"),
            Path.Combine(home, ".steam", "steam", "steamapps", "compatdata", "200210", "pfx", "drive_c", "users", "steamuser", "Documents", "RealmOfTheMadGod"),
            Path.Combine(home, ".local", "share", "Steam", "steamapps", "compatdata", "200210", "pfx", "drive_c", "users", "steamuser", "Documents", "RealmOfTheMadGod")
        ]);

        foreach (var root in candidateRealmRoots.Distinct())
        {
            if (!Directory.Exists(root)) continue;

            string prodDir = Path.Combine(root, "Production");
            string searchDir = Directory.Exists(prodDir) ? prodDir : root;

            try
            {
                var found = Directory.EnumerateFiles(searchDir, "resources.assets", SearchOption.AllDirectories)
                    .FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
            catch { }
        }

        return null;
    }

    private static bool TryParseHexOrDec(string raw, out int result)
    {
        raw = raw.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private void LoadCachedCatalogs()
{
    try
    {
        if (File.Exists(_itemCatalogPath))
        {
            var loadedItems = JsonSerializer.Deserialize<List<ItemMetadata>>(File.ReadAllText(_itemCatalogPath));
            if (loadedItems != null)
                foreach (var item in loadedItems) _items[item.ItemId] = item;
        }

        if (File.Exists(_lootOnlyCatalogPath))
        {
            var loadedLootOnly = JsonSerializer.Deserialize<List<ItemMetadata>>(File.ReadAllText(_lootOnlyCatalogPath));
            if (loadedLootOnly != null)
                foreach (var item in loadedLootOnly) _lootOnlyItems[item.ItemId] = item;
        }

        if (File.Exists(_enemyCatalogPath))
        {
            var loadedEnemies = JsonSerializer.Deserialize<List<EnemyMetadata>>(File.ReadAllText(_enemyCatalogPath));
            if (loadedEnemies != null)
                foreach (var enemy in loadedEnemies) _enemies[enemy.ObjectType] = enemy;
        }

        if (File.Exists(_portalCatalogPath))
        {
            var loadedPortals = JsonSerializer.Deserialize<List<PortalMetadata>>(File.ReadAllText(_portalCatalogPath));
            if (loadedPortals != null)
            {
                foreach (var portal in loadedPortals)
                {
                    _portalsByName[portal.DungeonName] = portal;
                    if (portal.ObjectType > 0) _portalsByType[portal.ObjectType] = portal;
                }
            }
        }

        if (File.Exists(_markCatalogPath))
        {
            var loadedMarks = JsonSerializer.Deserialize<List<MarkMetadata>>(File.ReadAllText(_markCatalogPath));
            if (loadedMarks != null)
                foreach (var mark in loadedMarks) _marks[mark.ItemId] = mark;
        }

        if (File.Exists(_visualCatalogPath))
        {
            var visual = JsonSerializer.Deserialize<VisualCatalogCache>(File.ReadAllText(_visualCatalogPath));
            if (visual != null)
            {
                foreach (var b in visual.Bags) _bagSprites[b.ObjectType] = b;
                foreach (var c in visual.Classes)
                {
                    _classSprites[c.Class] = c;
                    if (c.ObjectType > 0) _playerClasses[c.ObjectType] = c.Class;
                }
                foreach (var s in visual.Skins) _skinSprites[s.SkinId] = s;
            }
        }

        if (File.Exists(_enchantCatalogPath))
        {
            var loadedEnch = JsonSerializer.Deserialize<List<EnchantmentMetadata>>(File.ReadAllText(_enchantCatalogPath));
            if (loadedEnch != null)
                foreach (var e in loadedEnch) _enchantments[e.Id] = e;
        }

        if (_items.Count > 0)
        {
            int bossCount = _enemies.Values.Count(e => e.IsBoss);
            int shinyCount = _items.Values.Count(i => i.IsShiny);
            ExtractionStatus = $"Loaded {_items.Count} items ({shinyCount} shinies), {bossCount} bosses, {_portalsByName.Count} portals & {_marks.Count} marks";
        }
    }
    catch { }
}

    private void SaveCachedCatalogs()
    {
        InvalidateCollectionCaches();

        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(_itemCatalogPath, JsonSerializer.Serialize(_items.Values.ToList(), options));
            File.WriteAllText(_lootOnlyCatalogPath, JsonSerializer.Serialize(_lootOnlyItems.Values.ToList(), options));
            File.WriteAllText(_enemyCatalogPath, JsonSerializer.Serialize(_enemies.Values.ToList(), options));
            File.WriteAllText(_portalCatalogPath, JsonSerializer.Serialize(_portalsByName.Values.ToList(), options));
            File.WriteAllText(_markCatalogPath, JsonSerializer.Serialize(_marks.Values.ToList(), options));
            File.WriteAllText(_visualCatalogPath, JsonSerializer.Serialize(new VisualCatalogCache
            {
                Bags = _bagSprites.Values.ToList(),
                Classes = _classSprites.Values.ToList(),
                Skins = _skinSprites.Values.ToList()
            }, options));
            File.WriteAllText(_enchantCatalogPath, JsonSerializer.Serialize(_enchantments.Values.OrderBy(e => e.Id).ToList(), options));
            File.WriteAllLines(Path.Combine(_appDataDir, "boss_reasons.txt"), _bossReasons.OrderBy(x => x));
        }
        catch { }
    }

    private static List<EnchantmentMetadata> ExtractEnchantmentsFromRawAssets(byte[] rawBytes)
    {
        var result = new Dictionary<int, EnchantmentMetadata>();
        byte[] startPat = "<Enchantments>"u8.ToArray();
        byte[] endPat = "</Enchantments>"u8.ToArray();
        int searchIdx = 0;

        while (searchIdx < rawBytes.Length)
        {
            int s = rawBytes.AsSpan(searchIdx).IndexOf(startPat);
            if (s < 0) break;
            s += searchIdx;

            int e = rawBytes.AsSpan(s).IndexOf(endPat);
            if (e < 0) break;
            e += s + endPat.Length;

            int len = e - s;
            if (len is > 20 and < 10_000_000)
            {
                string chunk = Encoding.UTF8.GetString(rawBytes, s, len);
                string sanitized = Regex.Replace(chunk, @"&(?!(?:amp|lt|gt|apos|quot|#\d+|#x[0-9a-fA-F]+);)", "&amp;");
                try
                {
                    var doc = XDocument.Parse(sanitized);
                    if (doc.Root != null)
                    {
                        foreach (var el in doc.Root.Elements("Enchantment"))
                        {
                            string? typeHex = el.Attribute("type")?.Value;
                            if (string.IsNullOrWhiteSpace(typeHex) || !TryParseHexOrDec(typeHex, out int id))
                                continue;

                            string name = el.Element("DisplayId")?.Value?.Trim()
                                          ?? el.Attribute("id")?.Value?.Trim()
                                          ?? $"Enchant #{id}";
                            string desc = el.Element("Description")?.Value?.Trim() ?? string.Empty;
                            result[id] = new EnchantmentMetadata(id, name, desc);
                        }
                    }
                }
                catch { }
            }

            searchIdx = e;
        }

        return result.Values.ToList();
    }

    private sealed class VisualCatalogCache
    {
        public List<BagSpriteMetadata> Bags { get; set; } = new();
        public List<ClassSpriteMetadata> Classes { get; set; } = new();
        public List<SkinSpriteMetadata> Skins { get; set; } = new();
    }
}