using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using Saucy.ChocoboBreeding;
using Saucy.ChocoboRacing;
using Saucy.Resources.Games;
using System;
using System.Collections.Generic;
using System.Numerics;
using RaceChocoboManager = FFXIVClientStructs.FFXIV.Client.Game.RaceChocoboManager;

namespace Saucy;

public unsafe partial class PluginUI
{
    private static readonly ChocoboRaceRoulette[] RaceRoulettes =
    [
        ChocoboRaceRoulette.Random,
        ChocoboRaceRoulette.SagoliiRoad,
        ChocoboRaceRoulette.CostaDelSol,
        ChocoboRaceRoulette.TranquilPaths,
        ChocoboRaceRoulette.RandomNpc,
        ChocoboRaceRoulette.SagoliiRoadNpc,
        ChocoboRaceRoulette.CostaDelSolNpc,
        ChocoboRaceRoulette.TranquilPathsNpc,
    ];

    private static readonly (uint Id, bool Header)[] RaceItemLayout =
    [
        (0, true), (1, false), (2, false), (3, false), (4, false),
        (1, true), (5, false), (6, false), (7, false), (11, false),
        (2, true), (8, false), (9, false), (10, false),
    ];

    private static ChocoboRacingSettings RaceCfg => C.ChocoboRacing;

    private static string BreedingTab => $"{ChocoboBreeding.GoalRun.Text("Tab")}###SaucyChocoboBreeding";

    private static string RaceText(string key) =>
        GamesStrings.ResourceManager.GetString("RacePanel" + key, GamesStrings.Culture) ?? key;

    private static string RaceTab => $"{RaceText("Tab")}###SaucyChocoboRacing";

    private void DrawChocoboPanel() =>
        SaucyWidgets.Tabs("###Chocobo",
            (RaceTab, DrawChocoboRacingPanel),
            (BreedingTab, DrawChocoboBreedingPanel));

    private void DrawChocoboRacingPanel()
    {
        RaceChocobo.RequestIfMissing();
        var bird = RaceChocobo.ReadAdult();
        var running = ChocoboRacingSession.IsEnabled;
        var raising = BreedingRun.IsRunning || StableErrand.IsRunning || PermissionDiscard.IsRunning;
        var gates = GoldSaucerGateRunner.Owns(ModuleNames.ChocoboRacing);
        SaucyTheme.DrawSection(RaceText(running ? "Running" : "Plan"), null, () =>
        {
            if (bird != null)
            {
                var rating = RaceChocoboManager.Instance()->GetRating();
                var group = RaceClassName(rating, out var live);
                var division = group == null ? "" : $"{RaceText(live ? "ThisRace" : "NormalGroup")} {group}   ·   ";
                ImGui.TextWrapped($"{ColourLabel(bird.Stock.Colour)}   G{bird.Stock.Pedigree}   Lv.{bird.Rank}   ·   {division}{RaceText("Rating")} {rating}");
            }

            if (running) DrawRaceProgress(raising, gates);
            if (raising || gates)
            {
                if (!running)
                {
                    var status = BreedingRun.IsRunning ? BreedingRun.Status : StableErrand.Status;
                    if (!string.IsNullOrEmpty(status)) ImGui.TextWrapped(Loc.T(status));
                }
                if (raising && GoalRun.Leveling)
                {
                    var training = GoalRun.TrainingStats.Length > 0;
                    ImGui.TextWrapped(RaceText(GoalRun.TrainingOnly ? "TrainingOnly" : training ? "RaiseTraining" : "RaiseRace"));
                }
                if (ImGui.Button(RaceText(gates ? "ViewGates" : "ViewRaising")))
                    OpenPage(gates ? NavItem.GateRunner : NavItem.ChocoboBreeding);
            }
            else if (running)
            {
                if (Widgets.DangerButton($"{RaceText("Stop")}###StopRaces")) ChocoboRacingSession.SetEnabled(false);
            }
            else DrawRaceSetup(bird);
        });

        var pacing = RaceCfg.DynamicStaminaManagement ? RaceText("Adaptive") :
            Loc.Format(RaceText("FixedSummary"), RaceCfg.FinalSprintPercent);
        var path = RaceText(RaceCfg.UsePredictiveDriver ? "Predict" : "Basic");
        RaceSection("Driving", $"{path}   ·   {pacing}", DrawRaceDriving);
        var skills = !RaceCfg.UseAbilities ? RaceText("NoSkills") :
            HasSuperSprint(bird) ? SprintLabel() : RaceText("AutoSkills");
        RaceSection("Tools", $"{skills}   ·   {ItemSummary()}", () => DrawRaceTools(bird));
        RaceSection("More", Loc.Format(RaceText("MoreSummary"), RaceCfg.CooldownSeconds), DrawRaceExtras);
    }

    private static void RaceSection(string name, string summary, System.Action draw)
    {
        var title = RaceText(name);
        var full = $"{title}    ·    {summary}";
        var fits = ImGui.CalcTextSize(full).X + ImGui.GetFrameHeight() * 2 < Widgets.Available;
        ImGuiLayout.DrawCollapsingSection(fits ? full : title, $"Race{name}", ImGuiTreeNodeFlags.None, draw);
    }

    private static string RouletteName(ChocoboRaceRoulette roulette)
    {
        var name = Svc.Data.GetExcelSheet<ContentRoulette>().GetRowOrDefault((uint)roulette)?.Name.ToString();
        if (string.IsNullOrWhiteSpace(name)) return roulette.ToString();
        var split = name.IndexOf('：');
        return split >= 0 && split + 1 < name.Length ? name[(split + 1)..] : name;
    }

    private static void DrawRaceTrack()
    {
        Widgets.ComboRow(GamesStrings.Track, RouletteName(RaceCfg.Roulette), static () =>
        {
            foreach (var roulette in RaceRoulettes)
            {
                if (roulette == ChocoboRaceRoulette.RandomNpc)
                {
                    ImGui.Separator();
                    ImGui.TextDisabled(RaceText("Practice"));
                }
                if (!ImGui.Selectable($"{RouletteName(roulette)}###Course{(int)roulette}", roulette == RaceCfg.Roulette)) continue;
                RaceCfg.Roulette = roulette;
                C.Save();
            }
        });
    }

    private static void DrawRaceSetup(GoalPlanner.Adult? bird)
    {
        DrawRaceTrack();
        var goal = RaceOptions.Goal(RaceCfg);
        Widgets.ComboRow(RaceText("Goal"), RaceText(goal.ToString()), () =>
        {
            foreach (var option in Enum.GetValues<RaceGoal>())
            {
                if (!ImGui.Selectable(RaceText(option.ToString()), option == goal)) continue;
                RaceOptions.SetGoal(RaceCfg, option);
                goal = option;
                C.Save();
            }
        });
        var rank = goal == RaceGoal.Rank40;
        var count = Math.Clamp(RaceCfg.RaceCount, 1, GoldSaucerRunSettingsUi.MaxCount);
        if (!rank && Widgets.NumberRow(goal == RaceGoal.Wins ? RaceText("WinCount") : GamesStrings.RacesToRun,
            ref count, 1, GoldSaucerRunSettingsUi.MaxCount))
        {
            RaceCfg.RaceCount = count;
            C.Save();
        }
        if (ChocoboRacingSession.Track != RaceCfg.Roulette)
            SaucyTheme.TextWarningWrapped(Loc.Format(RaceText("Rewarded"), RouletteName(ChocoboRacingSession.Track)));
        if (goal == RaceGoal.Wins) SaucyTheme.TextDisabledWrapped(RaceText("WinsHelp"));
        if (rank) SaucyTheme.TextDisabledWrapped(RaceText("RankHelp"));

        var noBird = RaceChocobo.IsLoaded && bird == null;
        var reached = rank && bird?.Rank >= ChocoboBreedingPlan.RetireRank;
        if (noBird || reached) ImGui.TextWrapped(RaceText(noBird ? "NoBird" : "RankReached"));
        if (!noBird && !reached && Widgets.PrimaryButton($"{RaceText("Start")}###StartRaces"))
            ChocoboRacingSession.SetEnabled(true);
        if (!noBird && !reached && ImGui.GetContentRegionAvail().X > ButtonWidth(RaceText("Start")) + ButtonWidth(RaceText("GoRaise")) + ImGui.GetStyle().ItemSpacing.X)
            ImGui.SameLine();
        if (ImGui.Button(RaceText("GoRaise"))) SaucyWidgets.TabToOpen = BreedingTab;
    }

    private static void DrawRaceProgress(bool raising, bool gates)
    {
        var rank = GoalRun.Leveling ? ChocoboBreedingPlan.MaxRank : ChocoboRacingSession.EffectiveRankGoal;
        var goal = gates ? RaceText("Gates") : rank > 0 ? Loc.Format(GamesStrings.RaceUntilRankX, rank)
            : Loc.Format(RaceText(RaceCfg.WinsOnly ? "WinsProgress" : "FinishesProgress"),
                Math.Max(1, RaceCfg.RaceCount) - ChocoboRacingSession.RemainingRaces, Math.Max(1, RaceCfg.RaceCount));
        if (raising && !gates) goal = $"{RaceText("Raising")}   ·   {goal}";
        ImGui.TextColored(HighlightBird, goal);
        var reading = ChocoboRacingSession.ReadRace();
        var seconds = ChocoboRacingSession.QueueDelaySeconds;
        var status = reading?.Finished == true || ChocoboRacingSession.Settling ? RaceText("Settling")
            : seconds > 0 ? Loc.Format(RaceText("NextQueue"), seconds) : Loc.T(ChocoboRacingSession.Status);
        ImGui.TextWrapped($"{RouletteName(ChocoboRacingSession.Track)}   ·   {status}");
        if (reading is { } live)
            ImGui.ProgressBar(live.Progress / 100f, new Vector2(-1, 0),
                Loc.Format(RaceText("Live"), live.Place, live.Progress, live.Stamina));
        if (ChocoboRaceDriver.IsPausedForManualInput)
            SaucyTheme.TextWarningWrapped(Loc.Format(GamesStrings.ManualInputDetectedControlPausedX, ChocoboRaceDriver.ManualPauseSecondsLeft));
    }

    private static void DrawChocoboRaceDebug()
    {
        var overlay = RaceCfg.ShowSteeringOverlay;
        if (ImGui.Checkbox($"{Loc.T("Show steering overlay")}###SaucyRaceSteeringOverlay", ref overlay))
        {
            RaceCfg.ShowSteeringOverlay = overlay;
            C.Save();
        }

        ImGuiComponents.HelpMarker(Loc.T("Draws the lanes ahead, where the steering is heading, where the chocobo would stop if it let go now, and the panel or box it has picked. Only while the debug UI is on."));
    }

    private static void DrawRaceDriving()
    {
        var predictive = RaceCfg.UsePredictiveDriver;
        if (Widgets.CheckRow(RaceText("Predict"), ref predictive))
        {
            RaceCfg.UsePredictiveDriver = predictive;
            C.Save();
        }
        SaucyTheme.TextDisabledWrapped(RaceText(predictive ? "PredictHelp" : "BasicHelp"));

        var adaptive = RaceCfg.DynamicStaminaManagement;
        Widgets.ComboRow(RaceText("Pace"), RaceText(adaptive ? "Adaptive" : "Fixed"), () =>
        {
            if (ImGui.Selectable(RaceText("Adaptive"), adaptive)) adaptive = true;
            if (ImGui.Selectable(RaceText("Fixed"), !adaptive)) adaptive = false;
        });
        if (RaceCfg.DynamicStaminaManagement != adaptive)
        {
            RaceCfg.DynamicStaminaManagement = adaptive;
            C.Save();
        }
        if (!adaptive)
        {
            var start = Math.Clamp(RaceCfg.FinalSprintPercent, 0, 100);
            if (Widgets.NumberRow(RaceText("PushFrom"), ref start, 0, 100, format: "%d%%"))
            {
                RaceCfg.FinalSprintPercent = start;
                C.Save();
            }
        }
        SaucyTheme.TextDisabledWrapped(RaceText(adaptive ? "AdaptiveHelp" : "FixedHelp"));

        var preferLanes = !RaceCfg.FreeLane;
        if (Widgets.CheckRow(RaceText("PreferLanes"), ref preferLanes))
        {
            RaceCfg.FreeLane = !preferLanes;
            C.Save();
        }
        if (!preferLanes) return;
        var min = Math.Clamp(RaceCfg.PreferredLaneMin, 1, 8);
        var max = Math.Clamp(RaceCfg.PreferredLaneMax, min, 8);
        var changed = Widgets.NumberRow(RaceText("LeftLane"), ref min, 1, max);
        changed |= Widgets.NumberRow(RaceText("RightLane"), ref max, min, 8);
        if (changed)
        {
            RaceCfg.PreferredLaneMin = min;
            RaceCfg.PreferredLaneMax = max;
            C.Save();
        }
        SaucyTheme.TextDisabledWrapped(RaceText("LaneHelp"));
    }

    private static bool HasSuperSprint(GoalPlanner.Adult? bird) => bird != null &&
        (bird.Stock.Ability == ChocoboRaceDriver.SuperSprintAbility || RaceChocobo.LearnedAbility == ChocoboRaceDriver.SuperSprintAbility);

    private static string SprintLabel() =>
        RaceText("Sprint" + RaceOptions.Sprint(RaceCfg, ChocoboRaceDriver.SuperSprintAbility));

    private static string ItemSummary()
    {
        var allowed = 0;
        var total = 0;
        foreach (var (id, header) in RaceItemLayout)
        {
            if (header) continue;
            total++;
            if (!RaceCfg.ExcludedItems.Contains(id)) allowed++;
        }
        return allowed == 0 ? RaceText("NoItems") : allowed == total ? RaceText("AllItems") :
            Loc.Format(RaceText("ItemsAllowed"), allowed);
    }

    private static void DrawRaceTools(GoalPlanner.Adult? bird)
    {
        var enabled = RaceCfg.UseAbilities;
        if (Widgets.SwitchRow(RaceText("AutoSkills"), ref enabled))
        {
            RaceCfg.UseAbilities = enabled;
            C.Save();
        }
        if (enabled)
        {
            var sprint = HasSuperSprint(bird);
            if (sprint) DrawSprintChoice();
            ImGuiLayout.DrawCollapsingSection(RaceText(sprint ? "OtherSkills" : "AllowedSkills"), "RaceSkills",
                ImGuiTreeNodeFlags.None, () => DrawChocoboRaceAbilities(sprint));
        }
        ImGuiLayout.DrawCollapsingSection($"{RaceText("AllowedItems")}   ·   {ItemSummary()}", "RaceItems",
            ImGuiTreeNodeFlags.None, DrawChocoboRaceItems);
    }

    private static void DrawSprintChoice()
    {
        const uint ability = ChocoboRaceDriver.SuperSprintAbility;
        var choice = RaceOptions.Sprint(RaceCfg, ability);
        Widgets.ComboRow(RaceChocobo.AbilityName((byte)ability), SprintLabel(), () =>
        {
            foreach (var option in Enum.GetValues<SprintChoice>())
            {
                if (!ImGui.Selectable(RaceText("Sprint" + option), option == choice)) continue;
                RaceOptions.SetSprint(RaceCfg, ability, option);
                choice = option;
                C.Save();
            }
        });

        var hint = choice switch
        {
            SprintChoice.Disabled => "SprintOffHelp",
            SprintChoice.Early => RaceCfg.UsePredictiveDriver ? "EarlyHelp" : "EarlyBasicHelp",
            _ => RaceCfg.UsePredictiveDriver ? "AutoHelp" : "AutoBasicHelp"
        };
        SaucyTheme.TextDisabledWrapped(RaceText(hint));
    }

    private static void DrawChocoboRaceAbilities(bool separateSprint)
    {
        SaucyTheme.TextDisabledWrapped(RaceText("SkillHelp"));
        using var table = ImRaii.Table("###SaucyRaceAbilities", RaceChoiceColumns());
        if (!table) return;
        foreach (var (name, ids, description) in abilityFamilies ??= BuildAbilityFamilies())
        {
            if (separateSprint && ids.Contains(ChocoboRaceDriver.SuperSprintAbility)) continue;
            ImGui.TableNextColumn();
            using var id = ImRaii.PushId((int)ids[0]);
            var allowed = !ids.Exists(RaceCfg.ExcludedAbilities.Contains);
            if (Widgets.Check(name, ref allowed))
            {
                RaceCfg.ExcludedAbilities.RemoveAll(ids.Contains);
                if (!allowed) RaceCfg.ExcludedAbilities.AddRange(ids);
                C.Save();
            }
            if (description.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(description);
        }
    }

    private static int RaceChoiceColumns() =>
        Math.Clamp((int)(Widgets.Available / (ImGui.GetFontSize() * 13f)), 1, 3);

    private static void DrawRaceExtras()
    {
        var cooldown = Math.Clamp(RaceCfg.CooldownSeconds, 1, 60);
        if (Widgets.NumberRow(RaceText("Interval"), ref cooldown, 1, 60))
        {
            RaceCfg.CooldownSeconds = cooldown;
            C.Save();
        }

        var ping = Math.Clamp(RaceCfg.PingCorrection, 0, 5);
        if (Widgets.NumberRow(RaceText("Jump"), ref ping, 0, 5, format: $"{ping * 50} ms"))
        {
            RaceCfg.PingCorrection = ping;
            C.Save();
        }
        SaucyTheme.TextDisabledWrapped(RaceText("JumpHelp"));
        ImGui.Separator();

        var learning = RaceCfg.LearnRaceChoices;
        if (Widgets.CheckRow(RaceText("Learn"), ref learning, GamesStrings.LearnRaceChoicesHelp))
        {
            RaceCfg.LearnRaceChoices = learning;
            C.Save();
        }
        SaucyTheme.TextDisabledWrapped(RaceText("LearnHelp"));

        var diagnostics = RaceCfg.RaceDiagnostics;
        if (Widgets.CheckRow(GamesStrings.RecordRaceDiagnostics, ref diagnostics, GamesStrings.RecordRaceDiagnosticsHelp))
        {
            RaceCfg.RaceDiagnostics = diagnostics;
            C.Save();
        }
        SaucyTheme.TextDisabledWrapped(RaceText("LogHelp"));
        if (C.ShowDebugUi) DrawChocoboRaceDebug();
        if (ChocoboRaceCofferTrial.LastLoadNote.Length > 0)
        {
            ImGui.Separator();
            ImGui.TextWrapped(Loc.Format(GamesStrings.LearnedRacesAndSpotsXY, ChocoboRaceCofferTrial.Races, ChocoboRaceCofferTrial.SpotCount));
            DrawLearnReset();
        }
    }

    private static void DrawLearnReset()
    {
        if (Widgets.DangerButton(GamesStrings.ResetLearnedRaceData))
            ImGui.OpenPopup("###SaucyResetRaceLearn");

        if (!ImGui.BeginPopupModal("###SaucyResetRaceLearn", ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextWrapped(GamesStrings.ResetLearnedRaceDataConfirm);
        if (Widgets.DangerButton(GamesStrings.ResetLearnedRaceData))
        {
            ChocoboRaceCofferTrial.Reset();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button(GamesStrings.Cancel)) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private static List<(string Name, List<uint> Ids, string Description)>? abilityFamilies;

    private static List<(string Name, List<uint> Ids, string Description)> BuildAbilityFamilies()
    {
        var families = new List<(string Name, List<uint> Ids, string Description)>();
        foreach (var row in Svc.Data.GetExcelSheet<ChocoboRaceAbility>())
        {
            var name = row.Name.ToString();
            if (name.Length == 0 || !ChocoboRaceTrack.IsActiveAbility(row.RowId))
            {
                continue;
            }

            if (families.Count > 0 && name.StartsWith(families[^1].Name, StringComparison.Ordinal))
            {
                families[^1].Ids.Add(row.RowId);
            }
            else
            {
                families.Add((name, [row.RowId], row.Description.ToString()));
            }
        }

        return families;
    }

    private static void DrawChocoboRaceItems()
    {
        SaucyTheme.TextDisabledWrapped(RaceText("ItemHelp"));
        var sheet = Svc.Data.GetExcelSheet<ChocoboRaceItem>();
        using var table = ImRaii.Table("###SaucyRaceItems", RaceChoiceColumns());
        if (!table)
        {
            return;
        }

        foreach (var (id, header) in RaceItemLayout)
        {
            if (header)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Spacing();
                ImGui.TextColored(SaucyTheme.SectionTitle, id switch
                {
                    0 => GamesStrings.SelfBuffs,
                    1 => GamesStrings.OffensiveItems,
                    _ => GamesStrings.RareItems
                });
                ImGui.TableNextRow();
                continue;
            }

            ImGui.TableNextColumn();
            var row = sheet.GetRowOrDefault(id);
            var name = row?.Name.ToString() is { Length: > 0 } n ? n : id.ToString();
            using var itemId = ImRaii.PushId((int)id);
            var enabled = !RaceCfg.ExcludedItems.Contains(id);
            if (Widgets.Check(name, ref enabled))
            {
                if (enabled)
                {
                    RaceCfg.ExcludedItems.Remove(id);
                }
                else
                {
                    RaceCfg.ExcludedItems.Add(id);
                }

                C.Save();
            }

            if (row?.Description.ToString() is { Length: > 0 } description && ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(description);
            }
        }
    }
}
