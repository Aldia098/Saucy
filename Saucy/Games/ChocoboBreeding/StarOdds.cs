using System;
using System.Collections.Generic;
using System.Linq;

namespace Saucy.ChocoboBreeding;

// Each record is scoped to a character and a particular receipt. Only observations
// are persisted. No instructions, budgets or automation state are restored.
[Serializable]
public sealed class BreedingStarRecord
{
    public uint Receipt { get; set; }
    public long ReadyAt { get; set; }
    public double? Forecast { get; set; }
    public double? Collected { get; set; }
    public string FoalKey { get; set; } = "";
    public int? FullStats { get; set; }
}

internal static class StarOdds
{
    internal const int HistoryLimit = 10;

    // Registered is the probability of a five-trait phenotype. Carry and Success
    // answer different questions about inherited genes and the configured goal.
    public static double? Cover(BreedingForm a, BreedingForm b) =>
        GoalPlanner.Evaluate(a, b, new(0))?.Registered;

    public static double? Foal(BreedingForm f) =>
        f.Kind == FormKind.Fledgling && GoalPlanner.Valid(f) ? GoalPlanner.Registration(f) : null;

    public static double Cumulative(double p, int count) =>
        count > 0 ? 1 - Math.Pow(1 - p, count) : 0;

    internal readonly record struct Forecast(double Chance, GoalPlanner.Pair? NextPair);

    // Only the immediate action is eligible. In particular, a pair reserved for
    // after retirement is not the next action while the bird is still racing.
    internal static Forecast? ForDisplay(BreedingStep? step, IReadOnlyList<BreedingForm> forms,
        IReadOnlyList<BreedingStarRecord> history, GoalPlanner.Goal goal)
    {
        if (goal.LevelOnly || step != null && step.Kind is not
            (BreedingStepKind.Cover or BreedingStepKind.Wait or BreedingStepKind.Collect)) return null;

        BreedingForm? proof = null;
        foreach (var form in forms)
        {
            if (form.Kind != FormKind.Proof) continue;
            if (proof != null) return null;
            proof = form;
        }

        // A receipt can arrive before the runner changes from Cover to Wait.
        // Never substitute another pair's prediction for an unrecorded receipt.
        if (proof != null)
            return Find(history, proof) is { Forecast: >= 0 and <= 1 and double chance, Collected: null, FullStats: null }
                ? new Forecast(chance, null) : null;

        if (step is not { Kind: BreedingStepKind.Cover }) return null;
        var a = step.Selected;
        var b = step.Partner;
        if (a == null && b == null)
        {
            // Legacy errands identify the parent by item ID and the mate by slot.
            var parents = forms.Where(f => f.ItemId == step.FormId && GoalPlanner.CanBreed(f)).Take(2).ToArray();
            if (parents.Length != 1) return null;
            a = parents[0];
            b = forms.FirstOrDefault(f => f.ItemId == step.MateId && f.SlotKey == step.MateSlot);
        }
        if (a == null || b == null || a.SlotKey == b.SlotKey ||
            !forms.Any(f => GoalPlanner.Same(f, a)) || !forms.Any(f => GoalPlanner.Same(f, b))) return null;
        return GoalPlanner.Evaluate(a, b, goal) is { } pair ? new Forecast(pair.Registered, pair) : null;
    }

    private static string Key(BreedingForm f) =>
        $"{f.ItemId}/{f.Identity}/{f.Pedigree}/{f.Female}/{f.Colour}/{f.Ability}/{string.Concat(f.SireStars ?? [])}/{string.Concat(f.DamStars ?? [])}";

    public static BreedingForm? NewFoal(IReadOnlyList<BreedingForm> before, IReadOnlyList<BreedingForm> after)
    {
        // A bag sort can move every certificate. Subtract the old copies by their
        // contents and require a single unambiguous addition.
        var previous = before.Where(f => f.Kind == FormKind.Fledgling).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        BreedingForm? found = null;
        foreach (var group in after.Where(f => f.Kind == FormKind.Fledgling).GroupBy(Key))
        {
            previous.Remove(group.Key, out var oldCount);
            if (group.Count() == oldCount) continue;
            if (oldCount != 0 || group.Count() != 1 || found != null) return null;
            found = group.First();
        }
        return previous.Count == 0 ? found : null;
    }

    public static long ReadyTime(DateTime at) => new DateTimeOffset(at).ToUnixTimeSeconds();

    public static BreedingStarRecord? Find(IReadOnlyList<BreedingStarRecord> history, BreedingForm proof) =>
        proof.Kind != FormKind.Proof || proof.ReadyAt == default ? null :
        history.FirstOrDefault(r => r.Receipt == proof.ItemId && r.ReadyAt == ReadyTime(proof.ReadyAt));

    public static BreedingStarRecord? Remember(List<BreedingStarRecord> history, BreedingForm proof, double? forecast)
    {
        if (proof.Kind != FormKind.Proof || proof.ReadyAt == default || proof.ItemId == 0) return null;
        if (Find(history, proof) is { } known) return known;
        var record = new BreedingStarRecord { Receipt = proof.ItemId, ReadyAt = ReadyTime(proof.ReadyAt), Forecast = forecast };
        history.Insert(0, record);
        if (history.Count > HistoryLimit) history.RemoveRange(HistoryLimit, history.Count - HistoryLimit);
        return record;
    }

    public static bool Collected(List<BreedingStarRecord> history, BreedingForm proof, BreedingForm child)
    {
        if (Foal(child) is not { } chance || Remember(history, proof, null) is not { Collected: null } record)
            return false;
        record.Collected = chance;
        record.FoalKey = Key(child);
        return true;
    }

    public static BreedingStarRecord? ForChild(IReadOnlyList<BreedingStarRecord> history, BreedingForm child)
    {
        if (Foal(child) == null) return null;
        var key = Key(child);
        var matches = history.Where(r => r.FullStats == null && r.FoalKey == key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static int FullCount(int mask) => System.Numerics.BitOperations.PopCount((uint)(mask & GoalPlanner.Perfect));
}
