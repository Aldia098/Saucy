using System.Globalization;
using Saucy.ChocoboBreeding;
using Saucy.ChocoboRacing;
using static Saucy.ChocoboBreeding.GoalPlanner;
using static Saucy.ChocoboRacing.RaceRoute;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int checks = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    checks++;
}

// The race panel is a different presentation of existing settings, not a profile migration.
{
    var cfg = new ChocoboRacingSettings
    {
        RaceCount = 12, WinsOnly = true, Roulette = ChocoboRaceRoulette.SagoliiRoad, FinalSprintPercent = 50,
        DynamicStaminaManagement = false, UsePredictiveDriver = true, SuperSprintAtStart = false,
        ExcludedAbilities = [2, 7], ExcludedItems = [9]
    };
    Check(RaceOptions.Goal(cfg) == RaceGoal.Wins, "original win target");
    RaceOptions.SetGoal(cfg, RaceGoal.Rank40);
    Check(cfg.WinsOnly && cfg.StopAtRank40 && RaceOptions.Goal(cfg) == RaceGoal.Rank40,
        "rank goal takes precedence without erasing the dormant win preference");
    RaceOptions.SetGoal(cfg, RaceGoal.Finishes);
    Check(!cfg.StopAtRank40 && !cfg.WinsOnly && RaceOptions.Goal(cfg) == RaceGoal.Finishes, "count all finishes");
    RaceOptions.SetGoal(cfg, RaceGoal.Wins);
    Check(!cfg.StopAtRank40 && cfg.WinsOnly && cfg.RaceCount == 12, "restore wins and keep count");
    foreach (var track in Enum.GetValues<ChocoboRaceRoulette>())
    {
        Check(RaceOptions.Track(track, 0) == track, "manual course selection");
        foreach (var targetRank in new[] { 2, 40, 50 })
            Check(RaceOptions.Track(track, targetRank) == ((int)track < 22 ? track : ChocoboRaceRoulette.Random),
                "only no-reward courses are replaced for rank goals");
    }
    Check(RaceOptions.Sprint(cfg, 58) == SprintChoice.Automatic && cfg.ExcludedAbilities.SequenceEqual([2U, 7U]),
        "viewing Super Sprint makes no change");
    RaceOptions.SetSprint(cfg, 58, SprintChoice.Early);
    Check(cfg.SuperSprintAtStart && RaceOptions.Sprint(cfg, 58) == SprintChoice.Early, "start preference");
    RaceOptions.SetSprint(cfg, 58, SprintChoice.Disabled);
    RaceOptions.SetSprint(cfg, 58, SprintChoice.Disabled);
    Check(RaceOptions.Sprint(cfg, 58) == SprintChoice.Disabled && cfg.ExcludedAbilities.SequenceEqual([2U, 7U, 58U]),
        "sprint disabled once, without excluding other skills");
    RaceOptions.SetSprint(cfg, 58, SprintChoice.Automatic);
    Check(!cfg.SuperSprintAtStart && cfg.ExcludedAbilities.SequenceEqual([2U, 7U]) && cfg.ExcludedItems.SequenceEqual([9U]) &&
        !cfg.DynamicStaminaManagement && cfg.FinalSprintPercent == 50 && cfg.UsePredictiveDriver &&
        cfg.Roulette == ChocoboRaceRoulette.SagoliiRoad, "acceleration, items and course are independent of Super Sprint");
    Check(RaceReading.From(4, 45, 62, false) is { Place: 4, Progress: 45, Stamina: 62, Finished: false },
        "live status");
    Check(RaceReading.From(8, 99.7f, -1, true) is { Place: 8, Progress: 100, Stamina: 0, Finished: true } &&
        RaceReading.From(1, -0.1f, 101, false) is { Place: 1, Progress: 0, Stamina: 100 }, "start and finish boundaries");
    Check(RaceReading.From(0, 0, 80, false) == null && RaceReading.From(9, 31, 20, false) == null &&
        RaceReading.From(1, float.NaN, 73, false) == null && RaceReading.From(1, 58, float.PositiveInfinity, false) == null,
        "suppress unavailable telemetry");
}

var key = 0U;
BreedingForm Bird(bool female, string sire, string dam, FormKind kind = FormKind.Retired, byte colour = 2, int uses = 9) =>
    new(100 + (uint)kind, kind, female, 9, uses, 58, SireStars: sire.Select(c => c - '0').ToArray(),
        DamStars: dam.Select(c => c - '0').ToArray(), SlotKey: key++, Colour: colour);
var good = Bird(true, "44443", "44414");
var zero = Bird(false, "41443", "44413", uses: 3);
var acorn = Bird(false, "44444", "34343", FormKind.Permission, 1);
var pumpkin = Bird(false,"22344", "31314",FormKind.Permission);
var little = Bird(true, "44413", "32144");
var white = Bird(true, "44443", "34343", colour: 1);
var first = Bird(true, "44413", "44444", FormKind.Fledgling);
var ready = Bird(false, "44444", "44444", FormKind.Fledgling, 1);
var now = new DateTime(2026, 12, 31, 0, 0, 0);
var goal = new Goal(0);
var colour = new Goal(1);
void Odds(BreedingForm a, BreedingForm b, double carry, double final)
{
    var p = Evaluate(a, b, goal)!;
    Check(Math.Abs(p.Carry - carry) < 1e-8 && Math.Abs(p.Registered - final) < 1e-8,
        $"bad probabilities {p.Carry} {p.Registered} expected {carry} {final}");
}
Odds(good, acorn, 0.75, 0.2109375);
Odds(good, zero, 0.375, 0.09375);
Odds(good, pumpkin, 0.75, 0.046875);
Odds(little, zero, 0.28125, 0.03515625);
Odds(white, zero, 0, 0);
Check(Registration(first) == 0.25 && Registration(ready) == 1, "fledgling odds");
Check(Evaluate(white, zero, colour)!.Missing == 16, "cunning missing");
Check(Evaluate(acorn, good, colour) is { Uses: 1, Colour: 0.5, Success: 0.10546875 }, "joint colour and genes");
Check(Evaluate(good, zero, colour)!.Success == 0, "missing colour");
Check(Evaluate(white, acorn, colour)!.Colour == 1, "same colour");
Check(Evaluate(good, zero, goal)!.Any(10) == 1 - Math.Pow(1 - 0.09375, 3), "lifetime chance");
Check(Evaluate(good, zero, goal)!.Any(1) == 0.09375, "budget odds");
Check(Evaluate(good, good, goal) == null && Evaluate(first, zero, goal) == null, "illegal pair");
Check(Evaluate(acorn, pumpkin with { Female = true }, goal) == null, "two permits");
Check(Evaluate(acorn, good with { Capacity = 0 }, goal) == null, "empty capacity");
Check(Evaluate(good with { Pedigree = 7 }, acorn, goal) is { Grade: 8, Success: 0 }, "grade cap");
Check(Evaluate(good with { Ability = 0 }, zero, goal)!.Ability == 0.5, "independent skill");
Check(!Valid(good with { SireStars = [1,2] }) && !Valid(good with { DamStars = [1,2,3,4,5] }), "invalid reading");
Check(good.SlotKey == 0 && Same(good, good with { SireStars = [..good.SireStars!] }), "slot zero");
Check(!Same(good, good with { SlotKey = 1 }) && !Same(good, good with { Colour = 3 }) &&
    !Same(good, good with { Capacity = 8 }) && !Same(good, good with { Identity = 99 }) && !Same(good, little with { SlotKey = 0 }), "stale form");
Decision Decide(BreedingForm[] inventory, Adult? own=null, int covers=3, int buys=0, bool retire=true, byte target=0) =>
    Next(own, inventory, Assess(inventory, new(target)), new(target), now, covers, buys, retire);
var best = Decide([little, good, zero, pumpkin, acorn]);
Check(best.Step is { Kind: BreedingStepKind.Cover, Selected.SlotKey: 0 } && best.Step.Partner == acorn, "precise cover");
Check(Decide([good,zero], target:1).Reason == Reason.NoColour, "missing target");
Check(Decide([good,zero], buys:1, target:1).Step?.Kind == BreedingStepKind.BuyPermission, "bounded stock");
Check(Decide([white,zero]).Reason == Reason.NoGenes, "impossible stock");
Check(Decide([good,acorn], covers:0).Reason == Reason.Budget, "no extra covers");
Check(Decide([good, acorn, first]).Step?.Selected == first, "register a strong foal");
Check(Decide([good, acorn, ready],target:1,covers:0).Step?.Selected == ready, "evaluate final foal after limit");
Check(Decide([first,ready],target:1).Step?.Selected == ready, "correct slot for exact colour");
var proof = new BreedingForm(9, FormKind.Proof,false,0,0,ReadyAt:now.AddMinutes(30));
Check(Decide([proof,good,acorn]).Step?.Kind == BreedingStepKind.Wait, "wait for covering");
Check(Decide([proof with { ReadyAt = now }],covers:0).Step?.Kind == BreedingStepKind.Collect, "collect last receipt");
Check(Decide([proof,proof]).Reason == Reason.Unknown, "ambiguous receipt");
{
    var readyTime = proof.ReadyAt;
    var next = Decide([proof, good, acorn], covers:0).Step!;
    var wait = new FledglingWait(next);
    var starts = 0;
    bool Start(FledglingWait owner) { starts++; return owner == wait; }
    wait.TryStart(false, now, Start);
    Check(wait.Started == null && starts == 0, "disabled GATEs leave the receipt alone");
    wait.TryStart(true, now.AddMinutes(19), Start);
    Check(wait.Started == true && starts == 1, "a partially elapsed wait starts the configured runner once");
    for (int i = 1; i < 660; i++) wait.TryStart(true, now.AddMinutes(19).AddSeconds(i), Start);
    Check(starts == 1, "polling and manual stops never restart this circuit");
    Check(wait.SecondsAvailable(90, now) == 90 && wait.SecondsAvailable(long.MaxValue, now.AddMinutes(28)) == 120,
        "the next GATE or the receipt, whichever comes first, limits between-event games");
    Check(!wait.Ready(readyTime.AddTicks(-1)) && wait.Ready(readyTime) && wait.SecondsAvailable(90, readyTime) == 0,
        "no fresh game at the exact pickup time");
    Check(wait.Matches(next,[proof with { SlotKey = 24 },good]), "sorting bags preserves the same receipt");
    var collect = Next(null,[proof],Assess([proof],goal),goal,readyTime,0,0,false).Step!;
    Check(collect.Kind == BreedingStepKind.Collect && wait.Matches(collect,[proof]), "last cover returns to collect without new spending");
    Check(!wait.Matches(collect,[]) && !wait.Matches(collect,[proof,proof]) &&
        !wait.Matches(collect,[proof with {ReadyAt = readyTime.AddMinutes(1)}]) &&
        !wait.Matches(next with {FormId = 4},[proof]) && !wait.Matches(best.Step!,[proof]),
        "lost or replaced receipt cannot turn a wait into another paid step");
    new FledglingWait(next).TryStart(true,readyTime,Start);
    new FledglingWait(collect).TryStart(true,now,Start);
    Check(starts == 1, "a ready bird goes straight to pickup");
    var unavailable = new FledglingWait(next);
    unavailable.TryStart(true,now,Start);
    unavailable.TryStart(true,now.AddMinutes(15),Start);
    Check(unavailable.Started == false && starts == 2 && unavailable.Matches(collect,[proof]),
        "a rejected runner launch still allows pickup and avoids repeated start attempts");
}
var champion = new Adult(good, 42, 31);
{
    var maxStar = champion with { Rank = 10 };
    Check(Achieved(maxStar, goal) && !Achieved(maxStar, colour), "a different colour still requires breeding on a perfect G9");
    foreach (var sessions in new[] { 0, 1, 10 })
    {
        var steps = ChocoboBreedingPlan.GetSteps(new(10, 9, sessions, false, false), [], now);
        Check(ChocoboBreedingPlan.SingleAction(steps) == null &&
            steps.Any(s => s.Kind == BreedingStepKind.Race && s.Number == 50),
            "hide redundant G9 single-step UI while preserving the actual leveling plan");
    }
    Check(ChocoboBreedingPlan.SingleAction(ChocoboBreedingPlan.GetSteps(new(35, 8, 0, false, true), [], now)) == null,
        "the race-to-40 option is available on the race tab");
    Check(ChocoboBreedingPlan.SingleAction(ChocoboBreedingPlan.GetSteps(null, [proof with { ReadyAt = now }], now))?.Kind
        == BreedingStepKind.Collect, "manual receipt collection is still available");
    Check(ChocoboBreedingPlan.SingleAction(ChocoboBreedingPlan.GetSteps(null, [first], now))?.Kind == BreedingStepKind.Register,
        "standalone registration stays available");
    Check(ChocoboBreedingPlan.SingleAction(ChocoboBreedingPlan.GetSteps(new(40, 8, 0, false, true), [], now))?.Kind
        == BreedingStepKind.Retire, "manual retirement keeps its own confirmation settings");
}
Check(Decide([acorn], champion, retire:false).Step is { Kind: BreedingStepKind.Race, Number: 50 },
    "race a winner beyond retirement rank without retirement approval");
Check(Decide([acorn], champion with { Rank = 50 }).Reason == Reason.Finished, "never retire a winner");
Check(Decide([acorn], champion with { ActualMask=15 }, retire:false).Reason == Reason.Protected, "protect current racer");
Check(Decide([acorn], champion with { ActualMask=-1 }).Reason == Reason.Unknown, "invalid phenotype");
Check(Decide([acorn], new Adult(good,39,15)).Step?.Kind == BreedingStepKind.Race, "train to 40");
Check(Decide([acorn], new Adult(good,40,15)).Step?.Kind == BreedingStepKind.Retire, "retire usable stock");
Check(Decide([], new Adult(good,40,15)).Step == null, "no purposeless retirement");
var bridge = Bird(false, "44443", "44441", FormKind.Fledgling, 1);
Check(Decide([bridge,good,zero],target:1).Reason == Reason.Improve, "raise target-colour parent");
var old = Bird(false,"31111","33333",FormKind.Fledgling);
Check(Decide([old,good,acorn]).Step?.Kind == BreedingStepKind.Cover, "keep weak foal without registering");
var dozens = Enumerable.Range(1, 50).Select(i => acorn with { SlotKey = (uint)(100+i) }).Append(good).ToArray();
Check(Assess(dozens, goal).Pairs.Count == 50, "copies sharing an item id");
Check(!MatchesBird(ready, ready with { Female=true }, colour) && !MatchesBird(good, little, goal), "wrong bird after registration");
Check(MatchesBird(ready, ready with { Kind=FormKind.Retired, ItemId=200, Capacity=10 }, colour), "registration genes");
var unverified = acorn with { Colour=0 };
Check(Decide([good, unverified], buys: 2, target: 1).Reason == Reason.Unknown, "no purchases on unknown dye");
Check(Decide([white, unverified], target: 1).Step == null, "unreadable parent cannot be spent");
Check(Decide([zero], new Adult(good, 45, 15), buys: 1, target: 1).Step?.Kind==BreedingStepKind.BuyPermission, "buy before retirement");
Check(Decide([zero], new Adult(good, 45, 15), buys: 0, target: 1).Step==null, "protect when stock budget exhausted");
Check(Decide([old], buys: 1).Step?.Kind == BreedingStepKind.Register, "build stock from a lone foal");
Check(BestMate(good, [acorn,zero], colour)?.Father==acorn, "preview best mate");
Check(Decide([acorn], new Adult(good,50,31),target:1).Reason!=Reason.Finished, "perfect but wrong colour");
// Exercise a complete two-generation decision sequence using simulated bag updates.
var parent = Bird(true,"44444","44444",colour:1);
var permit = Bird(false,"11111","11111",FormKind.Permission,1);
var child = Bird(false,"44444","11111",FormKind.Fledgling,1);
var parents = new[] {parent,permit};
Check(Decide(parents,covers:2,target:1).Step?.Partner == permit, "generation 1");
Check(Decide([parent,proof],covers:1,target:1).Step?.Kind == BreedingStepKind.Wait, "incubate");
Check(Decide([parent,proof with {ReadyAt=now}],covers:1,target:1).Step?.Kind==BreedingStepKind.Collect, "collect");
Check(Decide([parent,child],covers:1,target:1).Step?.Selected==child, "breed then register");
var grown = child with { Kind=FormKind.Retired, Capacity=10, SlotKey=uint.MaxValue };
var missed = new Adult(grown,1,15);
Check(Decide([parent],missed,covers:1,target:1).Step is { Kind:BreedingStepKind.Race, Number:40 }, "missed roll race");
Check(Decide([parent],missed with {Rank=40},covers:1,target:1).Step?.Kind==BreedingStepKind.Retire, "retire with followup");
var reservation=Decide([parent],missed with {Rank=40},covers:1,target:1).AfterRetirement;
Check(CanFollow(reservation,f=>Same(f,parent)), "reserved mate before retirement");
Check(!CanFollow(reservation,f=>Same(f,parent with { SlotKey=74 })), "mate moved while travelling");
Check(!CanFollow(null,_=>true), "missing next generation");
Check(!CanFollow(new BreedingStep(BreedingStepKind.Register, Selected:ready), _=>false), "protect other racer if foal is missing");
var returned=grown with { SlotKey=58 };
Check(Decide([parent,returned],covers:1,target:1).Step?.Selected==returned, "generation 2");
Check(Decide([parent,returned,ready],covers:0,target:1).Step?.Selected==ready, "register at cap");
Check(Decide([parent,returned],new Adult(grown,1,31),covers:0,target:1).Step is { Kind: BreedingStepKind.Race, Number: 50 },
    "winning roll on the last cover still reaches 50");

var pedigreeGoal = new Goal(1, RequirePerfect: false);
var levelOnly = new Goal(0, LevelOnly: true);
Decision PlanGoal(Goal target, BreedingForm[] bag, Adult? own = null, int covers = 8, int buys = 8, bool retire = true) =>
    Next(own, bag, Assess(bag, target), target, now, covers, buys, retire);
var starter = new Adult(Bird(true, "11111", "11111", colour: 1) with { Pedigree = 1, SlotKey = uint.MaxValue }, 1, 0);
Check(PlanGoal(levelOnly, [proof, ready], starter, retire:false).Step is { Kind: BreedingStepKind.Race, Number: 50 },
    "level-only ignores breeding, receipts and pedigree");
Check(PlanGoal(levelOnly, [parent, permit], starter with { Rank = 50 }) is { Reason: Reason.Finished, Step: null },
    "level-only keeps a low-pedigree adult at 50");
Check(PlanGoal(levelOnly, [proof, ready]).Step == null, "level-only never acquires a new bird");
Check(PlanGoal(pedigreeGoal, []).Step == null && PlanGoal(pedigreeGoal, [permit]).Step == null,
    "no shopping without a starter or retired bird");
Check(PlanGoal(pedigreeGoal, [permit], starter, retire:false).Step == null, "protect unapproved current bird");
Check(PlanGoal(pedigreeGoal, [], starter with { Rank = 40 }, buys:0).Step == null, "no retirement without a mate");
Check(PlanGoal(pedigreeGoal, [], starter with { Rank = 40 }, covers:0).Step == null, "no unused purchase after cover limit");
Check(PlanGoal(pedigreeGoal, [parent, permit, proof, proof]).Step == null, "conflicting receipts block automation");
// The same winning bird must be kept for all 50 ranks, including the final feed.
{
    var all = GoalTraining.Stats(true, []);
    var custom = GoalTraining.Stats(true, [4, 2, 4, -1, 5]);
    Check(all.SequenceEqual([0, 1, 2, 3, 4]) && custom.SequenceEqual([4, 2]), "default and selected training stats");
    Check(GoalTraining.Stats(false, all).Length == 0, "level-only remains free without opting in");
    var racer = champion with { Rank = 1 };
    var stats = new[] { 11, 11, 11, 11, 11 };
    Decision Raise(Adult bird, GoalTraining? training, bool only = false, Goal? target = null) =>
        Next(bird, [], Assess([], target ?? goal), target ?? goal, now, 0, 0, false, training, only);
    var firstFeed = GoalTraining.Next(stats, all, 1)!;
    Check(firstFeed is { Stat: 0, Percent: 11, Sessions: 1 }, "first session from a newly registered G9");
    Check(Raise(racer, firstFeed) is { Reason: Reason.Train, Step: { Kind: BreedingStepKind.Train, Number: 1, Training.Stat: 0 } },
        "use even one session before starting a race");
    Check(Raise(racer, null).Step is { Kind: BreedingStepKind.Race, Number: 50 }, "no training requested");
    Check(Raise(racer, firstFeed with { Sessions = 0 }).Step is { Kind: BreedingStepKind.Race, Number: 2 },
        "use normal post-race reward check at the next rank");
    Check(Raise(starter, firstFeed, target: levelOnly).Step?.Training == firstFeed,
        "explicit current-bird leveling also supports lower pedigrees");
    Check(Raise(starter, firstFeed).Step?.Training == null && Raise(racer with { ActualMask = 15 }, firstFeed).Step?.Training == null &&
        Raise(racer, firstFeed, target: colour).Step?.Training == null, "never feed intermediate birds");
    Check(Raise(starter, firstFeed, true).Step == null, "training only cannot fall through to a different plan");
    Check(Raise(racer, firstFeed, true).Step?.Training == firstFeed && Raise(racer, firstFeed with { Sessions = 0 }, true) is
        { Reason: Reason.Trained, Step: null }, "training only never queues");
    Check(GoalTraining.Limit(1, 1, stats, all) * 1345 == 67250 &&
        GoalTraining.Limit(50, 3, stats, all) == 3 && GoalTraining.Limit(50, 0, stats, all) == 0, "bounded remaining feed");
    Check(GoalTraining.Limit(29, 10, [100, 100, 97, 100, 98], custom) == 2 &&
        GoalTraining.Next([20, 15, 100, 40, 100], custom, 7) == null, "cap custom stats and leave other sessions alone");
    Check(GoalTraining.Next([60, 12, 70, 70, 62], custom, 2)?.Stat == 4, "train lowest chosen attribute");
    Check(firstFeed.Confirmed(0, 14, 1, 0) && !firstFeed.Confirmed(1, 14, 1, 0) &&
        !firstFeed.Confirmed(0, 11, 1, 0) && !firstFeed.Confirmed(0, 14, 1, 1) && !firstFeed.Confirmed(0, 14, 2, 0),
        "only a single confirmed session, attribute and feed change allow progress");
    Check(Raise(racer with { Rank = 50 }, firstFeed with { Sessions = 3 }).Step?.Training?.Sessions == 3,
        "an already level 50 bird with unused sessions can start training");
    Check(StarOdds.ForDisplay(Raise(racer, firstFeed).Step, [], [], goal) == null, "no breeding forecast while training");

    Check(GoalTraining.PurchaseBlocker(0, 1345, 0, false, false) == null,
        "existing feed bypasses shopping, including with full bags or no MGP");
    Check(GoalTraining.PurchaseBlocker(1345, 1345, 1345, false, true) == "FeedSpace" &&
        GoalTraining.PurchaseBlocker(1345, 1345, 1345, true, false) == "FeedFunds", "no room or insufficient MGP");
    Check(GoalTraining.PurchaseBlocker(1345, 1345, 1345, true, true) == null &&
        GoalTraining.PurchaseBlocker(1346, 1345, 8000, true, true) == "Price" &&
        GoalTraining.PurchaseBlocker(1345, 1345, 1344, true, true) == "Price", "unit price and run cap");
    Check(GoalTraining.NextAction(false, 0) == StableAction.BuyFeed &&
        GoalTraining.NextAction(false, 3) == StableAction.Train &&
        GoalTraining.NextAction(true, 0) == StableAction.Done && GoalTraining.NextAction(true, 1) == StableAction.Done,
        "no repeat purchase or feed while the session refresh is pending");
    for (int pct = 0; pct <= 100; pct++)
    {
        int[] sample = [pct, 100 - pct, 99, 88, 100];
        Check(GoalTraining.Limit(10, 4, sample, custom) == ChocoboBreedingPlan.PlanTraining(sample, custom, 44).Sum() &&
            GoalTraining.Limit(22, 3, sample, all) == ChocoboBreedingPlan.PlanTraining(sample, all, 31).Sum(),
            "UI ceiling agrees with the stepwise plan");
    }
    var sessions = 1;
    var feeds = 0;
    for (var n = 0; n < 120; n++)
    {
        var d = Raise(racer, GoalTraining.Next(stats, all, sessions));
        if (d.Step == null) break;
        if (d.Step.Training is { } t)
        {
            Check(t.Sessions == sessions && t.Percent == stats.Min(), "recompute the lowest stat after each session");
            stats[t.Stat] += 3;
            sessions--;
            feeds++;
            continue;
        }
        Check(sessions == 0 && d.Step.Kind == BreedingStepKind.Race && d.Step.Number == racer.Rank + 1,
            "race only after draining available sessions");
        var gained = Math.Min(50 - racer.Rank, racer.Rank < 10 ? 3 : 1);
        racer = racer with { Rank = racer.Rank + gained };
        sessions += gained;
        for (var i = 0; i < 5; i++) stats[i] += gained;
    }
    Check(racer.Rank == 50 && feeds == 50 && sessions == 0 && stats.All(n => n == 90) &&
        Raise(racer, GoalTraining.Next(stats, all, sessions)) is { Reason: Reason.Finished, Step: null },
        "multi-rank gains, final session, balanced stats, and no retirement");
}

var offColour = Bird(false, "44444", "44444", FormKind.Permission, 2);
Check(PlanGoal(pedigreeGoal, [parent, offColour, permit]).Step?.Partner == permit, "prefer guaranteed colour");
Check(PlanGoal(colour, [parent, offColour, permit]).Step?.Partner == offColour, "strict goal maximizes joint odds");
var ordinary = Bird(false, "11111", "11111", FormKind.Fledgling, 1);
Check(PlanGoal(pedigreeGoal, [parent, permit, ordinary]).Step?.Selected == ordinary,
    "register an existing target instead of consuming a fresh pair");
Check(PlanGoal(pedigreeGoal, [ordinary, ready]).Step?.Selected == ready, "break ties by registration quality");

var g8 = parent with { Pedigree = 8 };
var bothFull = offColour with { Kind = FormKind.Retired, Pedigree = 8, Colour = 1 };
Check(PlanGoal(colour, [g8, bothFull, ordinary]).Step is { Kind: BreedingStepKind.Cover },
    "zero-chance G9 youngster cannot displace a guaranteed perfect G8 pairing");
var doubleRetired = Evaluate(g8, bothFull, colour)!.Cover();
var withPermit = Evaluate(parent, permit, colour)!.Cover();
var retireStep = new BreedingStep(BreedingStepKind.Retire);
Check(SlotsNeeded(doubleRetired, null, false) == 2 && SlotsNeeded(retireStep, doubleRetired, true) == 3,
    "leave room to collect after covering with two retired parents");
Check(SlotsNeeded(withPermit, null, false) == 1 && SlotsNeeded(retireStep, withPermit, true) == 2,
    "a one-use permission frees a slot");
Check(SlotsNeeded(new(BreedingStepKind.BuyPermission), null, true) == 3 &&
      SlotsNeeded(retireStep, new(BreedingStepKind.Register), true) == 1, "reserve space before buying or retiring");
var lowGenes = ordinary with { Kind = FormKind.Retired, Capacity = 10 };
var weakPair = new[] { lowGenes, lowGenes with { Female = true, SlotKey = 81 }, offColour with { Pedigree = 1, Colour = 1 } };
Check(PlanGoal(colour, weakPair).Step?.Kind == BreedingStepKind.BuyPermission &&
    PlanGoal(colour, weakPair, buys:0).Reason == Reason.NoGenes,
    "do not spend gil repeatedly on a zero-chance pair when unrelated permits hold missing genes");

// The highest-odds pair can be last among hundreds of copies that share item IDs.
var topParent = parent with { SlotKey = 128 };
var topMate = offColour with { SlotKey = 129, Colour = 1 };
BreedingForm[] crowdedBag = [
    .. Enumerable.Range(0, 16).Select(_ => Bird(true, "11111", "11111", colour: 1)), topParent,
    .. Enumerable.Range(0, 30).Select(_ => Bird(false, "11111", "11111", FormKind.Permission, 1)), topMate
];
var crowdedBoard = Assess(crowdedBag, pedigreeGoal);
Check(crowdedBoard.Pairs.Count == 527 && crowdedBoard.Pairs[0].Father == topMate && crowdedBoard.Pairs[0].Mother == topParent,
    "rank every legal pair by goal then full-star chance");
Check(PlanGoal(pedigreeGoal, crowdedBag).Step is { Kind: BreedingStepKind.Cover } chosen &&
    chosen.Selected == topParent && chosen.Partner == topMate, "execute the highest-ranked pair using exact slots");

// Simulate all eight promotions. Keep the old certificates so a repeat of a lower
// grade competes with purchasing a mate for the newest adult. No 4-star genes exist.
void RaiseToNine()
{
    var bag = new List<BreedingForm>();
    Adult? active = starter with { Stock = starter.Stock with { Colour = 2, ItemId = 0 } };
    int covers = 8, buys = 8;
    Decision NextAction() => PlanGoal(pedigreeGoal, [.. bag], active, covers, buys);
    for (var grade = 1; grade < 9; grade++)
    {
        var current = active!.Stock;
        var bought = Bird(!current.Female, "11111", "11111", FormKind.Permission, 1, 1);
        for (var i = 0; i < 2; i++)
        {
            var action = NextAction().Step;
            if (action is { Kind: BreedingStepKind.Race, Number: 40 } && active.Rank < 40)
                active = active with { Rank = 40 };
            else
            {
                Check(action is { Kind: BreedingStepKind.BuyPermission, Number: 9 } && action.Female == bought.Female,
                    $"G{grade} buy an opposite-sex mate to progress");
                bag.Add(bought);
                buys--;
            }
        }
        var retire = NextAction();
        Check(active.Rank == 40 && retire.Step?.Kind == BreedingStepKind.Retire &&
            retire.AfterRetirement?.Partner == bought, $"G{grade} reserve next generation before retirement");
        var certificate = current with { SlotKey = key++, ItemId = parent.ItemId, Capacity = 10 };
        active = null;
        bag.Add(certificate);
        var cover = NextAction().Step;
        Check(cover?.Kind == BreedingStepKind.Cover && cover.Selected == certificate &&
            cover.Partner == bought && cover.Number == grade + 1, $"G{grade} rescan and advance one grade");
        covers--;
        bag.Remove(bought);
        bag.Remove(certificate);
        bag.Add(certificate with { Capacity = 9 });
        bag.Add(proof);
        Check(NextAction().Step?.Kind == BreedingStepKind.Wait, $"G{grade} wait for hatching");
        bag[^1] = proof with { ReadyAt = now };
        Check(NextAction().Step?.Kind == BreedingStepKind.Collect, $"G{grade} collect when ready");
        var foal = Bird(!current.Female, "11111", "11111", FormKind.Fledgling, 1, 0) with { Pedigree = grade + 1 };
        bag[^1] = foal;
        Check(NextAction().Step is { Kind: BreedingStepKind.Register } register && register.Selected == foal,
            $"G{grade} register improved foal instead of repeating an old pairing");
        bag.Remove(foal);
        active = new Adult(foal with { ItemId = 0, Kind = FormKind.Retired, Capacity = 10, SlotKey = uint.MaxValue }, 1, 0);
    }
    Check(buys == 0 && covers == 0 && NextAction().Step is { Kind: BreedingStepKind.Race, Number: 50 },
        "registered G9 in target colour keeps racing despite zero remaining budget");
    active = active! with { Rank = 50 };
    Check(NextAction() is { Reason: Reason.Finished, Step: null }, "keep G9 in target colour at 50");
}
RaiseToNine();

// Local RacingChocoboGrade and SpecialShop fixtures, independent of the game client.
void CheckCosts()
{
    var shopping = PlanGoal(pedigreeGoal, [], starter).Step;
    Check(GoalEstimate.PromotionReference(shopping, 8, 8, 2950, 3480) == (23600, 27840),
        "G1 to G9 reference with one usable permit for each of eight promotions");
    Check(GoalEstimate.PromotionReference(shopping, 7, 8, 2950, 3480) == null &&
        GoalEstimate.PromotionReference(shopping, 8, 7, 2950, 3480) == null,
        "hide a promotion reference beyond either limit");
    int[] fees = [0, 440, 670, 900, 1080, 1360, 1760, 2200, 2800, 3480];
    void Expect(Decision decision, Goal target, int gil, int mgp, string label,
        int covers = 8, int buys = 8, bool? partial = null, bool free = false)
    {
        var cost = GoalEstimate.Calculate(decision, target, covers, buys, 2950, grade => fees[grade]);
        Check(cost.Gil == gil && cost.Mgp == mgp && cost.MaxGil == (free ? 0 : 3480 * covers) &&
            cost.MaxMgp == (free ? 0 : 2950 * buys) && (partial == null || cost.Partial == partial),
            $"{label}: {cost}");
    }

    Expect(PlanGoal(levelOnly, [], starter), levelOnly, 0, 0, "level only", free:true);
    Expect(PlanGoal(goal, [], champion), goal, 0, 0, "winning bird training to 50", free:true);
    Expect(PlanGoal(goal, [], champion with { Rank = 50 }), goal, 0, 0, "finished", free:true);
    Expect(PlanGoal(pedigreeGoal, [proof]), pedigreeGoal, 0, 0, "already paid for pending foal", partial:true);
    Expect(PlanGoal(goal, [first]), goal, 0, 0, "registration roll unknown", partial:true);
    Expect(PlanGoal(pedigreeGoal, [parent]), pedigreeGoal, 0, 2950, "buy one then rescan", partial:true);
    Expect(PlanGoal(pedigreeGoal, [parent, offColour]), pedigreeGoal, 3480, 0, "one-use permit limits retries");

    // At 50% per cover, expected attempts over three uses are 1 + 1/2 + 1/4.
    var half = PlanGoal(pedigreeGoal, [parent, offColour with { Kind = FormKind.Retired, Capacity = 3 }]);
    Expect(half, pedigreeGoal, 6090, 0, "limited by parent capacity");
    Expect(half, pedigreeGoal, 5220, 0, "limited by run budget", covers:2);

    // G3 x G6 gives G4. Charge G6 for this pair, then five G9 purchases and covers.
    var early = PlanGoal(pedigreeGoal, [parent with { Pedigree = 3 },
        permit with { Pedigree = 6 }]);
    Expect(early, pedigreeGoal, 19160, 14750, "five later promotions");
    Expect(early, pedigreeGoal, 8720, 5900, "reserve current cover first", covers:3);
    Expect(early, pedigreeGoal, 5240, 2950, "cap paired future costs by purchases", buys:1);
}
CheckCosts();

void CheckStarOdds()
{
    // Rolling four stars on all five traits is independent of colour and target pedigree.
    Check(StarOdds.Cover(good, acorn) == 0.2109375 && StarOdds.Cover(acorn, good) == 0.2109375,
        "forecast the registration roll, not carrier or joint colour odds");
    Check(StarOdds.Cover(good with { Pedigree = 2 }, unverified) == 0.2109375,
        "mixed pedigrees and unknown colour preserve the star forecast");
    Check(Evaluate(parent, permit, pedigreeGoal)!.Success == 1 && StarOdds.Cover(parent, permit) == 1.0 / 32,
        "normal goal still reports all five traits at four stars");
    Check(StarOdds.Cover(white, zero) == 0 && StarOdds.Cover(parent, offColour) == 1, "known zero and certainty");
    Check(StarOdds.Cover(good, white) == null && StarOdds.Cover(good, ready) == null &&
          StarOdds.Cover(permit, acorn with { Female = true }) == null, "illegal pair has no forecast");
    Check(StarOdds.Cover(good, zero with { Capacity = 0 }) == null &&
          StarOdds.Cover(good with { SireStars = [4] }, zero) == null, "exhausted or unreadable parent");
    Check(StarOdds.Cumulative(0.5, 3) == 0.875 && StarOdds.Cumulative(0.25, 1) == 0.25 &&
          StarOdds.Cumulative(1, 0) == 0 && StarOdds.Cumulative(0, 8) == 0 && StarOdds.Cumulative(1, 8) == 1,
        "at least one success over independent attempts");

    Check(StarOdds.Foal(first) == 0.25 && StarOdds.Foal(ordinary) == 0 && StarOdds.Foal(ready) == 1,
        "use the collected foal's own genes for its registration forecast");
    Check(StarOdds.Foal(ready with { Pedigree = 2, Colour = 0, Capacity = 0 }) == 1, "low-grade fledgling");
    Check(StarOdds.Foal(ready with { DamStars = [4,4,4,0,4] }) == null && StarOdds.Foal(ready with { Pedigree = 0 }) == null &&
          StarOdds.Foal(parent) == null && StarOdds.Foal(permit) == null && StarOdds.Foal(proof) == null,
        "unknown odds differ from a known zero");

    // A newly collected foal can occupy an old slot while existing forms move.
    var moved = ready with { SlotKey = 80, SireStars = [.. ready.SireStars!], DamStars = [.. ready.DamStars!] };
    var collected = ordinary with { SlotKey = ready.SlotKey };
    Check(StarOdds.NewFoal([proof], [first]) == first, "first collection");
    Check(StarOdds.NewFoal([proof, ready, permit], [collected, permit, moved]) == collected,
        "identify the new lower-odds bird despite slot reuse and identical item IDs");
    Check(StarOdds.NewFoal([ready, ready with { SlotKey = 79 }], [moved, collected, moved with { SlotKey = 81 }]) == collected,
        "preserve counts when duplicate old foals move together");
    Check(StarOdds.NewFoal([ready], [moved, moved with { SlotKey = 81 }]) == null,
        "two indistinguishable new positions do not uniquely identify the foal");
    Check(StarOdds.NewFoal([ready], [moved, permit]) == null && StarOdds.NewFoal([ready], [moved, first, child]) == null,
        "no addition or multiple additions");
    Check(StarOdds.NewFoal([ready], [collected, child]) == null, "net +1 is insufficient when an old foal vanished");

    var history = new List<BreedingStarRecord>();
    var pending = StarOdds.Remember(history, proof, 0.5)!;
    Check(StarOdds.Find(history, proof with { SlotKey = 80 }) == pending &&
        StarOdds.Find(history, proof with { ItemId = 12 }) == null &&
        StarOdds.Find(history, proof with { ReadyAt = proof.ReadyAt.AddSeconds(1) }) == null,
        "pin the submitted parents to a receipt, independent of slot");
    Check(StarOdds.Remember(history, proof, 1) == pending && pending.Forecast == 0.5 && history.Count == 1,
        "a new recommendation cannot overwrite the confirmed pairing");
    var cover = Evaluate(good, acorn, colour)!.Cover();
    var wait = new BreedingStep(BreedingStepKind.Wait, proof.ItemId, At: proof.ReadyAt);
    var collect = new BreedingStep(BreedingStepKind.Collect, proof.ItemId, Selected: proof);
    StarOdds.Forecast? Display(BreedingStep? step, params BreedingForm[] bag) =>
        StarOdds.ForDisplay(step, bag, history, colour);
    Check(Display(cover, good, acorn) is { Chance: 0.2109375, NextPair: not null },
        "show only the immediate pair, independent of its colour odds");
    Check(Display(cover with { Selected = null, Partner = null }, good, acorn) is { Chance: 0.2109375 } &&
        Display(cover with { Selected = null, Partner = null }, good, acorn, little) == null,
        "legacy pairing needs a unique parent and the selected mate slot");
    Check(Display(cover, good) == null && Display(cover, good, acorn with { Colour = 2 }) == null,
        "never display a stale pairing after stock moves or changes");
    Check(Display(wait, proof) is { Chance: 0.5, NextPair: null } && Display(collect, proof)?.Chance == 0.5 &&
        Display(null, proof)?.Chance == 0.5 && Display(cover, good, acorn, proof)?.Chance == 0.5,
        "show only this receipt during incubation, collection, stop and transition from cover");
    Check(Display(wait) == null && Display(collect, first) == null && Display(null, first, ready) == null &&
        Display(cover, good, acorn, proof with { ItemId = 11 }) == null && Display(wait, proof, proof) == null,
        "no prior foal, stale receipt, unrecorded or ambiguous forecast");
    foreach (var kind in Enum.GetValues<BreedingStepKind>().Except([BreedingStepKind.Cover, BreedingStepKind.Wait, BreedingStepKind.Collect]))
        Check(Display(cover with { Kind = kind }, good, acorn, proof) == null, $"suppress odds during {kind}");
    Check(StarOdds.ForDisplay(cover, [good, acorn], history, levelOnly) == null,
        "rank-only mode never displays a breeding probability");
    var raise = PlanGoal(pedigreeGoal, [permit], starter);
    Check(raise.AfterRetirement?.Kind == BreedingStepKind.Cover &&
        Display(raise.Step, starter.Stock, permit) == null, "a planned mate after racing is not an immediate cover");
    var saved = System.Text.Json.JsonSerializer.Serialize(history);
    var restored = System.Text.Json.JsonSerializer.Deserialize<List<BreedingStarRecord>>(saved)!;
    Check(StarOdds.Find(restored, proof)?.Forecast == 0.5 && StarOdds.Find([], proof) == null,
        "restore a pending receipt after restart without leaking to another character");
    Check(StarOdds.Collected(restored, proof, first) && !StarOdds.Collected(restored, proof, ordinary) &&
        StarOdds.ForChild(restored, first with { SlotKey = 111 }) is { Forecast: 0.5, Collected: 0.25 },
        "preserve the prediction separately from the collected child's new odds");
    Check(StarOdds.ForDisplay(collect, [proof], restored, goal) == null &&
        StarOdds.ForDisplay(new(BreedingStepKind.Register, first.ItemId, Selected:first), [first], restored, goal) == null,
        "the receipt stops showing odds after collection even if the slot view lags");
    Check(StarOdds.FullCount(0) == 0 && StarOdds.FullCount(23) == 4 && StarOdds.FullCount(31) == 5,
        "registration shows the observed four-star count");
    var older = proof with { ReadyAt = proof.ReadyAt.AddMinutes(30) };
    Check(StarOdds.Collected(restored, older, ordinary) && StarOdds.Find(restored, older) is { Forecast: null, Collected: 0 },
        "a receipt from an older build has no guess, but its collected chances can be zero");
    for (int i = 1; i <= 12; i++)
        StarOdds.Remember(restored, proof with { ReadyAt = proof.ReadyAt.AddHours(i) }, i % 2);
    Check(restored.Count == 10 && restored[0].Forecast == 0 && StarOdds.Find(restored, proof) == null,
        "keep the ten latest receipts, including zero percent");
}
CheckStarOdds();
#if DEBUG
Check(ChocoboBreedingPlan.SelfCheck(), "legacy breeding checks");
#endif
// The final normal division spans 241–300. Event IDs also distinguish
// challenges, and two physical layers may share a race division.
var divisions=Enumerable.Range(1,13).Select(i=>new RaceDivision(0,(uint)(i+1),i*20-19,i==13?300:i*20)).ToArray();
Check(Enumerable.Range(1,300).All(r=>RaceDivision.FromRating(r,divisions)==divisions[Math.Min(12,(r-1)/20)]),
    "all normal rating divisions");
Check(RaceDivision.FromRating(0,divisions)==default && RaceDivision.FromRating(301,divisions)==default,
    "unknown rating has no inferred division");
var level220 = new RaceDivision(34,12,201,220);
var level240 = new RaceDivision(37,13,221,240);
var level300 = new RaceDivision(40,14,241,300);
Check(RaceDivision.FromRating(110,divisions) == new RaceDivision(0,7,101,120) &&
    RaceDivision.FromRating(120,divisions).RankId == 7 && RaceDivision.FromRating(121,divisions).RankId == 8,
    "a bird with 110 rating is in class 120 through rating 120");
Check(new RaceDivision(44,16,0,0).Key("A")!=new RaceDivision(47,16,0,0).Key("A"), "different challenges");
var trialFolder=Directory.CreateTempSubdirectory("SaucyTrial-");
var trialPath=Path.Combine(trialFolder.FullName,ChocoboRaceCofferTrial.FileName);
try
{
    File.WriteAllText(trialPath,"""{"Version":2,"Races":5,"Spots":[{"Territory":390,"DataId":2005040,"X":1,"Z":2,"JumpLeadAdd":1.5}]}""");
    ChocoboRaceCofferTrial.LogSink = _ => { };
    ChocoboRaceCofferTrial.Load(trialFolder.FullName);
    ChocoboRaceCofferTrial.BeginRace(390,true);
    float Lead() => ChocoboRaceCofferTrial.PanelJumpLead(true,390,2005040,1,2,5);
    Check(Lead()==5 && ChocoboRaceCofferTrial.Races==5, "preserve unclassified history without reusing it");
    ChocoboRaceCofferTrial.SetCourse(level220,"A");
    ChocoboRaceCofferTrial.RecordHit(390,2005040,1,2,3.6f,5,true);
    Check(Lead()>5 && ChocoboRaceCofferTrial.SpotCount==2, "learn within a single event");
    ChocoboRaceCofferTrial.EndRace(true);
    ChocoboRaceCofferTrial.Load(trialFolder.FullName);
    ChocoboRaceCofferTrial.BeginRace(390,true);
    Check(Lead()==5, "no carryover during identification");
    ChocoboRaceCofferTrial.SetCourse(level240,"A");
    Check(Lead()==5, "identical coordinates in different rating bands");
    ChocoboRaceCofferTrial.SetCourse(level300,"A");
    Check(Lead()==5, "do not borrow from lower divisions");
    ChocoboRaceCofferTrial.SetCourse(level220,"B");
    Check(Lead()==5, "different layer within a division");
    ChocoboRaceCofferTrial.SetCourse(level220,"A");
    Check(Lead()>5 && ChocoboRaceCofferTrial.SpotCount==2, "reload same division and layer");
    Check(!ChocoboRaceCofferTrial.CanSettle(77.69f,100) && !ChocoboRaceCofferTrial.CanSettle(4,1) &&
        ChocoboRaceCofferTrial.CanSettle(4,2) && ChocoboRaceCofferTrial.CanSettle(-1.6f,0), "require nearby pickup evidence");
    void Frame(float? gap,byte held=0)
    {
        ChocoboRaceCofferTrial.BeginFrame();
        if (gap is { } distance)
        {
            ChocoboRaceCofferTrial.Note(1,2005025,4,distance,14,20,40,"jump");
            ChocoboRaceCofferTrial.NoteChosen(1);
        }
        ChocoboRaceCofferTrial.FinishFrame(390,held,4,true);
    }
    Frame(77.69f);
    Frame(null);
    Frame(null);
    Check(ChocoboRaceCofferTrial.Describe(390,2005025,20,40)=="none","distant object not settled as a miss");
    Frame(80.46f);
    Frame(6.1f);
    Frame(4,9);
    Check(ChocoboRaceCofferTrial.Describe(390,2005025,20,40).Contains("jump=1.0/1.0"), "returned coffer counted once");
}
finally
{
    File.Delete(trialPath);
    File.Delete(trialPath+".bak");
    File.Delete(trialPath+".tmp");
    trialFolder.Delete();
}
var pace = new RacePace();
RacePace.Plan P(float p, float s, bool available=true, bool free=false, bool active=false, bool lathered=false)
{
    pace.Reset();
    return pace.Update(p,s,1000,free,lathered,active,false,available);
}
Check(!P(82,36.1f).Super && !P(81.6f,39.2f).Super, "logged early bursts");
Check(P(96.8f,12).Super && P(98.8f,4.8f).Super, "under 35 burst");
Check(!P(95,8).Super && !P(99,0).Super && !P(100,5).Super, "avoid starvation or late fire");
Check(!P(97,16,available:false).Super && !P(97,16,free:true).Super && !P(97,16,active:true).Super, "status gating");
Check(P(30,40,lathered:true).Brake && !P(98,1,lathered:true).Brake, "brake only under pressure");
Check(!P(float.NaN,50).Super && !P(0,100).Super, "bad telemetry");
pace.Reset();
pace.Update(70,30,0,false,false,false,false,true);
pace.Update(73,50,3000,false,false,false,false,true);
Check(pace.Current.NormalCost == 1, "restore is not negative consumption");
pace.Reset();
pace.Update(90,30,0,true,false,true,false,false,123);
pace.Update(92,24.6f,1400,true,false,true,false,false,123);
var learned=pace.BurstRate;
Check(learned<3.16 && learned>2.7, "learn observed burst");
pace.Reset();
pace.Update(95,18,0,false,false,false,false,true,123);
Check(pace.BurstRate==learned,"same track and bird");
pace.Update(95,18,0,false,false,false,false,true,123,course:level240.Key("B"));
Check(pace.BurstRate==3.16f, "isolate burst samples by course");
pace.Update(96,16,500,false,false,false,false,true,432);
Check(pace.BurstRate==3.16f,"do not leak between profiles");
pace.Update(97,16,1200,true,false,true,false,false,432);
pace.Update(99,8,2700,true,false,true,true,false,432);
Check(pace.BurstRate==3.16f,"trap does not poison sprint model");
// The start of the effect must be confirmed by the server, and retaining the
// buff flag cannot renew its duration. Two races must never share a tablet.
pace.Reset();
pace.UsedTablet(1000);
Check(!pace.Update(90,13,1050,false,false,false,false,true).Super, "pending tablet cannot fund a sprint");
Check(pace.Update(90.2f,12.5f,2575,true,false,false,false,true,tireless:true).Super, "combine tablet and sprint");
Check(pace.ProtectedDistance is > 7 and < 8, "subtract elapsed time from tablet");
Check(!pace.Update(91,12.5f,2800,false,false,false,false,true).Super && pace.ProtectedDistance==0,"buff ended early");
Check(!pace.Update(92,12.5f,3000,true,false,false,false,true,tireless:true).Super, "do not reuse expired item");
pace.Reset();
pace.UsedTablet(0);
Check(!pace.Update(59,54,3000,true,false,false,false,true,tireless:true).Super, "mid-course tablet cannot fund 41 percent");
Check(!pace.Update(91,16,9800,true,false,false,false,true,tireless:true).Super && pace.ProtectedDistance==0,"duration clamp");
Check(pace.Update(97,11,9900,true,false,false,false,true,tireless:true).Super, "funded even when protection is expiring");
pace.UsedTablet(10500);
pace.Reset();
Check(!pace.Update(90,12,11000,true,false,false,false,true,tireless:true).Super,"no tablet between races");
Check(!P(95,30,true,true).Super, "speed shoes do not stack");
Check(P(58,42,lathered:true) is { Brake:false } && P(78,24,lathered:true).Push, "do not brake to bank a burst");
Check(P(50,50).Push && P(9,92).Push && P(78,18,lathered:true) is {Push:false,Brake:false}, "sustain pace and coast before braking");
Check(P(87,11,lathered:true) is { Brake:false,Super:false }, "no hard braking at the finish");
// During a delayed final progress update only measured forward travel may
// bring the ability into budget. Frozen readings, jumps and warps cannot.
RacePace.Plan FinishTick(long t, float along, float stamina = 7.8f, bool bad = false, float progress = 96.9f) =>
    pace.Update(progress,stamina,t,false,false,false,bad,true,speed:14.8f,alongPercent:along);
pace.Reset();
Check(!FinishTick(1000,96.5f).Super && !FinishTick(2200,96.5f).Super, "no phantom progress");
var window = FinishTick(2600,98.15f);
Check(window.Super && pace.Spendable < 7.8f && pace.Spendable >= window.Cost, "delayed progress burst within adjusted budget");
Check(!FinishTick(2700,98.2f,4.0f).Super, "no overdraft on corrected distance");
Check(!FinishTick(2800,98.3f,bad:true).Super && pace.Travelled == 0, "disrupted final straight");
pace.Reset();
FinishTick(0,92);
Check(!FinishTick(200,98).Super && !FinishTick(1200,99).Super && pace.Travelled==0, "reject teleports");
pace.Reset();
FinishTick(0,93);
FinishTick(3500,96.5f);
FinishTick(3600,96.6f);
Check(!FinishTick(5400,98.6f).Super && pace.Travelled==0, "expired until the next visible tick");
Check(FinishTick(5500,98.7f,progress:98.5f).Super && pace.Travelled==0, "trust a fresh update");
Check(FinishTick(7200,100,progress:98.5f).Push && !FinishTick(7300,100,progress:100).Push, "drive until confirmed finish");
pace.Reset();
FinishTick(0,93);
Check(!FinishTick(1700,float.NaN).Super && !FinishTick(1800,95).Super, "missing course projection");
foreach (var hz in new[]{30,60,144})
{
    pace.Reset();
    RacePace.Plan Cruise(int frame, float v, float remaining=26.3f, bool bad=false, bool hot=false) =>
        pace.Update(52,remaining,frame*1000L/hz,false,hot,false,bad,true,speed:v);
    for (var i=0; i<hz; i++) Cruise(i,14.4f);
    Check(!pace.Recovering && !pace.Current.Push, "coast at full speed when behind budget");
    var firstPulse = -1;
    var pulseFrames = 0;
    for (var i=hz; i<5*hz; i++)
    {
        var result = Cruise(i,9.1f);
        if (!pace.Recovering) continue;
        if (firstPulse < 0) firstPulse = i;
        if (result.Push && !result.Brake) pulseFrames++;
    }
    Check(firstPulse>=hz && firstPulse<2*hz && pace.RecoveryCount==3 &&
        pulseFrames>hz && pulseFrames<2.1f*hz, $"bounded low-speed recovery at {hz} FPS");
    Check(!Cruise(5*hz,9.1f,2).Push && !pace.Recovering, "avoid exhausting last stamina");
    Check(!Cruise(6*hz,9.1f,10).Push && !pace.Recovering, "avoid recovery under extreme deficit");
    Check(!Cruise(7*hz,9.1f,bad:true).Push && !pace.Recovering, "suppress during heavy");
    Check(!Cruise(8*hz,9.1f,hot:true).Push && !pace.Recovering, "avoid driving when lathered");
    pace.Reset();
    Check(!Cruise(9*hz,9.1f).Push && pace.RecoveryCount==0, "reset speed reference between races");
}
// The countdown may arm the next input, but only the same active race can
// consume it. A fresh session, a long pause, or manual control wins.
var launch = new RaceStart();
Check(!launch.CanStart(123,100,true,true,false), "unarmed start");
launch.Prepare(123,100);
Check(!launch.CanStart(123,120,false,true,false), "never accelerate in countdown");
Check(!launch.CanStart(123,120,true,false,false) && !launch.CanStart(123,120,true,true,true), "wait for racers and respect manual input");
Check(!launch.CanStart(456,120,true,true,false) && !launch.CanStart(123,500,true,true,false), "different or stale countdown");
Check(launch.CanStart(123,125,true,true,false), "first racing input");
launch.Requested(125,true);
launch.Requested(150,false);
Check(!launch.CanStart(123,175,true,true,false) && launch.FirstInput && launch.RequestedAt==125, "one launch per race");

foreach (var hz in new[]{30,60,144})
{
    var gate = new RaceStart();
    var unlockedAt = 0L;
    for (var i=0;i<4*hz;i++)
    {
        var t = i*1000L/hz;
        var open = gate.CanSteer(t,t<3000?0:2,true,6,7,6.05f,1.7f,5);
        if (open && unlockedAt==0) unlockedAt=t;
    }
    Check(unlockedAt is >=3160 and <3200, $"stable opening lanes at {hz} FPS");
    Check(!gate.CanSteer(4000,2,true,3,7,3,1.7f,5), "discard a lane projection jump");
    Check(!gate.CanSteer(4100,2,false,3,7,3,.4f,5), "collapsed lanes");
    Check(!gate.CanSteer(4200,2,true,3,7,3,1.7f,0), "staggered lane endpoints");
    Check(!gate.CanSteer(4300,2,true,3,7,float.NaN,1.7f,7), "nonfinite lane");
    Check(!gate.CanSteer(4400,2,true,3,7,6,1.7f,7), "mismatched nearest lane");
    Check(!gate.CanSteer(4500,98,true,3,7,3,1.7f,7), "no early steering at finish");
}
var pack = new StartTraffic();
Check(!pack.Blocks(0,3,.2f) && !pack.Blocks(210,3.8f,.2f), "let faster starters pull away");
Check(pack.Blocks(420,3.05f,.3f) && pack.Blocks(450,2.9f,.25f), "closing on same-lane rival");
Check(!pack.Blocks(470,2.8f,1.6f) && !pack.Blocks(480,2.8f,.3f), "side lane is clear");
Check(pack.Blocks(700,2.8f,.3f) && !pack.Blocks(1400,2.6f,.3f), "close obstruction and sample expiry");
Check(!pack.Blocks(1600,0,.1f) && !pack.Blocks(1850,6,.3f), "overlapping slot cannot force a pass");
var startSpeed = new CourseSpeed();
startSpeed.Update(0,0,0);
Check(!startSpeed.Measured && Math.Abs(startSpeed.Update(100,.65f,0)-6.5f)<.01f && startSpeed.Measured,
    "initial planning speed is no evidence of a collision");
startSpeed.Update(1000,40,0);
Check(!startSpeed.Measured, "invalidate interrupted speed samples");
pace.Reset();
foreach (var (t,progress,stamina,speed) in new[]{(0,0f,100f,0f),(540,0f,100f,6.8f),(3040,2f,98.4f,11.6f),
    (6045,4.7f,95.7f,14.3f),(9044,7.8f,91.8f,14.1f)})
    Check(pace.Update(progress,stamina,t,false,false,false,false,true,speed:speed) is {Push:true,Brake:false,Super:false},
        "maintain ordinary acceleration through the opening");
var motion = new LateralMotion();
float prediction = 0;
for(var i=0; i<100; i++) prediction = motion.Predict(10*i,1+i/100f,1);
Check(prediction > 2.8f && prediction < 3.1f, "100 fps motion");
Check(motion.Predict(2400,6,1)==6, "expire stale motion");
foreach (var fps in new[]{30,60,100,144,240})
{
    var sensor = new CourseSpeed();
    var moving = new LateralMotion();
    for(var i=0;i<=fps;i++)
    {
        sensor.Update(i*1000L/fps, 6.4f*i/fps, 0);
        prediction = moving.Predict(i*1000L/fps,1+i/(float)fps,1);
    }
    Check(Math.Abs(sensor.Value-6.4f)<0.1f && Math.Abs(prediction-3)<0.08f, $"high fps stability {fps}");
    Check(sensor.Update(1800,200,8)==12, "position gap resets speed");
}
Target Mob(ulong id,float gap,float pos,bool jump=false) => new(id,Kind.Monster,gap,pos,pos,1.8f,1.1f,jump);
Target Box(ulong id,float gap,float pos,bool air=false) => new(id,Kind.Coffer,gap,pos,pos,1,4.2f,air);
Target Trap(ulong id,float gap,float pos) => new(id,Kind.Panel,gap,pos,pos,1.5f,5,true);
Plan Pick(float pos, List<Target> objects,bool holding=false, float speed=12) => Choose(objects,pos,0,speed,1.3f,0.26f,7,null,pos,holding);
Check(Pick(3,[Box(1,40,4)]).Pickup, "reachable coffer");
Check(!Pick(3,[Box(1,20,4)],true).Pickup, "blocked inventory");
Check(!Pick(0,[Box(1,6,7)]).Pickup, "physically unreachable");
Check(Pick(3,[Mob(1,34,3), Box(2,35,3)]).Aim is <=0.8f or >=5.2f, "do not chase box through monster");
Check(Pick(3,[Box(1,25,3),Mob(2,63,3)]).Pickup, "take pickup before distant dodge");
Check(Pick(3,[Trap(1,42,3),Trap(2,51,3)]).Aim is <1.5f or >4.5f,"red wall");
Check(Pick(7,[Mob(1,55.55f,4.01f),Mob(2,79.4f,7)]).Aim is not (>=2.2f and <=5.8f),"real nearer-monster geometry");
var rival = new Target(9,Kind.Rival,14,3,3,0.87f,0,false);
Check(Pick(3,[rival,Box(1,33,3)]).Risk==0, "rival soft cost");
Check(Pick(4,[Mob(1,33,2) with {Predicted=5f},Box(2,35,4)]).Aim is <=1.2f or >=6.6f,"swept enemy");
Check(!Mob(1,-1.3f,2).Passed && Mob(1,-2.3f,2).Passed, "clear the entire monster");
Check(Trap(1,3,2).Passed && Box(1,-0.8f,2).Passed, "leave spent triggers behind");
var alongside=Choose([Mob(1,-0.3f,2),Box(2,36,0)],4,0,13,1.3f,.26f,7,null,4,false);
Check(alongside.Aim>=2, "do not turn back through a nearby monster");
var curve=Choose([Mob(1,42,0)],5,0,12,1.3f,.26f,7,null,5,false,inside:7);
Check(curve.Aim>5, "prefer a clear inside line");
var unsafeCurve=Choose([Mob(1,40,6)],3,0,12,1.3f,.26f,7,null,3,false,inside:7);
Check(unsafeCurve.Aim < 4, "do not buy a shortcut through a monster");
Check(Choose([Mob(1,80,0)],7,0,12,1.3f,.26f,7,null,7,false,inside:0).Aim==7, "avoid crossing the entire track for a bend");
var pickupLine = Choose([Box(1,34,6.78f),Mob(2,69,6.78f)],6.87f,0,12,1.3f,.26f,7,7,6.87f,false,inside:5);
Check(pickupLine.Pickup && Math.Abs(pickupLine.Aim-6.78f)<.4f, "stay aligned with a coffer on a bend");
var side = Pick(4,[Box(1,35,3.48f),Mob(2,35,1.84f)]);
Check(side.Pickup && side.Aim>4.05f && side.Aim<4.4f, "collect from the clear side of a stationary monster");
var crowd = Choose([rival,rival with {Id=10},rival with {Id=11},Box(1,36,3)],3,0,12,1.3f,.26f,7,null,3,false);
Check(crowd.Pickup && crowd.Aim==3, "one soft passing cost across overlapping rivals");
Check(Pick(4,[Box(1,33,4),Mob(2,32,4)]).Risk<1, "reject a coffer inside a nearby monster");
Check(Math.Abs(PanelJumpLead(9,5,6.16f)+5-7.2f)<.01f, "limit early takeoff at low speed");
Check(PanelJumpLead(6,7,5)>.4f && PanelJumpLead(24,5,12)==12, "respect the edge and existing faster timing");
Check(SamePanelRow(10,10.3f,11) && !SamePanelRow(10,18,11), "same row only");
var red = Trap(1,14,1.8f) with {Width=3.5f};
var pair = red with {Id=2,Gap=14.2f,Lane=5.2f,Predicted=5.2f};
Check(Pick(3.5f,[red,pair]).Risk<20, "one jump across a full row");
Check(Choose([red with { TakeoffSent=true },pair with { TakeoffSent=true }],3.5f,0,12,1.3f,.26f,7,null,3.5f,false,.7f).Risk<12, "no emergency turn after a shared jump");
var leads = new Dictionary<ulong,float>{{1,6},{2,7},{3,10}};
ulong Jump(List<Target> o, params ulong[] done) => JumpTarget(o,3,0,3,12,1.3f,.2f,false,leads,[..done]);
Check(Jump([Trap(1,3,3),Mob(2,7,3,true)])==2, "passed panel cannot hide monster");
Check(Jump([Trap(1,8,3),Mob(2,7,3,true)],1)==2,"no repeat of same panel");
Check(Jump([Box(3,8,3,true),Trap(1,10,3)])==1, "hazard beats an airborne coffer");
Check(Jump([Box(3,8,3,true),Trap(1,16,3)])==0, "reserve jump");
Check(Jump([Box(3,8,3,true)])==3 && Jump([Box(3,8,3,true)],3)==0, "jump once for suspended chest");
Check(Jump([Mob(1,5,3),Mob(2,7,3,true)])==2, "unjumpable cannot mask jump");
var random = new Random(1234);
for (var k=0; k<2000; k++)
{
    var start = random.NextSingle()*7;
    var items = Enumerable.Range(1,6).Select(i=>i%2==0?Mob((ulong)i,i*9,random.NextSingle()*7):Box((ulong)i,i*9,random.NextSingle()*7)).ToList();
    var plan=Pick(start,items,speed:5+random.NextSingle()*20);
    Check(float.IsFinite(plan.Score) && plan.Aim is >=0 and <=7 && plan.Risk>=0,"bounded path");
}
Console.WriteLine($"All {checks} checks passed, including 2000 generated scenes.");
if (args.Length != 0) Replay(args[0]);

void Replay(string file)
{
    int count = 0, oldEligible = 0, firstNew = 0, below35 = 0, noChance = 0, priorBurst = 0;
    int windows = 0, aligned = 0, approached = 0;
    foreach (var group in File.ReadLines(file).GroupBy(s => s.Split(',')[0]))
    {
        pace.Reset();
        count++;
        bool oldSeen=false,newSeen=false,wasActive=false;
        foreach(var line in group)
        {
            var d=line.Split(',');
            var ms=long.Parse(d[1]);
            var progress=float.Parse(d[2]);
            var stamina=float.Parse(d[3]);
            var burst=d[4]=="1";
            if(burst){wasActive=true;break;}
            var pick=pace.Update(progress,stamina,ms,d[5]=="1",false,burst,false,true);
            if(!oldSeen && progress>80 && stamina>=35 && stamina>=108-progress) { oldSeen=true; oldEligible++; }
            if(!newSeen && pick.Super)
            {
                newSeen=true;
                firstNew++;
                if (stamina<35) below35++;
                if(stamina<pick.Cost || progress>=100) throw new Exception("unfunded sprint");
            }
        }
        if(!newSeen){if(wasActive)priorBurst++;else noChance++;}
    }
    Console.WriteLine($"Logged races={count} old trigger windows={oldEligible} new={firstNew} below35={below35} no observed window={noChance} already active={priorBurst}");
    var tablets=Path.ChangeExtension(file,"tablets");
    if (File.Exists(tablets))
    {
        // Anonymous input is episode, milliseconds relative to use, progress, stamina.
        // t=0 marks use. Positive times include only samples from the confirmed buff.
        foreach (var group in File.ReadLines(tablets).GroupBy(l=>l.Split(',')[0]))
        {
            pace.Reset();
            var fired=false;
            foreach (var row in group)
            {
                var f=row.Split(',');
                var offset=long.Parse(f[1]);
                var nowMs=20000+offset;
                if (offset==0) { pace.UsedTablet(nowMs);continue; }
                var p=float.Parse(f[2]); var s=float.Parse(f[3]);
                var plan=pace.Update(p,s,nowMs,offset>0,false,false,false,true,tireless:offset>0);
                if (!plan.Super || offset<0) continue;
                if (plan.Cost>s || p<70) throw new Exception("early or unfunded tablet sprint");
                Console.WriteLine($"Tablet {group.Key} eligible at {p:F1}, stamina={s:F1} required={plan.Cost:F1}");
                fired=true;
                break;
            }
            if (!fired) Console.WriteLine($"Tablet {group.Key} no eligible sample");
        }
    }
    var path=Path.ChangeExtension(file,"routes");
    if (!File.Exists(path)) return;
    foreach(var line in File.ReadLines(path))
    {
        var d=line.Split(',').Select(float.Parse).ToArray();
        var b=Box(1,d[0],d[1],d[4]==1);
        var plan=Pick(d[2],[b],speed:d[3]);
        windows++;
        if(plan.Pickup) aligned++;
        // Probe candidate acceptance at 200ms intervals without simulating steering, rivals,
        // status effects or jumps. This is a field-of-view check, not a pickup prediction.
        var approach = plan.Pickup;
        for (float gap = b.Gap; !approach && gap >= 2; gap -= 0.2f * Math.Max(d[3], 5))
            approach = Pick(d[2],[b with { Gap=gap }],speed:d[3]).Pickup;
        if (approach) approached++;
    }
    Console.WriteLine($"Isolated coffer sightings={windows} selected at first sight={aligned} selected during approach={approached} (geometry only, not pickups)");
    path=Path.ChangeExtension(file,"mobs");
    if (!File.Exists(path)) return;
    var pairs=new List<(double oldError,double newError)>();
    foreach (var lines in File.ReadLines(path).GroupBy(s=>s.Split(',')[0]))
    {
        // Compare the prediction at the first usable motion sample to the track position at gap=0.
        // Interpolate only over adjacent observations, never extrapolate a missing crossing.
        var obs=lines.Select(l=>l.Split(',').Select(float.Parse).ToArray()).ToList();
        var crossing=obs.FindIndex(x=>x[2]<=0);
        if (crossing<2 || obs[crossing][1]-obs[crossing-1][1]>250) continue;
        var before=obs[crossing-1];
        var after=obs[crossing];
        var actual=before[3]+(after[3]-before[3])*before[2]/(before[2]-after[2]);
        var tracker=new LateralMotion();
        for(var k=0;k<crossing;k++)
        {
            var a=obs[k];
            var projected=Math.Clamp(tracker.Predict((long)a[1],a[3],a[2]/Math.Max(5,a[5])),0,7);
            if (a[1]<90 || a[2]<1) continue;
            pairs.Add((Math.Abs(actual-Math.Clamp(a[4],0,7)),Math.Abs(actual-projected)));
            break;
        }
    }
    Console.WriteLine($"Matched monster passes={pairs.Count} mean absolute lane error old={pairs.Average(x=>x.oldError):F4} new={pairs.Average(x=>x.newError):F4} improved={pairs.Count(x=>x.newError+0.01<x.oldError)} worse={pairs.Count(x=>x.oldError+0.01<x.newError)}");
    if (pairs.Any(x=>!double.IsFinite(x.newError))) throw new Exception("nonfinite prediction");
}
