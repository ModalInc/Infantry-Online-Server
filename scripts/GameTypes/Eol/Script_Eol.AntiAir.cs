using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-05, owner: "in the 6 man squad team atleast 1 person has a flak gun to shoot when there is a flying vehicle.
    /// i.e a pack or a atlas" / "the pirate raiders there is atleast 3 with a flak weapon" / "in the alien swarm atleast 3
    /// have that green goo type thing that flys up in the air (the alien version of a flak basically)")
    ///
    /// A new bot takes an anti-air gun while its team has fewer carriers than it should (alive or waiting on the dropship).
    /// The gun is fired only at flying targets (EolBotBrain: packs, boards, the Atlas, the Harriers), at its own rate.
    ///   - human squads: 1 carrier, a class-legal flak gun (Flak Launcher 3043, else Flak Mini-Launcher 1290);
    ///   - Pirate Raiders: 3 carriers, Pirate Flak 3058;
    ///   - the alien swarms: 3 carriers, SlimeSquirt 1383 (the Alien Lair's spray of slime fired 45-75 degrees up).
    /// Flak shells only burst on vehicles (trigger weight 94,000), so they never matter against soldiers.
    /// </summary>
    public partial class Script_Eol
    {
        const int ItmFlakLauncher = 3043, ItmFlakMiniLauncher = 1290, ItmPirateFlak = 3058, ItmSlimeSquirt = 1383;
        const int SquadFlakCarriers = 1, PirateFlakCarriers = 3, SwarmAntiAirCarriers = 3;

        int AntiAirCarriers(Team team, Bots.Bot except)
        {
            int n = 0;
            if (_arena == null || team == null)
                return 0;
            foreach (Bots.Bot b in _arena.ActiveBots)
                if (b != null && b != except && b._team == team && !b.bCondemned && (!b.IsDead || b.bDropshipRespawnPending)
                    && EolBotBrain.HasAntiAir(b))
                    n++;
            return n;
        }

        bool GiveAntiAir(Bots.Bot bot, int itemId)
        {
            ItemInfo it = Itm(itemId);
            if (it == null)
                return false;
            WeaponController w = new WeaponController(bot._state, new WeaponController.WeaponSettings());
            if (!w.equip(it))
                return false;
            w.Owner = bot;
            EolBotBrain.SetAntiAir(bot, w);
            return true;
        }

        /// <summary>A human squad keeps 1 bot with a flak gun its class may carry.</summary>
        void GiveSquadFlakIfShort(Bots.Bot bot, Team team)
        {
            try
            {
                if (bot == null || team == null || EolBotBrain.HasAntiAir(bot) || AntiAirCarriers(team, bot) >= SquadFlakCarriers)
                    return;
                foreach (int id in new[] { ItmFlakLauncher, ItmFlakMiniLauncher })
                    if (ClassMayCarry(bot, id) && GiveAntiAir(bot, id))
                        return;
            }
            catch (Exception ex) { SafeLog("squad flak", ex); }
        }

        /// <summary>The Pirate Raiders keep 3 with Pirate Flak; an alien swarm keeps 3 with SlimeSquirt.</summary>
        void GiveSwarmAntiAirIfShort(Bots.Bot bot, Team team, bool pirates)
        {
            try
            {
                if (bot == null || team == null || EolBotBrain.HasAntiAir(bot))
                    return;
                if (AntiAirCarriers(team, bot) >= (pirates ? PirateFlakCarriers : SwarmAntiAirCarriers))
                    return;
                GiveAntiAir(bot, pirates ? ItmPirateFlak : ItmSlimeSquirt);
            }
            catch (Exception ex) { SafeLog("swarm anti-air", ex); }
        }
    }
}
