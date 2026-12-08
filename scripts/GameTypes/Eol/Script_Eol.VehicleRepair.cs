using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-08, owner: "Engy are spamming repair if they are on the team - please make it so for Vehicles like harrier,
    /// APC, PDB's the repair time inbetween is 15 seconds and only ONE engy on a team can do it. i.e if there is multiple
    /// engys limit it to one") a player's vehicle repair kit on a vehicle (Harrier, APC, PDB, tanks, boards ... anything
    /// that isn't a player's own body, a turret or a bot):
    ///   - one such repair per team every 15 s;
    ///   - one player per team does them: the first to repair holds the job until they leave the team, spec, or go
    ///     60 s without a vehicle repair - then the next one can take over.
    /// Heals of players and repairs of turrets are not limited. A refused area repair still heals everything else in
    /// range, and the kit always gets its reload back (no stuck "reloading").
    /// </summary>
    public partial class Script_Eol
    {
        const int VehicleRepairGapMs = 15000;
        const int VehicleRepairerIdleMs = 60000;

        class TeamVehicleRepair
        {
            public InfServer.Game.Player Repairer;
            public int Last;
        }
        readonly Dictionary<Team, TeamVehicleRepair> _teamVehRepair = new Dictionary<Team, TeamVehicleRepair>();

        /// <summary>A vehicle under the 15 s / one-engineer rule.</summary>
        static bool IsRepairLimitedVehicle(Vehicle v)
        {
            if (v == null || v._type == null || v.IsDead || v.bCondemned)
                return false;
            if (v is Computer || v is Bot || v._bBotVehicle)
                return false;
            if (v._type.Type == VehInfo.Types.Spectator || v._type.Type == VehInfo.Types.Computer)
                return false;
            if (v._inhabitant != null && v._inhabitant._baseVehicle == v)
                return false;   // a player's own body (infantry armor)
            return true;
        }

        Vehicle VehicleById(UInt16 id)
        {
            foreach (Vehicle v in _arena.Vehicles)
                if (v != null && v._id == id)
                    return v;
            return null;
        }

        /// <summary>Player.Repair: false = this repair is refused (already handled here: message, other heals, reload).</summary>
        bool VehicleRepairAllowed(InfServer.Game.Player player, ItemInfo.RepairItem item, UInt16 targetVehicle, short posX, short posY)
        {
            if (player == null || item == null || item.repairType != 1 || player._team == null || player._state == null)
                return true;
            Team team = player._team;

            // which limited vehicles this repair would fix (only damaged ones count)
            bool hitsLimited = false;
            if (item.repairDistance < 0)
            {
                foreach (Vehicle v in _arena.getVehiclesInRange(player._state.positionX, player._state.positionY, -item.repairDistance))
                    if (v._team == team && IsRepairLimitedVehicle(v) && HealthOf(v) < v._type.Hitpoints
                        && !(v._inhabitant == player && !item.repairSelf))
                    { hitsLimited = true; break; }
            }
            else
            {
                Vehicle t = VehicleById(targetVehicle);
                hitsLimited = t != null && IsRepairLimitedVehicle(t) && HealthOf(t) < t._type.Hitpoints;
            }
            if (!hitsLimited)
                return true;

            int now = Environment.TickCount;
            TeamVehicleRepair tv;
            if (!_teamVehRepair.TryGetValue(team, out tv))
                _teamVehRepair[team] = tv = new TeamVehicleRepair();

            InfServer.Game.Player holder = tv.Repairer;
            bool holderActive = holder != null && holder != player && holder._team == team && !holder.IsSpectator
                && holder._arena == _arena && now - tv.Last < VehicleRepairerIdleMs;
            string why = null;
            if (holderActive)
                why = String.Format("Only one engineer per team repairs vehicles - {0} is doing it.", holder._alias);
            else if (tv.Last != 0 && now - tv.Last < VehicleRepairGapMs)
                why = String.Format("Vehicle repair ready in {0} s (one every 15 s per team).", (VehicleRepairGapMs - (now - tv.Last) + 999) / 1000);

            if (why == null)
            {
                tv.Repairer = player;
                tv.Last = now == 0 ? 1 : now;
                return true;
            }

            player.sendMessage(-1, why);
            if (item.repairDistance < 0)
                AreaRepairSkippingLimited(player, item);
            // the engine only sends the reload on success - send it so the kit never sticks on "reloading"
            if (player._client != null)
            {
                SC_ItemReload rld = new SC_ItemReload();
                rld.itemID = (short)item.id;
                player._client.sendReliable(rld);
            }
            return false;
        }

        /// <summary>The engine's area vehicle repair, minus the limited vehicles (players' armor and turrets still get it).</summary>
        void AreaRepairSkippingLimited(InfServer.Game.Player player, ItemInfo.RepairItem item)
        {
            foreach (Vehicle v in _arena.getVehiclesInRange(player._state.positionX, player._state.positionY, -item.repairDistance))
            {
                if (v._team != player._team || v._type == null || v._type.Type == VehInfo.Types.Spectator || IsRepairLimitedVehicle(v))
                    continue;
                if (v._inhabitant == player && !item.repairSelf)
                    continue;
                v.heal(player, item);
                foreach (Vehicle child in v._childs)
                {
                    if (child._inhabitant == player && !item.repairSelf)
                        continue;
                    if (child._type == null || child._type.Type == VehInfo.Types.Spectator || IsRepairLimitedVehicle(child))
                        continue;
                    child.heal(player, item);
                }
            }
        }
    }
}
