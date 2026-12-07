using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using Modelib.Adapters.SpireNet;

namespace SpireHost.Driver;

/// <summary>Public win history (GLOBAL 44-48), derived from RunState.MapPointHistory.</summary>
public sealed class EpisodeCounters
{
    public long CombatsWon;
    public int ElitesWon;
    public int BossesWon;
    public int LastWonRoomType = -1;
    public int LastWonTotalFloor = -1;
}

/// <summary>
/// Minimal live-client RunContext surface required by the unmodified vendored SpireHost ObsEncoder.
/// Single-seat only; strictly read-only.
/// </summary>
public sealed class RunContext
{
    public RunContext(RunState run, EpisodeCounters counters, RunManager? runManager = null, DrawPileKnowledge? sharedDrawKnowledge = null)
    {
        Run = run;
        Counters = counters;
        RunManager = runManager;
        DrawKnowledge = sharedDrawKnowledge ?? SpireNetInstrumentation.GetOrCreateDrawKnowledge(run);
    }

    public RunState Run { get; }

    public IReadOnlyList<Player> Players => Run.Players;

    public EpisodeCounters Counters { get; }

    /// <summary>Used by ObsEncoder.PublicV2 (Table 26 PUB_PARENT_MENU) for read-only submenu context.</summary>
    public RunManager? RunManager { get; }

    /// <summary>Public draw-pile position knowledge shared per RunState across all SpireNet encoder instances.</summary>
    public DrawPileKnowledge DrawKnowledge { get; }

    public bool IntentPerformed(Creature enemy) => SpireNetInstrumentation.IntentPerformed(enemy);

    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;

    public DecisionKind SeatScreen(int seat) =>
        throw new NotSupportedException("SpireNet Modelib adapter encodes single-seat runs only.");

    public int SeatStatusBits(int seat) =>
        throw new NotSupportedException("SpireNet Modelib adapter encodes single-seat runs only.");
}
