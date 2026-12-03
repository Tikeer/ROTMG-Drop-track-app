namespace RotmgTrackerV1.Core.Services;

public sealed record DpsResult(
    double Dps,
    double AvgDamagePerHit,
    double ShotsPerSecond,
    double EffectiveDefense);

/// <summary>
/// Official RotMG weapon DPS &amp; per-hit damage formulas.
/// Used both for real-time passive own-DPS estimation (EnemyHit packets) and the Theoretical DPS Calculator.
/// </summary>
public static class DpsCalculator
{
    public static double CalculateSingleHitDamage(
        int minDamage,
        int maxDamage,
        int att,
        int targetDefense,
        bool armorPiercing = false,
        bool damaging = false,
        bool cursed = false,
        bool exposed = false,
        bool armorBroken = false)
    {
        if (maxDamage <= 0) return 0;
        double avgBase = (Math.Max(0, minDamage) + maxDamage) / 2.0;
        double attMult = (0.5 + (Math.Max(0, att) / 50.0)) * (damaging ? 1.25 : 1.0);
        double raw = avgBase * attMult;

        double effDef = armorBroken ? 0.0 : Math.Max(0.0, targetDefense - (exposed ? 20.0 : 0.0));
        double afterDef = armorPiercing ? raw : Math.Max(raw * 0.10, raw - effDef);
        return afterDef * (cursed ? 1.25 : 1.0);
    }

    public static DpsResult CalculateWeaponDps(
        ItemMetadata weapon,
        int att,
        int dex,
        int targetDefense,
        bool damaging = false,
        bool berserk = false,
        bool cursed = false,
        bool exposed = false,
        bool armorBroken = false)
    {
        if (weapon.MaxDamage <= 0)
            return new DpsResult(0, 0, 0, targetDefense);

        double effDef = armorBroken ? 0.0 : Math.Max(0.0, targetDefense - (exposed ? 20.0 : 0.0));
        double perHit = CalculateSingleHitDamage(
            weapon.MinDamage,
            weapon.MaxDamage,
            att,
            targetDefense,
            weapon.ArmorPiercing,
            damaging,
            cursed,
            exposed,
            armorBroken);

        double rof = weapon.RateOfFire > 0 ? weapon.RateOfFire : 1.0;
        double shotsPerSec = (1.5 + 6.5 * (Math.Max(0, dex) / 75.0)) * rof * (berserk ? 1.25 : 1.0);
        int projectiles = Math.Max(1, weapon.NumProjectiles);
        double dps = perHit * projectiles * shotsPerSec;

        return new DpsResult(dps, perHit, shotsPerSec, effDef);
    }

    public static List<(int Def, double Dps)> BuildDpsCurve(
        ItemMetadata weapon,
        int att,
        int dex,
        bool damaging = false,
        bool berserk = false,
        bool cursed = false,
        bool exposed = false,
        bool armorBroken = false)
    {
        var points = new List<(int Def, double Dps)>(21);
        for (int def = 0; def <= 100; def += 5)
        {
            var r = CalculateWeaponDps(weapon, att, dex, def, damaging, berserk, cursed, exposed, armorBroken);
            points.Add((def, r.Dps));
        }
        return points;
    }
}
