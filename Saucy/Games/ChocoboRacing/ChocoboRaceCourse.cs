using ECommons;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Saucy.ChocoboRacing;

// Race courses are GS_CRACE_* layers in planlive.lgb. Their thin event-range walls are used as section gates.
internal static unsafe class ChocoboRaceCourse
{
    private const float SectionMargin = 40f;
    private const float GateHalfWidth = 14f;
    private const float GateHalfHeight = 10f;
    private const float ProgressMargin = 20f;

    private sealed record Gate(Vector3 Center, Vector2 Normal, Vector2 Across);

    private sealed record Course(string Name, HashSet<uint> LayoutIds, List<Gate> Gates)
    {
        public float[][] Along { get; set; } = [];
    }

    private static readonly Dictionary<uint, List<Course>> Courses = [];
    private static (nint Director, uint RaceId, uint Territory) raceKey;
    private static Course? current;
    private static RaceDivision division;
    private static List<List<Vector3>>? currentLanes;
    private static Vector3? lastPosition;
    private static long nextIdentifyAt;

    public static int GatesPassed { get; private set; }

    public static void Reset()
    {
        raceKey = default;
        current = null;
        division = default;
        currentLanes = null;
        lastPosition = null;
        nextIdentifyAt = 0;
        GatesPassed = 0;
    }

    public static void Update(uint territory, RaceChocoboDirector* director, List<List<Vector3>> lanes, Vector3 position)
    {
        var key = ((nint)director, director->ChocoboRaceId, territory);
        if (key != raceKey)
        {
            Reset();
            raceKey = key;
            division = ReadDivision(director->ChocoboRaceId);
            SetCourse();
        }

        if (current == null && Environment.TickCount64 >= nextIdentifyAt)
        {
            nextIdentifyAt = Environment.TickCount64 + 500;
            if (Identify(territory, lanes))
            {
                SetCourse();
                SyncWithProgress(director->Progress, force: true);
            }
        }

        if (current != null)
        {
            TrackCrossing(position);
            SyncWithProgress(director->Progress, force: false);
        }

        lastPosition = position;
    }

    // The panel can open before the driver identifies the track, or with driving disabled.
    // Only reuse the cached division for this event. Between races show the normal rating group.
    internal static RaceDivision DisplayDivision(int rating)
    {
        var id = ChocoboRacingSession.IsInRace && ChocoboRaceReader.TryGetDirector(out var director)
            ? director->ChocoboRaceId : 0;
        return id != 0 && division.RaceId == id ? division : ReadDivision(id, rating);
    }

    private static RaceDivision ReadDivision(uint id, int? rating = null)
    {
        try
        {
            // The actual event takes precedence over the bird's rating, including
            // unrestricted races and challenges that have no normal rating range.
            var ranks = Svc.Data.GetExcelSheet<ChocoboRaceRank>();
            var rankId = id == 0 ? 0 : Svc.Data.GetExcelSheet<ChocoboRace>().GetRowOrDefault(id)?.ChocoboRaceRank.RowId ?? 0;
            if (rankId != 0 && ranks.GetRowOrDefault(rankId) is { } rank)
                return new(id, rankId, rank.RatingMin, rank.RatingMax);

            if (!rating.HasValue)
            {
                var manager = RaceChocoboManager.Instance();
                if (manager == null || manager->State != RaceChocoboManager.RaceChocoboState.Loaded) return default;
                rating = manager->GetRating();
            }
            return RaceDivision.FromRating(rating.Value, ranks.Where(row => row.Name.RowId != 0)
                .Select(row => new RaceDivision(0, row.RowId, row.RatingMin, row.RatingMax)));
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[ChocoboRacing] Could not resolve race division {id}: {ex.Message}");
        }
        return default;
    }

    private static void SetCourse()
    {
        ChocoboRaceCofferTrial.SetCourse(division, current?.Name);
        ChocoboRaceDiag.Course(division, current?.Name);
    }

    // Corrects the gate count from race progress when the course was found late or crossings were missed.
    private static void SyncWithProgress(float progress, bool force)
    {
        if (current == null || currentLanes == null || current.Along.Length == 0)
        {
            return;
        }

        var middle = current.Along.Length / 2;
        var estimate = progress * ChocoboRaceTrack.GetLaneLength(currentLanes[middle]) - ProgressMargin;
        var expected = current.Along[middle].Count(along => along < estimate);
        if (force ? expected != GatesPassed : Math.Abs(expected - GatesPassed) >= 2)
        {
            Svc.Log.Debug($"[ChocoboRacing] Gates passed set from {GatesPassed} to {expected} by race progress {progress:P0}");
            GatesPassed = expected;
        }
    }

    public static bool TryGetWindow(List<Vector3> lane, out float min, out float max)
    {
        min = float.MinValue;
        max = float.MaxValue;
        if (current == null || currentLanes == null)
        {
            return false;
        }

        var index = currentLanes.IndexOf(lane);
        if (index < 0 || index >= current.Along.Length)
        {
            return false;
        }

        var along = current.Along[index];
        if (GatesPassed >= 1)
        {
            min = along[GatesPassed - 1] - SectionMargin;
        }

        if (GatesPassed + 1 < along.Length)
        {
            max = along[GatesPassed + 1] + SectionMargin;
        }

        return true;
    }

    private static bool Identify(uint territory, List<List<Vector3>> lanes)
    {
        var courses = GetCourses(territory);
        if (courses.Count == 0)
        {
            return false;
        }

        foreach (var obj in Svc.Objects)
        {
            if (!obj.BaseId.EqualsAny(ChocoboRaceTrack.GroundTreasures) &&
                !obj.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures) &&
                !obj.BaseId.EqualsAny(ChocoboRaceTrack.BadTreasures))
            {
                continue;
            }

            var layoutId = ((GameObjectStruct*)obj.Address)->LayoutId;
            var course = courses.FirstOrDefault(c => c.LayoutIds.Contains(layoutId));
            if (course == null)
            {
                continue;
            }

            if (course.Along.Length == 0)
            {
                course.Along = [.. lanes.Select(lane => GateAlong(lane, course.Gates))];
            }

            current = course;
            currentLanes = lanes;
            Svc.Log.Debug($"[ChocoboRacing] Course {course.Name} with {course.Gates.Count} gates");
            return true;
        }

        return false;
    }

    private static void TrackCrossing(Vector3 position)
    {
        if (current == null || lastPosition is not { } last)
        {
            return;
        }

        for (var i = GatesPassed; i < Math.Min(GatesPassed + 2, current.Gates.Count); i++)
        {
            var gate = current.Gates[i];
            var before = Vector2.Dot(Flat(last - gate.Center), gate.Normal);
            var after = Vector2.Dot(Flat(position - gate.Center), gate.Normal);
            if (before * after > 0f || before.Equals(after) ||
                MathF.Abs(Vector2.Dot(Flat(position - gate.Center), gate.Across)) > GateHalfWidth ||
                MathF.Abs(position.Y - gate.Center.Y) > GateHalfHeight)
            {
                continue;
            }

            GatesPassed = i + 1;
            Svc.Log.Debug($"[ChocoboRacing] Passed gate {GatesPassed}/{current.Gates.Count}");
            return;
        }
    }

    private static float[] GateAlong(List<Vector3> lane, List<Gate> gates)
    {
        var result = new float[gates.Count];
        var previous = float.MinValue;
        for (var i = 0; i < gates.Count; i++)
        {
            result[i] = ChocoboRaceTrack.DistanceAlongLaneFrom(lane, gates[i].Center, previous);
            previous = result[i] - 5f;
        }

        return result;
    }

    // Lane files and course gates are read before the race starts, so the first racing frame does not hitch.
    public static void Preload(uint territory)
    {
        if (!ChocoboRaceTrack.IsRaceTerritory(territory))
        {
            return;
        }

        ChocoboRaceTrack.TryGetLanes(territory, out _);
        GetCourses(territory);
    }

    private static List<Course> GetCourses(uint territory)
    {
        if (Courses.TryGetValue(territory, out var cached) && cached.Count > 0)
        {
            return cached;
        }

        var courses = new List<Course>();
        try
        {
            var bg = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Bg.ExtractText();
            var level = bg?.IndexOf("/level/", StringComparison.Ordinal) ?? -1;
            if (bg == null || level < 0 || !ChocoboRaceTrack.TryGetLanes(territory, out var lanes))
            {
                return courses;
            }

            var lgb = Svc.Data.GetFile<LgbFile>($"bg/{bg[..level]}/level/planlive.lgb");
            if (lgb == null)
            {
                return courses;
            }

            var middle = lanes[lanes.Count / 2];
            foreach (var layer in lgb.Layers)
            {
                if (!layer.Name.StartsWith("GS_CRACE_") || layer.Name is "GS_CRACE_00" ||
                    layer.Name.Contains("TEST") || layer.Name.Contains("TUTORIAL"))
                {
                    continue;
                }

                var layoutIds = layer.InstanceObjects.Where(o => o.AssetType == LayerEntryType.EventObject).Select(o => o.InstanceId).ToHashSet();
                var gates = layer.InstanceObjects
                    .Where(o => o.AssetType == LayerEntryType.EventRange && IsWall(o.Transform.Scale))
                    .Select(o => ToGate(o.Transform))
                    .OrderBy(g => ChocoboRaceTrack.DistanceAlongLaneFrom(middle, g.Center, float.MinValue))
                    .ToList();
                if (layoutIds.Count > 0 && gates.Count > 0)
                {
                    var course = new Course(layer.Name, layoutIds, gates)
                    {
                        Along = [.. lanes.Select(lane => GateAlong(lane, gates))],
                    };
                    courses.Add(course);
                }
            }

            Svc.Log.Debug($"[ChocoboRacing] {courses.Count} courses loaded for territory {territory}");
            if (courses.Count > 0)
            {
                Courses[territory] = courses;
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[ChocoboRacing] Could not read the courses for territory {territory}");
        }

        return courses;
    }

    private static bool IsWall(Lumina.Data.Parsing.Common.Vector3 scale) =>
        MathF.Abs(scale.Y - 10f) < 0.01f && MathF.Min(scale.X, scale.Z) <= 1.01f && MathF.Max(scale.X, scale.Z) >= 11.9f;

    private static Gate ToGate(Lumina.Data.Parsing.Common.Transformation transform)
    {
        var yaw = transform.Rotation.Y;
        if (MathF.Abs(transform.Rotation.X) > 1.5f && MathF.Abs(transform.Rotation.Z) > 1.5f)
        {
            yaw = MathF.PI - yaw;
        }

        var normal = transform.Scale.X < transform.Scale.Z
            ? new Vector2(MathF.Cos(yaw), -MathF.Sin(yaw))
            : new Vector2(MathF.Sin(yaw), MathF.Cos(yaw));
        var t = transform.Translation;
        return new Gate(new Vector3(t.X, t.Y, t.Z), normal, new Vector2(-normal.Y, normal.X));
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Z);
}
