using Dalamud.Bindings.ImGui;
using Saucy.ChocoboBreeding;
using Saucy.ChocoboRacing;
using System;
using System.Collections.Generic;
using static Saucy.ChocoboBreeding.GoalRun;

namespace Saucy;

public unsafe partial class PluginUI
{
    private static string StarPercent(double value) =>
        value is > 0.99995 and < 1 ? ">99.99%" : value.ToString("0.##%");

    private static void DrawStarForecast(BreedingStep? step, int covers, IReadOnlyList<BreedingForm> forms,
        GoalPlanner.Goal goal)
    {
        if (ChocoboRacingSession.IsEnabled || ChocoboRacingSession.IsInRace) return;
        if (StarOdds.ForDisplay(step, forms, StarTracker.History, goal) is not { } forecast) return;
        var label = Text(forecast.NextPair == null ? "StarPrediction" : "StarNext");
        ImGui.TextColored(HighlightBird, $"{label}    {StarPercent(forecast.Chance)}");

        var detail = Text("StarHelp");
        if (forecast.NextPair is { } pair)
        {
            if (goal.Colour != 0)
            {
                detail += $"\n{Text("Colour")} {StarPercent(pair.Colour)}";
                if (goal.RequirePerfect && pair.Grade == 9)
                    detail += $"    ·    {Text("Chance")} {StarPercent(pair.Success)}";
            }
            var tries = Math.Min(covers, pair.Uses);
            if (tries > 1)
                detail += $"\n{Text("StarGroup")} ×{tries}   ·   {Text("StarAny")} {StarPercent(StarOdds.Cumulative(pair.Registered, tries))}";
        }
        Widgets.HelpMarker(detail);
    }

    private static void DrawRacerInfo(GoalPlanner.Adult? adult)
    {
        if (adult == null) return;
        var stats = adult.ActualMask < 0 ? "" : $"   ·   {Text("StarActual")} {StarOdds.FullCount(adult.ActualMask)}/5";
        ImGui.TextWrapped($"{Text("Racer")}   {ColourLabel(adult.Stock.Colour)}   G{adult.Stock.Pedigree}   Lv.{adult.Rank}{stats}   ·   {Loc.Format(Text("Sessions"), RaceChocobo.Sessions)}");
    }
}
