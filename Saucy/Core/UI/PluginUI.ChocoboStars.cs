using Dalamud.Bindings.ImGui;
using Saucy.ChocoboBreeding;
using System;
using System.Collections.Generic;
using System.Linq;
using static Saucy.ChocoboBreeding.GoalRun;

namespace Saucy;

public unsafe partial class PluginUI
{
    private static string StarPercent(double? value) => value switch
    {
        > 0.99995 and < 1 => ">99.99%",
        >= 0 and <= 1 => value.Value.ToString("0.##%"),
        _ => "—"
    };

    private static void DrawStarValue(string label, double? value, string detail)
    {
        ImGui.TextColored(HighlightBird, $"{Text(label)}    {StarPercent(value)}");
        Widgets.HelpMarker($"{detail}\n{Text("StarHelp")}");
    }

    private static void DrawStarForecast(BreedingStep? action, int covers, IReadOnlyList<BreedingForm> forms)
    {
        var history = StarTracker.History;
        BreedingForm? proof = null;
        foreach (var form in forms)
        {
            if (form.Kind != FormKind.Proof) continue;
            if (proof != null)
            {
                ImGui.TextDisabled(Text("StarUncertain"));
                return;
            }
            proof = form;
        }
        // The receipt always takes precedence over a fresh recommendation, even
        // when the goal was changed or the automatic run was stopped.
        if (proof != null)
        {
            var recorded = StarOdds.Find(history, proof);
            if (recorded?.Forecast is { } chance)
                DrawStarValue("StarPrediction", chance, Text("StarParents"));
            else ImGui.TextWrapped($"{Text("StarPrediction")}   —   {Text("StarUnknown")}");
            return;
        }

        var last = history.FirstOrDefault();
        if (last is { Collected: { } previous, FullStats: null } &&
            !(action?.Selected is { Kind: FormKind.Fledgling } selected && StarOdds.ForChild(history, selected) == last))
            ImGui.TextWrapped($"{Text("StarLast")}   ·   {Text("StarFoal")}   {StarPercent(previous)}");

        switch (action)
        {
            case { Kind: BreedingStepKind.Cover, Selected: { } a, Partner: { } b }
                when GoalPlanner.Evaluate(a, b, new(0)) is { } pair:
                var tries = Math.Min(covers, pair.Uses);
                var detail = Text("StarParents");
                if (tries > 1)
                    detail += $"\n{Text("StarGroup")} ×{tries}   ·   {Text("StarAny")} {StarPercent(StarOdds.Cumulative(pair.Registered, tries))}";
                DrawStarValue("StarNext", pair.Registered, detail);
                break;
            case { Kind: BreedingStepKind.Register, Selected: { } child }:
                DrawStarValue("StarFoal", StarOdds.Foal(child), Text("StarNew"));
                break;
            case { Kind: BreedingStepKind.BuyPermission }:
                ImGui.TextDisabled($"{Text("StarNext")}   —   {Text("StarRetry")}");
                break;
        }
    }

    private static void DrawStarHistory()
    {
        var history = StarTracker.History;
        if (history.Count == 0) return;
        ImGuiLayout.DrawCollapsingSection(Text("StarPast"), "BreedingStarHistory", ImGuiTreeNodeFlags.None, () =>
        {
            ImGui.TextWrapped(Text("StarHeader"));
            foreach (var row in history.Take(StarOdds.HistoryLimit))
            {
                if (row.ReadyAt is <= 0 or > 253402300799L) continue;
                var when = DateTimeOffset.FromUnixTimeSeconds(row.ReadyAt).LocalDateTime;
                var actual = row.FullStats is { } count ? $"{count}/5" : "—";
                ImGui.TextWrapped($"{when:MM-dd HH:mm}    ·    {StarPercent(row.Forecast)}    →    {StarPercent(row.Collected)}    →    {actual}");
            }
        });
    }

    private static void DrawActualStars(GoalPlanner.Adult? adult)
    {
        if (adult is { ActualMask: >= 0 })
            ImGui.TextWrapped($"{Text("StarActual")}   {StarOdds.FullCount(adult.ActualMask)}/5");
    }
}
