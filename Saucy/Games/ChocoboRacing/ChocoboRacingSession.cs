using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation;
using ECommons.Automation.UIInput;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Saucy.ChocoboBreeding;
using Saucy.Framework;
using Saucy.KeyboundBrawler;
using Saucy.Resources.Chat;
using System;
using System.Linq;
using static ECommons.GenericHelpers;

namespace Saucy.ChocoboRacing;

public sealed class ChocoboRacingModule : Module
{
    public override string InternalName => ModuleNames.ChocoboRacing;
    public override string Name => "Chocobo Racing";

    public override void Enable()
    {
        ChocoboRaceCofferTrial.LogSink = line =>
        {
            Svc.Log.Information($"[ChocoboRacing][Diag] {line}");
            ChocoboRaceDiag.Learn(line);
        };
        ChocoboRaceCofferTrial.Load(Svc.PluginInterface.GetPluginConfigDirectory());
        ChocoboRaceDriver.EnableHook();
        Svc.Framework.Update += OnFrameworkUpdate;
        Svc.PluginInterface.UiBuilder.Draw += ChocoboRaceOverlay.Draw;
    }

    public override void Disable()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        Svc.PluginInterface.UiBuilder.Draw -= ChocoboRaceOverlay.Draw;
        ChocoboRacingSession.Reset();
        ChocoboRaceCofferTrial.Save();
        ChocoboRaceDriver.DisableHook();
    }

    private static void OnFrameworkUpdate(IFramework _) => ChocoboRacingSession.Tick();
}

internal static unsafe class ChocoboRacingSession
{
    private const uint JoinButtonNodeId = 74;
    private const int RankCheckMs = 10000;
    private static int racesDone;
    private static bool raceStarted;
    private static bool resultHandled;
    private static bool finishPending;
    private static bool cooldownArmed;
    private static long nextQueueAt;
    private static long rewardUntil;
    private static int lastMgp = -1;
    private static uint lastTerritory;
    private static bool rankCheckPending = true;
    private static long rankCheckUntil;
    private static (int Rank, int Experience) progressBeforeRace;

    public static string Status { get; private set; } = "Waiting";

    public static bool IsEnabled => C.IsModuleEnabled(ModuleNames.ChocoboRacing);

    public static bool IsActive => IsEnabled && (IsInRace || Svc.Condition[ConditionFlag.InDutyQueue] || Svc.Condition[ConditionFlag.WaitingForDutyFinder]);

    public static bool IsInRace => ChocoboRaceTrack.IsRaceTerritory(Svc.ClientState.TerritoryType);

    public static int RemainingRaces => Math.Max(0, Math.Max(1, C.ChocoboRacing.RaceCount) - racesDone);

    private static ChocoboRacingSettings Cfg => C.ChocoboRacing;

    // Breeding and the GATE runner keep their own rank goal. Otherwise Stop at Rank 40 caps a higher goal, or sets 40.
    internal static int EffectiveRankGoal
    {
        get
        {
            if (Cfg.StartedByBreedingRun || Cfg.StartedByGateRunner || GoldSaucerGateRunner.Owns(ModuleNames.ChocoboRacing))
            {
                return Cfg.RankGoal;
            }

            if (!Cfg.StopAtRank40)
            {
                return Cfg.RankGoal;
            }

            return Cfg.RankGoal > 0
                ? Math.Min(Cfg.RankGoal, ChocoboBreedingPlan.RetireRank)
                : ChocoboBreedingPlan.RetireRank;
        }
    }

    internal static ChocoboRaceRoulette Track => RaceOptions.Track(Cfg.Roulette, EffectiveRankGoal);

    internal static RaceReading? ReadRace()
    {
        if (!IsEnabled || !IsInRace || !raceStarted || !ChocoboRaceReader.TryGetLocalRacer(out var racer)) return null;
        return RaceReading.From(ChocoboRaceReader.GetPlace(racer), ChocoboRaceReader.GetProgressPercent(),
            ChocoboRaceReader.GetStaminaPercent(racer), racer.HasFinished);
    }

    internal static int QueueDelaySeconds => !IsEnabled || finishPending || Status != "Waiting" ? 0 :
        (int)Math.Max(0, (nextQueueAt - Environment.TickCount64 + 999) / 1000);
    internal static bool Settling => resultHandled && IsInRace || finishPending && !IsInRace;

    public static void SetEnabled(bool on) => SetEnabled(on, 0);

    public static void SetEnabled(bool on, int rankGoal, bool startedByBreedingRun = false)
    {
        Cfg.RankGoal = on ? rankGoal : 0;
        Cfg.StartedByBreedingRun = on && startedByBreedingRun;
        Cfg.StartedByGateRunner = false;
        rankCheckPending = true;
        rankCheckUntil = 0;
        if (on)
        {
            StableErrand.Stop();
            DisableConflictingModules(ModuleDisplayNames.ChocoboRacing, startedByBreedingRun && BreedingRun.IsOwnedByGateRunner);
            racesDone = 0;
            nextQueueAt = 0;
            finishPending = false;
        }

        C.SetModuleEnabled(ModuleNames.ChocoboRacing, on);
        C.Save();
    }

    public static void ContinueForBreedingRun(int rankGoal)
    {
        Cfg.RankGoal = rankGoal;
        Cfg.StartedByBreedingRun = true;
        rankCheckPending = true;
        rankCheckUntil = 0;
        C.SetModuleEnabled(ModuleNames.ChocoboRacing, true);
        C.Save();
    }

    public static void StopForConflict(string enablingName)
    {
        if (!IsEnabled)
        {
            return;
        }

        SetEnabled(false);
        DuoLog.Warning(Loc.Format(ChatStrings.DisabledXToEnableX, Loc.T(ModuleDisplayNames.ChocoboRacing), Loc.T(enablingName)));
    }

    public static void Reset()
    {
        ChocoboRaceDriver.Release();
        ChocoboRaceCourse.Reset();
        raceStarted = false;
        resultHandled = false;
        finishPending = false;
        rewardUntil = 0;
        lastMgp = -1;
        Status = "Waiting";
    }

    public static void Tick()
    {
        if (!Player.Available)
        {
            ChocoboRaceDriver.Release();
            return;
        }

        TrackTerritory();
        if (IsInRace)
        {
            TickRace();
        }
        else
        {
            ChocoboRaceDriver.Release();
            TickConfirm();
            TickQueue();
        }

        TickRewards();
        if (finishPending && !IsInRace && !IsWaitingForReward)
        {
            if (EffectiveRankGoal > 0 && !CheckRankGoal())
            {
                return;
            }

            if (!IsEnabled)
            {
                return;
            }

            Svc.Chat.Print(Loc.Format(ChatStrings.ChocoboRacingFinishedXRacesTurningItOff, racesDone));
            SetEnabled(false);
        }
    }

    private static bool IsWaitingForReward => lastMgp >= 0 && Environment.TickCount64 <= rewardUntil;

    private static void TrackTerritory()
    {
        var territory = Svc.ClientState.TerritoryType;
        if (territory == lastTerritory)
        {
            return;
        }

        lastTerritory = territory;
        ChocoboRaceLog.Reset();
        ChocoboRaceCourse.Reset();
        ChocoboRaceCourse.Preload(territory);
        ChocoboRaceDiag.End();
        raceStarted = false;
        resultHandled = false;
        if (cooldownArmed)
        {
            cooldownArmed = false;
            nextQueueAt = Environment.TickCount64 + Math.Max(1, Cfg.CooldownSeconds) * 1000L;
        }
    }

    private static void TickRace()
    {
        var state = ChocoboRaceReader.GetState();
        if (state == RaceChocoboDirector.RaceState.Racing && !raceStarted)
        {
            raceStarted = true;
            lastMgp = ChocoboRaceReader.GetMgp();
            progressBeforeRace = RaceChocobo.Progress;
            ChocoboRaceCourse.Reset();
            ChocoboRaceCofferTrial.BeginRace(Svc.ClientState.TerritoryType, Cfg.LearnRaceChoices);
            ChocoboRaceDiag.Begin();
        }

        if (raceStarted)
        {
            ChocoboRaceDriver.Drive();
            ChocoboRaceLog.Record();
            Status = state == RaceChocoboDirector.RaceState.Racing ? "Racing" : "Waiting for the race to start";
        }
        else
        {
            ChocoboRaceDriver.Release();
            if (state == RaceChocoboDirector.RaceState.Countdown)
                ChocoboRaceDriver.PrepareStart();
            Status = "Waiting for the race to start";
        }

        TickResult();
    }

    private static void TickResult()
    {
        if (!ChocoboRaceReader.TryGetResultLeaveButton(out var addon) || !EzThrottler.Throttle("Saucy.ChocoboRacing.Leave", resultHandled ? 3000 : 1000))
        {
            return;
        }

        if (resultHandled)
        {
            addon->LeaveButton->ClickAddonButton(&addon->AtkUnitBase);
            return;
        }

        var won = ChocoboRaceReader.TryGetLocalRacer(out var racer) && ChocoboRaceReader.GetPlace(racer) == 1;
        // The first finished flag can precede the last stamina update. Log the result separately.
        if (racer.HasFinished) ChocoboRaceDiag.ResultReading(ChocoboRaceReader.GetStaminaPercent(racer));
        Svc.Log.Information($"[ChocoboRacing] Result: place {ChocoboRaceReader.GetPlace(racer)}, finished {racer.HasFinished}");
        ChocoboRaceDiag.End();
        ChocoboRaceCofferTrial.EndRace(Cfg.LearnRaceChoices);
        ChocoboRaceLog.Finish();
        if (raceStarted)
        {
            rewardUntil = Environment.TickCount64 + 15000;
            StatsSessionClock.MarkChocoboRacingActive();
            C.UpdateStats(stats =>
            {
                stats.ChocoboRacesRun++;
                if (won)
                {
                    stats.ChocoboRaceWins++;
                }
            });
            if (!Cfg.WinsOnly || won)
            {
                racesDone++;
            }

            C.Save();
        }

        resultHandled = true;
        addon->LeaveButton->ClickAddonButton(&addon->AtkUnitBase);
        cooldownArmed = true;
        rankCheckPending = true;
        // Stop at Rank 40 sets an effective rank goal while RankGoal stays 0. The race-count limit must not end that run.
        if (EffectiveRankGoal == 0 && RemainingRaces == 0 && !GoldSaucerGateRunner.Owns(ModuleNames.ChocoboRacing))
        {
            finishPending = true;
        }
    }

    private static void TickRewards()
    {
        if (!IsWaitingForReward)
        {
            return;
        }

        var mgp = ChocoboRaceReader.GetMgp();
        if (mgp > lastMgp)
        {
            var gained = mgp - lastMgp;
            C.UpdateStats(stats => stats.ChocoboRaceMGP += gained);
            C.Save();
            rewardUntil = 0;
        }

        lastMgp = mgp;
    }

    private static void TickConfirm()
    {
        if (!TryGetAddonMaster<AddonMaster.ContentsFinderConfirm>(out var confirm) || !confirm.IsAddonReady)
        {
            return;
        }

        var popped = ContentsFinder.Instance()->QueueInfo.PoppedQueueEntry;
        if (!EzThrottler.Throttle("Saucy.ChocoboRacing.Commence", 2000))
        {
            return;
        }

        var isRace = IsRacePop(popped);
        Svc.Log.Information($"[ChocoboRacing] Pop-up: {popped.ContentType} {popped.Id}, accepting: {isRace}");
        if (isRace)
        {
            confirm.Commence();
        }
    }

    // The server swaps the queued race: Random becomes a hidden roulette (26-38), a single track becomes a regular duty, so the enum alone misses the pop.
    private static bool IsRacePop(ContentsId popped) => popped.ContentType switch
    {
        ContentsType.Roulette => popped.Id is >= (uint)ChocoboRaceRoulette.SagoliiRoad and <= 38,
        ContentsType.Regular => Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(popped.Id) is { } duty &&
                                ChocoboRaceTrack.IsRaceTerritory(duty.TerritoryType.RowId),
        _ => false
    };

    private static void TickQueue()
    {
        if (Svc.Condition[ConditionFlag.InDutyQueue] || Svc.Condition[ConditionFlag.WaitingForDutyFinder])
        {
            Status = "In queue";
            return;
        }

        if (!Player.Interactable || !IsScreenReady() ||
            Svc.Condition[ConditionFlag.BoundByDuty56] ||
            Svc.Condition[ConditionFlag.BetweenAreas] ||
            Svc.Condition[ConditionFlag.BetweenAreas51] ||
            Svc.Condition[ConditionFlag.WaitingForDuty] ||
            Environment.TickCount64 < nextQueueAt ||
            finishPending ||
            !GoldSaucerGateRunner.MayQueue(ModuleNames.ChocoboRacing))
        {
            Status = "Waiting";
            return;
        }

        if (EffectiveRankGoal > 0 && !CheckRankGoal())
        {
            return;
        }

        ChocoboRaceLog.RequestChocobo();
        Status = "Queuing";
        DutyFinderJoin.ResetOptions();
        var agent = AgentContentsFinder.Instance();
        if (!TryGetAddonByName<AtkUnitBase>("ContentsFinder", out var finder) || !finder->IsReady() || !IsConfiguredRace(agent->SelectedDuty))
        {
            if (EzThrottler.Throttle("Saucy.ChocoboRacing.OpenFinder", 2500))
            {
                agent->OpenRouletteDuty((byte)Track);
            }

            return;
        }

        if (agent->SelectedContent.Count != 1 || !IsConfiguredRace(agent->SelectedContent[0]))
        {
            if (EzThrottler.Throttle("Saucy.ChocoboRacing.TickRace", 1000))
            {
                TickRaceCheckbox(agent, finder);
            }

            return;
        }

        var join = finder->GetComponentButtonById(JoinButtonNodeId);
        if (join != null && join->IsEnabled && join->AtkResNode->IsVisible() && EzThrottler.Throttle("Saucy.ChocoboRacing.Join", 5000))
        {
            join->ClickAddonButton(finder);
        }
    }

    private static bool CheckRankGoal()
    {
        var goal = EffectiveRankGoal;
        if (goal <= 0)
        {
            return true;
        }

        if (!rankCheckPending)
        {
            if (RaceChocobo.IsLoaded && RaceChocobo.Progress.Rank >= goal)
            {
                return StopForRank();
            }

            if (!RaceChocobo.IsLoaded)
            {
                rankCheckPending = true;
            }
            else
            {
                return true;
            }
        }

        if (rankCheckUntil == 0)
        {
            rankCheckUntil = Environment.TickCount64 + RankCheckMs;
            if (!RaceChocobo.IsLoaded || RaceChocobo.Progress == progressBeforeRace)
            {
                RaceChocobo.Request();
            }
        }

        if (!RaceChocobo.IsLoaded && Environment.TickCount64 < rankCheckUntil)
        {
            Status = "Checking your chocobo's rank";
            return false;
        }

        if (RaceChocobo.IsLoaded && RaceChocobo.Progress.Rank >= goal && IsWaitingForReward)
        {
            return false;
        }

        rankCheckPending = false;
        rankCheckUntil = 0;
        if (!RaceChocobo.IsLoaded || RaceChocobo.Progress.Rank < goal)
        {
            return true;
        }

        return StopForRank();
    }

    private static bool StopForRank()
    {
        if (GoalRun.Active)
        {
            Svc.Log.Information($"[ChocoboRacing] Target breeding stopped racing at rank {RaceChocobo.Progress.Rank}");
        }
        else if (Cfg.RankGoal > 0 && RaceChocobo.Progress.Rank >= Cfg.RankGoal)
        {
            Svc.Chat.Print(Loc.Format(ChatStrings.YourChocoboReachedRankXChocoboRacingIsOffNextY, Cfg.RankGoal,
                RaceChocobo.Describe(RaceChocobo.GetSteps()[0])));
        }
        else
        {
            Svc.Log.Information($"[ChocoboRacing] Stopped at rank {RaceChocobo.Progress.Rank}");
            Svc.Chat.Print(ChatStrings.ChocoboRacingStoppedAtRank40);
        }

        SetEnabled(false);
        return false;
    }

    private static bool IsConfiguredRace(ContentsId duty) =>
        duty.ContentType == ContentsType.Roulette && duty.Id == (uint)Track;

    private static void TickRaceCheckbox(AgentContentsFinder* agent, AtkUnitBase* finder)
    {
        for (var i = 0; i < agent->ContentList.Count; i++)
        {
            var entry = agent->ContentList[i].Value;
            if (entry != null && IsConfiguredRace(entry->Id))
            {
                Callback.Fire(finder, true, 3, (uint)(i + 1));
                return;
            }
        }
    }

    public static void DisableConflictingModules(string label, bool keepGateRunner = false)
    {
        void Disabled(string name) => DuoLog.Warning(Loc.Format(ChatStrings.DisabledXToEnableX, Loc.T(name), Loc.T(label)));

        foreach (var (module, name) in GoldSaucerArcadeMachineHelper.All
                     .Select(static machine => (GoldSaucerArcadeMachineHelper.GetModuleName(machine), GoldSaucerArcadeMachineHelper.GetDisplayName(machine)))
                     .Append((ModuleNames.KeyboundBrawler, ModuleDisplayNames.KeyboundBrawler)))
        {
            if (C.IsModuleEnabled(module))
            {
                C.SetModuleEnabled(module, false);
                Disabled(name);
            }
        }

        KeyboundBrawlerAutomation.KeyboundBrawlerAutoQueue = false;
        Mahjong.MahjongSession.StopForConflict(label);
        if (TriadRunSession.ModuleEnabled)
        {
            TriadRunSession.ModuleEnabled = false;
            Disabled(ModuleDisplayNames.TripleTriad);
        }

        if (GoldSaucerGateRunner.IsRunning && !keepGateRunner)
        {
            GoldSaucerGateRunner.Stop();
            Disabled(ModuleDisplayNames.GateRunner);
        }
    }
}
