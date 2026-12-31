using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Saucy.ChocoboBreeding;
using Saucy.ChocoboRacing;
using Saucy.IPC;
using Saucy.Resources.Games;
using Saucy.Resources.Triad;
using System;
using System.Linq;
using System.Numerics;

namespace Saucy;

public unsafe partial class PluginUI
{
    private static string nameSearch = string.Empty;

    private static string ChocoboDataMissingText =>
        RaceChocobo.CanRequest ? GamesStrings.ReadingYourChocobo : GamesStrings.YourChocoboCannotBeReadDuringADuty;

    private static void DrawChocoboBreedingPanel()
    {
        RaceChocobo.RequestIfMissing();
        SaucyTheme.DrawSection(GoalRun.Text("Title"), null, DrawGoalBreeding);
        if (!RaceChocobo.IsLoaded) return;
        if (RaceChocobo.Progress.Rank > 0)
            DrawRaceAttributes();

        if (BreedingRun.IsRunning || StableErrand.IsRunning || PermissionDiscard.IsRunning || !RaceChocobo.AreBagsLoaded) return;
        var forms = RaceChocobo.GetForms();
        if (forms.Count > 0)
            ImGuiLayout.DrawCollapsingSection($"{GamesStrings.FormsInYourBags}   ·   {forms.Count}", "RacerForms",
                ImGuiTreeNodeFlags.None, () => { DrawBreedingForms(); DrawDiscardOldForms(); });
    }

    private static void DrawSingleSteps()
    {
        var steps = RaceChocobo.GetSteps().Where(step => step.Kind is not
            (BreedingStepKind.Train or BreedingStepKind.Done or BreedingStepKind.Wait or BreedingStepKind.PraiseDressage)).ToList();
        if (steps.Count == 0) return;
        ImGuiLayout.DrawCollapsingSection(GoalRun.Text("Single"), "RacerSingleStep", ImGuiTreeNodeFlags.None, () =>
        {
            if (steps.Any(s => s.Kind == BreedingStepKind.Retire))
            {
                var retire = RaceCfg.RetireAutomatically;
                if (Widgets.SwitchRow(GamesStrings.AnswerTheRetiringQuestionsForMe, ref retire, GamesStrings.AnswerTheRetiringQuestionsForMeHelp))
                {
                    RaceCfg.RetireAutomatically = retire;
                    C.Save();
                }
            }

            var offered = false;
            foreach (var step in steps)
            {
                if (step.Kind == BreedingStepKind.UnlockCovering)
                {
                    using var disabled = ImRaii.Disabled(!Questionable.IsInstalled || Questionable.IsQuestingNow());
                    if (ImGui.Button($"{GamesStrings.LetQuestionableDoTheQuest}###SaucyCoveringQuest"))
                        RaceChocobo.TryStartCoveringQuest();
                }
                else if (step.Kind == BreedingStepKind.Race)
                {
                    using var disabled = ImRaii.Disabled(ChocoboRacingSession.IsEnabled);
                    if (ImGui.Button($"{RaceChocobo.Describe(step)}###SaucyRaceUntilRank"))
                        ChocoboRacingSession.SetEnabled(true, step.Number);
                }
                else
                {
                    ImGui.TextWrapped(RaceChocobo.Describe(step));
                    if (!offered && StableErrand.TryGetCost(step, out var cost))
                    {
                        offered = true;
                        DrawStableErrand(step, cost);
                    }
                }
            }
        });
    }

    private static void DrawDiscardOldForms()
    {
        if (PermissionDiscard.IsRunning)
        {
            if (Widgets.DangerButton($"{GamesStrings.Stop}###SaucyDiscardStop"))
            {
                PermissionDiscard.Stop();
            }
        }
        else if (BreedingRun.CanDiscardOldForms)
        {
            var isHeld = ImGui.GetIO().KeyCtrl;
            using (ImRaii.Disabled(!isHeld))
            {
                if (Widgets.DangerButton($"{GamesStrings.DiscardOldFormsNow}###SaucyDiscardNow"))
                {
                    BreedingRun.DiscardOldForms();
                }
            }

            Widgets.HelpMarker(GamesStrings.DiscardOldFormsNowHelp);
        }
    }

    private static void DrawPedigreePlan()
    {
        ImGuiLayout.DrawCollapsingSection(GoalRun.Text("BreedSettings"), "PedigreeSettings", ImGuiTreeNodeFlags.None, DrawBreedingOptions);
        if (!RaceChocobo.AreBagsLoaded) { ImGui.TextDisabled(GoalRun.Text("Unknown")); return; }
        var step = BreedingRun.UpcomingStep;
        if (step != null)
        {
            DrawStarForecast(step, 1, RaceChocobo.GetForms(), new(0));
            ImGui.TextWrapped($"{GamesStrings.NextStep}   {RaceChocobo.Describe(step)}");
        }
        if (!MappingTheRealm.IsInstalled) SaucyTheme.TextWarningWrapped(GoalRun.Text("Nav"));
        if (!RaceChocobo.CanCover) ImGui.TextWrapped(RaceChocobo.UnlockCoveringText);
        var (mgp, gil, manuals) = BreedingRun.EstimateCosts();
        ImGui.TextWrapped(Loc.Format(GamesStrings.BreedingRunCostsXMGPYGilZForManuals, mgp.ToString("N0"), gil.ToString("N0"), manuals.ToString("N0")));
        SaucyTheme.TextWarningWrapped(GoalRun.Text("ProgressWarning"));
        using (ImRaii.Disabled(!BreedingRun.CanStart))
        {
            if (Widgets.PrimaryButton($"{GoalRun.Text("Start")}###StartGoalRun")) BreedingRun.Start();
        }
        Widgets.HelpMarker(GamesStrings.BreedToPedigree9AutomaticallyHelp);
    }

    private static void DrawStableErrand(BreedingStep step, int cost)
    {
        var label = step.Kind == BreedingStepKind.Retire && !RaceCfg.RetireAutomatically ? GamesStrings.TakeMeToTheTrainer
            : cost == 0 ? GamesStrings.DoThisForMe
            : Loc.Format(StableErrand.IsPaidInGil(step) ? GamesStrings.DoThisForMeXGil : GamesStrings.DoThisForMeXMGP, cost.ToString("N0"));
        using var disabled = ImRaii.Disabled(!StableErrand.CanStart || !StableErrand.CanAfford(step, cost));
        if (ImGui.Button($"{label}###SaucyStableErrand"))
        {
            StableErrand.Start(step);
        }
    }

    private static void DrawBreedingOptions()
    {
        var permissions = RaceCfg.PermissionsPerPedigree;
        if (Widgets.NumberRow(GamesStrings.CoveringPermissionsToCompare, ref permissions, 1, 20, help: GamesStrings.CoveringPermissionsToCompareHelp))
        {
            RaceCfg.PermissionsPerPedigree = permissions;
            C.Save();
        }

        var gates = RaceCfg.GatesWhileWaiting;
        if (Widgets.SwitchRow(GamesStrings.GatesWhileWaiting, ref gates, GamesStrings.GatesWhileWaitingHelp))
        {
            RaceCfg.GatesWhileWaiting = gates;
            C.Save();
        }

        var discard = RaceCfg.DiscardLeftoverPermissions;
        if (Widgets.SwitchRow(GamesStrings.DiscardLeftoverPermissions, ref discard, GamesStrings.DiscardLeftoverPermissionsHelp))
        {
            RaceCfg.DiscardLeftoverPermissions = discard;
            C.Save();
        }

        var discardOld = RaceCfg.DiscardOldFormsWhenDone;
        if (Widgets.SwitchRow(GamesStrings.DiscardOldFormsWhenDone, ref discardOld, GamesStrings.DiscardOldFormsWhenDoneHelp))
        {
            RaceCfg.DiscardOldFormsWhenDone = discardOld;
            C.Save();
        }

        DrawNewChocoboName();
    }

    private static void DrawNewChocoboName()
    {
        ImGui.TextUnformatted(GamesStrings.NewChocoboName);
        Widgets.HelpMarker(GamesStrings.NewChocoboNameHelp);
        if (DrawNameWord("First", RaceCfg.NameFirstWord, GamesStrings.Random) is { } first)
        {
            RaceCfg.NameFirstWord = first;
            C.Save();
        }

        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(RaceCfg.NameFirstWord == 0);
        if (DrawNameWord("Second", RaceCfg.NameSecondWord, TriadStrings.None) is { } second)
        {
            RaceCfg.NameSecondWord = second;
            C.Save();
        }
    }

    private static uint? DrawNameWord(string id, uint current, string emptyLabel)
    {
        ImGui.SetNextItemWidth(160 * ImGuiHelpers.GlobalScale);
        using var combo = ImRaii.Combo($"###SaucyChocoboName{id}", current == 0 ? emptyLabel : NamingWindow.WordText(current));
        if (!combo)
        {
            return null;
        }

        if (ImGui.IsWindowAppearing())
        {
            nameSearch = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputText($"###SaucyChocoboNameSearch{id}", ref nameSearch, 32);
        uint? picked = ImGui.Selectable(emptyLabel, current == 0) ? 0 : null;
        foreach (var (word, text) in NamingWindow.Words)
        {
            if (text.Contains(nameSearch, StringComparison.CurrentCultureIgnoreCase) && ImGui.Selectable($"{text}###{word}", word == current))
            {
                picked = word;
            }
        }

        return picked;
    }

    private static void DrawRacerProgress(GoalPlanner.Adult? own)
    {
        if (own == null) return;
        DrawRacerInfo(own);
        var manager = RaceChocoboManager.Instance();
        var exp = manager->ExperienceCurrent;
        var max = manager->ExperienceMax;
        var finished = own.Rank >= ChocoboBreedingPlan.MaxRank;
        var label = finished ? "Lv.50" : Loc.Format(GoalRun.Text("Experience"), own.Rank, own.Rank + 1, exp, max);
        ImGui.ProgressBar(finished ? 1f : max > 0 ? (float)exp / max : 0f, new Vector2(-1, 0), label);
    }

    private static void DrawRaceAttributes()
    {
        var manager = RaceChocoboManager.Instance();
        var rating = manager->GetRating();
        ImGui.Separator();
        ImGui.TextWrapped($"{Loc.Format(GamesStrings.PedigreeXRatingYClassZ, manager->GetPedigreeLevel(), rating, RaceClassName(rating))}   ·   " +
            $"{RaceChocobo.AbilityName(manager->AbilityHereditary)} / {RaceChocobo.AbilityName(manager->AbilityLearned)}");

        RaceChocoboAttributeValues current, maximum, stars;
        manager->GetAttributesCurrent(&current);
        manager->GetAttributesMaximum(&maximum);
        manager->GetAttributesStars(&stars);
        using var table = ImRaii.Table("###SaucyChocoboStats", 3, ImGuiTableFlags.SizingStretchProp);
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("##Stat", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##Stars", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##Value", ImGuiTableColumnFlags.WidthStretch);
        for (var i = 0; i < 5; i++)
        {
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(StatName(i));
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(StarText((int)stars.Values[i] + 1));
            ImGui.TableNextColumn();
            ImGui.ProgressBar((float)current.Values[i] / Math.Max(1, maximum.Values[i]), new Vector2(-1, 0),
                $"{current.Values[i]} / {maximum.Values[i]}");
        }
    }

    private static void DrawBreedingForms()
    {
        var forms = RaceChocobo.GetForms();
        if (forms.Count == 0)
        {
            ImGui.TextDisabled(GamesStrings.NoRegistrationFormsInYourBags);
            return;
        }

        foreach (var form in forms)
        {
            ImGui.TextWrapped($"{BagLabel(form)}  {RaceChocobo.ItemName(form.ItemId)}");
            if (form.Kind == FormKind.Proof)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(RaceChocobo.FormatDate(form.ReadyAt));
                continue;
            }

            if (form.Kind != FormKind.Fledgling)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(Loc.Format(GamesStrings.BreedingCapacityX, form.Capacity));
            }

            if (form.SireStars is { } sire && form.DamStars is { } dam)
            {
                Widgets.HelpMarker(string.Join('\n',
                    Enumerable.Range(0, 5)
                        .Select(i => $"{StatName(i)}: ♂ {StarText(sire[i])}  ♀ {StarText(dam[i])}")
                        .Append($"{GamesStrings.Abilities}: {RaceChocobo.AbilityName(form.Ability)}")));
            }
        }
    }

    private static string StatName(int index) => Svc.Data.GetExcelSheet<RacingChocoboParam>().GetRow((uint)index).Name.ToString();

    private static string StarText(int stars) => new string('★', stars) + new string('☆', 4 - stars);

    private static string RaceClassName(int rating)
    {
        foreach (var row in Svc.Data.GetExcelSheet<ChocoboRaceRank>())
        {
            if (row.RatingMin > 0 && rating >= row.RatingMin && rating <= row.RatingMax && row.Name.RowId != 0)
            {
                return row.Name.Value.Text.ToString();
            }
        }

        return "-";
    }
}
