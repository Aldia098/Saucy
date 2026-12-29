using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Saucy.ChocoboRacing;

// Learns coffer jumps, panel trigger size, and boost-panel pickups from clean race evidence.
// Defaults are the v2.3.0.11 rules. Learned values blend in as tries accumulate and stay inside safe limits.
// A red or purple panel never gets a smaller safe zone than a recorded hit, and a few clean passes cannot shrink it.
internal static class ChocoboRaceCofferTrial
{
    public const int FileVersion = 1;
    public const string FileName = "ChocoboRaceLearn.json";

    private const float Decay = 0.92f;
    private const float BlendTries = 4f;
    private const uint HarmfulFlags = (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
    private const uint SprintFlag = 1u << 2;
    private const uint SuperSprintFlag = 1u << 23;

    private readonly record struct SpotKey(uint Territory, uint DataId, int X, int Z);

    public sealed class Spot
    {
        public uint Territory { get; set; }
        public uint DataId { get; set; }
        public int X { get; set; }
        public int Z { get; set; }
        public string Kind { get; set; } = "";
        public float JumpTries { get; set; }
        public float JumpPicks { get; set; }
        public float NoJumpTries { get; set; }
        public float NoJumpPicks { get; set; }
        public float JumpGapSum { get; set; }
        public float JumpGapWeight { get; set; }
        public float JumpSecondsSum { get; set; }
        public float NearTries { get; set; }
        public float NearPicks { get; set; }
        public float MidTries { get; set; }
        public float MidPicks { get; set; }
        public float FarTries { get; set; }
        public float FarPicks { get; set; }
        public float FollowTries { get; set; }
        public float FollowBad { get; set; }
        public float HitWidth { get; set; }
        public float HitGap { get; set; }
        public float PassWidth { get; set; }
        public float ClearLead { get; set; }
        public float ClearLeadWeight { get; set; }
        public float StepTries { get; set; }
        public float StepHits { get; set; }
        public float StepOffset { get; set; }
        public int Tries { get; set; }
    }

    private sealed class FileModel
    {
        public int Version { get; set; }
        public int Races { get; set; }
        public List<Spot> Spots { get; set; } = [];
    }

    private sealed class Live
    {
        public uint DataId;
        public float Lateral;
        public float X;
        public float Z;
        public string Mode = "";
        public float Gap;
        public float Speed;
        public float JumpGap;
        public bool Chosen;
        public bool Done;
        public bool Jumped;
        public int Unseen;
        public long ResolvedAt;
        public bool FollowOpen;
    }

    private static readonly Dictionary<SpotKey, Spot> Spots = [];
    private static readonly Dictionary<ulong, Live> LiveCoffers = [];
    private static readonly Dictionary<ulong, Live> LivePanels = [];
    private static readonly HashSet<ulong> SeenThisFrame = [];
    private static readonly List<string> Changes = [];
    private static string folder = "";
    private static bool loaded;
    private static bool dirty;
    private static bool nextRaceJumps;
    private static bool raceJumps;
    private static byte lastHeld;
    private static float lastStamina = -1f;
    private static uint lastFlags;
    private static uint raceTerritory;
    private static int races;
    private static int updatedThisRace;

    public static int Races => races;
    public static int SpotCount => Spots.Count;
    public static string LastLoadNote { get; private set; } = "";

    public static void Load(string configFolder)
    {
        folder = configFolder;
        Spots.Clear();
        races = 0;
        loaded = true;
        LastLoadNote = "";
        var path = Path.Combine(folder, FileName);
        var backup = path + ".bak";
        if (!File.Exists(path))
        {
            LastLoadNote = "missing";
            Log("learn load missing, using defaults");
            return;
        }

        if (TryRead(path, out var model, out var why))
        {
            Apply(model);
            LastLoadNote = "loaded";
            return;
        }

        LastLoadNote = why;
        Log($"learn load {why}, using defaults");
        if (why != "newer" && File.Exists(backup) && TryRead(backup, out model, out _))
        {
            Apply(model);
            LastLoadNote = "backup";
            Log("learn load recovered from backup");
        }
    }

    public static void Save()
    {
        if (!loaded || folder.Length == 0 || !dirty)
        {
            return;
        }

        var path = Path.Combine(folder, FileName);
        if (File.Exists(path) && TryRead(path, out var existing, out _) && existing.Version > FileVersion)
        {
            Log("learn save skipped, file is a newer version");
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            var temp = path + ".tmp";
            var model = new FileModel { Version = FileVersion, Races = races, Spots = [.. Spots.Values] };
            File.WriteAllText(temp, JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(path))
            {
                File.Copy(path, path + ".bak", overwrite: true);
            }

            File.Copy(temp, path, overwrite: true);
            File.Delete(temp);
            dirty = false;
        }
        catch (Exception ex)
        {
            Log($"learn save failed {ex.GetType().Name}");
        }
    }

    public static void Reset()
    {
        Spots.Clear();
        races = 0;
        dirty = true;
        Save();
        Log("learn reset");
    }

    public static void BeginRace(uint territory)
    {
        raceTerritory = territory;
        raceJumps = nextRaceJumps;
        nextRaceJumps = !nextRaceJumps;
        LiveCoffers.Clear();
        LivePanels.Clear();
        SeenThisFrame.Clear();
        Changes.Clear();
        lastHeld = 0;
        lastStamina = -1f;
        lastFlags = 0;
        updatedThisRace = 0;
        foreach (var spot in Spots.Values)
        {
            DecaySpot(spot);
        }
    }

    public static void EndRace(bool learning)
    {
        if (learning)
        {
            races++;
            dirty = true;
        }

        Save();
        Log($"learn summary races={races} spots={Spots.Count} updated={updatedThisRace}");
    }

    public static void BeginFrame() => SeenThisFrame.Clear();

    public static void Note(ulong oid, uint dataId, float lateral, float gap, float speed, float x, float z, string mode)
    {
        if (mode is not ("jump" or "nojump" or "learned"))
        {
            return;
        }

        var live = LiveCoffers.TryGetValue(oid, out var found) ? found : new Live();
        live.DataId = dataId;
        live.Lateral = lateral;
        live.Gap = gap;
        live.Speed = speed;
        live.X = x;
        live.Z = z;
        live.Mode = mode;
        live.Unseen = 0;
        LiveCoffers[oid] = live;
        SeenThisFrame.Add(oid);
    }

    public static void NotePanel(ulong oid, uint dataId, float lateral, float gap, float speed, float x, float z, bool bad)
    {
        var live = LivePanels.TryGetValue(oid, out var found) ? found : new Live();
        live.DataId = dataId;
        live.Lateral = lateral;
        live.Gap = gap;
        live.Speed = speed;
        live.X = x;
        live.Z = z;
        live.Mode = bad ? "trap" : "boost";
        live.Unseen = 0;
        LivePanels[oid] = live;
        SeenThisFrame.Add(oid);
    }

    public static void NoteChosen(ulong oid)
    {
        if (LiveCoffers.TryGetValue(oid, out var live))
        {
            live.Chosen = true;
        }
    }

    public static void NoteCofferJump(ulong oid, float gap)
    {
        if (LiveCoffers.TryGetValue(oid, out var live))
        {
            live.Jumped = true;
            live.JumpGap = gap;
        }
    }

    public static void NotePanelJump(ulong oid, float lead)
    {
        if (LivePanels.TryGetValue(oid, out var live))
        {
            live.Jumped = true;
            live.JumpGap = lead;
        }
    }

    // Count a coffer try only after the approach ends, and only when the chocobo finished within 1 lane.
    // A hazard jump does not enter this path.
    public static void FinishFrame(uint territory, byte held, float ourLateral, bool learning)
    {
        if (held != 0 && lastHeld == 0)
        {
            Live? best = null;
            var bestGap = float.MaxValue;
            foreach (var live in LiveCoffers.Values)
            {
                if (live.Done || !live.Chosen)
                {
                    continue;
                }

                var gap = MathF.Abs(live.Gap);
                if (gap < bestGap)
                {
                    best = live;
                    bestGap = gap;
                }
            }

            if (best != null)
            {
                ResolveCoffer(territory, best, picked: true, ourLateral, learning);
            }
        }

        foreach (var (oid, live) in LiveCoffers)
        {
            if (live.Done)
            {
                CloseFollow(territory, live, learning);
                continue;
            }

            if (!SeenThisFrame.Contains(oid))
            {
                live.Unseen++;
            }

            if (!live.Chosen || (live.Gap > -1.2f && live.Unseen < 2))
            {
                continue;
            }

            ResolveCoffer(territory, live, picked: false, ourLateral, learning);
        }

        foreach (var (oid, live) in LivePanels)
        {
            if (live.Done)
            {
                continue;
            }

            if (!SeenThisFrame.Contains(oid))
            {
                live.Unseen++;
            }

            if (live.Gap > 0.4f && live.Unseen < 2)
            {
                continue;
            }

            live.Done = true;
            if (live.Mode == "trap")
            {
                RecordPass(territory, live, ourLateral, learning);
            }
        }

        lastHeld = held;
    }

    public static void Observe(uint territory, float stamina, uint flags, float ourLateral, bool learning)
    {
        if (lastStamina < 0f)
        {
            lastStamina = stamina;
            lastFlags = flags;
            return;
        }

        var added = flags & ~lastFlags;
        var drop = lastStamina - stamina;
        var rise = stamina - lastStamina;
        var super = (flags & SuperSprintFlag) != 0;
        var harmful = (added & HarmfulFlags) != 0 || (drop >= 8f && !super);
        if (learning && harmful)
        {
            BlameNearby(territory, ourLateral, drop);
        }

        if (learning && (rise >= 4f || (added & SprintFlag) != 0))
        {
            ConfirmBoost(territory, ourLateral, rise >= 4f, (added & SprintFlag) != 0);
        }

        lastStamina = stamina;
        lastFlags = flags;
    }

    public static (bool Jump, string Mode) Decide(bool learning, uint territory, uint dataId, float lateral, float x, float z, float aboveTrack, bool trackKnown)
    {
        if (!trackKnown || aboveTrack <= 1.2f)
        {
            return (false, "");
        }

        var fallback = raceJumps;
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot))
        {
            return (fallback, fallback ? "jump" : "nojump");
        }

        var jumpRate = Rate(spot.JumpPicks, spot.JumpTries);
        var noJumpRate = Rate(spot.NoJumpPicks, spot.NoJumpTries);
        var tries = spot.JumpTries + spot.NoJumpTries;
        if (spot.JumpTries < 2f || spot.NoJumpTries < 2f || jumpRate == noJumpRate)
        {
            return (fallback, fallback ? "jump" : "nojump");
        }

        var learned = jumpRate > noJumpRate;
        // While the evidence is thin, still take the other choice on the alternating race.
        if (tries < 6f && learned != fallback)
        {
            NoteChange(spot, fallback ? "jump" : "nojump", fallback ? "jump" : "nojump", tries);
            return (fallback, fallback ? "jump" : "nojump");
        }

        if (learned != fallback)
        {
            NoteChange(spot, fallback ? "jump" : "nojump", learned ? "jump" : "nojump", tries);
        }

        return (learned, "learned");
    }

    public static bool ShouldSkip(bool learning, uint territory, uint dataId, float x, float z)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.FollowTries < 3f)
        {
            return false;
        }

        var bad = spot.FollowBad / spot.FollowTries;
        if (bad < 0.6f)
        {
            return false;
        }

        NoteChange(spot, "take", "skip", spot.FollowTries);
        return true;
    }

    public static float CofferJumpGap(bool learning, uint territory, uint dataId, float x, float z, float speed, float fallback)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.JumpGapWeight < 2f)
        {
            return fallback;
        }

        var learned = spot.JumpGapSum / spot.JumpGapWeight;
        if (spot.JumpSecondsSum > 0f && speed > 1f)
        {
            var fromTime = spot.JumpSecondsSum / spot.JumpGapWeight * speed;
            learned = (learned + fromTime) * 0.5f;
        }

        var blend = spot.JumpGapWeight / (spot.JumpGapWeight + BlendTries);
        var value = fallback + (learned - fallback) * blend;
        // Never start the coffer jump later than the current rule, and never more than 1 yalm earlier.
        value = Math.Clamp(value, fallback, fallback + 1f);
        if (MathF.Abs(value - fallback) > 0.05f)
        {
            NoteChange(spot, fallback.ToString("F2", CultureInfo.InvariantCulture), value.ToString("F2", CultureInfo.InvariantCulture), spot.JumpGapWeight);
        }

        return value;
    }

    public static (float Clearance, float Radius) PanelLimits(bool learning, uint territory, uint dataId, float x, float z, float clearance, float radius)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot))
        {
            return (clearance, radius);
        }

        var learnedClear = clearance;
        if (spot.HitWidth > 0f)
        {
            learnedClear = Math.Max(clearance, spot.HitWidth + 0.2f);
        }

        var learnedRadius = radius;
        if (spot.HitGap > 0f)
        {
            learnedRadius = Math.Max(radius, Math.Min(7f, spot.HitGap));
        }

        if (learnedClear > clearance + 0.01f || learnedRadius > radius + 0.01f)
        {
            NoteChange(spot, $"{clearance:F2}/{radius:F2}", $"{learnedClear:F2}/{learnedRadius:F2}", spot.Tries);
        }

        return (learnedClear, learnedRadius);
    }

    public static float PanelJumpLead(bool learning, uint territory, uint dataId, float x, float z, float fallback)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.ClearLeadWeight < 2f)
        {
            return fallback;
        }

        var learned = spot.ClearLead / spot.ClearLeadWeight;
        var blend = spot.ClearLeadWeight / (spot.ClearLeadWeight + BlendTries);
        var value = fallback + (learned - fallback) * blend;
        // Traps are never tried later than the current jump.
        value = Math.Max(fallback, Math.Min(fallback + 1.5f, value));
        if (value > fallback + 0.05f)
        {
            NoteChange(spot, fallback.ToString("F2", CultureInfo.InvariantCulture), value.ToString("F2", CultureInfo.InvariantCulture), spot.ClearLeadWeight);
        }

        return value;
    }

    public static float BoostOffset(bool learning, uint territory, uint dataId, float x, float z, float fallback)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.StepTries < 3f || spot.StepHits < 2f)
        {
            return fallback;
        }

        var learned = Math.Clamp(spot.StepOffset, 0.8f, fallback + 0.3f);
        var blend = spot.StepTries / (spot.StepTries + BlendTries);
        return fallback + (learned - fallback) * blend;
    }

    public static bool ShouldSkipLive(bool learning, ulong oid) =>
        learning && LiveCoffers.TryGetValue(oid, out var live) && ShouldSkip(true, raceTerritory, live.DataId, live.X, live.Z);

    public static float LiveCofferJumpGap(bool learning, ulong oid, float fallback) =>
        LiveCoffers.TryGetValue(oid, out var live)
            ? CofferJumpGap(learning, raceTerritory, live.DataId, live.X, live.Z, live.Speed, fallback)
            : fallback;

    public static float LivePanelJumpLead(bool learning, ulong oid, float fallback) =>
        LivePanels.TryGetValue(oid, out var live)
            ? PanelJumpLead(learning, raceTerritory, live.DataId, live.X, live.Z, fallback)
            : fallback;

    public static string Describe(uint territory, uint dataId, float x, float z)
    {
        if (!TrySpot(territory, dataId, x, z, out var spot))
        {
            return "none";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"kind={spot.Kind} tries={spot.Tries} jump={spot.JumpPicks:F1}/{spot.JumpTries:F1} nojump={spot.NoJumpPicks:F1}/{spot.NoJumpTries:F1} hitWidth={spot.HitWidth:F2} hitGap={spot.HitGap:F2} passWidth={spot.PassWidth:F2} step={spot.StepHits:F1}/{spot.StepTries:F1} offset={spot.StepOffset:F2}");
    }

    // Test hook: plant a wrong coffer conclusion so a later race can correct it.
    public static void ForceCoffer(uint territory, uint dataId, float x, float z, bool jump, float tries)
    {
        var spot = Get(territory, dataId, x, z, "coffer");
        spot.JumpTries = jump ? tries : 0f;
        spot.JumpPicks = jump ? tries : 0f;
        spot.NoJumpTries = jump ? 0f : tries;
        spot.NoJumpPicks = jump ? 0f : tries;
        spot.Tries = (int)tries;
        dirty = true;
    }

    public static void RecordCoffer(uint territory, uint dataId, float x, float z, string mode, bool picked, float offset, float jumpGap, float speed)
    {
        if (mode is not ("jump" or "nojump") || offset > 1f)
        {
            return;
        }

        var spot = Get(territory, dataId, x, z, "coffer");
        if (mode == "jump")
        {
            spot.JumpTries++;
            if (picked)
            {
                spot.JumpPicks++;
                if (jumpGap > 0f)
                {
                    spot.JumpGapSum += jumpGap;
                    spot.JumpGapWeight++;
                    if (speed > 1f)
                    {
                        spot.JumpSecondsSum += jumpGap / speed;
                    }
                }
            }
        }
        else
        {
            spot.NoJumpTries++;
            if (picked)
            {
                spot.NoJumpPicks++;
            }
        }

        if (offset <= 0.35f)
        {
            spot.NearTries++;
            if (picked) spot.NearPicks++;
        }
        else if (offset <= 0.7f)
        {
            spot.MidTries++;
            if (picked) spot.MidPicks++;
        }
        else
        {
            spot.FarTries++;
            if (picked) spot.FarPicks++;
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordHit(uint territory, uint dataId, float x, float z, float width, float gap)
    {
        var spot = Get(territory, dataId, x, z, dataId is 2005040 or 2005039 ? "trap" : "other");
        spot.HitWidth = Math.Max(spot.HitWidth, width);
        spot.HitGap = Math.Max(spot.HitGap, gap);
        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordCleanPass(uint territory, uint dataId, float x, float z, float width, float lead, bool jumped)
    {
        var spot = Get(territory, dataId, x, z, "trap");
        spot.PassWidth = Math.Max(spot.PassWidth, width);
        if (jumped && lead > 0f)
        {
            spot.ClearLead += lead;
            spot.ClearLeadWeight++;
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordBoost(uint territory, uint dataId, float x, float z, float offset, bool stepped)
    {
        var spot = Get(territory, dataId, x, z, "boost");
        spot.StepTries++;
        if (stepped)
        {
            spot.StepHits++;
            spot.StepOffset = Math.Max(spot.StepOffset, offset);
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    private static void ResolveCoffer(uint territory, Live live, bool picked, float ourLateral, bool learning)
    {
        live.Done = true;
        live.FollowOpen = true;
        live.ResolvedAt = Environment.TickCount64;
        if (!learning || !live.Chosen)
        {
            return;
        }

        var mode = live.Mode == "learned" ? (live.Jumped ? "jump" : "nojump") : live.Mode;
        RecordCoffer(territory, live.DataId, live.X, live.Z, mode, picked, MathF.Abs(ourLateral - live.Lateral), live.JumpGap, live.Speed);
    }

    private static void CloseFollow(uint territory, Live live, bool learning)
    {
        if (!live.FollowOpen || Environment.TickCount64 - live.ResolvedAt < 3000)
        {
            return;
        }

        live.FollowOpen = false;
        if (!learning || !live.Chosen)
        {
            return;
        }

        var spot = Get(territory, live.DataId, live.X, live.Z, "coffer");
        spot.FollowTries++;
        dirty = true;
    }

    private static void BlameNearby(uint territory, float ourLateral, float drop)
    {
        Live? best = null;
        var bestDist = 1.2f;
        foreach (var live in LivePanels.Values)
        {
            if (live.Mode != "trap" || live.Gap is > 6f or < -2f)
            {
                continue;
            }

            var dist = MathF.Abs(ourLateral - live.Lateral);
            if (dist < bestDist)
            {
                best = live;
                bestDist = dist;
            }
        }

        // A hit with no panel beside the chocobo is left unassigned, so a monster or another racer is not blamed on a panel.
        if (best == null)
        {
            MarkFollowBad(territory);
            return;
        }

        RecordHit(territory, best.DataId, best.X, best.Z, bestDist, Math.Max(0f, best.Gap));
        if (drop >= 8f)
        {
            MarkFollowBad(territory);
        }
    }

    private static void MarkFollowBad(uint territory)
    {
        foreach (var live in LiveCoffers.Values)
        {
            if (!live.FollowOpen)
            {
                continue;
            }

            live.FollowOpen = false;
            var spot = Get(territory, live.DataId, live.X, live.Z, "coffer");
            spot.FollowTries++;
            spot.FollowBad++;
            dirty = true;
        }
    }

    private static void ConfirmBoost(uint territory, float ourLateral, bool stamina, bool sprint)
    {
        foreach (var live in LivePanels.Values)
        {
            if (live.Mode != "boost" || live.Done || live.Gap > 1.2f || live.Gap < -1.5f)
            {
                continue;
            }

            var green = live.DataId == 2005041;
            var blue = live.DataId == 2005038;
            if ((green && stamina) || (blue && sprint))
            {
                live.Done = true;
                RecordBoost(territory, live.DataId, live.X, live.Z, MathF.Abs(ourLateral - live.Lateral), stepped: true);
            }
        }
    }

    private static void RecordPass(uint territory, Live live, float ourLateral, bool learning)
    {
        if (!learning)
        {
            return;
        }

        RecordCleanPass(territory, live.DataId, live.X, live.Z, MathF.Abs(ourLateral - live.Lateral), live.JumpGap, live.Jumped);
    }

    private static bool TrySpot(uint territory, uint dataId, float x, float z, out Spot spot) =>
        Spots.TryGetValue(Key(territory, dataId, x, z), out spot!);

    private static Spot Get(uint territory, uint dataId, float x, float z, string kind)
    {
        var key = Key(territory, dataId, x, z);
        if (!Spots.TryGetValue(key, out var spot))
        {
            spot = new Spot { Territory = territory, DataId = dataId, X = key.X, Z = key.Z, Kind = kind };
            Spots[key] = spot;
        }

        return spot;
    }

    private static SpotKey Key(uint territory, uint dataId, float x, float z) =>
        new(territory, dataId, (int)MathF.Round(x), (int)MathF.Round(z));

    private static float Rate(float picks, float tries) => tries <= 0f ? 0f : picks / tries;

    private static void DecaySpot(Spot spot)
    {
        spot.JumpTries *= Decay;
        spot.JumpPicks *= Decay;
        spot.NoJumpTries *= Decay;
        spot.NoJumpPicks *= Decay;
        spot.JumpGapSum *= Decay;
        spot.JumpGapWeight *= Decay;
        spot.JumpSecondsSum *= Decay;
        spot.NearTries *= Decay;
        spot.NearPicks *= Decay;
        spot.MidTries *= Decay;
        spot.MidPicks *= Decay;
        spot.FarTries *= Decay;
        spot.FarPicks *= Decay;
        spot.FollowTries *= Decay;
        spot.FollowBad *= Decay;
        spot.ClearLead *= Decay;
        spot.ClearLeadWeight *= Decay;
        spot.StepTries *= Decay;
        spot.StepHits *= Decay;
    }

    private static void NoteChange(Spot spot, string fallback, string learned, float tries)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"learn spot={spot.Territory}:{spot.DataId}:{spot.X}:{spot.Z} default={fallback} learned={learned} tries={tries:F1}");
        if (Changes.Contains(line))
        {
            return;
        }

        Changes.Add(line);
        Log(line);
    }

    private static bool TryRead(string path, out FileModel model, out string why)
    {
        model = new FileModel();
        why = "damaged";
        try
        {
            var parsed = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path));
            if (parsed == null)
            {
                return false;
            }

            if (parsed.Version > FileVersion)
            {
                why = "newer";
                return false;
            }

            if (parsed.Version <= 0)
            {
                return false;
            }

            model = parsed;
            why = "";
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Apply(FileModel model)
    {
        races = Math.Max(0, model.Races);
        foreach (var spot in model.Spots)
        {
            Spots[new SpotKey(spot.Territory, spot.DataId, spot.X, spot.Z)] = spot;
        }
    }

    public static Action<string>? LogSink;

    private static void Log(string line) => LogSink?.Invoke(line);
}
