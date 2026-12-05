using System;
using System.Collections.Generic;

using InfServer.Game;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-05, owner: "make sure there can only be ONE engineer, i.e chief engy or a combat engy in teams") one
    /// player engineer per team - a Combat Engineer (veh 11) or a Chief Engineer (veh 135), not both, never two:
    ///   - F11: picking either engineer class is refused while a team mate in the field already is one;
    ///   - joining a team (unspec, team switch) is refused for an engineer when that team already has one.
    /// Spectators don't count (they hold no team spot). Squad bots are not players and don't count.
    /// </summary>
    public partial class Script_Eol
    {
        static bool IsEngineerClassVehicle(int vehId)
        {
            return vehId == ClsEngineer || vehId == ClsChiefEngineer;
        }

        static bool IsEngineerPlayer(InfServer.Game.Player p)
        {
            return p != null && p._baseVehicle != null && p._baseVehicle._type != null && IsEngineerClassVehicle(p._baseVehicle._type.Id);
        }

        /// <summary>The team's player engineer other than <paramref name="self"/>, or null.</summary>
        static InfServer.Game.Player OtherEngineerOn(Team team, InfServer.Game.Player self)
        {
            if (team == null || team.IsSpec)
                return null;
            foreach (InfServer.Game.Player p in team.ActivePlayers)
                if (p != self && !p.IsSpectator && IsEngineerPlayer(p))
                    return p;
            return null;
        }

        /// <summary>F11: false = refuse this class (the team already has its engineer).</summary>
        bool OneEngineerAllowsSkill(InfServer.Game.Player player, SkillInfo skill)
        {
            if (player == null || skill == null || !IsEngineerClassVehicle(skill.DefaultVehicleId) || player.IsSpectator)
                return true;
            InfServer.Game.Player other = OtherEngineerOn(player._team, player);
            if (other == null)
                return true;
            player.sendMessage(-1, String.Format("Only one engineer per team - {0} is already your team's engineer.", other._alias));
            return false;
        }

        /// <summary>Team join: false = refuse (an engineer joining a team that already has one).</summary>
        bool OneEngineerAllowsJoin(InfServer.Game.Player player, Team team)
        {
            if (!IsEngineerPlayer(player) || team == null || team.IsSpec || player._team == team)
                return true;
            InfServer.Game.Player other = OtherEngineerOn(team, player);
            if (other == null)
                return true;
            player.sendMessage(-1, String.Format("Only one engineer per team - {0} already has one ({1}). Pick another team or another class.",
                team._name, other._alias));
            return false;
        }
    }
}
