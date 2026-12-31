using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Saucy.ChocoboRacing;

internal static unsafe partial class ChocoboRaceDriver
{
    private static readonly RacePace Pace = new();
    private static readonly Dictionary<ulong, LateralMotion> Moving = [];
    private static readonly Dictionary<ulong, StartTraffic> Pack = [];
    private static readonly List<RaceTarget> IdleTargets = [];
    private static readonly List<RaceRoute.Target> Scene = [];
    private static readonly Dictionary<ulong, float> Leads = [];
    private static readonly HashSet<ulong> Jumped = [];
    private static long planAt, lastTakeoff;
    private static RaceRoute.Plan? route;
    private static ulong priorFocus;
    private static CourseSpeed SpeedWindow;
    private static float planSpeed;
    private static bool seenBurst;

    private static void ResetPlanner()
    {
        Pace.Reset();
        Moving.Clear();
        Pack.Clear();
        Jumped.Clear();
        Leads.Clear();
        Scene.Clear();
        planAt = lastTakeoff = 0;
        route = null;
        priorFocus = 0;
        SpeedWindow = default;
        planSpeed = 0;
        seenBurst = false;
    }

    private static void UpdatePace(RaceChocoboDirector* director, RaceChocoboDirector.Racer racer, List<List<Vector3>> lanes)
    {
        var active = ChocoboRaceReader.HasStatus(racer, SuperSprint) || (racer.StatusFlags & (1u << 23)) != 0;
        var canUse = false;
        var manager = FFXIVClientStructs.FFXIV.Client.Game.RaceChocoboManager.Instance();
        long profile = 0;
        if (Cfg.LearnRaceChoices && manager != null &&
            manager->State == FFXIVClientStructs.FFXIV.Client.Game.RaceChocoboManager.RaceChocoboState.Loaded)
        {
            profile = ((long)Svc.ClientState.TerritoryType << 48) | ((long)(ushort)manager->NameFirst << 32) |
                ((long)(ushort)manager->NameLast << 16) | ((long)(manager->Stamina / 10) << 8) | (byte)(manager->Endurance / 10);
        }
        var ids = director->Abilities;
        var used = director->AbilityUsed;
        for (var i = 0; i < ids.Length; i++)
        {
            if (ids[i] == SuperSprintAbility && (i >= used.Length || !used[i])) canUse = true;
        }
        // Preserve the hotbar fallback when the director has not populated its ability slots yet.
        if (!canUse && !seenBurst && ids.IndexOf((byte)SuperSprintAbility) < 0)
        {
            canUse = manager != null && (manager->AbilityHereditary == SuperSprintAbility || manager->AbilityLearned == SuperSprintAbility);
        }
        // Do not permanently disable a still-unused ability on a transient status flag.
        // The action dispatch and director's used slots are authoritative.
        canUse &= !seenBurst && Cfg.UseAbilities && !Cfg.ExcludedAbilities.Contains(SuperSprintAbility);
        var tireless = racer.HasStatus(3) || ChocoboRaceReader.HasStatus(racer, Tireless) ||
            ChocoboRaceReader.GetHudState() == RaceHudState.Tireless;
        var shoes = racer.HasStatus(SprintBoost) || ChocoboRaceReader.GetHudState() == RaceHudState.Sprint;
        var progress = ChocoboRaceReader.GetProgressPercent();
        var along = float.NaN;
        if (progress is >= 78 and < 100 && lanes.Count > 0)
        {
            var middle = lanes[lanes.Count / 2];
            var length = middle.Count >= 2 ? ChocoboRaceTrack.GetLaneLength(middle) : 0;
            if (length > 0) along = 100 * ChocoboRaceTrack.GetDistanceAlong(middle, Player.Position) / length;
        }
        Pace.Update(progress, ChocoboRaceReader.GetStaminaPercent(racer), Environment.TickCount64,
            tireless || shoes || active, IsLathered(racer), active, (racer.StatusFlags & 0x7C0) != 0,
            canUse && !shoes, profile, tireless, raceSpeed, along, ChocoboRaceCofferTrial.CourseKey);
    }

    private static bool PlanRoute(List<List<Vector3>> lanes, float lateral, bool opening, out float aim)
    {
        var targets = AheadObjects(lanes, lanes.Count - 1);
        if (opening || targets.Count != 0)
        {
            var self = Player.Object?.EntityId;
            var now = Environment.TickCount64;
            foreach (var rival in Svc.Objects)
            {
                if (rival.BaseId != ChocoboRaceTrack.RacingChocoboDataId || rival.OwnerId == self ||
                    Vector3.DistanceSquared(Player.Position, rival.Position) >= 115 ||
                    !TryMeasure(lanes, rival.Position, out var gap, out var distance, out var position) ||
                    gap is <= 0.5f or >= 9) continue;
                var clearance = 0.86f;
                if (opening)
                {
                    var motion = Pack.GetValueOrDefault(rival.GameObjectId);
                    var separation = Math.Abs(position - lateral);
                    var blocked = motion.Blocks(now, gap, separation);
                    Pack[rival.GameObjectId] = motion;
                    // Allow a faster starter to pull away. Adjacent racers
                    // still discourage cutting across an occupied lane.
                    if (!blocked && separation < 1.2f) continue;
                    if (blocked) clearance = 1.15f;
                }
                targets.Add(new(Math.Max(gap, raceSpeed * 1.32f), distance, false, rival.GameObjectId,
                    true, true, false, position, clearance, 0f));
            }
        }
        var width = Math.Clamp(ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position), MinLaneWidth, MaxLaneWidth);
        var inside = !opening && Cfg.FreeLane && targets.Count > 0 ? GetInsideLane(lanes) : -1;
        aim = EvaluateRoute(targets, lateral, lanes.Count - 1, width, steer: true, inside);
        return route != null;
    }

    private static float EvaluateRoute(List<RaceTarget> ahead, float lateral, int last, float width, bool steer, int inside = -1)
    {
        var now = Environment.TickCount64;
        var held = HoldingRaceItem();
        var delay = Math.Clamp(GetReleaseDelay(), 0.10f, 0.45f);
        planSpeed = planSpeed <= 0 ? raceSpeed : planSpeed + 0.14f * (raceSpeed - planSpeed);
        var speed = Math.Clamp(planSpeed, 5f, 32f);
        Scene.Clear();
        Leads.Clear();
        var urgent = false;
        foreach (var o in ahead)
        {
            if (o.Gap > speed * 7.5f + 1f || o.Gap < -3f) continue;
            var kind = !o.Bad ? o.IsCoffer ? RaceRoute.Kind.Coffer : RaceRoute.Kind.Boost :
                o.IsPanel ? RaceRoute.Kind.Panel : o.Radius == 0 ? RaceRoute.Kind.Rival :
                o.Moves ? RaceRoute.Kind.Monster : RaceRoute.Kind.Ground;
            var radius = o.Bad ? o.Radius : o.IsCoffer ? 4.2f : 2f;
            var jump = o.Bad ? o.Jumpable : o.InAir;
            var target = new RaceRoute.Target(o.Id, kind, o.Gap, o.Lateral, o.PredictedLateral, o.Clearance, radius, jump,
                o.IsCoffer && SkipLearnedCoffer(o), o.IsPanel && Jumped.Contains(o.Id));
            if (target.Passed) continue;
            Scene.Add(target);
            if (o.Bad && o.Gap - radius < speed * 1.1f) urgent = true;
            if (!jump || Jumped.Contains(o.Id)) continue;
            var lead = !o.Bad ? CofferFireGap(o.Id) : o.IsPanel
                ? ChocoboRaceCofferTrial.LivePanelJumpLead(Cfg.LearnRaceChoices, o.Id, Math.Max(4, JumpSpeed() * 0.55f))
                : JumpLead(JumpOverDistance);
            Leads[o.Id] = o.IsPanel ? RaceRoute.PanelJumpLead(JumpSpeed(), radius, lead) : lead;
        }

        Scene.Sort(static (a, b) => a.Edge.CompareTo(b.Edge));
        if (!steer || Scene.Count == 0)
        {
            // A hypothetical lane choice while steering is locked must not
            // bias the first real turn, or count as a pickup attempt.
            if (!steer && Scene.Count > 0) CheckJump(lateral);
            route = null;
            commitment = null;
            priorFocus = 0;
            return lateral;
        }

        if (route == null || now >= planAt || urgent && now + 45 >= planAt)
        {
            var preferred = Cfg.FreeLane ? lateral : Math.Clamp(lateral, Math.Clamp(Cfg.PreferredLaneMin - 1, 0, last),
                Math.Clamp(Math.Max(Cfg.PreferredLaneMin, Cfg.PreferredLaneMax) - 1, 0, last));
            var lockout = Math.Clamp(0.72f - (now - lastTakeoff) * 0.001f, 0, 0.72f);
            var previous = route?.Aim;
            route = RaceRoute.Choose(Scene, lateral, lateralSpeed, speed, width, delay, last,
                previous, preferred, held, lockout, inside);
            ChocoboRaceDiag.Approach(now, Scene, route.Value, lateral, lateralSpeed, speed, width, delay, previous, inside, held);
            planAt = now + 80;
        }

        var decision = route.Value;
        var aim = decision.Aim;
        var index = -1;
        for (var i = 0; i < Scene.Count; ++i)
            if (Scene[i].Id == decision.Focus) { index = i; break; }
        commitment = null;
        if (index >= 0)
        {
            var target = Scene[index];
            commitment = (target.Id, target.Bad, (int)MathF.Round(aim));
            if (!target.Bad)
            {
                aligningPickup = true;
                ChocoboRaceCofferTrial.NoteChosen(target.Id);
                ChocoboRaceDiag.CofferDecision(target.Id, target.Jump);
            }
            if (priorFocus != target.Id)
            {
                ChocoboRaceDiag.Act(target.Bad ? "dodge" : "coffer", target.Id, target.Gap, target.Lane,
                    (int)MathF.Round(aim), target.Bad ? "route" : "chosen", target.Width);
            }
            priorFocus = target.Id;
        }
        steerReason = decision.Pickup ? "Route: pickup" : decision.Risk > 0 ? "Route: clearance" : "Route: safe line";
        CheckJump(aim);
        return aim;

        void CheckJump(float targetLane)
        {
            if (now - lastTakeoff < 520) return;
            var id = RaceRoute.JumpTarget(Scene, lateral, lateralSpeed, targetLane, speed, width, delay, held, Leads, Jumped);
            if (id != 0) ExecuteTakeoff(id, now);
        }
    }

    private static void ExecuteTakeoff(ulong id, long now)
    {
        var o = Scene.Find(t => t.Id == id);
        var lead = Leads[id];
        var fired = o.Bad ? JumpNowLead(o.Edge, lead) : JumpNowCoffer(o.Gap, lead);
        if (fired)
        {
            lastTakeoff = now;
            Jumped.Add(id);
            if (o.Type == RaceRoute.Kind.Panel)
            {
                ChocoboRaceCofferTrial.NotePanelJump(id, o.Edge);
                foreach (var other in Scene)
                    if (other.Type == RaceRoute.Kind.Panel && RaceRoute.SamePanelRow(o.Gap, other.Gap, raceSpeed))
                        Jumped.Add(other.Id);
            }
            if (!o.Bad)
            {
                ChocoboRaceCofferTrial.NoteChosen(id);
                ChocoboRaceDiag.NoteCofferJump(id);
                ChocoboRaceCofferTrial.NoteCofferJump(id, o.Gap,
                    ChocoboRaceCofferTrial.LiveCofferTakeoffBucket(Cfg.LearnRaceChoices, id));
            }
        }
        ChocoboRaceDiag.Jump(id, o.Gap, o.Edge, lead, fired, !fired ? "throttle" : o.Bad ? "route-threat" : "coffer");
    }
}
