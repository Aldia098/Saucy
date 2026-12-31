using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saucy.ChocoboRacing;

// Normal races can share a physical layer across several rating divisions.
// Challenges and open races can also have distinct rows in the same division.
internal readonly record struct RaceDivision(uint RaceId, uint RankId, int Minimum, int Maximum)
{
    // Only named, bounded rows describe ordinary rating divisions. Other
    // rows can overlap those ranges and are selected by event ID alone.
    public static RaceDivision FromRating(int rating, IEnumerable<RaceDivision> normal)
    {
        if (rating <= 0) return default;
        foreach (var division in normal)
            if (division.Minimum > 0 && rating >= division.Minimum && rating <= division.Maximum)
                return division;
        return default;
    }

    public string Key(string? layer) => RaceId == 0 && RankId == 0 && string.IsNullOrEmpty(layer)
        ? "" : $"{RaceId}/{RankId}/{layer ?? "-"}";
}

// Learns coffer jumps, panel trigger size, and boost-panel pickups from clean race evidence.
// Defaults are the v2.3.0.11 rules. Learned values blend in as tries accumulate and stay inside safe limits.
// A red or purple panel never gets a smaller safe zone than the default, and a few clean passes cannot shrink it.
internal static class ChocoboRaceCofferTrial
{
    public const int FileVersion = 3;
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
    private static readonly float[] TakeoffBuckets = [0.10f, 0.30f, 0.45f, 0.60f];
    private const int DefaultTakeoffBucket = 2;

    public sealed class Spot
    {
        public uint Territory { get; set; }
        // Pre-v3 samples have no division. Retain them on disk without guessing a division.
        public string Course { get; set; } = "";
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
        public float[] TakeoffTries { get; set; } = [0f, 0f, 0f, 0f];
        public float[] TakeoffPicks { get; set; } = [0f, 0f, 0f, 0f];
        public int TakeoffBucket { get; set; } = DefaultTakeoffBucket;
        public int[] TakeoffCount { get; set; } = [0, 0, 0, 0];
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
        public bool JumpSuppressed;
        public int TakeoffBucket = DefaultTakeoffBucket;
        public bool TakeoffChosen;
    }

    private readonly record struct Nearby(float Lateral, float Gap);

    private static readonly List<Spot> Spots = [];
    private static readonly Dictionary<ulong, Live> LiveCoffers = [];
    private static readonly Dictionary<ulong, Live> LivePanels = [];
    private static readonly List<Nearby> Monsters = [];
    private static readonly List<Nearby> Racers = [];
    private static readonly HashSet<ulong> SeenThisFrame = [];
    private static readonly HashSet<string> Changes = [];
    private static string folder = "";
    private static bool loaded;
    private static bool dirty;
    private static byte lastHeld;
    private static float lastStamina = -1f;
    private static uint lastFlags;
    private static uint raceTerritory;
    public static string CourseKey { get; private set; } = "";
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
        CourseKey = "";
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

    public static void SetCourse(RaceDivision division, string? layer)
    {
        var key = division.Key(layer);
        if (key == CourseKey) return;
        CourseKey = key;
        // The layer can become visible a few frames after the starting signal.
        foreach (var live in LiveCoffers.Values)
            if (!live.Jumped) live.TakeoffChosen = false;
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

    public static void NoteCofferJump(ulong oid, float gap, int bucket)
    {
        if (LiveCoffers.TryGetValue(oid, out var live))
        {
            live.Jumped = true;
            live.JumpGap = gap;
            live.TakeoffBucket = bucket;
            live.JumpSuppressed = false;
        }
    }

    public static void NoteCofferJumpSuppressed(ulong oid)
    {
        if (LiveCoffers.TryGetValue(oid, out var live) && !live.Jumped)
        {
            live.JumpSuppressed = true;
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

    // A course projection can lose a distant coffer temporarily. Only a
    // recent observation in pickup range can prove a pickup or a miss.
    public static bool NearPickup(float gap) => gap is >= -4 and <= 10;
    public static bool CanSettle(float gap, int unseen) => NearPickup(gap) && (gap <= -1.2f || unseen >= 2);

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
                if (live.Done || !live.Chosen || !NearPickup(live.Gap) || live.Unseen >= 2)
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

            if (!live.Chosen || !CanSettle(live.Gap, live.Unseen))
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

        // A high coffer is jumped by default. No-jump is used only after real pickups without a jump.
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot) || spot.NoJumpPicks < 2f || spot.NoJumpTries < 2f)
        {
            return (true, "jump");
        }

        var jumpRate = Rate(spot.JumpPicks, spot.JumpTries);
        var noJumpRate = Rate(spot.NoJumpPicks, spot.NoJumpTries);
        if (spot.JumpTries < 2f || noJumpRate < jumpRate + 0.2f)
        {
            return (true, "jump");
        }

        CountAppearance(spot);
        if (spot.Seen % 4 == 0)
        {
            NoteChange(spot, "nojump", "jump", spot.JumpTries + spot.NoJumpTries);
            return (true, "jump");
        }

        NoteChange(spot, "jump", "nojump", spot.NoJumpTries);
        return (false, "learned");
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

    public static float CofferTakeoffSeconds(bool learning, uint territory, uint dataId, float x, float z)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot))
        {
            return TakeoffBuckets[DefaultTakeoffBucket];
        }

        EnsureBuckets(spot);
        CountAppearance(spot);
        var bucket = ChooseTakeoffBucket(spot);
        var seconds = TakeoffBuckets[bucket];
        if (bucket != DefaultTakeoffBucket)
        {
            NoteChange(spot, TakeoffBuckets[DefaultTakeoffBucket].ToString("F2", CultureInfo.InvariantCulture), seconds.ToString("F2", CultureInfo.InvariantCulture), spot.TakeoffTries[bucket]);
        }

        return seconds;
    }

    public static int CofferTakeoffBucket(bool learning, uint territory, uint dataId, float x, float z)
    {
        if (!learning || !TrySpot(territory, dataId, x, z, out var spot))
        {
            return DefaultTakeoffBucket;
        }

        EnsureBuckets(spot);
        CountAppearance(spot);
        return ChooseTakeoffBucket(spot);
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

    public static float LiveCofferTakeoffSeconds(bool learning, ulong oid)
    {
        var bucket = LiveCofferTakeoffBucket(learning, oid);
        return TakeoffBuckets[bucket];
    }

    public static int LiveCofferTakeoffBucket(bool learning, ulong oid)
    {
        if (!LiveCoffers.TryGetValue(oid, out var live))
        {
            return DefaultTakeoffBucket;
        }

        if (!live.TakeoffChosen)
        {
            live.TakeoffBucket = CofferTakeoffBucket(learning, raceTerritory, live.DataId, live.X, live.Z);
            live.TakeoffChosen = true;
        }

        return Math.Clamp(live.TakeoffBucket, 0, 3);
    }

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

        EnsureBuckets(spot);
        return string.Create(CultureInfo.InvariantCulture,
            $"kind={spot.Kind} tries={spot.Tries} jump={spot.JumpPicks:F1}/{spot.JumpTries:F1} nojump={spot.NoJumpPicks:F1}/{spot.NoJumpTries:F1} hitWidth={spot.HitWidth:F2} hitGap={spot.HitGap:F2} hits={spot.HitCount:F1} leadAdd={spot.JumpLeadAdd:F2} step={spot.StepHits:F1}/{spot.StepTries:F1} hitOff={spot.StepHitOffset:F2} missOff={spot.StepMissOffset:F2} takeoff={spot.TakeoffPicks[0]:F1}/{spot.TakeoffTries[0]:F1},{spot.TakeoffPicks[1]:F1}/{spot.TakeoffTries[1]:F1},{spot.TakeoffPicks[2]:F1}/{spot.TakeoffTries[2]:F1},{spot.TakeoffPicks[3]:F1}/{spot.TakeoffTries[3]:F1}");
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
        if (live.JumpSuppressed && !live.Jumped)
        {
            return;
        }

        var mode = live.Mode == "learned" ? (live.Jumped ? "jump" : "nojump") : live.Mode;
        if (live.Mode == "jump" && !live.Jumped)
        {
            mode = "jump";
        }

        var offset = MathF.Abs(ourLateral - live.Lateral);
        RecordCoffer(territory, live.DataId, live.X, live.Z, mode, picked, offset, live.JumpGap, live.Speed);
        // A miss from bad alignment is not evidence about the takeoff timing.
        if (live.Jumped && offset <= 1f)
        {
            RecordTakeoff(territory, live.DataId, live.X, live.Z, live.TakeoffBucket, picked);
        }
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

        var monsterScore = BestScore(Monsters, ourLateral, 2.2f, 8f);
        var racerScore = BestScore(Racers, ourLateral, 2.5f, 8f);
        // A monster or racer only takes the blame when it is closer than the panel. A red panel at gap 2.7
        // with a 15 stamina drop is the panel, even if a monster is somewhere inside 8 yalms.
        var rivalCloser = best != null && (monsterScore + 0.4f < bestScore || racerScore + 0.4f < bestScore);
        if (best == null || rivalCloser)
        {
            if (best != null && rivalCloser)
            {
                Log("learn hit left unassigned, monster or another racer is closer than the panel");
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

    private static float BestScore(List<Nearby> items, float ourLateral, float lateralRange, float gapRange)
    {
        var best = float.MaxValue;
        foreach (var item in items)
        {
            var lateral = MathF.Abs(ourLateral - item.Lateral);
            var gap = MathF.Abs(item.Gap);
            if (gap <= gapRange && lateral <= lateralRange)
            {
                best = Math.Min(best, gap + lateral);
            }
        }

        return best;
    }

    private static void EnsureBuckets(Spot spot)
    {
        if (spot.TakeoffTries is not { Length: 4 })
        {
            spot.TakeoffTries = [0f, 0f, 0f, 0f];
        }

        if (spot.TakeoffPicks is not { Length: 4 })
        {
            spot.TakeoffPicks = [0f, 0f, 0f, 0f];
        }

        if (spot.TakeoffBucket is < 0 or > 3)
        {
            spot.TakeoffBucket = DefaultTakeoffBucket;
        }

        if (spot.TakeoffCount is not { Length: 4 })
        {
            spot.TakeoffCount = [0, 0, 0, 0];
        }
    }

    private static int ChooseTakeoffBucket(Spot spot)
    {
        var any = false;
        var sampled = false;
        for (var i = 0; i < 4; i++)
        {
            if (spot.TakeoffCount[i] >= 2)
            {
                sampled = true;
            }
        }

        var best = DefaultTakeoffBucket;
        var bestRate = -1f;
        var bestCount = 0;
        for (var i = 0; i < 4; i++)
        {
            if (spot.TakeoffCount[i] <= 0 || spot.TakeoffTries[i] <= 0f)
            {
                continue;
            }

            // One lucky try must not outrank a bucket that already has two results.
            if (sampled && spot.TakeoffCount[i] < 2)
            {
                continue;
            }

            any = true;
            var rate = Rate(spot.TakeoffPicks[i], spot.TakeoffTries[i]);
            if (rate > bestRate + 0.05f || (MathF.Abs(rate - bestRate) <= 0.05f && spot.TakeoffCount[i] > bestCount))
            {
                best = i;
                bestRate = rate;
                bestCount = spot.TakeoffCount[i];
            }
        }

        if (!any)
        {
            spot.TakeoffBucket = DefaultTakeoffBucket;
            return DefaultTakeoffBucket;
        }

        // Raw counts decide when evidence is thin. Decayed tries fall back under 2 after a few other races.
        var current = spot.TakeoffBucket;
        if (current is >= 0 and <= 3 && spot.TakeoffCount[current] >= 3 && spot.TakeoffTries[current] > 0f)
        {
            var currentRate = Rate(spot.TakeoffPicks[current], spot.TakeoffTries[current]);
            // One miss after several picks leaves a good bucket in place.
            if (currentRate >= 0.7f && !(currentRate < 0.85f && spot.Seen % 5 == 0) && !(currentRate >= 0.85f && spot.TakeoffCount[current] < 4 && spot.Seen % 5 == 0))
            {
                return current;
            }
        }

        var thin = bestCount < 2;
        var poor = bestCount >= 2 && bestRate < 0.5f;
        if (thin || poor)
        {
            spot.TakeoffBucket = ExploreBucket(spot, best);
            return spot.TakeoffBucket;
        }

        // A clearly good bucket stays put. A single miss after several picks does not move it.
        // Below about 0.85, try another bucket only on every fifth appearance.
        var settled = bestRate >= 0.85f && bestCount >= 4;
        if (!settled && spot.Seen % 5 == 0)
        {
            spot.TakeoffBucket = ExploreBucket(spot, best);
            return spot.TakeoffBucket;
        }

        spot.TakeoffBucket = best;
        return best;
    }

    private static int ExploreBucket(Spot spot, int best)
    {
        var left = best > 0 ? best - 1 : -1;
        var right = best < 3 ? best + 1 : -1;
        var neighbour = -1;
        if (left >= 0 && right >= 0)
        {
            neighbour = spot.TakeoffCount[left] <= spot.TakeoffCount[right] ? left : right;
        }
        else
        {
            neighbour = left >= 0 ? left : right;
        }

        if (neighbour >= 0 && spot.TakeoffCount[neighbour] < 2)
        {
            return neighbour;
        }

        var least = neighbour >= 0 ? neighbour : best;
        for (var i = 0; i < 4; i++)
        {
            if (i == best)
            {
                continue;
            }

            if (spot.TakeoffCount[i] < spot.TakeoffCount[least])
            {
                least = i;
            }
        }

        return least;
    }

    private static void RecordTakeoff(uint territory, uint dataId, float x, float z, int bucket, bool picked)
    {
        var spot = Touch(territory, dataId, x, z, "coffer");
        EnsureBuckets(spot);
        bucket = Math.Clamp(bucket, 0, 3);
        spot.TakeoffTries[bucket]++;
        spot.TakeoffCount[bucket]++;
        if (picked)
        {
            spot.TakeoffPicks[bucket]++;
        }

        spot.TakeoffBucket = bucket;
        dirty = true;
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
            spot = new Spot { Territory = territory, Course = CourseKey, DataId = dataId, X = x, Z = z, Kind = kind };
            if (CourseKey.Length != 0) Spots.Add(spot);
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
        if (CourseKey.Length == 0) return false;
        var best = SpotMatch;
        foreach (var candidate in Spots)
        {
            if (candidate.Territory != territory || candidate.DataId != dataId || candidate.Course != CourseKey)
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
        EnsureBuckets(spot);
        for (var i = 0; i < 4; i++)
        {
            spot.TakeoffTries[i] *= Decay;
            spot.TakeoffPicks[i] *= Decay;
        }
    }

    private static void NoteChange(Spot spot, string fallback, string learned, float tries)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"learn spot={spot.Territory}:{spot.DataId}:{spot.X:F0}:{spot.Z:F0} default={fallback} learned={learned} tries={tries:F0}");
        var key = $"{spot.Territory}:{spot.DataId}:{spot.X:F0}:{spot.Z:F0}";
        if (!Changes.Add(key))
        {
            return;
        }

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
            EnsureBuckets(spot);
            if (model.Version < 2)
            {
                // Version 1 jump tries used the late takeoff. Keep no-jump, panel, and boost evidence.
                spot.JumpTries = 0f;
                spot.JumpPicks = 0f;
                spot.JumpGapSum = 0f;
                spot.JumpGapWeight = 0f;
                spot.JumpSecondsSum = 0f;
                spot.TakeoffBucket = DefaultTakeoffBucket;
            }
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
