using System;
using System.Collections.Generic;

using InfServer.Game;
using InfServer.Protocol;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-08, owner: "if a mortar shell hits on top it should do very little damage ... the only way to dmg it is to
    /// hit it where its legs are on the floor next to it, not on top of it") the Artillery Shield (veh 844, an engineer kit
    /// like the walls) is a mesh roof: its weapon physics (28 = height 90-496 in the .lvl) stops enemy shells coming down.
    /// The server damages computers by flat map distance only, so a shell bursting ON the roof counted as a direct hit.
    /// Now a blast at height RoofBlastZ or more does only RoofDamagePercent (20 %) of its damage to a shield; blasts at ground level
    /// (next to the legs) do full damage. Everything else in the blast is damaged exactly as the engine does.
    /// </summary>
    public partial class Script_Eol
    {
        const int VehArtilleryShield = 844;
        const int RoofBlastZ = 80;          // the roof band starts at 90; anything this high burst up on the mesh
        const int RoofDamagePercent = 20;    // (owner: "near the leg takes i.e 100 damage. on the roof should take only 20")

        /// <summary>Player.Explosion: true = let the engine damage vehicles as usual; false = done here (a roof blast near a shield).</summary>
        bool ArtilleryShieldExplosion(InfServer.Game.Player player, ItemInfo.Projectile weapon, short x, short y, short z)
        {
            if (player == null || weapon == null || z < RoofBlastZ || _arena == null)
                return true;
            int radius = Helpers.getMaxBlastRadius(weapon);
            if (weapon.explosionRecoilRadius > radius)
                radius = weapon.explosionRecoilRadius;
            List<Vehicle> near = _arena.getVehiclesInRange(x, y, radius + 500);
            bool shield = false;
            foreach (Vehicle v in near)
                if (IsArtilleryShield(v)) { shield = true; break; }
            if (!shield)
                return true;

            // the engine's own vehicle loop (ScriptArena.handlePlayerExplosion), with the shields taking only a share
            foreach (Vehicle v in near)
            {
                if (v == null || v.IsDead)
                    continue;
                if (!IsArtilleryShield(v))
                {
                    v.applyExplosion(player, x, y, weapon);
                    continue;
                }
                Computer c = (Computer)v;
                short before = c._state.health;
                c.applyExplosionDamage(false, player, x, y, weapon);
                int dealt = before - c._state.health;
                if (dealt <= 0)
                {
                    c._state.health = before;
                    continue;
                }
                c._state.health = (short)Math.Max(0, before - Math.Max(1, dealt * RoofDamagePercent / 100));
                if (c._state.health <= 0)
                {
                    if (c._type.Destroyable == 0) c._state.health = 0;
                    else { c.kill(null); continue; }
                }
                c._sendUpdate = true;
                Helpers.Update_RouteComputerHealth(c);
            }
            return false;
        }

        // ---------- the look (2026-12-08, owner: "one art shield should look like 4 together in like a cube") ----------
        // The engine can't scale art, so the shield itself (844) has no picture and the script puts four Artillery Shield
        // Cages (845: same art, radius 1, body at height 900 - nothing ever touches them) round it in a 2 x 2 block.
        const int VehArtilleryShieldCage = 845;
        static readonly int[,] ShieldCageOffsets = { { -55, -45 }, { 55, -45 }, { -55, 45 }, { 55, 45 } };
        readonly List<Vehicle> _shieldsToDress = new List<Vehicle>();
        readonly Dictionary<Vehicle, List<Vehicle>> _shieldCages = new Dictionary<Vehicle, List<Vehicle>>();

        /// <summary>Vehicle.Creation: remember a new shield (no vehicles may be made inside this event).</summary>
        void OnArtilleryShieldCreated(Vehicle created)
        {
            if (created != null && created._type != null && created._type.Id == VehArtilleryShield)
                _shieldsToDress.Add(created);
        }

        /// <summary>Vehicle.Death: a dead shield takes its cages with it.</summary>
        void OnArtilleryShieldDeath(Vehicle dead)
        {
            List<Vehicle> cages;
            if (dead == null || !_shieldCages.TryGetValue(dead, out cages))
                return;
            _shieldCages.Remove(dead);
            foreach (Vehicle c in cages)
                if (c != null && !c.bCondemned)
                    c.destroy(false);
        }

        /// <summary>Every poll: dress new shields, and clear the cages of any shield that's gone.</summary>
        void PollArtilleryShields()
        {
            if (_shieldsToDress.Count > 0)
            {
                VehInfo cageInfo = _arena._server._assets.getVehicleByID(VehArtilleryShieldCage);
                foreach (Vehicle s in _shieldsToDress)
                {
                    if (cageInfo == null || s == null || s.IsDead || s.bCondemned || _shieldCages.ContainsKey(s))
                        continue;
                    List<Vehicle> cages = new List<Vehicle>();
                    for (int i = 0; i < ShieldCageOffsets.GetLength(0); i++)
                    {
                        Helpers.ObjectState at = new Helpers.ObjectState();
                        at.positionX = (short)(s._state.positionX + ShieldCageOffsets[i, 0]);
                        at.positionY = (short)(s._state.positionY + ShieldCageOffsets[i, 1]);
                        at.positionZ = s._state.positionZ;
                        at.yaw = s._state.yaw;
                        Vehicle c = _arena.newVehicle(cageInfo, s._team, null, at);
                        if (c != null)
                            cages.Add(c);
                    }
                    _shieldCages[s] = cages;
                }
                _shieldsToDress.Clear();
            }
            if (_shieldCages.Count == 0)
                return;
            List<Vehicle> gone = null;
            foreach (KeyValuePair<Vehicle, List<Vehicle>> kv in _shieldCages)
                if (kv.Key == null || kv.Key.IsDead || kv.Key.bCondemned)
                    (gone ?? (gone = new List<Vehicle>())).Add(kv.Key);
            if (gone != null)
                foreach (Vehicle s in gone)
                    OnArtilleryShieldDeath(s);
        }

        static bool IsArtilleryShield(Vehicle v)
        {
            return v is Computer && !v.IsDead && v._type != null && v._type.Id == VehArtilleryShield;
        }
    }
}
