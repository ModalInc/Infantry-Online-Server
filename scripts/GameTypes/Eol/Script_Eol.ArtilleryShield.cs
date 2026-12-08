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

        static bool IsArtilleryShield(Vehicle v)
        {
            return v is Computer && !v.IsDead && v._type != null && v._type.Id == VehArtilleryShield;
        }
    }
}
