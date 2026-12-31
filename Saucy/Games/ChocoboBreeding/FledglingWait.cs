using System;
using System.Collections.Generic;
using System.Linq;

namespace Saucy.ChocoboBreeding;

// One receipt owns at most one GATE run. Stopping the runner must not restart it on the next poll.
internal sealed class FledglingWait(BreedingStep step)
{
    public BreedingStep Step { get; } = step;
    public bool? Started { get; private set; }

    public bool Ready(DateTime now) => now >= Step.At;

    public long SecondsAvailable(long untilEvent, DateTime now) =>
        Math.Min(untilEvent, Math.Max(0L, (long)(Step.At - now).TotalSeconds));

    public void TryStart(bool enabled, DateTime now, Func<FledglingWait, bool> start)
    {
        if (!enabled || Started.HasValue || Step.Kind != BreedingStepKind.Wait || Ready(now)) return;
        Started = start(this);
    }

    // Re-read the proof after a duty or a bag sort before allowing the planner to spend again.
    public bool Matches(BreedingStep next, IEnumerable<BreedingForm> forms) =>
        next.Kind is BreedingStepKind.Wait or BreedingStepKind.Collect && next.FormId == Step.FormId &&
        (next.Kind != BreedingStepKind.Wait || next.At == Step.At) &&
        forms.Where(f => f.Kind == FormKind.Proof).Take(2).ToArray() is [var proof] &&
        proof.ItemId == Step.FormId && proof.ReadyAt == Step.At;
}
