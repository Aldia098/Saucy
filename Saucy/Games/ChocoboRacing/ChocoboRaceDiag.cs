using Dalamud.Game.ClientState.Objects.Types;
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
    private const int MaxLines = 400;
    private const int FlushEvery = 25;
    // StatusFlags bit N is ChocoboRaceStatus row N. Rows 6-10 are the trap and monster hits.
    // Row 2 is the sprint the driver already reads. Rows 1, 11 and 12 have no Status sheet link; they showed up
    // with sprint, item use, and panel pickups, and they are not trap hits.
    private const uint HarmfulFlags = (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
    private const uint BeneficialFlags = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 5) | (1u << 11) | (1u << 12) | (1u << 21) | (1u << 22) | (1u << 23);

    private static readonly HashSet<ulong> Seen = [];
    private static readonly Dictionary<ulong, TrackedPickup> Pickups = [];
    private static readonly Dictionary<ulong, TrackedPanel> Panels = [];
    private static readonly StringBuilder Pending = new();
    private static string? path;
    private static int lines;
    private static int stamp;
    private static bool open;
    private static bool truncated;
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
    private static bool haveSample;
    private static long lastStaminaSampleAt;
    private const uint SuperSprintFlag = 1u << 23;

    internal readonly record struct CofferHeight(float ObjectY, float TrackY, float ChocoboY, float AboveTrack, bool TrackKnown, string Mode);

    private readonly record struct TrackedPickup(string Kind, uint DataId, float Gap, float Lateral, bool Done, int Stamp, CofferHeight? Height, bool Chosen);
    private readonly record struct TrackedPanel(uint DataId, float Gap, float Lateral, bool Passed);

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
        lastAct = "";
        lastJump = "";
        FiredJumps.Clear();
        CofferJumps.Clear();
        CofferDecisions.Clear();
        lastNear = "none";
        haveSample = false;
        lastStaminaSampleAt = 0;
        Seen.Clear();
        Pickups.Clear();
        Panels.Clear();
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
    }

    public static void NotePose(float lateral, int lane, float speed, string reason)
    {
        lastLateral = lateral;
        lastLane = lane;
        lastSpeed = speed;
        lastReason = Token(reason);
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

    public static void Tick()
    {
        if (!open || !ChocoboRaceReader.TryGetDirector(out var director) || !ChocoboRaceReader.TryGetLocalRacer(out var racer))
        {
            return;
        }

        var flags = racer.StatusFlags;
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        var held = director->HeldItem;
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
                MarkNearestPickup(held, prefer: "coffer");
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

            // A coffer can vanish a frame before HeldItem updates. Wait one missed frame before calling it gone.
            if (pickup.Gap > -1.2f && stamp - pickup.Stamp < 2)
            {
                continue;
            }

            Pickups[oid] = pickup with { Done = true };
            var why = held != 0 ? "holding" : pickup.Gap > -1.2f ? "gone" : "passed";
            Write($"miss kind={pickup.Kind} id={pickup.DataId} oid={oid:X} gap={pickup.Gap:F2} lat={pickup.Lateral:F2} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1} why={why}{HeightText(oid, pickup.Height, CofferJumps.Contains(oid))}{ModeText(oid)}");
            Flush();
        }

        var now = Environment.TickCount64;
        if (lastStaminaSampleAt == 0 || now - lastStaminaSampleAt >= 3000)
        {
            lastStaminaSampleAt = now;
            var progress = ChocoboRaceReader.GetProgressPercent();
            Write($"stam stamina={stamina:F1} progress={progress:F1} sprint={(((flags & (1u << 2)) != 0) ? 1 : 0)} super={(((flags & SuperSprintFlag) != 0) ? 1 : 0)} held={held} lane={lastLane} our={lastLateral:F2} spd={lastSpeed:F1}");
        }

        lastFlags = flags;
        lastStamina = stamina;
        lastHeld = held;
        haveSample = true;
        stamp++;
        if (lines > 0 && lines % FlushEvery == 0)
        {
            Flush();
        }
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

    private static void MarkNearestPickup(byte held, string prefer)
    {
        ulong best = 0;
        var bestGap = float.MaxValue;
        foreach (var (oid, pickup) in Pickups)
        {
            if (pickup.Done || pickup.Kind != prefer)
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

        if (best == 0)
        {
            foreach (var (oid, pickup) in Pickups)
            {
                if (pickup.Done)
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
