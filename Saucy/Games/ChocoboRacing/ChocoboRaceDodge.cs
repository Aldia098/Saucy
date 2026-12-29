using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

// Lane checks that do not need the game. The driver uses these when a dodge lane is chosen or kept.
internal static class ChocoboRaceDodge
{
    internal readonly record struct Hazard(ulong Id, float Gap, float Lateral, float Predicted, float Clearance, bool Bad, bool Moves);

    // A hazard closer than the kept threat can sit on the dodge lane and still be outside HazardClusterGap.
    // The cluster window stays as it is, because red panels use that same window.
    public static bool NearerHazardBlocksLane(IReadOnlyList<Hazard> ahead, int lane, float threatGap, ulong threatId)
    {
        foreach (var hazard in ahead)
        {
            if (!hazard.Bad || hazard.Id == threatId || hazard.Gap <= -1f || hazard.Gap >= threatGap)
            {
                continue;
            }

            var lat = hazard.Moves && hazard.Gap > 18f ? hazard.Predicted : hazard.Lateral;
            if (MathF.Abs(lat - lane) < hazard.Clearance || MathF.Abs(hazard.Lateral - lane) < hazard.Clearance)
            {
                return true;
            }
        }

        return false;
    }

    public static bool ClusterBlocksLane(IReadOnlyList<Hazard> ahead, int lane, float aroundGap, float clusterGap, float redClearance, float redSequenceGap)
    {
        foreach (var hazard in ahead)
        {
            if (!hazard.Bad || MathF.Abs(hazard.Lateral - lane) >= hazard.Clearance)
            {
                continue;
            }

            var window = hazard.Clearance >= redClearance ? redSequenceGap : clusterGap;
            if (MathF.Abs(hazard.Gap - aroundGap) <= window)
            {
                return true;
            }
        }

        return false;
    }
}
