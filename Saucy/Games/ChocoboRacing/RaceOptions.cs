using System;

namespace Saucy.ChocoboRacing;

// Keep the existing saved flags. Reading a choice must never rewrite the user's preferences.
internal enum RaceGoal { Finishes, Wins, Rank40 }
internal enum SprintChoice { Automatic, Early, Disabled }

internal static class RaceOptions
{
    internal static RaceGoal Goal(ChocoboRacingSettings cfg) =>
        cfg.StopAtRank40 ? RaceGoal.Rank40 : cfg.WinsOnly ? RaceGoal.Wins : RaceGoal.Finishes;

    internal static void SetGoal(ChocoboRacingSettings cfg, RaceGoal goal)
    {
        cfg.StopAtRank40 = goal == RaceGoal.Rank40;
        if (!cfg.StopAtRank40) cfg.WinsOnly = goal == RaceGoal.Wins;
    }

    // Grade training requires a rewarded race. Use the same choice for the queue and its preview.
    internal static ChocoboRaceRoulette Track(ChocoboRaceRoulette selected, int rankGoal) =>
        rankGoal > 0 && selected >= ChocoboRaceRoulette.SagoliiRoadNpc ? ChocoboRaceRoulette.Random : selected;

    internal static SprintChoice Sprint(ChocoboRacingSettings cfg, uint ability) =>
        cfg.ExcludedAbilities.Contains(ability) ? SprintChoice.Disabled :
            cfg.SuperSprintAtStart ? SprintChoice.Early : SprintChoice.Automatic;

    internal static void SetSprint(ChocoboRacingSettings cfg, uint ability, SprintChoice choice)
    {
        cfg.ExcludedAbilities.RemoveAll(id => id == ability);
        if (choice == SprintChoice.Disabled) cfg.ExcludedAbilities.Add(ability);
        else cfg.SuperSprintAtStart = choice == SprintChoice.Early;
    }
}

internal readonly record struct RaceReading(int Place, float Progress, float Stamina, bool Finished)
{
    internal static RaceReading? From(int place, float progress, float stamina, bool finished)
    {
        if (place is < 1 or > 8 || !float.IsFinite(progress) || !float.IsFinite(stamina)) return null;
        return new(place, finished ? 100 : Math.Clamp(progress, 0, 100), Math.Clamp(stamina, 0, 100), finished);
    }
}
