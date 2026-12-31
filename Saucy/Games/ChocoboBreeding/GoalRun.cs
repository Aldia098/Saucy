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
    public static bool CanBegin => RaceChocobo.IsLoaded && !BreedingRun.IsRunning && !StableErrand.IsRunning && !PermissionDiscard.IsRunning &&
        !ChocoboRacingSession.IsEnabled && !GoldSaucerGateRunner.IsRunning && !GoldSaucerGameActivity.IsAnyGamePlaying() &&
        Svc.PlayerState.ContentId != 0 && MappingTheRealm.IsInstalled && StableErrand.CanStart && RaceChocobo.AreBagsLoaded && RaceChocobo.CanCover;

    public static string Text(string key) => GamesStrings.ResourceManager.GetString("Goal" + key, GamesStrings.Culture) ?? key;

    public static void Begin(bool allowCurrent)
    {
        if (!CanBegin) return;
        RaceChocobo.RefreshForms();
        var own = RaceChocobo.ReadAdult();
        if (own != null && !allowCurrent) return;
        var cfg = C.ChocoboRacing;
        owner = Svc.PlayerState.ContentId;
        goal = new(cfg.GoalColour);
        canRetire = own == null || allowCurrent;
        expectedRacer = own?.Stock;
        CoversLeft = Math.Clamp(cfg.GoalCoverLimit, 1, 10);
        PurchasesLeft = Math.Clamp(cfg.GoalBuyLimit, 0, 40);
        Notice = "";
        BreedingRun.StartGoal();
    }

    public static void End()
    {
        owner = 0;
        expectedRacer = null;
        afterRetirement = null;
        canRetire = false;
    }

    // If the character, goal, or current bird changed outside the run, do not retire a different bird.
    public static bool MatchesActive(BreedingForm? selected)
    {
        var own = RaceChocobo.ReadAdult();
        return SamePlayer && selected != null && own != null && expectedRacer != null &&
            GoalPlanner.Same(selected, own.Stock) && GoalPlanner.Same(expectedRacer, own.Stock) &&
            own.Rank >= 40 && own.ActualMask >= 0 && !GoalPlanner.Achieved(own, goal) &&
            GoalPlanner.CanFollow(afterRetirement, RaceChocobo.CheckSlot) && CanFundFollowUp();
    }

    private static bool CanFundFollowUp()
    {
        if (afterRetirement is not { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b }) return true;
        var fee = RaceChocobo.FeeAt(Math.Max(a.Pedigree, b.Pedigree));
        return fee > 0 && StableErrand.CanAfford(afterRetirement, fee);
    }

    public static BreedingStep? Plan()
    {
        if (!SamePlayer || !RaceChocobo.CanCover || !RaceChocobo.AreBagsLoaded || !RaceChocobo.IsLoaded)
            return Halt("Unknown");
        var own = RaceChocobo.ReadAdult();
        if ((own == null) != (expectedRacer == null) || own != null && !GoalPlanner.Same(own.Stock, expectedRacer!))
            return Halt("Changed");
        RaceChocobo.RefreshForms();
        var forms = RaceChocobo.GetForms();
        var board = GoalPlanner.Assess(forms, goal);
        var choice = GoalPlanner.Next(own, forms, board, goal, DateTime.Now, CoversLeft, PurchasesLeft, canRetire);
        var step = choice.Step;
        afterRetirement = choice.AfterRetirement;
        Notice = Text(choice.Reason.ToString());
        if (step == null)
        {
            Svc.Chat.Print($"[Saucy] {Notice}");
            return null;
        }
        if (step.Kind is BreedingStepKind.BuyPermission or BreedingStepKind.Cover or BreedingStepKind.Retire or BreedingStepKind.Collect &&
            !RaceChocobo.HasSpace()) return Halt("Full");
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
                CoversLeft--;
                return true;
            case BreedingStepKind.Collect:
                return !forms.Any(x => x.Kind == FormKind.Proof) && forms.Count(x => x.Kind == FormKind.Fledgling) == youngBefore + 1;
            case BreedingStepKind.BuyPermission:
                if (forms.Count(x => x.Kind == FormKind.Permission) != permissionsBefore + 1 ||
                    forms.Count(x => x.ItemId == RaceChocobo.PermissionId(step.Number, step.Female)) != matchingBoughtBefore + 1) return false;
                PurchasesLeft--;
                return true;
            default:
                return false;
        }
    }
}
