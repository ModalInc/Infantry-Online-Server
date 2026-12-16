using System;
using System.Collections.Generic;

using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-11-18, owner: "if you hold the citizen / elite / merc flags you are not able to be summoned. as they are
    /// valuable flags it will result in over powered tactics to keep them") while a player carries the Citizens, Elite
    /// Unit or Mercenaries Standard:
    ///   - summon items can't move them: "*" (ignore everyone's summons - what every engine summon / warp mode checks) is
    ///     put on their summon-ignore list, and taken off again when they no longer carry one (a "*" the player set
    ///     himself is left alone);
    ///   - the squad's S / X summon (teleport to a squad bot) is refused.
    /// </summary>
    public partial class Script_Eol
    {
        static readonly HashSet<string> NoSummonFlagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Citizens Standard", "Elite Unit Standard", "Mercenaries Standard" };

        readonly HashSet<InfServer.Game.Player> _noSummonAdded = new HashSet<InfServer.Game.Player>();
        int _tickNoSummonFlags;

        /// <summary>Carrying a flag right now? (2026-11-26, owner: "Make it so the only way you can teleport with a flag is the
        /// hq recall. that is the ONLY way") any flag now - it was only the Citizens / Elite Unit / Mercenaries Standard.</summary>
        public bool CarriesNoSummonFlag(InfServer.Game.Player p)
        {
            if (p == null || _arena == null || _arena._flags == null)
                return false;
            foreach (Arena.FlagState fs in _arena._flags.Values)
                if (fs != null && fs.carrier == p && fs.flag != null)
                    return true;
            return false;
        }

        /// <summary>(2026-12-02, owner: "make sure you can't be summoned if you are in a dart bike, harrier, slick or atlas")
        /// Dart Bike 132, Harrier GV-s 121 / A2 126, Slick 809, Atlas 122 - driving it or in any of its seats.</summary>
        static readonly HashSet<int> NoSummonVehicleIds = new HashSet<int> { 132, 121, 126, 809, 122 };

        /// <summary>In one of those vehicles right now (the driver seat, or a gunner / passenger seat on it)?</summary>
        public static bool InNoSummonVehicle(InfServer.Game.Player p)
        {
            Vehicle v = p != null ? p._occupiedVehicle : null;
            for (int i = 0; v != null && i < 4; i++, v = v._parent)
                if (v._type != null && NoSummonVehicleIds.Contains(v._type.Id))
                    return true;
            return false;
        }

        /// <summary>Why this player can't be summoned right now (a flag, or one of those vehicles), else null.</summary>
        public string NoSummonReason(InfServer.Game.Player p)
        {
            if (CarriesNoSummonFlag(p)) return "you carry a flag";
            if (InNoSummonVehicle(p)) return "you're in a vehicle";
            if (p != null && p._state != null && InKothArena(p._state.positionX, p._state.positionY)) return "you're in the Battle Arena";   // (2026-12-09)
            return null;
        }

        void PollNoSummonFlags(int now)
        {
            if (_arena == null || now - _tickNoSummonFlags < 400)
                return;
            _tickNoSummonFlags = now;
            HashSet<InfServer.Game.Player> present = new HashSet<InfServer.Game.Player>();
            foreach (InfServer.Game.Player p in _arena.Players)
            {
                if (p == null || p._summonIgnore == null)
                    continue;
                present.Add(p);
                bool flag = !p.IsSpectator && CarriesNoSummonFlag(p);
                // (2026-12-16, owner: "in the koth arena ... not able to ... get summoned out from your team") team summons
                // that pull everyone (no single target) skipped the warp-item check - the engine's own "*" ignore stops them
                bool arena = !p.IsSpectator && !p.IsDead && p._state != null && InKothArena(p._state.positionX, p._state.positionY);
                bool carrying = flag || arena || (!p.IsSpectator && InNoSummonVehicle(p));
                if (carrying && !_noSummonAdded.Contains(p) && !p._summonIgnore.Contains("*"))
                {
                    p._summonIgnore.Add("*");
                    _noSummonAdded.Add(p);
                    if (flag)
                        p.sendMessage(0, "&You carry a flag - nobody can summon you, and only the HQ recall can teleport you.");
                }
                else if (!carrying && _noSummonAdded.Contains(p))
                {
                    p._summonIgnore.Remove("*");
                    _noSummonAdded.Remove(p);
                }
            }
            _noSummonAdded.IntersectWith(present);   // (players who left)
        }
    }
}
