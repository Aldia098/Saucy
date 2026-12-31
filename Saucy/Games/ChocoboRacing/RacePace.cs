using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

// Percent of stamina per percent of course, independent of laps, frame rate and units of speed.
// Read only server changes. Neither a stationary frame nor an item pickup is a zero-cost sprint.
internal sealed class RacePace
{
    internal readonly record struct Plan(bool Push, bool Brake, bool Super, float ToFinish, float Cost, float NormalCost);
    // Local to the plugin session. Do not carry rates between unrelated tracks and birds.
    private readonly Dictionary<long, float> observedBurst = [];
    private long currentProfile;
    public float BurstRate => burst;
    private float lastProgress = -1, lastStamina, pace = 1, normal = 1, burst = 3.16f;
    private long lastTime;
    private bool lastFree, lastBurst, lastBad, pushing;
    public Plan Current { get; private set; }

    public void Reset()
    {
        currentProfile = 0;
        lastProgress = -1;
        lastTime = 0;
        pace = normal = 1;
        burst = 3.16f;
        lastFree = lastBurst = lastBad = pushing = false;
        Current = default;
    }

    public Plan Update(float progress, float stamina, long now, bool free, bool lathered, bool active, bool bad, bool available, long profile = 0)
    {
        if (!float.IsFinite(progress) || !float.IsFinite(stamina) || progress is < 0 or > 100 || stamina is < 0 or > 100)
            return Current = default;
        if (lastProgress - progress > 5 || now < lastTime)
            Reset();

        if (profile != currentProfile)
        {
            currentProfile = profile;
            burst = observedBurst.GetValueOrDefault(profile, 3.16f);
            lastProgress = -1;
        }
        var dp = progress - lastProgress;
        // Use a window long enough to absorb byte quantisation (the bar moves in ~0.39% steps).
        if (lastProgress < 0 || dp >= 1.9f || active != lastBurst || stamina > lastStamina + 2 || now - lastTime > 8500)
        {
            var elapsed = (now - lastTime) * 0.001f;
            var spent = lastStamina - stamina;
            if (lastProgress >= 0 && dp is >= 1.85f and <= 8f && elapsed is > 0.4f and < 8.5f)
            {
                pace += (Math.Clamp(dp / elapsed, 0.45f, 1.8f) - pace) * 0.24f;
                var rate = spent / dp;
                if (!bad && !lastBad && stamina > 0)
                {
                    if (active && lastBurst && rate is > 2.1f and < 4.25f)
                    {
                        burst = Math.Clamp(burst + 0.22f * (rate - burst), 2.65f, 3.85f);
                        if (currentProfile != 0)
                        {
                            if (observedBurst.Count >= 256 && !observedBurst.ContainsKey(currentProfile)) observedBurst.Clear();
                            observedBurst[currentProfile] = burst;
                        }
                    }
                    else if (!free && !lastFree && !active && !lastBurst && rate is > 0.47f and < 1.6f)
                        normal += 0.19f * (rate - normal);
                }
            }
            lastTime = now;
            lastProgress = progress;
            lastStamina = stamina;
            lastFree = free;
            lastBad = bad;
            lastBurst = active;
        }

        var left = 100f - progress;
        // Budget both the distance covered during command latency and the stamina used before it lands.
        var latencyDistance = Math.Min(left, 0.20f * pace);
        var cost = burst * (left - latencyDistance) + latencyDistance * normal + Math.Min(0.65f, left * 0.26f);
        var super = available && !active && !free && left > 0.35f && stamina >= cost;
        // Reserve a small surplus to convert to a final burst. Release it smoothly when the finish gets close.
        var target = left * Math.Clamp(0.96f + (normal - 1f) * 0.32f, 0.86f, 1.09f)
            + Math.Min(available ? 5.5f : 2f, left * (available ? 0.43f : 0.13f)) * Math.Min(1, progress / 12);
        var spare = stamina - target;
        var canFinish = stamina > left * Math.Max(normal, 1.05f) + 0.7f;
        var brake = !active && !free && lathered && spare < -5 && left > 8 && stamina > 0;
        pushing = stamina > 0 && left > 0 && !brake &&
            (free || active || super || left < 1.8f || progress < 3 || canFinish && (!available || spare >= 1) ||
             !lathered && spare >= (pushing ? -1.25f : 0.7f));
        return Current = new(pushing, brake, super, left, cost, normal);
    }
}

// Use distance over a real sampling window. At 144 Hz a single frame is shorter than
// the old 8 ms minimum, which otherwise leaves the speed estimate at its starting value.
internal struct CourseSpeed
{
    private long at;
    private float x, z;
    private bool valid;
    public float Value { get; private set; }

    public float Update(long now, float px, float pz)
    {
        var dt = (now - at) * 0.001f;
        if (!valid || dt is > 0.5f or < 0)
        {
            valid = true;
            at = now;
            x = px;
            z = pz;
            return Value = 12;
        }
        if (dt < 0.085f) return Value;
        var dx = px - x;
        var dz = pz - z;
        var speed = MathF.Sqrt(dx * dx + dz * dz) / dt;
        x = px;
        z = pz;
        at = now;
        if (speed is > 0.6f and < 35f)
            Value += (speed - Value) * (speed > Value ? 0.62f : 0.48f);
        return Value;
    }
}

// A render frame is usually shorter than a usable motion sample. Keep the anchor until enough time has elapsed.
internal struct LateralMotion
{
    private long at;
    private float anchor, speed;
    private bool valid;

    public float Predict(long now, float position, float arrival)
    {
        var elapsed = (now - at) / 1000f;
        if (!valid || elapsed is < 0 or > 0.65f || MathF.Abs(position - anchor) > 2.5f)
        {
            valid = true;
            at = now;
            anchor = position;
            speed = 0;
        }
        else if (elapsed >= 0.09f)
        {
            var measured = Math.Clamp((position - anchor) / elapsed, -3.8f, 3.8f);
            speed += (measured - speed) * 0.50f;
            anchor = position;
            at = now;
        }
        return position + speed * Math.Clamp(arrival, 0f, 1.15f);
    }
}
