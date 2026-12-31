using Dalamud.Game.ClientState.Conditions;
using ECommons.EzIpcManager;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using Saucy.ChocoboRacing;
using Saucy.IPC;
using Saucy.Resources.Chat;
using Saucy.Resources.Games;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Saucy.ChocoboBreeding;

internal static class BreedingRun
{
    private const int MaxTries = 2;
    private const long RetryAfterMs = 5000;
    private const long StepDelayMs = 500;
    private const long QuestIdleMs = 10000;
    private const int SessionsPerTrip = 10;
    private static ulong pedigreeOwner;
    private static int[] finalStats = [];

    private static readonly HashSet<BreedingStepKind> paid = [];
    private static BreedingStep? errand;
    private static int tries;
    private static int permissionsBought;
    private static int raceGoal;
    private static long waitUntil;
    private static long verifyUntil;
    private static bool mayBuyFirstForm;
    private static FledglingWait? waiting;
    private static bool triedCleanup;
    private static long questActiveAt;
    private static bool startedByGateRunner;
    private static string lastNotice = string.Empty;

    public static bool IsRunning { get; private set; }

    public static bool IsOwnedByGateRunner => IsRunning && startedByGateRunner;

    private static bool OwnsGateRunner => waiting != null && GoldSaucerGateRunner.BreedingWait == waiting;

    public static bool IsBusy => IsRunning && (errand != null || questActiveAt != 0 || PermissionDiscard.IsRunning);

    public static bool IsRetrying => IsRunning && tries > 0;

    public static bool IsStepKnown => RaceChocobo.IsLoaded && RaceChocobo.AreBagsLoaded;

    public static BreedingStep? UpcomingStep => ChocoboBreedingPlan.RunStep(RaceChocobo.GetSteps(), ShouldTrain());

    public static string Status { get; private set; } = string.Empty;

    public static bool CanStart =>
        !IsRunning && MappingTheRealm.IsInstalled && IsStepKnown &&
        (UpcomingStep != null || IsCleanupPending()) &&
        (StableErrand.CanStart || (ChocoboRacingSession.IsActive && UpcomingStep?.Kind == BreedingStepKind.Race));

    public static bool IsCleanupPending() =>
        C.ChocoboRacing.DiscardOldFormsWhenDone && !triedCleanup && IsStepKnown && UpcomingStep == null &&
        ChocoboBreedingPlan.OldForms(RaceChocobo.GetForms()).Length > 0;

    public static bool CanDiscardOldForms =>
        !IsRunning && !PermissionDiscard.IsRunning && IsStepKnown && UpcomingStep == null && !Svc.Condition[ConditionFlag.BoundByDuty56] &&
        !GoldSaucerGameActivity.IsAnyGamePlaying() && ChocoboBreedingPlan.OldForms(RaceChocobo.GetForms()).Length > 0;

    public static void DiscardOldForms() => PermissionDiscard.Start(ChocoboBreedingPlan.OldForms(RaceChocobo.GetForms()));

    public static (int Mgp, int Gil, int Manuals) EstimateCosts()
    {
        var first = RaceChocobo.BestPedigree;
        var mgp = 0;
        var gil = first == 0 ? StableErrand.PriceOf(RaceChocobo.FirstForm) : 0;
        var chocobos = 1;
        for (var pedigree = Math.Max(1, first); pedigree < ChocoboBreedingPlan.MaxPedigree; pedigree++)
        {
            mgp += StableErrand.PriceOf(RaceChocobo.PermissionId(pedigree, false)) * Math.Max(1, C.ChocoboRacing.PermissionsPerPedigree);
            gil += RaceChocobo.FeeAt(pedigree);
            chocobos++;
        }

        return (mgp, gil, chocobos * StableErrand.PriceOf(RaceChocobo.DressageManual));
    }

    public static void ForgetPayments()
    {
        paid.Clear();
        permissionsBought = 0;
        mayBuyFirstForm = true;
        triedCleanup = false;
        lastNotice = string.Empty;
    }

    public static void Start(bool byGateRunner = false)
    {
        if (!CanStart)
        {
            return;
        }

        raceGoal = 0;
        var isRacing = ChocoboRacingSession.IsActive;
        ChocoboRacingSession.DisableConflictingModules("Breeding", byGateRunner);
        if (isRacing && ChocoboBreedingPlan.RunStep(RaceChocobo.GetSteps()) is { Kind: BreedingStepKind.Race } race)
        {
            raceGoal = race.Number;
            ChocoboRacingSession.ContinueForBreedingRun(raceGoal);
        }
        else if (ChocoboRacingSession.IsEnabled)
        {
            ChocoboRacingSession.SetEnabled(false);
        }

        startedByGateRunner = byGateRunner;
        pedigreeOwner = byGateRunner ? 0 : Svc.PlayerState.ContentId;
        finalStats = byGateRunner ? [] : GoalTraining.Stats(RaceChocobo.TrainedStats.Count > 0, RaceChocobo.TrainedStats);
        if (!byGateRunner)
        {
            ForgetPayments();
        }

        errand = null;
        tries = 0;
        waitUntil = 0;
        waiting = null;
        triedCleanup = false;
        questActiveAt = 0;
        Status = string.Empty;
        IsRunning = true;
        Svc.Log.Information("[ChocoboBreeding] Automatic run started");
    }

    internal static void StartGoal()
    {
        if (!GoalRun.Active || IsRunning) return;
        ChocoboRacingSession.DisableConflictingModules("Breeding");
        ForgetPayments();
        errand = null;
        verifyUntil = 0;
        raceGoal = tries = 0;
        waitUntil = questActiveAt = 0;
        waiting = null;
        startedByGateRunner = false;
        Status = GoalRun.Text(GoalRun.Leveling ? "Preparing" : "Ready");
        IsRunning = true;
        Svc.Log.Information($"[ChocoboBreeding] Target run colour={C.ChocoboRacing.GoalColour} covers={GoalRun.CoversLeft} purchases={GoalRun.PurchasesLeft} training={GoalRun.TrainingStats.Length} feedLimit={GoalRun.FeedBudget}");
    }

    public static void Stop()
    {
        if (!IsRunning)
        {
            return;
        }

        IsRunning = false;
        GoalRun.End();
        pedigreeOwner = 0;
        finalStats = [];
        if (errand != null && StableErrand.Spent > 0)
        {
            MarkPaid(errand);
        }

        errand = null;
        raceGoal = 0;
        PermissionDiscard.Stop();
        StableErrand.Stop();
        if (OwnsGateRunner)
        {
            GoldSaucerGateRunner.Stop();
        }
        waiting = null;

        if (C.ChocoboRacing.StartedByBreedingRun)
        {
            ChocoboRacingSession.SetEnabled(false);
        }

        if (questActiveAt != 0 && Questionable.IsQuestingNow())
        {
            Questionable.Stop.TryInvoke("Saucy", out _);
        }

        questActiveAt = 0;
        Svc.Log.Information("[ChocoboBreeding] Automatic run stopped");
    }

    public static void Tick()
    {
        if (!IsRunning)
        {
            if (PermissionDiscard.IsRunning)
            {
                PermissionDiscard.Tick();
            }

            return;
        }

        if (!Svc.ClientState.IsLoggedIn || GoalRun.Active && !GoalRun.SamePlayer ||
            pedigreeOwner != 0 && Svc.PlayerState.ContentId != pedigreeOwner)
        {
            Stop();
            return;
        }

        var onCircuit = OwnsGateRunner;
        bool CircuitOwns(string module) => onCircuit && GoldSaucerGateRunner.Owns(module);
        if ((GoldSaucerGateRunner.IsRunning && !startedByGateRunner && !onCircuit) ||
            (GoalRun.Active && ChocoboRacingSession.IsEnabled && !C.ChocoboRacing.StartedByBreedingRun &&
                !CircuitOwns(ModuleNames.ChocoboRacing)))
        {
            StopWith(GoalRun.Text("StopNotice"));
            return;
        }

        if (Svc.Condition[ConditionFlag.BoundByDuty56] && !ChocoboRacingSession.IsInRace && !GoldSaucerGateRunner.IsRunning)
        {
            if (GoalRun.Active && (errand != null || StableErrand.IsRunning))
            {
                StopWith(GoalRun.Text("Changed"));
                return;
            }
            errand = null;
            StableErrand.Stop();
            Status = GamesStrings.PausedWhileYouAreInADuty;
            return;
        }

        if ((TriadRunSession.ModuleEnabled && !GoldSaucerGateRunner.IsInTournament && !CircuitOwns(ModuleNames.TripleTriad)) ||
            (Mahjong.MahjongSession.IsEnabled && !GoldSaucerGateRunner.Owns(ModuleNames.Mahjong)) ||
            (C.IsModuleEnabled(ModuleNames.FinerMiner) && !CircuitOwns(ModuleNames.FinerMiner)))
        {
            StopWith(ChatStrings.AutomaticBreedingStopped);
            return;
        }

        // The runner owns travel and games until it has finished the last round.
        // Do not inspect temporarily unloaded bags or dispatch an errand during a duty.
        if (onCircuit)
        {
            if (Environment.TickCount64 >= waitUntil)
            {
                Status = WaitStatus(waiting!);
                waitUntil = Environment.TickCount64 + 1000;
            }
            return;
        }

        if (questActiveAt != 0 && !FinishQuest())
        {
            return;
        }

        if (StableErrand.IsRunning)
        {
            Status = Loc.T(StableErrand.Status);
            return;
        }

        if (errand != null)
        {
            FinishErrand(errand);
            return;
        }

        if (PermissionDiscard.IsRunning)
        {
            PermissionDiscard.Tick();
            return;
        }

        if ((raceGoal > 0 && !FinishRacing()) || Environment.TickCount64 < waitUntil || !Player.Interactable || AutoRetainerPause.IsBlocking)
        {
            return;
        }

        waitUntil = Environment.TickCount64 + StepDelayMs;
        NextStep();
    }

    private static void FinishErrand(BreedingStep step)
    {
        if (GoalRun.Active)
        {
            // The trainer window can close before either bag or registration data arrives.
            // Poll the result only. Keep the errand occupied so a paid action cannot repeat.
            var now = Environment.TickCount64;
            if (verifyUntil == 0) verifyUntil = now + 5000;
            if (StableErrand.Result != ErrandResult.Done || now >= verifyUntil)
            {
                StopWith(GoalRun.Text(step.Training == null ? "Changed" : "TrainingStopped"));
                return;
            }
            if (now < waitUntil) return;
            waitUntil = now + 200;
            if (!RaceChocobo.IsLoaded) RaceChocobo.RequestIfMissing();
            if (!GoalRun.Complete(step)) return;
            verifyUntil = 0;
            errand = null;
            waitUntil = now + 1300;
            return;
        }
        errand = null;
        if (StableErrand.Spent > 0)
        {
            MarkPaid(step);
        }

        switch (StableErrand.Result)
        {
            case ErrandResult.Done:
                tries = 0;
                if (step.Kind == BreedingStepKind.Register)
                {
                    paid.Clear();
                    permissionsBought = 0;
                    if (pedigreeOwner != 0 && RaceChocobo.ReadAdult() is { Stock.Pedigree: ChocoboBreedingPlan.MaxPedigree } own)
                        GoalRun.RaiseRegisteredBird(own, finalStats);
                }

                if (step.Kind == BreedingStepKind.Cover && C.ChocoboRacing.DiscardLeftoverPermissions &&
                    RaceChocobo.GetForms().Any(f => f.ItemId == step.MateId && f.Kind == FormKind.Permission && f.Pedigree < step.Number))
                {
                    PermissionDiscard.Start(step.MateId);
                }

                break;
            case ErrandResult.Failed when ++tries < MaxTries:
                waitUntil = Environment.TickCount64 + RetryAfterMs;
                break;
            case ErrandResult.Failed:
                StopAt(step);
                break;
            default:
                StopWith(ChatStrings.AutomaticBreedingStopped);
                break;
        }
    }

    private static bool FinishQuest()
    {
        if (Questionable.IsQuestingNow())
        {
            questActiveAt = Environment.TickCount64;
        }

        if (Questionable.IsQuestingNow() || (!RaceChocobo.CanCover && Environment.TickCount64 - questActiveAt < QuestIdleMs))
        {
            Status = GamesStrings.QuestionableIsDoingTheQuest;
            return false;
        }

        questActiveAt = 0;
        if (!RaceChocobo.CanCover)
        {
            StopWith($"{ChatStrings.AutomaticBreedingStopped} {RaceChocobo.UnlockCoveringText}");
            return false;
        }

        return true;
    }

    private static bool FinishRacing()
    {
        if (ChocoboRacingSession.IsEnabled && C.ChocoboRacing.StartedByBreedingRun)
        {
            if (!GoalRun.Active && !ChocoboRacingSession.IsActive && IsStepKnown && UpcomingStep?.Kind == BreedingStepKind.Train)
            {
                ChocoboRacingSession.SetEnabled(false);
                raceGoal = 0;
                return true;
            }

            Status = GoalRun.Leveling ? Loc.T(ChocoboRacingSession.Status)
                : $"{Loc.Format(GamesStrings.RaceUntilRankX, raceGoal)}: {Loc.T(ChocoboRacingSession.Status)}";
            return false;
        }

        if (!RaceChocobo.IsLoaded)
        {
            RaceChocobo.RequestIfMissing();
            return false;
        }

        var reached = RaceChocobo.Progress.Rank >= raceGoal;
        raceGoal = 0;
        if (!reached)
        {
            StopWith(ChatStrings.AutomaticBreedingStopped);
        }

        return reached;
    }

    private static void NextStep()
    {
        if (!RaceChocobo.IsLoaded || !(GoalRun.Active && GoalRun.Target.LevelOnly) && !RaceChocobo.AreBagsLoaded)
        {
            if (EzThrottler.Throttle("Saucy.BreedingRun.Request", 5000))
            {
                RaceChocobo.Request();
            }

            return;
        }

        var step = GoalRun.Active ? GoalRun.Plan() : UpcomingStep;
        if (step == null)
        {
            if (GoalRun.Active)
            {
                if (pedigreeOwner == 0 || GoalRun.Current?.Reason != GoalPlanner.Reason.Finished || !IsCleanupPending())
                {
                    Stop();
                    return;
                }
                GoalRun.End();
            }
            if (IsCleanupPending())
            {
                triedCleanup = true;
                DiscardOldForms();
                return;
            }

            StopWith(ChatStrings.AutomaticBreedingDone, isError: false);
            return;
        }

        if (waiting != null && !waiting.Matches(step, RaceChocobo.GetForms()))
        {
            StopWith(GoalRun.Text("Changed"));
            return;
        }

        mayBuyFirstForm &= step.Kind == BreedingStepKind.BuyFirstForm;
        Status = GoalRun.Active && step.Kind == BreedingStepKind.BuyPermission
            ? GoalRun.Text("NeedStock") : RaceChocobo.Describe(step);
        if (step.Kind == BreedingStepKind.Wait)
        {
            if (!startedByGateRunner)
            {
                Wait(step);
            }

            return;
        }

        if (GoldSaucerGameActivity.IsAnyGamePlaying())
        {
            return;
        }

        if (step.Kind == BreedingStepKind.Race)
        {
            raceGoal = step.Number;
            if (GoalRun.Leveling) Status = GoalRun.Text("Level");
            ChocoboRacingSession.SetEnabled(true, raceGoal, startedByBreedingRun: true);
            return;
        }

        if (step.Kind == BreedingStepKind.UnlockCovering && RaceChocobo.TryStartCoveringQuest())
        {
            questActiveAt = Environment.TickCount64;
            return;
        }

        if (step.Kind == BreedingStepKind.BuyFirstForm && !mayBuyFirstForm)
        {
            StopWith(ChatStrings.AutomaticBreedingStoppedFormMissing);
            return;
        }

        if (!StableErrand.TryGetCost(step, out var cost) || (!GoalRun.Active && cost > 0 && IsPaid(step)) || !StableErrand.CanAfford(step, cost))
        {
            StopAt(step);
            return;
        }

        if (StableErrand.CanStart)
        {
            if (step.Kind == BreedingStepKind.Cover)
            {
                LogCoverChoice(step);
            }

            waiting = null;
            errand = step;
            StableErrand.Start(step, retire: true);
        }
    }

    private static bool ShouldTrain()
    {
        var sessions = RaceChocobo.TrainingPlan.Sum();
        if (sessions > 0 && RaceChocobo.Progress.Rank >= ChocoboBreedingPlan.MaxRank)
        {
            return true;
        }

        var step = new BreedingStep(BreedingStepKind.Train);
        return sessions >= SessionsPerTrip && StableErrand.TryGetCost(step, out var cost) && StableErrand.CanAfford(step, cost);
    }

    private static void Wait(BreedingStep step)
    {
        waiting ??= new FledglingWait(step);
        if (GoalRun.Active) waitUntil = Environment.TickCount64 + 5000;
        if (GoldSaucerGameActivity.IsAnyGamePlaying() || !StableErrand.CanStart)
        {
            return;
        }

        // The runner travels directly from the ranch. A trainer trip isn't a
        // purchase and must never go through the target run's payment verification.
        if (!C.ChocoboRacing.GatesWhileWaiting && !GoalRun.Active && !StableErrand.IsAtTrainer)
        {
            errand = step;
            StableErrand.GoToTrainer(step);
            return;
        }

        waiting.TryStart(C.ChocoboRacing.GatesWhileWaiting, DateTime.Now, GoldSaucerGateRunner.StartWhileWaiting);
        Status = WaitStatus(waiting);
        if (OwnsGateRunner) waitUntil = Environment.TickCount64 + 1000;
    }

    private static string WaitStatus(FledglingWait wait)
    {
        if (wait.Started == null) return RaceChocobo.Describe(wait.Step);
        var now = DateTime.Now;
        if (wait.Ready(now)) return GoalRun.Text("GateFinish");
        var activity = OwnsGateRunner ? Loc.T(GoldSaucerGateRunner.Status) :
            GoalRun.Text(wait.Started.Value ? "GateStopped" : "GateUnavailable");
        return Loc.Format(GoalRun.Text("GateWait"), (int)Math.Ceiling((wait.Step.At - now).TotalMinutes),
            wait.Step.At.ToString("HH:mm"), activity);
    }

    // Both buy the same manual, so together they may pay once per chocobo.
    private static BreedingStepKind PaymentFor(BreedingStep step) =>
        step.Kind == BreedingStepKind.UnlearnAbility ? BreedingStepKind.TeachDressage : step.Kind;

    private static void LogCoverChoice(BreedingStep step)
    {
        var forms = RaceChocobo.GetForms();
        var parent = step.Selected ?? forms.FirstOrDefault(f => f.ItemId == step.FormId);
        static string Stars(BreedingForm f) => $"sire {string.Join("", f.SireStars ?? [])} dam {string.Join("", f.DamStars ?? [])}";
        if (step.Partner != null && parent != null)
        {
            var choice = GoalPlanner.Evaluate(parent, step.Partner, GoalRun.Target);
            Svc.Log.Information($"[ChocoboBreeding] Target slots={parent.SlotKey:X}/{step.Partner.SlotKey:X} colours={parent.Colour}/{step.Partner.Colour} carry={choice?.Carry:F5} stars={choice?.Registered:F5} goal={choice?.Success:F5}");
            return;
        }
        var mates = forms.Where(f => f.ItemId == step.MateId).Select(f =>
            $"{(f.SlotKey == step.MateSlot ? "*" : "")}{f.SlotKey:X} {Stars(f)} score {(parent == null ? 0 : ChocoboBreedingPlan.GeneScore(parent, f)):0.##}");
        Svc.Log.Information($"[ChocoboBreeding] Cover {RaceChocobo.ItemName(step.FormId)} ({(parent == null ? "?" : Stars(parent))}) with {RaceChocobo.ItemName(step.MateId)} slot {step.MateSlot:X}; candidates: {string.Join("; ", mates)}");
    }

    private static void MarkPaid(BreedingStep step)
    {
        paid.Add(PaymentFor(step));
        if (step.Kind == BreedingStepKind.BuyPermission)
        {
            permissionsBought++;
        }
    }

    // The plan buys several permissions per pedigree to compare, so one purchase must not block the next.
    private static bool IsPaid(BreedingStep step) => step.Kind switch
    {
        BreedingStepKind.Train => false,
        BreedingStepKind.BuyPermission => permissionsBought >= Math.Max(1, C.ChocoboRacing.PermissionsPerPedigree),
        _ => paid.Contains(PaymentFor(step)),
    };

    private static void StopAt(BreedingStep step) =>
        StopWith(Loc.Format(ChatStrings.AutomaticBreedingStoppedAtX, RaceChocobo.Describe(step)));

    private static void StopWith(string message, bool isError = true)
    {
        if (GoalRun.Active) GoalRun.SetNotice(message);
        Stop();
        if (startedByGateRunner && message == lastNotice)
        {
            return;
        }

        lastNotice = message;
        if (isError)
        {
            Svc.Chat.PrintError(message);
        }
        else
        {
            Svc.Chat.Print(message);
        }

        if (C.PlaySound && !startedByGateRunner)
        {
            P.PlaySound();
        }
    }
}
