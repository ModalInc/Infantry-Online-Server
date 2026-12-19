using System;
using System.Collections.Generic;

using InfServer.Game;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>(2026-12-04, owner: "people abusing sitting in a vehicle gunner seat and not taking any damage ... make sure
    /// NOONE can hop seats from driver to gunner? and to be a gunner there MUST be a driver in i.e atlas, harrier, slick")
    /// For every driven vehicle with gunner seats (Atlas, Harriers, Slick, APCs ...):
    /// - no seat hopping: a player already in the vehicle (driver or another seat) can't move into a gunner seat;
    /// - a gunner seat can only be taken while someone is driving;
    /// - when the driver gets out (or is gone), the gunners are put out too after GunnerNoDriverGraceMs.</summary>
    public partial class Script_Eol
    {
        const int GunnerNoDriverGraceMs = 1500;
        const int GunnerSeatPollMs = 500;
        int _tickGunnerSeatPoll;
        readonly Dictionary<Vehicle, int> _gunnerNoDriverSince = new Dictionary<Vehicle, int>();

        /// <summary>The PDBs (AC, GL, AA/AG, ASC and the Horde ones) and the Mortar Bunker (101): nobody drives them - the gun
        /// seats are the whole point.
        /// (2026-12-04 owner: "PDBs being built everywhere without dieing") the server also damages them while empty.</summary>
        static readonly int[] PdbVehicleIds = { 101, 102, 103, 105, 124, 159, 160, 161 };

        /// <summary>A gunner seat of a driven vehicle (a child seat whose parent is a Car that isn't a PDB).</summary>
        static bool IsDrivenGunnerSeat(Vehicle v)
        {
            return v != null && v._parent != null && v._parent._type != null && v._parent._type.Type == VehInfo.Types.Car
                && Array.IndexOf(PdbVehicleIds, v._parent._type.Id) < 0;
        }

        /// <summary>Player.EnterVehicle: false = he stays where he is.</summary>
        bool GunnerSeatAllowed(InfServer.Game.Player player, Vehicle seat)
        {
            if (player == null || !IsDrivenGunnerSeat(seat))
                return true;
            Vehicle body = seat._parent;
            Vehicle cur = player._occupiedVehicle;
            if (cur != null && (cur == body || cur._parent == body))
            {
                player.sendMessage(-1, "&No seat hopping - a gunner seat needs another player driving.");
                return false;
            }
            if (body._inhabitant == null || body.IsDead)
            {
                player.sendMessage(-1, "&A gunner seat needs a driver - someone has to drive first.");
                return false;
            }
            return true;
        }

        /// <summary>Gunners with no driver are put out of the seat.</summary>
        void PollGunnerSeats(int now)
        {
            if (now - _tickGunnerSeatPoll < GunnerSeatPollMs)
                return;
            _tickGunnerSeatPoll = now;
            HashSet<Vehicle> seen = new HashSet<Vehicle>();
            List<Vehicle> eject = new List<Vehicle>();
            foreach (Vehicle v in _arena.Vehicles)
            {
                if (!IsDrivenGunnerSeat(v) || v._inhabitant == null)
                    continue;
                seen.Add(v);
                Vehicle body = v._parent;
                if (body._inhabitant != null && !body.IsDead)
                {
                    _gunnerNoDriverSince.Remove(v);
                    continue;
                }
                int since;
                if (!_gunnerNoDriverSince.TryGetValue(v, out since))
                {
                    _gunnerNoDriverSince[v] = now;
                    continue;
                }
                if (now - since < GunnerNoDriverGraceMs)
                    continue;
                _gunnerNoDriverSince.Remove(v);
                eject.Add(v);
            }
            foreach (Vehicle v in eject)   // (after the loop: leaving a seat must not change the list we walk)
            {
                InfServer.Game.Player p = v._inhabitant;
                if (p == null)
                    continue;
                v.playerLeave(true);
                p._lastVehicleEntry = now;
                if (p._state != null)
                    PutOnFloor(p, p._state.positionX, p._state.positionY);   // (2026-12-20) like any other exit - Script_Eol.VehicleExitGround.cs
                p.sendMessage(-1, "&Out of the gunner seat - there's no driver.");
            }
            if (_gunnerNoDriverSince.Count > 0)
                foreach (Vehicle v in new List<Vehicle>(_gunnerNoDriverSince.Keys))
                    if (!seen.Contains(v))
                        _gunnerNoDriverSince.Remove(v);
        }
    }
}
