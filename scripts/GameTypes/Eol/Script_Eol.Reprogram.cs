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
    ///   - no limit on taking turrets over (owner, 2026-12-16b), but a taken turret counts on the new team like a built
    ///     one when that team builds: a team with a full set (built or taken) can't build more;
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

        /// <summary>Null = the chip works on this; else why not (turrets only).</summary>
        string ReprogramBlockReason(Player player, Vehicle target)
        {
            if (target == null || target._type == null || !ReprogramTurretIds.Contains(target._type.Id))
                return "The Reprogramming Chip only works on turrets.";
            VehInfo.Computer comp = target._type as VehInfo.Computer;
            if (comp == null || player._team == null)
                return "The Reprogramming Chip only works on turrets.";
            // (2026-12-16b, owner: "make it so you can do unlimited take overs ... but turrets if being built should respect
            // the limits still") no team limit on taking turrets over; building still counts them (BuildLimitReason and the
            // server's build check count every live turret on the team, taken ones included)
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
