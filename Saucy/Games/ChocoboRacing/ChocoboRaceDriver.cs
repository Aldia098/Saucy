using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using ECommons;
using ECommons.GameHelpers;
using ECommons.Reflection;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Saucy.ChocoboRacing;

// Steering, acceleration and item use from Chocoholic by kawaii.
// While driving, the race reads the same movement keys a player presses. HandleInput is left intact:
// jump is read by the chocobo movement code outside that step, and a one-shot race command never reaches it.
internal static unsafe partial class ChocoboRaceDriver
{
    private enum Command
    {
        Forward,
        Left,
        Right,
        Back
    }

    private const int AccelerateOn = 10;
    private const int AccelerateOff = 11;
    private const int TurnLeftOn = 12;
    private const int TurnLeftOff = 13;
    private const int TurnRightOn = 14;
    private const int TurnRightOff = 15;
    private const int JumpCommand = 16;
    private const int BrakeOn = 22;
    private const int BrakeOff = 23;
    private const float StickThreshold = 0.4f; // the game's own threshold for the movement sticks

    private const float SprintBudget = 100f;
    private const float ConserveBudget = 88f;
    private const float BlockRange = 9f;
    private const float CrowdRange = 10f;
    private const long GoAroundCommitMs = 2500;
    private const long DriveStaleMs = 500;
    private const float SteerStart = 0.35f;
    private const float SteerStop = 0.12f;
    private const float LaneSnap = 0.3f; // lanes from the target at which the game likely clamps the chocobo onto it
    private const float TurnAcceleration = 3.4f; // yalms/s², fitted from race logs (2.6 lanes/s² at the median 1.3 yalm lane)
    private const float MinLaneWidth = 0.5f; // yalms; where the outer lanes meet, the spacing says nothing about the turn
    private const float MaxLaneWidth = 2.5f;
    private const float ClearanceLaneWidth = 1.8f; // a collapsed lane reading must not stretch a monster across the track
    private const float DefaultCoastSeconds = 0.8f;
    private const float DefaultReleaseDelay = 0.26f;
    private const float DefaultShortestTurn = 0.45f;
    private const long SlideTimeoutMs = 1500;
    private const float SlideRestart = 0.75f;
    // Steering back soon after a turn needs this many lanes off target. Even a tap is stretched by the server and moves
    // the chocobo 0.1-0.9 lanes, so smaller corrections overshoot the other way and the chocobo sways.
    private const float CounterSteerStart = 1.0f;
    private const long CounterSteerWindowMs = 2000;
    private const float CornerLookAhead = 40f; // yalms of track to find the inside lane over, with no preferred lane
    private const float CornerMinSaving = 1.5f; // yalms the inside lane must save over that stretch to count as a corner
    private const float CornerSwitchMargin = 0.5f; // yalms another lane must be shorter by to become the inside lane
    private const long InsideLaneCheckMs = 250;
    private const float TargetRange = 60f; // yalms ahead to commit to a panel or box
    private const float PickupLookRange = 90f; // coffers are seen before a far monster dodge at about 74 yalms
    private const float HazardRange = 120f; // higher-class chocobos are faster, so traps and hazards are seen earlier
    private const float CloseHazardGap = 42f; // inside this, an overlapping hazard is handled before a coffer
    private const float HazardClusterGap = 14f; // panels or hazards this close along the track are one wall or pack
    private const float ChestItemRange = 25f;
    private const float TapDistance = 0.5f; // yalms the shortest turn moves the chocobo sideways, median from race logs
    private const long BlockedAfterMs = 700;
    private const float BlockedSpeed = 0.3f;
    private const float PanelHalfWidth = 1.5f; // lanes either side of a purple panel it can still catch the chocobo
    private const float RedPanelHalfWidth = 3.5f; // one hit was 3.43 lanes away; clean passes cluster at 3.1 to 3.2
    private const float MonsterClearance = 1.8f; // lanes either side of a monster body
    private const float PanelRadius = 1.45f; // yalms from a panel centre to the old leading edge
    private const float PanelTriggerRadius = 5.0f; // red and purple hits landed near gap 5, before the centre
    private const float RedPanelSequenceGap = 45f; // three red panels sit about 20 yalms apart
    private const float JumpOverDistance = 8f; // minimum yalms used only as a floor with the current speed
    private const float JumpClearSeconds = 0.50f; // lead time from the jump command to clearing the leading edge
    private const float ThreatReactLanes = 1.1f; // extra lanes so a panel stays a threat when the curve skews its lateral
    private const float PickupSnap = 0.12f;
    private const float PickupSteerStart = 0.16f;
    private const float SecondsPerLaneChange = 0.55f;
    private const float TrackPerLaneChange = 3f;
    private const uint Heavy = 630;
    private const uint Tireless = 631;
    private const uint Frenzied = 632;
    private const uint SuperSprint = 1058;
    public const uint SuperSprintAbility = 58;
    private const int SprintBoost = 2;
    private const int KeyDown = 3; // Dalamud key state used by Chocoholic while a race key is held
    private const long JumpHoldMs = 220; // jump is read outside HandleInput, so the key stays down across frames
    private const long BindRefreshMs = 5000;
    private static readonly uint[] Enfeebled = [Heavy, Frenzied, 633, 634, 635]; // Lamed, Silenced, Distracted

    private static Hook<RaceChocoboDirector.Delegates.HandleInput>? handleInputHook;
    private static readonly HashSet<Command> Wanted = [];
    private static readonly HashSet<VirtualKey> InjectedKeys = [];
    private static readonly Dictionary<InputId, VirtualKey> DriveBinds = [];
    private static long bindsReadAt;
    private static bool driveBindsReady;
    private static bool loggedBindFallback;
    private static long jumpUntil;
    private static bool lastJumpWasHazard;
    private static bool pendingPanelJump;
    private static ulong pathBlockCoffer;
    private static long pathBlockSince;
    private static ulong resumeCoffer;
    private static bool fallbackJumpSent;
    private static long lastDriveAt;
    private static RaceStart start;
    internal static RaceStart Start => start;
    internal static bool SteeringAllowed { get; private set; }
    private static bool sprinting;
    private static int goAroundLane = -1;
    private static long goAroundUntil;
    private static Command? steering;
    private static long steeringSince;
    private static float steeringFromSpeed;
    private static long settleUntil;
    private static float lastLateral = float.NaN;
    private static float lateralSpeed;
    private static float learnedLead = float.NaN; // kept between races, as are the samples below
    private static readonly List<float> ReleaseDelays = [];
    private static long releasedAt;
    private static int lastServerTurn;
    private static int insideLane = -1;
    private static long insideLaneCheckedAt;
    private static (int Sign, long At) lastTurnEnd; // the server's last turn, from when it ended
    private static long serverTurnSince;
    private static readonly List<float> ShortestTurns = [];
    private static (float Lateral, float Speed, long At)? drift;
    private static (ulong Id, bool Bad, int DodgeLane)? commitment;
    private static bool aligningPickup;
    private static bool holdingJumpLane;
    private static float raceSpeed = 12f;
    private static float peakSpeed = 12f;
    private static Vector3 lastSpeedPos;
    private static long lastSpeedAt;
    private static readonly Dictionary<ulong, (Vector3 Position, long At, float Lateral)> HazardMotion = [];

    public static bool IsPausedForManualInput => !EzThrottler.Check("Saucy.ChocoboRacing.ManualInput");

    public static float ManualPauseSecondsLeft => EzThrottler.GetRemainingTime("Saucy.ChocoboRacing.ManualInput") / 1000f;

    public static int CurrentLane { get; private set; } = -1;

    internal static float CurrentSpeed => raceSpeed;
    internal static bool SpeedMeasured => !Cfg.UsePredictiveDriver || SpeedWindow.Measured;

    // Jump hold is the same window the driver already uses. Diagnostics read it; driving does not.
    internal static bool JumpInAir => JumpHeld();

    private static ChocoboRacingSettings Cfg => C.ChocoboRacing;

    // For the debug overlay.
    internal readonly record struct SteerState(
        float Lateral, float? Target, float Rest, int Steering, int ServerTurn, bool Sliding, string Reason, ulong? ObjectId, bool ObjectBad);

    public static SteerState? State { get; private set; }

    private static string steerReason = "";

    private static bool IsDriving => lastDriveAt != 0 && Environment.TickCount64 - lastDriveAt < DriveStaleMs;

    // No movement during the countdown. Prepare the key bindings outside
    // the first racing tick and remember which race the player entered.
    internal static void PrepareStart()
    {
        if (!Cfg.UsePredictiveDriver || !ChocoboRaceReader.TryGetDirector(out var director) ||
            director->State != RaceChocoboDirector.RaceState.Countdown || director->IsTutorial ||
            !ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out _)) return;
        RefreshDriveBinds();
        start.Prepare((nint)director, Environment.TickCount64);
    }

    public static void EnableHook()
    {
        if (handleInputHook != null)
        {
            return;
        }

        try
        {
            handleInputHook = Svc.Hook.HookFromAddress<RaceChocoboDirector.Delegates.HandleInput>(RaceChocoboDirector.Addresses.HandleInput.Value, HandleInputDetour);
            handleInputHook.Enable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[ChocoboRacing] Could not hook RaceChocoboDirector.HandleInput");
            DisableHook();
        }
    }

    public static void DisableHook()
    {
        Release();
        handleInputHook?.Dispose();
        handleInputHook = null;
    }

    public static void Drive()
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director) ||
            director->State != RaceChocoboDirector.RaceState.Racing ||
            !ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes) ||
            !GenericHelpers.IsScreenReady())
        {
            Release();
            return;
        }

        ChocoboRaceCourse.Update(Svc.ClientState.TerritoryType, director, lanes, Player.Position);
        ChocoboRaceCofferTrial.BeginFrame();
        TrackRaceSpeed();
        var hasRacer = ChocoboRaceReader.TryGetLocalRacer(out var racer);
        if (hasRacer && racer.HasFinished)
        {
            ChocoboRaceDiag.FinishReading(ChocoboRaceReader.GetStaminaPercent(racer));
            ChocoboRaceDiag.Tick();
            Release();
            return;
        }

        if (hasRacer && Cfg.UsePredictiveDriver) UpdatePace(director, racer, lanes);
        // An item can be used in this same frame, before the end-of-frame observations.
        var heldAtEntry = director->HeldItem;
        var commands = new HashSet<Command>();
        var position = Player.Position;
        var inCircle = ChocoboRaceTrack.IsInNoSteerArea(Svc.ClientState.TerritoryType, position);
        var opening = hasRacer && Cfg.UsePredictiveDriver && director->Progress is >= 0 and < 0.12f;
        var earlySteer = false;
        if (opening && inCircle && director->Progress > 0 && lanes.Count >= 2)
        {
            var nearest = ChocoboRaceTrack.GetClosestLaneIndex(lanes, position, out var precise);
            var measuredLane = ChocoboRaceTrack.TryGetLateral(lanes, position, out var lat) ? lat : float.NaN;
            earlySteer = start.CanSteer(Environment.TickCount64, director->Progress * 100, precise, nearest,
                lanes.Count - 1, measuredLane, ChocoboRaceTrack.GetLaneWidth(lanes, position),
                ChocoboRaceTrack.GetDistanceAlong(lanes[lanes.Count / 2], position));
        }
        SteeringAllowed = !IsPausedForManualInput && (!inCircle || earlySteer);
        if (hasRacer && ShouldSprint(racer))
        {
            commands.Add(Command.Forward);
        }
        else if (hasRacer && ShouldBrake(racer))
        {
            commands.Add(Command.Back);
        }

        if (IsPausedForManualInput)
        {
            StopSteering();
        }
        else if (SteeringAllowed)
        {
            var currentLane = ChocoboRaceTrack.GetClosestLaneIndex(lanes, Player.Position, out _);
            CurrentLane = currentLane;
            UseRaceActions(lanes);
            // A collapsed outer-lane projection used to skip every coffer and trap for that stretch.
            if (!ChocoboRaceTrack.TryGetLateral(lanes, Player.Position, out var lateral))
            {
                if (currentLane < 0)
                {
                    StopSteering();
                    JumpHazardsWithoutSteering(lanes);
                    lateral = float.NaN;
                }
                else
                {
                    lateral = currentLane;
                }
            }

            if (!float.IsNaN(lateral))
            {
                var laneWidth = Math.Clamp(ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position), MinLaneWidth, MaxLaneWidth);
                ChocoboRaceDiag.NotePose(lateral, currentLane, raceSpeed, steerReason);
                var steerTarget = GetSteerTarget(lanes, currentLane, lateral, opening);
                ChocoboRaceDiag.NoteAim(steerTarget);
                Steer(lateral, steerTarget, hasRacer ? ServerTurn(racer) : 0, laneWidth, commands);
                ChocoboRaceDiag.NotePose(lateral, currentLane, raceSpeed, steerReason);
            }
        }
        else
        {
            StopSteering();
            CurrentLane = ChocoboRaceTrack.GetClosestLaneIndex(lanes, Player.Position, out _);
            // Super Sprint at the start is gated inside ShouldUseAbility; other items and abilities can still fire here.
            UseRaceActions(lanes);
            // Steering stays off in the start and finish circles, but a trap there still has to be jumped.
            ChocoboRaceDiag.NotePose(CurrentLane, CurrentLane, raceSpeed, "no-steer");
            JumpHazardsWithoutSteering(lanes);
        }

        var ourLateral = ChocoboRaceTrack.TryGetLateral(lanes, Player.Position, out var measured) ? measured : CurrentLane;
        NoteNearbyCauses(lanes);
        if (hasRacer)
        {
            ChocoboRaceCofferTrial.Observe(Svc.ClientState.TerritoryType, ChocoboRaceReader.GetStaminaPercent(racer), racer.StatusFlags, ourLateral, Cfg.LearnRaceChoices);
        }

        ChocoboRaceCofferTrial.FinishFrame(Svc.ClientState.TerritoryType,
            director->HeldItem != 0 ? director->HeldItem : heldAtEntry, ourLateral, Cfg.LearnRaceChoices);
        if (commands.Contains(Command.Forward) && !IsPausedForManualInput)
            start.Requested(Environment.TickCount64, firstInput: false);
        ChocoboRaceDiag.Tick(heldAtEntry);
        Wanted.Clear();
        Wanted.UnionWith(commands);
        lastDriveAt = Environment.TickCount64;
        if (IsPausedForManualInput)
        {
            ClearDriveKeys();
        }
        else
        {
            ApplyDriveKeys();
        }
    }

    public static void Release()
    {
        Wanted.Clear();
        jumpUntil = 0;
        fallbackJumpSent = false;
        ClearDriveKeys();
        lastDriveAt = 0;
        start = default;
        SteeringAllowed = false;
        CurrentLane = -1;
        sprinting = false;
        goAroundLane = -1;
        goAroundUntil = 0;
        settleUntil = 0;
        commitment = null;
        aligningPickup = false;
        holdingJumpLane = false;
        insideLane = -1;
        insideLaneCheckedAt = 0;
        lastSpeedAt = 0;
        raceSpeed = 12f;
        peakSpeed = 12f;
        HazardMotion.Clear();
        ResetPlanner();
        StopSteering();
    }

    private static void StopSteering()
    {
        steering = null;
        lastLateral = float.NaN;
        lateralSpeed = 0f;
        drift = null;
        releasedAt = 0;
        lastServerTurn = 0;
        lastTurnEnd = default;
        serverTurnSince = 0;
        State = null;
    }

    private static void HandleInputDetour(RaceChocoboDirector* director)
    {
        try
        {
            var driving = IsDriving;
            var racing = director != null && director->State == RaceChocoboDirector.RaceState.Racing;
            var launch = !driving && racing && Cfg.UsePredictiveDriver &&
                start.CanStart((nint)director, Environment.TickCount64, racing, director->RacersLoaded, IsPausedForManualInput) &&
                GenericHelpers.IsScreenReady() && ChocoboRaceReader.TryGetLocalRacer(out var self) && !self.HasFinished;
            if (!racing || (!driving && !launch) || !IsRacingChocobo())
            {
                ClearDriveKeys();
                handleInputHook!.Original(director);
                return;
            }

            if (HasManualInput())
            {
                EzThrottler.Throttle("Saucy.ChocoboRacing.ManualInput", 2000, true);
            }

            if (IsPausedForManualInput)
            {
                jumpUntil = 0;
                ClearDriveKeys();
                handleInputHook!.Original(director);
                return;
            }

            if (launch)
            {
                // The normal planner takes over at its first tick. Keep the
                // manual-input check above this block, including at the gun.
                lastDriveAt = Environment.TickCount64;
                start.Requested(lastDriveAt, firstInput: true);
                Wanted.Clear();
                Wanted.Add(Command.Forward);
            }

            // Feed the binds the race already reads, then let HandleInput run. Replacing this step and
            // sending race commands skipped the movement code that actually jumps the chocobo.
            if (DriveBindsReady())
            {
                ApplyDriveKeys();
                handleInputHook!.Original(director);
                return;
            }

            ClearDriveKeys();
            Apply(director, ref director->IsAccelerating, Wanted.Contains(Command.Forward), AccelerateOn, AccelerateOff);
            Apply(director, ref director->IsTurningLeft, Wanted.Contains(Command.Left), TurnLeftOn, TurnLeftOff);
            Apply(director, ref director->IsTurningRight, Wanted.Contains(Command.Right), TurnRightOn, TurnRightOff);
            Apply(director, ref director->IsDecelerating, Wanted.Contains(Command.Back), BrakeOn, BrakeOff);
            if (JumpHeld() && !fallbackJumpSent)
            {
                fallbackJumpSent = true;
                director->SendEventCommand(JumpCommand);
            }

            if (!JumpHeld())
            {
                fallbackJumpSent = false;
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[ChocoboRacing] HandleInput detour failed");
            ClearDriveKeys();
            handleInputHook!.Original(director);
        }
    }

    private static void Apply(RaceChocoboDirector* director, ref bool active, bool wanted, int on, int off)
    {
        if (wanted == active)
        {
            return;
        }

        director->SendEventCommand(wanted ? on : off);
        active = wanted;
    }

    private static bool IsRacingChocobo()
    {
        var player = Control.GetLocalPlayer();
        return player != null && player->Mode == CharacterModes.RaceChocobo;
    }

    // The same inputs HandleInput reads.
    private static bool HasManualInput()
    {
        var input = UIInputData.Instance();
        if (input == null)
        {
            return false;
        }

        var stickX = input->GetAxisInput(3) / 100f;
        var stickY = input->GetAxisInput(4) / 100f;
        // Keys Saucy is holding are the race controls, not the player taking over.
        return MathF.Abs(stickX) >= StickThreshold || MathF.Abs(stickY) >= StickThreshold ||
               PlayerHolding(input, InputId.MOVE_FORE) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_MAP_ZOOM) ||
               PlayerHolding(input, InputId.MOVE_LEFT) ||
               PlayerHolding(input, InputId.MOVE_STRIFE_L) ||
               PlayerHolding(input, InputId.MOVE_RIGHT) ||
               PlayerHolding(input, InputId.MOVE_STRIFE_R) ||
               PlayerHolding(input, InputId.MOVE_BACK) ||
               (input->IsInputIdPressedIgnoreGamepadModifier(InputId.JUMP) && !JumpHeld()) ||
               (input->IsInputIdPressedIgnoreGamepadModifier(InputId.PAD_JUMPANDCANCELCAST) && !JumpHeld());
    }

    private static bool PlayerHolding(UIInputData* input, InputId id) =>
        input->IsInputIdDownIgnoreGamepadModifier(id) && !InjectedInput(input, id);

    private static bool InjectedInput(UIInputData* input, InputId id) =>
        TryReadBind(input, id, out var key) && InjectedKeys.Contains(key);

    private static bool JumpHeld() => Environment.TickCount64 < jumpUntil;

    private static bool DriveBindsReady()
    {
        RefreshDriveBinds();
        return driveBindsReady;
    }

    private static void RefreshDriveBinds()
    {
        var now = Environment.TickCount64;
        if (driveBindsReady && now - bindsReadAt < BindRefreshMs)
        {
            return;
        }

        bindsReadAt = now;
        DriveBinds.Clear();
        var input = UIInputData.Instance();
        if (input == null)
        {
            driveBindsReady = false;
            return;
        }

        ReadBind(input, InputId.MOVE_FORE);
        ReadBind(input, InputId.MOVE_BACK);
        ReadBind(input, InputId.MOVE_LEFT);
        ReadBind(input, InputId.MOVE_RIGHT);
        ReadBind(input, InputId.MOVE_STRIFE_L);
        ReadBind(input, InputId.MOVE_STRIFE_R);
        ReadBind(input, InputId.JUMP);
        driveBindsReady = DriveBinds.ContainsKey(InputId.MOVE_FORE) &&
                          DriveBinds.ContainsKey(InputId.JUMP) &&
                          (DriveBinds.ContainsKey(InputId.MOVE_LEFT) || DriveBinds.ContainsKey(InputId.MOVE_STRIFE_L)) &&
                          (DriveBinds.ContainsKey(InputId.MOVE_RIGHT) || DriveBinds.ContainsKey(InputId.MOVE_STRIFE_R));
        if (!driveBindsReady && !loggedBindFallback)
        {
            loggedBindFallback = true;
            Svc.Log.Warning("[ChocoboRacing] Race movement keys are unbound or use a modifier; falling back to race commands");
        }
    }

    private static void ReadBind(UIInputData* input, InputId id)
    {
        if (TryReadBind(input, id, out var key))
        {
            DriveBinds[id] = key;
        }
    }

    private static bool TryReadBind(UIInputData* input, InputId id, out VirtualKey key)
    {
        key = VirtualKey.NO_KEY;
        var bind = input->GetKeybind(id);
        if (bind == null)
        {
            return false;
        }

        foreach (var setting in bind->KeySettings)
        {
            if (setting.Key == SeVirtualKey.NO_KEY || setting.KeyModifier != KeyModifierFlag.None)
            {
                continue;
            }

            key = (VirtualKey)(byte)setting.Key;
            return key != VirtualKey.NO_KEY;
        }

        return false;
    }

    // Hold the same keys LatihasChocobo and Chocoholic hold, so the race and the jump reader both see them.
    private static void ApplyDriveKeys()
    {
        if (!DriveBindsReady())
        {
            return;
        }

        var left = Wanted.Contains(Command.Left) && !Wanted.Contains(Command.Right);
        var right = Wanted.Contains(Command.Right) && !Wanted.Contains(Command.Left);
        SetBoundKey(InputId.MOVE_FORE, Wanted.Contains(Command.Forward));
        SetBoundKey(InputId.MOVE_BACK, Wanted.Contains(Command.Back));
        SetBoundKey(InputId.MOVE_LEFT, left);
        SetBoundKey(InputId.MOVE_STRIFE_L, left);
        SetBoundKey(InputId.MOVE_RIGHT, right);
        SetBoundKey(InputId.MOVE_STRIFE_R, right);
        SetBoundKey(InputId.JUMP, JumpHeld());
    }

    private static void SetBoundKey(InputId id, bool down)
    {
        if (!DriveBinds.TryGetValue(id, out var key))
        {
            return;
        }

        if (down)
        {
            DalamudReflector.SetKeyState(key, KeyDown);
            InjectedKeys.Add(key);
            return;
        }

        // Left and strafe often share one key. Releasing one bind must not lift the other.
        if (!InjectedKeys.Contains(key) || KeyStillWanted(key))
        {
            return;
        }

        InjectedKeys.Remove(key);
        DalamudReflector.SetKeyState(key, 0);
    }

    private static bool KeyStillWanted(VirtualKey key)
    {
        var left = Wanted.Contains(Command.Left) && !Wanted.Contains(Command.Right);
        var right = Wanted.Contains(Command.Right) && !Wanted.Contains(Command.Left);
        return (BindUses(InputId.MOVE_FORE, key) && Wanted.Contains(Command.Forward)) ||
               (BindUses(InputId.MOVE_BACK, key) && Wanted.Contains(Command.Back)) ||
               (BindUses(InputId.MOVE_LEFT, key) && left) ||
               (BindUses(InputId.MOVE_STRIFE_L, key) && left) ||
               (BindUses(InputId.MOVE_RIGHT, key) && right) ||
               (BindUses(InputId.MOVE_STRIFE_R, key) && right) ||
               (BindUses(InputId.JUMP, key) && JumpHeld());
    }

    private static bool BindUses(InputId id, VirtualKey key) =>
        DriveBinds.TryGetValue(id, out var bound) && bound == key;

    private static void ClearDriveKeys()
    {
        foreach (var key in InjectedKeys)
        {
            DalamudReflector.SetKeyState(key, 0);
        }

        InjectedKeys.Clear();
    }

    // Pacing from wahcobo by wah. Dynamic mode replaces the fixed final-sprint percentage.
    private static bool ShouldSprint(RaceChocoboDirector.Racer racer) =>
        Cfg.DynamicStaminaManagement ? Cfg.UsePredictiveDriver ? Pace.Current.Push : ShouldSprintDynamic(racer) : ShouldSprintFixed(racer);

    private static bool ShouldSprintFixed(RaceChocoboDirector.Racer racer)
    {
        var progress = ChocoboRaceReader.GetProgressPercent();
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        if (ChocoboRaceReader.HasStatus(racer, Tireless) || ChocoboRaceReader.HasStatus(racer, SuperSprint) ||
            racer.HasStatus(SprintBoost))
        {
            return true;
        }

        // FinalSprintPercent used to force the sprint even when the stamina left could not cover the finish.
        // Keep the sprint only while the remaining stamina still covers the track left, with a small reserve.
        if (progress >= Cfg.FinalSprintPercent)
        {
            return stamina > 3f && stamina + 4f >= 100f - progress;
        }

        if (stamina <= 3)
        {
            return false;
        }

        var budget = stamina + progress;
        var run = progress / 100f;
        var ease = ConserveBudget + (99f - ConserveBudget) * run * run;
        sprinting = budget >= (sprinting ? ease : MathF.Max(ease, SprintBudget));
        return sprinting;
    }

    private static bool ShouldSprintDynamic(RaceChocoboDirector.Racer racer)
    {
        var progress = ChocoboRaceReader.GetProgressPercent();
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        var remaining = Math.Max(0f, 100f - progress);
        if (StaminaIsFree(racer))
        {
            sprinting = true;
            return true;
        }

        // Close enough that the stamina left covers the finish with a little spare: hold the sprint.
        if (stamina > 3f && (stamina >= remaining + 8f || (remaining <= 12f && stamina + 2f >= remaining)))
        {
            sprinting = true;
            return true;
        }

        if (IsLathered(racer) || stamina <= 3f)
        {
            sprinting = false;
            return false;
        }

        // Spend stamina against the race still left. The buffer shrinks toward the finish so the bird
        // arrives near empty instead of running dry early or keeping a large unused reserve.
        var buffer = 3f + 5f * (remaining / 100f);
        var threshold = remaining * 0.9f + buffer;
        sprinting = stamina >= (sprinting ? threshold - 5f : threshold);
        return sprinting;
    }

    internal static string PaceState => !Cfg.UsePredictiveDriver ? "" :
        $" need={Pace.Current.Cost:F2} covered={Pace.ProtectedDistance:F2} auto={(Pace.Current.Super ? 1 : 0)}" +
        $" delta={Pace.Travelled:F2} budget={Pace.Spendable:F2} floor={Pace.SpeedFloor:F1} recover={(Pace.Recovering ? 1 : 0)} pulses={Pace.RecoveryCount}";

    private static bool ShouldBrake(RaceChocoboDirector.Racer racer)
    {
        if (Cfg.UsePredictiveDriver && Cfg.DynamicStaminaManagement) return Pace.Current.Brake;
        if (!Cfg.DynamicStaminaManagement || StaminaIsFree(racer) || !IsLathered(racer))
        {
            return false;
        }

        var remaining = Math.Max(0f, 100f - ChocoboRaceReader.GetProgressPercent());
        return ChocoboRaceReader.GetStaminaPercent(racer) + 2f < remaining;
    }

    private static bool StaminaIsFree(RaceChocoboDirector.Racer racer) =>
        ChocoboRaceReader.HasStatus(racer, Tireless) || ChocoboRaceReader.HasStatus(racer, SuperSprint) ||
        racer.HasStatus(SprintBoost) ||
        ChocoboRaceReader.GetHudState() is RaceHudState.Tireless or RaceHudState.Sprint;

    private static bool IsLathered(RaceChocoboDirector.Racer racer) =>
        ChocoboRaceReader.GetHudState() == RaceHudState.Lathered || ChocoboRaceReader.GetStaminaPercent(racer) <= 0.5f;

    private static void TrackRaceSpeed()
    {
        var now = Environment.TickCount64;
        var position = Player.Position;
        if (Cfg.UsePredictiveDriver)
        {
            raceSpeed = SpeedWindow.Update(now, position.X, position.Z);
            peakSpeed = Math.Max(raceSpeed, peakSpeed - 10f * Math.Max(0, now - lastSpeedAt) / 1000f);
            lastSpeedAt = now;
            lastSpeedPos = position;
            return;
        }
        if (lastSpeedAt != 0)
        {
            var dt = (now - lastSpeedAt) / 1000f;
            if (dt is > 0.008f and < 0.35f)
            {
                var instant = Vector3.Distance(position, lastSpeedPos) / dt;
                if (instant is > 1f and < 35f)
                {
                    // Follow acceleration quickly so a sprint does not jump late, and follow a slowdown
                    // quickly so a leftover high speed does not jump early.
                    var blend = instant > raceSpeed ? 0.6f : 0.45f;
                    raceSpeed += (instant - raceSpeed) * blend;
                    peakSpeed = Math.Max(peakSpeed, instant);
                }
            }

            peakSpeed = Math.Max(raceSpeed, peakSpeed - 10f * dt);
        }

        lastSpeedPos = position;
        lastSpeedAt = now;
    }

    private static float JumpSpeed() => Math.Clamp(Math.Max(raceSpeed, peakSpeed * 0.9f), 6f, 32f);

    private static float JumpLead(float minimum)
    {
        var pingSeconds = Math.Max(0, Cfg.PingCorrection) * 0.05f;
        var speed = JumpSpeed();
        // 0.03s covers the frame between deciding to jump and the movement code reading the held jump key.
        var lead = speed * (JumpClearSeconds + pingSeconds + 0.03f);
        var floor = Math.Max(minimum * 0.7f, speed * 0.34f);
        return Math.Clamp(Math.Max(floor, lead), floor, 20f);
    }

    // Turns build sideways speed while the server applies them, and the chocobo slides on afterwards. The server ends a
    // turn late and stretches taps, so turns are let go when the predicted resting point reaches the target.
    private static void Steer(float lateral, float? target, int serverTurn, float laneWidth, HashSet<Command> commands)
    {
        var dt = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()->FrameDeltaTime;
        if (!float.IsNaN(lastLateral) && dt > 0f)
        {
            lateralSpeed = lateralSpeed * 0.7f + (lateral - lastLateral) / dt * 0.3f;
        }

        lastLateral = lateral;
        var now = Environment.TickCount64;
        if (serverTurn != 0 && lastServerTurn == 0)
        {
            serverTurnSince = now;
        }

        if (serverTurn == 0 && lastServerTurn != 0)
        {
            lastTurnEnd = (lastServerTurn, now);
        }

        if (serverTurn == 0 && lastServerTurn != 0 && steering == null)
        {
            var delay = (now - releasedAt) / 1000f;
            var heldAfterStart = (releasedAt - serverTurnSince) / 1000f;
            if (releasedAt > 0 && serverTurnSince > 0 && heldAfterStart < 0.15f)
            {
                AddSample(ShortestTurns, (now - serverTurnSince) / 1000f);
            }
            else if (releasedAt > 0 && heldAfterStart >= 0.6f && delay < 1.5f)
            {
                AddSample(ReleaseDelays, delay);
            }

            drift = (lateral, lateralSpeed, now);
        }

        lastServerTurn = serverTurn;
        if (drift is { } d && serverTurn == 0 && (MathF.Abs(lateralSpeed) < 0.15f * MathF.Abs(d.Speed) || now - d.At > SlideTimeoutMs))
        {
            if (MathF.Abs(d.Speed) > 0.5f)
            {
                var observed = Math.Clamp((lateral - d.Lateral) / d.Speed, 0.05f, 1.5f);
                learnedLead = float.IsNaN(learnedLead) ? observed : learnedLead * 0.7f + observed * 0.3f;
                Svc.Log.Debug($"[ChocoboRacing] Slid {lateral - d.Lateral:F2} lanes after the server ended a turn at {d.Speed:F2} lanes/s; coasting time now {learnedLead:F2}s, release delay {GetReleaseDelay():F2}s, shortest turn {Median(ShortestTurns, DefaultShortestTurn):F2}s");
            }

            drift = null;
        }

        var coast = float.IsNaN(learnedLead) ? DefaultCoastSeconds : learnedLead;
        var releaseDelay = GetReleaseDelay();
        var shortestTurn = Median(ShortestTurns, DefaultShortestTurn);

        float TurnLeft(bool serverStarted) =>
            MathF.Max(releaseDelay, shortestTurn - (serverStarted ? (now - serverTurnSince) / 1000f : 0f));

        float Rest(float seconds, int direction)
        {
            var push = direction * TurnAcceleration / laneWidth; // narrow lanes are crossed faster
            return lateral + lateralSpeed * seconds + 0.5f * push * seconds * seconds + (lateralSpeed + push * seconds) * coast;
        }

        var steeringSign = steering == Command.Right ? 1 : steering == Command.Left ? -1 : 0;
        State = new SteerState(lateral, target, steeringSign != 0 ? Rest(TurnLeft(serverTurn == steeringSign), steeringSign) : Rest(0f, 0), steeringSign,
            serverTurn, drift != null, steerReason, commitment?.Id, commitment?.Bad == true);

        if (steering is { } held)
        {
            var sign = held == Command.Right ? 1 : -1;
            if (now - steeringSince > BlockedAfterMs && (lateralSpeed - steeringFromSpeed) * sign < BlockedSpeed)
            {
                // Blocked by a rail or another chocobo.
                steering = null;
                releasedAt = now;
                settleUntil = now + 400;
                return;
            }

            if (serverTurn != sign && now - steeringSince < 300)
            {
                commands.Add(held);
                return;
            }

            if (target is { } aim && MathF.Abs(aim - lateral) > (aligningPickup ? PickupSnap : LaneSnap) && (aim - Rest(TurnLeft(serverTurn == sign), sign)) * sign > SteerStop)
            {
                commands.Add(held);
                return;
            }

            steering = null;
            releasedAt = now;
            return;
        }

        if (now < settleUntil || serverTurn != 0 || target is not { } goal)
        {
            return;
        }

        var off = goal - Rest(0f, 0);
        var direction = off > 0f ? 1 : -1;
        var counterSteer = direction == -lastTurnEnd.Sign && now - lastTurnEnd.At < CounterSteerWindowMs;
        // A turn is only worth starting if even a tap leaves the chocobo nearer the goal than not turning. The turn model
        // makes a tap about three times too big, which blocked every single lane change, so a measured tap is used here.
        var snap = aligningPickup ? PickupSnap : LaneSnap;
        var start = aligningPickup ? PickupSteerStart : SteerStart;
        if (MathF.Abs(goal - lateral) <= snap ||
            MathF.Abs(off) <= (counterSteer ? CounterSteerStart : drift != null ? SlideRestart : start) ||
            MathF.Abs(off - direction * TapDistance / laneWidth) >= MathF.Abs(off))
        {
            return;
        }

        drift = null;
        steering = direction > 0 ? Command.Right : Command.Left;
        steeringSince = now;
        steeringFromSpeed = lateralSpeed;
        commands.Add(steering.Value);
    }

    private static float GetReleaseDelay() => Median(ReleaseDelays, DefaultReleaseDelay);

    private static float Median(List<float> samples, float fallback)
    {
        if (samples.Count < 3)
        {
            return fallback;
        }

        var sorted = samples.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    private static void AddSample(List<float> samples, float value)
    {
        samples.Add(value);
        if (samples.Count > 30)
        {
            samples.RemoveAt(0);
        }
    }

    private static int ServerTurn(RaceChocoboDirector.Racer racer) => (int)racer.Turn switch
    {
        1 => -1,
        2 => 1,
        _ => 0
    };

    private static float? GetSteerTarget(List<List<Vector3>> lanes, int currentLane, float lateral, bool opening)
    {
        aligningPickup = false;
        holdingJumpLane = false;
        if (Cfg.UsePredictiveDriver && PlanRoute(lanes, lateral, opening, out var proposed))
            return proposed;
        if (opening && Cfg.FreeLane)
        {
            steerReason = "Start: hold clear line";
            return null;
        }
        var target = ChooseTarget(lanes, lateral, out var committed);
        if (committed)
        {
            aligningPickup = commitment?.Bad != true;
            steerReason = commitment?.Bad == true
                ? holdingJumpLane ? "Holding the lane to jump a hazard" : "Dodging a purple or red panel or a hazard"
                : "Going for a panel or box";
            return target;
        }

        var now = Environment.TickCount64;
        // The go-around lane stays the target until the time is up, even once the chocobo is nearest to it. Dropping it
        // halfway across sent the chocobo back, as the racer being passed also counts as ahead in the lane next to it.
        if (goAroundLane >= 0 && goAroundLane < lanes.Count && now < goAroundUntil)
        {
            if (HazardInLane(lanes, goAroundLane))
            {
                goAroundLane = -1;
            }
            else
            {
                steerReason = $"Going around a racer (lane {goAroundLane + 1})";
                var around = ChocoboRaceTrack.GetLaneLateral(lanes, goAroundLane, Player.Position);
                ChocoboRaceDiag.NoteLaneChoice("around", goAroundLane, around);
                return around;
            }
        }

        if (currentLane >= 0 && ChocoboRaceTrack.IsRacerAhead(lanes[currentLane], Player.Position, BlockRange))
        {
            var side = Beside(lanes, currentLane);
            if (!HazardInLane(lanes, side))
            {
                goAroundLane = side;
                goAroundUntil = now + GoAroundCommitMs;
                steerReason = $"Going around a racer (lane {goAroundLane + 1})";
                var around = ChocoboRaceTrack.GetLaneLateral(lanes, goAroundLane, Player.Position);
                ChocoboRaceDiag.NoteLaneChoice("around", goAroundLane, around);
                return around;
            }
        }

        steerReason = target == null ? "Holding course" : Cfg.FreeLane ? $"Taking the inside of the corner (lane {insideLane + 1})" : "Back to the preferred lanes";
        if (target != null && Cfg.FreeLane && insideLane >= 0)
        {
            ChocoboRaceDiag.NoteLaneChoice("inside", insideLane, target.Value);
        }

        return target;
    }

    // The lane next to this one to pass in: one with no racer ahead if there is one, otherwise towards the middle.
    private static int Beside(List<List<Vector3>> lanes, int lane)
    {
        var last = lanes.Count - 1;
        int[] sides = lane > 0 && lane < last
            ? lane <= last / 2 ? [lane + 1, lane - 1] : [lane - 1, lane + 1]
            : [lane == 0 ? 1 : last - 1];
        foreach (var side in sides)
        {
            if (!ChocoboRaceTrack.IsRacerAhead(lanes[side], Player.Position, BlockRange) &&
                !HazardInLane(lanes, side))
            {
                return side;
            }
        }

        return sides[0];
    }

    // Hazards are handled before pickups, and every trap or monster in the same stretch counts. A choice sticks
    // until it is passed. Higher classes line bad panels up across the track, so a blocked lane is jumped.
    private static float? ChooseTarget(List<List<Vector3>> lanes, float lateral, out bool committed)
    {
        committed = false;
        var last = lanes.Count - 1;
        var ahead = Cfg.UsePredictiveDriver ? IdleTargets : AheadObjects(lanes, last);
        pendingPanelJump = PanelJumpNeeded(ahead, lateral);

        if (commitment is { } kept)
        {
            var index = ahead.FindIndex(t => t.Id == kept.Id);
            if (index >= 0)
            {
                var keptTarget = ahead[index];
                if (kept.Bad)
                {
                    // A far dodge used to stick until the hazard was passed, so a coffer that appeared later was never chosen.
                    if (keptTarget.Gap > CloseHazardGap && TryChoosePickup(ahead, lateral, out var pickupLane))
                    {
                        committed = true;
                        return pickupLane;
                    }
                    else
                    {
                        committed = true;
                        if (ShouldHoldJumpLane(ahead, keptTarget, lateral, last))
                        {
                            holdingJumpLane = true;
                            JumpOverThreat(ahead, lateral, last);
                            return lateral;
                        }

                        var dodge = kept.DodgeLane;
                        // A moving hazard, or another panel in the same wall, can occupy the lane picked to dodge.
                        // A nearer monster outside that cluster can occupy it too. Re-pick only while this lane stays blocked.
                        var dodgeHazards = DodgeHazards(ahead);
                        if (LaneBlocked(ahead, dodge, keptTarget.Gap) ||
                            ChocoboRaceDodge.NearerHazardBlocksLane(dodgeHazards, dodge, keptTarget.Gap, keptTarget.Id))
                        {
                            dodge = DodgeLane(ahead, keptTarget, lateral, last, dodgeHazards);
                            commitment = kept with { DodgeLane = dodge };
                        }

                        JumpOverThreat(ahead, lateral, last);
                        return ChocoboRaceTrack.GetLaneLateral(lanes, dodge, Player.Position);
                    }
                }

                // Keep a coffer until the chocobo is past it. A trap on the way, including one already
                // inside 10 yalms, cancels the detour so the chocobo does not run through it.
                var stillClose = keptTarget.Gap > -2.5f;
                // A hazard on the current lane still cancels the coffer only when it is close.
                // A farther monster beside the chocobo used to drop the coffer even when the path to it was the other way.
                var trapOnPath = PathBlocked(ahead, Math.Max(keptTarget.Gap, 0.1f), lateral, keptTarget.Lateral) ||
                                 ahead.Any(t => t.Bad && t.Gap > -1f && t.Gap <= CloseHazardGap && OverlapsPath(t, lateral));
                if (trapOnPath && stillClose && FarMovingBlockOnly(ahead, keptTarget, lateral))
                {
                    if (pathBlockCoffer != keptTarget.Id)
                    {
                        pathBlockCoffer = keptTarget.Id;
                        pathBlockSince = Environment.TickCount64;
                    }

                    // A moving mob far ahead can cross the line for one frame. Keep the coffer unless the block lasts.
                    if (Environment.TickCount64 - pathBlockSince < 300)
                    {
                        trapOnPath = false;
                    }
                }
                else if (!trapOnPath)
                {
                    pathBlockCoffer = 0;
                }

                if (stillClose && !trapOnPath)
                {
                    committed = true;
                    Jump(keptTarget.InAir, keptTarget.Gap);
                    ChocoboRaceDiag.Act("coffer", keptTarget.Id, keptTarget.Gap, keptTarget.Lateral, -1, "keep");
                    return keptTarget.Lateral;
                }

                if (trapOnPath)
                {
                    resumeCoffer = keptTarget.Id;
                }

                ChocoboRaceDiag.Act("drop", keptTarget.Id, keptTarget.Gap, keptTarget.Lateral, -1, trapOnPath ? "trap-on-path" : "passed");
            }

            commitment = null;
        }

        // A hazard inside the close window still wins. A farther hazard waits until a reachable coffer is taken,
        // unless that hazard sits on the way to the coffer.
        if (TryDodgeHazard(ahead, lateral, last, lanes, closeOnly: true, out var closeDodge))
        {
            committed = true;
            return closeDodge;
        }

        if (TryChoosePickup(ahead, lateral, out var chosen))
        {
            committed = true;
            return chosen;
        }

        if (TryDodgeHazard(ahead, lateral, last, lanes, closeOnly: false, out var farDodge))
        {
            committed = true;
            return farDodge;
        }

        var min = Math.Clamp(Cfg.PreferredLaneMin - 1, 0, last);
        var max = Math.Clamp(Cfg.PreferredLaneMax - 1, min, last);
        var minLateral = ChocoboRaceTrack.GetLaneLateral(lanes, min, Player.Position);
        var maxLateral = ChocoboRaceTrack.GetLaneLateral(lanes, max, Player.Position);
        float? fallback = null;
        if (Cfg.FreeLane)
        {
            var inside = GetInsideLane(lanes);
            fallback = inside >= 0 ? ChocoboRaceTrack.GetLaneLateral(lanes, inside, Player.Position) : null;
            if (Cfg.UsePredictiveDriver && fallback is { } curve && Math.Abs(curve - lateral) > 3f)
                fallback = null;
        }
        else if (lateral < minLateral - 0.5f || lateral > maxLateral + 0.5f)
        {
            fallback = lateral < minLateral ? minLateral : maxLateral;
        }

        if (fallback is { } aim)
        {
            foreach (var threat in ahead)
            {
                if (!threat.Bad || threat.Gap > HazardRange)
                {
                    continue;
                }

                var onAim = MathF.Abs(threat.Lateral - aim) < threat.Clearance;
                var onPath = PathBlocked(ahead, threat.Gap + 0.1f, lateral, aim);
                if (!onAim && !onPath)
                {
                    continue;
                }

                var dodge = DodgeLane(ahead, threat, lateral, last);
                commitment = (threat.Id, true, dodge);
                committed = true;
                if (ShouldHoldJumpLane(ahead, threat, lateral, last))
                {
                    holdingJumpLane = true;
                    JumpOverThreat(ahead, lateral, last);
                    return lateral;
                }

                JumpOverThreat(ahead, lateral, last);
                return ChocoboRaceTrack.GetLaneLateral(lanes, dodge, Player.Position);
            }
        }

        return fallback;
    }

    private static List<RaceTarget> AheadObjects(List<List<Vector3>> lanes, int last)
    {
        var ahead = new List<RaceTarget>();
        AddPickups(lanes, ahead);
        AddHazards(lanes, last, ahead);
        ahead.Sort((a, b) => a.Gap.CompareTo(b.Gap));
        return ahead;
    }

    private static void AddPickups(List<List<Vector3>> lanes, List<RaceTarget> ahead)
    {
        foreach (var obj in Svc.Objects)
        {
            var flying = obj.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures);
            if (!flying && !obj.BaseId.EqualsAny(ChocoboRaceTrack.GroundTreasures))
            {
                continue;
            }

            if (!TryMeasure(lanes, obj.Position, out var gap, out var distance, out var lateral) ||
                gap > PickupLookRange || gap < -2.5f)
            {
                continue;
            }

            // Jump only when the coffer is above the track under it. The chocobo's height changes on the
            // slope behind the coffer. If the track height cannot be read, the coffer is not jumped.
            var trackY = 0f;
            var trackKnown = flying && ChocoboRaceTrack.TryGetSurfaceY(lanes, obj.Position, out trackY);

            var aboveTrack = trackKnown ? obj.Position.Y - trackY : float.NaN;
            var decision = flying
                ? ChocoboRaceCofferTrial.Decide(Cfg.LearnRaceChoices, Svc.ClientState.TerritoryType, obj.BaseId, lateral, obj.Position.X, obj.Position.Z, aboveTrack, trackKnown)
                : (Jump: false, Mode: "");
            var inAir = decision.Jump;
            var pickupClear = flying
                ? PanelHalfWidth
                : ChocoboRaceCofferTrial.BoostOffset(Cfg.LearnRaceChoices, Svc.ClientState.TerritoryType, obj.BaseId, obj.Position.X, obj.Position.Z, PanelHalfWidth);
            ahead.Add(new(gap, distance, inAir, obj.GameObjectId, false, false, false, lateral, pickupClear,
                Math.Max(1.1f, obj.HitboxRadius), IsCoffer: flying));
            ChocoboRaceDiag.See(obj, flying ? "coffer" : "panel", gap, lateral, pickupClear, inAir,
                flying ? new ChocoboRaceDiag.CofferHeight(obj.Position.Y, trackY, Player.Position.Y, aboveTrack, trackKnown, decision.Mode) : null);
            if (flying)
            {
                ChocoboRaceCofferTrial.Note(obj.GameObjectId, obj.BaseId, lateral, gap, raceSpeed, obj.Position.X, obj.Position.Z, decision.Mode);
            }
            else
            {
                ChocoboRaceCofferTrial.NotePanel(obj.GameObjectId, obj.BaseId, lateral, gap, raceSpeed, obj.Position.X, obj.Position.Z, bad: false);
            }
        }
    }

    private static void AddHazards(List<List<Vector3>> lanes, int last, List<RaceTarget> ahead)
    {
        var laneWidth = ClearanceWidth(lanes);
        foreach (var obj in Svc.Objects)
        {
            // Red and purple panels are the only bad magicked panels. A failed lateral read used to drop the panel.
            if (!obj.BaseId.EqualsAny(ChocoboRaceTrack.BadTreasures) ||
                !TryMeasure(lanes, obj.Position, out var panelGap, out var panelDistance, out var panelLateral))
            {
                continue;
            }

            // A panel already behind the bird is still useful when a later bump is logged.
            if (panelGap < -2f && panelGap >= -8f)
            {
                ChocoboRaceDiag.NoteBadPanel(obj.BaseId, obj.GameObjectId, panelGap, panelLateral);
            }

            if (panelGap > HazardRange || panelGap < -2f)
            {
                continue;
            }

            // Red panels hit from about gap 5 and from about 3 lanes away. Purple panels showed the same early gap once.
            var red = obj.BaseId == 2005040;
            var radius = Math.Max(PanelTriggerRadius, obj.HitboxRadius);
            var clearance = red
                ? RedPanelHalfWidth
                : Math.Max(PanelHalfWidth, Math.Max(PanelRadius, obj.HitboxRadius) / laneWidth + 0.35f);
            (clearance, radius) = ChocoboRaceCofferTrial.PanelLimits(Cfg.LearnRaceChoices, Svc.ClientState.TerritoryType, obj.BaseId, obj.Position.X, obj.Position.Z, clearance, radius);
            ahead.Add(new(panelGap, panelDistance, false, obj.GameObjectId, true, false, true,
                Math.Clamp(panelLateral, 0f, last), clearance, radius, IsPanel: true));
            ChocoboRaceDiag.See(obj, "trap", panelGap, panelLateral, clearance, true);
            ChocoboRaceCofferTrial.NotePanel(obj.GameObjectId, obj.BaseId, panelLateral, panelGap, raceSpeed, obj.Position.X, obj.Position.Z, bad: true);
        }

        var goobbueNearby = false;
        foreach (var obj in Svc.Objects)
        {
            if (!ChocoboRaceTrack.IsHazard(obj))
            {
                continue;
            }

            if (ChocoboRaceTrack.IsOffTrackCaster(obj) && HazardNameHas(obj, "goobbue", "古菩"))
            {
                goobbueNearby = true;
            }

            AddMonsterHazard(lanes, last, laneWidth, obj, ahead);
        }

        if (!goobbueNearby)
        {
            return;
        }

        foreach (var obj in Svc.Objects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj ||
                obj.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures) ||
                obj.BaseId.EqualsAny(ChocoboRaceTrack.GroundTreasures) ||
                obj.BaseId.EqualsAny(ChocoboRaceTrack.BadTreasures) ||
                !TryMeasure(lanes, obj.Position, out var gap, out var distance, out var lateral) ||
                lateral < -0.4f || lateral > last + 0.4f ||
                gap > HazardRange || gap < -2f)
            {
                continue;
            }

            var radius = Math.Max(1.2f, obj.HitboxRadius);
            var clearance = Math.Max(PanelHalfWidth, radius / laneWidth + 0.4f);
            ahead.Add(new(gap, distance, false, obj.GameObjectId, true, false, false, Math.Clamp(lateral, 0f, last), clearance, radius));
            ChocoboRaceDiag.See(obj, "puddle", gap, lateral, clearance, false);
        }
    }

    private static void AddMonsterHazard(List<List<Vector3>> lanes, int last, float laneWidth, IGameObject obj, List<RaceTarget> ahead)
    {
        var caster = ChocoboRaceTrack.IsOffTrackCaster(obj);
        if (!TryMeasure(lanes, obj.Position, out var gap, out var distance, out var lateral))
        {
            gap = 0f;
            distance = Vector3.Distance(Player.Position, obj.Position);
            lateral = ChocoboRaceTrack.GetClosestLaneIndex(lanes, obj.Position, out _);
        }

        var onTrack = lateral >= -0.75f && lateral <= last + 0.75f;
        if (caster)
        {
            AddCasterAoE(lanes, last, laneWidth, obj, ahead);
            ChocoboRaceDiag.See(obj, "aoe", gap, lateral, Math.Max(MonsterClearance, 1.3f), false);
        }

        if (!onTrack)
        {
            return;
        }

        if (gap > HazardRange || gap < -3f)
        {
            // Driving still ignores a monster once it is more than 3 behind. The close log covers gap -4.
            if (gap >= -4f && gap < -3f)
            {
                var behindRadius = Math.Max(1.1f, obj.HitboxRadius);
                var behindClearance = Math.Max(MonsterClearance, behindRadius / laneWidth + 0.55f);
                if (ChocoboRaceTrack.IsMovingHazard(obj))
                {
                    behindClearance += 0.45f;
                }

                ChocoboRaceDiag.NoteCloseMonster(obj.BaseId, obj.GameObjectId, gap, lateral, PredictLateralForLog(obj, lateral, gap), behindClearance);
            }

            return;
        }

        var predicted = PredictLateral(obj, lateral, gap);
        var radius = Math.Max(1.1f, obj.HitboxRadius);
        var clearance = Math.Max(MonsterClearance, radius / laneWidth + 0.55f);
        if (ChocoboRaceTrack.IsMovingHazard(obj))
        {
            clearance += 0.45f;
        }

        if (gap <= 42f)
        {
            ChocoboRaceDiag.NoteCloseMonster(obj.BaseId, obj.GameObjectId, gap, lateral, predicted, clearance);
        }

        var jumpable = ChocoboRaceTrack.CanJumpHazard(obj);
        ahead.Add(new(gap, distance, false, obj.GameObjectId, true, true, jumpable, Math.Clamp(lateral, 0f, last), clearance, radius, Math.Clamp(predicted, 0f, last)));
        if (!caster)
        {
            ChocoboRaceDiag.See(obj, "mob", gap, lateral, clearance, jumpable);
        }
        if (!Cfg.UsePredictiveDriver && MathF.Abs(predicted - lateral) > 0.35f)
        {
            ahead.Add(new(gap, distance, false, SyntheticId(obj.GameObjectId, 1), true, true, jumpable, Math.Clamp(predicted, 0f, last), clearance, radius));
        }
    }

    private static void AddCasterAoE(List<List<Vector3>> lanes, int last, float laneWidth, IGameObject obj, List<RaceTarget> ahead)
    {
        var range = 14f;
        var castType = (byte)3;
        var halfWidth = 4.5f;
        if (obj is IBattleChara battle && battle.IsCasting && battle.CastActionId != 0 &&
            Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Action>()?.GetRowOrDefault(battle.CastActionId) is { } action)
        {
            range = Math.Max(range, action.EffectRange);
            castType = action.CastType;
            if (action.XAxisModifier > 0)
            {
                halfWidth = Math.Max(halfWidth, action.XAxisModifier * 0.5f);
            }
        }
        else if (HazardNameHas(obj, "apkallu", "碧企鹅"))
        {
            castType = 4;
            range = 18f;
            halfWidth = 3.5f;
        }
        else if (HazardNameHas(obj, "goobbue", "古菩"))
        {
            castType = 2;
            range = 12f;
            halfWidth = 5f;
        }

        var rotation = obj.Rotation;
        if (obj is IBattleChara { IsCasting: true } && obj.Address != IntPtr.Zero)
        {
            unsafe
            {
                rotation = ((Character*)obj.Address)->CastRotation;
            }
        }

        var forward = new Vector3(MathF.Sin(rotation), 0f, MathF.Cos(rotation));
        var right = new Vector3(forward.Z, 0f, -forward.X);
        Vector3? target = null;
        if (obj.TargetObject is { } targeted)
        {
            target = targeted.Position;
        }

        var samples = new List<Vector3>();
        if (castType == 2 && target is { } circle)
        {
            samples.Add(circle);
            samples.Add(circle + right * halfWidth);
            samples.Add(circle - right * halfWidth);
        }
        else if (castType == 4)
        {
            for (var step = 2f; step <= range; step += 2f)
            {
                var point = obj.Position + forward * step;
                samples.Add(point);
                samples.Add(point + right * halfWidth);
                samples.Add(point - right * halfWidth);
            }
        }
        else
        {
            for (var step = 2f; step <= range; step += 2f)
            {
                var width = halfWidth * (step / range);
                var point = obj.Position + forward * step;
                samples.Add(point);
                samples.Add(point + right * width);
                samples.Add(point - right * width);
            }
        }

        var seen = new HashSet<int>();
        var sampleIndex = 2;
        foreach (var sample in samples)
        {
            if (!TryMeasure(lanes, sample, out var gap, out var distance, out var lateral) ||
                lateral < -0.35f || lateral > last + 0.35f ||
                gap > HazardRange || gap < -2f)
            {
                continue;
            }

            var lane = Math.Clamp((int)MathF.Round(lateral), 0, last);
            if (!seen.Add(lane))
            {
                continue;
            }

            ahead.Add(new(gap, distance, false, SyntheticId(obj.GameObjectId, sampleIndex++), true, true, false,
                Math.Clamp(lateral, 0f, last), Math.Max(1.3f, halfWidth / laneWidth * 0.35f), 1.2f));
        }
    }

    private static float PredictLateral(IGameObject obj, float lateral, float gap)
    {
        var now = Environment.TickCount64;
        if (Cfg.UsePredictiveDriver)
        {
            var motion = Moving.GetValueOrDefault(obj.GameObjectId);
            var result = motion.Predict(now, lateral, gap / Math.Max(5, raceSpeed));
            Moving[obj.GameObjectId] = motion;
            return result;
        }
        var previous = HazardMotion.GetValueOrDefault(obj.GameObjectId);
        HazardMotion[obj.GameObjectId] = (obj.Position, now, lateral);
        if (previous.At == 0)
        {
            return lateral;
        }

        var dt = (now - previous.At) / 1000f;
        if (dt is <= 0.02f or > 0.6f)
        {
            return lateral;
        }

        var lateralSpeed = (lateral - previous.Lateral) / dt;
        var arrival = gap / Math.Max(raceSpeed, 8f);
        return lateral + lateralSpeed * Math.Clamp(arrival, 0f, 1.4f);
    }

    // Same prediction as PredictLateral, without updating the motion the driver uses.
    private static float PredictLateralForLog(IGameObject obj, float lateral, float gap)
    {
        if (Cfg.UsePredictiveDriver && Moving.TryGetValue(obj.GameObjectId, out var motion))
            return motion.Predict(Environment.TickCount64, lateral, gap / Math.Max(5, raceSpeed));
        var previous = HazardMotion.GetValueOrDefault(obj.GameObjectId);
        if (previous.At == 0)
        {
            return lateral;
        }

        var dt = (Environment.TickCount64 - previous.At) / 1000f;
        if (dt is <= 0.02f or > 0.6f)
        {
            return lateral;
        }

        var lateralSpeed = (lateral - previous.Lateral) / dt;
        var arrival = gap / Math.Max(raceSpeed, 8f);
        return lateral + lateralSpeed * Math.Clamp(arrival, 0f, 1.4f);
    }

    // Gap is measured on one shared lane. Using the object's own closest lane made a curve or the Costa bridge
    // report a panel as already passed, or far away, so the chocobo ran straight over it.
    private static bool TryMeasure(List<List<Vector3>> lanes, Vector3 position, out float gap, out float distance, out float lateral)
    {
        gap = 0f;
        distance = Vector3.Distance(Player.Position, position);
        lateral = 0f;
        if (lanes.Count == 0)
        {
            return false;
        }

        var last = lanes.Count - 1;
        var closest = ChocoboRaceTrack.GetClosestLaneIndex(lanes, position, out _);
        if (closest < 0)
        {
            return false;
        }

        if (ChocoboRaceTrack.TryGetLateral(lanes, position, out var measured) && MathF.Abs(measured - closest) <= 1.35f)
        {
            lateral = measured;
        }
        else
        {
            lateral = closest;
        }

        lateral = Math.Clamp(lateral, 0f, last);
        var middle = lanes.Count / 2;
        gap = LaneGap(lanes[middle], position);
        if (GapAgrees(gap, distance))
        {
            return true;
        }

        var playerLane = ChocoboRaceTrack.GetClosestLaneIndex(lanes, Player.Position, out _);
        var best = gap;
        var found = false;
        foreach (var laneIndex in new[] { playerLane, closest, middle })
        {
            if (laneIndex < 0 || laneIndex > last)
            {
                continue;
            }

            var candidate = LaneGap(lanes[laneIndex], position);
            if (!GapAgrees(candidate, distance))
            {
                continue;
            }

            if (!found || MathF.Abs(candidate - distance) < MathF.Abs(best - distance))
            {
                best = candidate;
                found = true;
            }
        }

        if (found)
        {
            gap = best;
        }
        else if (distance <= HazardRange && AheadOfPlayer(position))
        {
            gap = distance;
        }
        else
        {
            gap = -distance;
        }

        return true;
    }

    private static float LaneGap(List<Vector3> lane, Vector3 position) =>
        ChocoboRaceTrack.GetDistanceAlong(lane, position) - ChocoboRaceTrack.GetDistanceAlong(lane, Player.Position);

    private static bool GapAgrees(float gap, float distance) =>
        gap >= -3f && gap <= HazardRange && MathF.Abs(gap) <= distance + 18f;

    private static bool AheadOfPlayer(Vector3 position)
    {
        var player = Player.Object;
        if (player == null)
        {
            return false;
        }

        var forward = new Vector3(MathF.Sin(player.Rotation), 0f, MathF.Cos(player.Rotation));
        var delta = position - Player.Position;
        delta.Y = 0f;
        return Vector3.Dot(delta, forward) > -1.5f;
    }

    private static float ClearanceWidth(List<List<Vector3>> lanes) =>
        Math.Clamp(ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position), ClearanceLaneWidth, MaxLaneWidth);

    private static bool TryDodgeHazard(List<RaceTarget> ahead, float lateral, int last, List<List<Vector3>> lanes, bool closeOnly, out float dodgeLateral)
    {
        dodgeLateral = lateral;
        foreach (var threat in ahead)
        {
            if (!threat.Bad || !OverlapsPath(threat, lateral) || (closeOnly && threat.Gap > CloseHazardGap))
            {
                continue;
            }

            var dodge = DodgeLane(ahead, threat, lateral, last);
            commitment = (threat.Id, true, dodge);
            if (ShouldHoldJumpLane(ahead, threat, lateral, last))
            {
                holdingJumpLane = true;
                JumpOverThreat(ahead, lateral, last);
                ChocoboRaceDiag.Act("hold", threat.Id, threat.Gap, threat.Lateral, dodge, "jump-lane", threat.Clearance);
                dodgeLateral = lateral;
                return true;
            }

            JumpOverThreat(ahead, lateral, last);
            ChocoboRaceDiag.Act("dodge", threat.Id, threat.Gap, threat.Lateral, dodge, "overlap", threat.Clearance);
            dodgeLateral = ChocoboRaceTrack.GetLaneLateral(lanes, dodge, Player.Position);
            return true;
        }

        return false;
    }

    private static bool TryChoosePickup(List<RaceTarget> ahead, float lateral, out float pickupLateral)
    {
        pickupLateral = lateral;
        if (resumeCoffer != 0)
        {
            var resume = ahead.FindIndex(t => t.Id == resumeCoffer);
            if (resume < 0 || ahead[resume].Gap < -1f)
            {
                resumeCoffer = 0;
            }
            else if (TryTakePickup(ahead, ahead[resume], lateral, out pickupLateral))
            {
                resumeCoffer = 0;
                return true;
            }
        }

        foreach (var pickup in ahead)
        {
            if (!TryTakePickup(ahead, pickup, lateral, out pickupLateral))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool TryTakePickup(List<RaceTarget> ahead, RaceTarget pickup, float lateral, out float pickupLateral)
    {
        pickupLateral = lateral;
        if (pickup.Bad || pickup.Gap > PickupLookRange || !CanReachPickup(pickup, lateral) ||
            PathBlocked(ahead, pickup.Gap, lateral, pickup.Lateral) ||
            RedPanelAfterPickup(ahead, pickup) ||
            SkipLearnedCoffer(pickup))
        {
            return false;
        }

        commitment = (pickup.Id, false, -1);
        ChocoboRaceCofferTrial.NoteChosen(pickup.Id);
        Jump(pickup.InAir, pickup.Gap);
        ChocoboRaceDiag.CofferDecision(pickup.Id, pickup.InAir);
        ChocoboRaceDiag.Act("coffer", pickup.Id, pickup.Gap, pickup.Lateral, -1, "chosen");
        pickupLateral = pickup.Lateral;
        return true;
    }

    private static bool OverlapsPath(RaceTarget threat, float lateral) =>
        MathF.Abs(threat.Lateral - lateral) < threat.Clearance + ThreatReactLanes;

    private static ulong SyntheticId(ulong id, int salt) => id ^ ((ulong)(salt + 1) << 48);

    private static bool HazardNameHas(IGameObject obj, params string[] parts)
    {
        var name = obj.Name.ToString();
        foreach (var part in parts)
        {
            if (name.Contains(part, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanReachPickup(
        RaceTarget pickup, float lateral)
    {
        var lanesAway = MathF.Abs(pickup.Lateral - lateral);
        if (lanesAway < 0.45f)
        {
            return pickup.Gap > -2.5f;
        }

        // A held item blocks the next coffer, so a lane change for one is wasted.
        if (HoldingRaceItem())
        {
            return false;
        }

        var perLane = Math.Max(TrackPerLaneChange, raceSpeed * SecondsPerLaneChange);
        return pickup.Gap >= lanesAway * perLane;
    }

    private static bool HoldingRaceItem() =>
        ChocoboRaceReader.TryGetDirector(out var director) && director->HeldItem != 0;

    private static bool ShouldHoldJumpLane(List<RaceTarget> ahead, RaceTarget threat, float lateral, int last)
    {
        if (!OverlapsPath(threat, lateral))
        {
            return false;
        }

        if (threat.Gap - threat.Radius > JumpLead(JumpOverDistance) + 5f)
        {
            return false;
        }

        var currentLane = Math.Clamp((int)MathF.Round(lateral), 0, last);
        var dodge = DodgeLane(ahead, threat, lateral, last);
        // A lane clear of the whole red-panel stretch is safer than jumping each panel in turn.
        if (threat.Clearance >= RedPanelHalfWidth && dodge != currentLane)
        {
            var lanesAway = MathF.Abs(dodge - lateral);
            var need = lanesAway * Math.Max(TrackPerLaneChange, raceSpeed * SecondsPerLaneChange);
            if (threat.Gap > need + 6f)
            {
                return false;
            }
        }

        var noClearLane = dodge == currentLane;
        // Two red panels about 8 yalms apart cannot both be jumped if the second jump is still throttled.
        // Stay in a lane that is clear of both when that lane can be reached before the first trigger.
        if (threat.Clearance >= RedPanelHalfWidth && CloseRedPair(ahead, threat) && dodge != currentLane)
        {
            var lanesAway = MathF.Abs(dodge - lateral);
            var need = lanesAway * Math.Max(TrackPerLaneChange, raceSpeed * SecondsPerLaneChange);
            if (threat.Gap > need + 5f)
            {
                return false;
            }
        }

        return threat.Jumpable || noClearLane;
    }

    private static bool CloseRedPair(List<RaceTarget> ahead, RaceTarget threat) =>
        ahead.Any(t => t.Bad && t.Id != threat.Id && t.Clearance >= RedPanelHalfWidth && MathF.Abs(t.Gap - threat.Gap) <= 12f);

    private static bool PanelJumpNeeded(List<RaceTarget> ahead, float lateral)
    {
        foreach (var threat in ahead)
        {
            if (!threat.Bad || threat.Radius < PanelTriggerRadius || !OverlapsPath(threat, lateral))
            {
                continue;
            }

            var impact = threat.Gap - threat.Radius;
            var lead = Math.Max(4.0f, JumpSpeed() * 0.55f);
            if (impact < lead + 1.5f && impact > -1.1f)
            {
                return true;
            }
        }

        return false;
    }

    private static bool FarMovingBlockOnly(List<RaceTarget> ahead, RaceTarget coffer, float lateral)
    {
        var lo = MathF.Min(lateral, coffer.Lateral);
        var hi = MathF.Max(lateral, coffer.Lateral);
        var sawFarMover = false;
        foreach (var threat in ahead)
        {
            if (!threat.Bad || threat.Gap >= coffer.Gap || threat.Gap <= -1f)
            {
                continue;
            }

            var lat = threat.Moves && threat.Gap > 18f ? threat.PredictedLateral : threat.Lateral;
            var between = lat > lo + 0.2f && lat < hi - 0.2f;
            var overlaps = MathF.Abs(lat - coffer.Lateral) < threat.Clearance;
            if (!between && !(overlaps && coffer.Gap - threat.Gap <= 5f))
            {
                continue;
            }

            if (!threat.Moves || threat.Gap <= 18f)
            {
                return false;
            }

            sawFarMover = true;
        }

        return sawFarMover;
    }

    private static bool HazardInLane(List<List<Vector3>> lanes, int lane)
    {
        var last = lanes.Count - 1;
        var laneLateral = ChocoboRaceTrack.GetLaneLateral(lanes, lane, Player.Position);
        return AheadObjects(lanes, last).Any(t => t.Bad && t.Gap <= HazardRange && MathF.Abs(t.Lateral - laneLateral) < t.Clearance);
    }

    // A purple or red panel or a hazard nearer than the target, on the way from the chocobo to it.
    private static bool PathBlocked(List<RaceTarget> ahead, float gap, float from, float to)
    {
        var lo = MathF.Min(from, to);
        var hi = MathF.Max(from, to);
        return ahead.Any(t =>
        {
            if (!t.Bad || t.Gap >= gap || t.Gap <= -1f)
            {
                return false;
            }

            // A moving mob still far away is judged by where it will be when we reach it, not where it is now.
            var lat = t.Moves && t.Gap > 18f ? t.PredictedLateral : t.Lateral;
            var between = lat > lo + 0.2f && lat < hi - 0.2f;
            var overlapsDestination = MathF.Abs(lat - to) < t.Clearance;
            // A monster between the chocobo and the coffer is a real crossing and still blocks.
            if (between)
            {
                return true;
            }

            // A hazard on the far side that will pass well before the coffer used to block the choice
            // until gap 10. It does not block once it is more than 22 yalms ahead of the coffer.
            return overlapsDestination && gap - t.Gap <= 5f;
        });
    }

    private static bool LaneBlocked(List<RaceTarget> ahead, int lane, float aroundGap)
    {
        // Red panels in one stretch are about 20 yalms apart, wider than a normal hazard cluster.
        // A lane has to be clear of every red panel in that stretch, or the landing runs into the next one.
        return ahead.Any(t => t.Bad && MathF.Abs(t.Lateral - lane) < t.Clearance &&
                              MathF.Abs(t.Gap - aroundGap) <= (t.Clearance >= RedPanelHalfWidth ? RedPanelSequenceGap : HazardClusterGap));
    }

    private static List<ChocoboRaceDodge.Hazard> DodgeHazards(List<RaceTarget> ahead)
    {
        var hazards = new List<ChocoboRaceDodge.Hazard>(ahead.Count);
        foreach (var target in ahead)
        {
            hazards.Add(new(target.Id, target.Gap, target.Lateral, target.PredictedLateral, target.Clearance, target.Bad, target.Moves));
        }

        return hazards;
    }

    // Taking a coffer is not worth it when the red panels just behind it arrive before the chocobo can leave their lane.
    private static bool RedPanelAfterPickup(List<RaceTarget> ahead, RaceTarget pickup)
    {
        foreach (var panel in ahead)
        {
            if (!panel.Bad || panel.Clearance < RedPanelHalfWidth || panel.Gap <= pickup.Gap || panel.Gap > pickup.Gap + RedPanelSequenceGap)
            {
                continue;
            }

            if (MathF.Abs(panel.Lateral - pickup.Lateral) >= panel.Clearance)
            {
                continue;
            }

            var gapAfter = panel.Gap - pickup.Gap;
            var lanesAway = RedPanelHalfWidth - MathF.Abs(panel.Lateral - pickup.Lateral) + 0.4f;
            var need = Math.Max(TrackPerLaneChange, raceSpeed * SecondsPerLaneChange) * Math.Max(1f, lanesAway);
            if (gapAfter < need + 8f)
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct RaceTarget(
        float Gap, float Distance, bool InAir, ulong Id, bool Bad, bool Moves, bool Jumpable, float Lateral, float Clearance, float Radius, float PredictedLateral = -1f, bool IsCoffer = false, bool IsPanel = false)
    {
        public float PredictedLateral { get; } = PredictedLateral < 0f ? Lateral : PredictedLateral;
    }

    // The inside lane of the corners coming up, or -1 on a straight. It changes only when another lane is clearly
    // shorter, so it does not flick between lanes that are about as long.
    private static int GetInsideLane(List<List<Vector3>> lanes)
    {
        var now = Environment.TickCount64;
        if (now - insideLaneCheckedAt < InsideLaneCheckMs)
        {
            return insideLane;
        }

        insideLaneCheckedAt = now;
        var lengths = ChocoboRaceTrack.GetLaneLengthsAhead(lanes, Player.Position, CornerLookAhead);
        if (lengths.Any(length => length is <= 0f or > CornerLookAhead * 2f))
        {
            return insideLane; // a lane projected onto another part of the course, such as across a bridge
        }

        var shortest = Array.IndexOf(lengths, lengths.Min());
        if (lengths.Max() - lengths[shortest] < CornerMinSaving)
        {
            insideLane = -1;
        }
        else if (insideLane < 0 || insideLane >= lengths.Length || lengths[insideLane] - lengths[shortest] > CornerSwitchMargin)
        {
            insideLane = shortest;
        }

        return insideLane;
    }

    private static void NoteNearbyCauses(List<List<Vector3>> lanes)
    {
        var self = Player.Object?.EntityId;
        foreach (var obj in Svc.Objects)
        {
            if (!TryMeasure(lanes, obj.Position, out var gap, out _, out var lateral))
            {
                continue;
            }

            if (ChocoboRaceTrack.IsHazard(obj))
            {
                ChocoboRaceCofferTrial.NoteMonster(lateral, gap);
                ChocoboRaceDiag.NoteMonster(obj.BaseId, obj.GameObjectId, gap, lateral);
            }
            else if (obj.BaseId == ChocoboRaceTrack.RacingChocoboDataId && obj.OwnerId != self)
            {
                ChocoboRaceCofferTrial.NoteRacer(lateral, gap);
                ChocoboRaceDiag.NoteRacer(obj.GameObjectId, gap, lateral);
            }
        }
    }

    private static bool SkipLearnedCoffer(RaceTarget pickup) =>
        ChocoboRaceCofferTrial.ShouldSkipLive(Cfg.LearnRaceChoices, pickup.Id);

    private static float CofferFireGap(ulong id)
    {
        var seconds = ChocoboRaceCofferTrial.LiveCofferTakeoffSeconds(Cfg.LearnRaceChoices, id);
        var pingSeconds = Math.Max(0, Cfg.PingCorrection) * 0.05f;
        // The coffer is taken only if the bird is already up when the gap reaches about 5.
        return 5f + JumpSpeed() * (seconds + pingSeconds);
    }

    private static bool LivePanelLead(ulong id, float fallback, out float lead)
    {
        lead = ChocoboRaceCofferTrial.LivePanelJumpLead(Cfg.LearnRaceChoices, id, fallback);
        return true;
    }

    private static void Jump(bool inAir, float cofferGap)
    {
        if (!inAir)
        {
            return;
        }

        var id = commitment?.Id ?? 0;
        // JumpHoldMs only keeps the key down after takeoff. The old fire point was the 8.2 lead floor,
        // about gap 5.7, which left the bird still rising when the coffer trigger began near gap 5.
        var lead = CofferFireGap(id);
        var fired = false;
        var why = "early";
        if (cofferGap < lead && cofferGap > -1.1f)
        {
            if (PanelJumpDue())
            {
                why = "panel-first";
                ChocoboRaceCofferTrial.NoteCofferJumpSuppressed(id);
            }
            else if (!EzThrottler.Check("Saucy.ChocoboRacing.Jump"))
            {
                why = "throttle";
                ChocoboRaceCofferTrial.NoteCofferJumpSuppressed(id);
            }
            else if (Environment.TickCount64 < jumpUntil)
            {
                why = "in-air";
                ChocoboRaceCofferTrial.NoteCofferJumpSuppressed(id);
            }
            else
            {
                fired = JumpNowCoffer(cofferGap, lead);
                why = fired ? "coffer" : "throttle";
                if (!fired)
                {
                    ChocoboRaceCofferTrial.NoteCofferJumpSuppressed(id);
                }
            }
        }

        if (fired)
        {
            ChocoboRaceDiag.NoteCofferJump(id);
            ChocoboRaceCofferTrial.NoteCofferJump(id, cofferGap, ChocoboRaceCofferTrial.LiveCofferTakeoffBucket(Cfg.LearnRaceChoices, id));
        }

        ChocoboRaceDiag.Jump(id, cofferGap, cofferGap, lead, fired, fired ? "coffer" : why);
    }

    private static bool JumpNowCoffer(float cofferGap, float lead)
    {
        if (cofferGap < lead && cofferGap > -1.1f && EzThrottler.Throttle("Saucy.ChocoboRacing.Jump", 480))
        {
            jumpUntil = Environment.TickCount64 + JumpHoldMs;
            lastJumpWasHazard = false;
            return true;
        }

        return false;
    }

    // A red or purple panel that is about to need a jump keeps the jump. A coffer jump must not spend it.
    private static bool PanelJumpDue()
    {
        return pendingPanelJump;
    }

    private static void JumpHazardsWithoutSteering(List<List<Vector3>> lanes)
    {
        var last = lanes.Count - 1;
        if (!TryMeasure(lanes, Player.Position, out _, out _, out var lateral))
        {
            lateral = Math.Max(0, CurrentLane);
        }

        var ahead = AheadObjects(lanes, last);
        if (Cfg.UsePredictiveDriver)
        {
            EvaluateRoute(ahead, lateral, last, 1.5f, steer: false);
            return;
        }
        pendingPanelJump = PanelJumpNeeded(ahead, lateral);
        JumpOverThreat(ahead, lateral, last);
    }

    // Ground panels can be jumped. Mandragoras can too. A wall of panels with no free lane is jumped even when
    // the hazard itself is not normally jumped, because steering aside would still land on another trap.
    // The nearest overlapping threat is the one that matters; a farther threat is handled on a later frame.
    private static void JumpOverThreat(List<RaceTarget> ahead, float lateral, int last)
    {
        foreach (var threat in ahead)
        {
            if (!threat.Bad || !OverlapsPath(threat, lateral))
            {
                continue;
            }

            var currentLane = Math.Clamp((int)MathF.Round(lateral), 0, last);
            var noClearLane = LaneBlocked(ahead, currentLane, threat.Gap) &&
                              DodgeLane(ahead, threat, lateral, last) == currentLane;
            if (threat.Jumpable || noClearLane)
            {
                // Jump from the leading edge, not the centre. A panel and a monster reach the chocobo at different gaps.
                var impact = threat.Gap - threat.Radius;
                // A panel trigger starts near gap 5. The old jump at gap 7 began only about 0.2 s before that.
                // Starting about half a second before gap 5 leaves the chocobo airborne when the trigger begins.
                var panel = threat.Radius >= PanelTriggerRadius;
                var lead = panel ? Math.Max(4.0f, JumpSpeed() * 0.55f) : JumpLead(JumpOverDistance);
                if (panel && LivePanelLead(threat.Id, lead, out var learnedLead))
                {
                    lead = learnedLead;
                }

                var fired = panel ? JumpNowLead(impact, lead) : JumpNow(impact, JumpOverDistance);
                if (fired && panel)
                {
                    ChocoboRaceCofferTrial.NotePanelJump(threat.Id, impact);
                }
                ChocoboRaceDiag.Jump(threat.Id, threat.Gap, impact, lead, fired, JumpWhy(impact, lead, fired, "lead"));
            }

            // Driving still stops at the nearest overlapping hazard. Log a farther one that also overlaps,
            // so a later race can show whether that hazard was skipped.
            NoteSkippedJump(ahead, threat, lateral);
            return;
        }
    }

    private static void NoteSkippedJump(List<RaceTarget> ahead, RaceTarget nearest, float lateral)
    {
        foreach (var threat in ahead)
        {
            if (!threat.Bad || threat.Id == nearest.Id || threat.Gap < nearest.Gap || !OverlapsPath(threat, lateral))
            {
                continue;
            }

            ChocoboRaceDiag.SkipJump(nearest.Id, nearest.Gap, threat.Id, threat.Gap, threat.Lateral, threat.Jumpable);
            return;
        }
    }

    private static bool JumpNowLead(float impactGap, float lead)
    {
        if (impactGap < lead && impactGap > -1.1f && (EzThrottler.Throttle("Saucy.ChocoboRacing.Jump", 480) || PanelThrottleOpen(impactGap)))
        {
            jumpUntil = Environment.TickCount64 + JumpHoldMs;
            lastJumpWasHazard = true;
            return true;
        }

        return false;
    }

    // A second red panel about 8 yalms behind the first can arrive while the 480 ms throttle is still held.
    // Let that panel jump through once the first jump has had time to start, otherwise it fires after gap 5.
    private static bool PanelThrottleOpen(float impactGap) =>
        lastJumpWasHazard && impactGap > -1.1f && Environment.TickCount64 >= jumpUntil;

    private static bool JumpNow(float impactGap, float minimum)
    {
        if (impactGap < JumpLead(minimum) && impactGap > -1.1f && EzThrottler.Throttle("Saucy.ChocoboRacing.Jump", 480))
        {
            jumpUntil = Environment.TickCount64 + JumpHoldMs;
            lastJumpWasHazard = true;
            return true;
        }

        return false;
    }

    private static string JumpWhy(float impact, float lead, bool fired, string firedWhy)
    {
        if (fired)
        {
            return firedWhy;
        }

        if (impact >= lead)
        {
            return "early";
        }

        return impact <= -1.1f ? "late" : "throttle";
    }

    private static int DodgeLane(List<RaceTarget> ahead, RaceTarget threat, float lateral, int last, List<ChocoboRaceDodge.Hazard>? hazards = null)
    {
        var currentLane = (int)MathF.Round(lateral);
        var best = -1;
        hazards ??= DodgeHazards(ahead);
        // A coffer already in sight decides a tied dodge. The middle-lane tie break sent the chocobo
        // to lane 4, and the monster then sat between lane 4 and the coffer on lane 0.
        var pickup = ahead.Where(t => !t.Bad && t.Gap > threat.Gap - 8f && t.Gap < threat.Gap + 24f)
            .OrderBy(t => t.Gap)
            .Select(t => (float?)t.Lateral)
            .FirstOrDefault();
        for (var lane = 0; lane <= last; lane++)
        {
            if (LaneBlocked(ahead, lane, threat.Gap) ||
                ChocoboRaceDodge.NearerHazardBlocksLane(hazards, lane, threat.Gap, threat.Id))
            {
                continue;
            }

            var nearer = best < 0 || Math.Abs(lane - currentLane) < Math.Abs(best - currentLane);
            var tied = best >= 0 && Math.Abs(lane - currentLane) == Math.Abs(best - currentLane);
            var prefer = pickup is { } aim
                ? MathF.Abs(lane - aim) < MathF.Abs(best - aim)
                : Math.Abs(lane * 2 - last) < Math.Abs(best * 2 - last);
            if (nearer || (tied && prefer))
            {
                best = lane;
            }
        }

        if (best >= 0)
        {
            return best;
        }

        // No lane is clear: hold this lane and jump the wall.
        return Math.Clamp(currentLane, 0, last);
    }

    // Race items and abilities live on the director. The old path skipped every use when
    // Player.IsAnimationLocked was set, GetActionStatus rejected the race action, ExecuteSlot missed
    // the pet/cross hotbar, or the race was still in the start no-steer area.
    private static void UseRaceActions(List<List<Vector3>> lanes)
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director) || !ChocoboRaceReader.TryGetLocalRacer(out var racer))
        {
            return;
        }

        // A held item blocks picking up a new one, so it goes before the next treasure box.
        var isChestAhead = ChocoboRaceTrack.GetTargetsAhead(lanes, Player.Position,
                [.. Svc.Objects.Where(o => o.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures)).Select(o => o.Position)])
            .Any(t => t.Gap <= ChestItemRange);

        TryUseHeldItem(director, racer, isChestAhead);
        TryUseAbilities(director, racer);
    }

    private static void TryUseHeldItem(RaceChocoboDirector* director, RaceChocoboDirector.Racer racer, bool isChestAhead)
    {
        var itemId = director->HeldItem != 0 ? director->HeldItem : FindHotbarCommand(isItem: true);
        if (itemId == 0 || Cfg.ExcludedItems.Contains(itemId) || (!isChestAhead && !ShouldUseItem(itemId, racer)))
        {
            return;
        }

        // Throttle before CanUseItem: a failed check prints a game log message.
        if (!EzThrottler.Throttle("Saucy.ChocoboRacing.UseItem", 1000) || !director->CanUseItem())
        {
            return;
        }

        director->UseItem(itemId);
        if (Cfg.UsePredictiveDriver && itemId == 2 && !racer.HasStatus(3) && !ChocoboRaceReader.HasStatus(racer, Tireless))
            Pace.UsedTablet(Environment.TickCount64);
        ChocoboRaceCofferTrial.NoteOwnItem(itemId);
        ChocoboRaceDiag.Use("item", itemId, ChocoboRaceReader.GetStaminaPercent(racer));
        Svc.Log.Debug($"[ChocoboRacing] Used race item {itemId}");
    }

    private static void TryUseAbilities(RaceChocoboDirector* director, RaceChocoboDirector.Racer racer)
    {
        if (!Cfg.UseAbilities)
        {
            return;
        }

        var abilities = director->Abilities;
        var used = director->AbilityUsed;
        var found = false;
        for (var i = 0; i < abilities.Length; i++)
        {
            var abilityId = abilities[i];
            if (abilityId == 0 || (i < used.Length && used[i]))
            {
                continue;
            }

            found |= !Cfg.UsePredictiveDriver || ChocoboRaceTrack.IsActiveAbility(abilityId);
            if (TryUseAbility(director, racer, abilityId))
            {
                return;
            }
        }

        if (found)
        {
            return;
        }

        foreach (var abilityId in HotbarCommands(isItem: false))
        {
            if (TryUseAbility(director, racer, abilityId))
            {
                return;
            }
        }
    }

    private static bool TryUseAbility(RaceChocoboDirector* director, RaceChocoboDirector.Racer racer, uint abilityId)
    {
        if (Cfg.ExcludedAbilities.Contains(abilityId) || !ShouldUseAbility(abilityId, racer) ||
            !EzThrottler.Check("Saucy.ChocoboRacing.UseAbility"))
        {
            return false;
        }

        // CanUseAbility prints a game log message on failure, so a refused ability is not retried every frame.
        var checkKey = $"Saucy.ChocoboRacing.AbilityCheck.{abilityId}";
        if (!EzThrottler.Check(checkKey))
        {
            return false;
        }

        if (!director->CanUseAbility(abilityId))
        {
            EzThrottler.Throttle(checkKey, 1000);
            return false;
        }

        if (!EzThrottler.Throttle("Saucy.ChocoboRacing.UseAbility", 1000))
        {
            return false;
        }

        if (Cfg.UsePredictiveDriver && abilityId == SuperSprintAbility)
        {
            ChocoboRaceDiag.PaceDecision(Pace.Current, ChocoboRaceReader.GetStaminaPercent(racer), Pace.BurstRate, Pace.ProtectedDistance, Pace.Spendable);
            seenBurst = true;
        }
        director->UseAbility(abilityId);
        ChocoboRaceCofferTrial.NoteOwnAbility(abilityId);
        ChocoboRaceDiag.Use("ability", abilityId, ChocoboRaceReader.GetStaminaPercent(racer));
        Svc.Log.Debug($"[ChocoboRacing] Used race ability {abilityId}");
        return true;
    }

    private static uint FindHotbarCommand(bool isItem)
    {
        foreach (var commandId in HotbarCommands(isItem))
        {
            return commandId;
        }

        return 0;
    }

    private static List<uint> HotbarCommands(bool isItem)
    {
        var result = new List<uint>();
        var hotbars = RaptureHotbarModule.Instance();
        if (hotbars == null)
        {
            return result;
        }

        CollectHotbarCommands(hotbars->PetHotbar.Slots, isItem, result);
        CollectHotbarCommands(hotbars->PetCrossHotbar.Slots, isItem, result);
        return result;
    }

    private static void CollectHotbarCommands(Span<RaptureHotbarModule.HotbarSlot> slots, bool isItem, List<uint> result)
    {
        var wanted = isItem
            ? RaptureHotbarModule.HotbarSlotType.ChocoboRaceItem
            : RaptureHotbarModule.HotbarSlotType.ChocoboRaceAbility;
        for (var i = 0; i < slots.Length; i++)
        {
            ref var slot = ref slots[i];
            var type = slot.CommandType != RaptureHotbarModule.HotbarSlotType.Empty ? slot.CommandType : slot.ApparentSlotType;
            var id = slot.CommandId != 0 ? slot.CommandId : slot.ApparentActionId;
            if (type != wanted || id == 0 || result.Contains(id))
            {
                continue;
            }

            result.Add(id);
        }
    }

    // Ability rules and stamina item rules from wahcobo by wah.
    private static bool ShouldUseAbility(uint abilityId, RaceChocoboDirector.Racer racer)
    {
        if (!ChocoboRaceTrack.IsActiveAbility(abilityId))
        {
            return false;
        }

        var progress = ChocoboRaceReader.GetProgressPercent();
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        return abilityId switch
        {
            >= 1 and <= 3 => stamina < 40 || progress > 60,
            >= 4 and <= 6 => stamina < 60,
            >= 7 and <= 9 => Enfeebled.Any(status => ChocoboRaceReader.HasStatus(racer, status)),
            >= 10 and <= 12 => ChocoboRaceReader.HasStatus(racer, Heavy) || stamina < 60,
            >= 13 and <= 15 => ChocoboRaceReader.HasStatus(racer, Frenzied) || stamina < 60,
            >= 16 and <= 18 or >= 22 and <= 27 or >= 48 and <= 50 or >= 55 and <= 57 => RivalsWithin(CrowdRange) >= 1,
            >= 19 and <= 21 or >= 52 and <= 54 => ChocoboRaceReader.GetPlace(racer) > 1,
            // In predictive mode use the observed cost per remaining course percent, even below 35 stamina.
            SuperSprintAbility when Cfg.UsePredictiveDriver =>
                (Cfg.SuperSprintAtStart && progress < 2 && stamina > 90) || Pace.Current.Super,
            SuperSprintAbility => (Cfg.SuperSprintAtStart || progress > 80) && stamina >= 35f && stamina >= 100f - progress + 8f,
            _ => true
        };
    }

    private static int RivalsWithin(float range) =>
        Svc.Objects.Count(o => o.BaseId == ChocoboRaceTrack.RacingChocoboDataId && o.OwnerId != Player.Object?.EntityId && Player.DistanceTo(o) < range);

    private static bool ShouldUseItem(uint itemId, RaceChocoboDirector.Racer racer)
    {
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        return itemId switch
        {
            1 => stamina < 85,
            2 => stamina < 60,
            3 => !ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes) || CurrentLane < 0 ||
                 !ChocoboRaceTrack.IsRacerAhead(lanes[CurrentLane], Player.Position, 6f),
            5 or 6 or 9 => ChocoboRaceReader.GetPlace(racer) > 1, // Bacchus's Water, Graviball, Choco Meteor
            7 => Svc.Objects.Count(o => o.BaseId == ChocoboRaceTrack.RacingChocoboDataId && Player.DistanceTo(o) < 6f) > 1, // Briar Caltrop
            10 => ChocoboRaceReader.TryGetRacerAhead(out var ahead) && ahead.Stamina > racer.Stamina, // Stamina Swapper
            11 => ChocoboRaceReader.TryGetDirector(out var director) && ChocoboRaceReader.GetPlace(racer) < director->RacerCount, // Spiderweb
            _ => true
        };
    }
}
