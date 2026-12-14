using System;
using System.Collections.Generic;
using System.Linq;

using InfServer.Game;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-14, owner: "make sure anyone using a teleport beacon teleport all variants are unable to teleport if a TD is on
    /// them. currently it does not block that teleport") the Teleport Beacon and the Superior Teleport Beacon (warp mode Portal,
    /// no area effect) jump the player back to the beacon on the client - the server never gets a warp request for it, so the
    /// teleport disruptor check never ran. Done here: every 100 ms each player's spot is noted with "is an enemy TD on him";
    /// a jump of more than 300 px from a held spot that is a beacon return (lands at the beacon he placed, or the beacon was the
    /// last item he used) is put straight back where he was.
    /// </summary>
    public partial class Script_Eol
    {
        const int BeaconTdPollMs = 100;
        const int BeaconTdJumpPx = 300;

        class BeaconSpot { public short X, Y; public int Until, Radius; }
        class BeaconTrack { public short X, Y; public bool Held; public int At; }

        readonly Dictionary<InfServer.Game.Player, BeaconSpot> _beaconSpots = new Dictionary<InfServer.Game.Player, BeaconSpot>();
        readonly Dictionary<InfServer.Game.Player, BeaconTrack> _beaconTrack = new Dictionary<InfServer.Game.Player, BeaconTrack>();
        int _tickBeaconTd;

        /// <summary>A teleport beacon: a Portal warp item that moves only its user (both beacon variants).</summary>
        static bool IsTeleportBeacon(ItemInfo info)
        {
            ItemInfo.WarpItem w = info as ItemInfo.WarpItem;
            return w != null && w.warpMode == ItemInfo.WarpItem.WarpMode.Portal && w.areaEffectRadius <= 0;
        }

        /// <summary>From Player.WarpItem: a beacon was used - remember where it is, for as long as it lasts.</summary>
        void NoteBeaconUse(InfServer.Game.Player p, ItemInfo.WarpItem item, short x, short y)
        {
            if (p == null || p._state == null || !IsTeleportBeacon(item))
                return;
            if (x == 0 && y == 0)
            {
                x = p._state.positionX;
                y = p._state.positionY;
            }
            _beaconSpots[p] = new BeaconSpot
            {
                X = x,
                Y = y,
                Until = Environment.TickCount + Math.Max(5000, item.portalTime * 10),   // portalTime is in 1/100 s
                Radius = Math.Max(64, item.accuracyRadius) + 96,
            };
        }

        bool LooksLikeBeaconReturn(InfServer.Game.Player p, short x, short y, int now)
        {
            BeaconSpot s;
            if (_beaconSpots.TryGetValue(p, out s))
            {
                if (now - s.Until > 0)
                    _beaconSpots.Remove(p);
                else
                {
                    int dx = x - s.X, dy = y - s.Y;
                    if (dx * dx + dy * dy <= s.Radius * s.Radius)
                        return true;
                }
            }
            // the return trip sent with the beacon as the item used in a movement update
            return p._lastItemUseID != 0 && IsTeleportBeacon(_arena._server._assets.getItemByID(p._lastItemUseID));
        }

        void PollBeaconTd(int now)
        {
            if (now - _tickBeaconTd < BeaconTdPollMs)
                return;
            _tickBeaconTd = now;
            if (_arena.PlayersIngame == null)
                return;

            HashSet<InfServer.Game.Player> seen = new HashSet<InfServer.Game.Player>();
            foreach (InfServer.Game.Player p in _arena.PlayersIngame.ToList())
            {
                if (p == null || p._state == null)
                    continue;
                seen.Add(p);
                if (p.IsDead)
                {
                    _beaconTrack.Remove(p);
                    continue;
                }
                short x = p._state.positionX, y = p._state.positionY;
                BeaconTrack t;
                if (_beaconTrack.TryGetValue(p, out t) && t.Held && now - t.At < 1000)
                {
                    int dx = x - t.X, dy = y - t.Y;
                    if (dx * dx + dy * dy > BeaconTdJumpPx * BeaconTdJumpPx && LooksLikeBeaconReturn(p, x, y, now))
                    {
                        p.warp(t.X, t.Y);
                        p._lastItemUseID = 0;
                        _beaconSpots.Remove(p);
                        p.sendMessage(-1, "Teleport blocked - you're inside a teleport disruptor.");
                        t.At = now;   // still held at the old spot
                        continue;
                    }
                }
                if (t == null)
                {
                    t = new BeaconTrack();
                    _beaconTrack[p] = t;
                }
                t.X = x;
                t.Y = y;
                t.At = now;
                t.Held = UnderTeleportDisrupt(p);
            }

            // players who left the game
            foreach (InfServer.Game.Player gone in _beaconTrack.Keys.Where(k => !seen.Contains(k)).ToList())
                _beaconTrack.Remove(gone);
            foreach (InfServer.Game.Player gone in _beaconSpots.Keys.Where(k => !seen.Contains(k) || now - _beaconSpots[k].Until > 0).ToList())
                _beaconSpots.Remove(gone);
        }
    }
}
