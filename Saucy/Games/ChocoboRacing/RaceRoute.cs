using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

// Short receding-horizon search. Score where the bird can actually be at each leading edge,
// then allow one more turn after the first obstacle. Never reserve a lane for a whole race sector.
internal static class RaceRoute
{
    internal enum Kind { Coffer, Boost, Panel, Monster, Ground, Rival }
    internal readonly record struct Target(ulong Id, Kind Type, float Gap, float Lane, float Predicted,
        float Width, float Radius, bool Jump, bool Discouraged = false, bool TakeoffSent = false)
    {
        public bool Bad => Type is Kind.Panel or Kind.Monster or Kind.Ground or Kind.Rival;
        public float Edge => Gap - Radius;
        // A monster's body still overlaps the bird after passing its front edge.
        public bool Passed => Type == Kind.Monster ? Gap < -Math.Min(3f, Radius + 0.75f) :
            Gap < -0.6f || Bad && Edge < -1.2f;
    }
    internal readonly record struct Plan(float Aim, ulong Focus, bool Pickup, float Risk, float Score);

    // The trigger radius is already included in the distance to the centre.
    // Cap the combined lead so a slow bird won't land before crossing the panel.
    public static float PanelJumpLead(float speed, float radius, float learnedLead) =>
        Math.Max(0.55f, Math.Min(learnedLead, 0.80f * speed - radius));

    public static bool SamePanelRow(float gap, float otherGap, float speed) =>
        Math.Abs(gap - otherGap) <= Math.Clamp(speed * 0.15f, 0.75f, 2.2f);

    // Steering does not change lanes instantly. Include motion left from the previous input.
    public static float Project(float from, float velocity, float goal, float seconds, float delay, float width)
    {
        var coast = Math.Clamp(velocity, -3.5f, 3.5f) * Math.Min(0.46f, seconds);
        var delta = goal - from - coast;
        var time = Math.Max(0, seconds - delay);
        var acceleration = Math.Clamp(3.4f / width, 1.6f, 4.6f);
        var vmax = Math.Clamp(3.7f / width, 2.1f, 4.0f);
        var ramp = Math.Min(time, vmax / acceleration);
        var reach = acceleration * ramp * (time - 0.5f * ramp);
        return from + coast + Math.Clamp(delta, -reach, reach);
    }

    public static Plan Choose(List<Target> objects, float lane, float velocity, float speed, float width, float delay,
        int last, float? previous, float preferred, bool holding, float cooldown = 0, int inside = -1)
    {
        speed = Math.Clamp(speed, 5, 32);
        lane = Math.Clamp(lane, 0, last);
        if (!float.IsFinite(velocity)) velocity = 0;
        if (objects.Count == 0) return new(lane, 0, false, 0, 0);
        Span<float> choices = stackalloc float[32];
        var count = 0;
        choices[count++] = lane;
        if (previous.HasValue) choices[count++] = Math.Clamp(previous.Value, 0, last);
        for (var j = 0; j <= last && count < choices.Length; j++) choices[count++] = j;
        var pivot = float.MaxValue;
        var cofferSoon = false;
        var traffic = false;
        foreach (var o in objects)
        {
            if (o.Passed) continue;
            if (o.Type == Kind.Rival) { traffic = true; continue; }
            if (o.Type == Kind.Coffer && holding && o.Gap < 23) continue;
            if (o.Type == Kind.Coffer && o.Edge <= speed * 4.8f) cofferSoon = true;
            pivot = Math.Min(pivot, Math.Max(0, o.Edge) / speed);
            if (!o.Bad && count < choices.Length) choices[count++] = Math.Clamp(o.Lane, 0, last);
            // A box can be reached from either side. Integer lane centres may
            // leave no candidate between the pickup and a nearby monster.
            if (o.Type == Kind.Coffer && o.Edge <= speed * 4.8f && count < choices.Length)
            {
                foreach (var obstacle in objects)
                {
                    if (obstacle.Type != Kind.Monster || obstacle.Passed || Math.Abs(o.Gap - obstacle.Gap) > speed ||
                        Math.Abs(obstacle.Predicted - obstacle.Lane) > 0.05f) continue;
                    var offset = o.Lane - obstacle.Lane;
                    var margin = Math.Abs(offset) - obstacle.Width;
                    if (margin is < -0.25f or > 0.55f) continue;
                    var edge = o.Lane + MathF.CopySign(0.68f, offset);
                    if (edge >= 0 && edge <= last) choices[count++] = edge;
                    break;
                }
            }
        }
        // A racer with similar longitudinal speed is not a fixed obstacle.
        // Do not let it split the approach to a box into two artificial turns.
        if (traffic && pivot > 3.1f) pivot = 1.32f;
        if (pivot == float.MaxValue) return new(lane, 0, false, 0, 0);
        var horizon = Math.Clamp(pivot + 2.1f, 3.6f, 5.2f);
        var bending = !cofferSoon && pivot > 1.1f && inside >= 0 && inside <= last && Math.Abs(inside - lane) <= 3f;

        var best = new Plan(lane, 0, false, 0, float.PositiveInfinity);
        var changeAt = Math.Max(0.22f, pivot + 0.13f);
        var second = false;
        foreach (var t in objects)
            if (!t.Passed && t.Edge / speed > changeAt + 0.33f && t.Edge / speed <= horizon) { second = true; break; }

        for (var i = 0; i < count; i++)
        {
            var aim = choices[i];
            var atTurn = Math.Clamp(Project(lane, velocity, aim, changeAt, delay, width), 0, last);
            var cost = 0.24f * Math.Abs(aim - lane) + 0.08f * Math.Abs(aim - preferred);
            // Prefer the inside of a real bend when clear. Limit the reward so it
            // cannot buy a collision, or a long crossing for a tiny shortcut.
            if (bending)
                cost -= 0.63f * Math.Clamp(Math.Abs(lane - inside) - Math.Abs(aim - inside), -2.5f, 2.5f);
            if (previous is { } old)
            {
                cost += Math.Min(1.7f, Math.Abs(aim - old) * (bending ? 0.25f : 0.44f));
                if ((old - lane) * (aim - lane) < -0.7f) cost += 0.55f;
            }
            for (var j = 0; j < (second ? count : 1); j++)
            {
                var next = second ? choices[j] : aim;
                var score = cost + (second ? 0.17f * Math.Abs(next - atTurn) : 0);
                var risk = 0f;
                var trafficCost = 0f;
                var jumpReady = cooldown;
                var panelJump = float.NegativeInfinity;
                var focus = 0UL;
                var pickup = false;
                var focusTime = float.MaxValue;
                foreach (var t in objects)
                {
                    if (t.Passed) continue;
                    var seconds = Math.Max(t.Edge, 0) / speed;
                    // Two turns cannot solve several distant, independent clusters.
                    // Replan them on approach instead of dropping the near pickup.
                    if (seconds > horizon) continue;
                    var where = seconds <= changeAt
                        ? Project(lane, velocity, aim, seconds, delay, width)
                        : Project(atTurn, 0, next, seconds - changeAt, delay, width);
                    where = Math.Clamp(where, 0, last);
                    var weight = 1f / (1 + seconds * 0.28f);
                    if (t.Type == Kind.Rival)
                    {
                        trafficCost = Math.Max(trafficCost, 2.7f * Math.Max(0, t.Width - Math.Abs(t.Lane - where)));
                        continue;
                    }
                    if (t.Bad)
                    {
                        if (t.Type == Kind.Monster && seconds > 3f)
                            weight *= Math.Clamp((4.6f - seconds) / 1.6f, 0.06f, 1f);
                        var distance = Math.Abs(t.Predicted - where);
                        if (t.Type == Kind.Monster)
                        {
                            // Do not cross the swept body, especially while the animal is turning around.
                            var low = Math.Min(t.Lane, t.Predicted);
                            var high = Math.Max(t.Lane, t.Predicted);
                            var exitTime = Math.Max(0, t.Gap + t.Radius + 0.75f) / speed;
                            var exitLane = Math.Clamp(exitTime <= changeAt
                                ? Project(lane, velocity, aim, exitTime, delay, width)
                                : Project(atTurn, 0, next, exitTime - changeAt, delay, width), 0, last);
                            var separation = Math.Max(low - Math.Max(where, exitLane), Math.Min(where, exitLane) - high);
                            distance = Math.Min(distance, Math.Min(Math.Abs(t.Predicted - exitLane),
                                Math.Max(0, separation) + 0.30f));
                            // If already alongside, a late turn must not cross back through its body.
                            if (t.Edge <= speed * .35f && (lane - t.Lane) * (aim - t.Lane) < 0 &&
                                Math.Abs(lane - t.Lane) < t.Width + 1.25f) score += 9;
                        }
                        var margin = distance - t.Width;
                        var uncertainty = t.Type == Kind.Monster ? 0.42f : 0.18f;
                        var damage = 0f;
                        if (margin < uncertainty)
                        {
                            // Score a shared takeoff once. Even after sending it, prefer
                            // grazing the edge over crossing the centre of a panel.
                            var sameRow = t.Type == Kind.Panel && SamePanelRow(panelJump, t.Gap, speed);
                            var sent = t.Type == Kind.Panel && t.TakeoffSent;
                            var canJump = t.Jump && seconds >= jumpReady && t.Edge >= -0.4f;
                            var depth = uncertainty - margin;
                            if (sameRow || sent) damage = 1.7f * depth;
                            else if (canJump)
                            {
                                damage = 8 + 1.7f * depth;
                                jumpReady = seconds + 0.83f;
                                if (t.Type == Kind.Panel) panelJump = t.Gap;
                            }
                            else damage = 92 + 16 * depth;
                        }
                        else if (margin < uncertainty + 0.55f)
                            damage = 2.2f * (uncertainty + 0.55f - margin);
                        risk += weight * damage;
                        score += weight * damage;
                        if (seconds < focusTime && (damage > 0 || Math.Abs(t.Predicted - lane) <= t.Width + 1))
                        {
                            focus = t.Id;
                            focusTime = seconds;
                            pickup = false;
                        }
                    }
                    else
                    {
                        if (t.Type == Kind.Coffer && holding && t.Gap < 23) continue;
                        var dist = Math.Abs(t.Lane - where);
                        var tolerance = t.Type == Kind.Coffer ? 0.97f : Math.Max(0.6f, t.Width);
                        if (dist >= tolerance || t.Jump && seconds < jumpReady) continue;
                        var value = t.Type == Kind.Coffer ? 10.5f : 5f;
                        if (t.Type == Kind.Coffer && seconds < 3f && Math.Abs(lane - t.Lane) < .8f)
                        {
                            // Do not begin turning away while still inside the pickup approach.
                            value += 1.5f;
                            if (seconds <= changeAt && Math.Abs(aim - t.Lane) > 1.2f) score += 1.2f;
                        }
                        score -= value * weight * (1 - 0.75f * dist / tolerance) * (t.Discouraged ? 0.32f : 1);
                        if (t.Jump) jumpReady = seconds + 0.82f;
                        if (seconds < focusTime && seconds <= changeAt)
                        {
                            focus = t.Id;
                            focusTime = seconds;
                            pickup = true;
                        }
                    }
                }

                score += trafficCost;
                if (score < best.Score) best = new(aim, focus, pickup, risk, score);
            }
        }
        return best;
    }

    // Re-evaluate jumps every frame even between steering decisions. A passed panel, a
    // harmless object or an unjumpable mob must not hide a due jump behind it.
    public static ulong JumpTarget(List<Target> objects, float lane, float velocity, float aim, float speed,
        float width, float delay, bool holding, Dictionary<ulong, float> leads, HashSet<ulong> cleared)
    {
        var best = 0UL;
        var bestTime = float.MaxValue;
        var hazardDue = float.MaxValue;
        foreach (var t in objects)
        {
            if (!t.Jump || cleared.Contains(t.Id) || !leads.TryGetValue(t.Id, out var lead)) continue;
            var gap = t.Bad ? t.Edge : t.Gap;
            if (gap < -0.75f || gap > lead + speed * 0.85f) continue;
            var at = Math.Max(0, t.Edge) / Math.Max(speed, 5);
            var where = Project(lane, velocity, aim, at, delay, width);
            var span = Math.Max(0, Math.Max(Math.Min(t.Predicted, t.Lane) - where, where - Math.Max(t.Predicted, t.Lane)));
            if (t.Bad)
            {
                if (Math.Min(span, Math.Abs(t.Lane - where)) > t.Width + 0.43f) continue;
                hazardDue = Math.Min(hazardDue, (gap - lead) / Math.Max(speed, 5));
                if (gap <= lead && at < bestTime)
                {
                    bestTime = at;
                    best = t.Id;
                }
            }
            else if (!holding && gap <= lead && span <= 1.18f && at + 10 < bestTime)
            {
                bestTime = at + 10;
                best = t.Id;
            }
        }
        return bestTime >= 10 && hazardDue < 0.66f ? 0 : best;
    }
}
