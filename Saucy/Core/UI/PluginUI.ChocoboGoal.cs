using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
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
    private static bool showAllBirds, approveCurrent;
    private static bool knownColours = true;
    private static GoalPlanner.Board? preview;
    private static GoalPlanner.Decision? nextBird;
    private static GoalPlanner.Pair? racerPair;
    private static long previewAt;
    private static byte previewColour;
    private static string? approvedBird;
    private static readonly Vector4 HighlightBird = new(0.55f, 0.91f, 0.72f, 1f);

    private static string ColourLabel(byte stain) => stain != 0
        ? Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(stain)?.Name.ToString() ?? Text("UnknownColour")
        : Text("UnknownColour");
    private static string BagLabel(BreedingForm f) => f.SlotKey == uint.MaxValue ? Text("Racer") :
        $"{Text("Bag")} {(f.SlotKey >> 16) + 1}-{(f.SlotKey & 65535) + 1:D2}";
    private static string StockLabel(BreedingForm f) =>
        $"{(f.Female ? "♀" : "♂")} {BagLabel(f)}  G{f.Pedigree}  {ColourLabel(f.Colour)}  {RaceChocobo.AbilityName(f.Ability)}" +
        (f.Kind == FormKind.Fledgling ? "" : $"  {Text(f.Kind == FormKind.Permission ? "Permission" : "Retired")} ×{f.Capacity}");

    private static void StockLine(BreedingForm f)
    {
        ImGui.TextWrapped(StockLabel(f));
        if (ImGui.IsItemHovered() && f.SireStars != null && f.DamStars != null)
            ImGui.SetTooltip(string.Join("\n", Enumerable.Range(0, 5)
                .Select(i => $"{StatName(i)}   ♂ {StarText(f.SireStars[i])}   ♀ {StarText(f.DamStars[i])}")));
    }

    private static string Probability(double value) => value.ToString("0.##%");
    private static string StatsMissing(int mask) =>
        string.Join(" / ", Enumerable.Range(0, 5).Where(i => (mask & (1 << i)) != 0).Select(StatName));

    private static void DrawGoalBreeding()
    {
        if (GoalRun.Active)
        {
            ImGui.TextWrapped($"{Text("Available")}   {Text("Covers")} ×{CoversLeft}   {Text("Permits")} ×{PurchasesLeft}");
            ImGui.TextWrapped(Notice);
            ImGui.TextWrapped(Loc.T(BreedingRun.Status));
            if (Widgets.DangerButton($"{GamesStrings.Stop}###StopGoalRun")) BreedingRun.Stop();
            return;
        }
        if (!RaceChocobo.IsLoaded || !RaceChocobo.AreBagsLoaded)
        {
            ImGui.TextDisabled(ChocoboDataMissingText);
            return;
        }

        var forms = RaceChocobo.GetForms();
        var own = RaceChocobo.ReadAdult();
        var identity = $"{Svc.PlayerState.ContentId}:{own?.Stock.Identity}:{own?.Stock.Colour}:{own?.Stock.Pedigree}";
        if (identity != approvedBird)
        {
            approvedBird = identity;
            approveCurrent = false;
            previewAt = 0;
        }
        ImGui.TextWrapped(Text("Hint"));
        if (!string.IsNullOrEmpty(Notice)) ImGui.TextWrapped(Notice);
        if (own != null)
        {
            var actual = own.ActualMask < 0 ? Text("Unknown") :
                string.Join("   ", Enumerable.Range(0, 5).Select(i => $"{StatName(i)} {((own.ActualMask & 1 << i) != 0 ? "★" : "☆")}"));
            ImGui.TextWrapped($"{Text("Racer")}   G{own.Stock.Pedigree}  Lv.{own.Rank}  {ColourLabel(own.Stock.Colour)}");
            ImGui.TextWrapped(actual);
        }
        var selected = RaceCfg.GoalColour;
        Widgets.ComboRow(Text("Colour"), selected == 0 ? Text("Any") : ColourLabel(selected), () =>
        {
            ImGui.Checkbox($"{Text("Only")}###KnownBirdColours", ref knownColours);
            if (ImGui.Selectable($"{Text("Any")}###AnyBirdColour", selected == 0)) SetColour(0);
            foreach (var row in Svc.Data.GetExcelSheet<Stain>())
            {
                if (row.RowId is 0 or > 255 || row.IsMetallic || row.Name.IsEmpty) continue;
                var have = forms.Any(f => f.Colour == row.RowId) || own?.Stock.Colour == row.RowId;
                if (knownColours && !have && selected != row.RowId) continue;
                if (ImGui.Selectable($"{row.Name}  {(have ? "●" : "")}###GoalBirdColour{row.RowId}", selected == row.RowId))
                    SetColour((byte)row.RowId);
            }
        });
        ImGui.TextWrapped(Text("Inspect"));
        var covers = Math.Clamp(RaceCfg.GoalCoverLimit, 1, 10);
        var purchases = Math.Clamp(RaceCfg.GoalBuyLimit, 0, 40);
        if (Widgets.NumberRow(Text("Covers"), ref covers, 1, 10))
        {
            RaceCfg.GoalCoverLimit = Math.Clamp(covers, 1, 10);
            C.Save();
            previewAt = 0;
        }
        if (Widgets.NumberRow(Text("Permits"), ref purchases, 0, 40))
        {
            RaceCfg.GoalBuyLimit = Math.Clamp(purchases, 0, 40);
            C.Save();
            previewAt = 0;
        }
        var price = 0;
        var priced = purchases == 0;
        if (purchases > 0 && StableErrand.TryPermissionPrice(9, false, out var malePrice) &&
            StableErrand.TryPermissionPrice(9, true, out var femalePrice))
        {
            price = Math.Max(malePrice, femalePrice);
            priced = true;
        }
        if (!priced) ImGui.TextWrapped(Text("Unknown"));
        ImGui.TextWrapped($"{Text("BudgetHint")}  ≤ {covers * RaceChocobo.FeeAt(9):N0} {Text("Gil")}  ·  ≤ {purchases * price:N0} MGP");
        if (own != null && Widgets.CheckRow(Text("Approve"), ref approveCurrent)) previewAt = 0;
        var goal = new GoalPlanner.Goal(RaceCfg.GoalColour);
        if (preview == null || nextBird == null || previewColour != goal.Colour || Environment.TickCount64 >= previewAt)
        {
            previewColour = goal.Colour;
            previewAt = Environment.TickCount64 + 800;
            preview = GoalPlanner.Assess(forms, goal);
            racerPair = own == null ? null : GoalPlanner.BestMate(own.Stock, forms, goal);
            nextBird = GoalPlanner.Next(own, forms, preview, goal, DateTime.Now, covers, purchases, approveCurrent);
        }

        ImGui.Separator();
        ImGui.TextWrapped($"{Text("First")}   {Text(nextBird.Reason.ToString())}");
        if (nextBird.Step is { } action)
        {
            ImGui.TextWrapped(RaceChocobo.Describe(action));
            if (action.Kind == BreedingStepKind.Cover && action.Selected != null && action.Partner != null)
                ImGui.TextWrapped($"{BagLabel(action.Selected)}  ×  {BagLabel(action.Partner)}");
        }
        if (racerPair != null && nextBird.Reason != GoalPlanner.Reason.Finished)
        {
            var partner = racerPair.Father.SlotKey == uint.MaxValue ? racerPair.Mother : racerPair.Father;
            ImGui.TextWrapped($"{Text("Preview")}  G{racerPair.Grade}    {Text("Goal")} {Probability(racerPair.Success)}");
            StockLine(partner);
            if (racerPair.Missing != 0) ImGui.TextWrapped($"{Text("Stat")}   {StatsMissing(racerPair.Missing)}");
        }
        if (nextBird.Reason == GoalPlanner.Reason.NoGenes)
            ImGui.TextWrapped($"{Text("Stat")}   {StatsMissing(preview.Missing & ~(own == null ? 0 : GoalPlanner.Mask(own.Stock)))}");
        var enabled = priced && CanBegin && nextBird.Step != null && (own == null || approveCurrent);
        if (!CanBegin) ImGui.TextWrapped(Text("Paused"));
        ImGui.TextWrapped(Text("Consent"));
        using (ImRaii.Disabled(!enabled || !ImGui.GetIO().KeyCtrl))
        {
            if (Widgets.PrimaryButton($"{Text("Start")}###StartGoalRun"))
            {
                Begin(approveCurrent);
                approveCurrent = false;
                previewAt = 0;
                return;
            }
        }

        ImGui.Checkbox($"{Text("All")}###ShowEveryBreedingPair", ref showAllBirds);
        var limit = showAllBirds ? int.MaxValue : 5;
        ImGui.Separator();
        ImGui.TextUnformatted($"{Text("Best")}  ·  {preview.Pairs.Count}");
        if (preview.Pairs.Count == 0) ImGui.TextWrapped(Text("NoMate"));
        var number = 0;
        foreach (var pair in preview.Pairs.Take(limit))
        {
            number++;
            var heading = $"#{number}   G{pair.Grade}    {Text("Goal")}  {Probability(pair.Success)}";
            if (number == 1) ImGui.TextColored(HighlightBird, heading);
            else ImGui.TextWrapped(heading);
            StockLine(pair.Father);
            StockLine(pair.Mother);
            ImGui.TextWrapped($"{Text("Carrier")} {Probability(pair.Carry)}    {Text("Foal")} {Probability(pair.Registered)}");
            ImGui.TextWrapped($"{Text("Colour")} {Probability(pair.Colour)}    {Text("Burst")} {Probability(pair.Ability)}");
            if (pair.Missing != 0) ImGui.TextWrapped($"{Text("Stat")}   {StatsMissing(pair.Missing)}");
            else if (pair.Uses > 1 && covers > 1)
                ImGui.TextWrapped($"{Text("AtLeast")} ×{Math.Min(covers, pair.Uses)}    {Probability(pair.Any(covers))}");
            ImGui.Separator();
        }
        ImGui.TextUnformatted($"{Text("Young")}  ·  {preview.Youngsters.Count}");
        foreach (var y in preview.Youngsters.Take(limit))
        {
            StockLine(y.Form);
            var raise = nextBird.Step is { Kind: BreedingStepKind.Register } step && step.Selected?.SlotKey == y.Form.SlotKey;
            ImGui.TextWrapped($"{Text(raise ? "Raise" : "Protect")}    {Text("Foal")} {Probability(y.Registered)}    {Text("Goal")} {Probability(y.Success)}");
            if (y.Future is { } p)
            {
                var mate = y.Form.Female ? p.Father : p.Mother;
                ImGui.TextWrapped($"{Text("Future")}   × {BagLabel(mate)}   {Probability(p.Success)}");
            }
        }
    }

    private static void SetColour(byte id)
    {
        RaceCfg.GoalColour = id;
        approveCurrent = false;
        C.Save();
        previewAt = 0;
    }
}
