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
    public const int MaxCovers = 40;
    public const int MaxPurchases = 40;

    public static GoalPlanner.Goal Configured(bool levelOnly) => levelOnly
        ? new(0, LevelOnly: true)
        : new(C.ChocoboRacing.GoalColour, RequirePerfect: C.ChocoboRacing.GoalRequirePerfect);

    public static bool RaceOnly(GoalPlanner.Goal target, GoalPlanner.Adult? own) =>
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
        if (RaceOnly(target, own)) return own == null ? Text("NoRacer") : null;
        if (!RaceChocobo.AreBagsLoaded) return Text("Unknown");
        if (!RaceChocobo.CanCover) return RaceChocobo.UnlockCoveringText;
        if (!MappingTheRealm.IsInstalled) return Text("Nav");
        if (C.ChocoboRacing.GoalBuyLimit > 0 && PermitPrice() == 0) return Text("Price");
        return null;
    }

    public static string Text(string key) => GamesStrings.ResourceManager.GetString("Goal" + key, GamesStrings.Culture) ?? key;

    public static void Begin(GoalPlanner.Goal target, GoalPlanner.Adult? shown, bool allowCurrent)
    {
        var own = RaceChocobo.ReadAdult();
        if (Blocker(target, own) != null || (own == null) != (shown == null) ||
            own != null && (!GoalPlanner.Same(own.Stock, shown!.Stock) || own.ActualMask != shown.ActualMask)) return;
        var justRace = RaceOnly(target, own);
        if (!justRace && own != null && !allowCurrent) return;
        var cfg = C.ChocoboRacing;
        owner = Svc.PlayerState.ContentId;
        goal = target;
        canRetire = !justRace && (own == null || allowCurrent);
        expectedRacer = own?.Stock;
        CoversLeft = justRace ? 0 : Math.Clamp(cfg.GoalCoverLimit, 1, MaxCovers);
        PurchasesLeft = justRace ? 0 : Math.Clamp(cfg.GoalBuyLimit, 0, MaxPurchases);
        priceCap = PurchasesLeft > 0 ? PermitPrice() : 0;
        SpentGil = SpentMgp = pendingCost = 0;
        Notice = "";
        BreedingRun.StartGoal();
    }

    public static int RequiredSlots(BreedingStep step) =>
        GoalPlanner.SlotsNeeded(step, afterRetirement, expectedRacer != null);

    public static void End()
    {
        Current = null;
        owner = 0;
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
        var justRace = RaceOnly(goal, own);
        if (!justRace && (!RaceChocobo.CanCover || !RaceChocobo.AreBagsLoaded || !MappingTheRealm.IsInstalled))
            return Halt("Unknown");
        if (!justRace) RaceChocobo.RefreshForms();
        var forms = justRace ? Array.Empty<BreedingForm>() : RaceChocobo.GetForms();
        var board = GoalPlanner.Assess(forms, goal);
        var choice = GoalPlanner.Next(own, forms, board, goal, DateTime.Now, CoversLeft, PurchasesLeft, canRetire);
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
        RaceChocobo.RefreshForms();
        var forms = RaceChocobo.GetForms();
        var own = RaceChocobo.ReadAdult();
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
