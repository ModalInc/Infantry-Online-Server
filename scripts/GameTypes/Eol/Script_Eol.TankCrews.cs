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
        public const bool TankCrewsEnabled = false;   // (2026-12-05, owner: "these new vehicles are HORRIBLE. please remove them")
        /// <summary>(2026-12-05, owner: "do the SAME thing as you did for the harrier") true = the tank is a bot like the Harrier
        /// (turret tied to it, gunner in it); false = an engine-made vehicle with the bots sitting in it (*tanks bothull / vehicle).</summary>
        static bool TankBotHull = true;
        /// <summary>(2026-12-05, owner: "just have the driver shoot instead") false = no gunner: the driver fires its gun,
        /// stopping and turning the hull onto the target (as the Leviathan always has).</summary>
        static bool TankGunners = true;   // (owner: "they need a gunner in there ... the driver aims") seated, never fires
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
            public int Crush;            // (2026-12-05) its hull's crush weapon (Crush 1232 / Squish 1233)
            public bool Artillery;       // (2026-12-05) its gun lands at a fixed distance (the Rhino's mortar): it fights from there
        }

        /// <summary>(2026-12-05, owner) the wreck drops: Credit - 10,000 (2025), Large Energizer (107), Large Stim Pack (1652).
        /// (2026-12-05, owner: "actually please remove the credits. they are too easy to kill") no credits any more.</summary>
        const int ItmCredit10k = 2025;

        static readonly TankCrewDef[] TankCrewDefs =
        {
            // (grid: 80 tiles a square - J9 = x 720-799, y 640-719)
            new TankCrewDef { Veh = 139, CloseGun = 1230, FarGun = 1230, GunnerCls = ClsSquadLeader, TeamNo = 0, Crush = 1232, HomeX = 852, HomeY = 747, Drops = new[] { ItmLargeEnergizer, 2 } },   // Trident (852,747 - owner, was J9): 90mm Sabot (2026-12-05: the 90mm HE bursts at a fixed 400 px - it looked like firing at nothing)
            new TankCrewDef { Veh = 130, CloseGun = 3079, FarGun = 3079, GunnerCls = ClsSergeant, TeamNo = 1, Crush = 1233, HomeX = 200, HomeY = 120, Drops = new[] { ItmLargeEnergizer, 1 } },      // Rapier IFV (C2): ASC-Rapier Turret
            new TankCrewDef { Veh = 127, CloseGun = 1228, FarGun = 1228, GunnerCls = ClsCaptain, FixedSeat = true, TeamNo = 2, Crush = 1232, HomeX = 1080, HomeY = 200, Drops = new[] { ItmLargeStimPack, 1 } },   // Leviathan (N3): Magma Plasma Cannon
            new TankCrewDef { Veh = 129, CloseGun = 1225, FarGun = 1225, GunnerCls = ClsLieutenant, TeamNo = 3, Crush = 1232, Artillery = false, HomeX = 360, HomeY = 760, Drops = new[] { ItmLargeStimPack, 2 } },    // Rhino (E10): HE Mortar
            new TankCrewDef { Veh = 128, CloseGun = 1226, FarGun = 1226, GunnerCls = ClsSergeant, TeamNo = 4, Crush = 1233, HomeX = 1160, HomeY = 520, Drops = new[] { ItmLargeStimPack, 1 } },     // Grizzly (O7): VM Plasma Cannon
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
            public bool LostPending;
            public WeaponController CrushGun;
            public int NextCrush;
            public Helpers.ObjectState ArtyTarget;   // the artillery target (set every 250 ms)
            public InfServer.Game.Player StickyTarget; public int StickySince;   // the driver's target, kept 4 s
            public int NextArtyPick;   // (2026-12-05) the driver died: handled on the next poll, never inside the death hook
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
            if (arg == "bothull" || arg == "vehicle")
            {
                TankBotHull = arg == "bothull";
                foreach (TankCrew c in _tankCrews)
                    ClearTankCrew(c);
                player.sendMessage(0, TankBotHull ? "&Tanks: the Harrier way (the tank is a bot, turret + gunner on it) - the crews rebuild." : "&Tanks: engine-made vehicles with the bots in them - the crews rebuild.");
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
                if (c.Driver == null || BotGone(c.Driver) || (c.Hull != null && (c.Hull.IsDead || c.Hull.bCondemned)))
                    continue;
                // (2026-12-05, owner: "make sure they are always shooting. not driving around aimlessly") the gunner busy in a
                // fight counts as the tank's fight - the driver holds and fights instead of driving off along the route
                // (the gunner's fight counts only while it has a player target the driver can drive for - TankGunnerTargetFor;
                // a bot-vs-bot "combat" flag with no target left the driver idling on the spot)
                if (c.Rider != null && !c.Rider.IsDead && c.Rider.ActivePlayerTarget != null && !c.Rider.ActivePlayerTarget.IsDead)
                    NoteTankCombat(c.Driver, now);
                TankCrushPoll(c, now);
                TankArtilleryPoll(c, now);
                if (c.Hull != null)
                {
                    Helpers.ObjectState d = c.Driver._state, h = c.Hull._state;
                    h.positionX = d.positionX; h.positionY = d.positionY; h.positionZ = d.positionZ;
                    h.velocityX = d.velocityX; h.velocityY = d.velocityY; h.velocityZ = d.velocityZ;
                    h.yaw = d.yaw; h.health = d.health;
                    c.Hull.DamageImmuneUntilTick = NonZeroTick(now + 1000);   // (the driver bot takes the hits)
                    c.Hull.propagateState();
                }
                else
                    c.Driver.propagateState();   // (the Harrier way: the turret's server state follows the tank bot)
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
                    if (!BotGone(c.Driver) && (c.Hull == null || (!c.Hull.IsDead && !c.Hull.bCondemned)))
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
                // (2026-12-05: a roomy waypoint - 2 tiles more than it needs; the Leviathan kept wedging at its N3 start)
                Helpers.ObjectState node = RouteNodeRaw(TankRoute, TankNearestNode(Math.Min(8, need + 2), home));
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

                Team team = TankTeamOf(c);
                Vehicle hull = null;
                Vehicle turret = null;
                RoamingAttacker d;
                if (TankBotHull)
                {   // (2026-12-05, owner: "do the SAME thing as you did for the harrier") the Harrier way: the driver bot IS the
                    // tank (MountHarrier), its turret is made and tied to it as its child (AttachHarrierTurret), the gunner sits in it
                    _arena.NextBotAlias = c.ChiefAlias;
                    d = _arena.newBot(typeof(RoamingAttacker), c.Def.Veh, team, null, at, this, null) as RoamingAttacker;
                    _arena.NextBotAlias = null;
                    if (d == null)
                    {
                        c.NextSpawnTick = now + 5000;
                        return;
                    }
                    int tid = vt.ChildVehicles != null && vt.ChildVehicles.Length > 0 ? vt.ChildVehicles[0] : 0;
                    VehInfo tt = tid > 0 ? _arena._server._assets.getVehicleByID(tid) : null;
                    if (tt != null)
                    {
                        Helpers.ObjectState st = new Helpers.ObjectState { positionX = d._state.positionX, positionY = d._state.positionY, yaw = d._state.yaw };
                        RoamingAttacker hb = d;
                        turret = _arena.newVehicle(tt, team, null, st, delegate (Vehicle v) { v._parent = hb; v._parentSlot = 0; });
                        if (turret != null)
                            d._childs.Add(turret);
                    }
                }
                else
                {   // (the other way - *tanks vehicle: an engine-made vehicle with the driver sitting in it)
                    hull = _arena.newVehicle(vt, team, null, at);
                    if (hull == null)
                    {
                        c.NextSpawnTick = now + 5000;
                        return;
                    }
                    _arena.NextBotAlias = c.ChiefAlias;
                    d = _arena.newBot(typeof(RoamingAttacker), c.Def.Veh, team, null, at, this, null) as RoamingAttacker;
                    _arena.NextBotAlias = null;
                    if (d == null)
                    {
                        hull.destroy(true);
                        c.NextSpawnTick = now + 5000;
                        return;
                    }
                    d.WireBaseTypeId = (ushort)ClsChiefEngineer;
                    d.SeatVehicle = hull;
                    turret = hull._childs != null && hull._childs.Count > 0 ? hull._childs[0] : null;
                }
                c.Hull = hull;
                d.IsTankDriverBot = true;
                // (2026-12-05, owner: "make all of them the same defence squishyness as the harrier") the Harrier's armour
                d.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);
                EquipCloseFar(d, c.Def.CloseGun, c.Def.FarGun);
                d.SkillModeOverride = "elite";   // (owner: "make the vehicles aim at ELITE level")
                d.HoldFire = true;    // (owner 2026-12-05: "have the gunner aim like the harrier" - the driver only drives)
                d.bRespawn = false;
                d.ShowHealthToAll = true;
                d.DamageImmuneUntilTick = NonZeroTick(now + 1500);
                lock (_botBounty) _botBounty[d] = c.ChiefBounty;
                d.DisplayBounty = c.ChiefBounty;
                if (_bots == null)
                    _bots = new List<Bots.Bot>();
                _bots.Add(d);
                c.Driver = d;
                c.CrushGun = null;   // (a new driver: its own crush weapon)

                // the gunner, in the turret (as the Harrier's: SpawnHarrierRider)
                if (turret != null && TankGunners)
                {
                    _arena.NextBotAlias = c.GunnerAlias;
                    RoamingAttacker g = _arena.newBot(typeof(RoamingAttacker), (ushort)c.Def.GunnerCls, team, null, at, this, null) as RoamingAttacker;
                    _arena.NextBotAlias = null;
                    if (g != null)
                    {
                        g.RideOn = d;
                        g.SeatVehicle = turret;
                        EquipCloseFar(g, c.Def.CloseGun, c.Def.FarGun);
                        g.SkillModeOverride = "elite";
                        g.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);
                        g.ShowHealthToAll = true;
                        g.HoldFire = false;   // (the gunner aims and fires from the turret, as the Harrier's gunner)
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
                    vt.Name, Helpers.posToLetterCoord(at.positionX, at.positionY), (hull ?? d)._childs != null ? (hull ?? d)._childs.Count : 0);
            }
            catch (Exception ex)
            {
                SafeLog("tank mount", ex);
                c.NextSpawnTick = now + 5000;
            }
        }

        /// <summary>
        /// (2026-12-05, owner: "make sure that it can also use that stomp action the slick had, in case people run on top of it,
        /// have all the new vehicles do that") an enemy on top of / right against the tank: the driver fires the hull's crush
        /// weapon (Crush / Squish - a short-range splash at the tank) like a player driving it would, whatever the gunner does.
        /// </summary>
        void TankCrushPoll(TankCrew c, int now)
        {
            RoamingAttacker d = c.Driver;
            if (d == null || d.IsDead || c.Def.Crush == 0 || now - c.NextCrush < 0)
                return;
            c.NextCrush = now + 250;
            // (2026-12-05, owner: "the stomp ... is killing bots from far away. make sure its only underneath where the collision
            // circle is") only enemies UNDER the vehicle's circle set it off, and only bots under it are hurt
            int reach = d._type != null ? Math.Max(24, (int)d._type.PhysicalRadius) : 48;
            bool playerUnder = false;
            foreach (InfServer.Game.Player p in _arena.getPlayersInRange(d._state.positionX, d._state.positionY, reach))
                if (p != null && !p.IsDead && !p.IsSpectator && p._team != d._team && Helpers.distanceTo(p._state, d._state) <= reach) { playerUnder = true; break; }
            List<Bots.Bot> botsUnder = new List<Bots.Bot>();
            foreach (Bots.Bot b in _arena.ActiveBots)
            {
                if (b == null || b == d || b.IsDead || b.bCondemned || b._team == d._team || b.RideOn != null || b._state == null)
                    continue;
                if (Helpers.distanceTo(b._state, d._state) <= reach)
                    botsUnder.Add(b);
            }
            if (!playerUnder && botsUnder.Count == 0)
                return;
            if (c.CrushGun == null)
            {
                ItemInfo it = Itm(c.Def.Crush);
                if (it == null) return;
                WeaponController w = new WeaponController(d._state, new WeaponController.WeaponSettings());
                if (!w.equip(it)) return;
                w.Owner = d;
                c.CrushGun = w;
            }
            if (!c.CrushGun.ableToFire())
                return;
            // fired straight - no aiming or turning: it bursts at the tank itself (players' clients work out their own damage)
            d._itemUseID = c.CrushGun.ItemID;
            c.CrushGun.shotFired();
            d.NoteWeaponFired(c.CrushGun);
            ItemInfo.Projectile cp = c.CrushGun.Projectile;
            if (cp != null)
                foreach (Bots.Bot b in botsUnder)
                {
                    b.NoteHurtBy(d);
                    b.applyBotHit(cp);   // (only the bots under it)
                }
            c.NextCrush = now + 900;
        }

        // ---------- (2026-12-05, owner: the Rhino "cant aim" - "use the same logic for the harrier GL, how the harrier moves away
        // and then fires") artillery: the Rhino HE Mortar is aimed by the player's cursor in the client (fire angle -1000) - a
        // bot's shell always flies its full distance (~2,500 px). So the Rhino picks a target up to 3,200 px off (no line of
        // sight needed - it lobs over walls), its driver gets to the landing distance (+-300) and holds, and its gunner fires
        // only from there; it never fires the mortar at anything close (the gunner's own fight code is held off).
        const int ArtyPickRaw = 3200, ArtyWindowRaw = 300, ArtyMinRaw = 420;
        /// <summary>(test) *rhinopitch N: a fixed turret elevation for the Rhino's mortar (-1 = worked out from the distance).</summary>
        int _rhinoPitchOverride = -1;

        /// <summary>
        /// (2026-12-05, owner: "have the rhino shoot the mortar at the close range as in putting the angle down as much as
        /// possible so its a short distance") the turret elevation (Bot.SeatPitch, sent with the seat; 240 = a full circle,
        /// as the yaw) for a shell to land this far: a lob from the ground, range = full * sin(2 x angle) - flat = short, 45
        /// degrees (30) = the full ~2,500 px. To be calibrated in game with *rhinopitch.
        /// </summary>
        byte ArtyPitchFor(double dist, int full)
        {
            if (_rhinoPitchOverride >= 0)
                return (byte)_rhinoPitchOverride;
            double f = Math.Max(0, Math.Min(1, dist / Math.Max(1, full)));
            double deg = Math.Asin(f) * 0.5 * 180 / Math.PI;
            return (byte)Math.Round(deg * 240.0 / 360.0);
        }

        bool TryRhinoPitchCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (!cmd.Equals("rhinopitch"))
                return false;
            if (!IsEolModerator(player)) { player.sendMessage(-1, "Moderators only."); return true; }
            int v;
            _rhinoPitchOverride = int.TryParse((payload ?? "").Trim(), out v) && v >= 0 && v <= 255 ? v : -1;
            player.sendMessage(0, _rhinoPitchOverride < 0 ? "&Rhino mortar elevation: worked out from the distance." : "&Rhino mortar elevation fixed at " + _rhinoPitchOverride + ".");
            return true;
        }

        static int ArtyLandingRaw(Bots.Bot gunner)
        {
            ItemInfo it = gunner != null ? (gunner._weaponFarItem ?? gunner._weaponCloseItem) : null;
            int r = BotWeaponUtil.GetCombatRangeRaw(it);
            return r > 0 ? r : 2500;
        }

        void TankArtilleryPoll(TankCrew c, int now)
        {
            if (!c.Def.Artillery || c.Driver == null || c.Rider == null || c.Rider.IsDead)
                return;
            c.Rider.HoldFire = true;   // (its own fight code never fires the mortar at close range)
            if (now - c.NextArtyPick >= 0)
            {
                c.NextArtyPick = now + 250;
                c.ArtyTarget = PickArtyTarget(c.Driver);
            }
            if (c.ArtyTarget == null)
                return;
            NoteTankCombat(c.Driver, now);
            double dist = Helpers.distanceTo(c.Driver._state, c.ArtyTarget);
            int land = ArtyLandingRaw(c.Rider);
            // (with the turret's elevation the shell can land anywhere from close to its full distance)
            c.Rider.SeatPitch = ArtyPitchFor(dist, land);
            if (dist < ArtyMinRaw || dist > land + ArtyWindowRaw || c.Rider._weaponFar == null)
                return;
            c.Rider.HoldFire = false;
            try { BotCombat.TryAimAndFire(c.Rider, c.Rider._weaponFar, c.ArtyTarget, requireLineOfSight: false); }
            finally { c.Rider.HoldFire = true; }
        }

        /// <summary>The nearest enemy (player, else bot - not one sitting in a vehicle) within ArtyPickRaw of the driver.</summary>
        Helpers.ObjectState PickArtyTarget(RoamingAttacker d)
        {
            Helpers.ObjectState best = null;
            double bd = ArtyPickRaw;
            foreach (InfServer.Game.Player p in _arena.PlayersIngame)
            {
                if (p == null || p.IsDead || p.IsSpectator || p._team == d._team || p._state == null)
                    continue;
                if (_eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY))
                    continue;
                double dd = Helpers.distanceTo(d._state, p._state);
                if (dd < bd) { bd = dd; best = p._state; }
            }
            if (best != null)
                return best;
            bd = ArtyPickRaw;
            foreach (Bots.Bot b in _arena.ActiveBots)
            {
                if (b == null || b == d || b.IsDead || b.bCondemned || b._team == d._team || b._state == null || b.SeatVehicle != null)
                    continue;
                double dd = Helpers.distanceTo(d._state, b._state);
                if (dd < bd) { bd = dd; best = b._state; }
            }
            return best;
        }

        /// <summary>First in an artillery driver's poll: true = it is moving to / holding at its target's landing distance.</summary>
        public bool TankArtilleryMove(RoamingAttacker d, int now)
        {
            if (d == null || !d.IsTankDriverBot || !IsTankCrewTeam(d._team))
                return false;
            TankCrew c = _tankCrews.Find(x => ReferenceEquals(x.Driver, d));
            if (c == null || !c.Def.Artillery || c.ArtyTarget == null)
                return false;
            Helpers.ObjectState t = c.ArtyTarget;
            double dist = Helpers.distanceTo(d._state, t);
            int land = ArtyLandingRaw(c.Rider);
            if (dist > land * 0.9)
            {   // too far: drive towards it on a path
                InfServer.Script.GameType_Eol.EolNav.Approach(d, t, EolHqPatrol.MakeLineClearPendingSeek(d, () => t), new BotNavigateOptions
                {
                    RequeueMinMs = 1500,
                    PathStartIndex = 0,
                    Priority = PathPriority.Combat,
                });
                return true;
            }
            if (dist < ArtyMinRaw + 80)
            {   // too close even for a flat shot: drive away, if there's room
                double dx = d._state.positionX - t.positionX, dy = d._state.positionY - t.positionY, dl = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                Helpers.ObjectState away = new Helpers.ObjectState { positionX = (short)(d._state.positionX + dx / dl * 400), positionY = (short)(d._state.positionY + dy / dl * 400) };
                if (WideLineClearFor(d, away))
                    SteerStraight(d, away.positionX, away.positionY);
                else
                    InfServer.Script.GameType_Eol.EolNav.Approach(d, away, EolHqPatrol.MakeLineClearPendingSeek(d, () => away), new BotNavigateOptions
                    {
                        RequeueMinMs = 1500,
                        PathStartIndex = 0,
                        Priority = PathPriority.Combat,
                    });
                return true;
            }
            d.HoldPosition();   // (at the landing distance: the gunner fires)
            return true;
        }

        // ---------- driving: the owner's paths, fights committed to, never stuck ----------
        sealed class TankDrive { public int LastCombat; public short X, Y; public int Since, Stage, ForceUntil, EscapeNode = -1; }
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
            return b is RoamingAttacker ra && ra.IsTankDriverBot && IsTankCrewTeam(b._team) && !b.IsDead;
        }

        /// <summary>(2026-12-05) the target this tank driver should drive for when it has none itself: its gunner's (the gunner
        /// had a target, the route paused, and the driver sat still with nothing to drive at - "stuck"). Null = none.</summary>
        public Helpers.ObjectState TankGunnerTargetFor(Bots.Bot driver)
        {
            if (!IsTankDriver(driver))
                return null;
            TankCrew c = _tankCrews.Find(x => ReferenceEquals(x.Driver, driver));
            if (c == null || c.Rider == null || c.Rider.IsDead)
                return null;
            int now = Environment.TickCount;
            // (2026-12-05, owner: "is it because its changing target too quick?") the driver keeps one target at least 4 s
            if (c.StickyTarget != null && !c.StickyTarget.IsDead && !c.StickyTarget.IsSpectator && c.StickyTarget._state != null
                && now - c.StickySince < 4000)
                return c.StickyTarget._state;
            InfServer.Game.Player p = c.Rider.ActivePlayerTarget;
            if (p != null && !p.IsDead && !p.IsSpectator && p._state != null)
            {
                if (!ReferenceEquals(p, c.StickyTarget)) { c.StickyTarget = p; c.StickySince = now; }
                return p._state;
            }
            c.StickyTarget = null;
            return null;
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
        /// <summary>(2026-12-05, owner: "make sure none get stuck on physics") 3 s barely moving = stuck (was 7); 4 s later it is
        /// put on the route out of sight; after 10 s stuck in all, put there even in sight (a hop beats a stuck tank).</summary>
        // (2026-12-05, owner: the Trident "jumping around") the slow tanks (Trident 1,000 / Leviathan 1,200 top speed) turning on
        // the spot cover under 48 px in 3 s - the rescue took that for stuck and kept hauling / teleporting them. Stuck now =
        // under 24 px in 6 s; the move onto the route only where no player sees it, never in view.
        const int TankStuckMs = 6000, TankStuckWarpMs = 5000, TankStuckMoveRaw = 24;

        /// <summary>The nearest waypoint with room for this tank that it can drive STRAIGHT to with its whole body (none: the nearest).</summary>
        int TankEscapeNode(Bots.Bot b)
        {
            int need = TankRoomNeed(b), best = -1; double bd = double.MaxValue;
            for (int i = 0; i < TankRoute.X.Length; i++)
            {
                if (TankRouteRoom[i] < need) continue;
                double dx = TankRoute.X[i] * 16 + 8 - b._state.positionX, dy = TankRoute.Y[i] * 16 + 8 - b._state.positionY, d = dx * dx + dy * dy;
                if (d >= bd || d > 900 * 900) continue;
                if (!WideLineClearFor(b, RouteNodeRaw(TankRoute, i))) continue;
                bd = d; best = i;
            }
            return best >= 0 ? best : TankNearestNode(need, b._state);
        }

        public Helpers.ObjectState TankUnstickGoal(Bots.Bot b, int now)
        {
            try
            {
                if (!IsTankDriver(b))
                    return null;
                TankDrive t = DriveOf(b, now);
                // (2026-12-05) holding still in a fight is on purpose (the turret does the work): never "stuck" then - the
                // rescue moved fighting tanks onto the route, which showed as a jump
                if (t.LastCombat != 0 && now - t.LastCombat < TankQuietMs + 500)
                {   // (also the quiet pause after a fight before it drives on - that is on purpose too)
                    t.X = b._state.positionX; t.Y = b._state.positionY; t.Since = now; t.Stage = 0;
                    return null;
                }
                if (Helpers.distanceTo(b._state.positionX, b._state.positionY, t.X, t.Y) > TankStuckMoveRaw)
                {
                    t.X = b._state.positionX; t.Y = b._state.positionY; t.Since = now;
                    if (t.Stage == 1 && now - t.ForceUntil >= 0)
                        t.Stage = 0;
                    return t.Stage == 1 ? RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state)) : null;
                }
                // (planted on purpose in a fight with a target in sight: not stuck - it commits; 12 s then it moves anyway)
                int limit = TankStuckMs;
                if (t.Stage == 0)
                {
                    if (now - t.Since < limit)
                        return null;
                    t.Stage = 1;
                    t.ForceUntil = now + 10000;
                    _routeWalk.Remove(b);
                    t.EscapeNode = TankEscapeNode(b);
                    Log.write(TLog.Normal, "[Eol] Tank crews: {0} stuck at {1},{2} - out to waypoint {3},{4}.", b._alias, b._state.positionX / 16, b._state.positionY / 16,
                        TankRoute.X[t.EscapeNode], TankRoute.Y[t.EscapeNode]);
                    return RouteNodeRaw(TankRoute, t.EscapeNode);
                }
                if (now - t.Since >= limit + TankStuckWarpMs)
                {
                    Helpers.ObjectState n = RouteNodeRaw(TankRoute, TankNearestNode(TankRoomNeed(b), b._state));
                    Helpers.ObjectState to = findOpenWarpBot(_arena, n.positionX, n.positionY, 200, 56) ?? n;
                    bool unseen = !PlayerNear(b._state.positionX, b._state.positionY, HarrierUnseenRaw) && !PlayerNear(to.positionX, to.positionY, HarrierUnseenRaw);
                    if (unseen)
                    {
                        WarpBot(b, to);
                        try { b.Navigation?.Clear(); } catch { }
                        Log.write(TLog.Normal, "[Eol] Tank crews: {0} still stuck - put on the route at {1},{2}.", b._alias, to.positionX / 16, to.positionY / 16);
                    }
                    _routeWalk.Remove(b);
                    t.Stage = 0; t.Since = now; t.X = b._state.positionX; t.Y = b._state.positionY;
                    return null;
                }
                return RouteNodeRaw(TankRoute, t.EscapeNode >= 0 ? t.EscapeNode : TankNearestNode(TankRoomNeed(b), b._state));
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
