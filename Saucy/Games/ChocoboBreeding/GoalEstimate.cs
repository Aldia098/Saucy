using System;

namespace Saucy.ChocoboBreeding;

// Prices come from the live shop and grade sheets. A receipt is already paid.
// Never assign invented odds to the colours or genes of an unseen certificate.
internal readonly record struct GoalEstimate(int Mgp, int Gil, int MaxMgp, int MaxGil, bool Partial)
{
    // Conditional reference for a shopping step, separate from the known charge for
    // one permission. The new certificate's colour and stats are not yet available.
    internal static (int Mgp, int Gil)? PromotionReference(BreedingStep? step, int covers, int buys, int price, int fee)
    {
        if (step is not { Kind: BreedingStepKind.BuyPermission, Selected: { } stock }) return null;
        var n = Math.Max(1, 9 - stock.Pedigree);
        return n <= covers && n <= buys ? (n * price, n * fee) : null;
    }

    internal static GoalEstimate Calculate(GoalPlanner.Decision choice, GoalPlanner.Goal goal, int covers,
        int buys, int permitPrice, Func<int, int> feeAt)
    {
        if (goal.LevelOnly || choice.Reason is GoalPlanner.Reason.Finished or GoalPlanner.Reason.Level or
            GoalPlanner.Reason.Train or GoalPlanner.Reason.Trained) return default;
        covers = Math.Max(0, covers);
        buys = Math.Max(0, buys);
        var maxMgp = buys * permitPrice;
        var maxGil = covers * feeAt(9);
        var step = choice.AfterRetirement ?? choice.Step;
        if (step?.Kind == BreedingStepKind.BuyPermission)
            return new(buys > 0 ? permitPrice : 0, 0, maxMgp, maxGil, true);
        if (step is not { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b } ||
            GoalPlanner.Evaluate(a, b, goal) is not { } pair)
            return new(0, 0, maxMgp, maxGil, true);

        // Sum P(reaching attempt i) up to the first success, remaining uses or the run limit.
        var p = pair.Grade == 9 ? pair.Success : pair.Colour;
        var attempts = Math.Min(covers, p > 0 ? pair.Uses : 1);
        var expected = p > 0 ? (1 - Math.Pow(1 - p, attempts)) / p : attempts;
        var fee = feeAt(Math.Max(a.Pedigree, b.Pedigree));
        // For the generations still unseen, budget one usable G9 mate per promotion.
        var generations = Math.Min(9 - pair.Grade, Math.Min(buys, covers - (int)Math.Ceiling(expected)));
        var gil = (int)Math.Round(expected * fee) + generations * feeAt(9);
        return new(generations * permitPrice, gil, maxMgp, maxGil, pair.Grade < 9 || p < 1);
    }
}
