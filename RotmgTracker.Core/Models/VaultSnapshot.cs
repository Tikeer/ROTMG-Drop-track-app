using RotmgTrackerV1.Core.Enums;

namespace RotmgTrackerV1.Core.Models;

public sealed record VaultItemEntry(
    int ItemId,
    string Source,
    ItemRarity Rarity = ItemRarity.Common,
    string Enchantments = "");

public sealed class VaultSnapshot
{
    public DateTime? ScannedAt { get; set; }
    public int VaultSlotCount { get; set; }
    public List<VaultItemEntry> Items { get; set; } = new();
}
