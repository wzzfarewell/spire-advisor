using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using SpireHost.Driver;

namespace Modelib.Adapters.SpireNet;

/// <summary>
/// Derives GLOBAL 44-48 public win history strictly from <see cref="RunState.MapPointHistory"/>
/// so both fresh runs and mid-run <c>attach</c> / <c>advise</c> frames have exact counts.
/// </summary>
internal static class SpireNetWinHistory
{
    public static void Fill(RunState run, EpisodeCounters c)
    {
        c.CombatsWon = 0;
        c.ElitesWon = 0;
        c.BossesWon = 0;
        c.LastWonRoomType = -1;
        c.LastWonTotalFloor = -1;

        bool inProgress = CombatManager.Instance.IsInProgress;
        int floor = 0;
        int lastFloor = -1;
        RoomType lastType = RoomType.Unassigned;
        var won = new List<(RoomType type, int floor)>();

        foreach (IReadOnlyList<MapPointHistoryEntry> act in run.MapPointHistory)
        {
            foreach (MapPointHistoryEntry e in act)
            {
                floor++;
                foreach (MapPointRoomHistoryEntry r in e.Rooms)
                {
                    if (r.RoomType == RoomType.Monster || r.RoomType == RoomType.Elite || r.RoomType == RoomType.Boss)
                        won.Add((r.RoomType, floor));
                }
            }
        }

        if (inProgress && won.Count > 0)
            won.RemoveAt(won.Count - 1);

        foreach ((RoomType type, int f) in won)
        {
            c.CombatsWon++;
            if (type == RoomType.Elite) c.ElitesWon++;
            else if (type == RoomType.Boss) c.BossesWon++;
            lastType = type;
            lastFloor = f;
        }

        if (won.Count > 0)
        {
            c.LastWonRoomType = (int)lastType;
            c.LastWonTotalFloor = lastFloor;
        }
    }
}
