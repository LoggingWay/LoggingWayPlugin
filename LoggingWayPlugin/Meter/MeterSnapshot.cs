namespace LoggingWayPlugin.Meter;

public enum MeterScope
{
    // The local player, their pets count for them
    Self,
    Party,
    All,
}

public sealed record MeterCombatant
{
    public required uint ActorId { get; init; }
    public required string Name { get; init; }
    public uint JobId { get; init; }
    public bool IsLimitBreak { get; init; }
    public bool IsLocalPlayer { get; init; }
    // The local player, their party and alliance, and everyone's pets. The rest only shows in the All scope
    public bool InScope { get; init; }

    public long Damage { get; init; }
    public int Hits { get; init; }
    public int Misses { get; init; }
    public int Swings { get; init; }
    public int CritHits { get; init; }
    public int DirectHits { get; init; }
    public int CritDirectHits { get; init; }
    public long MaxHit { get; init; }
    public string MaxHitSkill { get; init; } = string.Empty;

    public long Healed { get; init; }
    public long OverHeal { get; init; }
    public int Heals { get; init; }
    public int CritHeals { get; init; }
    public long MaxHeal { get; init; }
    public string MaxHealSkill { get; init; } = string.Empty;

    public long DamageTaken { get; init; }
    public long HealsTaken { get; init; }
    public int Deaths { get; init; }
}

public sealed record MeterRow(MeterCombatant Combatant, double Dps, double Hps, double DamageShare, double HealShare);

public sealed record MeterView(IReadOnlyList<MeterRow> Rows, long Damage, long Healed, int Deaths, double Dps, double Hps);

public sealed record MeterSnapshot(
    bool HasData,
    bool Active,
    DateTime StartedAt,
    TimeSpan Duration,
    string EncounterName,
    string ZoneName,
    IReadOnlyList<MeterCombatant> Combatants,
    long UnattributedDotDamage)
{
    public static readonly MeterSnapshot Empty = new(false, false, DateTime.MinValue, TimeSpan.Zero, string.Empty, string.Empty, [], 0);

    // Shares and totals only count the combatants shown, like the overlay does for its filter
    public MeterView View(MeterScope scope)
    {
        var shown = Combatants.Where(c => scope switch
        {
            MeterScope.Self => c.IsLocalPlayer,
            MeterScope.Party => c.InScope,
            _ => true,
        }).ToList();
        var seconds = Math.Max(Duration.TotalSeconds, 1);
        var damage = shown.Sum(c => c.Damage);
        var healed = shown.Sum(c => c.Healed);
        var rows = shown
            .OrderByDescending(c => c.Damage)
            .Select(c => new MeterRow(c, c.Damage / seconds, c.Healed / seconds,
                damage > 0 ? (double)c.Damage / damage : 0,
                healed > 0 ? (double)c.Healed / healed : 0))
            .ToList();
        return new MeterView(rows, damage, healed, shown.Sum(c => c.Deaths), damage / seconds, healed / seconds);
    }
}
