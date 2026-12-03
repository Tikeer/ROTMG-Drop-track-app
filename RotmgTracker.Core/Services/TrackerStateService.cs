using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using RotmgTrackerV1.Core.Data;
using RotmgTrackerV1.Core.Enums;
using RotmgTrackerV1.Core.Models;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;

namespace RotmgTrackerV1.Core.Services;

    public enum LiveFeedEventKind
{
    EnteredDungeon,
    EnteredRealm,
    EnteredNexus,
    BossDefeated,
    DungeonCompleted,
    CharacterDied,
    OryxEvent,
    VaultScanned
}

public sealed record LiveFeedEvent(
    Guid Id,
    DateTime Timestamp,
    LiveFeedEventKind Kind,
    string Title,
    string Subtitle,
    string DungeonName = "",
    int PortalObjectType = 0,
    string BossName = "",
    int BossObjectType = 0,
    double Graves = 0,
    Guid? CombatSessionId = null);

public class TrackerSaveData
{
    public List<CharacterSession> ActiveCharacters { get; set; } = new();
    public Guid ActiveCharacterId { get; set; }
    public CharacterSession? CurrentCharacter { get; set; }
    public List<CharacterSession> Graveyard { get; set; } = new();
    public List<DungeonMarkQuest> ActiveQuests { get; set; } = new();
    public List<OpeningSession> Openings { get; set; } = new();
    public List<LootDropRecord> LootHistory { get; set; } = new();
    public List<DungeonRunRecord> DungeonRuns { get; set; } = new();
    public List<CombatSessionRecord> CombatHistory { get; set; } = new();
    public List<WishlistTarget> Wishlist { get; set; } = new();
}

public partial class TrackerStateService
{
    private readonly string _dbFilePath;
    private readonly string _vaultFilePath;
    private readonly object _stateLock = new();
    private VaultSnapshot _vaultSnapshot = new();
    private bool _legacyCountersRestored;
    private int _saveRequested;
    private int _saveWorkerActive;
    private DateTime _lastDpsNotifyUtc = DateTime.MinValue;

    public TrackerSaveData Data { get; private set; } = new();

    public string LinkedAccountName { get; private set; } = string.Empty;
    public int AccountStars { get; private set; }
    public int AccountGold { get; private set; }
    public const string DefaultSeasonTag = "S32";
    public const string DefaultDreamSetFolder = "Default";
    public List<string> DreamSetFolders { get; private set; } = [DefaultDreamSetFolder];
    public string ActiveDreamSetFolder { get; private set; } = DefaultDreamSetFolder;
    private bool _seasonTagsMigrated;

    public string CurrentSeasonTag { get; private set; } = DefaultSeasonTag;
    public string CurrentServerName { get; private set; } = "EUWest";

    public string? PendingAccountName { get; private set; }
    public RotmgClass PendingAccountClass { get; private set; } = RotmgClass.Wizard;
    public bool PendingAccountSeasonal { get; private set; } = true;

    public string CurrentDungeonName { get; private set; } = "Nexus";
    public double CurrentDungeonGraves { get; private set; } = 0.0;
    public int CurrentDungeonPortalType { get; private set; } = 0;
    public int ActivePlayerAtt { get; private set; } = 50;
    public int ActivePlayerDex { get; private set; } = 50;
    public bool HasLiveCombatStats { get; private set; }
    public bool IsInRealm { get; private set; }
    public string CurrentRealmName { get; private set; } = string.Empty;
    public int RealmScoreCurrent { get; private set; }
    public int RealmScoreMax { get; private set; }
    public double? RealmScorePercent => IsInRealm && RealmScoreMax > 0
        ? Math.Clamp((double)RealmScoreCurrent / RealmScoreMax * 100.0, 0.0, 100.0)
        : null;

    public DateTime SessionStartedAt { get; private set; } = DateTime.Now;
    private readonly List<LiveFeedEvent> _sessionEvents = new();
    private const int MaxSessionEvents = 250;
    private DateTime _lastRealmScoreNotifyUtc = DateTime.MinValue;

    public Guid? LastCompletedCombatSessionId { get; private set; }
    
    public ConcurrentDictionary<int, PlayerDpsEntry> CurrentDungeonPlayers { get; } = new();

    public event Action? OnStateChanged;
    public event Action<string>? OnDropAlert; // "dream" | "white"

    [JsonIgnore]
    public CharacterSession ActiveCharacter
    {
        get
        {
            using var guard = LockState();

            var found = Data.ActiveCharacters.FirstOrDefault(c => c.Id == Data.ActiveCharacterId);
            if (found != null) return found;

            if (Data.ActiveCharacters.Count == 0)
            {
                var defaultChar = CreateFreshCharacter("PPE Wizard", RotmgClass.Wizard, true);
                Data.ActiveCharacters.Add(defaultChar);
            }

            Data.ActiveCharacterId = Data.ActiveCharacters[0].Id;
            return Data.ActiveCharacters[0];
        }
    }

    public TrackerStateService()
    {
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RotmgTracker");

        Directory.CreateDirectory(appDataDir);
        _dbFilePath = Path.Combine(appDataDir, "rotmg_tracker.db");
        _vaultFilePath = Path.Combine(appDataDir, "vault_snapshot.json");
        LoadVaultSnapshot();
    }

    private bool _initialized;

    /// <summary>Migracje, kopia dzienna i wczytanie bazy. Wołane raz z AppStartup w tle.</summary>
    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        InitializeDatabaseAndLoad();
    }

        private void InitializeDatabaseAndLoad()
    {
        DatabaseMigrator.Initialize(_dbFilePath);

        // Dzienna kopia zapasowa bazy (stan z początku dnia, przed jakimikolwiek zmianami)
        DatabaseBackup.Run(_dbFilePath);

        using var db = new TrackerDbContext(_dbFilePath);

        if (!db.Characters.Any() && !db.Openings.Any())
        {
            TryMigrateLegacyJson();
            EnsureDropsInitialized();
            MigrateSeasonTagsOnce();
            SaveToSqlite();
            return;
        }

        var allChars = db.Characters.ToList();
        Data.ActiveCharacters = allChars.Where(c => c.IsAlive && c.DiedAt == null).ToList();
        Data.Graveyard = allChars.Where(c => !c.IsAlive || c.DiedAt != null).OrderByDescending(c => c.DiedAt).ToList();
        Data.ActiveQuests = db.Quests.ToList();
        Data.Openings = db.Openings.OrderByDescending(o => o.CreatedAt).ToList();
        Data.LootHistory = db.LootHistory.OrderByDescending(l => l.DroppedAt).ToList();
        Data.DungeonRuns = db.DungeonRuns.OrderByDescending(r => r.CompletedAt).ToList();
        Data.CombatHistory = db.CombatSessions.OrderByDescending(c => c.EndedAt).ToList();
        Data.Wishlist = db.WishlistTargets.OrderByDescending(w => w.CreatedAt).ToList();

        var activeSetting = db.Settings.FirstOrDefault(s => s.Key == "ActiveCharacterId");
        if (activeSetting != null && Guid.TryParse(activeSetting.Value, out Guid parsedId))
            Data.ActiveCharacterId = parsedId;

        var accountSetting = db.Settings.FirstOrDefault(s => s.Key == "LinkedAccountName");
        if (accountSetting != null)
            LinkedAccountName = accountSetting.Value;

        var starsSetting = db.Settings.FirstOrDefault(s => s.Key == "AccountStars");
        if (starsSetting != null && int.TryParse(starsSetting.Value, out int parsedStars))
            AccountStars = Math.Max(0, parsedStars);

        var goldSetting = db.Settings.FirstOrDefault(s => s.Key == "AccountGold");
        if (goldSetting != null && int.TryParse(goldSetting.Value, out int parsedGold))
            AccountGold = Math.Max(0, parsedGold);

        var equipMetaSetting = db.Settings.FirstOrDefault(s => s.Key == "CharacterEquipMeta");
        if (equipMetaSetting != null && !string.IsNullOrWhiteSpace(equipMetaSetting.Value))
        {
            try
            {
                var metaMap = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, CharacterEquipMetaDto>>(equipMetaSetting.Value);
                if (metaMap != null)
                {
                    foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
                    {
                        if (metaMap.TryGetValue(ch.Id.ToString(), out var m))
                        {
                            if (m.Rarities is { Length: 4 }) ch.EquipmentRarities = m.Rarities;
                            if (m.Enchants is { Length: 4 }) ch.EquipmentEnchants = m.Enchants;
                        }
                    }
                }
            }
            catch { }
        }

        var dreamMetaSetting = db.Settings.FirstOrDefault(s => s.Key == "DreamSetMeta");
        if (dreamMetaSetting != null && !string.IsNullOrWhiteSpace(dreamMetaSetting.Value))
        {
            try
            {
                var dm = System.Text.Json.JsonSerializer.Deserialize<DreamSetMetaDto>(dreamMetaSetting.Value);
                if (dm != null)
                {
                    var folders = new List<string> { DefaultDreamSetFolder };
                    if (dm.Folders != null)
                    {
                        foreach (var f in dm.Folders)
                        {
                            string clean = (f ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(clean) && !folders.Contains(clean, StringComparer.OrdinalIgnoreCase))
                                folders.Add(clean);
                        }
                    }
                    DreamSetFolders = folders;

                    if (dm.ItemFolders != null)
                    {
                        foreach (var w in Data.Wishlist)
                        {
                            if (dm.ItemFolders.TryGetValue(w.Id.ToString(), out var f) && !string.IsNullOrWhiteSpace(f))
                            {
                                string clean = f.Trim();
                                w.FolderName = clean;
                                if (!DreamSetFolders.Contains(clean, StringComparer.OrdinalIgnoreCase))
                                    DreamSetFolders.Add(clean);
                            }
                            else
                            {
                                w.FolderName = DefaultDreamSetFolder;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(dm.ActiveFolder) &&
                        (dm.ActiveFolder == "__ALL__" || DreamSetFolders.Contains(dm.ActiveFolder, StringComparer.OrdinalIgnoreCase)))
                    {
                        ActiveDreamSetFolder = dm.ActiveFolder;
                    }
                }
            }
            catch { }
        }

        var seasonSetting = db.Settings.FirstOrDefault(s => s.Key == "CurrentSeasonTag");
        if (seasonSetting != null && IsValidSeasonTag(seasonSetting.Value))
            CurrentSeasonTag = seasonSetting.Value;

        _seasonTagsMigrated = db.Settings.Any(s => s.Key == "SeasonTagsMigrated" && s.Value == "1");
        _legacyCountersRestored = db.Settings.Any(s => s.Key == "LegacyCountersRestored" && s.Value == "1");

        EnsureDropsInitialized();
        RestoreLegacyCountersOnce();

        // Jednorazowo: stare rekordy (tagi S1-S4 z dawnego dropdownu) -> S31
        bool needsSave = MigrateSeasonTagsOnce();

        // Naprawa starych rekordów Shiny z Realmu zapisanych sprzed 2026-11-20 z BagType=Shiny zamiast EventWhite
        if (RepairLegacyRealmShinyRecords())
            needsSave = true;

        // Naprawa PhysicalBag na podstawie rzeczywistego BagObjectType (m.in. 0x0510 = fat WhiteBag zapisany dawniej jako RedBag)
        if (RepairMisclassifiedPhysicalBags())
            needsSave = true;

        if (needsSave)
            SaveAsync();

        // Drops = LegacyDrops + loot z historii (naprawia wcześniej wyzerowane liczniki)
        foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
            RecalculateCharacterDrops(ch);

        // Punkty rzadkości liczone wzorem z RarityScoreEngine + item_value.json (zmiana wzoru działa wstecz)
        RecalculateAllRarityScores();
    }

    private bool RepairLegacyRealmShinyRecords()
    {
        bool changed = false;
        foreach (var l in Data.LootHistory)
        {
            if (l.BagType == DropType.Shiny &&
                l.PhysicalBag == BagType.WhiteBag &&
                l.DungeonName.Contains("Realm of the Mad God", StringComparison.OrdinalIgnoreCase))
            {
                l.BagType = DropType.EventWhite;
                l.IsShiny = true;
                changed = true;
            }
        }
        return changed;
    }

    private bool RepairMisclassifiedPhysicalBags()
    {
        bool changed = false;
        foreach (var l in Data.LootHistory)
        {
            BagType? expected = l.BagObjectType switch
            {
                0x0507 or 0x06BA => BagType.PurpleBag,
                0x0508 or 0x06BB => BagType.EggBag,
                0x0509 or 0x06BD => BagType.CyanBag,
                0x050B or 0x06BE => BagType.BlueBag,
                0x050C or 0x0510 => BagType.WhiteBag,
                0x050E or 0x06BC => BagType.GoldBag,
                0x050F or 0x06BF => BagType.OrangeBag,
                0x06AC or 0x06C0 => BagType.RedBag,
                _ => null
            };

            if (expected.HasValue && l.PhysicalBag != expected.Value)
            {
                l.PhysicalBag = expected.Value;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Naprawia w historii dropy z Gold Baga (XmlBag == 7: Schematic x1, skiny, engravingi, tarot itp.),
    /// które wcześniej zapisały się jako DropType.Other zamiast DropType.BPs ("Gold Bag").
    /// Nie dotyka potionów ani marków dzielących ten sam worek (mają XmlBag != 7).
    /// </summary>
    public void RepairGoldBagDrops(GameDataService gameData)
    {
        using var guard = LockState();
        bool changed = false;

        foreach (var l in Data.LootHistory)
        {
            if (l.BagType != DropType.Other || l.ItemId <= 0)
                continue;

            if (gameData.TryGetItem(l.ItemId, out var meta) && meta.BagTypeId == 7)
            {
                l.BagType = DropType.BPs;
                changed = true;
            }
        }

        if (changed)
        {
            foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
                RecalculateCharacterDrops(ch);
            RecalculateAllRarityScores();
            SaveAsync();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Naprawia stare cele Dream Set, które miały przypisane "Oryx's Castle" zanim rozdzielono Oryx's Castle / Oryx's Chamber / Wine Cellar
    /// (np. Mercy's Bane -> Wine Cellar), żeby licznik "Runs since added" od razu pokazywał właściwe runy.
    /// </summary>
    public void RepairWishlistDungeonSources(ItemSourceService itemSources)
    {
        using var guard = LockState();
        bool changed = false;

        foreach (var w in Data.Wishlist)
        {
            if (!string.Equals(w.TargetDungeonName, "Oryx's Castle", StringComparison.OrdinalIgnoreCase))
                continue;

            string? resolved = itemSources.GetPrimaryDungeonForItem(w.ItemName);
            if (!string.IsNullOrWhiteSpace(resolved) &&
                !string.Equals(resolved, "Oryx's Castle", StringComparison.OrdinalIgnoreCase))
            {
                w.TargetDungeonName = resolved;
                changed = true;
            }
        }

        if (changed)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    private void RecalculateAllRarityScores()
    {
        foreach (var l in Data.LootHistory)
        {
            l.RarityScore = RarityScoreEngine.CalculateIntrinsicScore(
                l.BagType, l.Rarity, l.IsShiny, l.GraveDifficulty, l.DungeonDifficulty, l.ItemName);
        }
    }
    
    // Tag sezonu: "S" + liczba, np. "S31" (bez części sezonu - D2)
    public static bool IsValidSeasonTag(string? tag)
    {
        return !string.IsNullOrEmpty(tag)
               && tag.Length is >= 2 and <= 4
               && tag[0] == 'S'
               && tag.Skip(1).All(char.IsDigit);
    }

    // Normalizuje tag sezonu (np. przy imporcie pliku sprzed migracji S1-S4 -> S31)
    public static string NormalizeSeasonTag(string? tag)
    {
        string trimmed = (tag ?? string.Empty).Trim().ToUpperInvariant();
        if (IsValidSeasonTag(trimmed) && int.TryParse(trimmed.AsSpan(1), out int num) && num >= 31)
            return trimmed;

        return DefaultSeasonTag;
    }

    // Zmienia aktualny sezon — aktualizuje żywe postacie sezonowe (w grze zawsze należy do bieżącego sezonu) oraz przyszłe dropy/postacie
    public bool SetCurrentSeason(string tag)
    {
        tag = (tag ?? string.Empty).Trim().ToUpperInvariant();
        if (!IsValidSeasonTag(tag)) return false;

        lock (_stateLock)
        {
            bool changed = CurrentSeasonTag != tag;
            CurrentSeasonTag = tag;

            foreach (var ch in Data.ActiveCharacters)
            {
                if (ch.IsSeasonal && !string.Equals(ch.SeasonTag, tag, StringComparison.OrdinalIgnoreCase))
                {
                    ch.SeasonTag = tag;
                    changed = true;
                }
            }

            if (!changed) return true;
        }

        SaveAsync();
        NotifyStateChanged();
        return true;
    }

    // Jednorazowa migracja (D1): wszystkie dotychczasowe rekordy należą do sezonu S31
    private bool MigrateSeasonTagsOnce()
    {
        if (_seasonTagsMigrated) return false;
        _seasonTagsMigrated = true;

        foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
            ch.SeasonTag = DefaultSeasonTag;
        foreach (var l in Data.LootHistory)
            l.SeasonTag = DefaultSeasonTag;
        foreach (var r in Data.DungeonRuns)
            r.SeasonTag = DefaultSeasonTag;

        return true;
    }

    private CharacterSession CreateFreshCharacter(string name, RotmgClass rotmgClass, bool isSeasonal, int rotmgCharId = 0)
    {
        int nextClassSlot = Data.ActiveCharacters.Concat(Data.Graveyard)
            .Count(c => c.Class == rotmgClass) + 1;

        var ch = new CharacterSession
        {
            RotmgCharId = rotmgCharId,
            ClassSlotNumber = nextClassSlot,
            Name = string.IsNullOrWhiteSpace(name) ? $"{rotmgClass} #{nextClassSlot}" : name.Trim(),
            Class = rotmgClass,
            IsSeasonal = isSeasonal,
            SeasonTag = CurrentSeasonTag,
            IsAlive = true
        };

        foreach (var type in Enum.GetValues<DropType>())
            ch.Drops[type] = 0;

        return ch;
    }

    // Rejestruje drop powiązany z workiem (BagInstanceId), trudnością w nagrobkach (1-10) i walką DPS (CombatSessionId)
            public void RecordLootDrop(
        string itemName,
        int itemId,
        DropType bagQuality,
        string? dungeonName = null,
        ItemRarity rarity = ItemRarity.Common,
        bool isShiny = false,
        DungeonDifficultyTier difficulty = DungeonDifficultyTier.Tier2_Godlands,
        BagType physicalBag = BagType.WhiteBag,
        int itemTier = -1,
        string enchantments = "",
        string bossName = "Unknown Boss",
        int bossObjectType = 0,
        double graveDifficulty = 3.5,
        int bagObjectType = 0x0509,
        int dungeonPortalObjectType = 0,
        Guid? bagInstanceId = null,
        Guid? combatSessionId = null)
    {
        using var guard = LockState();

        var current = ActiveCharacter;
        double effectiveGraves = graveDifficulty > 0 ? graveDifficulty : CurrentDungeonGraves;
        double score = RarityScoreEngine.CalculateIntrinsicScore(bagQuality, rarity, isShiny, effectiveGraves, difficulty, itemName);

        var record = new LootDropRecord
        {
            BagInstanceId = bagInstanceId ?? Guid.NewGuid(),
            CombatSessionId = combatSessionId,
            CharacterId = current.Id,
            CharacterName = current.FormattedTitle,
            CharacterClass = current.Class,
            CharacterSkinId = current.SkinId,
            CharacterMaxedStatsAtDrop = current.MaxedStats,
            BaseFameAtDrop = current.BaseFame,
            AccountName = LinkedAccountName,
            IsSeasonal = current.IsSeasonal,
            SeasonTag = current.SeasonTag,
            ItemId = itemId,
            ItemName = itemName,
            ItemTier = itemTier,
            PhysicalBag = physicalBag,
            BagObjectType = bagObjectType,
            BagType = bagQuality,
            Rarity = rarity,
            Enchantments = enchantments,
            IsShiny = isShiny || bagQuality is DropType.Shiny or DropType.Shivine,
            DungeonName = string.IsNullOrWhiteSpace(dungeonName) ? CurrentDungeonName : dungeonName,
            DungeonPortalObjectType = dungeonPortalObjectType > 0 ? dungeonPortalObjectType : CurrentDungeonPortalType,
            GraveDifficulty = effectiveGraves,
            DungeonDifficulty = RarityScoreEngine.GraveCountToTier(effectiveGraves),
            BossName = string.IsNullOrWhiteSpace(bossName) ? "Unknown Boss" : bossName,
            BossObjectType = bossObjectType,
            ServerName = CurrentServerName,
            RarityScore = score,
            DroppedAt = DateTime.Now
        };

        Data.LootHistory.Insert(0, record);
        RecalculateCharacterDrops(current);

        bool matchedDreamSet = false;
        foreach (var wish in Data.Wishlist.Where(w => !w.IsCompleted))
        {
            if ((wish.ItemId > 0 && wish.ItemId == itemId) ||
                string.Equals(wish.ItemName, itemName, StringComparison.OrdinalIgnoreCase))
            {
                if (rarity >= wish.MinimumRarity && (!wish.RequireShiny || record.IsShiny))
                {
                    wish.IsCompleted = true;
                    wish.CompletedAt = DateTime.Now;
                    matchedDreamSet = true;
                }
            }
        }

        string? alertKind = null;
        if (matchedDreamSet)
        {
            alertKind = "dream";
        }
        else if (physicalBag == BagType.WhiteBag ||
                 bagQuality is DropType.RegularWhite or DropType.LegendaryWhite or DropType.EventWhite or DropType.Shiny or DropType.Shivine)
        {
            alertKind = "white";
        }

        SaveAsync();
        NotifyStateChanged();

        if (alertKind != null)
        {
            string kindToFire = alertKind;
            _ = Task.Run(() => OnDropAlert?.Invoke(kindToFire));
        }
    }
            
    // Korekta rarity już zapisanego dropu, gdy dane enchantów dojdą po spawnie worka
    public void UpdateLootRarity(Guid bagInstanceId, int itemId, ItemRarity rarity, string enchantments)
    {
        using var guard = LockState();

        var record = Data.LootHistory.FirstOrDefault(l => l.BagInstanceId == bagInstanceId && l.ItemId == itemId);
        if (record == null) return;

        record.Rarity = rarity;
        record.Enchantments = enchantments;
        record.RarityScore = RarityScoreEngine.CalculateIntrinsicScore(
            record.BagType, rarity, record.IsShiny, record.GraveDifficulty, record.DungeonDifficulty, record.ItemName);

        SaveAsync();
        NotifyStateChanged();
    }
    
    // Bezpieczna kopia historii lootu (render nie enumeruje żywej listy, do której sniffer dopisuje)
    public List<LootDropRecord> GetLootSnapshot(DataScope scope = DataScope.AllCharacters)
    {
        lock (_stateLock)
        {
            if (scope == DataScope.ActiveCharacter)
            {
                Guid activeId = ActiveCharacter.Id;
                return Data.LootHistory.Where(l => l.CharacterId == activeId).ToList();
            }

            return Data.LootHistory.ToList();
        }
    }

    // Bezpieczna kopia ukończeń dungeonów pod _stateLock (np. kolumna Comp w Trophy Hall)
    public List<DungeonRunRecord> GetDungeonRunsSnapshot(DataScope scope = DataScope.AllCharacters)
    {
        lock (_stateLock)
        {
            if (scope == DataScope.ActiveCharacter)
            {
                Guid activeId = ActiveCharacter.Id;
                return Data.DungeonRuns.Where(r => r.CharacterId == activeId).ToList();
            }

            return Data.DungeonRuns.ToList();
        }
    }

    public void RemoveLootRecord(Guid lootId)
    {
        using var guard = LockState();

        var record = Data.LootHistory.FirstOrDefault(l => l.Id == lootId);
        if (record == null) return;

        Data.LootHistory.Remove(record);

        var owner = Data.ActiveCharacters.Concat(Data.Graveyard).FirstOrDefault(c => c.Id == record.CharacterId);
        if (owner != null)
            RecalculateCharacterDrops(owner);

        SaveAsync();
        NotifyStateChanged();
    }

    private void RecalculateCharacterDrops(CharacterSession character)
    {
        var charLoot = Data.LootHistory.Where(l => l.CharacterId == character.Id).ToList();
        foreach (var type in Enum.GetValues<DropType>())
        {
            // Other (potki, jajka, śmieci, Marki) są tylko w historii - nie liczą się do statystyk postaci
            if (type == DropType.Other)
            {
                character.Drops[type] = 0;
                continue;
            }

            int legacy = character.LegacyDrops.GetValueOrDefault(type);

            // Shiny liczy się zawsze, także gdy kategoria bazowa dropu to np. Realm White (BagType != Shiny)
            int fromHistory = type == DropType.Shiny
                ? charLoot.Count(l => l.BagType == DropType.Shiny || (l.IsShiny && l.BagType != DropType.Shivine))
                : charLoot.Count(l => l.BagType == type);

            character.Drops[type] = Math.Max(0, legacy + fromHistory);
        }
    }

    // Zapisuje tabelę obrażeń z walki z bossem i zwraca jej ID do przypięcia pod wypadający worek
    public Guid? ArchiveCurrentCombatSession(string bossName, int bossObjectType, double graveDifficulty)
    {
        using var guard = LockState();

        if (CurrentDungeonPlayers.Count == 0) return null;

        var current = ActiveCharacter;
        var participants = CurrentDungeonPlayers.Values
            .OrderByDescending(p => p.TotalDamage)
            .ToList();

        int totalDmg = participants.Sum(p => p.TotalDamage);
        int myDmg = participants.FirstOrDefault(p => p.IsMe)?.TotalDamage ?? 0;

        var session = new CombatSessionRecord
        {
            DungeonName = CurrentDungeonName,
            BossName = bossName,
            BossObjectType = bossObjectType,
            GraveDifficulty = graveDifficulty,
            CharacterId = current.Id,
            CharacterName = current.FormattedTitle,
            CharacterClass = current.Class,
            TotalBossDamage = totalDmg,
            MyDamage = myDmg,
            Participants = participants,
            EndedAt = DateTime.Now
        };

        Data.CombatHistory.Insert(0, session);
        LastCompletedCombatSessionId = session.Id;

        AddSessionEventLocked(new LiveFeedEvent(
            Id: Guid.NewGuid(),
            Timestamp: session.EndedAt,
            Kind: LiveFeedEventKind.BossDefeated,
            Title: $"Boss Defeated — {bossName}",
            Subtitle: $"{CurrentDungeonName} • {participants.Count} player{(participants.Count == 1 ? "" : "s")} • {totalDmg:N0} total DMG",
            DungeonName: CurrentDungeonName,
            PortalObjectType: CurrentDungeonPortalType,
            BossName: bossName,
            BossObjectType: bossObjectType,
            Graves: graveDifficulty,
            CombatSessionId: session.Id));

        SaveAsync();
        NotifyStateChanged();
        return session.Id;
    }

    public CombatSessionRecord? GetCombatSession(Guid? sessionId)
    {
        using var guard = LockState();

        return sessionId.HasValue
            ? Data.CombatHistory.FirstOrDefault(c => c.Id == sessionId.Value)
            : null;
    }
    
    // Dopina sesję DPS do już zapisanych dropów (worek mógł pojawić się przed potwierdzeniem killa)
    public void AttachCombatSessionToBags(IReadOnlyCollection<Guid> bagInstanceIds, Guid sessionId)
    {
        if (bagInstanceIds.Count == 0) return;

        using var guard = LockState();

        var ids = new HashSet<Guid>(bagInstanceIds);
        foreach (var loot in Data.LootHistory)
        {
            if (ids.Contains(loot.BagInstanceId))
                loot.CombatSessionId = sessionId;
        }

        SaveAsync();
        NotifyStateChanged();
    }

    public void RecordDungeonCompletion(
        string dungeonName,
        DungeonDifficultyTier difficulty = DungeonDifficultyTier.Tier2_Godlands,
        int portalId = 0,
        string bossName = "")
    {
        if (string.IsNullOrWhiteSpace(dungeonName)) return;

        using var guard = LockState();

        var current = ActiveCharacter;
        string cleanDungeon = dungeonName.Trim();
        string cleanBoss = string.IsNullOrWhiteSpace(bossName) ? string.Empty : bossName.Trim();
        int resolvedPortal = portalId > 0 ? portalId : CurrentDungeonPortalType;
        var completedAt = DateTime.Now;

        Data.DungeonRuns.Insert(0, new DungeonRunRecord
        {
            CharacterId = current.Id,
            CharacterName = current.FormattedTitle,
            CharacterClass = current.Class,
            DungeonName = cleanDungeon,
            PortalId = resolvedPortal,
            BossName = cleanBoss,
            DifficultyTier = difficulty,
            ServerName = CurrentServerName,
            IsSeasonal = current.IsSeasonal,
            SeasonTag = current.SeasonTag,
            CompletedAt = completedAt
        });

        AddSessionEventLocked(new LiveFeedEvent(
            Id: Guid.NewGuid(),
            Timestamp: completedAt,
            Kind: LiveFeedEventKind.DungeonCompleted,
            Title: $"Completed {cleanDungeon}",
            Subtitle: string.IsNullOrEmpty(cleanBoss)
                ? $"{current.FormattedTitle} • {CurrentServerName}"
                : $"Defeated {cleanBoss} • {current.FormattedTitle}",
            DungeonName: cleanDungeon,
            PortalObjectType: resolvedPortal,
            BossName: cleanBoss));

        SaveAsync();
        NotifyStateChanged();
    }

    // Automatycznie aktualizuje postęp questów, gdy sniffer wykryje Marki w worku
    public void SyncMarkPickedUp(MarkMetadata mark, int portalObjectType = 0)
    {
        using var guard = LockState();

        bool changed = false;
        foreach (var quest in Data.ActiveQuests)
        {
            bool matches =
                quest.MarkItemId == mark.ItemId ||
                string.Equals(quest.MarkName, mark.MarkName, StringComparison.OrdinalIgnoreCase) ||
                (quest.MarkItemId <= 0 && string.Equals(quest.DungeonName, mark.DungeonName, StringComparison.OrdinalIgnoreCase));

            if (!matches) continue;

            quest.MarkItemId = mark.ItemId;
            quest.MarkName = mark.MarkName;
            quest.BossName = mark.BossName;
            quest.DungeonName = mark.DungeonName;
            if (portalObjectType > 0) quest.DungeonPortalObjectType = portalObjectType;
            if (quest.CurrentMarks < quest.TargetMarks)
                quest.CurrentMarks++;
            changed = true;
        }

        if (changed)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Synchronizuje aktywne dzienne questy na Marki odebrane pasywnie z pakietu 6 (QuestFetchResponse) w Daily Quest Room.
    /// Zachowuje ręcznie dodane questy (!IsAutoTracked) oraz dotychczas zebrany postęp CurrentMarks dla pasujących questów.
    /// </summary>
    public void SyncTinkererDailyQuests(IReadOnlyList<DungeonMarkQuest> incomingAutoQuests)
    {
        using var guard = LockState();

        var existingAuto = Data.ActiveQuests.Where(q => q.IsAutoTracked).ToList();
        var manualQuests = Data.ActiveQuests.Where(q => !q.IsAutoTracked).ToList();

        var synced = new List<DungeonMarkQuest>(incomingAutoQuests.Count);
        foreach (var incoming in incomingAutoQuests)
        {
            var prev = existingAuto.FirstOrDefault(q =>
                           string.Equals(q.QuestTitle, incoming.QuestTitle, StringComparison.OrdinalIgnoreCase) &&
                           q.MarkItemId == incoming.MarkItemId)
                       ?? existingAuto.FirstOrDefault(q => q.MarkItemId == incoming.MarkItemId);

            if (prev != null)
                incoming.CurrentMarks = Math.Clamp(prev.CurrentMarks, 0, incoming.TargetMarks);

            incoming.IsAutoTracked = true;
            synced.Add(incoming);
        }

        Data.ActiveQuests = synced.Concat(manualQuests).ToList();
        SaveAsync();
        NotifyStateChanged();
    }

    public void AddMarkQuestWithMetadata(MarkMetadata mark, int targetMarks, string rewardName = "Mighty Quest Chest", int portalObjectType = 0)
    {
        using var guard = LockState();

        Data.ActiveQuests.Add(new DungeonMarkQuest
        {
            QuestTitle = $"Defeat {mark.BossName}",
            DungeonName = mark.DungeonName,
            MarkItemId = mark.ItemId,
            MarkName = mark.MarkName,
            BossName = mark.BossName,
            DungeonPortalObjectType = portalObjectType,
            RewardName = rewardName,
            TargetMarks = Math.Max(1, targetMarks),
            IsAutoTracked = false
        });
        SaveAsync();
        NotifyStateChanged();
    }

    public int GetRunsSinceWishlistTargetCreated(WishlistTarget target)
    {
        using var guard = LockState();

        return Data.DungeonRuns.Count(r =>
            string.Equals(r.DungeonName, target.TargetDungeonName, StringComparison.OrdinalIgnoreCase) &&
            r.CompletedAt >= target.CreatedAt &&
            (target.CompletedAt == null || r.CompletedAt <= target.CompletedAt));
    }

    public void AddWishlistTarget(string itemName, string dungeonName, ItemRarity minRarity, bool requireShiny, double dropRate, int itemId = 0, string? folderName = null)
    {
        if (string.IsNullOrWhiteSpace(itemName)) return;

        using var guard = LockState();

        string folder = string.IsNullOrWhiteSpace(folderName) || folderName == "__ALL__"
            ? DefaultDreamSetFolder
            : folderName.Trim();

        if (!DreamSetFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            DreamSetFolders.Add(folder);

        Data.Wishlist.Insert(0, new WishlistTarget
        {
            ItemId = itemId,
            ItemName = itemName.Trim(),
            TargetDungeonName = string.IsNullOrWhiteSpace(dungeonName) ? "Any Dungeon" : dungeonName.Trim(),
            MinimumRarity = minRarity,
            RequireShiny = requireShiny,
            EstimatedDropRate = Math.Clamp(dropRate, 0.0001, 1.0),
            FolderName = folder
        });

        SaveAsync();
        NotifyStateChanged();
    }

    public void SetActiveDreamSetFolder(string folderName)
    {
        using var guard = LockState();
        if (folderName == "__ALL__" || DreamSetFolders.Contains(folderName, StringComparer.OrdinalIgnoreCase))
        {
            ActiveDreamSetFolder = folderName;
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void CreateDreamSetFolder(string name)
    {
        string clean = (name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean) || clean == "__ALL__") return;

        using var guard = LockState();
        var existing = DreamSetFolders.FirstOrDefault(f => string.Equals(f, clean, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ActiveDreamSetFolder = existing;
        }
        else
        {
            DreamSetFolders.Add(clean);
            ActiveDreamSetFolder = clean;
        }
        SaveAsync();
        NotifyStateChanged();
    }

    public void DeleteDreamSetFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            string.Equals(folderName, DefaultDreamSetFolder, StringComparison.OrdinalIgnoreCase))
            return;

        using var guard = LockState();
        DreamSetFolders.RemoveAll(f => string.Equals(f, folderName, StringComparison.OrdinalIgnoreCase));
        foreach (var w in Data.Wishlist)
        {
            if (string.Equals(w.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
                w.FolderName = DefaultDreamSetFolder;
        }
        if (string.Equals(ActiveDreamSetFolder, folderName, StringComparison.OrdinalIgnoreCase))
            ActiveDreamSetFolder = DefaultDreamSetFolder;

        SaveAsync();
        NotifyStateChanged();
    }

    public void RemoveWishlistTarget(Guid id)
    {
        using var guard = LockState();
        if (Data.Wishlist.RemoveAll(w => w.Id == id) > 0)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void MoveWishlistTargetToFolder(Guid id, string folderName)
    {
        string folder = string.IsNullOrWhiteSpace(folderName) || folderName == "__ALL__"
            ? DefaultDreamSetFolder
            : folderName.Trim();

        using var guard = LockState();
        var item = Data.Wishlist.FirstOrDefault(w => w.Id == id);
        if (item == null) return;

        if (!DreamSetFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            DreamSetFolders.Add(folder);

        if (!string.Equals(item.FolderName, folder, StringComparison.Ordinal))
        {
            item.FolderName = folder;
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void UpdateWishlistTargetOptions(Guid id, ItemRarity? minRarity = null, bool? requireShiny = null)
    {
        using var guard = LockState();
        var item = Data.Wishlist.FirstOrDefault(w => w.Id == id);
        if (item == null) return;

        bool changed = false;
        if (minRarity.HasValue && item.MinimumRarity != minRarity.Value)
        {
            item.MinimumRarity = minRarity.Value;
            changed = true;
        }
        if (requireShiny.HasValue && item.RequireShiny != requireShiny.Value)
        {
            item.RequireShiny = requireShiny.Value;
            changed = true;
        }

        if (changed)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void ResetQuestProgress(Guid questId)
    {
        using var guard = LockState();
        var q = Data.ActiveQuests.FirstOrDefault(x => x.Id == questId);
        if (q == null || q.CurrentMarks == 0) return;
        q.CurrentMarks = 0;
        SaveAsync();
        NotifyStateChanged();
    }

    public void HandleNexusPlayerDetected(string accountName, RotmgClass charClass, bool? detectedSeasonal, int rotmgCharId = 0)
    {
        if (string.IsNullOrWhiteSpace(accountName)) return;

        using var guard = LockState();

        if (string.Equals(LinkedAccountName, accountName, StringComparison.OrdinalIgnoreCase))
        {
            SyncDetectedCharacter(accountName, charClass, detectedSeasonal, rotmgCharId);
            NotifyStateChanged();
            return;
        }

        PendingAccountName = accountName;
        PendingAccountClass = charClass;
        PendingAccountSeasonal = detectedSeasonal ?? true;
        NotifyStateChanged();
    }

    public void ConfirmPendingAccount()
    {
        using var guard = LockState();

        if (string.IsNullOrWhiteSpace(PendingAccountName)) return;

        LinkedAccountName = PendingAccountName;
        SyncDetectedCharacter(PendingAccountName, PendingAccountClass, PendingAccountSeasonal, 0);
        PendingAccountName = null;
        SaveAsync();
        NotifyStateChanged();
    }

    public void DismissPendingAccount()
    {
        using var guard = LockState();

        PendingAccountName = null;
        NotifyStateChanged();
    }

    public void UnlinkAccount()
    {
        using var guard = LockState();

        LinkedAccountName = string.Empty;
        SaveAsync();
        NotifyStateChanged();
    }

    private void SyncDetectedCharacter(string accountName, RotmgClass charClass, bool? detectedSeasonal, int rotmgCharId)
    {
        CharacterSession? existing = null;
        bool isSeasonal = detectedSeasonal ?? true;

        if (rotmgCharId > 0)
        {
            // 1. Dokładne dopasowanie po ID postaci z gry
            existing = Data.ActiveCharacters.FirstOrDefault(c => c.RotmgCharId == rotmgCharId);

            // 2. Postać zaimportowana (bez ID) - dopasuj najpierw po klasie i sezonie, potem po samej klasie (np. po zmianie sezonu SSNL -> NOSSNL)
            existing ??= Data.ActiveCharacters.FirstOrDefault(c =>
                c.RotmgCharId == 0 && c.Class == charClass && c.IsSeasonal == isSeasonal);
            existing ??= Data.ActiveCharacters.FirstOrDefault(c =>
                c.RotmgCharId == 0 && c.Class == charClass);

            if (existing != null && existing.RotmgCharId == 0)
                existing.RotmgCharId = rotmgCharId;
        }
        else
        {
            existing = Data.ActiveCharacters.FirstOrDefault(c => c.Class == charClass && c.IsSeasonal == isSeasonal)
                       ?? Data.ActiveCharacters.FirstOrDefault(c => c.Class == charClass);
        }

        if (existing != null)
        {
            bool changed = Data.ActiveCharacterId != existing.Id;
            Data.ActiveCharacterId = existing.Id;

            // Aktualizacja statusu Seasonal na żywo ze stat 24 (np. po zakończeniu sezonu postać przechodzi z SSNL na NOSSNL)
            if (detectedSeasonal.HasValue && existing.IsSeasonal != detectedSeasonal.Value)
            {
                existing.IsSeasonal = detectedSeasonal.Value;
                changed = true;
            }

            // Żywa postać sezonowa zawsze należy do aktualnego sezonu ustawionego w aplikacji
            if (existing.IsSeasonal && !string.Equals(existing.SeasonTag, CurrentSeasonTag, StringComparison.OrdinalIgnoreCase))
            {
                existing.SeasonTag = CurrentSeasonTag;
                changed = true;
            }

            if (changed)
                SaveAsync();
        }
        else
        {
            AddNewCharacter($"{charClass}", charClass, isSeasonal, rotmgCharId);
        }
    }

    public void UpdateActiveCharacterStats(
        int maxedStats,
        int baseFame,
        int[]? equipment = null,
        int skinId = 0,
        int[]? exaltBonuses = null,
        int[]? equipmentRarities = null,
        string[]? equipmentEnchants = null,
        int? accountStars = null,
        int? accountGold = null)
    {
        using var guard = LockState();

        var current = ActiveCharacter;
        current.MaxedStats = Math.Clamp(maxedStats, 0, 8);
        current.BaseFame = Math.Max(0, baseFame);
        if (equipment is { Length: 4 })
            current.EquipmentIds = equipment;
        if (skinId > 0)
            current.SkinId = skinId;
        if (exaltBonuses is { Length: 8 })
            current.ExaltBonuses = exaltBonuses;
        if (equipmentRarities is { Length: 4 })
            current.EquipmentRarities = equipmentRarities;
        if (equipmentEnchants is { Length: 4 })
            current.EquipmentEnchants = equipmentEnchants;
        if (accountStars.HasValue && accountStars.Value >= 0)
            AccountStars = accountStars.Value;
        if (accountGold.HasValue && accountGold.Value >= 0)
            AccountGold = accountGold.Value;

        SaveAsync();
        NotifyStateChanged();
    }

    public void ArchiveAndResetCharacter() => KillActiveCharacter("Unknown", CurrentDungeonName, ActiveCharacter.BaseFame);

    public void KillActiveCharacter(string killedBy, string dungeonName, int totalDeathFame)
    {
        using var guard = LockState();

        var deadChar = ActiveCharacter;
        deadChar.IsAlive = false;
        deadChar.DiedAt = DateTime.Now;
        deadChar.KilledBy = killedBy;
        deadChar.DeathDungeon = dungeonName;
        deadChar.DeathServer = CurrentServerName;
        deadChar.TotalFame = Math.Max(deadChar.BaseFame, totalDeathFame);

        Data.Graveyard.Insert(0, deadChar);
        Data.ActiveCharacters.Remove(deadChar);

        if (Data.ActiveCharacters.Count == 0)
        {
            var replacement = CreateFreshCharacter($"{deadChar.Class}", deadChar.Class, deadChar.IsSeasonal);
            Data.ActiveCharacters.Add(replacement);
        }

        Data.ActiveCharacterId = Data.ActiveCharacters[0].Id;

        AddSessionEventLocked(new LiveFeedEvent(
            Id: Guid.NewGuid(),
            Timestamp: deadChar.DiedAt ?? DateTime.Now,
            Kind: LiveFeedEventKind.CharacterDied,
            Title: $"{deadChar.FormattedTitle} Fell in Battle",
            Subtitle: $"Killed by {deadChar.KilledBy} in {deadChar.DeathDungeon} • {deadChar.BaseFame:N0} Base Fame",
            DungeonName: deadChar.DeathDungeon ?? string.Empty,
            BossName: deadChar.KilledBy ?? string.Empty));

        SaveAsync();
        NotifyStateChanged();
    }

    private void AddSessionEventLocked(LiveFeedEvent ev)
    {
        _sessionEvents.Insert(0, ev);
        if (_sessionEvents.Count > MaxSessionEvents)
            _sessionEvents.RemoveRange(MaxSessionEvents, _sessionEvents.Count - MaxSessionEvents);
    }

    public List<LiveFeedEvent> GetSessionEventsSnapshot()
    {
        using var guard = LockState();
        return _sessionEvents.ToList();
    }

    public void ClearLiveFeedSession()
    {
        using var guard = LockState();
        SessionStartedAt = DateTime.Now;
        _sessionEvents.Clear();
        NotifyStateChanged();
    }

    public void RecordOryxEvent(string title, string subtitle, string bossName = "")
    {
        if (string.IsNullOrWhiteSpace(title)) return;

        using (LockState())
        {
            AddSessionEventLocked(new LiveFeedEvent(
                Id: Guid.NewGuid(),
                Timestamp: DateTime.Now,
                Kind: LiveFeedEventKind.OryxEvent,
                Title: title.Trim(),
                Subtitle: subtitle.Trim(),
                DungeonName: CurrentDungeonName,
                PortalObjectType: CurrentDungeonPortalType,
                BossName: bossName.Trim()));
        }

        NotifyStateChanged();
    }

    public VaultSnapshot GetVaultSnapshot()
    {
        using var guard = LockState();
        return new VaultSnapshot
        {
            ScannedAt = _vaultSnapshot.ScannedAt,
            VaultSlotCount = _vaultSnapshot.VaultSlotCount,
            Items = _vaultSnapshot.Items.ToList()
        };
    }

    /// <summary>
    /// Returns all items stored in the last scanned Vault (Vault / Gift / Spoils / Potions / Materials)
    /// plus equipment currently worn by all live characters. Used for Account Search and Collection auto-fill.
    /// </summary>
    public List<VaultItemEntry> GetVaultAndGearItemsSnapshot()
    {
        using var guard = LockState();
        var list = new List<VaultItemEntry>(_vaultSnapshot.Items.Count + Data.ActiveCharacters.Count * 4);
        list.AddRange(_vaultSnapshot.Items);

        foreach (var ch in Data.ActiveCharacters)
        {
            if (ch.EquipmentIds is not { Length: >= 4 }) continue;
            for (int slot = 0; slot < 4; slot++)
            {
                int id = ch.EquipmentIds[slot];
                if (id <= 0) continue;
                var rar = ch.EquipmentRarities is { Length: > 0 } && slot < ch.EquipmentRarities.Length
                    ? (ItemRarity)Math.Clamp(ch.EquipmentRarities[slot], 0, 4)
                    : ItemRarity.Common;
                string ench = ch.EquipmentEnchants is { Length: > 0 } && slot < ch.EquipmentEnchants.Length
                    ? ch.EquipmentEnchants[slot]
                    : string.Empty;
                list.Add(new VaultItemEntry(id, $"Equipped: {ch.FormattedTitle}", rar, ench));
            }
        }
        return list;
    }

    public void UpdateVaultSnapshot(List<VaultItemEntry> items, int vaultSlotCount)
    {
        DateTime now = DateTime.Now;
        bool shouldAddFeedTile;
        VaultSnapshot toSave;

        using (LockState())
        {
            // Avoid spamming Live Feed when moving single items back and forth in Vault (throttle tile to 30s)
            shouldAddFeedTile = !_vaultSnapshot.ScannedAt.HasValue ||
                                (now - _vaultSnapshot.ScannedAt.Value).TotalSeconds >= 30;

            _vaultSnapshot = new VaultSnapshot
            {
                ScannedAt = now,
                VaultSlotCount = vaultSlotCount,
                Items = items.ToList()
            };

            if (shouldAddFeedTile)
            {
                int distinct = items.Select(i => i.ItemId).Distinct().Count();
                AddSessionEventLocked(new LiveFeedEvent(
                    Id: Guid.NewGuid(),
                    Timestamp: now,
                    Kind: LiveFeedEventKind.VaultScanned,
                    Title: $"Vault Scanned — {items.Count} items ({distinct} unique)",
                    Subtitle: "Synced to Item Collection & Account Search",
                    DungeonName: "Vault"));
            }

            toSave = new VaultSnapshot
            {
                ScannedAt = _vaultSnapshot.ScannedAt,
                VaultSlotCount = _vaultSnapshot.VaultSlotCount,
                Items = _vaultSnapshot.Items.ToList()
            };
        }

        SaveVaultSnapshot(toSave);
        NotifyStateChanged();
    }

    private void LoadVaultSnapshot()
    {
        try
        {
            if (!File.Exists(_vaultFilePath)) return;
            var loaded = JsonSerializer.Deserialize<VaultSnapshot>(File.ReadAllText(_vaultFilePath));
            if (loaded != null)
                _vaultSnapshot = loaded;
        }
        catch { }
    }

    private void SaveVaultSnapshot(VaultSnapshot snapshot)
    {
        try
        {
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false });
            File.WriteAllText(_vaultFilePath, json);
        }
        catch { }
    }

    public void UpdateRealmScore(int currentScore)
    {
        if (currentScore < 0) return;

        bool shouldNotify = false;
        using (LockState())
        {
            if (!IsInRealm) return;
            if (RealmScoreMax <= 0) RealmScoreMax = 300_000;
            if (RealmScoreCurrent == currentScore) return;

            double oldPct = Math.Round((double)RealmScoreCurrent / RealmScoreMax * 100.0, 1);
            RealmScoreCurrent = currentScore;
            double newPct = Math.Round((double)RealmScoreCurrent / RealmScoreMax * 100.0, 1);

            var now = DateTime.UtcNow;
            if (Math.Abs(newPct - oldPct) >= 0.1 || (now - _lastRealmScoreNotifyUtc).TotalMilliseconds >= 1000)
            {
                _lastRealmScoreNotifyUtc = now;
                shouldNotify = true;
            }
        }

        if (shouldNotify)
            NotifyStateChanged();
    }

    public void EnterDungeon(
        string dungeonName,
        double graveDifficulty = 3.5,
        int portalObjectType = 0,
        bool isRealm = false,
        string realmName = "",
        int initialRealmScore = 0,
        int maxRealmScore = 0)
    {
        using var guard = LockState();

        string cleanName = string.IsNullOrWhiteSpace(dungeonName) ? "Unknown Dungeon" : dungeonName.Trim();
        bool isNexus = cleanName.Equals("Nexus", StringComparison.OrdinalIgnoreCase);
        bool isUtilityHub = isNexus || cleanName is "Vault" or "Daily Quest Room" or "Pet Yard" or "Guild Hall" or "Cloth Bazaar";
        bool sameAsPrevious = string.Equals(CurrentDungeonName, cleanName, StringComparison.OrdinalIgnoreCase) &&
                              (!isRealm || string.Equals(CurrentRealmName, realmName, StringComparison.OrdinalIgnoreCase));

        CurrentDungeonName = cleanName;
        CurrentDungeonGraves = isRealm || isUtilityHub ? 0.0 : graveDifficulty;
        CurrentDungeonPortalType = portalObjectType;
        IsInRealm = isRealm;
        CurrentRealmName = isRealm ? realmName : string.Empty;
        RealmScoreCurrent = isRealm ? Math.Max(0, initialRealmScore) : 0;
        RealmScoreMax = isRealm ? (maxRealmScore > 0 ? maxRealmScore : 300_000) : 0;
        LastCompletedCombatSessionId = null;
        CurrentDungeonPlayers.Clear();

        if (!sameAsPrevious)
        {
            if (isRealm)
            {
                string rTitle = string.IsNullOrWhiteSpace(realmName)
                    ? "Entered Realm of the Mad God"
                    : $"Entered Realm — {realmName}";
                string pctSuffix = RealmScoreMax > 0
                    ? $" • Realm Score: {Math.Clamp((double)RealmScoreCurrent / RealmScoreMax * 100.0, 0, 100):0.0}%"
                    : string.Empty;

                AddSessionEventLocked(new LiveFeedEvent(
                    Id: Guid.NewGuid(),
                    Timestamp: DateTime.Now,
                    Kind: LiveFeedEventKind.EnteredRealm,
                    Title: rTitle,
                    Subtitle: $"{CurrentServerName}{pctSuffix}",
                    DungeonName: cleanName,
                    PortalObjectType: portalObjectType));
            }
            else if (isNexus)
            {
                // Avoid spamming Nexus tile at very start before any gameplay happened
                if (_sessionEvents.Count > 0)
                {
                    AddSessionEventLocked(new LiveFeedEvent(
                        Id: Guid.NewGuid(),
                        Timestamp: DateTime.Now,
                        Kind: LiveFeedEventKind.EnteredNexus,
                        Title: "Returned to Nexus",
                        Subtitle: CurrentServerName,
                        DungeonName: cleanName,
                        PortalObjectType: portalObjectType));
                }
            }
            else if (!isUtilityHub)
            {
                string gravesPart = graveDifficulty > 0 ? $"{graveDifficulty:0.#}/10 graves • " : string.Empty;
                AddSessionEventLocked(new LiveFeedEvent(
                    Id: Guid.NewGuid(),
                    Timestamp: DateTime.Now,
                    Kind: LiveFeedEventKind.EnteredDungeon,
                    Title: $"Entered {cleanName}",
                    Subtitle: $"{gravesPart}{CurrentServerName}",
                    DungeonName: cleanName,
                    PortalObjectType: portalObjectType,
                    Graves: graveDifficulty));
            }
        }

        NotifyStateChanged();
    }

    public void UpdateLiveCombatStats(int att, int dex)
    {
        bool changed = false;
        using (LockState())
        {
            if (att > 0 && ActivePlayerAtt != att) { ActivePlayerAtt = att; changed = true; }
            if (dex > 0 && ActivePlayerDex != dex) { ActivePlayerDex = dex; changed = true; }
            if (!HasLiveCombatStats && (att > 0 || dex > 0)) { HasLiveCombatStats = true; changed = true; }
        }
        if (changed) NotifyStateChanged();
    }

    public void RecordPlayerDamage(int objectId, string playerName, RotmgClass charClass, int damage, bool forceIsMe = false)
    {
        if (damage <= 0) return;

        using var guard = LockState();

        if (!CurrentDungeonPlayers.TryGetValue(objectId, out var entry))
        {
            entry = new PlayerDpsEntry
            {
                ObjectId = objectId,
                PlayerName = playerName,
                Class = charClass,
                IsMe = forceIsMe || (!string.IsNullOrEmpty(LinkedAccountName) &&
                       string.Equals(playerName, LinkedAccountName, StringComparison.OrdinalIgnoreCase))
            };
            CurrentDungeonPlayers[objectId] = entry;
        }
        else if (forceIsMe && !entry.IsMe)
        {
            entry.IsMe = true;
        }

        entry.TotalDamage += damage;
        entry.HitsCount++;

        var now = DateTime.UtcNow;
        if ((now - _lastDpsNotifyUtc).TotalMilliseconds >= 250)
        {
            _lastDpsNotifyUtc = now;
            NotifyStateChanged();
        }
    }

    public void ClearDungeonDps()
    {
        using var guard = LockState();

        CurrentDungeonPlayers.Clear();
        NotifyStateChanged();
    }
    
    private string? FindLegacyJsonPath()
    {
        string[] candidates =
        [
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rotmg_data.json"),
            Path.Combine(Path.GetDirectoryName(_dbFilePath) ?? string.Empty, "rotmg_data.json")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }
    
    private TrackerSaveData? LoadLegacySaveData()
    {
        string? legacyPath = FindLegacyJsonPath();
        if (legacyPath == null) return null;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(legacyPath)) is not JsonObject root) return null;

            // Stary enum RotmgClass: Rogue=4, Archer=5, Huntress=6. Obecny: Archer=4, Huntress=5, Rogue=6.
            static void RemapClass(JsonNode? node)
            {
                if (node is not JsonObject ch) return;
                if (ch["Class"] is not JsonValue v || !v.TryGetValue(out int old)) return;
                ch["Class"] = old switch { 4 => 6, 5 => 4, 6 => 5, _ => old };
            }

            RemapClass(root["CurrentCharacter"]);
            foreach (var key in new[] { "ActiveCharacters", "Graveyard" })
            {
                if (root[key] is JsonArray arr)
                    foreach (var ch in arr) RemapClass(ch);
            }

            return root.Deserialize<TrackerSaveData>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Legacy JSON load failed: {ex.Message}");
            return null;
        }
    }
    
    private static Dictionary<DropType, int> ComputeLegacyCounters(CharacterSession legacyChar, IEnumerable<LootDropRecord> legacyLoot)
    {
        var loot = legacyLoot.Where(l => l.CharacterId == legacyChar.Id).ToList();
        var result = new Dictionary<DropType, int>();

        foreach (var type in Enum.GetValues<DropType>())
        {
            if (type == DropType.Other) continue;

            int counter = legacyChar.Drops.GetValueOrDefault(type);
            int alreadyInHistory = loot.Count(l => l.BagType == type);
            result[type] = Math.Max(0, counter - alreadyInHistory);
        }

        return result;
    }

    private void TryMigrateLegacyJson()
    {
        var legacyData = LoadLegacySaveData();
        if (legacyData == null) return;

        Data = legacyData;
        if (Data.ActiveCharacters.Count == 0 && Data.CurrentCharacter != null)
        {
            Data.ActiveCharacters.Add(Data.CurrentCharacter);
            Data.ActiveCharacterId = Data.CurrentCharacter.Id;
        }

        // Postaci z Graveyard stara wersja nie oznaczała flagą IsAlive
        foreach (var dead in Data.Graveyard)
        {
            dead.IsAlive = false;
            dead.DiedAt ??= dead.CreatedAt;
        }

        foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
            ch.LegacyDrops = ComputeLegacyCounters(ch, Data.LootHistory);

        _legacyCountersRestored = true;
    }
    
    private void RestoreLegacyCountersOnce()
    {
        if (_legacyCountersRestored) return;

        var legacy = LoadLegacySaveData();
        if (legacy == null) return;

        var legacyChars = legacy.ActiveCharacters.Concat(legacy.Graveyard).ToList();
        if (legacy.CurrentCharacter != null)
            legacyChars.Add(legacy.CurrentCharacter);

        var current = Data.ActiveCharacters.Concat(Data.Graveyard).ToList();
        foreach (var lc in legacyChars.GroupBy(c => c.Id).Select(g => g.First()))
        {
            var target = current.FirstOrDefault(c => c.Id == lc.Id);
            if (target == null) continue;

            target.LegacyDrops = ComputeLegacyCounters(lc, legacy.LootHistory);
        }

        _legacyCountersRestored = true;
        SaveAsync();
    }

    private void EnsureDropsInitialized()
    {
        if (Data.ActiveCharacters.Count == 0)
        {
            var first = CreateFreshCharacter("PPE Wizard", RotmgClass.Wizard, true);
            Data.ActiveCharacters.Add(first);
            Data.ActiveCharacterId = first.Id;
        }

        foreach (var ch in Data.ActiveCharacters.Concat(Data.Graveyard))
        {
            foreach (var type in Enum.GetValues<DropType>())
            {
                if (!ch.Drops.ContainsKey(type))
                    ch.Drops[type] = 0;
            }
        }
    }

    public void SelectCharacter(Guid characterId)
    {
        using var guard = LockState();

        if (Data.ActiveCharacters.Any(c => c.Id == characterId))
        {
            Data.ActiveCharacterId = characterId;
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void AddNewCharacter(string name, RotmgClass rotmgClass, bool isSeasonal, int rotmgCharId = 0)
    {
        using var guard = LockState();

        var newChar = CreateFreshCharacter(name, rotmgClass, isSeasonal, rotmgCharId);
        Data.ActiveCharacters.Add(newChar);
        Data.ActiveCharacterId = newChar.Id;
        SaveAsync();
        NotifyStateChanged();
    }

    public void DeleteActiveCharacter(Guid characterId)
    {
        using var guard = LockState();

        if (Data.ActiveCharacters.Count <= 1) return;
        Data.ActiveCharacters.RemoveAll(c => c.Id == characterId);
        if (Data.ActiveCharacterId == characterId)
            Data.ActiveCharacterId = Data.ActiveCharacters[0].Id;

        SaveAsync();
        NotifyStateChanged();
    }

    public void ChangeDropCount(DropType type, int delta)
    {
        var current = ActiveCharacter;
        current.LegacyDrops[type] = current.LegacyDrops.GetValueOrDefault(type) + delta;
        RecalculateCharacterDrops(current);
        SaveAsync();
    }

    public void ToggleSeasonal()
    {
        ActiveCharacter.IsSeasonal = !ActiveCharacter.IsSeasonal;
        SaveAsync();
    }

    public void RemoveGraveyardEntry(Guid id)
    {
        using var guard = LockState();

        Data.Graveyard.RemoveAll(c => c.Id == id);
        SaveAsync();
    }

    public void AddQuest(string dungeonName, int targetMarks)
    {
        if (string.IsNullOrWhiteSpace(dungeonName)) return;
        Data.ActiveQuests.Add(new DungeonMarkQuest
        {
            DungeonName = dungeonName.Trim(),
            TargetMarks = Math.Max(1, targetMarks)
        });
        SaveAsync();
    }

    public void ChangeQuestMark(Guid questId, int delta)
    {
        var quest = Data.ActiveQuests.FirstOrDefault(q => q.Id == questId);
        if (quest == null) return;
        quest.CurrentMarks = Math.Max(0, quest.CurrentMarks + delta);
        SaveAsync();
    }

    public void RemoveQuest(Guid questId)
    {
        using var guard = LockState();
        if (Data.ActiveQuests.RemoveAll(q => q.Id == questId) > 0)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void ClearCompletedQuests()
    {
        using var guard = LockState();
        if (Data.ActiveQuests.RemoveAll(q => q.IsCompleted) > 0)
        {
            SaveAsync();
            NotifyStateChanged();
        }
    }

    public void AddOpeningSession(string title)
    {
        Data.Openings.Insert(0, new OpeningSession
        {
            Title = string.IsNullOrWhiteSpace(title) ? $"Opening #{Data.Openings.Count + 1}" : title
        });
        SaveAsync();
    }

    public void RemoveOpeningSession(Guid openingId)
    {
        Data.Openings.RemoveAll(o => o.Id == openingId);
        SaveAsync();
    }

    public void ToggleOpeningExpanded(Guid openingId)
    {
        var opening = Data.Openings.FirstOrDefault(o => o.Id == openingId);
        if (opening == null) return;
        opening.IsExpanded = !opening.IsExpanded;
        SaveAsync();
    }

    public void ChangeOpeningTotalChests(Guid openingId, int delta)
    {
        var opening = Data.Openings.FirstOrDefault(o => o.Id == openingId);
        if (opening == null) return;
        opening.TotalChests = Math.Max(0, opening.TotalChests + delta);
        SaveAsync();
    }

    public void SetOpeningTotalChests(Guid openingId, int value)
    {
        var opening = Data.Openings.FirstOrDefault(o => o.Id == openingId);
        if (opening == null) return;
        opening.TotalChests = Math.Max(0, value);
        SaveAsync();
    }

    public void ChangeChestDrop(Guid openingId, ChestType chestType, bool isWhite, int delta)
    {
        var opening = Data.Openings.FirstOrDefault(o => o.Id == openingId);
        if (opening == null || !opening.Chests.ContainsKey(chestType)) return;

        var stats = opening.Chests[chestType];
        if (isWhite)
            stats.Whites = Math.Max(0, stats.Whites + delta);
        else
            stats.STs = Math.Max(0, stats.STs + delta);

        SaveAsync();
    }

    private int _notifyPending;

    // Subskrybenci NIGDY nie są wołani synchronicznie z wątku, który właśnie zmienia stan:
    // Photino renderuje przez window.Invoke, które blokuje wołającego do końca renderu na wątku UI,
    // a render czyta stan pod _stateLock - wołanie tego pod lockiem = deadlock.
    // Powiadomienia są też zlewane (coalescing), więc burza zmian daje jeden render.
    private void NotifyStateChanged()
    {
        if (Interlocked.Exchange(ref _notifyPending, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(100).ConfigureAwait(false);
            Interlocked.Exchange(ref _notifyPending, 0);

            try
            {
                OnStateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"OnStateChanged failed: {ex.Message}");
            }
        });
    }

    // Użycie: using var guard = LockState(); na początku metody dotykającej stanu.
    // Monitor jest reentrantny, więc zagnieżdżone wywołania są bezpieczne.
    private StateLockScope LockState() => new(_stateLock);

    private readonly struct StateLockScope : IDisposable
    {
        private readonly object _gate;

        public StateLockScope(object gate)
        {
            _gate = gate;
            Monitor.Enter(gate);
        }

        public void Dispose() => Monitor.Exit(_gate);
    }

    public void SaveAsync()
    {
        Interlocked.Exchange(ref _saveRequested, 1);
        if (Interlocked.CompareExchange(ref _saveWorkerActive, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (Volatile.Read(ref _saveRequested) == 1)
                {
                    await Task.Delay(500);
                    Interlocked.Exchange(ref _saveRequested, 0);

                    try
                    {
                        SaveToSqlite();
                    }
                    catch (Exception ex)
                    {
                        // np. kolekcja zmodyfikowana w trakcie snapshotu - ponów
                        System.Diagnostics.Debug.WriteLine($"SaveToSqlite failed: {ex.Message}");
                        Interlocked.Exchange(ref _saveRequested, 1);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _saveWorkerActive, 0);
                if (Volatile.Read(ref _saveRequested) == 1)
                    SaveAsync();
            }
        });
    }

        private readonly object _dbWriteLock = new();

        private void SaveToSqlite()
    {
        List<CharacterSession> characters;
        List<DungeonMarkQuest> quests;
        List<OpeningSession> openings;
        List<LootDropRecord> loot;
        List<DungeonRunRecord> runs;
        List<CombatSessionRecord> combat;
        List<WishlistTarget> wishlist;
        string activeCharacterId;
        string linkedAccountName;
        string currentSeasonTag;
        bool seasonTagsMigrated;
        bool legacyCountersRestored;
        int accountStars;
        int accountGold;
        string equipMetaJson;
        string dreamMetaJson;

        // Krótki lock: tylko migawka stanu. Postacie kopiowane głęboko (sniffer zmienia ich słowniki),
        // reszta to listy referencji - zmiana rekordu w trakcie zapisu wywoła kolejny SaveAsync.
        lock (_stateLock)
        {
            characters = Data.ActiveCharacters.Concat(Data.Graveyard).Select(c => c.CloneForSave()).ToList();
            quests = Data.ActiveQuests.ToList();
            openings = Data.Openings.ToList();
            loot = Data.LootHistory.ToList();
            runs = Data.DungeonRuns.ToList();
            combat = Data.CombatHistory.ToList();
            wishlist = Data.Wishlist.ToList();
            activeCharacterId = Data.ActiveCharacterId.ToString();
            linkedAccountName = LinkedAccountName;
            currentSeasonTag = CurrentSeasonTag;
            seasonTagsMigrated = _seasonTagsMigrated;
            legacyCountersRestored = _legacyCountersRestored;
            accountStars = AccountStars;
            accountGold = AccountGold;

            var equipMeta = new Dictionary<string, CharacterEquipMetaDto>();
            foreach (var ch in characters)
            {
                if (ch.EquipmentRarities.Any(r => r > 0) || ch.EquipmentEnchants.Any(e => !string.IsNullOrEmpty(e)))
                    equipMeta[ch.Id.ToString()] = new CharacterEquipMetaDto(ch.EquipmentRarities, ch.EquipmentEnchants);
            }
            equipMetaJson = equipMeta.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(equipMeta) : string.Empty;

            var itemFolders = new Dictionary<string, string>();
            foreach (var w in wishlist)
            {
                if (!string.IsNullOrWhiteSpace(w.FolderName) && !string.Equals(w.FolderName, DefaultDreamSetFolder, StringComparison.OrdinalIgnoreCase))
                    itemFolders[w.Id.ToString()] = w.FolderName;
            }
            dreamMetaJson = (DreamSetFolders.Count > 1 || itemFolders.Count > 0 || ActiveDreamSetFolder != DefaultDreamSetFolder)
                ? System.Text.Json.JsonSerializer.Serialize(new DreamSetMetaDto(ActiveDreamSetFolder, DreamSetFolders.ToList(), itemFolders))
                : string.Empty;
        }

        // Zapisy do bazy wykluczają się wzajemnie (SaveAsync, Backup, Import), ale nie blokują renderu
        lock (_dbWriteLock)
        {
            using var db = new TrackerDbContext(_dbFilePath);
            using var tx = db.Database.BeginTransaction();

            db.Characters.ExecuteDelete();
            db.Quests.ExecuteDelete();
            db.Openings.ExecuteDelete();
            db.LootHistory.ExecuteDelete();
            db.DungeonRuns.ExecuteDelete();
            db.CombatSessions.ExecuteDelete();
            db.WishlistTargets.ExecuteDelete();
            db.Settings.ExecuteDelete();

            db.Characters.AddRange(characters);
            db.Quests.AddRange(quests);
            db.Openings.AddRange(openings);
            db.LootHistory.AddRange(loot);
            db.DungeonRuns.AddRange(runs);
            db.CombatSessions.AddRange(combat);
            db.WishlistTargets.AddRange(wishlist);

            db.Settings.Add(new AppSetting { Key = "ActiveCharacterId", Value = activeCharacterId });
            db.Settings.Add(new AppSetting { Key = "LinkedAccountName", Value = linkedAccountName });
            db.Settings.Add(new AppSetting { Key = "CurrentSeasonTag", Value = currentSeasonTag });
            db.Settings.Add(new AppSetting { Key = "AccountStars", Value = accountStars.ToString() });
            db.Settings.Add(new AppSetting { Key = "AccountGold", Value = accountGold.ToString() });
            if (!string.IsNullOrEmpty(equipMetaJson))
                db.Settings.Add(new AppSetting { Key = "CharacterEquipMeta", Value = equipMetaJson });
            if (!string.IsNullOrEmpty(dreamMetaJson))
                db.Settings.Add(new AppSetting { Key = "DreamSetMeta", Value = dreamMetaJson });
            if (seasonTagsMigrated)
                db.Settings.Add(new AppSetting { Key = "SeasonTagsMigrated", Value = "1" });
            if (legacyCountersRestored)
                db.Settings.Add(new AppSetting { Key = "LegacyCountersRestored", Value = "1" });

            db.SaveChanges();
            tx.Commit();
        }

        // Poza lockami (nie blokuje sniffera ani renderu): kopie zapasowe - dzienna i godzinna "latest"
        DatabaseBackup.Run(_dbFilePath);
    }

    private sealed record CharacterEquipMetaDto(int[] Rarities, string[] Enchants);
    private sealed record DreamSetMetaDto(string ActiveFolder, List<string> Folders, Dictionary<string, string> ItemFolders);
}