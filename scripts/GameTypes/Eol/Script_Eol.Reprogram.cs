using System;
using System.Collections.Generic;
using System.Linq;

using InfServer.Game;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-16, owner: "Reprogramming chip is not working, please fix this. it also should mean that it can add turrets
    /// to the team but it should still respect the limits, as in if they reprogram a full set of rets, then they cant build
    /// anymore") the Reprogramming Chip (item 1680) takes over an enemy turret for a while (the item's control time):
    ///   - only turrets (the list below) - never HQs, factories, terraformers, traders or other machines;
    ///   - a taken turret counts on the new team like a built one, so the team's turret limits apply both ways: a team at
    ///     its limit can't take over more, and taken turrets fill places the team could otherwise build in;
    ///   - when the time is up the turret goes back to the team it was taken from (also bot teams, which the server
    ///     would otherwise leave ownerless).
    /// The .veh turrets need their take/steal ownership logic open ("" = anyone); before part 106 it was "1&!1" (nobody).
    /// </summary>
    public partial class Script_Eol
    {
        /// <summary>Computers the chip works on: player auto turrets, Sentry and the pirate base turrets.</summary>
        public static readonly HashSet<int> ReprogramTurretIds = new HashSet<int>
            { 400, 401, 402, 412, 413, 700, 822, 823, 824, 825, 830, 457, 460, 466, 467 };

        /// <summary>Turret taken over -> the team it came from (to give it back when the time is up).</summary>
        readonly Dictionary<Vehicle, Team> _reprogramHome = new Dictionary<Vehicle, Team>();

        /// <summary>Null = the player may take this turret over now; else why not.</summary>
        string ReprogramBlockReason(Player player, Vehicle target)
        {
            if (target == null || target._type == null || !ReprogramTurretIds.Contains(target._type.Id))
                return "The Reprogramming Chip only works on turrets.";
            VehInfo.Computer comp = target._type as VehInfo.Computer;
            if (comp == null || player._team == null)
                return "The Reprogramming Chip only works on turrets.";
            if (target._team == player._team)
                return null;   // the server says "You already have control of this."

            int totalAmount = 0, totalType = 0;
            foreach (Vehicle v in _arena.Vehicles)
            {
                Computer c = v as Computer;
                if (c == null || c.IsDead || c._team != player._team)
                    continue;
                if (ScriptArena.CountsTowardTeamCap(c))
                    totalAmount++;
                if (c._type.Name == comp.Name)
                    totalType++;
            }
            ScriptArena sa = _arena as ScriptArena;
            string teamWhy = sa != null ? sa.TeamBuildConflict(player._team, comp.Id) : null;
            if (teamWhy != null)
                return "Can't take it over: " + teamWhy + ".";
            if (comp.FrequencyMaxActive != -1 && totalAmount >= comp.FrequencyMaxActive)
                return "Can't take it over: your team already has the maximum number of turrets.";
            if (comp.FrequencyMaxType != -1 && totalType >= comp.FrequencyMaxType)
                return "Can't take it over: your team already has the maximum of this turret type.";
            return null;
        }

        /// <summary>Player.Control passed every check: remember where the turret came from.</summary>
        void ReprogramTaken(Vehicle target)
        {
            if (target == null)
                return;
            if (!_reprogramHome.ContainsKey(target))
                _reprogramHome[target] = target._team;   // still the old team: the server switches it after this
            if (target._oldTeam == null)
                target._oldTeam = target._team;
        }

        /// <summary>From poll: a turret whose time is up goes back to the team it was taken from.</summary>
        void PollReprogram()
        {
            if (_reprogramHome.Count == 0)
                return;
            foreach (Vehicle v in _reprogramHome.Keys.ToList())
            {
                if (v == null || v.IsDead)
                { _reprogramHome.Remove(v); continue; }
                if (v._reprogrammed)
                    continue;
                Team home = _reprogramHome[v];
                if (home != null && v._team != home && _arena.Teams.Contains(home))
                    v._team = home;
                _reprogramHome.Remove(v);
            }
        }
    }
}
