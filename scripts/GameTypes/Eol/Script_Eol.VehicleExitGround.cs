using System;

using InfServer.Game;
using InfServer.Protocol;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-17, owner: "if you leave on a dart bike and your up in the sky i.e sitting on purple physics, the character
    /// stays at that height, they need to always come back down on the floor") getting off a vehicle used to warp the
    /// player to a random spot within the cfg's VehicleExitWarpRadius, which can be the top of a wall (purple is 124 high).
    /// Now the exit spot is open floor: the player's own spot when his body is clear of walls, else the nearest open
    /// ground beside it. (The foot classes also got gravity in the .veh, so a rider left in the air drops down.)
    /// (2026-12-20, owner: "make sure any other vehicles if you exit out, like a hoverboard, at height it brings you down")
    /// every vehicle and gunner seat goes through here; wide walls are searched further out; someone already on the floor
    /// next to a wall stays put (he used to be moved away from it, in a narrow corridor sometimes through the wall).
    /// </summary>
    public partial class Script_Eol
    {
        /// <summary>Leaves the vehicle like the engine does, onto open floor. False = the engine's own leave is skipped.</summary>
        bool LeaveVehicleOntoFloor(Player player)
        {
            if (player == null || player._occupiedVehicle == null || _arena == null)
                return true;
            short x = player._state.positionX, y = player._state.positionY;
            player._occupiedVehicle.playerLeave(true);
            PutOnFloor(player, x, y);
            player._lastVehicleEntry = Environment.TickCount;
            return false;
        }

        /// <summary>Warps a player who just left a vehicle at (x, y) onto open floor.</summary>
        void PutOnFloor(Player player, short x, short y)
        {
            Helpers.ObjectState spot = null;
            if (!BodyClear(x, y))
                spot = NearestOpenOutside(x, y, 16) ?? NearestOpenOutside(x, y, 352);   // 21 tiles out, then 42
            if (spot != null)
                player.warp(spot.positionX, spot.positionY);
            else
            {   // the engine's small random step away from the vehicle, kept only on open floor
                int r = Math.Max(0, _arena._server._zoneConfig.arena.vehicleExitWarpRadius);
                short px = x, py = y;
                for (int i = 0; i < 12 && r > 0; i++)
                {
                    short tx = (short)(x + _exitRng.Next(-r, r + 1)), ty = (short)(y + _exitRng.Next(-r, r + 1));
                    if (OpenAround(tx, ty)) { px = tx; py = ty; break; }
                }
                player.warp(px, py);
            }
        }

        readonly Random _exitRng = new Random();

        /// <summary>No wall of any height on (x, y) or the 8 tiles round it (overhead roofs / bridges don't count).</summary>
        bool OpenAround(int x, int y)
        {
            for (int oy = -16; oy <= 16; oy += 16)
                for (int ox = -16; ox <= 16; ox += 16)
                    if (!FloorTile(x + ox, y + oy))
                        return false;
            return true;
        }

        /// <summary>No wall under a foot body standing at (x, y): every class has a physical radius of 8.</summary>
        bool BodyClear(int x, int y)
        {
            return FloorTile(x - 8, y - 8) && FloorTile(x + 7, y - 8) && FloorTile(x - 8, y + 7) && FloorTile(x + 7, y + 7);
        }

        /// <summary>The tile at (x, y) is on the map and has no wall (an overhead roof / bridge is no wall).</summary>
        bool FloorTile(int x, int y)
        {
            if (x < 0 || y < 0 || x >= _arena._levelWidth * 16 || y >= _arena._levelHeight * 16)
                return false;
            LvlInfo lvl = _arena._server?._assets?.Level;
            LvlInfo.Tile t = _arena.getTile((short)x, (short)y);
            return !t.Blocked || (lvl != null && t.Physics < lvl.PhysicsLow.Length && lvl.PhysicsLow[t.Physics] > 0);
        }
    }
}
