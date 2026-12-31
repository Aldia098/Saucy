using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

// Percent of stamina per percent of course, independent of laps, frame rate and units of speed.
// Read only server changes. Neither a stationary frame nor an item pickup is a zero-cost sprint.
internal sealed class RacePace
{
    internal readonly record struct Plan(bool Push, bool Brake, bool Super, float ToFinish, float Cost, float NormalCost);
    // Local to the plugin session. Do not carry rates between unrelated tracks and birds.
    private readonly Dictionary<(long Bird, string? Course), float> observedBurst = [];
    private (long Bird, string? Course) currentProfile;
    public float BurstRate => burst;
    private float lastProgress = -1, lastStamina, pace = 1, normal = 1, burst = 3.16f;
    private long lastTime;
    private bool lastFree, lastBurst, lastBad, pushing, lastTireless;
    private long tabletUntil;
    private CruiseControl cruise;
    private FinishWindow finish;
    public float SpeedFloor => cruise.Floor;
    public bool Recovering => cruise.Recovering;
    public int RecoveryCount => cruise.Pulses;
    public float Travelled { get; private set; }
    public float Spendable { get; private set; }
    private bool tabletSeen;
    public float ProtectedDistance { get; private set; }
    // An item request alone is never a buff. Only count the remaining time after
    // the server reports Tireless, and never extend it from another frame.
    public void UsedTablet(long now)
    {
        tabletUntil = now + 9300; // retain 0.7s out of the ten-second duration
        tabletSeen = false;
    }
    public Plan Current { get; private set; }

    public void Reset()
    {
        currentProfile = default;
        cruise = default;
        finish = default;
        Travelled = Spendable = 0;
        lastProgress = -1;
        lastTime = 0;
        pace = normal = 1;
        burst = 3.16f;
        lastFree = lastBurst = lastBad = pushing = lastTireless = tabletSeen = false;
        tabletUntil = 0;
        ProtectedDistance = 0;
        Current = default;
    }

    public Plan Update(float progress, float stamina, long now, bool free, bool lathered, bool active, bool bad, bool available, long profile = 0,
        bool tireless = false, float speed = 0, float alongPercent = float.NaN, string? course = null)
    {
        if (!float.IsFinite(progress) || !float.IsFinite(stamina) || progress is < 0 or > 100 || stamina is < 0 or > 100)
            return Current = default;
        if (lastProgress - progress > 5 || now < lastTime)
            Reset();

        if ((profile, course) != currentProfile)
        {
            currentProfile = (profile, course);
            burst = observedBurst.GetValueOrDefault(currentProfile, 3.16f);
            lastProgress = -1;
            cruise = default;
            finish = default;
        }
        if (tireless && now < tabletUntil) tabletSeen = true;
        if (tabletSeen && !tireless || now >= tabletUntil) tabletUntil = 0;
        var dp = progress - lastProgress;
        // Use a window long enough to absorb byte quantisation (the bar moves in ~0.39% steps).
        if (lastProgress < 0 || dp >= 1.9f || active != lastBurst || lastTireless != tireless || lastBad != bad || lastFree != free || stamina > lastStamina + 2 || now - lastTime > 8500)
        {
            var elapsed = (now - lastTime) * 0.001f;
            var spent = lastStamina - stamina;
            if (lastProgress >= 0 && dp is >= 1.85f and <= 8f && elapsed is > 0.4f and < 8.5f)
            {
                pace += (Math.Clamp(dp / elapsed, 0.45f, 1.8f) - pace) * 0.24f;
                var rate = spent / dp;
                if (!bad && !lastBad && !tireless && !lastTireless && stamina > 0)
                {
                    if (active && lastBurst && rate is > 2.1f and < 4.25f)
                    {
                        burst = Math.Clamp(burst + 0.22f * (rate - burst), 2.65f, 3.85f);
                        if (currentProfile.Bird != 0)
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
            lastTireless = tireless;
            lastBurst = active;
        }

        // Raw updates alone train the consumption estimates. Between packets the
        // centreline distance is useful, but the stamina it cost must be paid too.
        Travelled = finish.Advance(now, progress, alongPercent, speed, bad || active || free);
        Spendable = Math.Max(0, stamina - Travelled * Math.Clamp(normal + 0.14f, 1.18f, 1.60f));
        var left = Math.Max(0, 100f - progress - Travelled);
        // Tireless suspends stamina loss, but does not itself put the bird at top speed.
        // Sprint Shoes already give speed and should run out before using the ability.
        var coveredSeconds = tireless && tabletSeen ? Math.Max(0, tabletUntil - now) * .001f : 0;
        ProtectedDistance = Math.Min(left, coveredSeconds * Math.Clamp(pace, 0.55f, 1.02f));
        var paid = left - ProtectedDistance;
        var latencyDistance = Math.Min(paid, tireless ? 0 : 0.22f * pace);
        var cost = burst * (paid - latencyDistance) + latencyDistance * normal + Math.Min(0.45f, paid * 0.14f);
        var super = available && !active && (!free || tireless) && Spendable > 0 && left > 0.35f && Spendable >= cost;

        // Keep enough momentum to race. The old 5.5-point bank also counted against
        // the braking threshold, so a bird on budget could brake halfway down the course.
        var budgetRate = Math.Clamp(0.95f + (normal - 1f) * 0.23f, 0.88f, 1.04f);
        var target = left * budgetRate + Math.Min(available ? 1.6f : 0.5f, left * 0.08f) * Math.Min(1, progress / 12);
        var spare = Spendable - target;
        var throttle = lathered ? (pushing ? -0.25f : 0.95f) : (pushing ? -1.65f : -0.25f);
        var coast = !super && spare < throttle && progress >= 3 && (left > 12 || Spendable + 1.1f < left);
        var recovering = cruise.Update(now, speed, progress, Spendable, left, active || free, lathered || !coast, bad);
        var brake = !active && !free && !super && !recovering && lathered && left > 18 && stamina > 0 &&
            stamina < left * 0.77f && spare < -12;
        pushing = stamina > 0 && progress < 100 && !brake && (free || active || recovering || left < 1.8f || !coast);
        return Current = new(pushing, brake, super, left, cost, normal);
    }
}

// Progress and stamina can stay on the same byte values for a few seconds.
// Interpolate only real forward displacement, never just elapsed time.
internal struct FinishWindow
{
    private long first;
    private float progressAt, alongAt;
    private bool valid, expired;

    public float Advance(long now, float progress, float along, float speed, bool disrupted)
    {
        if (Math.Abs(progress - progressAt) > 0.01f || now < first)
        {
            valid = expired = false;
            progressAt = progress;
        }
        if (disrupted || progress is < 78 or >= 100 || !float.IsFinite(along) || along is < 0 or > 100 ||
            !float.IsFinite(speed) || speed is < 2 or > 32)
        {
            valid = false;
            return 0;
        }
        // Do not open another window against the same stale progress byte.
        if (expired) return 0;
        if (!valid)
        {
            valid = true;
            first = now;
            alongAt = along;
            return 0;
        }
        var elapsed = (now - first) * 0.001f;
        var delta = along - alongAt;
        if (elapsed > 3.35f || delta < -0.15f || delta > elapsed * 1.75f + 0.20f || delta > 4.4f)
        {
            expired = true;
            return 0;
        }
        if (elapsed < .10f) return 0;
        // Leave room for quantisation, corner-cutting and the last partial tick.
        return Math.Clamp(delta - .14f, 0, Math.Max(0, 100f - progress));
    }
}

// When behind on stamina, use short pulses to avoid prolonged low speed.
internal struct CruiseControl
{
    private long last, nextPulse, release;
    private float smoothed, reference;
    public float Floor { get; private set; }
    public bool Recovering { get; private set; }
    public int Pulses { get; private set; }

    public bool Update(long now, float speed, float progress, float stamina, float left, bool boosted, bool skipRecovery, bool bad)
    {
        if (!float.IsFinite(speed) || speed is < 2 or > 32 || progress < 2 || boosted || bad)
        {
            smoothed = 0;
            Floor = 0;
            return Recovering = false;
        }
        var dt = Math.Clamp((now - last) * .001f, 0, .5f);
        smoothed = smoothed == 0 || now - last > 1200 ? speed : smoothed + (speed - smoothed) * (1 - MathF.Exp(-dt * 3));
        last = now;
        // Exclude item boosts, states that slow movement and brief network spikes.
        if (smoothed < 21)
            reference = Math.Max(reference, Math.Min(smoothed, reference > 0 ? reference + 1.7f * dt : smoothed));
        var coverage = stamina / Math.Max(1, left);
        Floor = reference * Math.Clamp(0.70f + 0.15f * coverage, 0.74f, 0.86f);
        if (skipRecovery || reference < 6 || stamina < 3.5f || coverage < .38f || left <= 2)
            return Recovering = false;
        if (Recovering && (smoothed >= Floor + .35f || now >= release))
        {
            Recovering = false;
            nextPulse = now + 750;
        }
        if (!Recovering && smoothed < Floor - .25f && now >= nextPulse)
        {
            Recovering = true;
            Pulses++;
            release = now + 640;
        }
        return Recovering;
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
    public bool Measured { get; private set; }

    public float Update(long now, float px, float pz)
    {
        var dt = (now - at) * 0.001f;
        if (!valid || dt is > 0.5f or < 0)
        {
            valid = true;
            at = now;
            x = px;
            z = pz;
            Measured = false;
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
        {
            // Seed the filter from real displacement. The fallback is for
            // planning only, never evidence of speed loss at the starting gate.
            Value = Measured ? Value + (speed - Value) * (speed > Value ? 0.62f : 0.48f) : speed;
            Measured = true;
        }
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
