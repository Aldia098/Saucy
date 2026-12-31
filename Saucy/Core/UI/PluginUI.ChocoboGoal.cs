using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Saucy.ChocoboBreeding;
using Saucy.Resources.Games;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static Saucy.ChocoboBreeding.GoalRun;

namespace Saucy;

public unsafe partial class PluginUI
{
    private enum RaisingMode { Breed, OnlyRace, Pedigree }
    private static RaisingMode raisingMode;
    private static bool knownColours, approveCurrent;
    private static bool resetGoalFold = true;
    private static long previewAt;
    private static ulong previewOwner;
    private static BreedingForm? previewAdult;
    private static GoalPlanner.Decision? nextBird;
    private static int compared;
    private static readonly Vector4 HighlightBird = new(0.55f, 0.91f, 0.72f, 1f);

    private static string ColourLabel(byte id) =>
        RaceChocobo.FeatherColours.FirstOrDefault(c => c.RowId == id) is { RowId: > 0 } dye
            ? RaceChocobo.FeatherName(dye) : Text("UnknownColour");

    private static string BagLabel(BreedingForm f) => f.SlotKey == uint.MaxValue ? Text("Racer") :
        $"{Text("Bag")} {(f.SlotKey >> 16) + 1}-{(f.SlotKey & 65535) + 1:D2}";

    private static string Money(int mgp, int gil) => $"{mgp:N0} MGP   ·   {gil:N0} {Text("Gil")}";

    private static void StockLine(BreedingForm f)
    {
        var type = f.SlotKey == uint.MaxValue || f.Kind == FormKind.Fledgling ? "" :
            $"  {Text(f.Kind == FormKind.Permission ? "Permission" : "Retired")} ×{f.Capacity}";
        ImGui.TextWrapped($"{(f.Female ? "♀" : "♂")}  {ColourLabel(f.Colour)}   G{f.Pedigree}   {BagLabel(f)}{type}");
        if (ImGui.IsItemHovered() && f.SireStars != null && f.DamStars != null)
            ImGui.SetTooltip(RaceChocobo.AbilityName(f.Ability) + "\n" + string.Join("\n", Enumerable.Range(0, 5)
                .Select(i => $"{StatName(i)}   ♂ {StarText(f.SireStars[i])}   ♀ {StarText(f.DamStars[i])}")));
    }

    private static void ResetGoalPreview()
    {
        previewAt = 0;
        approveCurrent = false;
        SetNotice("");
    }

    private static void DrawGoalBreeding()
    {
        var own = RaceChocobo.ReadAdult();
        DrawRacerProgress(own);
        if (BreedingRun.IsRunning || StableErrand.IsRunning || PermissionDiscard.IsRunning)
        {
            DrawRunProgress();
            return;
        }

        if (!RaceChocobo.IsLoaded)
        {
            if (raisingMode == RaisingMode.Breed && RaceChocobo.AreBagsLoaded)
                DrawStarForecast(null, 0, RaceChocobo.GetForms(), Configured(false));
            ImGui.TextDisabled(ChocoboDataMissingText);
            return;
        }
        if (previewOwner != Svc.PlayerState.ContentId || (own == null) != (previewAdult == null) ||
            own != null && !GoalPlanner.Same(own.Stock, previewAdult!))
        {
            if (previewOwner != Svc.PlayerState.ContentId) SetNotice("");
            previewOwner = Svc.PlayerState.ContentId;
            previewAdult = own?.Stock;
            resetGoalFold = true;
            approveCurrent = false;
            previewAt = 0;
        }

        DrawGoalChoice(own);
        var pedigreeRun = raisingMode == RaisingMode.Pedigree && own?.Stock.Pedigree != ChocoboBreedingPlan.MaxPedigree;
        var levelOnly = raisingMode != RaisingMode.Breed;
        IReadOnlyList<BreedingForm> forms = !levelOnly && RaceChocobo.AreBagsLoaded ? RaceChocobo.GetForms() : [];
        var goal = Configured(levelOnly);
        var keepRacer = !pedigreeRun && KeepsRacer(goal, own);
        if (!keepRacer || own != null) DrawTrainingOptions(keepRacer ? own : null, pedigreeRun);
        if (!keepRacer)
        {
            var gates = RaceCfg.GatesWhileWaiting;
            if (Widgets.CheckRow(GamesStrings.GatesWhileWaiting, ref gates, GamesStrings.GatesWhileWaitingHelp))
            {
                RaceCfg.GatesWhileWaiting = gates;
                C.Save();
            }
        }
        if (pedigreeRun)
        {
            DrawPedigreePlan();
            if (!BreedingRun.IsRunning && !StableErrand.IsRunning && RaceChocobo.AreBagsLoaded) DrawSingleSteps();
            return;
        }
        if (!keepRacer) DrawGoalLimits();
        var covers = Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers);
        var buys = Math.Clamp(RaceCfg.GoalBuyLimit, 0, MaxPurchases);
        if (keepRacer || nextBird == null || Environment.TickCount64 >= previewAt)
        {
            previewAt = Environment.TickCount64 + 800;
            // Preview the same plan as the runner. The approval below is deliberately
            // separate, so the owner can inspect the match and costs before consenting.
            var board = GoalPlanner.Assess(keepRacer ? [] : forms, goal);
            nextBird = GoalPlanner.Next(own, forms, board, goal, DateTime.Now, covers, buys, true,
                keepRacer ? NextTraining(ConfiguredStats) : null);
            compared = board.Pairs.Count + (own == null || keepRacer ? 0 :
                forms.Count(m => GoalPlanner.Evaluate(own.Stock, m, goal) != null));
        }
        var blocker = Blocker(goal, own);
        if (blocker == null && nextBird.Step is { } planned &&
            GoalPlanner.SlotsNeeded(planned, nextBird.AfterRetirement, own != null) is > 0 and var slots &&
            !RaceChocobo.HasSpace(slots))
            blocker = $"{Text("Full")}  (≥ {slots})";
        ImGui.Separator();
        if (!string.IsNullOrEmpty(Notice) && Notice != Text(nextBird.Reason.ToString())) ImGui.TextWrapped(Notice);
        if (!keepRacer && (blocker == null || nextBird.Step?.Kind != BreedingStepKind.Cover))
            DrawStarForecast(nextBird.Step, covers, forms, goal);
        if (blocker != null) SaucyTheme.TextWarningWrapped(blocker);
        else if (keepRacer)
        {
            if (nextBird.Step == null) ImGui.TextWrapped(Text("Finished"));
            else if (nextBird.Step.Training is { } training) DrawNextFeed(training);
            else if (RaceCfg.AutoTrain != true) ImGui.TextDisabled(Text("Hint"));
            else ImGui.TextDisabled(Text(NextTraining(ConfiguredStats) != null ? "AfterRank" : "AtCap"));
        }
        else DrawRecommendation(nextBird, goal);

        if (!keepRacer && nextBird.Step != null)
        {
            DrawGoalCost(nextBird, goal, covers, buys);
            ImGui.TextWrapped(Text("Consent"));
            if (own != null) Widgets.CheckRow(Text("Approve"), ref approveCurrent);
        }
        if (keepRacer && own != null && nextBird.Step == null) return;
        var enabled = blocker == null && nextBird.Step != null && (keepRacer || own == null || approveCurrent);
        var train = keepRacer && RaceCfg.AutoTrain == true && NextTraining(ConfiguredStats) != null;
        var start = !keepRacer ? "Start" : !train ? "StartRace" :
            own?.Rank == ChocoboBreedingPlan.MaxRank ? "TrainNow" : "StartTraining";
        using (ImRaii.Disabled(!enabled))
        {
            if (Widgets.PrimaryButton($"{Text(start)}###StartGoalRun"))
            {
                Begin(goal, own, approveCurrent);
                ResetAfterStart();
            }
            if (nextBird.Step?.Training != null && own?.Rank < ChocoboBreedingPlan.MaxRank)
            {
                ImGui.SameLine();
                if (ImGui.Button($"{Text("TrainNow")}###TrainOnly"))
                {
                    Begin(goal, own, false, trainingOnly: true);
                    ResetAfterStart();
                }
            }
        }

        if (!keepRacer && !GoalRun.Active && RaceChocobo.AreBagsLoaded) DrawSingleSteps();
    }

    private static void DrawGoalChoice(GoalPlanner.Adult? own)
    {
        var goal = Configured(false);
        var breeding = raisingMode == RaisingMode.Breed;
        var matched = breeding && own != null && GoalPlanner.Achieved(own, goal);
        var colour = goal.Colour == 0 ? Text("Any") : ColourLabel(goal.Colour);
        var target = breeding ? $"G9   ·   {colour}" + (goal.RequirePerfect ? $"   ·   {Text("Foal")}" : "")
            : Text(raisingMode.ToString());
        if (matched) target += $"   ·   {Text("Confirmed")}";

        // The match only determines the initial state. The header controls all later changes.
        if (resetGoalFold)
        {
            ImGui.SetNextItemOpen(!matched);
            resetGoalFold = false;
        }
        ImGuiLayout.DrawCollapsingSection($"{Text("Target")}   ·   {target}", "RacerGoalChoice", ImGuiTreeNodeFlags.None, () =>
        {
            Widgets.ComboRow(Text("Mode"), Text(raisingMode.ToString()), () =>
            {
                foreach (var mode in new[] { RaisingMode.OnlyRace, RaisingMode.Pedigree, RaisingMode.Breed })
                {
                    if (!ImGui.Selectable(Text(mode.ToString()), mode == raisingMode)) continue;
                    raisingMode = mode;
                    ResetGoalPreview();
                }
            });
            if (raisingMode != RaisingMode.Breed) return;
            DrawFeatherChoice(RaceChocobo.AreBagsLoaded ? RaceChocobo.GetForms() : [], own);
            var perfect = RaceCfg.GoalRequirePerfect;
            if (Widgets.CheckRow(Text("Perfect"), ref perfect))
            {
                RaceCfg.GoalRequirePerfect = perfect;
                ResetGoalPreview();
                C.Save();
            }
        });
    }

    private static void ResetAfterStart()
    {
        resetGoalFold = true;
        approveCurrent = false;
        previewAt = 0;
    }

    private static void DrawRunProgress()
    {
        if (PermissionDiscard.IsRunning && !BreedingRun.IsRunning) { DrawDiscardOldForms(); return; }
        var status = Loc.T(BreedingRun.IsRunning ? BreedingRun.Status : StableErrand.Status);
        if (Leveling)
        {
            var title = TrainingOnly ? "TrainNow" : TrainingStats.Length > 0 ? "TrainRace" : "OnlyRace";
            ImGui.TextColored(HighlightBird, Text(title));
            var confirming = Current?.Step?.Training != null && StableErrand.ConfirmingTraining;
            if (confirming) ImGui.TextWrapped(Text("Verifying"));
            else if (!string.IsNullOrWhiteSpace(status)) ImGui.TextWrapped(status);
            if (TrainingStats.Length > 0)
            {
                var focus = TrainingStats.Length == 5 ? Text("Balanced") : string.Join(" · ", TrainingStats.Select(StatName));
                ImGui.TextWrapped($"{focus}   ·   {Loc.Format(Text("TrainingProgress"), SessionsDone, FeedSpent, FeedBudget)}");
                if (!confirming && RaceChocobo.IsLoaded && Current?.Step?.Training is { } order && order.Sessions == RaceChocobo.Sessions)
                    DrawNextFeed(order);
                else if (Current?.Step?.Kind == BreedingStepKind.Race && RaceChocobo.IsLoaded)
                    ImGui.TextDisabled(Text(NextTraining(TrainingStats) == null ? "AtCap" : "AfterRank"));
            }
        }
        else
        {
            if (GoalRun.Active)
                ImGui.TextColored(HighlightBird, $"{Text("Breed")}   ·   {(Target.Colour == 0 ? Text("Any") : ColourLabel(Target.Colour))}");
            ImGui.TextWrapped(status);
            if (RaceChocobo.AreBagsLoaded && !PermissionDiscard.IsRunning)
                DrawStarForecast(GoalRun.Active ? Current?.Step : StableErrand.CurrentStep, GoalRun.Active ? CoversLeft : 1,
                    RaceChocobo.GetForms(), GoalRun.Active ? Target : new(0));
            if (GoalRun.Active)
            {
                if (Current is { Step.Kind: not (BreedingStepKind.Race or BreedingStepKind.Wait) } current)
                    DrawGoalCost(current, Target, CoversLeft, PurchasesLeft, running: true);
                ImGui.TextWrapped($"{Text("Spent")}   {Money(SpentMgp, SpentGil)}");
                ImGui.TextWrapped(Loc.Format(Text("Remaining"), CoversLeft, PurchasesLeft));
            }
        }
        if (Widgets.DangerButton($"{GamesStrings.Stop}###StopGoalRun"))
        {
            if (BreedingRun.IsRunning) BreedingRun.Stop();
            else StableErrand.Stop();
            SetNotice(Text("StopNotice"));
            ResetAfterStart();
        }
    }

    private static void DrawNextFeed(GoalTraining order)
    {
        if (!RaceChocobo.AreBagsLoaded) return;
        var feed = RaceChocobo.FeedId(order.Stat);
        var source = StableErrand.Count(feed) > 0 ? Text("Owned") : Loc.Format(Text("BuyFeed"), StableErrand.PriceOf(feed));
        ImGui.TextWrapped($"{Text("Train")}   {StatName(order.Stat)}   ·   {source}");
    }

    private static void DrawTrainingOptions(GoalPlanner.Adult? finalBird, bool pedigreeRun)
    {
        var train = RaceCfg.AutoTrain ?? (pedigreeRun && RaceChocobo.TrainedStats.Count > 0);
        if (Widgets.CheckRow(Text(finalBird != null ? "AutoTrain" : "TrainFinal"), ref train))
        {
            RaceCfg.AutoTrain = train;
            ResetGoalPreview();
            C.Save();
        }
        if (!train) return;

        var stats = GoalTraining.Stats(true, RaceChocobo.TrainedStats);
        var balanced = stats.Length == 5;
        Widgets.ComboRow(Text("TrainStats"), balanced ? Text("Balanced") : string.Join(" · ", stats.Select(StatName)), () =>
        {
            if (ImGui.Selectable(Text("Balanced"), balanced))
            {
                RaceCfg.TrainRecommendedStats = true;
                ResetGoalPreview();
                C.Save();
            }
            ImGui.Separator();
            ImGui.TextDisabled(Text("PickStats"));
            for (var i = 0; i < 5; i++)
            {
                var selected = !balanced && RaceCfg.TrainedStats.Contains(i);
                if (!ImGui.Checkbox(StatName(i), ref selected)) continue;
                if (balanced) RaceCfg.TrainedStats.Clear();
                RaceCfg.TrainedStats.Remove(i);
                if (selected) RaceCfg.TrainedStats.Add(i);
                RaceCfg.TrainRecommendedStats = RaceCfg.TrainedStats.Count == 0;
                ResetGoalPreview();
                C.Save();
            }
        });

        stats = GoalTraining.Stats(true, RaceChocobo.TrainedStats);
        var price = StableErrand.FeedPriceLimit(stats);
        if (price > 0)
            ImGui.TextWrapped(Loc.Format(Text("FeedCost"), price, price * TrainingLimit(finalBird, stats)));
    }

    private static void DrawFeatherChoice(IReadOnlyList<BreedingForm> forms, GoalPlanner.Adult? own)
    {
        var selected = RaceCfg.GoalColour;
        Widgets.ComboRow(Text("Colour"), selected == 0 ? Text("Any") : ColourLabel(selected), () =>
        {
            ImGui.Checkbox($"{Text("Only")}###KnownBirdColours", ref knownColours);
            if (ImGui.Selectable($"{Text("Any")}###AnyBirdColour", selected == 0)) SetColour(0);
            foreach (var row in RaceChocobo.FeatherColours)
            {
                var have = forms.Any(f => f.Colour == row.RowId && (f.Kind == FormKind.Fledgling || GoalPlanner.CanBreed(f))) ||
                           own?.Stock.Colour == row.RowId;
                if (knownColours && !have && selected != row.RowId) continue;
                var rgb = row.Color;
                ImGui.TextColored(new Vector4((rgb >> 16 & 255) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f, 1), "●");
                ImGui.SameLine();
                var label = RaceChocobo.FeatherName(row) + (have ? $"    {Text("Owned")}" : "");
                if (ImGui.Selectable($"{label}###GoalBirdColour{row.RowId}", selected == row.RowId)) SetColour((byte)row.RowId);
            }
        });
    }

    private static void SetColour(byte id)
    {
        RaceCfg.GoalColour = id;
        ResetGoalPreview();
        C.Save();
    }

    private static void DrawGoalLimits()
    {
        var autoBuy = RaceCfg.GoalBuyLimit > 0;
        var buyLabel = Text("AutoBuy") + (autoBuy ? $"  ×{Math.Min(MaxPurchases, RaceCfg.GoalBuyLimit)}" : "");
        if (Widgets.CheckRow(buyLabel, ref autoBuy))
        {
            RaceCfg.GoalBuyLimit = autoBuy ? 12 : 0;
            ResetGoalPreview();
            C.Save();
        }
        ImGuiLayout.DrawCollapsingSection($"{Text("BreedSettings")}   ·   {Text("Covers")} ×{Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers)}", "GoalLimits", ImGuiTreeNodeFlags.None, () =>
        {
            var covers = Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers);
            var buys = Math.Clamp(RaceCfg.GoalBuyLimit, 0, MaxPurchases);
            var changed = Widgets.NumberRow(Text("Covers"), ref covers, 1, MaxCovers);
            changed |= Widgets.NumberRow(Text("Permits"), ref buys, 0, MaxPurchases);
            DrawNewChocoboName();
            if (!changed) return;
            RaceCfg.GoalCoverLimit = Math.Clamp(covers, 1, MaxCovers);
            RaceCfg.GoalBuyLimit = Math.Clamp(buys, 0, MaxPurchases);
            ResetGoalPreview();
            C.Save();
        });
    }

    private static void DrawRecommendation(GoalPlanner.Decision choice, GoalPlanner.Goal goal)
    {
        if (choice.Step == null)
        {
            SaucyTheme.TextWarningWrapped(Text(choice.Reason.ToString()));
            return;
        }
        var action = choice.Step.Kind == BreedingStepKind.Retire ? choice.AfterRetirement : choice.Step;
        if (action is { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b } &&
            GoalPlanner.Evaluate(a, b, goal) is { } pair)
        {
            ImGui.TextColored(HighlightBird, $"{Text("Best")}   ·   {Text("PairCount")} {compared} {Text("Pairs")}   →   G{pair.Grade}");
            StockLine(pair.Father);
            StockLine(pair.Mother);
        }
        else if (action is { Kind: BreedingStepKind.Register, Selected: { } young })
        {
            ImGui.TextColored(HighlightBird, Text("Pick"));
            StockLine(young);
        }
        var next = choice.Step.Kind is BreedingStepKind.Wait or BreedingStepKind.Collect or BreedingStepKind.Race or BreedingStepKind.Retire
            ? RaceChocobo.Describe(choice.Step) : Text(choice.Reason.ToString());
        ImGui.TextWrapped($"{Text("First")}   {next}");
    }

    private static void DrawGoalCost(GoalPlanner.Decision choice, GoalPlanner.Goal goal, int covers, int buys, bool running = false)
    {
        var price = buys == 0 ? 0 : PermitPrice();
        if (buys > 0 && price <= 0) return;
        var cost = GoalEstimate.Calculate(choice, goal, covers, buys, price, RaceChocobo.FeeAt);
        var step = choice.AfterRetirement ?? choice.Step;
        ImGui.Separator();
        if (step?.Kind == BreedingStepKind.Cover)
        {
            var projected = step.Number < 9 && price > 0 && cost.Mgp == (9 - step.Number) * price;
            var label = projected ? "PlanCost" : step.Number < 9 ? "Estimate" : cost.Partial ? "GroupEstimate" : "Estimate";
            ImGui.TextWrapped($"{Text(label)}   {Money(cost.Mgp, cost.Gil)}");
        }
        else if (step?.Kind == BreedingStepKind.BuyPermission)
        {
            ImGui.TextWrapped($"{Text("NextCost")}   {Money(cost.Mgp, cost.Gil)}   ·   {Text("Recalc")}");
            if (GoalEstimate.PromotionReference(step, covers, buys, price, RaceChocobo.FeeAt(9)) is { } reference)
                ImGui.TextWrapped($"{Text("PlanCost")}   {Money(reference.Mgp, reference.Gil)}");
        }
        else
            ImGui.TextWrapped(Text("PendingCost"));
        if (!running) ImGui.TextWrapped($"{Text(RaceCfg.AutoTrain == true ? "BreedCap" : "Cap")}   {Money(cost.MaxMgp, cost.MaxGil)}   ·   {Text("Travel")}");
        Widgets.HelpMarker($"{Text("BudgetHint")}\n{Text("Later")}");
    }
}
