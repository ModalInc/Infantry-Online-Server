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
    /// Now the exit spot is open floor: the player's own spot when nothing around it is a wall, else the nearest open
    /// ground beside it. (The foot classes also got gravity in the .veh, so a rider left in the air drops down.)
    /// </summary>
    public partial class Script_Eol
    {
        /// <summary>Leaves the vehicle like the engine does, onto open floor. False = the engine's own leave is skipped.</summary>
        bool LeaveVehicleOntoFloor(Player player)
        {
            if (player == null || player._occupiedVehicle == null || _arena == null)
                return true;
            short x = player._state.positionX, y = player._state.positionY;
            Helpers.ObjectState spot = OpenAround(x, y) ? null : NearestOpenOutside(x, y, 16);
            player._occupiedVehicle.playerLeave(true);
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
            player._lastVehicleEntry = Environment.TickCount;
            return false;
        }

        readonly Random _exitRng = new Random();

        /// <summary>No wall of any height on (x, y) or the 8 tiles round it (overhead roofs / bridges don't count).</summary>
        bool OpenAround(int x, int y)
        {
            LvlInfo lvl = _arena?._server?._assets?.Level;
            for (int oy = -16; oy <= 16; oy += 16)
                for (int ox = -16; ox <= 16; ox += 16)
                {
                    short tx = (short)(x + ox), ty = (short)(y + oy);
                    if (tx < 0 || ty < 0 || tx >= _arena._levelWidth * 16 || ty >= _arena._levelHeight * 16)
                        return false;
                    LvlInfo.Tile t = _arena.getTile(tx, ty);
                    if (t.Blocked && !(lvl != null && t.Physics < lvl.PhysicsLow.Length && lvl.PhysicsLow[t.Physics] > 0))
                        return false;
                }
            return true;
        }
    }
}
