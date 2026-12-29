using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saucy.ChocoboRacing;

// Learns coffer jumps, panel trigger size, and boost-panel pickups from clean race evidence.
// Defaults are the v2.3.0.11 rules. Learned values blend in as tries accumulate and stay inside safe limits.
// A red or purple panel never gets a smaller safe zone than the default, and a few clean passes cannot shrink it.
internal static class ChocoboRaceCofferTrial
{
    public const int FileVersion = 1;
    public const string FileName = "ChocoboRaceLearn.json";

    private const float Decay = 0.92f;
    private const float BlendTries = 4f;
    private const float SpotMatch = 1.5f;
    private const float RedBlameRange = 4.5f;
    private const float PurpleBlameRange = 3.0f;
    private const float RedWidthCap = 4.2f;
    private const float PurpleWidthCap = 2.4f;
    private const uint HarmfulFlags = (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
    private const uint SprintFlag = 1u << 2;
    private const uint SuperSprintFlag = 1u << 23;

    public sealed class Spot
    {
        public uint Territory { get; set; }
        public uint DataId { get; set; }
        public float X { get; set; }
        public float Z { get; set; }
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
        public float HitCount { get; set; }
        public float EdgePasses { get; set; }
        public float JumpLeadAdd { get; set; }
        public float JumpLeadPasses { get; set; }
        public float StepTries { get; set; }
        public float StepHits { get; set; }
        public float StepHitOffset { get; set; }
        public float StepMissOffset { get; set; }
        public int Tries { get; set; }
        public int Seen { get; set; }
        [JsonIgnore]
        public int LastDecayRace { get; set; }
        [JsonIgnore]
        public int LastSeenRace { get; set; }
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
        public bool Hit;
        public int Unseen;
        public long ResolvedAt;
        public bool FollowOpen;
    }

    private readonly record struct Nearby(float Lateral, float Gap);

    private static readonly List<Spot> Spots = [];
    private static readonly Dictionary<ulong, Live> LiveCoffers = [];
    private static readonly Dictionary<ulong, Live> LivePanels = [];
    private static readonly List<Nearby> Monsters = [];
    private static readonly List<Nearby> Racers = [];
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
    private static int raceSerial;
    private static int updatedThisRace;
    private static long ownSprintAt;
    private static long ownStaminaAt;

    public static int Races => races;
    public static int SpotCount => Spots.Count;
    public static string LastLoadNote { get; private set; } = "";

    public static void Load(string configFolder)
    {
        folder = configFolder;
        Spots.Clear();
        races = 0;
        raceSerial = 0;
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
        if (why == "newer")
        {
            return;
        }

        if (File.Exists(backup) && TryRead(backup, out model, out _))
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
        if (File.Exists(path) && ReadVersion(path) > FileVersion)
        {
            Log("learn save skipped, file is a newer version");
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            var temp = path + ".tmp";
            var model = new FileModel { Version = FileVersion, Races = races, Spots = [.. Spots] };
            File.WriteAllText(temp, JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(path) && TryRead(path, out _, out _))
            {
                File.Copy(path, path + ".bak", overwrite: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }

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
        var path = folder.Length == 0 ? "" : Path.Combine(folder, FileName);
        Save();
        if (path.Length > 0)
        {
            TryDelete(path + ".bak");
            TryDelete(path + ".tmp");
        }

        Log("learn reset");
    }

    public static void BeginRace(uint territory, bool learning)
    {
        raceTerritory = territory;
        raceJumps = nextRaceJumps;
        nextRaceJumps = !nextRaceJumps;
        LiveCoffers.Clear();
        LivePanels.Clear();
        Monsters.Clear();
        Racers.Clear();
        SeenThisFrame.Clear();
        Changes.Clear();
        lastHeld = 0;
        lastStamina = -1f;
        lastFlags = 0;
        ownSprintAt = 0;
        ownStaminaAt = 0;
        updatedThisRace = 0;
        if (learning)
        {
            raceSerial++;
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

    public static void BeginFrame()
    {
        SeenThisFrame.Clear();
        Monsters.Clear();
        Racers.Clear();
    }

    public static void NoteMonster(float lateral, float gap) => Monsters.Add(new Nearby(lateral, gap));

    public static void NoteRacer(float lateral, float gap) => Racers.Add(new Nearby(lateral, gap));

    // A sprint or stamina rise within about 1 s of our own item or ability is not a panel pickup.
    public static void NoteOwnItem(uint itemId)
    {
        if (itemId is 3)
        {
            ownSprintAt = Environment.TickCount64;
        }

        if (itemId is 1 or 2 or 10)
        {
            ownStaminaAt = Environment.TickCount64;
        }
    }

    public static void NoteOwnAbility(uint abilityId)
    {
        if (abilityId is >= 1 and <= 3 or 58 or >= 52 and <= 54)
        {
            ownSprintAt = Environment.TickCount64;
        }

        if (abilityId is >= 4 and <= 6 or >= 10 and <= 15 or >= 48 and <= 50 or >= 52 and <= 54)
        {
            ownStaminaAt = Environment.TickCount64;
        }
    }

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

    public static void NotePanelJump(ulong oid, float impactGap)
    {
        if (LivePanels.TryGetValue(oid, out var live))
        {
            live.Jumped = true;
            live.JumpGap = impactGap;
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

        foreach (var live in LiveCoffers.Values)
        {
            if (live.Done)
            {
                CloseFollow(territory, live, learning);
                continue;
            }

            if (!SeenThisFrame.Contains(FindOid(LiveCoffers, live)))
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

            // A boost flag can arrive while the panel is still a few yalms ahead, and a late flag
            // can arrive after the panel is beside us. Settle a miss only once it is clearly passed.
            var boostOpen = live.Mode == "boost" && live.Gap > -1.0f && live.Unseen < 2;
            if (boostOpen || (live.Mode != "boost" && live.Gap > 0.4f && live.Unseen < 2))
            {
                continue;
            }

            live.Done = true;
            if (!learning)
            {
                continue;
            }

            if (live.Mode == "trap" && !live.Hit)
            {
                RecordCleanPass(territory, live.DataId, live.X, live.Z, MathF.Abs(ourLateral - live.Lateral), live.Jumped);
            }
            else if (live.Mode == "boost")
            {
                var offset = MathF.Abs(ourLateral - live.Lateral);
                if (offset <= 2.5f)
                {
                    RecordBoost(territory, live.DataId, live.X, live.Z, offset, stepped: false);
                }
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

        var now = Environment.TickCount64;
        var sprint = (added & SprintFlag) != 0 && now - ownSprintAt >= 1000;
        var staminaGain = rise >= 4f && now - ownStaminaAt >= 1000;
        if (learning && (sprint || staminaGain))
        {
            ConfirmBoost(territory, ourLateral, staminaGain, sprint);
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
        if (spot.JumpTries < 2f || spot.NoJumpTries < 2f || MathF.Abs(jumpRate - noJumpRate) < 0.2f)
        {
            return (fallback, fallback ? "jump" : "nojump");
        }

        var learned = jumpRate > noJumpRate;
        CountAppearance(spot);
        // After a choice takes over, try the other one every fourth appearance.
        if (spot.Seen % 4 == 0)
        {
            var other = !learned;
            NoteChange(spot, learned ? "jump" : "nojump", other ? "jump" : "nojump", spot.JumpTries + spot.NoJumpTries);
            return (other, other ? "jump" : "nojump");
        }

        if (learned != fallback)
        {
            NoteChange(spot, fallback ? "jump" : "nojump", learned ? "jump" : "nojump", spot.JumpTries + spot.NoJumpTries);
        }

        return (learned, "learned");
    }

    public static bool ShouldSkip(bool learning, uint territory, uint dataId, float x, float z)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.FollowTries < 3f)
        {
            return false;
        }

        if (spot.FollowBad / spot.FollowTries < 0.6f)
        {
            return false;
        }

        CountAppearance(spot);
        if (spot.Seen % 4 == 0)
        {
            NoteChange(spot, "skip", "take", spot.FollowTries);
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
            learned = (learned + spot.JumpSecondsSum / spot.JumpGapWeight * speed) * 0.5f;
        }

        var blend = spot.JumpGapWeight / (spot.JumpGapWeight + BlendTries);
        var value = Math.Clamp(fallback + (learned - fallback) * blend, fallback, fallback + 1f);
        if (MathF.Abs(value - fallback) > 0.05f)
        {
            NoteChange(spot, fallback.ToString("F2", CultureInfo.InvariantCulture), value.ToString("F2", CultureInfo.InvariantCulture), spot.JumpGapWeight);
        }

        return value;
    }

    public static (float Clearance, float Radius) PanelLimits(bool learning, uint territory, uint dataId, float x, float z, float clearance, float radius)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.HitCount <= 0f)
        {
            return (clearance, radius);
        }

        var cap = dataId == 2005040 ? RedWidthCap : PurpleWidthCap;
        var strength = spot.HitCount / (spot.HitCount + 2f);
        var learnedClear = clearance;
        if (spot.HitWidth > clearance)
        {
            learnedClear = Math.Min(cap, clearance + (spot.HitWidth - clearance) * strength);
        }

        var learnedRadius = radius;
        if (spot.HitGap > radius)
        {
            learnedRadius = Math.Min(7f, radius + (spot.HitGap - radius) * strength);
        }

        if (learnedClear > clearance + 0.01f || learnedRadius > radius + 0.01f)
        {
            NoteChange(spot, $"{clearance:F2}/{radius:F2}", $"{learnedClear:F2}/{learnedRadius:F2}", spot.HitCount);
        }

        return (Math.Max(clearance, learnedClear), Math.Max(radius, learnedRadius));
    }

    public static float PanelJumpLead(bool learning, uint territory, uint dataId, float x, float z, float fallback)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.JumpLeadAdd <= 0f)
        {
            return fallback;
        }

        var value = Math.Min(fallback + 1.5f, fallback + spot.JumpLeadAdd);
        if (value > fallback + 0.05f)
        {
            NoteChange(spot, fallback.ToString("F2", CultureInfo.InvariantCulture), value.ToString("F2", CultureInfo.InvariantCulture), spot.HitCount);
        }

        return value;
    }

    public static float BoostOffset(bool learning, uint territory, uint dataId, float x, float z, float fallback)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.StepTries < 3f)
        {
            return fallback;
        }

        var learned = fallback;
        if (spot.StepHits > 0f && spot.StepMissOffset > 0f && spot.StepMissOffset < spot.StepHitOffset)
        {
            learned = (spot.StepHitOffset + spot.StepMissOffset) * 0.5f;
        }
        else if (spot.StepHits > 0f)
        {
            learned = spot.StepHitOffset;
        }

        learned = Math.Clamp(learned, 0.8f, fallback + 0.3f);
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
            $"kind={spot.Kind} tries={spot.Tries} jump={spot.JumpPicks:F1}/{spot.JumpTries:F1} nojump={spot.NoJumpPicks:F1}/{spot.NoJumpTries:F1} hitWidth={spot.HitWidth:F2} hitGap={spot.HitGap:F2} hits={spot.HitCount:F1} leadAdd={spot.JumpLeadAdd:F2} step={spot.StepHits:F1}/{spot.StepTries:F1} hitOff={spot.StepHitOffset:F2} missOff={spot.StepMissOffset:F2}");
    }

    public static float LearnedWidth(uint territory, uint dataId, float x, float z, float fallback)
    {
        var (clearance, _) = PanelLimits(true, territory, dataId, x, z, fallback, 5f);
        return clearance;
    }

    public static void RecordCoffer(uint territory, uint dataId, float x, float z, string mode, bool picked, float offset, float jumpGap, float speed)
    {
        if (mode is not ("jump" or "nojump") || offset > 1f)
        {
            return;
        }

        var spot = Touch(territory, dataId, x, z, "coffer");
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

    public static void RecordHit(uint territory, uint dataId, float x, float z, float width, float gap, bool jumped)
    {
        var spot = Touch(territory, dataId, x, z, "trap");
        spot.HitCount++;
        spot.HitWidth = Math.Max(spot.HitWidth, width);
        spot.HitGap = Math.Max(spot.HitGap, gap);
        spot.EdgePasses = 0f;
        if (jumped)
        {
            spot.JumpLeadAdd = Math.Min(1.5f, spot.JumpLeadAdd + 0.35f);
            spot.JumpLeadPasses = 0f;
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordCleanPass(uint territory, uint dataId, float x, float z, float width, bool jumped = false)
    {
        var spot = Touch(territory, dataId, x, z, "trap");
        var edge = spot.HitWidth > 0f ? spot.HitWidth : width;
        if (width >= edge - 0.45f)
        {
            spot.EdgePasses++;
            if (spot.EdgePasses >= 4f && spot.HitWidth > 0f)
            {
                spot.HitWidth = Math.Max(0f, spot.HitWidth - 0.15f);
                spot.HitGap = Math.Max(0f, spot.HitGap - 0.1f);
                spot.EdgePasses = 0f;
            }
        }

        if (jumped && spot.JumpLeadAdd > 0f)
        {
            spot.JumpLeadPasses++;
            if (spot.JumpLeadPasses >= 4f)
            {
                spot.JumpLeadAdd = Math.Max(0f, spot.JumpLeadAdd - 0.10f);
                spot.JumpLeadPasses = 0f;
            }
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordBoost(uint territory, uint dataId, float x, float z, float offset, bool stepped)
    {
        var spot = Touch(territory, dataId, x, z, "boost");
        spot.StepTries++;
        if (stepped)
        {
            spot.StepHits++;
            // A farther hit widens the learned edge. Later closer hits pull a one-off extreme back.
            spot.StepHitOffset = spot.StepHitOffset <= 0f || offset >= spot.StepHitOffset
                ? offset
                : spot.StepHitOffset + (offset - spot.StepHitOffset) * 0.25f;
        }
        else
        {
            spot.StepMissOffset = spot.StepMissOffset <= 0f || offset <= spot.StepMissOffset
                ? offset
                : spot.StepMissOffset + (offset - spot.StepMissOffset) * 0.25f;
        }

        spot.Tries++;
        updatedThisRace++;
        dirty = true;
    }

    public static void RecordFollow(uint territory, uint dataId, float x, float z, bool bad)
    {
        var spot = Touch(territory, dataId, x, z, "coffer");
        spot.FollowTries++;
        if (bad)
        {
            spot.FollowBad++;
        }

        dirty = true;
    }

    private static void ResolveCoffer(uint territory, Live live, bool picked, float ourLateral, bool learning)
    {
        live.Done = true;
        if (!learning || !live.Chosen)
        {
            return;
        }

        live.FollowOpen = true;
        live.ResolvedAt = Environment.TickCount64;
        var mode = live.Mode == "learned" ? (live.Jumped ? "jump" : "nojump") : live.Mode;
        RecordCoffer(territory, live.DataId, live.X, live.Z, mode, picked, MathF.Abs(ourLateral - live.Lateral), live.JumpGap, live.Speed);
    }

    private static void CloseFollow(uint territory, Live live, bool learning)
    {
        if (!live.FollowOpen || !learning || !live.Chosen || Environment.TickCount64 - live.ResolvedAt < 3000)
        {
            return;
        }

        live.FollowOpen = false;
        RecordFollow(territory, live.DataId, live.X, live.Z, bad: false);
    }

    private static void BlameNearby(uint territory, float ourLateral, float drop)
    {
        Live? best = null;
        var bestScore = float.MaxValue;
        foreach (var live in LivePanels.Values)
        {
            if (live.Mode != "trap" || live.Gap is > 6f or < -2f)
            {
                continue;
            }

            var dist = MathF.Abs(ourLateral - live.Lateral);
            var range = live.DataId == 2005040 ? RedBlameRange : PurpleBlameRange;
            if (dist > range)
            {
                continue;
            }

            var score = MathF.Abs(live.Gap) + dist;
            if (score < bestScore)
            {
                best = live;
                bestScore = score;
            }
        }

        var monster = Plausible(Monsters, ourLateral, 2.2f, 8f);
        var racer = Plausible(Racers, ourLateral, 2.5f, 8f);
        if (best == null || monster || racer)
        {
            if (best != null && (monster || racer))
            {
                Log("learn hit left unassigned, monster or another racer is also plausible");
            }

            MarkFollowBad(territory);
            return;
        }

        best.Hit = true;
        RecordHit(territory, best.DataId, best.X, best.Z, MathF.Abs(ourLateral - best.Lateral), Math.Max(0f, best.Gap), best.Jumped);
        if (drop >= 8f)
        {
            MarkFollowBad(territory);
        }
    }

    private static bool Plausible(List<Nearby> items, float ourLateral, float lateralRange, float gapRange)
    {
        foreach (var item in items)
        {
            if (MathF.Abs(item.Gap) <= gapRange && MathF.Abs(ourLateral - item.Lateral) <= lateralRange)
            {
                return true;
            }
        }

        return false;
    }

    private static void MarkFollowBad(uint territory)
    {
        foreach (var live in LiveCoffers.Values)
        {
            if (!live.FollowOpen || !live.Chosen)
            {
                continue;
            }

            live.FollowOpen = false;
            RecordFollow(territory, live.DataId, live.X, live.Z, bad: true);
        }
    }

    private static void ConfirmBoost(uint territory, float ourLateral, bool stamina, bool sprint)
    {
        Live? best = null;
        var bestScore = float.MaxValue;
        foreach (var live in LivePanels.Values)
        {
            if (live.Mode != "boost" || live.Done || live.Gap > 6.5f || live.Gap < -1.5f)
            {
                continue;
            }

            var offset = MathF.Abs(ourLateral - live.Lateral);
            if (offset > 2.5f)
            {
                continue;
            }

            var green = live.DataId == 2005041;
            var blue = live.DataId == 2005038;
            if (!((green && stamina) || (blue && sprint)))
            {
                continue;
            }

            var score = MathF.Abs(live.Gap) + offset;
            if (score < bestScore)
            {
                best = live;
                bestScore = score;
            }
        }

        if (best == null)
        {
            return;
        }

        best.Done = true;
        RecordBoost(territory, best.DataId, best.X, best.Z, MathF.Abs(ourLateral - best.Lateral), stepped: true);
    }

    private static void CountAppearance(Spot spot)
    {
        if (spot.LastSeenRace == raceSerial)
        {
            return;
        }

        spot.LastSeenRace = raceSerial;
        spot.Seen++;
    }

    private static Spot Touch(uint territory, uint dataId, float x, float z, string kind)
    {
        if (!TrySpot(territory, dataId, x, z, out var spot))
        {
            spot = new Spot { Territory = territory, DataId = dataId, X = x, Z = z, Kind = kind };
            Spots.Add(spot);
        }

        if (spot.LastDecayRace != raceSerial)
        {
            DecaySpot(spot);
            spot.LastDecayRace = raceSerial;
        }

        return spot;
    }

    private static bool TrySpot(uint territory, uint dataId, float x, float z, out Spot spot)
    {
        spot = null!;
        var best = SpotMatch;
        foreach (var candidate in Spots)
        {
            if (candidate.Territory != territory || candidate.DataId != dataId)
            {
                continue;
            }

            var dx = candidate.X - x;
            var dz = candidate.Z - z;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist <= best)
            {
                best = dist;
                spot = candidate;
            }
        }

        return spot != null;
    }

    private static ulong FindOid(Dictionary<ulong, Live> lives, Live live)
    {
        foreach (var (oid, value) in lives)
        {
            if (ReferenceEquals(value, live))
            {
                return oid;
            }
        }

        return 0;
    }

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
        spot.HitCount *= Decay;
        spot.EdgePasses *= Decay;
        spot.StepTries *= Decay;
        spot.StepHits *= Decay;
        spot.JumpLeadPasses *= Decay;
    }

    private static void NoteChange(Spot spot, string fallback, string learned, float tries)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"learn spot={spot.Territory}:{spot.DataId}:{spot.X:F1}:{spot.Z:F1} default={fallback} learned={learned} tries={tries:F1}");
        if (Changes.Contains(line))
        {
            return;
        }

        Changes.Add(line);
        Log(line);
    }

    private static int ReadVersion(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("Version", out var version) ? version.GetInt32() : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static bool TryRead(string path, out FileModel model, out string why)
    {
        model = new FileModel();
        why = "damaged";
        try
        {
            var parsed = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path));
            if (parsed == null || parsed.Version <= 0)
            {
                return false;
            }

            if (parsed.Version > FileVersion)
            {
                why = "newer";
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
            spot.LastDecayRace = 0;
            spot.LastSeenRace = 0;
        }

        Spots.AddRange(model.Spots);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Log($"learn delete failed {ex.GetType().Name}");
        }
    }

    public static Action<string>? LogSink;

    private static void Log(string line) => LogSink?.Invoke(line);
}
