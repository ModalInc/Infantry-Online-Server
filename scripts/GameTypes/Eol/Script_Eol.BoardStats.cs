using System;
using System.Collections.Generic;
using System.Linq;

using InfServer.Game;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-15, owner: separate bot kills from real player kills on the score charts, and count KOTH wins) the
    /// zone stat columns (cfg [ZoneStat] NameN = ZoneStat(N+1)):
    ///   Name0  Player Points  ZoneStat1  points from killing enemy players (no bots, events, KOTH or team kills)
    ///   Name1  Player Kills   ZoneStat2  Kills - Bot Kills (Kills counts both since 2026-11-16)
    ///   Name2  Player Deaths  ZoneStat3  Deaths (deaths to bots never count there; they go to Bot Deaths)
    ///   Name3  KOTH Wins      ZoneStat4  +1 for every player on the team that wins a KOTH round
    ///   Name4/5               ZoneStat5/6 hidden: held the totals in part 101 (zone stats can't be lowered, so not reused)
    ///   Name6  Current Bounty ZoneStat7  unchanged (the only zone stat the server lets go down)
    ///   Name7  Hours Played   ZoneStat8  PlaySeconds / 3600
    ///   Name8  Total Kills    ZoneStat9  Kills                 (2026-12-15 part 102: moved right of Hours Played)
    ///   Name9  Total Deaths   ZoneStat10 Deaths + Bot Deaths
    ///   Name10 Bot Kills      ZoneStat11 unchanged
    ///   Name11 Bot Deaths     ZoneStat12 unchanged
    /// The server never lowers a zone stat (except ZoneStat7), so the copied columns only ever move up, and they are worked
    /// out again from the saved numbers on entry, on every kill / death and once a minute: an old player is right on his
    /// first visit. Player Points and KOTH Wins are counted from this update on.
    /// </summary>
    public partial class Script_Eol
    {
        const int BoardStatsPollMs = 60 * 1000;
        int _tickBoardStats;

        /// <summary>Copies the saved numbers into the board columns (only ever up; the server ignores a lower value).</summary>
        static void RefreshBoardStats(InfServer.Game.Player p)
        {
            if (p == null)
                return;
            try
            {
                SetBoardStatUp(p, 2, Math.Max(0, p.Kills - p.ZoneStat11));
                SetBoardStatUp(p, 3, p.Deaths);
                SetBoardStatUp(p, 9, p.Kills);
                SetBoardStatUp(p, 10, (int)Math.Min(int.MaxValue, (long)p.Deaths + Math.Max(0, p.ZoneStat12)));
                SetBoardStatUp(p, 8, p.PlaySeconds / 3600);
            }
            catch (Exception e)
            {
                Log.write(TLog.Warning, "[Eol] board stats for {0}: {1}", p._alias, e.Message);
            }
        }

        static void SetBoardStatUp(InfServer.Game.Player p, int slot, int value)
        {
            switch (slot)
            {
                case 2: if (value > p.ZoneStat2) p.ZoneStat2 = value; break;
                case 3: if (value > p.ZoneStat3) p.ZoneStat3 = value; break;
                case 9: if (value > p.ZoneStat9) p.ZoneStat9 = value; break;
                case 10: if (value > p.ZoneStat10) p.ZoneStat10 = value; break;
                case 8: if (value > p.ZoneStat8) p.ZoneStat8 = value; break;
            }
        }

        /// <summary>Points from a kill of an enemy player go on Player Points too.</summary>
        static void AddPlayerKillPoints(InfServer.Game.Player killer, int points)
        {
            if (killer == null || points <= 0)
                return;
            killer.ZoneStat1 = (int)Math.Min(int.MaxValue, (long)killer.ZoneStat1 + points);
        }

        /// <summary>Once a minute: every player's board columns (Hours Played moves with play time).</summary>
        void PollBoardStats(int now)
        {
            if (_tickBoardStats != 0 && now - _tickBoardStats < BoardStatsPollMs)
                return;
            _tickBoardStats = now;
            foreach (InfServer.Game.Player p in _arena.Players.ToList())
                RefreshBoardStats(p);
        }
    }
}
