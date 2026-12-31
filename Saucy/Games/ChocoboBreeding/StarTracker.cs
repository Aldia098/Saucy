using System;
using System.Collections.Generic;
using System.Linq;

namespace Saucy.ChocoboBreeding;

// Observes inventory transitions independently of the runner. Nothing here can
// confirm a prompt, consume a certificate, advance a step or resume a stopped run.
internal static class StarTracker
{
    private sealed record Observation(ulong Owner, BreedingStepKind Kind, long Started,
        BreedingForm? Form = null, IReadOnlyList<BreedingForm>? Before = null, double? Forecast = null);

    private static Observation? submitted;
    private static Observation? watch;
    private static long nextRead;

    public static IReadOnlyList<BreedingStarRecord> History =>
        C.ChocoboRacing.StarHistory.TryGetValue(Svc.PlayerState.ContentId, out var records) ? records : [];

    // Watch collection even for receipts from older versions. The foal's genes
    // become available when the registration form arrives, regardless of origin.
    public static void Begin(BreedingStep step)
    {
        submitted = null;
        watch = null;
        if (step.Kind is not (BreedingStepKind.Collect or BreedingStepKind.Register)) return;
        var owner = Svc.PlayerState.ContentId;
        if (owner == 0 || !RaceChocobo.AreBagsLoaded) return;
        var forms = RaceChocobo.GetForms();
        if (step.Kind == BreedingStepKind.Collect)
        {
            var receipts = forms.Where(f => f.Kind == FormKind.Proof).Take(2).ToArray();
            if (receipts.Length == 1 && receipts[0].ItemId == step.FormId)
                watch = new(owner, step.Kind, Environment.TickCount64, receipts[0], forms);
            return;
        }

        var children = forms.Where(f => f.ItemId == step.FormId && f.Kind == FormKind.Fledgling).ToArray();
        var child = step.Selected ?? (children.Length == 1 ? children[0] : null);
        if (child == null || StarOdds.ForChild(History, child) is not { } match ||
            children.Count(f => StarOdds.ForChild(History, f) == match) != 1) return;
        watch = new(owner, step.Kind, Environment.TickCount64, child);
    }

    // Use the submitted slots, including slot zero. Older manual plans can have
    // several potential parents with the same item ID.
    public static void Submitted(BreedingStep step, uint parentSlot, uint mateSlot)
    {
        submitted = null;
        var owner = Svc.PlayerState.ContentId;
        if (owner == 0 || parentSlot == mateSlot || !RaceChocobo.AreBagsLoaded) return;
        var forms = RaceChocobo.GetForms();
        if (forms.Any(f => f.Kind == FormKind.Proof)) return;
        var a = forms.FirstOrDefault(f => f.SlotKey == parentSlot && f.ItemId == step.FormId);
        var b = forms.FirstOrDefault(f => f.SlotKey == mateSlot && f.ItemId == step.MateId);
        if (a == null || b == null || StarOdds.Cover(a, b) is not { } chance) return;
        submitted = new(owner, BreedingStepKind.Cover, Environment.TickCount64, Forecast: chance);
    }

    public static void ConfirmCover()
    {
        if (submitted is { } snapshot && snapshot.Owner == Svc.PlayerState.ContentId)
            watch = snapshot with { Started = Environment.TickCount64 };
        submitted = null;
    }

    public static void Tick()
    {
        if (watch is not { } w) return;
        var now = Environment.TickCount64;
        if (!Svc.ClientState.IsLoggedIn || w.Owner != Svc.PlayerState.ContentId ||
            now - w.Started > (w.Kind == BreedingStepKind.Cover ? 30000 : 300000) ||
            (!StableErrand.IsRunning && now - w.Started > 30000))
        {
            watch = null;
            return;
        }
        if (now < nextRead || !RaceChocobo.AreBagsLoaded) return;
        nextRead = now + 200;

        try
        {
            var forms = RaceChocobo.GetForms();
            var byOwner = C.ChocoboRacing.StarHistory;
            var records = byOwner.GetValueOrDefault(w.Owner) ?? [];
            switch (w.Kind)
            {
                case BreedingStepKind.Cover:
                    var receipts = forms.Where(f => f.Kind == FormKind.Proof).Take(2).ToArray();
                    if (receipts.Length != 1 || receipts[0].ReadyAt <= DateTime.Now ||
                        receipts[0].ReadyAt > DateTime.Now.AddHours(1)) return;
                    if (StarOdds.Remember(records, receipts[0], w.Forecast) == null) return;
                    break;
                case BreedingStepKind.Collect:
                    if (forms.Any(f => f.Kind == FormKind.Proof) ||
                        StarOdds.NewFoal(w.Before!, forms) is not { } foal || !StarOdds.Collected(records, w.Form!, foal)) return;
                    break;
                case BreedingStepKind.Register:
                    if (RaceChocobo.ReadAdult() is not { ActualMask: >= 0 } own ||
                        !GoalPlanner.MatchesBird(w.Form!, own.Stock, new(0)) ||
                        StarOdds.ForChild(records, w.Form!) is not { } record ||
                        forms.Any(f => StarOdds.ForChild(records, f) == record)) return;
                    record.FullStats = StarOdds.FullCount(own.ActualMask);
                    record.FoalKey = "";
                    break;
                default:
                    return;
            }

            watch = null;
            byOwner[w.Owner] = records;
            C.Save();
        }
        catch (Exception ex)
        {
            watch = null;
            Svc.Log.Warning(ex, "[ChocoboBreeding] Could not save the star forecast");
        }
    }
}
