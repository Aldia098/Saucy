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
    private static bool levelOnly, knownColours, approveCurrent;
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
        if (GoalRun.Active)
        {
            ImGui.TextColored(HighlightBird, Target.LevelOnly ? Text("OnlyRace") :
                $"{Text("Breed")}   ·   {(Target.Colour == 0 ? Text("Any") : ColourLabel(Target.Colour))}");
            ImGui.TextWrapped(Loc.T(BreedingRun.Status));
            DrawActualStars(RaceChocobo.ReadAdult());
            if (!Target.LevelOnly)
            {
                DrawStarForecast(GoalRun.Current?.AfterRetirement ?? GoalRun.Current?.Step, CoversLeft,
                    RaceChocobo.AreBagsLoaded ? RaceChocobo.GetForms() : []);
                if (GoalRun.Current is { Step.Kind: not BreedingStepKind.Race } current)
                    DrawGoalCost(current, Target, CoversLeft, PurchasesLeft, running: true);
                ImGui.TextWrapped($"{Text("Spent")}   {Money(SpentMgp, SpentGil)}");
                ImGui.TextWrapped($"{Text("Available")}   {Text("Covers")} ×{CoversLeft}   ·   {Text("Permits")} ×{PurchasesLeft}");
            }
            if (Widgets.DangerButton($"{GamesStrings.Stop}###StopGoalRun"))
            {
                BreedingRun.Stop();
                SetNotice(Text("StopNotice"));
            }
            return;
        }

        if (!RaceChocobo.IsLoaded)
        {
            if (!levelOnly && RaceChocobo.AreBagsLoaded) DrawStarForecast(null, 0, RaceChocobo.GetForms());
            ImGui.TextDisabled(ChocoboDataMissingText);
            return;
        }
        var own = RaceChocobo.ReadAdult();
        if (previewOwner != Svc.PlayerState.ContentId || (own == null) != (previewAdult == null) ||
            own != null && !GoalPlanner.Same(own.Stock, previewAdult!))
        {
            if (previewOwner != Svc.PlayerState.ContentId) SetNotice("");
            previewOwner = Svc.PlayerState.ContentId;
            previewAdult = own?.Stock;
            approveCurrent = false;
            previewAt = 0;
        }

        Widgets.ComboRow(Text("Mode"), Text(levelOnly ? "OnlyRace" : "Breed"), () =>
        {
            if (ImGui.Selectable(Text("Breed"), !levelOnly)) { levelOnly = false; ResetGoalPreview(); }
            if (ImGui.Selectable(Text("OnlyRace"), levelOnly)) { levelOnly = true; ResetGoalPreview(); }
        });
        if (own != null)
        {
            DrawActualStars(own);
            ImGui.TextWrapped($"{Text("Racer")}   {ColourLabel(own.Stock.Colour)}   G{own.Stock.Pedigree}   Lv.{own.Rank}");
        }

        IReadOnlyList<BreedingForm> forms = !levelOnly && RaceChocobo.AreBagsLoaded ? RaceChocobo.GetForms() : [];
        if (!levelOnly)
        {
            DrawFeatherChoice(forms, own);
            var perfect = RaceCfg.GoalRequirePerfect;
            if (Widgets.CheckRow(Text("Perfect"), ref perfect))
            {
                RaceCfg.GoalRequirePerfect = perfect;
                ResetGoalPreview();
                C.Save();
            }
        }

        var goal = Configured(levelOnly);
        var justRace = RaceOnly(goal, own);
        if (!justRace) DrawGoalLimits();
        var covers = Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers);
        var buys = Math.Clamp(RaceCfg.GoalBuyLimit, 0, MaxPurchases);
        if (nextBird == null || Environment.TickCount64 >= previewAt)
        {
            previewAt = Environment.TickCount64 + 800;
            // Preview the same plan as the runner. The approval below is deliberately
            // separate, so the owner can inspect the match and costs before consenting.
            var board = GoalPlanner.Assess(justRace ? [] : forms, goal);
            nextBird = GoalPlanner.Next(own, forms, board, goal, DateTime.Now, covers, buys, true);
            compared = board.Pairs.Count + (own == null || justRace ? 0 :
                forms.Count(m => GoalPlanner.Evaluate(own.Stock, m, goal) != null));
        }
        var blocker = Blocker(goal, own);
        if (blocker == null && nextBird.Step is { } planned &&
            GoalPlanner.SlotsNeeded(planned, nextBird.AfterRetirement, own != null) is > 0 and var slots &&
            !RaceChocobo.HasSpace(slots))
            blocker = $"{Text("Full")}  (≥ {slots})";
        ImGui.Separator();
        if (!string.IsNullOrEmpty(Notice) && Notice != Text(nextBird.Reason.ToString())) ImGui.TextWrapped(Notice);
        if (!levelOnly) DrawStarForecast(nextBird.AfterRetirement ?? nextBird.Step, covers, forms);
        if (blocker != null) SaucyTheme.TextWarningWrapped(blocker);
        else if (justRace) ImGui.TextWrapped(Text(nextBird.Reason == GoalPlanner.Reason.Finished ? "Finished" : "Hint"));
        else DrawRecommendation(nextBird, goal);

        if (!justRace && nextBird.Step != null)
        {
            DrawGoalCost(nextBird, goal, covers, buys);
            ImGui.TextWrapped(Text("Consent"));
            if (own != null) Widgets.CheckRow(Text("Approve"), ref approveCurrent);
        }
        var enabled = blocker == null && nextBird.Step != null && (justRace || own == null || approveCurrent);
        using (ImRaii.Disabled(!enabled))
        {
            if (Widgets.PrimaryButton($"{Text(justRace ? "StartRace" : "Start")}###StartGoalRun"))
            {
                Begin(goal, own, approveCurrent);
                approveCurrent = false;
                previewAt = 0;
            }
        }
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
        ImGuiLayout.DrawCollapsingSection($"{Text("Limits")}   ·   {Text("Covers")} ×{Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers)}", "GoalLimits", ImGuiTreeNodeFlags.None, () =>
        {
            var covers = Math.Clamp(RaceCfg.GoalCoverLimit, 1, MaxCovers);
            var buys = Math.Clamp(RaceCfg.GoalBuyLimit, 0, MaxPurchases);
            var changed = Widgets.NumberRow(Text("Covers"), ref covers, 1, MaxCovers);
            changed |= Widgets.NumberRow(Text("Permits"), ref buys, 0, MaxPurchases);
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
        var action = choice.AfterRetirement ?? choice.Step;
        if (action is { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b } &&
            GoalPlanner.Evaluate(a, b, goal) is { } pair)
        {
            ImGui.TextColored(HighlightBird, $"{Text("Best")}   ·   {Text("PairCount")} {compared} {Text("Pairs")}   →   G{pair.Grade}");
            StockLine(pair.Father);
            StockLine(pair.Mother);
            if (goal.Colour != 0)
            {
                var odds = $"{Text("Colour")} {pair.Colour:0.##%}";
                if (goal.RequirePerfect && pair.Grade == 9)
                    odds += $"    ·    {Text("Chance")} {pair.Success:0.##%}";
                ImGui.TextWrapped(odds);
            }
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
            ImGui.TextWrapped($"{Text("NextCost")}   {Money(0, 0)}   ·   {Text("PendingCost")}");
        if (!running) ImGui.TextWrapped($"{Text("Cap")}   {Money(cost.MaxMgp, cost.MaxGil)}   ·   {Text("Travel")}");
        Widgets.HelpMarker($"{Text("BudgetHint")}\n{Text("Later")}");
    }
}
