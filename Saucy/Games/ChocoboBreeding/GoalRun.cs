using System;
using System.Linq;
using Saucy.ChocoboRacing;
using Saucy.IPC;
using Saucy.Resources.Games;

namespace Saucy.ChocoboBreeding;

// Session-only opt-in. A reload or a character change cannot resume a paid plan.
internal static class GoalRun
{
    private static ulong owner;
    private static GoalPlanner.Goal goal;
    private static bool canRetire;
    private static int youngBefore;
    private static int retiredBefore;
    private static int matchingRetiredBefore;
    private static int matchingBoughtBefore;
    private static int permissionsBefore;
    private static BreedingForm? expectedRacer;
    private static BreedingStep? afterRetirement;
    internal static bool Active => owner != 0;
    public static bool SamePlayer => Active && Svc.PlayerState.ContentId == owner;
    public static int CoversLeft { get; private set; }
    public static int PurchasesLeft { get; private set; }
    public static string Notice { get; private set; } = "";
    internal static void SetNotice(string message) => Notice = message;
    public static GoalPlanner.Goal Target => goal;
    public static GoalPlanner.Decision? Current { get; private set; }
    public static int SpentMgp { get; private set; }
    public static int SpentGil { get; private set; }
    private static int pendingCost;
    private static int priceCap;
    private static int feedPriceCap;
    private static int feedLimit;
    public static bool Leveling { get; private set; }
    public static int[] TrainingStats { get; private set; } = [];
    public static int SessionsDone { get; private set; }
    public static int FeedSpent { get; private set; }
    public static int FeedBudget => feedPriceCap * feedLimit;
    public static int[] ConfiguredStats => GoalTraining.Stats(C.ChocoboRacing.AutoTrain == true, RaceChocobo.TrainedStats);
    public static bool TrainingOnly { get; private set; }

    public static int TrainingLimit(GoalPlanner.Adult? own, int[] stats) =>
        stats.Length == 0 ? 0 : own == null ? ChocoboBreedingPlan.MaxRank :
            GoalTraining.Limit(own.Rank, RaceChocobo.Sessions, RaceChocobo.StatPercents, stats);

    public static GoalTraining? NextTraining(int[] stats) =>
        stats.Length == 0 || !RaceChocobo.IsLoaded ? null :
            GoalTraining.Next(RaceChocobo.StatPercents, stats, RaceChocobo.Sessions);

    public const int MaxCovers = 40;
    public const int MaxPurchases = 40;

    public static GoalPlanner.Goal Configured(bool levelOnly) => levelOnly
        ? new(0, LevelOnly: true)
        : new(C.ChocoboRacing.GoalColour, RequirePerfect: C.ChocoboRacing.GoalRequirePerfect);

    public static bool KeepsRacer(GoalPlanner.Goal target, GoalPlanner.Adult? own) =>
        target.LevelOnly || own != null && GoalPlanner.Achieved(own, target);

    public static int PermitPrice() =>
        StableErrand.TryPermissionPrice(9, false, out var male) && StableErrand.TryPermissionPrice(9, true, out var female)
            ? Math.Max(male, female) : 0;

    public static string? Blocker(GoalPlanner.Goal target, GoalPlanner.Adult? own)
    {
        if (!RaceChocobo.IsLoaded || BreedingRun.IsRunning || StableErrand.IsRunning || PermissionDiscard.IsRunning ||
            ChocoboRacingSession.IsEnabled || GoldSaucerGateRunner.IsRunning || GoldSaucerGameActivity.IsAnyGamePlaying() ||
            Svc.PlayerState.ContentId == 0 || !StableErrand.CanStart) return Text("Paused");
        if (target.Colour != 0 && !RaceChocobo.FeatherColours.Any(c => c.RowId == target.Colour)) return Text("Invalid");
        if (KeepsRacer(target, own) && own == null) return Text("NoRacer");
        var stats = ConfiguredStats;
        var unitCap = StableErrand.FeedPriceLimit(stats);
        if (stats.Length > 0 && unitCap <= 0) return Text("Price");
        if (KeepsRacer(target, own))
        {
            if (NextTraining(stats) is not { Sessions: > 0 } order) return null;
            var issue = TrainingIssue(new(BreedingStepKind.Train, Number: 1, Training: order), unitCap, unitCap);
            return issue == null ? null : Text(issue);
        }
        if (!RaceChocobo.AreBagsLoaded) return Text("Unknown");
        if (!RaceChocobo.CanCover) return RaceChocobo.UnlockCoveringText;
        if (!MappingTheRealm.IsInstalled) return Text("Nav");
        if (C.ChocoboRacing.GoalBuyLimit > 0 && PermitPrice() == 0) return Text("Price");
        return null;
    }

    public static string Text(string key) => GamesStrings.ResourceManager.GetString("Goal" + key, GamesStrings.Culture) ?? key;

    public static void Begin(GoalPlanner.Goal target, GoalPlanner.Adult? shown, bool allowCurrent, bool trainingOnly = false)
    {
        var own = RaceChocobo.ReadAdult();
        if (Blocker(target, own) != null || (own == null) != (shown == null) ||
            own != null && (!GoalPlanner.Same(own.Stock, shown!.Stock) || own.ActualMask != shown.ActualMask)) return;
        var keepRacer = KeepsRacer(target, own);
        if (!keepRacer && own != null && !allowCurrent) return;
        if (trainingOnly && (!keepRacer || NextTraining(ConfiguredStats) is not { Sessions: > 0 })) return;
        Initialize(target, own, allowCurrent, trainingOnly, ConfiguredStats);
        BreedingRun.StartGoal();
    }

    // A direct pedigree run has just registered its G9. Continue with the same
    // protected leveling process as a colour match or an existing racer.
    internal static void RaiseRegisteredBird(GoalPlanner.Adult own, int[] stats) =>
        Initialize(new(0, LevelOnly: true), own, false, false, stats);

    private static void Initialize(GoalPlanner.Goal target, GoalPlanner.Adult? own,
        bool allowCurrent, bool trainingOnly, int[] stats)
    {
        var cfg = C.ChocoboRacing;
        var keepRacer = KeepsRacer(target, own);
        owner = Svc.PlayerState.ContentId;
        goal = target;
        Leveling = keepRacer;
        TrainingOnly = trainingOnly;
        TrainingStats = stats;
        feedPriceCap = StableErrand.FeedPriceLimit(TrainingStats);
        feedLimit = TrainingLimit(keepRacer ? own : null, TrainingStats);
        if (trainingOnly) feedLimit = Math.Min(feedLimit, RaceChocobo.Sessions);
        SessionsDone = FeedSpent = 0;
        canRetire = !keepRacer && (own == null || allowCurrent);
        expectedRacer = own?.Stock;
        CoversLeft = keepRacer ? 0 : Math.Clamp(cfg.GoalCoverLimit, 1, MaxCovers);
        PurchasesLeft = keepRacer ? 0 : Math.Clamp(cfg.GoalBuyLimit, 0, MaxPurchases);
        priceCap = PurchasesLeft > 0 ? PermitPrice() : 0;
        SpentGil = SpentMgp = pendingCost = 0;
        Notice = "";
    }

    public static int RequiredSlots(BreedingStep step) =>
        GoalPlanner.SlotsNeeded(step, afterRetirement, expectedRacer != null);

    public static void End()
    {
        Current = null;
        owner = 0;
        Leveling = TrainingOnly = false;
        TrainingStats = [];
        expectedRacer = null;
        afterRetirement = null;
        canRetire = false;
    }

    // If the character, goal, or current bird changed outside the run, do not retire a different bird.
    public static bool MatchesActive(BreedingForm? selected)
    {
        var own = RaceChocobo.ReadAdult();
        return SamePlayer && canRetire && selected != null && own != null && expectedRacer != null &&
            GoalPlanner.Same(selected, own.Stock) && GoalPlanner.Same(expectedRacer, own.Stock) &&
            own.Rank >= 40 && own.ActualMask >= 0 && !GoalPlanner.Achieved(own, goal) &&
            GoalPlanner.CanFollow(afterRetirement, RaceChocobo.CheckSlot) && CanFundFollowUp();
    }

    private static string? TrainingIssue(BreedingStep step, int unitCap, int remaining)
    {
        if (!RaceChocobo.AreBagsLoaded) return "Unknown";
        if (!StableErrand.TryGetCost(step, out var cost)) return "Price";
        var issue = GoalTraining.PurchaseBlocker(cost, unitCap, remaining,
            cost == 0 || RaceChocobo.HasSpace(), cost == 0 || StableErrand.CanAfford(step, cost));
        if (issue != null) return issue;
        return !MappingTheRealm.IsInstalled && (cost > 0 || !StableErrand.IsAtTrainer) ? "Nav" : null;
    }

    private static bool SameRacer(GoalPlanner.Adult? own) =>
        SamePlayer && Leveling && own != null && expectedRacer != null &&
        GoalPlanner.Same(expectedRacer, own.Stock) && GoalPlanner.Achieved(own, goal);

    public static bool CanTrain(BreedingStep step, uint item, bool buy)
    {
        if (Current?.Step != step || step.Training is not { Sessions: > 0 } order || SessionsDone >= feedLimit ||
            !SameRacer(RaceChocobo.ReadAdult()) || NextTraining(TrainingStats) != order ||
            RaceChocobo.FeedId(order.Stat) != item || !RaceChocobo.AreBagsLoaded) return false;
        if (!buy) return StableErrand.Count(item) > 0;
        var price = StableErrand.PriceOf(item);
        return StableErrand.Count(item) == 0 && price > 0 && GoalTraining.PurchaseBlocker(price, feedPriceCap,
            FeedBudget - FeedSpent, RaceChocobo.HasSpace(), StableErrand.CanAfford(step, price)) == null;
    }

    public static void RecordFeedPurchase(int price)
    {
        FeedSpent += price;
        SpentMgp += price;
    }

    public static bool CanBuy(BreedingStep step)
    {
        if (!SamePlayer || !RaceChocobo.IsLoaded || PurchasesLeft <= 0 || CoversLeft <= 0 ||
            step is not { Kind: BreedingStepKind.BuyPermission, Number: 9, Selected: { } stock } ||
            stock.Female == step.Female || !RaceChocobo.HasSpace(RequiredSlots(step))) return false;

        var own = RaceChocobo.ReadAdult();
        if ((own == null) != (expectedRacer == null) || own != null && !GoalPlanner.Same(own.Stock, expectedRacer!))
            return false;
        return stock.SlotKey == uint.MaxValue
            ? own != null && GoalPlanner.Same(stock, own.Stock)
            : RaceChocobo.CheckSlot(stock);
    }

    private static bool CanFundFollowUp()
    {
        if (afterRetirement is not { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b }) return true;
        var fee = RaceChocobo.FeeAt(Math.Max(a.Pedigree, b.Pedigree));
        return fee > 0 && StableErrand.CanAfford(afterRetirement, fee);
    }

    public static BreedingStep? Plan()
    {
        if (!SamePlayer || !RaceChocobo.IsLoaded)
            return Halt("Unknown");
        var own = RaceChocobo.ReadAdult();
        if ((own == null) != (expectedRacer == null) || own != null && !GoalPlanner.Same(own.Stock, expectedRacer!))
            return Halt("Changed");
        var keepRacer = KeepsRacer(goal, own);
        if (Leveling && !keepRacer) return Halt("Changed");
        Leveling = keepRacer;
        if (Leveling) canRetire = false;
        if (!keepRacer && (!RaceChocobo.CanCover || !RaceChocobo.AreBagsLoaded || !MappingTheRealm.IsInstalled))
            return Halt("Unknown");
        if (!keepRacer) RaceChocobo.RefreshForms();
        var forms = keepRacer ? Array.Empty<BreedingForm>() : RaceChocobo.GetForms();
        var board = GoalPlanner.Assess(forms, goal);
        var choice = GoalPlanner.Next(own, forms, board, goal, DateTime.Now, CoversLeft, PurchasesLeft, canRetire,
            keepRacer ? NextTraining(TrainingStats) : null, TrainingOnly);
        Current = choice;
        var step = choice.Step;
        afterRetirement = choice.AfterRetirement;
        Notice = Text(choice.Reason.ToString());
        if (step == null)
        {
            Svc.Chat.Print($"[Saucy] {Notice}");
            return null;
        }
        if (step.Kind == BreedingStepKind.Race) return step;
        if (step.Training != null)
        {
            if (SessionsDone >= feedLimit || !SameRacer(own)) return Halt("TrainingStopped");
            var issue = TrainingIssue(step, feedPriceCap, FeedBudget - FeedSpent);
            return issue == null ? step : Halt(issue);
        }
        if (!RaceChocobo.HasSpace(RequiredSlots(step))) return Halt("Full");
        if (step.Kind is BreedingStepKind.BuyPermission or BreedingStepKind.Cover &&
            (!StableErrand.TryGetCost(step, out pendingCost) || pendingCost <= 0 ||
                pendingCost > (step.Kind == BreedingStepKind.Cover ? RaceChocobo.FeeAt(9) : priceCap))) return Halt("Price");
        if (step.Kind == BreedingStepKind.Retire && !CanFundFollowUp()) return Halt("Funds");
        if (step.Kind == BreedingStepKind.Retire && !MatchesActive(step.Selected)) return Halt("Changed");
        if (step.Kind == BreedingStepKind.BuyPermission && (PurchasesLeft <= 0 || RaceChocobo.PermissionId(step.Number, step.Female) == 0))
            return Halt("Budget");
        if (step.Kind == BreedingStepKind.Cover && (CoversLeft <= 0 || step.Selected == null || step.Partner == null ||
            !RaceChocobo.CheckSlot(step.Selected) || !RaceChocobo.CheckSlot(step.Partner))) return Halt("Changed");
        youngBefore = forms.Count(f => f.Kind == FormKind.Fledgling);
        retiredBefore = forms.Count(f => f.Kind == FormKind.Retired);
        permissionsBefore = forms.Count(f => f.Kind == FormKind.Permission);
        if (step.Kind == BreedingStepKind.Retire && own != null)
            matchingRetiredBefore = forms.Count(f => f.Kind == FormKind.Retired && GoalPlanner.MatchesBird(own.Stock, f, goal));
        if (step.Kind == BreedingStepKind.BuyPermission)
            matchingBoughtBefore = forms.Count(f => f.ItemId == RaceChocobo.PermissionId(step.Number, step.Female));
        return step;
    }

    private static BreedingStep? Halt(string key)
    {
        Notice = Text(key);
        Svc.Chat.PrintError($"[Saucy] {Notice}");
        return null;
    }

    // Only advance when the expected inventory transition is visible. Ambiguous timeouts
    // must never launch a second paid errand.
    public static bool Complete(BreedingStep step)
    {
        if (!SamePlayer || !RaceChocobo.AreBagsLoaded || !RaceChocobo.IsLoaded) return false;
        var own = RaceChocobo.ReadAdult();
        if (step.Training is { } order)
        {
            if (!SameRacer(own) || Current?.Step != step || !StableErrand.TrainingConfirmed(order)) return false;
            SessionsDone++;
            Svc.Log.Information($"[ChocoboBreeding] Training confirmed stat={order.Stat} remaining={RaceChocobo.Sessions} sessions={SessionsDone} feedMgp={FeedSpent}");
            return true;
        }
        RaceChocobo.RefreshForms();
        var forms = RaceChocobo.GetForms();
        switch (step.Kind)
        {
            case BreedingStepKind.Register:
                if (own == null || step.Selected is not { } f || !GoalPlanner.MatchesBird(f, own.Stock, goal) ||
                    forms.Count(x => x.Kind == FormKind.Fledgling) != youngBefore - 1) return false;
                expectedRacer = own.Stock;
                return true;
            case BreedingStepKind.Retire:
                if (own != null || step.Selected is not { } previous || forms.Count(x => x.Kind == FormKind.Retired) != retiredBefore + 1 ||
                    forms.Count(x => x.Kind == FormKind.Retired && GoalPlanner.MatchesBird(previous, x, goal)) != matchingRetiredBefore + 1) return false;
                expectedRacer = null;
                return true;
            case BreedingStepKind.Cover:
                if (forms.Count(x => x.Kind == FormKind.Proof) != 1) return false;
                SpentGil += pendingCost;
                CoversLeft--;
                return true;
            case BreedingStepKind.Collect:
                return !forms.Any(x => x.Kind == FormKind.Proof) && forms.Count(x => x.Kind == FormKind.Fledgling) == youngBefore + 1;
            case BreedingStepKind.BuyPermission:
                if (forms.Count(x => x.Kind == FormKind.Permission) != permissionsBefore + 1 ||
                    forms.Count(x => x.ItemId == RaceChocobo.PermissionId(step.Number, step.Female)) != matchingBoughtBefore + 1) return false;
                SpentMgp += pendingCost;
                PurchasesLeft--;
                return true;
            default:
                return false;
        }
    }
}
