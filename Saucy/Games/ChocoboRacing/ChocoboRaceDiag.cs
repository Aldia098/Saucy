using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Saucy.ChocoboRacing;

// Compact INF lines for reconstructing a missed trap or coffer. Debug race rows are not saved by Dalamud.
internal static unsafe class ChocoboRaceDiag
{
    // Close monster lines are rate-limited, but a race with several monsters needs more than the old cap.
    private const int MaxLines = 900;
    private const int FlushEvery = 25;
    private const long MonsterLineMs = 100;
    private const float MonsterNearMin = -4f;
    private const float MonsterNearMax = 8f;
    private const float SmallStaminaDrop = 3f;
    private const float SuddenSpeedDrop = 2f;
    private const float LaneOverlap = 1.8f;
    // StatusFlags bit N is ChocoboRaceStatus row N. Rows 6-10 are the trap and monster hits.
    // Row 2 is the sprint the driver already reads. Rows 1, 11 and 12 have no Status sheet link; they showed up
    // with sprint, item use, and panel pickups, and they are not trap hits.
    private const uint HarmfulFlags = (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
    private const uint BeneficialFlags = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 5) | (1u << 11) | (1u << 12) | (1u << 21) | (1u << 22) | (1u << 23);

    private static readonly HashSet<ulong> Seen = [];
    private static readonly Dictionary<ulong, TrackedPickup> Pickups = [];
    private static readonly Dictionary<ulong, TrackedPanel> Panels = [];
    private static readonly Dictionary<ulong, TrackedMonster> Monsters = [];
    private static readonly Dictionary<ulong, TrackedBody> Racers = [];
    private static readonly Dictionary<ulong, long> LaneLoggedAt = [];
    private static readonly List<ulong> PassScratch = [];
    private static readonly StringBuilder Pending = new();
    private static string? path;
    private static int lines;
    private static int stamp;
    private static bool open;
    private static bool truncated;
    private static bool finishRecorded;
    private static string lastAct = "";
    private static string lastJump = "";
    private static readonly HashSet<ulong> FiredJumps = [];
    private static readonly HashSet<ulong> CofferJumps = [];
    private static readonly HashSet<ulong> CofferDecisions = [];
    private static uint lastFlags;
    private static float lastStamina;
    private static byte lastHeld;
    private static float lastLateral;
    private static int lastLane = -1;
    private static float lastSpeed = 12f;
    private static string lastReason = "";
    private static string lastNear = "none";
    private static string lastSkipJump = "";
    private static bool haveSample;
    private static long lastStaminaSampleAt, lastApproachAt;
    private static long openedAt;
    private static bool measuredSpeed, sawInput, sawResponse;
    private static float lastAim = float.NaN;
    private static float lastSpeedSample = 12f;
    private static long lastBumpAt;
    private const uint SuperSprintFlag = 1u << 23;

    internal readonly record struct CofferHeight(float ObjectY, float TrackY, float ChocoboY, float AboveTrack, bool TrackKnown, string Mode);

    private readonly record struct TrackedPickup(string Kind, uint DataId, float Gap, float Lateral, bool Done, int Stamp, CofferHeight? Height, bool Chosen);
    private readonly record struct TrackedPanel(uint DataId, float Gap, float Lateral, bool Passed);
    private readonly record struct TrackedBody(float Gap, float Lateral, int Stamp);

    private struct TrackedMonster
    {
        public uint DataId;
        public float Gap;
        public float Lateral;
        public float Predicted;
        public float Clearance;
        public int Stamp;
        public long LoggedAt;
        public bool InWindow;
        public bool Passed;
        public float MinDist;
        public float MinGap;
        public float SpeedBefore;
        public float StaminaBefore;
    }

    public static void Begin()
    {
        End();
        if (!C.ChocoboRacing.RaceDiagnostics)
        {
            return;
        }

        open = true;
        lines = 0;
        stamp = 1;
        truncated = false;
        finishRecorded = false;
        lastAct = "";
        lastJump = "";
        FiredJumps.Clear();
        CofferJumps.Clear();
        CofferDecisions.Clear();
        lastNear = "none";
        lastSkipJump = "";
        haveSample = false;
        lastStaminaSampleAt = lastApproachAt = 0;
        openedAt = Environment.TickCount64;
        measuredSpeed = sawInput = sawResponse = false;
        lastAim = float.NaN;
        lastSpeedSample = 12f;
        lastBumpAt = 0;
        Seen.Clear();
        Pickups.Clear();
        Panels.Clear();
        Monsters.Clear();
        Racers.Clear();
        LaneLoggedAt.Clear();
        Pending.Clear();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "RaceDiag"));
            path = Path.Combine(folder.FullName, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        }
        catch (Exception ex)
        {
            path = null;
            Svc.Log.Error(ex, "[ChocoboRacing] Could not open the race diagnostic file");
        }

        var cfg = C.ChocoboRacing;
        Write($"start terr={Svc.ClientState.TerritoryType} lane={ChocoboRaceDriver.CurrentLane} spd={ChocoboRaceDriver.CurrentSpeed:F1} dyn={(cfg.DynamicStaminaManagement ? 1 : 0)} ssstart={(cfg.SuperSprintAtStart ? 1 : 0)} final={cfg.FinalSprintPercent}");
        Write($"driver predictive={(cfg.UsePredictiveDriver ? 1 : 0)}");
        WriteBird();
    }

    public static void End()
    {
        if (!open)
        {
            return;
        }

        Write($"end lines={lines} pickups={Pickups.Count}");
        Flush();
        open = false;
        path = null;
        Seen.Clear();
        Pickups.Clear();
        Panels.Clear();
        Monsters.Clear();
        Racers.Clear();
        LaneLoggedAt.Clear();
    }

    public static void NotePose(float lateral, int lane, float speed, string reason)
    {
        lastLateral = lateral;
        lastLane = lane;
        lastSpeed = speed;
        lastReason = Token(reason);
    }

    public static void NoteAim(float? aim)
    {
        lastAim = aim ?? float.NaN;
    }

    // Called only while a monster is already being measured for driving. No list is built when none is close.
    public static void NoteCloseMonster(uint id, ulong oid, float gap, float lateral, float predicted, float clearance)
    {
        if (!open)
        {
            return;
        }

        var monster = Monsters.TryGetValue(oid, out var existing) ? existing : new TrackedMonster
        {
            DataId = id,
            MinDist = float.MaxValue,
            SpeedBefore = lastSpeed,
            StaminaBefore = lastStamina,
        };
        monster.DataId = id;
        monster.Gap = gap;
        monster.Lateral = lateral;
        monster.Predicted = predicted;
        monster.Clearance = clearance;
        monster.Stamp = stamp;

        if (gap >= MonsterNearMin && gap <= MonsterNearMax)
        {
            if (!monster.InWindow)
            {
                monster.InWindow = true;
                monster.SpeedBefore = lastSpeed;
                monster.StaminaBefore = CurrentStamina();
                monster.MinDist = float.MaxValue;
            }

            var dist = MathF.Abs(lateral - lastLateral);
            if (dist < monster.MinDist)
            {
                monster.MinDist = dist;
                monster.MinGap = gap;
            }

            var now = Environment.TickCount64;
            if (now - monster.LoggedAt >= MonsterLineMs)
            {
                monster.LoggedAt = now;
                var aim = float.IsNaN(lastAim) ? "none" : lastAim.ToString("F2", CultureInfo.InvariantCulture);
                var targetLane = float.IsNaN(lastAim) ? -1 : (int)MathF.Round(lastAim);
                Write($"mob id={id} oid={oid:X} gap={gap:F2} lat={lateral:F2} pred={predicted:F2} our={lastLateral:F2} dist={dist:F2} spd={lastSpeed:F1} air={(ChocoboRaceDriver.JumpInAir ? 1 : 0)} why={lastReason} tlane={targetLane} aim={aim} lane={lastLane}");
            }
        }
        else if (monster.InWindow && !monster.Passed && gap < MonsterNearMin)
        {
            WritePass(oid, ref monster);
        }

        Monsters[oid] = monster;
    }

    public static void NoteMonster(uint id, ulong oid, float gap, float lateral)
    {
        if (!open)
        {
            return;
        }

        var monster = Monsters.TryGetValue(oid, out var existing) ? existing : new TrackedMonster
        {
            DataId = id,
            MinDist = float.MaxValue,
            Predicted = lateral,
            Clearance = LaneOverlap,
        };
        monster.DataId = id;
        monster.Gap = gap;
        monster.Lateral = lateral;
        monster.Stamp = stamp;
        if (monster.InWindow && !monster.Passed && gap < MonsterNearMin)
        {
            WritePass(oid, ref monster);
        }

        Monsters[oid] = monster;
    }

    public static void NoteRacer(ulong oid, float gap, float lateral)
    {
        if (!open)
        {
            return;
        }

        Racers[oid] = new TrackedBody(gap, lateral, stamp);
    }

    public static void NoteBadPanel(uint id, ulong oid, float gap, float lateral)
    {
        if (!open)
        {
            return;
        }

        var passed = Panels.TryGetValue(oid, out var previous) && previous.Passed;
        Panels[oid] = new TrackedPanel(id, gap, lateral, passed);
    }

    public static void NoteLaneChoice(string kind, int lane, float laneLateral)
    {
        if (!open || Monsters.Count == 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        foreach (var (oid, monster) in Monsters)
        {
            if (monster.Stamp != stamp || monster.Gap > 42f || monster.Gap < MonsterNearMin)
            {
                continue;
            }

            var currentHit = MathF.Abs(monster.Lateral - laneLateral) < Math.Max(LaneOverlap, monster.Clearance);
            var predictedHit = MathF.Abs(monster.Predicted - laneLateral) < Math.Max(LaneOverlap, monster.Clearance);
            if (!currentHit && !predictedHit)
            {
                continue;
            }

            if (LaneLoggedAt.TryGetValue(oid, out var logged) && now - logged < MonsterLineMs)
            {
                continue;
            }

            LaneLoggedAt[oid] = now;
            Write($"lane kind={kind} lane={lane} aim={laneLateral:F2} id={monster.DataId} oid={oid:X} gap={monster.Gap:F2} lat={monster.Lateral:F2} pred={monster.Predicted:F2} our={lastLateral:F2}");
        }
    }

    public static void See(IGameObject obj, string kind, float gap, float lateral, float clearance, bool jumpable, CofferHeight? height = null)
    {
        if (!open)
        {
            return;
        }

        if (kind == "trap")
        {
            var passed = Panels.TryGetValue(obj.GameObjectId, out var previous) && previous.Passed;
            if (!passed && gap <= 0.4f)
            {
                passed = true;
                Write($"pass kind=trap id={obj.BaseId} oid={obj.GameObjectId:X} gap={gap:F2} lat={lateral:F2} our={lastLateral:F2} dist={MathF.Abs(lateral - lastLateral):F2} spd={lastSpeed:F1}");
            }

            Panels[obj.GameObjectId] = new TrackedPanel(obj.BaseId, gap, lateral, passed);
        }

        if (kind is "coffer" or "panel")
        {
            var done = Pickups.TryGetValue(obj.GameObjectId, out var previous) && previous.Done;
            // Good panels stay visible after they are stepped on. A pass on that lane is the pickup.
            if (!done && kind == "panel" && gap <= 0.6f && MathF.Abs(lateral - lastLateral) <= 1.5f)
            {
                done = true;
                Write($"pick kind=panel id={obj.BaseId} oid={obj.GameObjectId:X} gap={gap:F2} held=0 lane={lastLane} our={lastLateral:F2}");
            }

            var previousPickup = Pickups.TryGetValue(obj.GameObjectId, out var existing) ? existing : default;
            var keptHeight = height ?? previousPickup.Height;
            if (keptHeight is { } current && height is { } fresh)
            {
                keptHeight = fresh with { Mode = string.IsNullOrEmpty(fresh.Mode) ? current.Mode : fresh.Mode };
            }

            Pickups[obj.GameObjectId] = new TrackedPickup(kind, obj.BaseId, gap, lateral, done, stamp, keptHeight, previousPickup.Chosen);
        }
        else
        {
            lastNear = $"{kind}:{obj.BaseId}:{obj.GameObjectId:X}";
        }

        if (!Seen.Add(obj.GameObjectId))
        {
            return;
        }

        var nameId = obj is IBattleNpc npc ? npc.NameId : 0;
        Write($"see kind={kind} id={obj.BaseId} name={nameId} oid={obj.GameObjectId:X} gap={gap:F2} lat={lateral:F2} clear={clearance:F2} jump={(jumpable ? 1 : 0)} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} x={obj.Position.X:F2} z={obj.Position.Z:F2}{HeightText(obj.GameObjectId, height, fired: false)}");
    }

    public static void SkipJump(ulong nearId, float nearGap, ulong farId, float farGap, float farLat, bool farJump)
    {
        if (!open)
        {
            return;
        }

        var key = $"{nearId:X}:{farId:X}";
        if (key == lastSkipJump)
        {
            return;
        }

        lastSkipJump = key;
        Write($"skipjump near={nearId:X} gap={nearGap:F2} far={farId:X} gap={farGap:F2} lat={farLat:F2} jump={(farJump ? 1 : 0)} our={lastLateral:F2} spd={lastSpeed:F1} air={(ChocoboRaceDriver.JumpInAir ? 1 : 0)} why={lastReason}");
    }

    public static void Learn(string line)
    {
        if (open)
        {
            Write(line);
        }
    }

    public static void Use(string kind, uint id, float stamina)
    {
        if (!open)
        {
            return;
        }

        Write($"use kind={kind} id={id} stamina={stamina:F1} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1}");
        Flush();
    }

    public static void Act(string kind, ulong oid, float gap, float lateral, int lane, string why, float clear = 0f)
    {
        if (!open)
        {
            return;
        }

        var key = $"{kind}:{oid:X}:{lane}:{why}";
        if (key == lastAct)
        {
            return;
        }

        lastAct = key;
        if (kind is "dodge" or "hold")
        {
            lastNear = $"{kind}:{oid:X}";
        }

        if (kind == "coffer" && why == "chosen" && Pickups.TryGetValue(oid, out var chosen))
        {
            Pickups[oid] = chosen with { Chosen = true };
        }

        var clearText = kind is "dodge" or "hold" ? $" clear={clear:F2}" : "";
        Write($"act kind={kind} oid={oid:X} gap={gap:F2} lat={lateral:F2}{clearText} lane={lane} our={lastLateral:F2} spd={lastSpeed:F1} why={why}");
    }

    public static void Jump(ulong oid, float gap, float impact, float lead, bool fired, string why)
    {
        if (!open)
        {
            return;
        }

        // After a jump has fired, the throttle and late lines for that same object are noise.
        if (!fired && FiredJumps.Contains(oid) && why is "throttle" or "late")
        {
            return;
        }

        // One approach line, then the line where the jump actually starts.
        var key = fired ? $"fired:{oid:X}" : $"wait:{oid:X}:{why}";
        if (key == lastJump)
        {
            return;
        }

        lastJump = key;
        if (fired)
        {
            FiredJumps.Add(oid);
        }

        var mode = why is "coffer" or "early" or "late" or "throttle" ? ModeText(oid) : "";
        Write($"jump oid={oid:X} gap={gap:F2} impact={impact:F2} lead={lead:F2} fired={(fired ? 1 : 0)} why={why} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1}{mode}");
    }

    public static void NoteCofferJump(ulong oid)
    {
        if (oid != 0)
        {
            CofferJumps.Add(oid);
        }
    }

    // A coffer the comparison leaves on the ground still gets one decision line. A hazard jump is not this line.
    public static void CofferDecision(ulong oid, bool jump)
    {
        if (!open || jump || !CofferDecisions.Add(oid))
        {
            return;
        }

        if (!Pickups.TryGetValue(oid, out var pickup) || pickup.Height is not { Mode: "nojump" or "learned" })
        {
            return;
        }

        Write($"jump oid={oid:X} gap={pickup.Gap:F2} impact={pickup.Gap:F2} lead=0.00 fired=0 why=coffer lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1}{ModeText(oid)}");
    }

    public static void Tick(byte heldAtEntry = 0)
    {
        if (!open || !ChocoboRaceReader.TryGetDirector(out var director) || !ChocoboRaceReader.TryGetLocalRacer(out var racer))
        {
            return;
        }

        var flags = racer.StatusFlags;
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        var held = director->HeldItem != 0 ? director->HeldItem : heldAtEntry;
        if (haveSample)
        {
            var added = flags & ~lastFlags;
            var harmful = added & HarmfulFlags;
            var buffs = added & BeneficialFlags;
            var staminaDrop = lastStamina - stamina;
            var superSprint = (flags & SuperSprintFlag) != 0;
            // Super Sprint drains stamina faster than a red panel. A drop while it is active is not a trap hit.
            if (harmful == 0 && staminaDrop >= 8f && superSprint)
            {
                Write($"drain stamina={stamina:F1} drop={staminaDrop:F1} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} why=supersprint");
                Flush();
            }
            else if (harmful != 0 || staminaDrop >= 8f)
            {
                Write($"hit add={added:X} flags={flags:X} names={StatusNames(added, staminaDrop)} stamina={stamina:F1} drop={staminaDrop:F1} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} near={lastNear} why={lastReason}");
                WritePanelDistances("hit");
                Flush();
            }
            else if (buffs != 0)
            {
                Write($"buff add={added:X} flags={flags:X} names={StatusNames(added, 0f)} stamina={stamina:F1} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1}");
            }

            if (held != 0 && lastHeld == 0)
            {
                MarkNearestCoffer(held);
            }

            // Separate from the hit line. The learner still uses its own 8-point threshold.
            var speedDrop = measuredSpeed && ChocoboRaceDriver.SpeedMeasured ? lastSpeedSample - lastSpeed : 0;
            var smallDrop = staminaDrop >= SmallStaminaDrop && !(superSprint && harmful == 0);
            if (harmful != 0 || smallDrop || speedDrop >= SuddenSpeedDrop)
            {
                var nowBump = Environment.TickCount64;
                if (nowBump - lastBumpAt >= 200)
                {
                    lastBumpAt = nowBump;
                    var why = harmful != 0 ? "status" : smallDrop ? "stamina" : "speed";
                    WriteBump(why, added, flags, stamina, staminaDrop, speedDrop);
                    Flush();
                }
            }
        }

        foreach (var oid in Pickups.Keys.ToArray())
        {
            var pickup = Pickups[oid];
            if (pickup.Done || pickup.Stamp == stamp)
            {
                continue;
            }

            // Good panels stay in the object table after they are stepped on, so a pass on the panel's lane is a pickup.
            if (pickup.Kind == "panel" && pickup.Gap <= 0.6f && MathF.Abs(pickup.Lateral - lastLateral) <= 1.5f)
            {
                Pickups[oid] = pickup with { Done = true };
                Write($"pick kind=panel id={pickup.DataId} oid={oid:X} gap={pickup.Gap:F2} held={held} lane={lastLane} our={lastLateral:F2}");
                continue;
            }

            if (pickup.Gap > -1.2f && pickup.Gap < 2.5f && pickup.Kind == "panel")
            {
                Pickups[oid] = pickup with { Done = true };
                Write($"pick kind=panel id={pickup.DataId} oid={oid:X} gap={pickup.Gap:F2} held={held} lane={lastLane} our={lastLateral:F2}");
                continue;
            }

            var unseen = stamp - pickup.Stamp;
            if (pickup.Kind == "coffer" ? !ChocoboRaceCofferTrial.CanSettle(pickup.Gap, unseen) :
                pickup.Gap > -1.2f && unseen < 2)
            {
                continue;
            }

            Pickups[oid] = pickup with { Done = true };
            var why = held != 0 ? "holding" : pickup.Gap > -1.2f ? "gone" : "passed";
            Write($"miss kind={pickup.Kind} id={pickup.DataId} oid={oid:X} gap={pickup.Gap:F2} lat={pickup.Lateral:F2} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} why={why}{HeightText(oid, pickup.Height, CofferJumps.Contains(oid))}{ModeText(oid)}");
            Flush();
        }

        var now = Environment.TickCount64;
        var remainingStage = ChocoboRaceReader.GetProgressPercent();
        var launch = !racer.HasFinished && remainingStage < 14 && now - openedAt <= 18000;
        if (launch && ((!sawInput && director->IsAccelerating) || (!sawResponse && racer.IsAccelerating)))
        {
            sawInput |= director->IsAccelerating;
            sawResponse |= racer.IsAccelerating;
            Write($"startAccel ms={now - openedAt} input={(director->IsAccelerating ? 1 : 0)} racer={(racer.IsAccelerating ? 1 : 0)}");
        }
        var interval = (launch || remainingStage is >= 78 and < 100) && !racer.HasFinished ? 500 : 3000;
        if (lastStaminaSampleAt == 0 || now - lastStaminaSampleAt >= interval)
        {
            lastStaminaSampleAt = now;
            if (launch) WritePack(director, racer, now);
            var progress = remainingStage;
            Write($"stam stamina={stamina:F1} progress={progress:F1} sprint={(((flags & (1u << 2)) != 0) ? 1 : 0)} super={(((flags & SuperSprintFlag) != 0) ? 1 : 0)} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} " +
                $"tireless={((flags >> 3) & 1)} accel={(director->IsAccelerating ? 1 : 0)} brake={(director->IsDecelerating ? 1 : 0)} place={ChocoboRaceReader.GetPlace(racer)}{ChocoboRaceDriver.PaceState}");
        }

        FinishMonsterPasses();

        lastFlags = flags;
        lastStamina = stamina;
        lastHeld = held;
        lastSpeedSample = lastSpeed;
        measuredSpeed = ChocoboRaceDriver.SpeedMeasured;
        haveSample = true;
        stamp++;
        if (lines > 0 && lines % FlushEvery == 0)
        {
            Flush();
        }
    }

    // Report comparable racer snapshots without any character identifiers.
    // A place of 1 while the director still shows zero progress is provisional.
    private static void WritePack(RaceChocoboDirector* director, RaceChocoboDirector.Racer self, long now)
    {
        var start = ChocoboRaceDriver.Start;
        var requested = start.RequestedAt == 0 ? "pending" : (start.RequestedAt - openedAt).ToString(CultureInfo.InvariantCulture);
        var line = new StringBuilder(FormattableString.Invariant(
            $"pack ms={now-openedAt} clock={director->StateTimer:F3} request={requested} firstInput={(start.FirstInput ? 1 : 0)} manual={(ChocoboRaceDriver.IsPausedForManualInput ? 1 : 0)} steering={(ChocoboRaceDriver.SteeringAllowed ? 1 : 0)} aim={lastAim:F2} measured={(ChocoboRaceDriver.SpeedMeasured ? 1 : 0)} self={director->LocalRacerIndex}"));
        var racers = director->Racers;
        for (var i = 0; i < racers.Length && i < director->RacerCount; i++)
        {
            var peer = racers[i];
            var dx = peer.Position.X - self.Position.X;
            var dz = peer.Position.Z - self.Position.Z;
            line.Append(FormattableString.Invariant(
                $" r{i}={ChocoboRaceReader.GetPlace(peer)},{dx:F2},{dz:F2},{(peer.IsAccelerating ? 1 : 0)},{peer.StatusFlags:X}"));
        }
        Write(line.ToString());
    }

    private static float CurrentStamina()
    {
        if (haveSample)
        {
            return lastStamina;
        }

        return ChocoboRaceReader.TryGetLocalRacer(out var racer) ? ChocoboRaceReader.GetStaminaPercent(racer) : 0f;
    }

    internal static void FinishReading(float stamina)
    {
        if (!open || finishRecorded) return;
        finishRecorded = true;
        Write($"finish-first stamina={stamina:F2} progress={ChocoboRaceReader.GetProgressPercent():F2}");
    }

    // First sight and pass alone cannot tell whether a pickup was dropped
    // for a real obstruction or for a speculative later turn.
    internal static void Approach(long now, List<RaceRoute.Target> scene, RaceRoute.Plan plan,
        float lane, float velocity, float speed, float width, float delay, float? previous, int inside, bool held)
    {
        if (!open || truncated || now - lastApproachAt < 800 || lines >= MaxLines - 120) return;
        var box = scene.FindIndex(static o => o.Type == RaceRoute.Kind.Coffer && o.Gap is > 0 and < 55);
        if (box < 0) return;
        lastApproachAt = now;
        var target = scene[box];
        var info = new StringBuilder(FormattableString.Invariant(
            $"approach gap={target.Gap:F1} lat={target.Lane:F2} our={lane:F2} vel={velocity:F2} spd={speed:F1} width={width:F2} delay={delay:F2} prev={previous ?? -1:F2} inside={inside} held={(held ? 1 : 0)} aim={plan.Aim:F2} risk={plan.Risk:F1} chosen={(plan.Focus == target.Id ? 1 : 0)} nearby="));
        for (var i = 0; i < Math.Min(scene.Count, 8); i++)
        {
            var o = scene[i];
            info.Append(FormattableString.Invariant($"{o.Type},{o.Gap:F1},{o.Lane:F2},{o.Predicted:F2},{o.Width:F2},{o.Radius:F2},{(o.Jump ? 1 : 0)}|"));
        }
        Write(info.ToString());
    }

    internal static void Course(RaceDivision division, string? layer) =>
        Write($"course race={division.RaceId} rank={division.RankId} min={division.Minimum} max={division.Maximum} layout={layer ?? "-"}");

    internal static void ResultReading(float stamina)
    {
        Write($"finish stamina={stamina:F2} progress={ChocoboRaceReader.GetProgressPercent():F2} source=result");
        if (!open || !ChocoboRaceReader.TryGetDirector(out var director) || !director->RacersLoaded) return;
        // Compare actual finish times by place without recording racer names.
        var times = new StringBuilder("times");
        var racers = director->Racers;
        for (var i = 0; i < racers.Length && i < director->RacerCount; i++)
        {
            var racer = racers[i];
            if (racer.HasFinished) times.Append($" p{ChocoboRaceReader.GetPlace(racer)}={racer.FinishTime}");
        }
        Write(times.ToString());
    }

    internal static void PaceDecision(RacePace.Plan plan, float stamina, float rate, float covered, float budget) =>
        Write($"pace left={plan.ToFinish:F2} stamina={stamina:F2} required={plan.Cost:F2} normal={plan.NormalCost:F2} burst={rate:F2} covered={covered:F2} budget={budget:F2}");

    private static void WriteBird()
    {
        var manager = RaceChocoboManager.Instance();
        if (manager == null || manager->State != RaceChocoboManager.RaceChocoboState.Loaded)
        {
            Write("bird loaded=0");
            return;
        }

        Write($"bird loaded=1 rank={manager->Rank} pedigree={manager->GetPedigreeLevel()} rating={manager->GetRating()} speed={manager->MaximumSpeed} acceleration={manager->Acceleration} endurance={manager->Endurance} stamina={manager->Stamina} cunning={manager->Cunning} abilities={manager->AbilityHereditary},{manager->AbilityLearned}");
    }

    private static void WritePass(ulong oid, ref TrackedMonster monster)
    {
        monster.Passed = true;
        monster.InWindow = false;
        var stamina = haveSample ? lastStamina : monster.StaminaBefore;
        Write($"passmob id={monster.DataId} oid={oid:X} mindist={monster.MinDist:F2} gap={monster.MinGap:F2} spd0={monster.SpeedBefore:F1} spd1={lastSpeed:F1} stam0={monster.StaminaBefore:F1} stam1={stamina:F1}");
        // A dodge that ends 0.7 to 2.0 lanes away is close enough to bump. Record the lane choice that produced it.
        if (monster.MinDist >= 0.7f && monster.MinDist <= 2.0f)
        {
            var aim = float.IsNaN(lastAim) ? "none" : lastAim.ToString("F2", CultureInfo.InvariantCulture);
            Write($"closedodge id={monster.DataId} oid={oid:X} mindist={monster.MinDist:F2} gap={monster.MinGap:F2} lat={monster.Lateral:F2} our={lastLateral:F2} aim={aim} lane={lastLane} why={lastReason} stamdrop={monster.StaminaBefore - stamina:F1}");
        }
    }

    private static void FinishMonsterPasses()
    {
        if (Monsters.Count == 0)
        {
            return;
        }

        PassScratch.Clear();
        foreach (var (oid, monster) in Monsters)
        {
            if (monster.Passed || !monster.InWindow)
            {
                continue;
            }

            // The monster left the window, or it vanished after the closest approach.
            if (monster.Gap < MonsterNearMin || stamp - monster.Stamp >= 2)
            {
                PassScratch.Add(oid);
            }
        }

        foreach (var oid in PassScratch)
        {
            var monster = Monsters[oid];
            WritePass(oid, ref monster);
            Monsters[oid] = monster;
        }
    }

    private static void WriteBump(string why, uint added, uint flags, float stamina, float staminaDrop, float speedDrop)
    {
        Write($"bump why={why} add={added:X} flags={flags:X} stamina={stamina:F1} drop={staminaDrop:F1} spd={lastSpeed:F1} spdrop={speedDrop:F1} lane={lastLane} our={lastLateral:F2} air={(ChocoboRaceDriver.JumpInAir ? 1 : 0)} {NearestText()}");
    }

    private static string NearestText()
    {
        var mob = "none";
        var mobScore = float.MaxValue;
        foreach (var (oid, monster) in Monsters)
        {
            if (stamp - monster.Stamp > 2)
            {
                continue;
            }

            var score = MathF.Abs(monster.Gap) + MathF.Abs(monster.Lateral - lastLateral);
            if (score < mobScore)
            {
                mobScore = score;
                mob = $"id={monster.DataId} oid={oid:X} gap={monster.Gap:F2} dist={MathF.Abs(monster.Lateral - lastLateral):F2}";
            }
        }

        var racer = "none";
        var racerScore = float.MaxValue;
        foreach (var (oid, body) in Racers)
        {
            if (stamp - body.Stamp > 2)
            {
                continue;
            }

            var score = MathF.Abs(body.Gap) + MathF.Abs(body.Lateral - lastLateral);
            if (score < racerScore)
            {
                racerScore = score;
                racer = $"oid={oid:X} gap={body.Gap:F2} dist={MathF.Abs(body.Lateral - lastLateral):F2}";
            }
        }

        var panel = "none";
        var panelScore = float.MaxValue;
        foreach (var (oid, tracked) in Panels)
        {
            if (tracked.Gap < -8f || tracked.Gap > 30f)
            {
                continue;
            }

            var score = MathF.Abs(tracked.Gap) + MathF.Abs(tracked.Lateral - lastLateral);
            if (score < panelScore)
            {
                panelScore = score;
                panel = $"id={tracked.DataId} oid={oid:X} gap={tracked.Gap:F2} dist={MathF.Abs(tracked.Lateral - lastLateral):F2}";
            }
        }

        return $"mob={mob} racer={racer} panel={panel}";
    }

    private static void WritePanelDistances(string why)
    {
        foreach (var (oid, panel) in Panels)
        {
            if (panel.Gap < -2f || panel.Gap > 12f)
            {
                continue;
            }

            Write($"panel why={why} id={panel.DataId} oid={oid:X} gap={panel.Gap:F2} lat={panel.Lateral:F2} our={lastLateral:F2} dist={MathF.Abs(panel.Lateral - lastLateral):F2}");
        }
    }

    private static void MarkNearestCoffer(byte held)
    {
        ulong best = 0;
        var bestGap = float.MaxValue;
        foreach (var (oid, pickup) in Pickups)
        {
            if (pickup.Done || pickup.Kind != "coffer" || stamp - pickup.Stamp > 2 ||
                !ChocoboRaceCofferTrial.NearPickup(pickup.Gap))
            {
                continue;
            }

            var gap = MathF.Abs(pickup.Gap);
            if (gap < bestGap)
            {
                best = oid;
                bestGap = gap;
            }
        }

        if (best != 0 && Pickups.TryGetValue(best, out var picked))
        {
            Pickups[best] = picked with { Done = true };
            Write($"pick kind={picked.Kind} id={picked.DataId} oid={best:X} gap={picked.Gap:F2} held={held} lane={lastLane} our={lastLateral:F2}{HeightText(best, picked.Height, CofferJumps.Contains(best))}{ModeText(best)}");
        }
    }

    private static string HeightText(ulong oid, CofferHeight? height, bool fired)
    {
        if (height is not { } h)
        {
            return "";
        }

        var track = h.TrackKnown ? h.TrackY.ToString("F2", CultureInfo.InvariantCulture) : "none";
        var dy = h.TrackKnown ? h.AboveTrack.ToString("F2", CultureInfo.InvariantCulture) : "none";
        var vs = (h.ObjectY - h.ChocoboY).ToString("F2", CultureInfo.InvariantCulture);
        return $" y={h.ObjectY.ToString("F2", CultureInfo.InvariantCulture)} track={track} oury={h.ChocoboY.ToString("F2", CultureInfo.InvariantCulture)} dy={dy} vs={vs} jumpfired={(fired || CofferJumps.Contains(oid) ? 1 : 0)}";
    }

    private static string ModeText(ulong oid)
    {
        if (!Pickups.TryGetValue(oid, out var pickup) || pickup.Height is not { Mode: "jump" or "nojump" or "learned" } height)
        {
            return "";
        }

        return $" mode={height.Mode}";
    }

    private static string StatusNames(uint added, float staminaDrop)
    {
        var names = new List<string>();
        if ((added & (1u << 1)) != 0) names.Add("state1");
        if ((added & (1u << 2)) != 0) names.Add("sprint");
        if ((added & (1u << 6)) != 0) names.Add("heavy");
        if ((added & (1u << 7)) != 0) names.Add("frenzied");
        if ((added & (1u << 8)) != 0) names.Add("lamed");
        if ((added & (1u << 9)) != 0) names.Add("silenced");
        if ((added & (1u << 10)) != 0) names.Add("distracted");
        if ((added & (1u << 11)) != 0) names.Add("state11");
        if ((added & (1u << 12)) != 0) names.Add("state12");
        if ((added & (1u << 3)) != 0) names.Add("tireless");
        if ((added & (1u << 5)) != 0) names.Add("reflect");
        if ((added & (1u << 21)) != 0) names.Add("mimic");
        if ((added & (1u << 22)) != 0) names.Add("feather");
        if ((added & (1u << 23)) != 0) names.Add("supersprint");
        if (staminaDrop >= 8f) names.Add("stamina");
        var unknown = added & ~(HarmfulFlags | BeneficialFlags);
        if (unknown != 0) names.Add($"bit{unknown:X}");
        return names.Count == 0 ? "none" : string.Join('+', names);
    }

    private static string Token(string value) =>
        string.IsNullOrWhiteSpace(value) ? "none" : value.Replace(' ', '_').Replace('=', '_');

    private static void Write(string line)
    {
        if (!open || truncated)
        {
            return;
        }

        if (lines >= MaxLines)
        {
            truncated = true;
            var cut = "[ChocoboRacing][Diag] truncated";
            Svc.Log.Information(cut);
            Pending.AppendLine(cut);
            Flush();
            return;
        }

        lines++;
        var text = string.Create(CultureInfo.InvariantCulture, $"[ChocoboRacing][Diag] {line}");
        Svc.Log.Information(text);
        Pending.AppendLine(text);
    }

    private static void Flush()
    {
        if (path == null || Pending.Length == 0)
        {
            Pending.Clear();
            return;
        }

        try
        {
            File.AppendAllText(path, Pending.ToString());
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[ChocoboRacing] Could not write the race diagnostic file");
        }

        Pending.Clear();
    }
}
