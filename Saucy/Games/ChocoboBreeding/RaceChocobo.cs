using Dalamud.Game.ClientState.Conditions;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Saucy.IPC;
using Saucy.Resources.Games;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Saucy.ChocoboBreeding;

internal static unsafe class RaceChocobo
{
    private const uint DressageType = 14;
    public const uint DressageManual = 9897; // Dressage III
    public const uint LetheWater = 9899;
    private const uint CoveringQuest = 66112;
    private const byte FeedCategory = 5;
    private const byte BestFeedGrade = 3;
    public const uint FirstForm = 9561; // Fledgling Chocobo Registration G1-M

    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private static List<BreedingForm> forms = [];

    private const string RequestThrottle = "Saucy.ChocoboBreeding.Request";

    private static RaceChocoboManager* Manager => RaceChocoboManager.Instance();

    private static Dictionary<uint, RacingChocoboItem> FormRows =>
        field ??= Svc.Data.GetExcelSheet<RacingChocoboItem>()
            .Where(row => row.Item.RowId != 0 && row.Category is >= (byte)FormKind.Proof and <= (byte)FormKind.Permission)
            .ToDictionary(row => row.Item.RowId);

    public static bool IsLoaded => Manager != null && Manager->State == RaceChocoboManager.RaceChocoboState.Loaded;

    public static bool CanRequest => Svc.PlayerState.IsLoaded && !Svc.Condition[ConditionFlag.BoundByDuty56];

    public static (int Rank, int Experience) Progress => IsLoaded ? (Manager->Rank, Manager->ExperienceCurrent) : default;

    public static byte LearnedAbility => IsLoaded ? Manager->AbilityLearned : (byte)0;

    public static bool HasLearnedDressage => AbilityType(LearnedAbility) == DressageType;

    public static string ManualAbilityName(uint manual) =>
        AbilityName(Svc.Data.GetExcelSheet<RacingChocoboItem>().FirstOrDefault(row => row.Item.RowId == manual).Unknown0);

    public static bool TryFindSlot(uint item, out InventoryType bag, out int slot)
    {
        foreach (var candidate in Bags)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(candidate);
            for (var i = 0; container != null && i < container->Size; i++)
            {
                var entry = container->GetInventorySlot(i);
                if (entry != null && entry->GetBaseItemId() == item)
                {
                    bag = candidate;
                    slot = i;
                    return true;
                }
            }
        }

        bag = default;
        slot = -1;
        return false;
    }

    public static bool TryFindSlotKey(uint form, out uint key)
    {
        foreach (var bag in Bags)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(bag);
            for (var i = 0; container != null && i < container->Size; i++)
            {
                var entry = container->GetInventorySlot(i);
                if (entry != null && entry->GetBaseItemId() == form && entry->GetCondition() > 0)
                {
                    key = ((uint)bag << 16) | (uint)i;
                    return true;
                }
            }
        }

        key = 0;
        return false;
    }

    // Permissions of one grade share an item id, so the gene-picked copy is found by its slot.
    public static bool TryFindSlotKey(uint form, uint wantedKey, out uint key)
    {
        var container = wantedKey == 0 ? null : InventoryManager.Instance()->GetInventoryContainer((InventoryType)(wantedKey >> 16));
        var entry = container == null ? null : container->GetInventorySlot((int)(wantedKey & 0xFFFF));
        if (entry != null && entry->GetBaseItemId() == form && entry->GetCondition() > 0)
        {
            key = wantedKey;
            return true;
        }

        return TryFindSlotKey(form, out key);
    }

    public static bool IsFemaleForm(uint form) => FormRows.TryGetValue(form, out var row) && IsFemale(row);

    public static int CoveringFee(uint form, uint mate) => FeeAt(Math.Max(Pedigree(FormRows[form]), Pedigree(FormRows[mate])));

    public static int FeeAt(int pedigree) => Svc.Data.GetExcelSheet<RacingChocoboGrade>().GetRow((uint)pedigree).Unknown0;

    public static uint FeedId(int stat) => FeedIds[stat];

    private static uint[] FeedIds =>
        field ??= [.. Enumerable.Range(0, 5).Select(stat => Svc.Data.GetExcelSheet<RacingChocoboItem>()
            .First(row => row.Category == FeedCategory && row.Unknown0 == stat && row.Unknown1 == BestFeedGrade).Item.RowId)];

    public static int Sessions => IsLoaded ? Manager->SessionsAvailable : 0;

    public static int[] StatPercents =>
        IsLoaded ? [Manager->MaximumSpeed, Manager->Acceleration, Manager->Endurance, Manager->Stamina, Manager->Cunning] : [100, 100, 100, 100, 100];

    private static readonly int[] RecommendedStats = [0, 1, 2, 3, 4];

    public static IReadOnlyCollection<int> TrainedStats => C.ChocoboRacing.AutoTrain == false ? [] :
        C.ChocoboRacing.TrainRecommendedStats || C.ChocoboRacing.AutoTrain == true && C.ChocoboRacing.TrainedStats.Count == 0
            ? RecommendedStats : C.ChocoboRacing.TrainedStats;

    public static int[] TrainingPlan =>
        ChocoboBreedingPlan.PlanTraining(StatPercents, TrainedStats, IsLoaded ? Manager->SessionsAvailable : 0);

    public static int NextTrainedStat =>
        TrainingPlan.Sum() > 0 ? ChocoboBreedingPlan.NextTrainedStat(StatPercents, TrainedStats) : -1;

    public static bool AreBagsLoaded =>
        InventoryManager.Instance() != null && Bags.All(bag => InventoryManager.Instance()->GetInventoryContainer(bag) is var container && container != null && container->IsLoaded);

    public static int BestPedigree =>
        GetOwn()?.Pedigree ?? GetForms().Where(form => form.Kind is FormKind.Retired or FormKind.Fledgling).Select(form => form.Pedigree).DefaultIfEmpty().Max();

    // Asking only once left the GATE runner stuck for good when the game's reply never came.
    public static void RequestIfMissing()
    {
        if (!IsLoaded && EzThrottler.Check(RequestThrottle))
        {
            Request();
        }
    }

    public static void Request()
    {
        if (Manager != null && CanRequest)
        {
            EzThrottler.Throttle(RequestThrottle, 10000, true);
            Manager->RequestParameters();
        }
    }

    public static List<BreedingStep> GetSteps() => ChocoboBreedingPlan.GetSteps(GetOwn(), GetForms(), DateTime.Now, CanCover, C.ChocoboRacing.PermissionsPerPedigree);

    public static bool CanCover => QuestManager.IsQuestComplete(CoveringQuest);

    public static bool TryStartCoveringQuest() => QuestionableTriad.TryStartSingleQuest(CoveringQuest);

    public static string Describe(BreedingStep step) => step.Kind switch
    {
        BreedingStepKind.BuyFirstForm => Loc.Format(GamesStrings.BuyXFromTheFeathertrader, ItemName(FirstForm)),
        BreedingStepKind.Register => Loc.Format(GamesStrings.RegisterXWithTheRaceChocoboTrainer, ItemName(step.FormId)),
        BreedingStepKind.Wait => DescribeWait(step.At),
        BreedingStepKind.Collect => GamesStrings.CollectYourFledglingFromKatering,
        BreedingStepKind.UnlockCovering => UnlockCoveringText,
        BreedingStepKind.BuyPermission => Loc.Format(GamesStrings.BuyXFromTheTackAndFeedTraderToBreedWithY,
            ItemName(PermissionId(step.Number, step.Female)), ItemName(step.FormId)),
        BreedingStepKind.Cover => Loc.Format(GamesStrings.TakeXAndYToKateringForAPedigreeZChocobo,
            ItemName(step.FormId), ItemName(step.MateId), step.Number),
        BreedingStepKind.UnlearnAbility => Loc.Format(GamesStrings.HaveTheRaceChocoboTrainerRemoveXWithY,
            AbilityName((byte)step.Number), ItemName(LetheWater)),
        BreedingStepKind.TeachDressage => Loc.Format(GamesStrings.TeachXForMoreRaceEXP, ItemName(DressageManual)),
        BreedingStepKind.Race => Loc.Format(GamesStrings.RaceUntilRankX, step.Number),
        BreedingStepKind.Train => Loc.Format(GamesStrings.UseYourXTrainingSessionsWithGrade3Feed, step.Number),
        BreedingStepKind.Retire => GamesStrings.RetireYourChocoboAtTheRaceChocoboTrainer,
        BreedingStepKind.PraiseDressage => GamesStrings.PraiseDressageWhenYouRetireIt,
        _ => GamesStrings.YourPedigree9ChocoboIsFullyRaised
    };

    public static IReadOnlyList<BreedingForm> GetForms()
    {
        if (EzThrottler.Throttle("Saucy.ChocoboBreeding.Forms"))
        {
            forms = ReadForms();
        }

        return forms;
    }

    public static void RefreshForms() => forms = ReadForms();

    public static string UnlockCoveringText =>
        Loc.Format(GamesStrings.CompleteTheQuestXToUnlockCovering, Svc.Data.GetExcelSheet<Quest>().GetRow(CoveringQuest).Name.ToString());

    public static string ItemName(uint itemId) => Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ToString() ?? itemId.ToString();

    public static string AbilityName(byte ability) =>
        ability != 0 && Svc.Data.GetExcelSheet<ChocoboRaceAbility>().GetRowOrDefault(ability) is { } row ? row.Name.ToString() : "-";

    public static string FormatDate(DateTime date) => date.ToString("g", CultureInfo.CurrentCulture);

    private static string DescribeWait(DateTime at)
    {
        var minutes = Math.Max(0, (int)Math.Ceiling((at - DateTime.Now).TotalMinutes));
        return Loc.Format(GamesStrings.YourFledglingIsReadyOnX, minutes / 60, minutes % 60,
            at.ToString("d", CultureInfo.CurrentCulture), at.ToString("t", CultureInfo.CurrentCulture));
    }

    private static OwnChocobo? GetOwn()
    {
        if (!IsLoaded || Manager->Rank == 0)
        {
            return null;
        }

        var learned = Manager->AbilityLearned;
        var learnedDressage = AbilityType(learned) == DressageType;
        var needsDressage = !learnedDressage && AbilityType(Manager->AbilityHereditary) != DressageType;
        return new(Manager->Rank, Manager->GetPedigreeLevel(), Manager->SessionsAvailable, needsDressage, learnedDressage,
            needsDressage ? learned : (byte)0);
    }

    private static uint AbilityType(byte ability) =>
        Svc.Data.GetExcelSheet<ChocoboRaceAbility>().GetRowOrDefault(ability)?.ChocoboRaceAbilityType.RowId ?? 0;

    public static uint PermissionId(int pedigree, bool female) =>
        FormRows.Values.FirstOrDefault(row => row.Category == (byte)FormKind.Permission && IsFemale(row) == female && Pedigree(row) == pedigree).Item.RowId;

    private static bool IsFemale(RacingChocoboItem row) => row.Unknown0 == 1;

    private static int Pedigree(RacingChocoboItem row) => row.Unknown1;

    private static List<BreedingForm> ReadForms()
    {
        var result = new List<BreedingForm>();
        var inventory = InventoryManager.Instance();
        if (inventory == null)
        {
            return result;
        }

        foreach (var bag in Bags)
        {
            var container = inventory->GetInventoryContainer(bag);
            if (container == null || !container->IsLoaded)
            {
                continue;
            }

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && FormRows.TryGetValue(slot->GetBaseItemId(), out var row))
                {
                    result.Add(ReadForm(slot, row) with { SlotKey = ((uint)bag << 16) | (uint)i });
                }
            }
        }

        return result;
    }

    public static bool HasSpace(int required = 1)
    {
        if (!AreBagsLoaded || required < 0) return false;
        if (required == 0) return true;
        foreach (var bag in Bags)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(bag);
            for (var slot = 0; slot < container->Size; slot++)
            {
                var entry = container->GetInventorySlot(slot);
                if (entry != null && entry->GetBaseItemId() == 0 && --required == 0) return true;
            }
        }
        return false;
    }

    // Zero is a valid key (the first slot of bag 1). Never fall back to any same-ID item.
    public static bool CheckSlot(BreedingForm wanted)
    {
        if (!AreBagsLoaded || !FormRows.TryGetValue(wanted.ItemId, out var row)) return false;
        var bag = (InventoryType)(wanted.SlotKey >> 16);
        if (!Bags.Contains(bag)) return false;
        var container = InventoryManager.Instance()->GetInventoryContainer(bag);
        var index = (int)(wanted.SlotKey & 0xFFFF);
        if (index >= container->Size) return false;
        var slot = container->GetInventorySlot(index);
        return slot != null && slot->GetBaseItemId() == wanted.ItemId &&
            GoalPlanner.Same(wanted, ReadForm(slot, row) with { SlotKey = wanted.SlotKey });
    }

    public static bool TryResolve(uint id, uint legacyKey, BreedingForm? wanted, out uint key)
    {
        if (wanted == null) return TryFindSlotKey(id, legacyKey, out key);
        key = wanted.SlotKey;
        return wanted.ItemId == id && CheckSlot(wanted);
    }

    public static bool TrySelectRegistration(uint itemId, BreedingForm? form, out InventoryType bag, out int slot)
    {
        if (form == null) return TryFindSlot(itemId, out bag, out slot);
        bag = (InventoryType)(form.SlotKey >> 16);
        slot = (int)(form.SlotKey & 0xFFFF);
        return form.Kind == FormKind.Fledgling && form.ItemId == itemId && CheckSlot(form);
    }

    public static GoalPlanner.Adult? ReadAdult()
    {
        if (!IsLoaded || Manager->Rank == 0) return null;
        var m = Manager;
        RaceChocoboAttributeValues actual;
        m->GetAttributesStars(&actual);
        var mask = 0;
        for (var i = 0; i < 5; i++)
        {
            if (actual.Values[i] > 3) { mask = -1; break; }
            if (actual.Values[i] == 3) mask |= 1 << i;
        }
        var stock = new BreedingForm(0, FormKind.Retired, m->IsFemale, m->GetPedigreeLevel(), 10,
            m->AbilityHereditary, SireStars: Stars(m->FatherParameters), DamStars: Stars(m->MotherParameters),
            SlotKey: uint.MaxValue, Colour: ValidColour(m->Color),
            Identity: ((uint)(ushort)m->NameFirst << 16) | (ushort)m->NameLast);
        return new(stock, m->Rank, mask);
    }

    // The original chocobo palette runs from Snow White to Regal Purple.
    // Later equipment dyes also have valid names and RGB values in Stain.
    public static IReadOnlyList<Stain> FeatherColours =>
        field ??= Svc.Data.GetExcelSheet<Stain>()
            .Where(row => row.RowId is >= 1 and <= 85 && !string.IsNullOrWhiteSpace(FeatherName(row)))
            .ToArray();

    // Chocobo labels (Addon 6524, 8364) use Stain column 5, e.g. 陆行鸟黄 for 36.
    public static string FeatherName(Stain row) =>
        row.InlineName.IsEmpty ? row.Name.ToString() : row.InlineName.ToString();

    private static HashSet<byte> FeatherColourIds =>
        field ??= FeatherColours.Select(row => (byte)row.RowId).ToHashSet();

    private static byte ValidColour(byte stain) => FeatherColourIds.Contains(stain) ? stain : (byte)0;

    private static BreedingForm ReadForm(InventoryItem* slot, RacingChocoboItem row)
    {
        var kind = (FormKind)row.Category;
        if (kind == FormKind.Proof)
        {
            var readyAt = DateTimeOffset.FromUnixTimeSeconds(((long)Packed(slot, 0) << 16) | Packed(slot, 1)).LocalDateTime;
            return new(row.Item.RowId, kind, false, 0, 0, ReadyAt: readyAt);
        }

        return new(row.Item.RowId, kind, IsFemale(row), Pedigree(row), kind == FormKind.Fledgling ? 0 : kind == FormKind.Permission ? Math.Min(1, (int)slot->GetCondition()) : slot->GetCondition(),
            (byte)Packed(slot, 4), SireStars: Stars(Packed(slot, 2)), DamStars: Stars(Packed(slot, 3)),
            Colour: ValidColour(slot->GetStain(0)), Identity: ((uint)Packed(slot, 0) << 16) | Packed(slot, 1));
    }

    private static ushort Packed(InventoryItem* slot, byte index) =>
        (ushort)((slot->GetMateriaId(index) << 4) | (slot->GetMateriaGrade(index) & 0xF));

    private static int[] Stars(ushort packed) => [.. Enumerable.Range(0, 5).Select(i => ((packed >> (i * 2)) & 3) + 1)];
}
