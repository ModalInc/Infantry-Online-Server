using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-05, owner: "the trident, rapier, etc ... have bots drive them? the same thing we did with the harriers ...
    /// HP for trident to be 220, rapier 200, assault crawler 210, rhino 230, and grizzly 180 ... when the gunner is aiming and
    /// shooting the actual turret moves" / "have them all in one team for now, so driver and gunner ... spawn them in the
    /// same area so i can test them" / "lets just have them join by themselves. like harier team currently")
    ///
    /// Iron Legion (bot-only, made at start): five crews, each a Chief Engineer (driver) + a gunner, one per vehicle
    /// (Trident, Rapier IFV, Leviathan, Rhino, Grizzly). Like the Harrier crews: both land from the dropship at the staging
    /// spot, the Chief builds the vehicle (TankBuildMs) and they get in. Destroyed: both get out on the spot and fight on
    /// foot; each one killed comes back through the dropship, and when both are out again they build a new one.
    ///
    /// Unlike the Harriers the vehicle is a NORMAL vehicle (made by the engine like the map's parked ones - their turrets
    /// draw; a bot that IS one of these vehicles had its turret dropped by the clients, tested 2026-12-05). The crew sit in
    /// it like players (engine Bot.SeatVehicle): the driver bot in the driving seat (its own type is the vehicle, for the
    /// movement; it shows as a Chief Engineer on the list - Bot.WireBaseTypeId), the gunner in the turret - the turret turns
    /// with its aim and the shots leave it; the driver never fires (Bot.HoldFire). Leviathan: its gunner seat can't turn,
    /// so its driver aims and fires the Magma Plasma Cannon and the gunner only rides.
    /// The vehicle takes no damage itself: hits land on the driver bot (same spot, the vehicle's HP), whose health the
    /// vehicle shows. Spawn points, patrol routes and team sizes come next (owner).
    /// </summary>
    public partial class Script_Eol
    {
        public const bool TankCrewsEnabled = true;
        /// <summary>(2026-12-05, owner: "split them into 5 teams for the new ones ... 1 of each ... spread out across the map ...
        /// have the trident in the j9 area") one bot-only team per vehicle, all made at start (a team made later is unknown to
        /// clients already in - they dropped its bots); botTeamTanks = the first (Iron Legion).</summary>
        public static readonly string[] TankTeamNames = { "Iron Legion", "Steel Talons", "Granite Guard", "Thunder Battery", "Rust Hounds" };
        public const string TankTeamName = "Iron Legion";
        public Team botTeamTanks;
        readonly List<Team> _tankTeams = new List<Team>();
        const int TankBuildMs = 4000;
        const int TankTeamCap = 4;
        /// <summary>A tank in a fight stays in it; once it has been quiet this long it drives on along the route (owner: "they
        /// should commit to the fight for a while and if action stops then they decide to move on").</summary>
        const int TankQuietMs = 6000;   // (2026-12-05: 6 s, was 4)

        /// <summary>Make the five teams (called once at start, with the other bot teams).</summary>
        void CreateTankTeams()
        {
            _tankTeams.Clear();
            foreach (string n in TankTeamNames)
                _tankTeams.Add(CreateAndRegisterBotTeam(n));
            botTeamTanks = _tankTeams[0];
        }

        sealed class TankCrewDef
        {
            public ushort Veh;
            public int CloseGun, FarGun;
            public int GunnerCls;
            public bool FixedSeat;   // the gunner's seat can't turn: the driver fires
            public int TeamNo;       // its team (TankTeamNames)
            public short HomeX, HomeY;   // its start area (tiles): it lands and builds here
            public int[] Drops;          // what the wreck drops: item id, count, item id, count...
        }

        /// <summary>(2026-12-05, owner) the wreck drops: Credit - 10,000 (2025), Large Energizer (107), Large Stim Pack (1652).
        /// (2026-12-05, owner: "actually please remove the credits. they are too easy to kill") no credits any more.</summary>
        const int ItmCredit10k = 2025;

        static readonly TankCrewDef[] TankCrewDefs =
        {
            // (grid: 80 tiles a square - J9 = x 720-799, y 640-719)
            new TankCrewDef { Veh = 139, CloseGun = 1229, FarGun = 1230, GunnerCls = ClsSquadLeader, TeamNo = 0, HomeX = 852, HomeY = 747, Drops = new[] { ItmLargeEnergizer, 2 } },   // Trident (852,747 - owner, was J9): 90mm HE + 90mm Sabot
            new TankCrewDef { Veh = 130, CloseGun = 3079, FarGun = 3079, GunnerCls = ClsSergeant, TeamNo = 1, HomeX = 200, HomeY = 120, Drops = new[] { ItmLargeEnergizer, 1 } },      // Rapier IFV (C2): ASC-Rapier Turret
            new TankCrewDef { Veh = 127, CloseGun = 1228, FarGun = 1228, GunnerCls = ClsCaptain, FixedSeat = true, TeamNo = 2, HomeX = 1080, HomeY = 200, Drops = new[] { ItmLargeStimPack, 1 } },   // Leviathan (N3): Magma Plasma Cannon
            new TankCrewDef { Veh = 129, CloseGun = 1225, FarGun = 1225, GunnerCls = ClsLieutenant, TeamNo = 3, HomeX = 360, HomeY = 760, Drops = new[] { ItmLargeStimPack, 2 } },    // Rhino (E10): HE Mortar
            new TankCrewDef { Veh = 128, CloseGun = 1226, FarGun = 1226, GunnerCls = ClsSergeant, TeamNo = 4, HomeX = 1160, HomeY = 520, Drops = new[] { ItmLargeStimPack, 1 } },     // Grizzly (O7): VM Plasma Cannon
        };

        sealed class TankCrew
        {
            public TankCrewDef Def;
            public RoamingAttacker Chief, Gunner;        // on foot
            public bool ChiefCycled, GunnerCycled;       // been through the dropship since they got out
            public Vehicle Hull;                         // the vehicle (engine-made)
            public RoamingAttacker Driver, Rider;        // in it: driving seat, turret
            public string ChiefAlias, GunnerAlias;
            public int ChiefBounty, GunnerBounty;
            public Helpers.ObjectState BuildSpot;
            public int BuildDoneTick, NextSpawnTick;
            public bool LostPending;   // (2026-12-05) the driver died: handled on the next poll, never inside the death hook
        }

        readonly List<TankCrew> _tankCrews = new List<TankCrew>();
        readonly List<Vehicle> _tankParked = new List<Vehicle>();
        bool _tanksPaused;
        int _tickTankPoll;

        void EnsureTankCrews()
        {
            if (_tankCrews.Count > 0)
                return;
            foreach (TankCrewDef d in TankCrewDefs)
                _tankCrews.Add(new TankCrew { Def = d });
        }

        public bool IsTankCrewTeam(Team t) { return t != null && TankCrewsEnabled && _tankTeams.Contains(t); }

        Team TankTeamOf(TankCrew c)
        {
            return c != null && c.Def.TeamNo < _tankTeams.Count ? _tankTeams[c.Def.TeamNo] : botTeamTanks;
        }

        TankCrew TankCrewOf(Bots.Bot b)
        {
            if (b == null)
                return null;
            foreach (TankCrew c in _tankCrews)
                if (ReferenceEquals(c.Chief, b) || ReferenceEquals(c.Gunner, b) || ReferenceEquals(c.Driver, b) || ReferenceEquals(c.Rider, b))
                    return c;
            return null;
        }

        /// <summary>A tank crew's bot (on foot or in the vehicle).</summary>
        public bool IsTankCrewBot(Bots.Bot b) { return TankCrewOf(b) != null; }

        /// <summary>*tanks off | on | parked (moderators): pause / resume the crews, or park the five empty for a look.</summary>
        bool TryTankModCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (!cmd.Equals("tanks"))
                return false;
            if (!IsEolModerator(player))
            {
                player.sendMessage(-1, "Moderators only.");
                return true;
            }
            string arg = (payload ?? "").Trim().ToLowerInvariant();
            foreach (Vehicle pv in _tankParked)
                if (pv != null && !pv.IsDead && !pv.bCondemned) pv.destroy(true);
            _tankParked.Clear();
            if (arg == "parked")
            {
                for (int i = 0; i < TankCrewDefs.Length; i++)
                {
                    double ang = i * 2 * Math.PI / TankCrewDefs.Length;
                    Helpers.ObjectState at = findOpenWarpBot(_arena, (short)(player._state.positionX + Math.Cos(ang) * 260), (short)(player._state.positionY + Math.Sin(ang) * 260), 240, 56);
                    VehInfo vt = _arena._server._assets.getVehicleByID(TankCrewDefs[i].Veh);
                    if (at == null || vt == null)
                        continue;
                    Vehicle v = _arena.newVehicle(vt, null, null, at);
                    if (v != null)
                        _tankParked.Add(v);
                }
                player.sendMessage(0, String.Format("&{0} empty tanks parked round you. *tanks parked again replaces them.", _tankParked.Count));
                return true;
            }
            if (arg == "off")
            {
                _tanksPaused = true;
                foreach (TankCrew c in _tankCrews)
                    ClearTankCrew(c);
                player.sendMessage(0, "&Tank crews off (*tanks on brings them back).");
                return true;
            }
            _tanksPaused = false;
            player.sendMessage(0, "&Tank crews on: Trident K10, Rapier C2, Leviathan N3, Rhino E10, Grizzly O7 - each lands from the dropship there and builds its vehicle.");
            return true;
        }

        void ClearTankCrew(TankCrew c)
        {
            foreach (RoamingAttacker b in new[] { c.Rider, c.Driver, c.Chief, c.Gunner })
                if (b != null)
                {
                    b.SeatVehicle = null;
                    b.RideOn = null;
                    if (!b.IsDead && !b.bCondemned)
                        EnqueueVehicleDespawn(b, force: true);
                }
            if (c.Hull != null && !c.Hull.IsDead && !c.Hull.bCondemned)
                c.Hull.destroy(true);
            c.Chief = c.Gunner = c.Driver = c.Rider = null;
            c.Hull = null;
            c.BuildDoneTick = 0;
            c.BuildSpot = null;
        }

        int TankTeamCount(Team team)
        {
            int n = 0;
            if (_arena == null || team == null)
                return 0;
            foreach (Bots.Bot b in _arena.ActiveBots)
                if (b != null && b._team == team && !b.bCondemned && (!b.IsDead || b.bDropshipRespawnPending))
                    n++;
            return n;
        }

        /// <summary>Every poll (every tick): the vehicles follow their drivers; crews built / respawned twice a second.</summary>
        void PollTankCrews(int now)
        {
            if (!TankCrewsEnabled || botTeamTanks == null || _arena == null)
                return;
            EnsureTankCrews();
            // every tick: each vehicle on its driver (its server state - the turret and the gunner ride on it)
            foreach (TankCrew c in _tankCrews)
            {
                if (c.LostPending)
                {
                    c.LostPending = false;
                    OnTankVehicleLost(c, now);
                    continue;
                }
                if (c.Hull == null || c.Driver == null || BotGone(c.Driver) || c.Hull.IsDead || c.Hull.bCondemned)
                    continue;
                // (2026-12-05, owner: "make sure they are always shooting. not driving around aimlessly") the gunner busy in a
                // fight counts as the tank's fight - the driver holds and fights instead of driving off along the route
                if (c.Rider != null && !c.Rider.IsDead && c.Rider.InLiveCombat)
                    NoteTankCombat(c.Driver, now);
                Helpers.ObjectState d = c.Driver._state, h = c.Hull._state;
                h.positionX = d.positionX; h.positionY = d.positionY; h.positionZ = d.positionZ;
                h.velocityX = d.velocityX; h.velocityY = d.velocityY; h.velocityZ = d.velocityZ;
                h.yaw = d.yaw; h.health = d.health;
                c.Hull.DamageImmuneUntilTick = NonZeroTick(now + 1000);   // (the driver bot takes the hits)
                c.Hull.propagateState();
                if (c.Rider != null && (c.Rider.IsDead || c.Rider.bCondemned))
                    BailTank(c, now);   // (2026-12-05, owner: its gunner killed - the driver jumps out on foot)
            }
            if (now - _tickTankPoll < 500)
                return;
            _tickTankPoll = now;
            if (_tanksPaused || !_arena._bGameRunning || !EolHasArenaPresence())
                return;
            foreach (Team t in _tankTeams)
                if (roamBots != null && !roamBots.ContainsKey(t))
                    roamBots.Add(t, 0);

            foreach (TankCrew c in _tankCrews)
            {
                if (c.Driver != null)
                {
                    if (!BotGone(c.Driver) && c.Hull != null && !c.Hull.IsDead && !c.Hull.bCondemned)
                        continue;
                    OnTankVehicleLost(c, now);   // (destroyed, or gone without the death hook)
                    continue;
                }
                if (BotGone(c.Chief)) c.Chief = null;
                if (BotGone(c.Gunner)) c.Gunner = null;
                if (c.Chief != null && (c.Chief.IsDead || IsDeploying(c.Chief))) c.ChiefCycled = true;
                if (c.Gunner != null && (c.Gunner.IsDead || IsDeploying(c.Gunner))) c.GunnerCycled = true;

                if (c.Chief == null || c.Gunner == null)
                {
                    RoamingAttacker left = c.Chief ?? c.Gunner;
                    if ((left == null || (!left.IsDead && !IsDeploying(left))) && now - c.NextSpawnTick >= 0)
                        SpawnTankCrewInDropship(c, now);
                    continue;
                }
                bool ready = c.ChiefCycled && c.GunnerCycled && !c.Chief.IsDead && !c.Gunner.IsDead
                    && !IsDeploying(c.Chief) && !IsDeploying(c.Gunner);
                if (!ready)
                {
                    c.BuildDoneTick = 0;
                    continue;
                }
                if (c.BuildDoneTick == 0)
                {
                    c.BuildDoneTick = NonZeroTick(now + TankBuildMs);
                    Log.write(TLog.Normal, "[Eol] Iron Legion: {0} builds a {1}.", c.Chief._alias, TankName(c));
                    continue;
                }
                if (now - c.BuildDoneTick >= 0)
                    MountTank(c, now);
            }
        }

        string TankName(TankCrew c)
        {
            VehInfo v = _arena._server._assets.getVehicleByID(c.Def.Veh);
            return v != null ? v.Name : "tank";
        }

        void SpawnTankCrewInDropship(TankCrew c, int now)
        {
            if (DropshipBusy)
                return;
            c.BuildSpot = null;
            c.BuildDoneTick = 0;
            if (c.Chief == null)
            {
                c.Chief = NewTankCrewBot(c, ClsChiefEngineer, null, null, now);
                c.ChiefCycled = true;
            }
            if (c.Gunner == null)
            {
                c.Gunner = NewTankCrewBot(c, c.Def.GunnerCls, null, null, now);
                c.GunnerCycled = true;
            }
            c.NextSpawnTick = now + 5000;
        }

        /// <summary>A crew member on foot: in the dropship (at == null) or on the spot. Ace, its class's guns, back through the
        /// dropship when killed.</summary>
        RoamingAttacker NewTankCrewBot(TankCrew crew, int cls, Helpers.ObjectState at, string alias, int now)
        {
            Team team = TankTeamOf(crew);
            if (team == null || TankTeamCount(team) >= TankTeamCap)
                return null;
            bool viaDropship = at == null;
            if (viaDropship)
                at = PickDropshipSpawn() ?? PickEliteSpawnPoint();
            if (at == null)
                return null;
            _arena.NextBotAlias = alias;
            RoamingAttacker bot = _arena.newBot(typeof(RoamingAttacker), (ushort)cls, team, null, at, this, null) as RoamingAttacker;
            _arena.NextBotAlias = null;
            if (bot == null)
                return null;
            bot.SkillModeOverride = "ace";
            ApplyHumanLoadout(bot, cls, team);
            EnableBotDropshipRespawn(bot, 0);
            if (viaDropship && _eol != null && _eol.IsInPioneerDropshipSafeZone(at.positionX, at.positionY))
                BeginDeploy(bot, now);
            else
                bot.DamageImmuneUntilTick = NonZeroTick(now + 800);
            if (_bots == null)
                _bots = new List<Bots.Bot>();
            _bots.Add(bot);
            if (roamBots != null && roamBots.ContainsKey(team))
                roamBots[team]++;
            return bot;
        }

        /// <summary>Out of the dropship: a tank crew lands beside its partner, else at the staging spot. Null = not one.</summary>
        public Helpers.ObjectState TankCrewLandingFor(Bots.Bot b)
        {
            if (b == null || !IsTankCrewTeam(b._team))
                return null;
            TankCrew c = TankCrewOf(b);
            if (c == null)
                return null;
            RoamingAttacker other = ReferenceEquals(c.Chief, b) ? c.Gunner : c.Chief;
            if (other != null && !other.IsDead && !IsDeploying(other) && other._state != null && !other.InLiveCombat)
            {
                Helpers.ObjectState beside = OpenSpotNear(other._state.positionX, other._state.positionY, 160);
                if (beside != null)
                    return beside;
            }
            if (c.BuildSpot == null)
            {   // its start area: the route waypoint nearest its home square (always open, roomy ground)
                Helpers.ObjectState home = new Helpers.ObjectState { positionX = (short)(c.Def.HomeX * 16 + 8), positionY = (short)(c.Def.HomeY * 16 + 8) };
                VehInfo tv = _arena._server._assets.getVehicleByID(c.Def.Veh);
                int need = Math.Max(2, Math.Min(8, ((tv != null ? tv.PhysicalRadius : 48) + 15) / 16));
                Helpers.ObjectState node = RouteNodeRaw(TankRoute, TankNearestNode(need, home));
                c.BuildSpot = findOpenWarpBot(_arena, node.positionX, node.positionY, 200, 56) ?? node;
            }
            return c.BuildSpot == null ? null : (OpenSpotNear(c.BuildSpot.positionX, c.BuildSpot.positionY, 160) ?? c.BuildSpot);
        }

        /// <summary>The Chief has built it: the vehicle (engine-made, with all its seats), the driver in the driving seat, the
        /// gunner in the turret.</summary>
        void MountTank(TankCrew c, int now)
        {
            try
            {
                VehInfo vt = _arena._server._assets.getVehicleByID(c.Def.Veh);
                if (!(vt is VehInfo.Car))
                    return;
                RoamingAttacker chief = c.Chief, gunner = c.Gunner;
                Helpers.ObjectState at = findOpenWarpBot(_arena, chief._state.positionX, chief._state.positionY, 260, 56)
                    ?? new Helpers.ObjectState { positionX = chief._state.positionX, positionY = chief._state.positionY };
                if (HarrierSpotIndoors(at.positionX, at.positionY))
                {
                    Helpers.ObjectState outside = c.BuildSpot ?? NearestOutdoors(at.positionX, at.positionY);
                    if (outside != null)
                        at = findOpenWarpBot(_arena, outside.positionX, outside.positionY, 260, 56) ?? outside;
                }
                c.ChiefBounty = BotBountyOf(chief);
                c.GunnerBounty = BotBountyOf(gunner);
                c.ChiefAlias = _arena.HandOverBotAlias(chief) ?? c.ChiefAlias;
                c.GunnerAlias = _arena.HandOverBotAlias(gunner) ?? c.GunnerAlias;
                EnqueueVehicleDespawn(chief, force: true);
                EnqueueVehicleDespawn(gunner, force: true);
                c.Chief = c.Gunner = null;
                c.ChiefCycled = c.GunnerCycled = false;
                c.BuildDoneTick = 0;
                c.BuildSpot = null;

                // the vehicle, like the map's parked ones (the engine makes its turret and seats)
                Team team = TankTeamOf(c);
                Vehicle hull = _arena.newVehicle(vt, team, null, at);
                if (hull == null)
                {
                    c.NextSpawnTick = now + 5000;
                    return;
                }
                c.Hull = hull;

                // the driver: its own type is the vehicle (movement, size); it shows as a Chief Engineer, sitting in the driving seat
                _arena.NextBotAlias = c.ChiefAlias;
                RoamingAttacker d = _arena.newBot(typeof(RoamingAttacker), c.Def.Veh, team, null, at, this, null) as RoamingAttacker;
                _arena.NextBotAlias = null;
                if (d == null)
                {
                    hull.destroy(true);
                    c.Hull = null;
                    c.NextSpawnTick = now + 5000;
                    return;
                }
                d.WireBaseTypeId = (ushort)ClsChiefEngineer;
                // (2026-12-05, owner: "make all of them the same defence squishyness as the harrier as they werent taking
                // damage") the Harrier's armour (the Auto Turret - AT's, veh 413) on the vehicle's own HP
                d.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);
                d.SeatVehicle = hull;
                EquipCloseFar(d, c.Def.CloseGun, c.Def.FarGun);
                d.SkillModeOverride = "ultra";
                d.HoldFire = !c.Def.FixedSeat;
                d.bRespawn = false;
                d.ShowHealthToAll = true;
                d.DamageImmuneUntilTick = NonZeroTick(now + 1500);
                lock (_botBounty) _botBounty[d] = c.ChiefBounty;
                d.DisplayBounty = c.ChiefBounty;
                if (_bots == null)
                    _bots = new List<Bots.Bot>();
                _bots.Add(d);
                c.Driver = d;

                // the gunner, in the turret (the first seat)
                Vehicle turret = hull._childs != null && hull._childs.Count > 0 ? hull._childs[0] : null;
                if (turret != null)
                {
                    _arena.NextBotAlias = c.GunnerAlias;
                    RoamingAttacker g = _arena.newBot(typeof(RoamingAttacker), (ushort)c.Def.GunnerCls, team, null, at, this, null) as RoamingAttacker;
                    _arena.NextBotAlias = null;
                    if (g != null)
                    {
                        g.RideOn = d;   // (2026-12-05: on the driver bot - always where the tank is, every tick; the vehicle object only updates on the script's poll, so the gunner juddered)
                        g.SeatVehicle = turret;
                        EquipCloseFar(g, c.Def.CloseGun, c.Def.FarGun);
                        g.SkillModeOverride = "ultra";
                        g.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);   // (killable, with the tank's armour)
                        g.HoldFire = c.Def.FixedSeat;
                        g.bRespawn = false;
                        g.DamageImmuneUntilTick = NonZeroTick(now + 1500);
                        lock (_botBounty) _botBounty[g] = c.GunnerBounty;
                        g.DisplayBounty = c.GunnerBounty;
                        _bots.Add(g);
                        c.Rider = g;
                    }
                }
                if (c.Rider == null)
                    d.HoldFire = false;   // (no gunner: the driver fires)
                Log.write(TLog.Normal, "[Eol] Iron Legion: {0} and {1} got in their {2} at {3} ({4} seats).", c.ChiefAlias, c.GunnerAlias,
                    vt.Name, Helpers.posToLetterCoord(at.positionX, at.positionY), hull._childs != null ? hull._childs.Count : 0);
            }
            catch (Exception ex)
            {
                SafeLog("tank mount", ex);
                c.NextSpawnTick = now + 5000;
            }
        }

        // ---------- driving: the owner's paths, fights committed to, never stuck ----------
        sealed class TankDrive { public int LastCombat; public short X, Y; public int Since, Stage, ForceUntil; }
        readonly Dictionary<Bots.Bot, TankDrive> _tankDrive = new Dictionary<Bots.Bot, TankDrive>();

        TankDrive DriveOf(Bots.Bot b, int now)
        {
            TankDrive t;
            if (!_tankDrive.TryGetValue(b, out t))
                _tankDrive[b] = t = new TankDrive { X = b._state.positionX, Y = b._state.positionY, Since = now };
            return t;
        }

        /// <summary>Room (tiles) a tank needs on its route: its collision circle (Trident / Leviathan / Rapier 5, Rhino 4, Grizzly 3).</summary>
        static int TankRoomNeed(Bots.Bot b)
        {
            int r = b != null && b._type != null ? b._type.PhysicalRadius : 48;
            return Math.Max(2, Math.Min(8, (r + 15) / 16));
        }

        static bool TankNodeUsable(int i, int need)
        {
            if (TankRouteRoom[i] < need) return false;
            byte[] e = TankRouteEdgeRoom[i];
            for (int k = 0; k < e.Length; k++)
                if (e[k] >= need && TankRouteRoom[TankRoute.Next[i][k]] >= need) return true;
            return false;
        }

        /// <summary>The nearest waypoint with room for this tank (and a link on with room).</summary>
        static int TankNearestNode(int need, Helpers.ObjectState at)
        {
            int best = -1; double bd = double.MaxValue;
            for (int i = 0; i < TankRoute.X.Length; i++)
            {
                if (!TankNodeUsable(i, need)) continue;
                double dx = TankRoute.X[i] * 16 + 8 - at.positionX, dy = TankRoute.Y[i] * 16 + 8 - at.positionY, d = dx * dx + dy * dy;
                if (d < bd) { bd = d; best = i; }
            }
            return best >= 0 ? best : NearestRouteNode(TankRoute, at);
        }

        /// <summary>On along the line (the Harriers' walker), only by links with room for this tank; a dead end turns round.</summary>
        int TankNextNode(RouteWalk w, Bots.Bot b, int need)
        {
            short[] nb = TankRoute.Next[w.Node];
            byte[] er = TankRouteEdgeRoom[w.Node];
            double hx = 0, hy = 0;
            if (w.Prev >= 0) { hx = TankRoute.X[w.Node] - TankRoute.X[w.Prev]; hy = TankRoute.Y[w.Node] - TankRoute.Y[w.Prev]; }
            double hl = Math.Sqrt(hx * hx + hy * hy);
            int best = -1; double bs = double.MinValue;
            Random rnd = _arena._rand;
            for (int k = 0; k < nb.Length; k++)
            {
                int n = nb[k];
                if (er[k] < need || TankRouteRoom[n] < need || w.Recent.Contains((short)n) || n == w.Prev)
                    continue;
                double dx = TankRoute.X[n] - TankRoute.X[w.Node], dy = TankRoute.Y[n] - TankRoute.Y[w.Node], dl = Math.Sqrt(dx * dx + dy * dy);
                double score = (hl > 0 && dl > 0 ? (hx * dx + hy * dy) / (hl * dl) : 0) + rnd.NextDouble() * 0.6;
                if (score > bs) { bs = score; best = n; }
            }
            if (best >= 0)
                return best;
            w.Recent.Clear();
            if (w.Prev >= 0)
                return w.Prev;
            return TankNearestNode(need, b._state);
        }

        bool IsTankDriver(Bots.Bot b)
        {
            return b != null && b.DrivesSeat && IsTankCrewTeam(b._team) && !b.IsDead;
        }

        /// <summary>A tank driver noting it is fighting (from its poll) - it stays in the fight while there's action.</summary>
        public void NoteTankCombat(Bots.Bot b, int now)
        {
            if (IsTankDriver(b))
                DriveOf(b, now).LastCombat = now;
        }

        /// <summary>
        /// A tank driver out of a fight for TankQuietMs: where it drives next on the owner's route (the Harriers' walker:
        /// on along the line, a bit of chance at forks, never straight back unless a dead end). Null = not a tank driver, or
        /// still in / just out of a fight (it holds there and decides).
        /// </summary>
        public Helpers.ObjectState TankRouteGoal(Bots.Bot b, int now)
        {
            try
            {
                if (!IsTankDriver(b))
                    return null;
                TankDrive t = DriveOf(b, now);
                if (t.LastCombat != 0 && now - t.LastCombat < TankQuietMs)
                    return null;
                RouteWalk w;
                _routeWalk.TryGetValue(b, out w);
                int need = TankRoomNeed(b);
                if (w == null || w.Route != TankRoute)
                {
                    w = new RouteWalk { Route = TankRoute, Node = TankNearestNode(need, b._state), LastProgressTick = now, LastX = b._state.positionX, LastY = b._state.positionY };
                    _routeWalk[b] = w;
                }
                Helpers.ObjectState goal = RouteNodeRaw(TankRoute, w.Node);
                if (Helpers.distanceTo(b._state.positionX, b._state.positionY, w.LastX, w.LastY) > 48)
                {
                    w.LastX = b._state.positionX; w.LastY = b._state.positionY; w.LastProgressTick = now;
                }
                bool slow = now - w.LastProgressTick > 6000;
                if (Helpers.distanceTo(b._state, goal) <= 96 || slow)
                {
                    int next = TankNextNode(w, b, need);
                    w.Recent.Enqueue(w.Node);
                    while (w.Recent.Count > 8) w.Recent.Dequeue();
                    w.Prev = w.Node;
                    w.Node = next;
                    w.LastProgressTick = now;
                    goal = RouteNodeRaw(TankRoute, w.Node);
                }
                return goal;
            }
            catch (Exception ex) { SafeLog("tank route", ex); return null; }
        }

        /// <summary>
        /// First in a tank driver's poll: one that has hardly moved for 7 s (in a fight or not) drives back to the route; still
        /// stuck 8 s later it is put on the nearest waypoint (only where no player sees it jump). Null = fine.
        /// </summary>
        public Helpers.ObjectState TankUnstickGoal(Bots.Bot b, int now)
        {
            try
            {
                if (!IsTankDriver(b))
                    return null;
                TankDrive t = DriveOf(b, now);
                if (Helpers.distanceTo(b._state.positionX, b._state.positionY, t.X, t.Y) > HarrierStuckMoveRaw)
                {
                    t.X = b._state.positionX; t.Y = b._state.positionY; t.Since = now;
                    if (t.Stage == 1 && now - t.ForceUntil >= 0)
                        t.Stage = 0;
                    return t.Stage == 1 ? RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state)) : null;
                }
                // (planted on purpose in a fight with a target in sight: not stuck - it commits; 12 s then it moves anyway)
                int limit = t.LastCombat != 0 && now - t.LastCombat < 1500 ? 12000 : HarrierStuckMs;
                if (t.Stage == 0)
                {
                    if (now - t.Since < limit)
                        return null;
                    t.Stage = 1;
                    t.ForceUntil = now + 10000;
                    _routeWalk.Remove(b);
                    Log.write(TLog.Normal, "[Eol] Tank crews: {0} stuck at {1},{2} - back to the route.", b._alias, b._state.positionX / 16, b._state.positionY / 16);
                    return RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state));
                }
                if (now - t.Since >= limit + HarrierStuckWarpMs)
                {
                    Helpers.ObjectState n = RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state));
                    Helpers.ObjectState to = findOpenWarpBot(_arena, n.positionX, n.positionY, 200, 56) ?? n;
                    if (!PlayerNear(b._state.positionX, b._state.positionY, HarrierUnseenRaw) && !PlayerNear(to.positionX, to.positionY, HarrierUnseenRaw))
                    {
                        WarpBot(b, to);
                        try { b.Navigation?.Clear(); } catch { }
                        Log.write(TLog.Normal, "[Eol] Tank crews: {0} still stuck - put on the route at {1},{2}.", b._alias, to.positionX / 16, to.positionY / 16);
                    }
                    _routeWalk.Remove(b);
                    t.Stage = 0; t.Since = now; t.X = b._state.positionX; t.Y = b._state.positionY;
                    return null;
                }
                return RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state));
            }
            catch (Exception ex) { SafeLog("tank unstick", ex); return null; }
        }

        /// <summary>
        /// Bot.Death: a tank's driver killed = the vehicle destroyed - the crew gets out on the spot (no kill reward for the
        /// vehicle, no death for the crew). True = it was one.
        /// </summary>
        bool OnTankLost(Bots.Bot dead)
        {
            if (dead == null || !IsTankCrewTeam(dead._team))
                return false;
            TankCrew c = _tankCrews.Find(x => ReferenceEquals(x.Driver, dead));
            if (c == null)
                return false;
            // (2026-12-05, owner: "the zone crashed ... make sure that does not happen") the wreck, the crew on foot and the
            // vehicle teardown happen on the next poll - making bots and removing vehicles inside the death hook is what the
            // Harriers queue too (PollPendingHarrierFoot)
            c.LostPending = true;
            return true;
        }

        void DropTankReward(TankCrew c, short x, short y)
        {
            try
            {
                int[] dr = c.Def.Drops;
                if (dr == null)
                    return;
                for (int i = 0; i + 1 < dr.Length; i += 2)
                {
                    ItemInfo it = Itm(dr[i]);
                    if (it != null && dr[i + 1] > 0)
                        _arena.itemSpawn(it, (ushort)dr[i + 1], x, y, 48, null);
                }
            }
            catch (Exception ex) { SafeLog("tank reward", ex); }
        }

        /// <summary>(2026-12-05, owner: "if the gunner dies, have the driver jump out on foot") the gunner was killed in the
        /// turret: the tank goes (no wreck, no reward), the driver jumps out on the spot as the Chief under his name and bounty;
        /// a new gunner comes from the dropship and they build again.</summary>
        void BailTank(TankCrew c, int now)
        {
            try
            {
                RoamingAttacker d = c.Driver, g = c.Rider;
                c.Driver = c.Rider = null;
                c.Gunner = null;
                if (g != null) { g.SeatVehicle = null; g.RideOn = null; }
                short x0 = d != null ? d._state.positionX : (short)0, y0 = d != null ? d._state.positionY : (short)0;
                if (d != null)
                {
                    c.ChiefBounty = BotBountyOf(d);
                    c.ChiefAlias = _arena.HandOverBotAlias(d) ?? c.ChiefAlias;
                    d.SeatVehicle = null;
                    if (!d.IsDead && !d.bCondemned)
                        EnqueueVehicleDespawn(d, force: true);
                }
                if (c.Hull != null && !c.Hull.IsDead && !c.Hull.bCondemned)
                    c.Hull.destroy(true);
                c.Hull = null;
                if (x0 == 0 && y0 == 0)
                    return;
                Helpers.ObjectState at = findOpenWarpBot(_arena, x0, y0, 64) ?? new Helpers.ObjectState { positionX = x0, positionY = y0 };
                c.Chief = NewTankCrewBot(c, ClsChiefEngineer, at, c.ChiefAlias, now);
                c.ChiefCycled = c.GunnerCycled = false;
                c.BuildDoneTick = 0;
                if (c.Chief != null) { lock (_botBounty) _botBounty[c.Chief] = c.ChiefBounty; c.Chief.DisplayBounty = c.ChiefBounty; }
                c.NextSpawnTick = now + 5000;
                Log.write(TLog.Normal, "[Eol] Tank crews: {0}'s gunner was killed - the driver jumped out.", TankName(c));
            }
            catch (Exception ex) { SafeLog("tank bail", ex); }
        }

        void OnTankVehicleLost(TankCrew c, int now)
        {
            RoamingAttacker d = c.Driver, g = c.Rider;
            c.Driver = c.Rider = null;
            short x0 = d != null && d._state != null ? d._state.positionX : (c.Hull != null ? c.Hull._state.positionX : (short)0);
            short y0 = d != null && d._state != null ? d._state.positionY : (c.Hull != null ? c.Hull._state.positionY : (short)0);
            if (d != null)
            {
                c.ChiefBounty = BotBountyOf(d);
                c.ChiefAlias = _arena.HandOverBotAlias(d) ?? c.ChiefAlias;
                d.SeatVehicle = null;
                if (!d.IsDead && !d.bCondemned)
                    EnqueueVehicleDespawn(d, force: true);
            }
            if (g != null)
            {
                c.GunnerBounty = BotBountyOf(g);
                c.GunnerAlias = _arena.HandOverBotAlias(g) ?? c.GunnerAlias;
                g.SeatVehicle = null;
                g.RideOn = null;
                if (!g.IsDead && !g.bCondemned)
                    EnqueueVehicleDespawn(g, force: true);
            }
            if (c.Hull != null && !c.Hull.IsDead && !c.Hull.bCondemned)
                c.Hull.destroy(true);
            c.Hull = null;
            if (x0 == 0 && y0 == 0)
                return;
            DropTankReward(c, x0, y0);
            Helpers.ObjectState a = findOpenWarpBot(_arena, x0, y0, 64) ?? new Helpers.ObjectState { positionX = x0, positionY = y0 };
            Helpers.ObjectState b = findOpenWarpBot(_arena, x0, y0, 96) ?? a;
            c.Chief = NewTankCrewBot(c, ClsChiefEngineer, a, c.ChiefAlias, now);
            c.Gunner = NewTankCrewBot(c, c.Def.GunnerCls, b, c.GunnerAlias, now);
            c.ChiefCycled = c.GunnerCycled = false;   // (back in only after the dropship)
            c.BuildDoneTick = 0;
            if (c.Chief != null) { lock (_botBounty) _botBounty[c.Chief] = c.ChiefBounty; c.Chief.DisplayBounty = c.ChiefBounty; }
            if (c.Gunner != null) { lock (_botBounty) _botBounty[c.Gunner] = c.GunnerBounty; c.Gunner.DisplayBounty = c.GunnerBounty; }
            c.NextSpawnTick = now + 5000;
            Log.write(TLog.Normal, "[Eol] Iron Legion: {0} destroyed - the crew is on foot.", TankName(c));
        }
    }
}
