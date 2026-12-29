using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

// Session-only comparison for coffers that sit more than 1.2 yalms above the track.
// The first race of a plugin session does not jump them. Later races alternate.
// A spot keeps the better choice once both choices have two aligned tries and one pickup rate is higher.
internal static class ChocoboRaceCofferTrial
{
    private readonly record struct SpotKey(uint Territory, uint DataId, int Lateral);

    private sealed class Spot
    {
        public int JumpTries;
        public int JumpPicks;
        public int NoJumpTries;
        public int NoJumpPicks;
        public bool? LearnedJump;
    }

    private sealed class Live
    {
        public uint DataId;
        public float Lateral;
        public string Mode = "";
        public float Gap;
        public bool Chosen;
        public bool Done;
        public int Unseen;
    }

    private static readonly Dictionary<SpotKey, Spot> Spots = [];
    private static readonly Dictionary<ulong, Live> LiveCoffers = [];
    private static readonly HashSet<ulong> SeenThisFrame = [];
    private static bool nextRaceJumps;
    private static bool raceJumps;
    private static byte lastHeld;

    public static void BeginRace()
    {
        raceJumps = nextRaceJumps;
        nextRaceJumps = !nextRaceJumps;
        LiveCoffers.Clear();
        SeenThisFrame.Clear();
        lastHeld = 0;
    }

    public static void BeginFrame() => SeenThisFrame.Clear();

    public static void Note(ulong oid, uint dataId, float lateral, float gap, string mode)
    {
        if (mode is not ("jump" or "nojump" or "learned"))
        {
            return;
        }

        if (!LiveCoffers.TryGetValue(oid, out var live))
        {
            live = new Live();
            LiveCoffers[oid] = live;
        }

        live.DataId = dataId;
        live.Lateral = lateral;
        live.Gap = gap;
        live.Mode = mode;
        live.Unseen = 0;
        SeenThisFrame.Add(oid);
    }

    public static void NoteChosen(ulong oid)
    {
        if (LiveCoffers.TryGetValue(oid, out var live))
        {
            live.Chosen = true;
        }
    }

    // Count a try only after the chocobo has finished the approach, and only when it ended within 1 lane.
    // A hazard jump does not enter this path.
    public static void FinishFrame(uint territory, byte held, float ourLateral)
    {
        if (held != 0 && lastHeld == 0)
        {
            Live? best = null;
            ulong bestId = 0;
            var bestGap = float.MaxValue;
            foreach (var (oid, live) in LiveCoffers)
            {
                if (live.Done || !live.Chosen)
                {
                    continue;
                }

                var gap = MathF.Abs(live.Gap);
                if (gap < bestGap)
                {
                    best = live;
                    bestId = oid;
                    bestGap = gap;
                }
            }

            if (best != null)
            {
                best.Done = true;
                Record(territory, best.DataId, best.Lateral, best.Mode, picked: true, ourLateral);
            }
        }

        foreach (var (oid, live) in LiveCoffers)
        {
            if (live.Done)
            {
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

            live.Done = true;
            Record(territory, live.DataId, live.Lateral, live.Mode, picked: false, ourLateral);
        }

        lastHeld = held;
    }

    public static (bool Jump, string Mode) Decide(uint territory, uint dataId, float lateral, float aboveTrack, bool trackKnown)
    {
        if (!trackKnown || aboveTrack <= 1.2f)
        {
            return (false, "");
        }

        var key = Key(territory, dataId, lateral);
        if (Spots.TryGetValue(key, out var spot) && spot.LearnedJump is { } learned)
        {
            return (learned, "learned");
        }

        return (raceJumps, raceJumps ? "jump" : "nojump");
    }

    public static void Record(uint territory, uint dataId, float lateral, string mode, bool picked, float ourLateral)
    {
        if (mode is not ("jump" or "nojump") || MathF.Abs(ourLateral - lateral) > 1f)
        {
            return;
        }

        var key = Key(territory, dataId, lateral);
        if (!Spots.TryGetValue(key, out var spot))
        {
            spot = new Spot();
            Spots[key] = spot;
        }

        if (spot.LearnedJump != null)
        {
            return;
        }

        if (mode == "jump")
        {
            spot.JumpTries++;
            if (picked)
            {
                spot.JumpPicks++;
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

        if (spot.JumpTries < 2 || spot.NoJumpTries < 2)
        {
            return;
        }

        var jumpRate = spot.JumpPicks / (float)spot.JumpTries;
        var noJumpRate = spot.NoJumpPicks / (float)spot.NoJumpTries;
        if (jumpRate != noJumpRate)
        {
            spot.LearnedJump = jumpRate > noJumpRate;
        }
    }

    private static SpotKey Key(uint territory, uint dataId, float lateral) =>
        new(territory, dataId, (int)MathF.Round(lateral * 100f));
}
