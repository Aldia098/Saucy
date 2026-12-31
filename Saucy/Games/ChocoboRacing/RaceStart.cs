using System;

namespace Saucy.ChocoboRacing;

// Remember the active countdown for at most one short frame gap. The input
// callback can see Racing before the first normal framework tick.
internal struct RaceStart
{
    private nint prepared;
    private long preparedAt;
    private long stableSince, sampledAt;
    private float lastLane;
    private bool tracking;
    public long RequestedAt { get; private set; }
    public bool FirstInput { get; private set; }

    public void Prepare(nint director, long now)
    {
        prepared = director;
        preparedAt = now;
    }

    public bool CanStart(nint director, long now, bool racing, bool ready, bool manual) =>
        racing && ready && !manual && prepared != 0 && prepared == director &&
        now - preparedAt is >= 0 and <= 250 && RequestedAt == 0;

    public void Requested(long now, bool firstInput)
    {
        if (RequestedAt != 0) return;
        prepared = 0;
        RequestedAt = now;
        FirstInput = firstInput;
    }

    // Close to the gates some lane files converge, start at different points
    // or are out of order. Require stable, independent readings before steering.
    public bool CanSteer(long now, float progress, bool precise, int closest, int last, float lane, float width, float along)
    {
        if (!precise || closest < 0 || closest > last || last < 1 ||
            !float.IsFinite(progress) || progress is < 1 or > 10 ||
            !float.IsFinite(lane) || lane < -.25f || lane > last + .25f ||
            !float.IsFinite(width) || width is < 1.0f or > 2.4f ||
            !float.IsFinite(along) || along < 2 || Math.Abs(closest - lane) > .65f)
        {
            tracking = false;
            return false;
        }
        var gap = now - sampledAt;
        if (!tracking || gap is < 0 or > 180 || Math.Abs(lastLane - lane) > .25f + .004f * gap)
            stableSince = now;
        tracking = true;
        lastLane = lane;
        sampledAt = now;
        return now - stableSince >= 160;
    }
}

// Measure approach over time instead of treating every faster starter as a
// stationary obstruction. Only use this for the opening pack.
internal struct StartTraffic
{
    private long sample;
    private float gapAt;
    private bool valid, closing;

    public bool Blocks(long now, float gap, float separation)
    {
        var elapsed = now - sample;
        if (!float.IsFinite(gap) || !float.IsFinite(separation) || gap is < .5f or > 9 || separation > 1.2f)
        {
            valid = false;
            return false;
        }
        if (!valid || elapsed is < 0 or > 400)
        {
            valid = true;
            gapAt = gap;
            sample = now;
            return closing = false;
        }
        if (elapsed < 180) return closing;
        var gain = (gapAt - gap) * 1000 / elapsed;
        sample = now;
        gapAt = gap;
        return closing = gain is >= -.25f and < 12 && (gap < 3.2f || gain > .5f && gap < 1.5f + gain * 1.8f);
    }
}
