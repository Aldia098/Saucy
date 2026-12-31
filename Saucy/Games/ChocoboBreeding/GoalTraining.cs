using System;
using System.Collections.Generic;
using System.Linq;

namespace Saucy.ChocoboBreeding;

// One grade 3 feed per decision. Re-read the bird before committing to the next one.
internal sealed record GoalTraining(int Stat, int Percent, int Sessions)
{
    internal static int[] Stats(bool enabled, IEnumerable<int> configured)
    {
        if (!enabled) return [];
        var selected = configured.Where(i => i is >= 0 and < 5).Distinct().ToArray();
        return selected.Length == 0 ? [0, 1, 2, 3, 4] : selected;
    }

    internal static GoalTraining? Next(IReadOnlyList<int> percents, IReadOnlyCollection<int> stats, int sessions)
    {
        var stat = ChocoboBreedingPlan.NextTrainedStat(percents, stats);
        return stat < 0 ? null : new(stat, percents[stat], sessions);
    }

    internal static int Limit(int rank, int sessions, IReadOnlyList<int> percents, IReadOnlyCollection<int> stats)
    {
        var remaining = Math.Clamp(sessions + ChocoboBreedingPlan.MaxRank - rank, 0, ChocoboBreedingPlan.MaxRank);
        // This ceiling is drawn every frame. Avoid simulating all 50 future sessions.
        const int gain = ChocoboBreedingPlan.PointsPerSession;
        var capacity = 0;
        foreach (var stat in stats) capacity += Math.Max(0, 100 - percents[stat] + gain - 1) / gain;
        return Math.Min(remaining, capacity);
    }

    internal static string? PurchaseBlocker(int cost, int unitCap, int remaining, bool hasRoom, bool affordable)
    {
        if (cost == 0) return null;
        if (cost < 0 || cost > unitCap || cost > remaining) return "Price";
        if (!hasRoom) return "FeedSpace";
        return affordable ? null : "FeedFunds";
    }

    internal static StableAction NextAction(bool submitted, int feedCount) =>
        submitted ? StableAction.Done : feedCount > 0 ? StableAction.Train : StableAction.BuyFeed;

    internal bool Confirmed(int sessions, int percent, int feedBefore, int feedNow) =>
        Sessions > 0 && sessions == Sessions - 1 && percent > Percent && feedBefore > 0 && feedNow == feedBefore - 1;
}
