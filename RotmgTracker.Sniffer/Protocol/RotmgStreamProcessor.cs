using RotmgTrackerV1.Core.Enums;
using RotmgTrackerV1.Core.Models;
using RotmgTrackerV1.Core.Services;
using RotmgTrackerV1.Sniffer.Crypto;
using RotmgTrackerV1.Sniffer.Diagnostics;
using RotmgTrackerV1.Sniffer.Services;

namespace RotmgTrackerV1.Sniffer.Protocol;

public class RotmgStreamProcessor
{
    private sealed class TrackedMapEnemy
    {
        public EnemyMetadata Metadata { get; init; } = null!;
        public float X { get; set; }
        public float Y { get; set; }
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed class TrackedLootBag
    {
        public Guid BagInstanceId { get; init; } = Guid.NewGuid();
        public int BagObjectType { get; init; }
        public float X { get; init; }
        public float Y { get; init; }
        public Guid? CombatSessionId { get; set; }
        public bool KillHandled { get; set; }
        public DateTime SpawnedUtc { get; init; } = DateTime.UtcNow;
    }

    private sealed class KillCandidate
    {
        public int ObjectId { get; init; }
        public EnemyMetadata Meta { get; init; } = null!;
        public float X { get; init; }
        public float Y { get; init; }
        public DateTime AtUtc { get; init; } = DateTime.UtcNow;
        public bool Consumed { get; set; }
    }

    private readonly TrackerStateService _state;
    private readonly GameDataService _gameData;

    /// <summary>Optional D17 filter controlling which physical bag colors are saved to LootHistory.</summary>
    public Func<BagType, bool>? ShouldRecordBag { get; set; }

    private Rc4Cipher _serverCipher = new(Rc4Cipher.ServerToClientKeyHex);
    private Rc4Cipher _clientCipher = new(Rc4Cipher.ClientToServerKeyHex);

    private readonly List<byte> _serverBuffer = new(65536);
    private readonly List<byte> _clientBuffer = new(8192);

    private readonly TcpReorderBuffer _serverReorder = new();
    private readonly TcpReorderBuffer _clientReorder = new();
    private readonly object _streamLock = new();
    private bool _serverStreamBroken;
    private bool _clientStreamBroken;

    private int _myObjectId = -1;
    private int _currentCharId = 0;
    private DateTime _lastPlayerInvDropTime = DateTime.MinValue;

    private readonly HashSet<(int BagObjectId, int Slot, int ItemId)> _loggedBagItems = new();
    private readonly HashSet<(int Type, int Id)> _loggedUnknownContainers = new();  
    private readonly Dictionary<int, TrackedLootBag> _activeBagsOnMap = new();
    private readonly Dictionary<int, (string Name, RotmgClass Class)> _playersOnMap = new();
    private readonly Dictionary<int, TrackedMapEnemy> _enemiesOnMap = new();
    private EnemyMetadata? _lastDamagedBossOnMap;
    private const double KillBagWindowMs = 1500.0;
    private const float KillRadiusSq = 15f * 15f;
    private const int StatSeasonalId = 24;

    private readonly List<KillCandidate> _killCandidates = new();
    private (float X, float Y, DateTime AtUtc, Guid? SessionId, EnemyMetadata Meta)? _lastConfirmedKill;
    private bool _instanceKillConfirmed;
    private string? _completionDungeon;
    private string? _completionBossName;
    private int _completionPortalId;
    private string? _activeFlow;
    private double _completionGraves;
    private bool? _localSeasonal;
    
    private readonly LocalPlayerStatTracker _localStats = new();
    private RotmgClass? _localClass;
    private int _lastLoggedMaxed = -1;

    // Tryb przechwytywania (diagnostyka); null = wylaczony
    public PacketCaptureLogger? Capture { get; set; }

    public int DecodedPacketsCount { get; private set; }

    public RotmgStreamProcessor(TrackerStateService state, GameDataService gameData)
    {
        _state = state;
        _gameData = gameData;
    }

        

    public void StartFlow(string flowKey)
    {
        lock (_streamLock)
        {
            if (_activeFlow == flowKey)
                return; // ten sam SYN przyszedł drugim interfejsem

            if (_activeFlow != null)
                Capture?.Note($"TCP_STATS: flow={_activeFlow} s2c(held={_serverReorder.HeldSegments}, dup={_serverReorder.DuplicateSegments}) c2s(held={_clientReorder.HeldSegments}, dup={_clientReorder.DuplicateSegments})");

            Capture?.Note($"STREAM_RESET: flow={flowKey}");
            CommitInstanceCompletion();

            _activeFlow = flowKey;
            _serverCipher = new Rc4Cipher(Rc4Cipher.ServerToClientKeyHex);
            _clientCipher = new Rc4Cipher(Rc4Cipher.ClientToServerKeyHex);
            _serverBuffer.Clear();
            _clientBuffer.Clear();
            _serverReorder.Reset();
            _clientReorder.Reset();
            _serverStreamBroken = false;
            _clientStreamBroken = false;
            _loggedBagItems.Clear();
            _loggedUnknownContainers.Clear();
            _activeBagsOnMap.Clear();
            _playersOnMap.Clear();
            _enemiesOnMap.Clear();
            _killCandidates.Clear();
            _lastConfirmedKill = null;
            _lastDamagedBossOnMap = null;
            _localSeasonal = null;
        }
    }
    
    public void NoteSynSequence(string flowKey, bool isServerToClient, uint synSequenceNumber)
    {
        lock (_streamLock)
        {
            if (_activeFlow != flowKey) return;

            // SYN zużywa jeden numer, więc pierwszy bajt danych ma seq = ISN + 1
            var reorder = isServerToClient ? _serverReorder : _clientReorder;
            reorder.Initialize(unchecked(synSequenceNumber + 1));
        }
    }

    public void ProcessTcpPayload(byte[] payload, uint sequenceNumber, bool isServerToClient, string flowKey)
    {
        if (payload.Length == 0) return;

        lock (_streamLock)
        {
            // Dekodujemy tylko połączenie, którego SYN widzieliśmy jako ostatni.
            // Bez tego bajty starego i nowego połączenia mieszałyby się w jednym szyfrze RC4.
            if (_activeFlow == null || flowKey != _activeFlow) return;

            bool broken = isServerToClient ? _serverStreamBroken : _clientStreamBroken;
            if (broken) return;

            var reorder = isServerToClient ? _serverReorder : _clientReorder;
            var buffer = isServerToClient ? _serverBuffer : _clientBuffer;
            var cipher = isServerToClient ? _serverCipher : _clientCipher;

            // Segmenty z przyszłości czekają w buforze (reordering między interfejsami/wątkami);
            // dopiero po MaxWaitMs luka jest uznawana za utraconą.
            var chunks = reorder.Push(sequenceNumber, payload, Environment.TickCount64, out int gapBytes);

            foreach (var chunk in chunks)
            {
                buffer.AddRange(chunk);
                ProcessBuffer(buffer, cipher, isServerToClient);
            }

            if (gapBytes > 0)
            {
                Capture?.Note($"TCP_GAP: {(isServerToClient ? "S->C" : "C->S")} missing={gapBytes} bytes (po {reorder.MaxWaitMs} ms oczekiwania)");
                if (isServerToClient) _serverStreamBroken = true;
                else _clientStreamBroken = true;
            }
        }
    }

    private void ProcessBuffer(List<byte> buffer, Rc4Cipher cipher, bool isServerToClient)
    {
        while (buffer.Count >= 5)
        {
            int packetLength = (buffer[0] << 24) | (buffer[1] << 16) | (buffer[2] << 8) | buffer[3];
            byte packetId = buffer[4];

            if (packetLength is < 5 or > 500_000)
            {
                Capture?.LogBadFrame(isServerToClient, buffer.Count, buffer.GetRange(0, 5).ToArray());
                buffer.Clear();
                return;
            }

            if (buffer.Count < packetLength)
                return;

            int bodyLength = packetLength - 5;
            byte[] body = new byte[bodyLength];
            buffer.CopyTo(5, body, 0, bodyLength);
            buffer.RemoveRange(0, packetLength);

            cipher.Cipher(body.AsSpan());
            Capture?.LogFrame(isServerToClient, packetId, packetLength, body);
            DecodedPacketsCount++;

            try
            {
                if (isServerToClient)
                    HandleServerPacket(packetId, body);
                else
                    HandleClientPacket(packetId, body);
            }
            catch (Exception ex)
            {
                Capture?.Note($"PARSE_EXCEPTION: {(isServerToClient ? "S->C" : "C->S")} id={packetId}, len={packetLength}, {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // Ostatnie własne strzały (bulletId -> weaponItemId) do estymacji własnego DPS z EnemyHit
    private readonly Dictionary<ushort, int> _recentPlayerBullets = new();
    private int _localTotalAtt = 50;
    private int _localTotalDex = 50;

    private void HandleClientPacket(byte packetId, ReadOnlySpan<byte> body)
    {
        var reader = new RotmgPacketReader(body);

        switch (packetId)
        {
            case RotmgProtocolConstants.PacketLoad:
                if (reader.Remaining >= 4)
                    _currentCharId = reader.ReadInt32();
                break;

            case RotmgProtocolConstants.PacketInvDrop:
                _lastPlayerInvDropTime = DateTime.UtcNow;
                break;

            case RotmgProtocolConstants.PacketPlayerShoot:
                ParsePlayerShoot(ref reader);
                break;

            case RotmgProtocolConstants.PacketEnemyHit:
                ParseEnemyHit(ref reader);
                break;
        }
    }

    private void ParsePlayerShoot(ref RotmgPacketReader reader)
    {
        // C->S PlayerShoot (32 B body): int32 time + uint16 bulletId + uint16 containerType + ...
        if (reader.Remaining < 8) return;
        reader.Skip(4); // time
        ushort bulletId = reader.ReadUInt16();
        ushort containerType = reader.ReadUInt16();

        if (_recentPlayerBullets.Count > 512)
            _recentPlayerBullets.Clear();
        _recentPlayerBullets[bulletId] = containerType;
    }

    private void ParseEnemyHit(ref RotmgPacketReader reader)
    {
        // C->S EnemyHit (19 B body): int32 time + uint16 bulletId + int32 targetId + bool kill + WorldPos(8)
        if (reader.Remaining < 10) return;
        reader.Skip(4); // time
        ushort bulletId = reader.ReadUInt16();
        int targetId = reader.ReadInt32();

        if (!_enemiesOnMap.TryGetValue(targetId, out var enemy)) return;
        if (!enemy.Metadata.IsBoss && enemy.Metadata.MaxHp < 5000) return;

        int weaponId = _recentPlayerBullets.TryGetValue(bulletId, out int shotContainer) && shotContainer > 0
            ? shotContainer
            : (_state.ActiveCharacter.EquipmentIds is { Length: > 0 } ? _state.ActiveCharacter.EquipmentIds[0] : 0);

        if (weaponId <= 0 || !_gameData.TryGetItem(weaponId, out var weapon) || weapon.MaxDamage <= 0)
            return;

        double estDmg = DpsCalculator.CalculateSingleHitDamage(
            weapon.MinDamage,
            weapon.MaxDamage,
            _localTotalAtt,
            enemy.Metadata.Defense,
            weapon.ArmorPiercing);

        int dmgInt = (int)Math.Round(estDmg);
        if (dmgInt <= 0) return;

        string myName = !string.IsNullOrWhiteSpace(_state.LinkedAccountName)
            ? _state.LinkedAccountName
            : _state.ActiveCharacter.FormattedTitle;
        RotmgClass myClass = _localClass ?? _state.ActiveCharacter.Class;
        int myId = _myObjectId > 0 ? _myObjectId : -1;

        _state.RecordPlayerDamage(myId, myName, myClass, dmgInt, forceIsMe: true);
        if (enemy.Metadata.IsBoss)
            _lastDamagedBossOnMap = enemy.Metadata;
    }

    private void HandleServerPacket(byte packetId, ReadOnlySpan<byte> body)
    {
        var reader = new RotmgPacketReader(body);

        switch (packetId)
        {
            case RotmgProtocolConstants.PacketQuestFetchResponse:
                ParseQuestFetchResponse(ref reader);
                break;

            case RotmgProtocolConstants.PacketMapInfo:
                ParseMapInfo(ref reader, body);
                break;

            case RotmgProtocolConstants.PacketRealmScoreUpdate:
                ParseRealmScoreUpdate(ref reader);
                break;

            case RotmgProtocolConstants.PacketText:
                ParseOryxText(ref reader);
                break;

            case RotmgProtocolConstants.PacketVaultUpdate:
                ParseVaultUpdate(ref reader);
                break;

            case RotmgProtocolConstants.PacketCreateSuccess:
                if (reader.Remaining >= 8)
                {
                    _myObjectId = reader.ReadInt32();
                    _currentCharId = reader.ReadInt32();
                    _localStats.Reset(); _localClass = null; _lastLoggedMaxed = -1;
                }
                break;

            case RotmgProtocolConstants.PacketUpdate:
                ParseUpdate(ref reader, body);
                break;

            case RotmgProtocolConstants.PacketNewTick:
                ParseNewTick(ref reader);
                break;

            case RotmgProtocolConstants.PacketDamage:
                ParseDamage(ref reader);
                break;

            case RotmgProtocolConstants.PacketDeath:
                ParseDeath(ref reader);
                break;
        }
    }

    private bool _currentMapIsRealm;

    private void ParseRealmScoreUpdate(ref RotmgPacketReader reader)
    {
        if (!_currentMapIsRealm || reader.Remaining < 4) return;
        int score = reader.ReadInt32();
        if (score >= 0)
            _state.UpdateRealmScore(score);
    }

    private void ParseOryxText(ref RotmgPacketReader reader)
    {
        if (reader.Remaining < 10) return;

        string name = reader.ReadUtfString();
        reader.Skip(4 + 2 + 1); // objectId (4) + stars (2) + bubble (1)
        string recipient = reader.ReadUtfString();
        string text = reader.ReadUtfString();

        // Ignorujemy wszystkie whispery i czaty graczy — śledzimy WYŁĄCZNIE ogłoszenia Oryxa / Realmu
        if (!string.IsNullOrEmpty(recipient)) return;
        bool isOryx = name.Equals("#Oryx the Mad God", StringComparison.OrdinalIgnoreCase)
                      || name.Equals("Oryx the Mad God", StringComparison.OrdinalIgnoreCase);
        if (!isOryx || string.IsNullOrWhiteSpace(text)) return;

        // Próbujemy odczytać pierwszy obiekt JSON {"k":"...","t":{...}} (RotMG czasem skleja dwa takie same bloki)
        string trimmed = text.Trim();
        if (trimmed.StartsWith('{'))
        {
            int closeIdx = trimmed.IndexOf("}{", StringComparison.Ordinal);
            string firstJson = closeIdx > 0 ? trimmed[..(closeIdx + 1)] : trimmed;

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(firstJson);
                var root = doc.RootElement;
                string key = root.TryGetProperty("k", out var kEl) ? (kEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(key)) return;

                // Pomijamy zwykły spam o zgonach losowych graczy
                if (key.Equals("s.minion_food", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("minion", StringComparison.OrdinalIgnoreCase))
                    return;

                string killer = string.Empty;
                if (root.TryGetProperty("t", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (tEl.TryGetProperty("KILLER", out var kl) && kl.ValueKind == System.Text.Json.JsonValueKind.String)
                        killer = kl.GetString() ?? string.Empty;
                    else if (tEl.TryGetProperty("PLAYER", out var pl) && pl.ValueKind == System.Text.Json.JsonValueKind.String)
                        killer = pl.GetString() ?? string.Empty;
                }

                // Format: stringlist.<Event_Name>.new.0 / .death.0 / .killed.1
                if (key.StartsWith("stringlist.", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = key.Split('.');
                    if (parts.Length >= 3)
                    {
                        string rawBoss = parts[1];
                        string action = parts[2].ToLowerInvariant();
                        string niceBoss = FormatOryxEventName(rawBoss);

                        if (action is "new" or "spawn" or "taunt")
                        {
                            _state.RecordOryxEvent($"Oryx Event Spawned — {niceBoss}", _state.CurrentRealmName is { Length: > 0 } rn ? $"Realm {rn}" : "Realm of the Mad God", niceBoss);
                            return;
                        }
                        if (action is "death" or "killed" or "defeat")
                        {
                            string sub = string.IsNullOrEmpty(killer)
                                ? (_state.CurrentRealmName is { Length: > 0 } rn ? $"Realm {rn}" : "Realm of the Mad God")
                                : $"Defeated by {killer}";
                            _state.RecordOryxEvent($"Oryx Event Defeated — {niceBoss}", sub, niceBoss);
                            return;
                        }
                    }
                }

                // Zamknięcie Realmu / trzęsienie ziemi / Oryx Castle
                if (key.Contains("close", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("quake", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("castle", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("realm", StringComparison.OrdinalIgnoreCase))
                {
                    string label = FormatOryxEventName(key.Replace("s.", "", StringComparison.OrdinalIgnoreCase));
                    _state.RecordOryxEvent($"Oryx — {label}", _state.CurrentRealmName is { Length: > 0 } rn ? $"Realm {rn}" : _state.CurrentDungeonName);
                }
            }
            catch
            {
                // Ignoruj niepoprawny JSON
            }
            return;
        }

        // Zwykły tekst od Oryxa (np. zamknięcie realmu lub event sezonowy)
        if (trimmed.Length <= 220)
            _state.RecordOryxEvent("Oryx Announcement", trimmed);
    }

    private static string FormatOryxEventName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Realm Event";
        string cleaned = raw.Trim();
        foreach (var prefix in new[] { "LH_", "Realm_", "Event_", "New_", "S_" })
        {
            if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[prefix.Length..];
        }
        return cleaned.Replace('_', ' ').Trim();
    }

    // Akumulacja wieloczęściowego pakietu VaultUpdate (117) aż do flagi last == true
    private readonly List<VaultItemEntry> _pendingVaultItems = new();
    private int _pendingVaultSlots;

    private void ParseVaultUpdate(ref RotmgPacketReader reader)
    {
        if (reader.Remaining < 10) return;

        bool isLast = reader.ReadBool();
        for (int i = 0; i < 5; i++)
            reader.ReadCompressedInt(); // objIds: vault, material, gift, potion, spoils

        var containerIds = new int[5][];
        for (int c = 0; c < 5; c++)
        {
            int len = reader.ReadCompressedInt();
            if (len < 0 || len > 5000) return;
            var arr = new int[len];
            for (int i = 0; i < len; i++)
                arr[i] = reader.ReadCompressedInt();
            containerIds[c] = arr;
        }

        // 6x int16: vaultCost, materialCost, potionCost, potionMax, nextPotionMax, unknownShort
        if (reader.Remaining < 12) return;
        reader.Skip(12);

        // 3x UTF string: enchants for Vault (0), Gift Chest (2), Seasonal Spoils (4)
        string encVault = reader.Remaining >= 2 ? reader.ReadUtfString() : string.Empty;
        string encGift = reader.Remaining >= 2 ? reader.ReadUtfString() : string.Empty;
        string encSpoils = reader.Remaining >= 2 ? reader.ReadUtfString() : string.Empty;

        void AppendContainer(int[] ids, string sourceName, string enchantsCsv)
        {
            for (int slot = 0; slot < ids.Length; slot++)
            {
                int itemId = ids[slot];
                if (itemId <= 0) continue;

                var parsed = !string.IsNullOrEmpty(enchantsCsv)
                    ? ItemDataParser.ParseSlot(enchantsCsv, slot)
                    : null;

                _pendingVaultItems.Add(new VaultItemEntry(
                    itemId,
                    sourceName,
                    parsed?.Rarity ?? ItemRarity.Common,
                    parsed?.EnchantmentsText ?? string.Empty));
            }
        }

        _pendingVaultSlots += containerIds[0].Length;
        AppendContainer(containerIds[0], "Vault", encVault);
        AppendContainer(containerIds[1], "Material Storage", string.Empty);
        AppendContainer(containerIds[2], "Gift Chest", encGift);
        AppendContainer(containerIds[3], "Potion Storage", string.Empty);
        AppendContainer(containerIds[4], "Seasonal Spoils", encSpoils);

        if (isLast)
        {
            var finished = _pendingVaultItems.ToList();
            int slots = _pendingVaultSlots;
            _pendingVaultItems.Clear();
            _pendingVaultSlots = 0;

            Capture?.Note($"VAULT_SCAN: items={finished.Count}, slots={slots}");
            _state.UpdateVaultSnapshot(finished, slots);
        }
    }

    private static string CleanRealmDisplayName(string rawRealmName)
    {
        if (string.IsNullOrWhiteSpace(rawRealmName)) return string.Empty;
        string s = rawRealmName.Trim();
        int dot = s.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < s.Length)
            s = s[(dot + 1)..];
        return s.Equals("Nexus", StringComparison.OrdinalIgnoreCase) ? string.Empty : s;
    }

    private void ParseMapInfo(ref RotmgPacketReader reader, ReadOnlySpan<byte> rawBody)
    {
        // Wejście na nową mapę = opuszczenie poprzedniej instancji -> ewentualne zaliczenie dungeona
        CommitInstanceCompletion();

        if (reader.Remaining < 8) return;
        reader.Skip(8); // Width + Height
        string mapName = reader.ReadUtfString();
        string displayName = reader.ReadUtfString();
        string realmName = reader.ReadUtfString();

        double mapDifficultyGraves = 0;
        if (reader.Remaining >= 13)
        {
            reader.Skip(8); // Fp (uint32) + Background (int32)
            float rawDiff = reader.ReadFloat();
            if (rawDiff is >= 0.5f and <= 10.0f)
                mapDifficultyGraves = Math.Round(rawDiff, 1);
        }

        _loggedBagItems.Clear();
        _activeBagsOnMap.Clear();
        _playersOnMap.Clear();
        _enemiesOnMap.Clear();
        _killCandidates.Clear();
        _lastConfirmedKill = null;
        _lastDamagedBossOnMap = null;

        // Realm of the Mad God: białe itemy z tej mapy to Realm White (nie Regular White)
        _currentMapIsRealm =
            mapName.Contains("Realm of the Mad God", StringComparison.OrdinalIgnoreCase) ||
            displayName.Contains("Realm of the Mad God", StringComparison.OrdinalIgnoreCase);

        int initialRealmScore = 0;
        int maxRealmScore = 0;
        if (_currentMapIsRealm && rawBody.Length >= 10)
        {
            // Tail pakietu MapInfo w Realm Rework kończy się markerem 0xFFFF + int32 maxRealmScore + int32 currentRealmScore (BE)
            int tailMax = (rawBody[^8] << 24) | (rawBody[^7] << 16) | (rawBody[^6] << 8) | rawBody[^5];
            int tailCur = (rawBody[^4] << 24) | (rawBody[^3] << 16) | (rawBody[^2] << 8) | rawBody[^1];
            if (tailMax is >= 10_000 and <= 10_000_000 && tailCur >= 0 && tailCur <= tailMax * 2)
            {
                maxRealmScore = tailMax;
                initialRealmScore = tailCur;
            }
        }

        string cleanRealmName = _currentMapIsRealm ? CleanRealmDisplayName(realmName) : string.Empty;

        Capture?.Note($"MAP_INFO: Name=\"{mapName}\", Display=\"{displayName}\", RealmName=\"{realmName}\", Graves={mapDifficultyGraves}, Realm={_currentMapIsRealm}, Score={initialRealmScore}/{maxRealmScore}");

        string cleanName = !string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith('{')
            ? displayName
            : mapName;

        if (!string.IsNullOrWhiteSpace(cleanName))
        {
            double graves = _currentMapIsRealm ? 0.0 : _gameData.ResolveDungeonGraveDifficulty(cleanName, mapDifficultyGraves);
            var portal = _gameData.ResolvePortalByDungeonName(cleanName);
            _state.EnterDungeon(cleanName, graves, portal?.ObjectType ?? 0, _currentMapIsRealm, cleanRealmName, initialRealmScore, maxRealmScore);
        }
    }

    private void ParseUpdate(ref RotmgPacketReader reader, ReadOnlySpan<byte> body)
    {
        try
        {
            reader.Skip(8);        // pozycja
            reader.ReadByte();     // 0x19, stały w logu

            int tileCount = reader.ReadCompressedInt();
            reader.Skip(tileCount * 6);

            int newObjectsCount = reader.ReadCompressedInt();

            int firstObjectStart = reader.Position;
            int prevType = -1;
            int prevId = -1;
            List<StatEntry>? prevStats = null;

            for (int i = 0; i < newObjectsCount && reader.Remaining > 0; i++)
            {
                ushort objectType = reader.ReadUInt16();
                int objectId = reader.ReadCompressedInt();
                var (x, y) = reader.ReadWorldPosData();

                if (objectId < 0 || !float.IsFinite(x) || !float.IsFinite(y) || Math.Abs(x) > 5000 || Math.Abs(y) > 5000)
                {
                    // Po desyncu offset nie jest na granicy obiektu - dalsze czytanie dawaloby smieci.
                    int failPos = reader.Position;
                    int from = Math.Max(firstObjectStart, failPos - 1200);
                    int to = Math.Min(body.Length, failPos + 16);
                    string window = to > from ? Convert.ToHexString(body.Slice(from, to - from)) : string.Empty;
                    string prevStatTypes = prevStats == null ? "" : string.Join(",", prevStats.Select(s => s.StatType));

                    Capture?.Note($"UPDATE_DESYNC: object {i}/{newObjectsCount}, type=0x{objectType:X4}, bodyLen={body.Length}, failPos={failPos}, prev=(type=0x{prevType:X4}, id={prevId}, statTypes=[{prevStatTypes}]), hexFrom={from}: {window}");
                    return;
                }

                var stats = reader.ReadStatDataList();
                prevType = objectType;
                prevId = objectId;
                prevStats = stats;

                InspectObjectStatus(objectType, objectId, x, y, stats);
            }

            int dropCount = reader.ReadCompressedInt();
            for (int i = 0; i < dropCount && reader.Remaining > 0; i++)
            {
                int id = reader.ReadCompressedInt();

                if (_enemiesOnMap.TryGetValue(id, out var gone) && gone.Metadata.IsBoss)
                {
                    Capture?.Note($"BOSS_REMOVED: Id={id}, Name=\"{gone.Metadata.DisplayName}\", Category={gone.Metadata.Category}, LastPos=({gone.X:F1}, {gone.Y:F1})");
                    AddKillCandidate(id, gone);
                }

                _activeBagsOnMap.Remove(id);
                _enemiesOnMap.Remove(id);
                _playersOnMap.Remove(id);
            }
        }
        finally
        {
            ConfirmBossKills();
        }
    }

    private void ParseNewTick(ref RotmgPacketReader reader)
    {
        if (reader.Remaining < 16) return;
        reader.Skip(14);

        int statusCount = reader.ReadUInt16();
        for (int i = 0; i < statusCount && reader.Remaining > 0; i++)
        {
            int objectId = reader.ReadCompressedInt();
            var (x, y) = reader.ReadWorldPosData();
            var stats = reader.ReadStatDataList();

            if (_enemiesOnMap.TryGetValue(objectId, out var trackedEnemy))
            {
                trackedEnemy.X = x;
                trackedEnemy.Y = y;
                trackedEnemy.LastSeenUtc = DateTime.UtcNow;
            }
            else if (_activeBagsOnMap.TryGetValue(objectId, out var bagInfo))
            {
                InspectBagContents(bagInfo, objectId, stats);
            }
            else if (objectId == _myObjectId)
            {
                InspectLocalPlayerStats(stats);
            }
            
            var hpStat = stats.FirstOrDefault(s => s.StatType == 1);
            if (hpStat.IntValue > 0)
            {
                // opcjonalnie: trackedEnemy.CurrentHp = hpStat.IntValue;
            }
        }
    }
    
    private void CommitInstanceCompletion()
    {
        if (!_instanceKillConfirmed) return;

        string? name = _completionDungeon;
        string bossName = _completionBossName ?? string.Empty;
        int portalId = _completionPortalId;
        double graves = _completionGraves;
        _instanceKillConfirmed = false;
        _completionDungeon = null;
        _completionBossName = null;
        _completionPortalId = 0;

        if (string.IsNullOrWhiteSpace(name) || graves < 0.5) return;
        var portal = _gameData.ResolvePortalByDungeonName(name);
        if (portal == null) return;

        int resolvedPortalId = portal.ObjectType > 0 ? portal.ObjectType : portalId;
        _state.RecordDungeonCompletion(name, RarityScoreEngine.GraveCountToTier(graves), resolvedPortalId, bossName);
        Capture?.Note($"DUNGEON_COMPLETED: {name}, boss=\"{bossName}\", portal=0x{resolvedPortalId:X4}, graves={graves:F1}");
    }
    
    private void AddKillCandidate(int objectId, TrackedMapEnemy enemy)
    {
        if (_killCandidates.Any(k => k.ObjectId == objectId && !k.Consumed))
            return;

        // Pomocnicze encje bossów (Small Worker Bee hp=125, Oryx Cleric hp=0) nie są killem bossa
        if (enemy.Metadata.Category == "DungeonBoss" && enemy.Metadata.MaxHp < 1000)
        {
            Capture?.Note($"KILL_CANDIDATE_SKIPPED_LOW_HP: Name=\"{enemy.Metadata.DisplayName}\", Type=0x{enemy.Metadata.ObjectType:X4}, Hp={enemy.Metadata.MaxHp}");
            return;
        }

        _killCandidates.Add(new KillCandidate
        {
            ObjectId = objectId,
            Meta = enemy.Metadata,
            X = enemy.X,
            Y = enemy.Y
        });
    }
    
            private void ConfirmBossKills()
    {
        var now = DateTime.UtcNow;
        _killCandidates.RemoveAll(k => k.Consumed || (now - k.AtUtc).TotalMilliseconds > 5000);

        // 1. Worki, które pojawiły się już PO potwierdzonym killu
        if (_lastConfirmedKill is { } last && last.SessionId.HasValue)
        {
            var late = new List<Guid>();
            foreach (var bag in _activeBagsOnMap.Values)
            {
                if (bag.KillHandled) continue;

                double dt = (bag.SpawnedUtc - last.AtUtc).TotalMilliseconds;
                if (dt < 0 || dt > KillBagWindowMs) continue;

                float dx = bag.X - last.X;
                float dy = bag.Y - last.Y;
                if ((dx * dx) + (dy * dy) > KillRadiusSq) continue;

                bag.KillHandled = true;
                bag.CombatSessionId = last.SessionId;
                late.Add(bag.BagInstanceId);
            }

            if (late.Count > 0)
                _state.AttachCombatSessionToBags(late, last.SessionId.Value);
        }

        if (_killCandidates.Count == 0) return;

        // 2. Nowe kille: kandydat + worek blisko w czasie i przestrzeni (w dowolnej kolejności)
        foreach (var anchor in _killCandidates.ToList())
        {
            if (anchor.Consumed) continue;

            var bags = new List<KeyValuePair<int, TrackedLootBag>>();
            foreach (var entry in _activeBagsOnMap)
            {
                var bag = entry.Value;
                if (bag.KillHandled) continue;
                if (Math.Abs((bag.SpawnedUtc - anchor.AtUtc).TotalMilliseconds) > KillBagWindowMs) continue;

                float dx = bag.X - anchor.X;
                float dy = bag.Y - anchor.Y;
                if ((dx * dx) + (dy * dy) > KillRadiusSq) continue;

                bags.Add(entry);
            }

            if (bags.Count == 0) continue;

            var cluster = _killCandidates
                .Where(k => !k.Consumed)
                .Where(k =>
                {
                    float dx = k.X - anchor.X;
                    float dy = k.Y - anchor.Y;
                    return (dx * dx) + (dy * dy) <= KillRadiusSq;
                })
                .ToList();

            var main = cluster.OrderByDescending(k => k.Meta.MaxHp).First().Meta;
            double graves = _gameData.ResolveDungeonGraveDifficulty(_state.CurrentDungeonName, _state.CurrentDungeonGraves);

            Guid? sessionId = _state.ArchiveCurrentCombatSession(main.DisplayName, main.ObjectType, graves);
            _state.ClearDungeonDps();

            var bagIds = new List<Guid>();
            foreach (var entry in bags)
            {
                entry.Value.KillHandled = true;
                entry.Value.CombatSessionId = sessionId;
                bagIds.Add(entry.Value.BagInstanceId);
            }

            if (sessionId.HasValue)
                _state.AttachCombatSessionToBags(bagIds, sessionId.Value);

            foreach (var c in cluster)
                c.Consumed = true;

            // Ukończenie dungeonu decyduje GŁÓWNY boss klastra (największe HP). Encje pomocnicze
            // (BOSS_SPAWNED) lub mini boss obok nie mogą go wywołać (Spec Pen: Gretch/Oculon).
            // Wyjątek: w Oryx's Castle obaj bossowie (Stone Guardians i Janus) mają w XML etykietę MiniBoss.
            bool isOryxCastleBoss =
                string.Equals(_state.CurrentDungeonName, "Oryx's Castle", StringComparison.OrdinalIgnoreCase) &&
                (main.DisplayName.Contains("Stone Guardian", StringComparison.OrdinalIgnoreCase) ||
                 main.DisplayName.Contains("Janus", StringComparison.OrdinalIgnoreCase));

            if (main.Category == "DungeonBoss" || isOryxCastleBoss)
            {
                _instanceKillConfirmed = true;
                _completionDungeon = _state.CurrentDungeonName;
                _completionBossName = main.DisplayName;
                _completionPortalId = _state.CurrentDungeonPortalType;
                _completionGraves = graves;
            }

            _lastConfirmedKill = (anchor.X, anchor.Y, now, sessionId, main);

            Capture?.Note($"BOSS_KILL_CONFIRMED: Name=\"{main.DisplayName}\", Type=0x{main.ObjectType:X4}, Hp={main.MaxHp}, Category={main.Category}, Bags={bags.Count}, Candidates={cluster.Count}, Session={(sessionId.HasValue ? "yes" : "no-dps")}");
        }
    }

    private void InspectObjectStatus(int objectType, int objectId, float x, float y, List<StatEntry> stats)
    {
        bool isKnownPlayerClass = _gameData.TryResolvePlayerClass(objectType, out var playerClass) ||
                                  RotmgProtocolConstants.TryGetPlayerClass(objectType, out playerClass);

        // Diagnostyka: własny obiekt gracza o nierozpoznanym typie klasy = postać nie zostanie zarejestrowana
        if (!isKnownPlayerClass && objectId == _myObjectId)
        {
            string? ownName = stats.FirstOrDefault(s => s.StatType == RotmgProtocolConstants.StatName).StringValue;
            Capture?.Note($"OWN_OBJECT_UNRESOLVED: Type=0x{objectType:X4}, Id={objectId}, Name=\"{ownName}\"");
        }

        if (isKnownPlayerClass)
        {
            string? playerName = stats.FirstOrDefault(s => s.StatType == RotmgProtocolConstants.StatName).StringValue;
            if (!string.IsNullOrWhiteSpace(playerName))
                _playersOnMap[objectId] = (playerName, playerClass);

            if (objectId == _myObjectId)
            {
                string statsSummary = string.Join(", ", stats.Select(s => $"{s.StatType}:{(string.IsNullOrEmpty(s.StringValue) ? s.IntValue : s.StringValue)}"));
                Capture?.Note($"PLAYER_STATUS: Id={objectId}, Class={playerClass}, Stats=[{statsSummary}]");

                int seasonalIdx = stats.FindIndex(s => s.StatType == StatSeasonalId);
                if (seasonalIdx >= 0)
                    _localSeasonal = stats[seasonalIdx].IntValue != 0;

                if (!string.IsNullOrWhiteSpace(playerName))
                    _state.HandleNexusPlayerDetected(playerName, playerClass, _localSeasonal, _currentCharId);

                _localClass = playerClass;
                InspectLocalPlayerStats(stats);
            }
            return;
        }

        if (_gameData.TryResolveEnemy(objectType, out var enemyMeta))
        {
            _enemiesOnMap[objectId] = new TrackedMapEnemy
            {
                Metadata = enemyMeta,
                X = x,
                Y = y,
                LastSeenUtc = DateTime.UtcNow
            };

            if (enemyMeta.IsBoss)
                Capture?.Note($"BOSS_SEEN: Type=0x{objectType:X4},Category={enemyMeta.Category}, Id={objectId}, Name=\"{enemyMeta.DisplayName}\", Pos=({x:F1}, {y:F1})");

            return;
        }

        if (RotmgProtocolConstants.IsTrackedBagContainer(objectType))
        {
            if ((DateTime.UtcNow - _lastPlayerInvDropTime).TotalSeconds < 2.0)
                return;

            if (!_activeBagsOnMap.TryGetValue(objectId, out var trackedBag))
            {
                trackedBag = new TrackedLootBag
                {
                    BagInstanceId = Guid.NewGuid(),
                    BagObjectType = objectType,
                    X = x,
                    Y = y
                };
                _activeBagsOnMap[objectId] = trackedBag;

                // Fioletowe i egg pomijamy w logu - zalałyby capture
                if (objectType is not (0x0507 or 0x0508))
                    Capture?.Note($"BAG_SPAWN: Type=0x{objectType:X4}, Id={objectId}, Pos=({x:F1}, {y:F1})");
            }

            InspectBagContents(trackedBag, objectId, stats);
        }
        else if (_loggedUnknownContainers.Add((objectType, objectId)))
        {
            // Diagnostyka: obiekt spoza graczy/wrogów/śledzonych worków, który niesie itemy w slotach 8..15
            // (worek o nieznanym typie kontenera, skrzynia). Ma wyłapać brakujący Red Bag ze Spec Pena.
            var items = stats
                .Where(s => s.StatType >= RotmgProtocolConstants.StatInventory0
                            && s.StatType <= RotmgProtocolConstants.StatInventory7
                            && s.IntValue > 0)
                .Select(s => $"0x{s.IntValue:X4}")
                .ToList();

            if (items.Count > 0)
                Capture?.Note($"UNKNOWN_CONTAINER: Type=0x{objectType:X4}, Id={objectId}, Pos=({x:F1}, {y:F1}), Items=[{string.Join(" ", items)}]");
        }
    }

    private const float BossBagRadiusSq = 4f * 4f;
    private const float MobBagRadiusSq = 8f * 8f;
    private static readonly EnemyMetadata RegularMobSource = new(0, "RegularMob", "Regular Mob", false, 0);

    private EnemyMetadata ResolveBossForBagPosition(float bagX, float bagY)
    {
        TrackedMapEnemy? bestBoss = null;
        TrackedMapEnemy? nearest = null;
        float nearestDistSq = float.MaxValue;

        foreach (var enemy in _enemiesOnMap.Values)
        {
            float dx = enemy.X - bagX;
            float dy = enemy.Y - bagY;
            float distSq = (dx * dx) + (dy * dy);

            if (enemy.Metadata.IsBoss)
            {
                // Worek bossa pojawia się na jego pozycji; boss stojący dalej to tylko "obok"
                if (distSq <= BossBagRadiusSq &&
                    (bestBoss == null || enemy.Metadata.MaxHp > bestBoss.Metadata.MaxHp))
                    bestBoss = enemy;
            }
            else if (distSq <= MobBagRadiusSq && distSq < nearestDistSq)
            {
                nearestDistSq = distSq;
                nearest = enemy;
            }
        }

        if (bestBoss != null)
            return bestBoss.Metadata;

        // Boss już zniknął z mapy, ale zabity przed chwilą obok tego worka
        if (_lastConfirmedKill is { } kill && (DateTime.UtcNow - kill.AtUtc).TotalMilliseconds <= 3000)
        {
            float dx = kill.X - bagX;
            float dy = kill.Y - bagY;
            if ((dx * dx) + (dy * dy) <= KillRadiusSq)
                return kill.Meta;
        }

        // Bez _lastDamagedBossOnMap: ostatni uderzony boss mógł być dowolnie daleko (np. bity przez innych graczy)
        return nearest?.Metadata ?? RegularMobSource;
    }
    
    private readonly HashSet<(int BagObjectId, string Signature)> _loggedBagStats = new();

    private void LogBagStats(int bagObjectId, int bagObjectType, List<StatEntry> stats)
    {
        if (Capture == null) return;
        if (_loggedBagStats.Count > 5000) _loggedBagStats.Clear();

        string signature = string.Join(" ", stats.Select(s =>
            string.IsNullOrEmpty(s.StringValue)
                ? $"{s.StatType}:{s.IntValue}:{s.Secondary}"
                : $"{s.StatType}:\"{s.StringValue}\":{s.Secondary}"));

        if (_loggedBagStats.Add((bagObjectId, signature)))
            Capture.Note($"BAG_STATS: BagId={bagObjectId}, Type=0x{bagObjectType:X4}, Stats=[{signature}]");
    }
    
    private readonly Dictionary<int, string> _bagUniqueData = new();
    private readonly Dictionary<(int BagObjectId, int Slot), (int ItemId, int EnchantCount)> _bagItemEnchants = new();

    private void InspectBagContents(TrackedLootBag trackedBag, int bagObjectId, List<StatEntry> stats)
    {
        // Fioletowe i egg: pełna zawartość trafia do historii, ale bez logów w capture (limit MaxEventLines)
        bool quiet = trackedBag.BagObjectType is 0x0507 or 0x0508;

        // Surowe staty worka (z wartością secondary) - do ustalenia, gdzie siedzi rarity/enchant
        if (!quiet)
            LogBagStats(bagObjectId, trackedBag.BagObjectType, stats);

        // Dane itemów (stat 80): zapamiętujemy ostatnią wartość worka, bo NewTick może jej nie powtarzać
        if (_bagUniqueData.Count > 2000)
        {
            _bagUniqueData.Clear();
            _bagItemEnchants.Clear();
        }

        var uniqueStat = stats.FirstOrDefault(s => s.StatType == RotmgProtocolConstants.StatUniqueData);
        if (!string.IsNullOrEmpty(uniqueStat.StringValue))
        {
            _bagUniqueData[bagObjectId] = uniqueStat.StringValue;

            // Enchanty mogły dojść po spawnie worka -> korekta rarity już zapisanych itemów
            for (int slot = 0; slot < 8; slot++)
            {
                if (!_bagItemEnchants.TryGetValue((bagObjectId, slot), out var known)) continue;

                var updated = ItemDataParser.ParseSlot(uniqueStat.StringValue, slot);
                if (updated == null || updated.EnchantIds.Count == known.EnchantCount) continue;

                _bagItemEnchants[(bagObjectId, slot)] = (known.ItemId, updated.EnchantIds.Count);
                _state.UpdateLootRarity(trackedBag.BagInstanceId, known.ItemId, updated.Rarity, updated.EnchantmentsText);
                Capture?.Note($"ITEM_DATA_CHANGED: BagId={bagObjectId}, Slot={slot}, ItemId=0x{known.ItemId:X4}, Enchants {known.EnchantCount}->{updated.EnchantIds.Count}");
            }
        }

        string uniqueData = _bagUniqueData.GetValueOrDefault(bagObjectId, string.Empty);

        // Kolor worka w historii = zawsze fizyczny kontener (XML <BagType> opisuje item, nie worek)
        BagType physicalBag = _gameData.ResolveBagType(trackedBag.BagObjectType);
        var matchedBoss = ResolveBossForBagPosition(trackedBag.X, trackedBag.Y);
        double graves = _gameData.ResolveDungeonGraveDifficulty(_state.CurrentDungeonName, _state.CurrentDungeonGraves);
        DungeonDifficultyTier tier = RarityScoreEngine.GraveCountToTier(graves);
        var portal = _gameData.ResolvePortalByDungeonName(_state.CurrentDungeonName);

        foreach (var stat in stats)
        {
            if (stat.StatType is < RotmgProtocolConstants.StatInventory0 or > RotmgProtocolConstants.StatInventory7)
                continue;

            int itemId = stat.IntValue;
            if (itemId <= 0) continue;

            int slotIndex = stat.StatType - RotmgProtocolConstants.StatInventory0;
            if (!_loggedBagItems.Add((bagObjectId, slotIndex, itemId)))
                continue;

            // Rarity itemu = liczba zajętych slotów enchantów w blobie tego slotu
            var itemData = ItemDataParser.ParseSlot(uniqueData, slotIndex);
            ItemRarity itemRarity = itemData?.Rarity ?? ItemRarity.Common;
            string enchantments = itemData?.EnchantmentsText ?? string.Empty;
            _bagItemEnchants[(bagObjectId, slotIndex)] = (itemId, itemData?.EnchantIds.Count ?? 0);

            string itemName;
            DropType effectiveQuality;
            bool isShiny = false;
            int itemTier = -1;

            if (_gameData.TryResolveMark(itemId, out var markMeta))
            {
                // Mark u Tinkerera -> aktualizacja Quest Tracker; do historii trafia jako Other
                if (!quiet)
                    Capture?.Note($"BAG_ITEM: BagId={bagObjectId}, Slot={slotIndex}, ItemId=0x{itemId:X4} (MARK: {markMeta.MarkName})");
                _state.SyncMarkPickedUp(markMeta, portal?.ObjectType ?? 0);

                itemName = markMeta.MarkName;
                effectiveQuality = DropType.Other;
            }
            else if (!_gameData.TryGetItem(itemId, out var itemMeta))
            {
                // Item spoza katalogu (kolekcja + loot-only) - zapisujemy z nazwą zastępczą
                if (!quiet)
                    Capture?.Note($"BAG_ITEM_UNKNOWN: BagId={bagObjectId}, Slot={slotIndex}, ItemId=0x{itemId:X4}");

                itemName = $"Unknown Item (0x{itemId:X4})";
                effectiveQuality = DropType.Other;
            }
            else
            {
                if (!quiet)
                    Capture?.Note($"BAG_ITEM: BagId={bagObjectId}, Slot={slotIndex}, ItemId=0x{itemId:X4} (\"{itemMeta.Name}\", Quality={itemMeta.Quality}, XmlBag={itemMeta.BagTypeId}, Container=0x{trackedBag.BagObjectType:X4}, Bag={physicalBag}, Rarity={itemRarity})");

                bool special = itemMeta.Quality is DropType.BPs or DropType.Tops or DropType.ST;
                bool qualifies = itemMeta.BagTypeId >= 6 || special;

                itemName = itemMeta.Name;
                itemTier = itemMeta.Tier;

                if (qualifies)
                {
                    effectiveQuality = itemMeta.Quality;
                    isShiny = itemMeta.IsShiny;

                    // Przedmioty z Gold Baga (XmlBag == 7: Schematic x1, Skin, Pet Skin, Tarot, Engraving, itp.)
                    // pochodzące z katalogu loot-only mają Quality == Other — zliczamy je do licznika "Gold Bag" (DropType.BPs).
                    if (effectiveQuality == DropType.Other && itemMeta.BagTypeId == 7)
                        effectiveQuality = DropType.BPs;

                    // Shiny zachowuje kategorię bazową z XML (biały -> Regular/Legendary White, ST) i dostaje flagę IsShiny;
                    // licznik Shiny liczy IsShiny, więc jeden drop zalicza się w obu kategoriach
                    if (isShiny && effectiveQuality == DropType.Shiny)
                    {
                        effectiveQuality = itemMeta.BagTypeId switch
                        {
                            6 => itemMeta.ForgeTier == "S" ? DropType.LegendaryWhite : DropType.RegularWhite,
                            8 => DropType.ST,
                            _ => DropType.Shiny
                        };
                    }

                    // Biały item wypadnięty w Realmie = Realm White (EventWhite w enumie, zapisany w bazie jako liczba),
                    // niezależnie od forge tier (decyzja 2026-11-19: Realm White nie jest Legendary White)
                    if (_currentMapIsRealm && effectiveQuality is DropType.RegularWhite or DropType.LegendaryWhite)
                        effectiveQuality = DropType.EventWhite;
                }
                else
                {
                    effectiveQuality = DropType.Other;
                }
            }

            // D17: optional physical bag filter before saving to LootHistory (boss kills & Tinkerer marks still processed above)
            if (ShouldRecordBag != null && !ShouldRecordBag(physicalBag))
                continue;

            _state.RecordLootDrop(
                itemName: itemName,
                itemId: itemId,
                bagQuality: effectiveQuality,
                dungeonName: _state.CurrentDungeonName,
                rarity: itemRarity,
                isShiny: isShiny,
                difficulty: tier,
                physicalBag: physicalBag,
                itemTier: itemTier,
                enchantments: enchantments,
                bossName: matchedBoss?.DisplayName ?? "Dungeon Boss",
                bossObjectType: matchedBoss?.ObjectType ?? 0,
                graveDifficulty: graves,
                bagObjectType: trackedBag.BagObjectType,
                dungeonPortalObjectType: portal?.ObjectType ?? 0,
                bagInstanceId: trackedBag.BagInstanceId,
                combatSessionId: trackedBag.CombatSessionId);
        }
    }

        private void InspectLocalPlayerStats(List<StatEntry> stats)
    {
        Capture?.LogLocalPlayerStats(stats);

        int baseFame = _state.ActiveCharacter.BaseFame;
        int skinId = _state.ActiveCharacter.SkinId;
        int[] equip = (int[])_state.ActiveCharacter.EquipmentIds.Clone();
        int[] equipRarities = _state.ActiveCharacter.EquipmentRarities is { Length: 4 }
            ? (int[])_state.ActiveCharacter.EquipmentRarities.Clone()
            : new int[4];
        string[] equipEnchants = _state.ActiveCharacter.EquipmentEnchants is { Length: 4 }
            ? (string[])_state.ActiveCharacter.EquipmentEnchants.Clone()
            : ["", "", "", ""];
        int? accountStars = null;
        int? accountGold = null;
        bool changed = false;

        int maxedStats = _state.ActiveCharacter.MaxedStats;
        _localStats.Apply(stats);
        if (_localClass is { } cls && _localStats.TryComputeMaxed(cls, out int computed, out var b))
        {
            if (computed != _lastLoggedMaxed)
            {
                _lastLoggedMaxed = computed;
                string inTick = string.Join(" ", stats
                    .Where(s => string.IsNullOrEmpty(s.StringValue) && (s.StatType <= 60 || (s.StatType >= 96 && s.StatType <= 112)))
                    .Select(s => $"{s.StatType}:{s.IntValue}"));
                Capture?.Note($"MAXED_RAW: {cls} computed={computed}/8 base=[HP {b.Hp}, MP {b.Mp}, ATT {b.Att}, DEF {b.Def}, SPD {b.Spd}, DEX {b.Dex}, VIT {b.Vit}, WIS {b.Wis}] inTick=[{inTick}]");
            }

            if (_localStats.TryAcceptMaxed(computed, out int accepted))
            {
                // Bazowe staty nie spadają: zapisujemy tylko wzrost względem tego, co już jest w bazie
                if (accepted > maxedStats) { maxedStats = accepted; changed = true; }
                Capture?.Note($"MAXED_STATS: {cls} accepted={accepted}/8 base=[HP {b.Hp}, MP {b.Mp}, ATT {b.Att}, DEF {b.Def}, SPD {b.Spd}, DEX {b.Dex}, VIT {b.Vit}, WIS {b.Wis}] exalt: {_localStats.ExaltBonusesText()}");
            }
        }

        foreach (var s in stats)
        {
            if (s.StatType == 20 && s.IntValue > 0) // ATT total
            {
                _localTotalAtt = s.IntValue;
                _state.UpdateLiveCombatStats(_localTotalAtt, _localTotalDex);
            }
            else if (s.StatType == 28 && s.IntValue > 0) // DEX total
            {
                _localTotalDex = s.IntValue;
                _state.UpdateLiveCombatStats(_localTotalAtt, _localTotalDex);
            }
            else if (s.StatType == RotmgProtocolConstants.StatCurrFame && s.IntValue > 0)
            {
                baseFame = s.IntValue;
                changed = true;
            }
            else if (s.StatType == RotmgProtocolConstants.StatSkinId && s.IntValue > 0)
            {
                skinId = s.IntValue;
                changed = true;
            }
            else if (s.StatType is >= RotmgProtocolConstants.StatInventory0 and <= RotmgProtocolConstants.StatInventory0 + 3)
            {
                int slot = s.StatType - RotmgProtocolConstants.StatInventory0;
                if (equip[slot] != s.IntValue)
                {
                    equip[slot] = s.IntValue;
                    if (s.IntValue <= 0)
                    {
                        equipRarities[slot] = 0;
                        equipEnchants[slot] = string.Empty;
                    }
                    changed = true;
                }
            }
            else if (s.StatType == RotmgProtocolConstants.StatStars && s.IntValue >= 0)
            {
                if (_state.AccountStars != s.IntValue)
                {
                    accountStars = s.IntValue;
                    changed = true;
                }
            }
            else if (s.StatType == RotmgProtocolConstants.StatCredits && s.IntValue >= 0)
            {
                if (_state.AccountGold != s.IntValue)
                {
                    accountGold = s.IntValue;
                    changed = true;
                }
            }
            else if (s.StatType == RotmgProtocolConstants.StatUniqueData && !string.IsNullOrEmpty(s.StringValue))
            {
                // Sloty 0..3 w stat 80 gracza odpowiadają założonemu ekwipunkowi [Weapon, Ability, Armor, Ring]
                for (int slot = 0; slot < 4; slot++)
                {
                    var parsed = ItemDataParser.ParseSlot(s.StringValue, slot);
                    int rVal = parsed != null ? (int)parsed.Rarity : 0;
                    string enchCsv = parsed?.EnchantmentsText ?? string.Empty;
                    if (equipRarities[slot] != rVal || !string.Equals(equipEnchants[slot], enchCsv, StringComparison.Ordinal))
                    {
                        equipRarities[slot] = rVal;
                        equipEnchants[slot] = enchCsv;
                        changed = true;
                    }
                }
            }
        }

        int[]? exaltBonuses = null;
        if (_localStats.TryGetExaltBonuses(out var currentExalts))
        {
            var prevExalts = _state.ActiveCharacter.ExaltBonuses;
            if (prevExalts.Length != 8 || !prevExalts.SequenceEqual(currentExalts))
            {
                exaltBonuses = currentExalts;
                changed = true;
            }
        }

        if (changed)
            _state.UpdateActiveCharacterStats(maxedStats, baseFame, equip, skinId, exaltBonuses, equipRarities, equipEnchants, accountStars, accountGold);
    }

    private void ParseDamage(ref RotmgPacketReader reader)
    {
        if (reader.Remaining < 11) return;

        int targetObjectId = reader.ReadInt32();
        int effectsCount = reader.ReadByte();
        reader.Skip(effectsCount);

        ushort damageAmount = reader.ReadUInt16();
        byte killFlags = reader.ReadByte();
        bool killedTarget = (killFlags & 0x01) != 0;
        reader.Skip(2);        // bulletId (ushort), nie 1 bajt
        int attackerObjectId = reader.ReadInt32();

        if (!_enemiesOnMap.TryGetValue(targetObjectId, out var targetEnemy) || !targetEnemy.Metadata.IsBoss)
            return;

        _lastDamagedBossOnMap = targetEnemy.Metadata;

        if (_playersOnMap.TryGetValue(attackerObjectId, out var attacker))
            _state.RecordPlayerDamage(attackerObjectId, attacker.Name, attacker.Class, damageAmount);

        // Kill z flagi Damage to tylko kandydat; potwierdza go dopiero worek w pobliżu
        if (killedTarget)
        {
            AddKillCandidate(targetObjectId, targetEnemy);
            ConfirmBossKills();
        }
    }

    private void ParseDeath(ref RotmgPacketReader reader)
    {
        string accountId = reader.ReadUtfString();
        int charId = reader.ReadCompressedInt();   // w capture: BA 03 = 442 (compressed int, nie int32)
        string killedBy = reader.ReadUtfString();

        int activeCharId = _state.ActiveCharacter.RotmgCharId;
        Capture?.Note($"DEATH: charId={charId}, currentCharId={_currentCharId}, activeCharId={activeCharId}, killedBy=\"{killedBy}\"");

        // Nie zabijaj aktywnej postaci w bazie, jesli zginela inna (np. nowy lucznik, gdy aktywny jest Knight).
        if (activeCharId > 0 && charId != activeCharId)
        {
            Capture?.Note("DEATH_IGNORED: charId martwej postaci != aktywna postac w aplikacji");
            return;
        }

        _state.KillActiveCharacter(
            string.IsNullOrWhiteSpace(killedBy) ? "Unknown Enemy" : killedBy,
            _state.CurrentDungeonName,
            _state.ActiveCharacter.BaseFame);
    }

    /// <summary>
    /// Parsuje pakiet S->C 6 (QuestFetchResponse) wysyłany przy wejściu do Daily Quest Room / otwarciu Tinkerera.
    /// Synchronizuje aktywne dzienne questy na Marki (kategorie 0..5, nieukończone, niepowtarzalne).
    /// </summary>
    private void ParseQuestFetchResponse(ref RotmgPacketReader reader)
    {
        if (reader.Remaining < 2) return;
        ushort questCount = reader.ReadUInt16();

        var syncedQuests = new List<RotmgTrackerV1.Core.Models.DungeonMarkQuest>();

        for (int i = 0; i < questCount; i++)
        {
            if (reader.Remaining < 8) break;

            _ = reader.ReadUtfString(); // quest id
            string name = reader.ReadUtfString();
            _ = reader.ReadUtfString(); // description
            _ = reader.ReadUtfString(); // expiration timestamp

            if (reader.Remaining < 10) break;
            _ = reader.ReadInt32();     // weight
            int category = reader.ReadInt32();

            ushort reqCount = reader.ReadUInt16();
            if (reader.Remaining < reqCount * 4 + 2) break;
            var reqIds = new int[reqCount];
            for (int r = 0; r < reqCount; r++)
                reqIds[r] = reader.ReadInt32();

            ushort rewCount = reader.ReadUInt16();
            if (reader.Remaining < rewCount * 4 + 3) break;
            var rewIds = new int[rewCount];
            for (int r = 0; r < rewCount; r++)
                rewIds[r] = reader.ReadInt32();

            bool completed = reader.ReadBool();
            _ = reader.ReadBool(); // itemOfChoice
            bool repeatable = reader.ReadBool();

            // Tylko aktywne dzienne questy na Marki (kat. 0..5; pomijamy kat. 6 Potion Fusion i kat. 7 Skin/Event/Rune)
            if (category is < 0 or > 5 || completed || repeatable || reqIds.Length == 0)
                continue;

            string rewardName = "Quest Chest";
            int primaryRewardId = rewIds.Length > 0 ? rewIds[0] : 0;
            if (primaryRewardId > 0 && _gameData.TryGetItem(primaryRewardId, out var rewMeta))
                rewardName = rewMeta.Name;

            foreach (var grp in reqIds.GroupBy(id => id))
            {
                if (!_gameData.TryResolveMark(grp.Key, out var markMeta))
                    continue;

                var portal = _gameData.ResolvePortalByDungeonName(markMeta.DungeonName);
                syncedQuests.Add(new RotmgTrackerV1.Core.Models.DungeonMarkQuest
                {
                    QuestTitle = string.IsNullOrWhiteSpace(name) ? $"Defeat {markMeta.BossName}" : name.Trim(),
                    DungeonName = markMeta.DungeonName,
                    MarkItemId = markMeta.ItemId,
                    MarkName = markMeta.MarkName,
                    BossName = markMeta.BossName,
                    DungeonPortalObjectType = portal?.ObjectType ?? 0,
                    RewardName = rewardName,
                    RewardItemId = primaryRewardId,
                    TargetMarks = grp.Count(),
                    IsAutoTracked = true
                });
            }
        }

        if (syncedQuests.Count > 0)
        {
            Capture?.Note($"TINKERER_QUESTS_SYNCED: totalInPacket={questCount}, activeMarkTargets={syncedQuests.Count}");
            _state.SyncTinkererDailyQuests(syncedQuests);
        }
    }
}