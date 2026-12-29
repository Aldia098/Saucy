using Saucy.ChocoboRacing;

// Geometry from the 04:27:07, 04:34:57, 04:40:01 and 04:42:35 bumps.
// The bird is in lane 7 and dodges a far 3597 at lat 7.00. A nearer 3595 at lat 4.01 sits on lane 4.
var cases = new (string Name, float FarGap, float NearGap, float FarClear)[]
{
    ("04:27:07", 79.40f, 55.55f, 2.22f),
    ("04:34:57", 79.44f, 63.98f, 2.22f),
    ("04:40:01", 78.54f, 62.74f, 2.23f),
    ("04:42:35", 79.45f, 58.00f, 2.22f),
};

var failed = 0;
foreach (var sample in cases)
{
    var far = new ChocoboRaceDodge.Hazard(1, sample.FarGap, 7.00f, 7.00f, sample.FarClear, true, false);
    var near = new ChocoboRaceDodge.Hazard(2, sample.NearGap, 4.01f, 4.01f, 1.80f, true, false);
    ChocoboRaceDodge.Hazard[] ahead = [far, near];

    var clusterBlocksLane4 = ChocoboRaceDodge.ClusterBlocksLane(ahead, 4, far.Gap, 14f, 3.5f, 45f);
    var nearerBlocksLane4 = ChocoboRaceDodge.NearerHazardBlocksLane(ahead, 4, far.Gap, far.Id);
    var nearerBlocksLane2 = ChocoboRaceDodge.NearerHazardBlocksLane(ahead, 2, far.Gap, far.Id);
    var gapApart = MathF.Abs(near.Gap - far.Gap);

    Console.WriteLine($"{sample.Name} apart={gapApart:F2} cluster4={clusterBlocksLane4} nearer4={nearerBlocksLane4} nearer2={nearerBlocksLane2}");
    if (gapApart <= 14f || clusterBlocksLane4 || !nearerBlocksLane4 || nearerBlocksLane2)
    {
        Console.WriteLine($"FAIL {sample.Name}");
        failed++;
    }
}

// A red panel pair 20 yalms apart must still be one sequence under the old cluster window.
var panel1 = new ChocoboRaceDodge.Hazard(10, 20f, 4.23f, 4.23f, 3.50f, true, false);
var panel2 = new ChocoboRaceDodge.Hazard(11, 40f, 2.85f, 2.85f, 3.50f, true, false);
ChocoboRaceDodge.Hazard[] panels = [panel1, panel2];
var panelCluster = ChocoboRaceDodge.ClusterBlocksLane(panels, 1, panel1.Gap, 14f, 3.5f, 45f);
var widenedWouldChange = ChocoboRaceDodge.ClusterBlocksLane(panels, 1, panel1.Gap, 30f, 3.5f, 45f);
Console.WriteLine($"red-pair cluster={panelCluster} widened={widenedWouldChange}");
if (!panelCluster)
{
    Console.WriteLine("FAIL red panel sequence");
    failed++;
}

// A hazard farther than the threat must not block the dodge lane.
var behind = new ChocoboRaceDodge.Hazard(3, 90f, 4.01f, 4.01f, 1.80f, true, false);
if (ChocoboRaceDodge.NearerHazardBlocksLane([farHazard(), behind], 4, 79.40f, 1))
{
    Console.WriteLine("FAIL farther hazard blocked the lane");
    failed++;
}

Console.WriteLine(failed == 0 ? "all passed" : $"failed={failed}");
return failed == 0 ? 0 : 1;

static ChocoboRaceDodge.Hazard farHazard() => new(1, 79.40f, 7.00f, 7.00f, 2.22f, true, false);
