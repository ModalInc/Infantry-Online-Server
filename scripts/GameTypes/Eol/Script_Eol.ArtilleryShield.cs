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

        /// <summary>Player.Explosion: true = let the engine damage vehicles as usual; false = done here (a blast near a shield).
        /// (2026-12-08, owner: "its not letting me build near physics ... please remove that limitation") the shield core is
        /// wall-sized (radius 20) so it builds anywhere a wall does; the four cages round it are the roof. So the core's damage
        /// is measured from the nearest cage leg, not from the small core: a blast on the ground by any leg does full damage,
        /// a burst up on the roof (height RoofBlastZ+) does RoofDamagePercent. The cages themselves never take damage.</summary>
        bool ArtilleryShieldExplosion(InfServer.Game.Player player, ItemInfo.Projectile weapon, short x, short y, short z)
        {
            if (player == null || weapon == null || _arena == null || _shieldCages.Count == 0)
                return true;
            int radius = Helpers.getMaxBlastRadius(weapon);
            if (weapon.explosionRecoilRadius > radius)
                radius = weapon.explosionRecoilRadius;
            List<Vehicle> near = _arena.getVehiclesInRange(x, y, radius + 500);
            bool shield = false;
            foreach (Vehicle v in near)
                if (IsArtilleryShield(v) || IsShieldCage(v)) { shield = true; break; }
            if (!shield)
                return true;

            // the engine's own vehicle loop (ScriptArena.handlePlayerExplosion), with shields measured from their legs
            bool roof = z >= RoofBlastZ;
            foreach (Vehicle v in near)
            {
                if (v == null || v.IsDead || IsShieldCage(v))
                    continue;   // (the cages never take damage - the core holds the shield's health)
                if (!IsArtilleryShield(v))
                {
                    // (2026-12-08, owner test: shells burst ON the roof at height ~170, but the blast radius is measured flat and
                    // still hurt everything under it) a burst up on the roof doesn't reach anything sheltered under a shield
                    if (roof && UnderShieldRoof(v))
                        continue;
                    v.applyExplosion(player, x, y, weapon);
                    continue;
                }
                Computer c = (Computer)v;
                // the blast as the core sees it: as far from the core as it really is from the nearest cage leg
                int bx = x, by = y;
                List<Vehicle> cages;
                if (_shieldCages.TryGetValue(c, out cages) && cages.Count > 0)
                {
                    Vehicle nearest = null; long best = long.MaxValue;
                    foreach (Vehicle cg in cages)
                    {
                        if (cg == null || cg.bCondemned) continue;
                        long dx = x - cg._state.positionX, dy = y - cg._state.positionY, d = dx * dx + dy * dy;
                        if (d < best) { best = d; nearest = cg; }
                    }
                    if (nearest != null)
                    {
                        bx = c._state.positionX + (x - nearest._state.positionX);
                        by = c._state.positionY + (y - nearest._state.positionY);
                    }
                }
                short before = c._state.health;
                c.applyExplosionDamage(false, player, bx, by, weapon);
                int dealt = before - c._state.health;
                if (dealt <= 0)
                {
                    c._state.health = before;
                    continue;
                }
                if (roof)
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
        // Cages (845: same art) round it in a 2 x 2 block. The cages are the roof (radius 55, body at height 90-160, weapon
        // physics 28) and never take damage; the core (radius 20, wall-sized so it builds anywhere a wall does) holds the health.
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

        /// <summary>(2026-12-20, owner: "the bots still get stuck underneath the art shield ... so they can walk through it with
        /// ease") players walk under it (its body is 90-160 up), but the bots' movement takes every built object for solid ground to
        /// sky: four circles of 55 px and the core. On the server only, the shield has no body now (under 4 = not solid for bots); the
        /// players' games, the roof and its health are as before.</summary>
        void ShieldsAreNoObstacle()
        {
            foreach (int id in new[] { VehArtilleryShield, VehArtilleryShieldCage })
            {
                VehInfo shield = _arena._server._assets.getVehicleByID(id);
                if (shield != null)
                    shield.PhysicalRadius = 1;
            }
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
                        at.yaw = 0;   // (2026-12-08, owner: "the placement does not rotate, its always fixed north to south facing")
                        Vehicle c = _arena.newVehicle(cageInfo, s._team, null, at);
                        if (c != null)
                        {
                            c.DamageImmuneUntilTick = Environment.TickCount + 600000;
                            cages.Add(c);
                        }
                    }
                    _shieldCages[s] = cages;
                }
                _shieldsToDress.Clear();
            }
            if (_shieldCages.Count == 0)
                return;
            int now = Environment.TickCount;
            foreach (List<Vehicle> cs in _shieldCages.Values)
                foreach (Vehicle c in cs)
                    if (c != null && !c.bCondemned)
                        c.DamageImmuneUntilTick = now + 600000;   // (the cages are roof only - damage goes to the core)
            List<Vehicle> gone = null;
            foreach (KeyValuePair<Vehicle, List<Vehicle>> kv in _shieldCages)
                if (kv.Key == null || kv.Key.IsDead || kv.Key.bCondemned)
                    (gone ?? (gone = new List<Vehicle>())).Add(kv.Key);
            if (gone != null)
                foreach (Vehicle s in gone)
                    OnArtilleryShieldDeath(s);
        }

        /// <summary>Is this vehicle (a bot, a player's vehicle, a turret) under a shield's roof - inside one of its cages, below
        /// the roof (height under 90)?</summary>
        bool UnderShieldRoof(Vehicle v)
        {
            if (v == null || v._state == null || v._state.positionZ >= 90)
                return false;
            foreach (List<Vehicle> cages in _shieldCages.Values)
                foreach (Vehicle c in cages)
                {
                    if (c == null || c.bCondemned || c._state == null)
                        continue;
                    int dx = v._state.positionX - c._state.positionX, dy = v._state.positionY - c._state.positionY;
                    if (dx * dx + dy * dy <= ShieldCageRoofRadius * ShieldCageRoofRadius)
                        return true;
                }
            return false;
        }

        const int ShieldCageRoofRadius = 60;   // (each cage's roof piece is radius 55)

        static bool IsShieldCage(Vehicle v)
        {
            return v is Computer && v._type != null && v._type.Id == VehArtilleryShieldCage;
        }

        static bool IsArtilleryShield(Vehicle v)
        {
            return v is Computer && !v.IsDead && v._type != null && v._type.Id == VehArtilleryShield;
        }
    }
}
