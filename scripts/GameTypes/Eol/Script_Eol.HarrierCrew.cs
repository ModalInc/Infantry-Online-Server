using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-11-26, owner: "make another team of 4. These guys have a chief engy and a gunner for both vehicles [the Harrier
    /// GV-s and the Harrier GV-s A2]. the harrier themselves should be able to fly over green physics and they should have
    /// really good aim ... put them on low life thugs" / "people cannot join them" / "if their vehicle dies, they are on foot
    /// (similar to how the vehicle team works)" / "the gunners can be a command class. Like Squad Lead and sarge" / "but 2
    /// chief engys" / "if they die, they spawn in the dropship, and when they come out chief and the command both get
    /// somewhere and then the chief engy makes the harrier, and they both get in")
    ///
    /// Low Life Thugs (botTeam6, bot-only): two crews of 2.
    ///   - Crew 1: Chief Engineer + Squad Leader, Harrier GV-s (Kamenev SCV mk2 + LAW Launcher).
    ///   - Crew 2: Chief Engineer + Sergeant, Harrier GV-s A2 (Flak Shell Launcher + A2 Grenade Launcher).
    /// A crew starts in the dropship; once both are out (they land together), the Chief Engineer builds the Harrier on the
    /// spot (HarrierBuildMs) and both get in: one Harrier bot under the Chief's name, the gunner's guns, "ultra" aim (the
    /// assassins' - the best there is). A bot IS its vehicle here, so the gunner rides inside it.
    /// Harrier destroyed: both get out on the spot (same names) and fight on foot; each one killed comes back through the
    /// dropship, and when both have been round and are out again they build a new Harrier.
    /// The Harriers' hover height (LowZ 17) is over green physics (16): bots fly over it like the boards do (BotCombat).
    /// </summary>
    public partial class Script_Eol
    {
        public const bool HarrierCrewEnabled = true;
        const ushort VehHarrierGvs = 121, VehHarrierGvsA2 = 126;
        const int HarrierBuildMs = 4000;
        const int HarrierCrewSize = 4;
        /// <summary>(2026-11-26, owner: "i threw a grenade at one and nothing happen. just make it so they are similar to Turrets
        /// the damage they take. lets use for example a Autogun AT") the bot Harriers take hits with the Auto Turret - AT's
        /// armour (veh 413): explosive 5,000 ignore + 1 %, everything else 12,000 + 75 % - on their own 300 HP.</summary>
        const ushort VehHarrierBotArmour = 413;
        /// <summary>(2026-11-26, owner: "there should be TWO names under the vehicle" / "it should stack and each have their own
        /// BTY") the gunner rides in the Harrier as its own bot in its own class (Squad Leader / Sergeant - the gunner in the
        /// hatch), kept on the hull every tick by the engine (Bot.RideOn), with its own name and bounty. It can't be hurt there;
        /// the Harrier takes the hits and fires the guns. (Special gunner vehicles - no body, or the turret's sprite on a class -
        /// crashed the clients: never give a class vehicle a non-person sprite.)</summary>
        const short RiderOffsetY = 0;
        /// <summary>(2026-11-26, owner: "we were so close before?? it was Name & Name") off: the Harrier carries both names
        /// ("Chief & Gunner"), which works on every client; a stacked second line needs a second bot, and every bodiless way of
        /// doing that crashed the clients.</summary>
        /// <summary>(2026-12-05, owner: "i noticed the driver shoots not the gunner so the turret wasnt moving") on again: the
        /// gunner now sits IN the turret seat like a player gunner (engine Bot.SeatVehicle) - the turret turns with its aim and
        /// fires its guns; the Harrier (the Chief) only drives (Bot.HoldFire). Two names: driver and gunner, each with its bounty.</summary>
        const bool HarrierRiderEnabled = true;
        const int ItmKamenevScv = 3070, ItmLawLauncher = 3071, ItmFlakShell = 3074, ItmA2GrenadeLauncher = 3075;

        sealed class HarrierCrew
        {
            public ushort HarrierVeh;
            public int GunnerCls;
            public int CloseGun, FarGun, MiscGun;   // (MiscGun: the bots' third slot - a short burst every 8-14 s)
            public int VehicleGun;   // (2026-12-05) fired only at vehicles (GV-s: the LAW, A2: the flak GL); the main gun is for soldiers
            public RoamingAttacker Harrier, Chief, Gunner;
            public Vehicle Turret;   // (2026-11-26) the Harrier's turret piece, on top of the bot (the gunner's seat)
            public string ChiefAlias;   // the crew's own names while they are in the Harrier
            public RoamingAttacker Rider;   // (2026-11-26) the gunner riding in it (its own name and bounty)
            public int GunnerBounty;
            public string GunnerAlias;
            public bool ChiefCycled, GunnerCycled;   // been through the dropship since they got out of the Harrier
            public Helpers.ObjectState BuildSpot;
            public int BuildDoneTick, NextSpawnTick;
            public string Sector;   // (2026-11-26) the sector it spawned in - its Harrier drives that sector's route
            public int TeamNo;       // (2026-11-27) 0 = Low Life Thugs, 1 = the second Harrier team (HarrierTeam2Name)
            public string HomeSector;   // (2026-11-27) open world: the crew always lands, and drives, in this sector
            public bool FixedType;   // (2026-12-05) always its own type (not the random GV-s / A2 pick)
            public short[] SpawnTile;   // (2026-11-26, owner: "spawn at different spawn points") the owner's point it last used
            public int SectorSince;     // (2026-12-09) when it started on this sector's route - it moves on to another sector after a while
        }

        // ---------- (2026-11-26, owner) spawn points and routes ----------
        /// <summary>The owner's spawn points (tiles) per sector: the crew lands at one of them, in an open sector.</summary>
        static readonly Dictionary<string, short[][]> HarrierSpawnTiles = new Dictionary<string, short[][]>(StringComparer.OrdinalIgnoreCase)
        {
            { "Sector A", new[] { new short[] { 10, 326 }, new short[] { 564, 9 }, new short[] { 737, 401 } } },
            { "Sector B", new[] { new short[] { 8, 640 }, new short[] { 619, 749 } } },
            { "Sector C", new[] { new short[] { 652, 746 }, new short[] { 1075, 853 }, new short[] { 1369, 392 }, new short[] { 1369, 238 }, new short[] { 671, 62 } } },
        };

        sealed class RouteWalk { public HarrierRoute Route; public int Node, Prev = -1, LastProgressTick; public short LastX, LastY; public readonly Queue<int> Recent = new Queue<int>(); }
        readonly Dictionary<Bots.Bot, RouteWalk> _routeWalk = new Dictionary<Bots.Bot, RouteWalk>();

        static HarrierRoute RouteOf(string sector)
        {
            foreach (HarrierRoute r in HarrierRoutes) if (string.Equals(r.Sector, sector, StringComparison.OrdinalIgnoreCase)) return r;
            return null;
        }

        bool SectorOpen(string sector) { return _eol != null && _eol._activeSectors != null && sector != null && _eol._activeSectors.Contains(sector); }

        static Helpers.ObjectState RouteNodeRaw(HarrierRoute r, int i)
        {
            return new Helpers.ObjectState { positionX = (short)(r.X[i] * 16 + 8), positionY = (short)(r.Y[i] * 16 + 8) };
        }

        /// <summary>
        /// A Low Life Thugs Harrier out of a fight: where it drives next on its sector's route (the owner's drawn lines -
        /// Script_Eol.HarrierRoutes.cs). At each waypoint it carries on along the line (the way it's facing, a bit of chance
        /// at forks), never straight back unless it's a dead end. Null = not a Harrier / no open route.
        /// </summary>
        public Helpers.ObjectState HarrierRouteGoal(Bots.Bot b, int now)
        {
            try { return HarrierRouteGoalInner(b, now); }
            catch (Exception ex) { SafeLog("harrier route", ex); return null; }
        }

        void SafeLog(string what, Exception ex)
        {
            int now = Environment.TickCount, last;
            if (!_safeRunLogged.TryGetValue(what, out last) || now - last > 30000)
            {
                _safeRunLogged[what] = now;
                Log.write(TLog.Exception, "[Eol] {0} failed (logged once per 30 s): {1}", what, ex);
            }
        }

        const int HarrierSectorStayMs = 4 * 60000;   // (2026-12-09) minutes on one sector's route before driving on to another

        Helpers.ObjectState HarrierRouteGoalInner(Bots.Bot b, int now)
        {
            if (b == null || b._state == null || b._type == null || !IsHarrierVeh(b._type.Id) || !IsHarrierCrewTeam(b._team))
                return null;
            HarrierCrew crew = _harrierCrews.Find(c => ReferenceEquals(c.Harrier, b));
            RouteWalk w;
            _routeWalk.TryGetValue(b, out w);
            // (2026-12-09, owner: "they ride aroudn the whole map") after HarrierSectorStayMs on one sector's route it heads for
            // another open sector's route (the farther ones first), so over time it covers the whole map
            if (crew != null && crew.Sector != null && crew.SectorSince != 0 && now - crew.SectorSince > HarrierSectorStayMs)
            {
                List<string> others = new List<string>();
                foreach (HarrierRoute r in HarrierRoutes)
                    if (r.Sector != crew.Sector && SectorOpen(r.Sector) && !others.Contains(r.Sector)) others.Add(r.Sector);
                if (others.Count > 0)
                {
                    crew.Sector = others[_arena._rand.Next(others.Count)];
                    _routeWalk.Remove(b);
                    w = null;
                }
                crew.SectorSince = now;
            }
            if (crew != null && crew.SectorSince == 0)
                crew.SectorSince = now;
            string sector = crew != null && SectorOpen(crew.Sector) ? crew.Sector : null;
            if (sector == null)
            {   // its sector closed (or none yet): the open sector's route nearest to it
                double bestD = double.MaxValue;
                foreach (HarrierRoute r in HarrierRoutes)
                {
                    if (!SectorOpen(r.Sector)) continue;
                    double d = Helpers.distanceTo(b._state, RouteNodeRaw(r, NearestRouteNode(r, b._state)));
                    if (d < bestD) { bestD = d; sector = r.Sector; }
                }
                if (sector == null)
                    return null;
                if (crew != null) crew.Sector = sector;
            }
            HarrierRoute route = RouteOf(sector);
            if (route == null || route.X.Length == 0)
                return null;
            if (w == null || w.Route != route)
            {
                w = new RouteWalk { Route = route, Node = NearestRouteNode(route, b._state), LastProgressTick = now, LastX = b._state.positionX, LastY = b._state.positionY };
                _routeWalk[b] = w;
            }
            Helpers.ObjectState goal = RouteNodeRaw(route, w.Node);
            // at the waypoint (or stuck 6 s on the way): on to the next one
            if (Helpers.distanceTo(b._state.positionX, b._state.positionY, w.LastX, w.LastY) > 48)
            {
                w.LastX = b._state.positionX; w.LastY = b._state.positionY; w.LastProgressTick = now;
            }
            bool stuck = now - w.LastProgressTick > 6000;
            if (Helpers.distanceTo(b._state, goal) <= 72 || stuck)
            {
                int next = NextRouteNode(route, w, b);
                w.Recent.Enqueue(w.Node);
                while (w.Recent.Count > 8) w.Recent.Dequeue();
                w.Prev = w.Node;
                w.Node = next;
                w.LastProgressTick = now;
                goal = RouteNodeRaw(route, w.Node);
            }
            return goal;
        }

        /// <summary>A straight, body-wide run to <paramref name="to"/> for this bot's vehicle: walls it can't fly over block it,
        /// green physics doesn't for a Harrier (like a player driving one).</summary>
        public bool WideLineClearFor(Bots.Bot b, Helpers.ObjectState to)
        {
            if (b == null || b._state == null || to == null)
                return false;
            LvlInfo level = _arena._server._assets.Level;
            double x0 = b._state.positionX, y0 = b._state.positionY, dx = to.positionX - x0, dy = to.positionY - y0;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1)
                return true;
            // (2026-12-05, owner: tanks "very smooth driving motions") as wide as the vehicle's own circle (was 24 px each side for
            // everyone): a tank only drives straight where its whole body fits, else it takes the path round
            double half = b._type != null && b._type.PhysicalRadius > 24 ? Math.Min(80.0, (double)b._type.PhysicalRadius) : 24;
            double ux = dx / len, uy = dy / len, nx = -uy * half, ny = ux * half;
            for (double d = 0; d <= len; d += 8)
                for (int k = -2; k <= 2; k++)
                {
                    int x = (int)(x0 + ux * d + nx * k / 2.0), y = (int)(y0 + uy * d + ny * k / 2.0);
                    if (x < 0 || y < 0)
                        return false;
                    if (InfServer.Bots.BotCombat.IsWallFor(level, _arena.getTile(x, y), b._type))
                        return false;
                }
            return EolSolidDetour.SolidOnLine(b, b._state.positionX, b._state.positionY, to.positionX, to.positionY) == null;   // (2026-12-09: + built turrets / walls / shields)
        }

        // ---------- (2026-11-26, owner: "it got stuck in this point. have it go back to the drive path if it is stuck. it should
        // drive around searching") ----------
        sealed class HarrierStuck { public short X, Y; public int Since, ForceUntil, Stage, IndoorSince, IndoorCheck; public bool Indoor; }
        readonly Dictionary<Bots.Bot, HarrierStuck> _harrierStuck = new Dictionary<Bots.Bot, HarrierStuck>();
        const int HarrierStuckMs = 7000, HarrierStuckWarpMs = 8000, HarrierStuckMoveRaw = 48, HarrierUnseenRaw = 1000;

        /// <summary>
        /// First in a Harrier's poll (before any fight): a Harrier that has hardly moved for 7 s drops what it's doing and
        /// drives back to its route (returns the waypoint); still stuck 8 s later, it is put on the nearest waypoint of its
        /// route. Null = not stuck (carry on as usual).
        /// </summary>
        public Helpers.ObjectState HarrierUnstickGoal(Bots.Bot b, int now)
        {
            try { return HarrierUnstickGoalInner(b, now); }
            catch (Exception ex) { SafeLog("harrier unstick", ex); return null; }
        }

        Helpers.ObjectState HarrierUnstickGoalInner(Bots.Bot b, int now)
        {
            if (b == null || b._state == null || b._type == null || !IsHarrierVeh(b._type.Id) || !IsHarrierCrewTeam(b._team) || b.IsDead)
                return null;
            HarrierStuck s;
            if (!_harrierStuck.TryGetValue(b, out s))
                _harrierStuck[b] = s = new HarrierStuck { X = b._state.positionX, Y = b._state.positionY, Since = now };
            // (2026-11-27, owner: "hawk and lotus are stuck inside ... this should not happen") inside a building - moving
            // about in there or not - for 4 s: straight back onto its route (no route goes indoors; checked twice a second)
            if (now - s.IndoorCheck >= 500)
            {
                s.IndoorCheck = now;
                bool inside = HarrierSpotIndoors(b._state.positionX, b._state.positionY);
                if (inside && !s.Indoor)
                    s.IndoorSince = now;
                s.Indoor = inside;
            }
            if (s.Indoor && now - s.IndoorSince >= 4000)
            {
                RouteWalk iw;
                Helpers.ObjectState to = null;
                HarrierRouteGoal(b, now);   // (makes sure it has a route)
                if (_routeWalk.TryGetValue(b, out iw) && iw.Route != null)
                {
                    Helpers.ObjectState n = RouteNodeRaw(iw.Route, NearestRouteNode(iw.Route, b._state));
                    to = findOpenWarpBot(_arena, n.positionX, n.positionY, 200, 56) ?? n;
                }
                to = to ?? NearestOutdoors(b._state.positionX, b._state.positionY);
                if (to != null)
                {
                    WarpBot(b, to);
                    try { b.Navigation?.Clear(); } catch { }
                    Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} was inside a building - put back on its route at {1},{2}.", b._alias, to.positionX / 16, to.positionY / 16);
                }
                ResetRouteWalk(b);
                s.Indoor = false; s.Stage = 0; s.Since = now; s.X = b._state.positionX; s.Y = b._state.positionY;
                return null;
            }
            if (Helpers.distanceTo(b._state.positionX, b._state.positionY, s.X, s.Y) > HarrierStuckMoveRaw)
            {   // moving: fine (a back-to-route trip ends once it's moving again and back near the route)
                s.X = b._state.positionX; s.Y = b._state.positionY; s.Since = now;
                if (s.Stage == 1 && now - s.ForceUntil >= 0)
                    s.Stage = 0;
                return s.Stage == 1 ? HarrierRouteGoal(b, now) : null;
            }
            if (s.Stage == 0)
            {
                if (now - s.Since < HarrierStuckMs)
                    return null;
                s.Stage = 1;
                s.ForceUntil = now + 10000;
                ResetRouteWalk(b);
                Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} stuck at {1},{2} - back to its route.", b._alias, b._state.positionX / 16, b._state.positionY / 16);
                return HarrierRouteGoal(b, now);
            }
            // (2026-11-27) stuck INSIDE a building (no route goes indoors): it can't drive out - onto the route now, seen or not
            bool trappedIndoors = HarrierSpotIndoors(b._state.positionX, b._state.positionY);
            if (now - s.Since >= HarrierStuckMs + HarrierStuckWarpMs || (trappedIndoors && now - s.Since >= HarrierStuckMs))
            {   // still stuck: onto the nearest waypoint - only where no player sees it jump (else it keeps driving back)
                RouteWalk w;
                Helpers.ObjectState to = null;
                if (_routeWalk.TryGetValue(b, out w) && w.Route != null)
                {
                    Helpers.ObjectState n = RouteNodeRaw(w.Route, NearestRouteNode(w.Route, b._state));
                    to = findOpenWarpBot(_arena, n.positionX, n.positionY, 200, 56) ?? n;
                }
                if (to != null && !trappedIndoors && (PlayerNear(b._state.positionX, b._state.positionY, HarrierUnseenRaw) || PlayerNear(to.positionX, to.positionY, HarrierUnseenRaw)))
                {
                    to = null;
                    ResetRouteWalk(b);
                    s.Stage = 1; s.Since = now - HarrierStuckMs; s.ForceUntil = now + 10000;   // (try driving back again)
                    return HarrierRouteGoal(b, now);
                }
                if (to != null)
                {
                    WarpBot(b, to);
                    try { b.Navigation?.Clear(); } catch { }
                    Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} still stuck - put back on its route at {1},{2}.", b._alias, to.positionX / 16, to.positionY / 16);
                }
                ResetRouteWalk(b);
                s.Stage = 0; s.Since = now; s.X = b._state.positionX; s.Y = b._state.positionY;
                return null;
            }
            return HarrierRouteGoal(b, now);
        }

        // ---------- (2026-11-26, owner: "they shouldnt hang around for long they are mostly drive bys doing it. so they dont
        // engage for long") ----------
        sealed class DriveBy { public int CombatSince, DriveUntil; }
        readonly Dictionary<Bots.Bot, DriveBy> _driveBy = new Dictionary<Bots.Bot, DriveBy>();
        const int HarrierEngageMs = 3500, HarrierDriveOnMs = 6000;

        /// <summary>
        /// A Harrier fights at most HarrierEngageMs, then drives on along its route for HarrierDriveOnMs, still shooting at
        /// what it was fighting as it passes - drive-bys, not dogfights. True = drive on now (the caller drives the route
        /// and fires on the move).
        /// </summary>
        public bool HarrierDriveByActive(RoamingAttacker b, int now)
        {
            if (b == null || b._type == null || !IsHarrierVeh(b._type.Id) || !IsHarrierCrewTeam(b._team))
                return false;
            DriveBy d;
            if (!_driveBy.TryGetValue(b, out d))
                _driveBy[b] = d = new DriveBy();
            if (d.DriveUntil != 0 && now - d.DriveUntil < 0)
                return true;
            d.DriveUntil = 0;
            if (!b.InLiveCombat)
            {
                d.CombatSince = 0;
                return false;
            }
            if (d.CombatSince == 0)
                d.CombatSince = NonZeroTick(now);
            if (now - d.CombatSince < HarrierEngageMs)
                return false;
            d.CombatSince = 0;
            d.DriveUntil = NonZeroTick(now + HarrierDriveOnMs);
            ResetRouteWalk(b);   // (on from the nearest waypoint)
            return true;
        }

        /// <summary>The Harrier picks up its route again from the nearest waypoint.</summary>
        void ResetRouteWalk(Bots.Bot b)
        {
            _routeWalk.Remove(b);
        }

        static int NearestRouteNode(HarrierRoute r, Helpers.ObjectState at)
        {
            int best = 0; double bd = double.MaxValue;
            for (int i = 0; i < r.X.Length; i++)
            {
                double dx = r.X[i] * 16 + 8 - at.positionX, dy = r.Y[i] * 16 + 8 - at.positionY, d = dx * dx + dy * dy;
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        int NextRouteNode(HarrierRoute r, RouteWalk w, Bots.Bot b)
        {
            short[] nb = r.Next[w.Node];
            if (nb == null || nb.Length == 0)
                return NearestRouteNode(r, b._state);
            double hx = 0, hy = 0;   // the way it is going (from the last waypoint)
            if (w.Prev >= 0) { hx = r.X[w.Node] - r.X[w.Prev]; hy = r.Y[w.Node] - r.Y[w.Prev]; }
            double hl = Math.Sqrt(hx * hx + hy * hy);
            int best = -1; double bs = double.MinValue;
            Random rnd = _arena._rand;
            foreach (short n in nb)
            {
                if (w.Recent.Contains(n) || n == w.Prev)
                    continue;
                double dx = r.X[n] - r.X[w.Node], dy = r.Y[n] - r.Y[w.Node], dl = Math.Sqrt(dx * dx + dy * dy);
                double score = (hl > 0 && dl > 0 ? (hx * dx + hy * dy) / (hl * dl) : 0) + rnd.NextDouble() * 0.6;
                if (score > bs) { bs = score; best = n; }
            }
            if (best >= 0)
                return best;
            // a dead end: turn round
            w.Recent.Clear();
            return w.Prev >= 0 ? w.Prev : nb[rnd.Next(nb.Length)];
        }

        readonly List<HarrierCrew> _harrierCrews = new List<HarrierCrew>
        {
            // (2026-11-26, owner: "they were shooting the rocket law too often") the Kamenev at every range, the LAW now and then
            // (2026-12-05, owner: "the harrier gl should fire the flak gl only if its a vehicle, the main weapon GL is for foot
            // soldiers. make sure the other harrier fires laws only at vehicles too. and the main weapon on foot soldiers")
            // (2026-12-09, owner: "please only make it 2. 1 GL one and the other variation. and they ride aroudn the whole map.
            // spawn at random locatiosn not the same one when tehy die") two crews, each its own team and its own fixed type: no
            // home sector - they land at a random spawn point anywhere open and drive every open sector's route in turn
            new HarrierCrew { HarrierVeh = VehHarrierGvs, GunnerCls = ClsSquadLeader, CloseGun = ItmKamenevScv, FarGun = ItmKamenevScv, VehicleGun = ItmLawLauncher, TeamNo = 0, FixedType = true },
            new HarrierCrew { HarrierVeh = VehHarrierGvsA2, GunnerCls = ClsSergeant, CloseGun = ItmA2GrenadeLauncher, FarGun = ItmA2GrenadeLauncher, VehicleGun = ItmFlakShell, TeamNo = 1, FixedType = true },
        };

        /// <summary>(2026-11-27) the second Harrier team (open world): bot-only, its own .cfg team (TeamInfo31).</summary>
        public const string HarrierTeam2Name = "Dust Devils";
        public Team botTeamHarrier2;
        /// <summary>(2026-12-05) the third and fourth Harrier teams (open world, one Harrier each: .cfg TeamInfo36 / 37).</summary>
        public const string HarrierTeam3Name = "Scrap Hawks", HarrierTeam4Name = "Red Vultures";
        public Team botTeamHarrier3, botTeamHarrier4;
        /// <summary>Harrier teams in play: Low Life Thugs, plus the Dust Devils in the open world.</summary>
        public static int HarrierTeamCount { get { return EolMap.OpenWorld ? 4 : 1; } }

        /// <summary>The crews in play: all four in the open world (two per team), else the first two.</summary>
        List<HarrierCrew> ActiveHarrierCrews()
        {
            return _harrierCrews;   // (2026-12-09: two crews everywhere)
        }

        Team HarrierTeamOf(HarrierCrew c)
        {
            if (c == null || !EolMap.OpenWorld)
                return botTeam6;
            Team t = c.TeamNo == 1 ? botTeamHarrier2 : c.TeamNo == 2 ? botTeamHarrier3 : c.TeamNo == 3 ? botTeamHarrier4 : null;
            return t ?? botTeam6;
        }

        /// <summary>(2026-11-27, owner: "random types when they spawn") a fresh Harrier is a GV-s or a GV-s A2 at random, each with
        /// its own guns (the gunner keeps his class).</summary>
        void RandomizeHarrierType(HarrierCrew c)
        {
            if (!EolMap.OpenWorld || c == null || c.FixedType)
                return;
            if (_arena._rand.Next(2) == 0)
            {
                c.HarrierVeh = VehHarrierGvs; c.CloseGun = ItmKamenevScv; c.FarGun = ItmKamenevScv; c.MiscGun = 0; c.VehicleGun = ItmLawLauncher;
            }
            else
            {
                c.HarrierVeh = VehHarrierGvsA2; c.CloseGun = ItmA2GrenadeLauncher; c.FarGun = ItmA2GrenadeLauncher; c.MiscGun = 0; c.VehicleGun = ItmFlakShell;
            }
        }

        /// <summary>(2026-11-27) open world: the crew a bot belongs to (on foot or in the Harrier), or null.</summary>
        HarrierCrew HarrierCrewOf(Bots.Bot b)
        {
            if (b == null)
                return null;
            foreach (HarrierCrew c in ActiveHarrierCrews())
                if (ReferenceEquals(c.Chief, b) || ReferenceEquals(c.Gunner, b) || ReferenceEquals(c.Harrier, b))
                    return c;
            return null;
        }

        sealed class PendingHarrierFoot { public HarrierCrew Crew; public short X, Y; public string ChiefAlias; public int Bounty; }
        readonly List<PendingHarrierFoot> _pendingHarrierFoot = new List<PendingHarrierFoot>();
        int _tickHarrierPoll;

        /// <summary>The Harrier crews' team (Low Life Thugs).</summary>
        /// <summary>(2026-11-27) a building floor (or walled-in pocket) - no place for a Harrier.</summary>
        bool HarrierSpotIndoors(short x, short y)
        {
            // (2026-12-10, owner: "the harrier spawns away on green physics ... its fine to be on green physics if its a harrier")
            // green counts as open ground for a Harrier (it was 'indoors' on green: warped back to its route every 5 s)
            return _arena.getTerrainID(x, y) == BuildingFloorTerrain || IsIndoors(x, y) || !IsOpenConnectedGround(x, y, 700, greenOk: true);
        }

        public bool IsHarrierCrewTeam(Team t) { return t != null && HarrierCrewEnabled && (t == botTeam6 || (EolMap.OpenWorld && (t == botTeamHarrier2 || t == botTeamHarrier3 || t == botTeamHarrier4))); }

        /// <summary>A Harrier (with its crew inside).</summary>
        public static bool IsHarrierVeh(int vehId) { return vehId == VehHarrierGvs || vehId == VehHarrierGvsA2; }

        /// <summary>A Harrier (the assassins' aim, an elite's fight).</summary>
        public static bool IsHarrierCrewVeh(int vehId) { return IsHarrierVeh(vehId); }

        static bool BotGone(Bots.Bot b)
        {
            return b == null || (b.bCondemned && !b.bDropshipRespawnPending) || (b.IsDead && !b.bDropshipRespawnPending);
        }

        // ---------- (2026-11-26, owner: "the zone crashed ... make sure it does NOT crash") ----------
        readonly Dictionary<string, int> _safeRunLogged = new Dictionary<string, int>();

        /// <summary>Runs one of the zone's systems; an error is logged at most every 30 s (an error every tick logged a full
        /// stack trace 200 times a second - a flood that can bring the server down) and never stops the rest of the poll.</summary>
        void SafeRun(string what, Action run)
        {
            try { run(); }
            catch (Exception ex)
            {
                int now = Environment.TickCount, last;
                if (!_safeRunLogged.TryGetValue(what, out last) || now - last > 30000)
                {
                    _safeRunLogged[what] = now;
                    Log.write(TLog.Exception, "[Eol] {0} failed (logged once per 30 s): {1}", what, ex);
                }
            }
        }

        int _tickHarrierPrune;

        /// <summary>The per-bot route / stuck notes of bots that are gone (no build-up over a long session).</summary>
        void PruneHarrierNotes(int now)
        {
            if (now - _tickHarrierPrune < 30000)
                return;
            _tickHarrierPrune = now;
            foreach (Bots.Bot b in new List<Bots.Bot>(_routeWalk.Keys))
                if (b == null || b.bCondemned || b.IsDead) _routeWalk.Remove(b);
            foreach (Bots.Bot b in new List<Bots.Bot>(_harrierStuck.Keys))
                if (b == null || b.bCondemned || b.IsDead) _harrierStuck.Remove(b);
            foreach (Bots.Bot b in new List<Bots.Bot>(_driveBy.Keys))
                if (b == null || b.bCondemned || b.IsDead) _driveBy.Remove(b);
        }

        void PollHarrierCrew(int now)
        {
            PruneHarrierNotes(now);
            if (!HarrierCrewEnabled || botTeam6 == null || _arena == null || !_arena._bGameRunning || !EolHasArenaPresence())
                return;
            PollPendingHarrierFoot(now);
            foreach (HarrierCrew c in ActiveHarrierCrews())
                if (c.Rider != null)
                {
                    if (c.Harrier == null || BotGone(c.Harrier))
                        DropHarrierRider(c);
                    else if (c.Rider.IsDead || c.Rider.bCondemned)
                        BailHarrier(c, now);   // (2026-12-05, owner: its gunner killed - the pilot jumps out on foot)
                }
            foreach (HarrierCrew c in ActiveHarrierCrews())
                if (c.Turret != null)
                {
                    if (c.Harrier != null && !BotGone(c.Harrier) && !c.Turret.IsDead && !c.Turret.bCondemned)
                        c.Harrier.propagateState();   // (the turret's server state follows the hull - hits on it land right)
                    else
                        DropHarrierTurret(c, immediate: true);   // (2026-12-06: its Harrier is gone - the turret goes this tick)
                }
            if (now - _tickHarrierPoll < 500)
                return;
            _tickHarrierPoll = now;
            if (roamBots != null && !roamBots.ContainsKey(botTeam6))
                roamBots.Add(botTeam6, 0);
            if (roamBots != null && EolMap.OpenWorld)
                foreach (Team ht in new[] { botTeamHarrier2, botTeamHarrier3, botTeamHarrier4 })
                    if (ht != null && !roamBots.ContainsKey(ht))
                        roamBots.Add(ht, 0);

            foreach (HarrierCrew c in ActiveHarrierCrews())
            {
                if (c.Harrier != null)
                {
                    if (!BotGone(c.Harrier))
                        continue;
                    c.Harrier = null;   // (gone without the death hook - despawned, sector change): the crew starts again
                    DropHarrierRider(c);
                }
                if (_pendingHarrierFoot.Exists(p => p.Crew == c))
                    continue;
                if (BotGone(c.Chief)) c.Chief = null;
                if (BotGone(c.Gunner)) c.Gunner = null;
                // been round the dropship (dead and coming back, or walking out)
                if (c.Chief != null && (c.Chief.IsDead || IsDeploying(c.Chief))) c.ChiefCycled = true;
                if (c.Gunner != null && (c.Gunner.IsDead || IsDeploying(c.Gunner))) c.GunnerCycled = true;

                // nobody left: both in the dropship again
                if (c.Chief == null && c.Gunner == null)
                {
                    if (now - c.NextSpawnTick >= 0)
                        SpawnHarrierCrewInDropship(c, now);
                    continue;
                }
                // one of them gone for good (respawn refused): the other one comes back too, so they start together
                if (c.Chief == null || c.Gunner == null)
                {
                    RoamingAttacker left = c.Chief ?? c.Gunner;
                    if (!left.IsDead && !IsDeploying(left))
                    {   // a new partner in the dropship
                        if (now - c.NextSpawnTick >= 0)
                            SpawnHarrierCrewInDropship(c, now);
                    }
                    continue;
                }
                // both out, both been round: build the Harrier and get in
                bool ready = c.ChiefCycled && c.GunnerCycled && !c.Chief.IsDead && !c.Gunner.IsDead
                    && !IsDeploying(c.Chief) && !IsDeploying(c.Gunner);
                if (!ready)
                {
                    c.BuildDoneTick = 0;
                    continue;
                }
                if (c.BuildDoneTick == 0)
                {
                    c.BuildDoneTick = NonZeroTick(now + HarrierBuildMs);
                    Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} builds a {1}.", c.Chief._alias, HarrierName(c));
                    continue;
                }
                if (now - c.BuildDoneTick >= 0)
                    MountHarrier(c, now);
            }
        }

        string HarrierName(HarrierCrew c)
        {
            VehInfo v = _arena._server._assets.getVehicleByID(c.HarrierVeh);
            return v != null ? v.Name : "Harrier";
        }

        /// <summary>The crew (or the missing one) in the dropship; they land together (HarrierCrewLandingFor).</summary>
        void SpawnHarrierCrewInDropship(HarrierCrew c, int now)
        {
            if (DropshipBusy)
                return;
            c.BuildSpot = null;
            c.BuildDoneTick = 0;
            if (c.Chief == null)
            {
                c.Chief = NewHarrierCrewBot(c, ClsChiefEngineer, null, null, now);
                c.ChiefCycled = true;
            }
            if (c.Gunner == null)
            {
                c.Gunner = NewHarrierCrewBot(c, c.GunnerCls, null, null, now);
                c.GunnerCycled = true;
            }
            c.NextSpawnTick = now + 5000;   // (one try every 5 s while the dropship is busy)
        }

        /// <summary>A crew member on foot: in the dropship (at == null) or on the spot. Ace, its class's guns and armour,
        /// back through the dropship when killed.</summary>
        RoamingAttacker NewHarrierCrewBot(HarrierCrew crew, int cls, Helpers.ObjectState at, string alias, int now)
        {
            Team team = HarrierTeamOf(crew);
            if (!CanSpawnBotOnTeam(team))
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
            EnableBotDropshipRespawn(bot, 0);   // (killed: back through the dropship, same bot)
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

        /// <summary>
        /// Out of the dropship portal: both crew members land at the same spot (the first one out picks it - open ground away
        /// from players), where the Chief Engineer builds their Harrier. Null = not a Harrier crew member.
        /// </summary>
        public Helpers.ObjectState HarrierCrewLandingFor(Bots.Bot b)
        {
            if (b == null || !IsHarrierCrewTeam(b._team))
                return null;
            foreach (HarrierCrew c in ActiveHarrierCrews())
            {
                if (!ReferenceEquals(c.Chief, b) && !ReferenceEquals(c.Gunner, b))
                    continue;
                RoamingAttacker other = ReferenceEquals(c.Chief, b) ? c.Gunner : c.Chief;
                // the partner is out already, not fighting: land beside it
                if (other != null && !other.IsDead && !IsDeploying(other) && other._state != null && !other.InLiveCombat)
                {
                    Helpers.ObjectState beside = OpenSpotNear(other._state.positionX, other._state.positionY, 160);
                    if (beside != null)
                        return beside;
                }
                if (c.BuildSpot == null)
                    c.BuildSpot = PickHarrierBuildSpot(c);
                return c.BuildSpot == null ? null : (OpenSpotNear(c.BuildSpot.positionX, c.BuildSpot.positionY, 160) ?? c.BuildSpot);
            }
            return null;
        }

        /// <summary>(2026-11-26, owner) one of the owner's spawn points in an open sector - another sector than the other crew's
        /// if one is open - on open ground with room for a Harrier. None open: open ground away from players.</summary>
        Helpers.ObjectState PickHarrierBuildSpot(HarrierCrew c)
        {
            List<string> open = new List<string>();
            foreach (string sec in HarrierSpawnTiles.Keys)
                if (SectorOpen(sec)) open.Add(sec);
            HarrierCrew other = ActiveHarrierCrews().Find(x => x != c && x.Sector != null && (!EolMap.OpenWorld || x.Sector == c.HomeSector));
            // (2026-11-27) open world: always the crew's own sector (a point the other crew there isn't using)
            if (EolMap.OpenWorld && c.HomeSector != null && SectorOpen(c.HomeSector))
            {
                open.Clear();
                open.Add(c.HomeSector);
            }
            else if (open.Count > 1 && other != null && other.Sector != null)
                open.Remove(other.Sector);
            while (open.Count > 0)
            {
                string sec = open[_arena._rand.Next(open.Count)];
                open.Remove(sec);
                short[][] spots = HarrierSpawnTiles[sec];
                foreach (int k in new[] { _arena._rand.Next(spots.Length) })
                    for (int j = 0; j < spots.Length; j++)
                    {
                        short[] t = spots[(k + j) % spots.Length];
                        if (other != null && ReferenceEquals(other.SpawnTile, t))
                            continue;   // (never the other crew's point)
                        if (ReferenceEquals(c.SpawnTile, t) && open.Count + spots.Length > 2)
                            continue;   // (2026-12-09, owner: "not the same one when tehy die") never its own last point either
                        Helpers.ObjectState at = findOpenWarpBot(_arena, (short)(t[0] * 16 + 8), (short)(t[1] * 16 + 8), 200, 56);
                        if (at == null || !_eol.IsInAnyActiveSector(at.positionX, at.positionY) || HarrierSpotIndoors(at.positionX, at.positionY))
                            continue;
                        c.Sector = sec;
                        c.SpawnTile = t;
                        return at;
                    }
            }
            for (int i = 0; i < 8; i++)
            {
                Helpers.ObjectState s = PickEliteSpawnPoint();
                if (s == null)
                    continue;
                Helpers.ObjectState roomy = findOpenWarpBot(_arena, s.positionX, s.positionY, 160, 56);
                if (roomy != null && InPlayArea(roomy.positionX, roomy.positionY, 120))
                    return roomy;
            }
            return PickEliteSpawnPoint();
        }

        /// <summary>The Chief Engineer has built the Harrier: both get in - one Harrier bot under the Chief's name.</summary>
        void MountHarrier(HarrierCrew c, int now)
        {
            RoamingAttacker chief = c.Chief, gunner = c.Gunner;
            RandomizeHarrierType(c);   // (2026-11-27) a GV-s or an A2, at random
            Helpers.ObjectState at = findOpenWarpBot(_arena, chief._state.positionX, chief._state.positionY, 200, 56)
                ?? new Helpers.ObjectState { positionX = chief._state.positionX, positionY = chief._state.positionY };
            // (2026-11-27, owner: "hawk and lotus are stuck inside ... its not a part of their path to drive") the crew may have
            // walked into a building after a fight - the Harrier goes up on the nearest open ground outside, never indoors
            if (HarrierSpotIndoors(at.positionX, at.positionY))
            {
                Helpers.ObjectState outside = c.BuildSpot != null && !HarrierSpotIndoors(c.BuildSpot.positionX, c.BuildSpot.positionY)
                    && Helpers.distanceTo(c.BuildSpot.positionX, c.BuildSpot.positionY, at.positionX, at.positionY) < 1600 ? c.BuildSpot
                    : NearestOutdoors(at.positionX, at.positionY);
                if (outside != null)
                    at = findOpenWarpBot(_arena, outside.positionX, outside.positionY, 200, 56) ?? outside;
            }
            int bounty = BotBountyOf(chief);
            c.GunnerBounty = BotBountyOf(gunner);
            string chiefAlias = _arena.HandOverBotAlias(chief) ?? c.ChiefAlias;
            string gunnerAlias = _arena.HandOverBotAlias(gunner) ?? c.GunnerAlias;
            c.ChiefAlias = chiefAlias;
            c.GunnerAlias = gunnerAlias;
            EnqueueVehicleDespawn(chief, force: true);
            EnqueueVehicleDespawn(gunner, force: true);
            c.Chief = c.Gunner = null;
            c.ChiefCycled = c.GunnerCycled = false;
            c.BuildDoneTick = 0;
            c.BuildSpot = null;

            _arena.NextBotAlias = !HarrierRiderEnabled && chiefAlias != null && gunnerAlias != null ? chiefAlias + " & " + gunnerAlias : chiefAlias;
            RoamingAttacker h = _arena.newBot(typeof(RoamingAttacker), c.HarrierVeh, HarrierTeamOf(c), null, at, this, null) as RoamingAttacker;
            _arena.NextBotAlias = null;
            if (h == null)
            {
                Log.write(TLog.Warning, "[Eol] Low Life Thugs: {0} could not be made - the crew starts again.", HarrierName(c));
                c.NextSpawnTick = now + 5000;
                return;
            }
            ArmHarrierGuns(c, h);
            h.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);   // (null: its own armour)
            h.bRespawn = false;   // (destroyed: the crew gets out - OnHarrierLost)
            // (2026-11-26, owner: "its not taking any damage") it was - but a bot always shows full health to players, so its
            // label stayed at hp=300. The Harrier shows its real HP like a player's vehicle (and like the Queen / Commander).
            h.ShowHealthToAll = true;
            h.DamageImmuneUntilTick = NonZeroTick(now + 1500);
            lock (_botBounty) _botBounty[h] = bounty;
            h.DisplayBounty = bounty;
            if (_bots == null)
                _bots = new List<Bots.Bot>();
            _bots.Add(h);
            c.Harrier = h;
            AttachHarrierTurret(c, h, at);
            if (HarrierRiderEnabled)
                c.Rider = SpawnHarrierRider(c, h, gunnerAlias, now);   // (the gunner in the turret: its own name and bounty)
            if (c.Rider != null && c.Rider.SeatVehicle != null)
                h.HoldFire = true;   // (2026-12-05) the gunner shoots, the driver drives
            Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} and {1} got in their {2} at {3}.", chiefAlias, c.GunnerAlias,
                HarrierName(c), Helpers.posToLetterCoord(at.positionX, at.positionY));
        }

        /// <summary>
        /// (2026-11-26, owner: "the turret is invisible") the engine makes a vehicle's turret (its child vehicle) only for a
        /// vehicle made with newVehicle - a bot Harrier had none. It is made here, tied to the bot as its child (the clients
        /// draw it on the hull, as on a player's Harrier) and kept on it every poll.
        /// </summary>
        void AttachHarrierTurret(HarrierCrew c, RoamingAttacker h, Helpers.ObjectState at)
        {
            try
            {
                VehInfo hull = _arena._server._assets.getVehicleByID(c.HarrierVeh);
                int tid = hull != null && hull.ChildVehicles != null && hull.ChildVehicles.Length > 0 ? hull.ChildVehicles[0] : 0;
                VehInfo tt = tid > 0 ? _arena._server._assets.getVehicleByID(tid) : null;
                if (tt == null)
                    return;
                Helpers.ObjectState st = new Helpers.ObjectState { positionX = h._state.positionX, positionY = h._state.positionY, yaw = h._state.yaw };
                Vehicle turret = _arena.newVehicle(tt, HarrierTeamOf(c), null, st, delegate (Vehicle v) { v._parent = h; v._parentSlot = 0; });
                if (turret == null)
                    return;
                h._childs.Add(turret);
                c.Turret = turret;
            }
            catch (Exception ex)
            {
                Log.write(TLog.Warning, "[Eol] Low Life Thugs: turret failed: " + ex.Message);
            }
        }

        /// <summary>The crew's guns on a bot: the turret's two, the third one now and then; "ultra" aim (owner: "really good aim").</summary>
        void ArmHarrierGuns(HarrierCrew c, Bots.Bot b)
        {
            EquipCloseFar(b, c.CloseGun, c.FarGun);
            ItemInfo mi = c.MiscGun != 0 ? Itm(c.MiscGun) : null;
            if (mi != null)
            {
                WeaponController wm = new WeaponController(b._state, new WeaponController.WeaponSettings());
                if (wm.equip(mi)) { wm.Owner = b; EolBotBrain.SetMiscWeapon(b, wm); }
            }
            ItemInfo vi = c.VehicleGun != 0 ? Itm(c.VehicleGun) : null;
            if (vi != null)
            {   // (2026-12-05) the vehicle-only gun
                WeaponController wv = new WeaponController(b._state, new WeaponController.WeaponSettings());
                if (wv.equip(vi)) { wv.Owner = b; EolBotBrain.SetVehicleGun(b, wv); }
            }
            b.SkillModeOverride = "ultra";
        }

        /// <summary>The gunner riding in the Harrier: no body, its name and bounty under the Chief's, kept on the hull by the engine.</summary>
        RoamingAttacker SpawnHarrierRider(HarrierCrew c, RoamingAttacker h, string alias, int now)
        {
            ushort veh = (ushort)c.GunnerCls;   // (its own class body - the gunner in the hatch)
            if (!(_arena._server._assets.getVehicleByID(veh) is VehInfo.Car))
                return null;
            Helpers.ObjectState st = new Helpers.ObjectState { positionX = h._state.positionX, positionY = (short)(h._state.positionY + RiderOffsetY), yaw = h._state.yaw };
            _arena.NextBotAlias = alias;
            RoamingAttacker g = _arena.newBot(typeof(RoamingAttacker), veh, HarrierTeamOf(c), null, st, this, null) as RoamingAttacker;
            _arena.NextBotAlias = null;
            if (g == null)
                return null;
            g.RideOn = h;
            g.RideOffsetY = RiderOffsetY;
            g.SeatVehicle = c.Turret;   // (2026-12-05) in the turret seat: clients see the turret aim and fire
            ArmHarrierGuns(c, g);       // (the turret's guns, "ultra" aim)
            g.ArmorSource = _arena._server._assets.getVehicleByID(VehHarrierBotArmour);   // (2026-12-05: killable, with the Harrier's armour)
            g.ShowHealthToAll = true;   // (its own HP shows too)
            g.bRespawn = false;
            g.DamageImmuneUntilTick = NonZeroTick(now + 1500);
            lock (_botBounty) _botBounty[g] = c.GunnerBounty;
            g.DisplayBounty = c.GunnerBounty;
            if (_bots == null)
                _bots = new List<Bots.Bot>();
            _bots.Add(g);
            return g;
        }

        /// <summary>
        /// (2026-12-05, owner: "if the gunner dies, have the driver jump out on foot ... if their own gunner dies") the gunner was
        /// killed in the turret: the Harrier goes (no wreck, no reward) and the Chief jumps out on the spot under his name and
        /// bounty; a new gunner comes from the dropship and they build again (PollHarrierCrew).
        /// </summary>
        void BailHarrier(HarrierCrew c, int now)
        {
            try
            {
                RoamingAttacker h = c.Harrier, g = c.Rider;
                c.Rider = null;
                c.Harrier = null;
                if (g != null) { g.SeatVehicle = null; g.RideOn = null; }
                c.Gunner = null;
                if (h == null)
                    return;
                short x0 = h._state.positionX, y0 = h._state.positionY;
                int bounty = BotBountyOf(h);
                // (2026-12-06, owner: games crashing in fights) strict order, all in this poll: the turret goes first (its
                // gunner is already out of the seat), then the Harrier leaves the player list, then the Harrier goes. Before,
                // the Harrier left the player list while its turret stayed on the clients for seconds (queued despawn) - a
                // turret with a parent the game no longer knows, which crashed it on the next explosion.
                DropHarrierTurret(c, immediate: true);
                c.ChiefAlias = _arena.HandOverBotAlias(h) ?? c.ChiefAlias;
                if (!h.IsDead && !h.bCondemned)
                {
                    try { h.destroy(true); }
                    catch (Exception ex) { SafeLog("harrier bail destroy", ex); }
                }
                Helpers.ObjectState at = findOpenWarpBot(_arena, x0, y0, 64) ?? new Helpers.ObjectState { positionX = x0, positionY = y0 };
                c.Chief = NewHarrierCrewBot(c, ClsChiefEngineer, at, c.ChiefAlias, now);
                c.ChiefCycled = false;   // (back in only after the dropship)
                c.GunnerCycled = false;
                c.BuildDoneTick = 0;
                if (c.Chief != null) { lock (_botBounty) _botBounty[c.Chief] = bounty; c.Chief.DisplayBounty = bounty; }
                c.NextSpawnTick = now + 5000;
                Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0}'s gunner was killed - the pilot jumped out.", HarrierName(c));
            }
            catch (Exception ex) { SafeLog("harrier bail", ex); }
        }

        /// <summary>The Harrier is gone: the rider's name goes to the gunner on foot.</summary>
        void DropHarrierRider(HarrierCrew c)
        {
            RoamingAttacker g = c.Rider;
            c.Rider = null;
            if (g == null)
                return;
            c.GunnerBounty = BotBountyOf(g);
            // (2026-12-06) out of the seat on every client BEFORE it leaves the player list - a seat whose gunner the game
            // no longer knows crashed it
            g.SeatVehicle = null;
            g.RideOn = null;
            c.GunnerAlias = _arena.HandOverBotAlias(g) ?? c.GunnerAlias;
            if (!g.IsDead && !g.bCondemned)
                EnqueueVehicleDespawn(g, force: true);
        }

        /// <summary>immediate = from the poll only (never inside a death hook): the turret goes now, not seconds later from the
        /// despawn queue, so no client ever holds a turret whose Harrier is gone.</summary>
        void DropHarrierTurret(HarrierCrew c, bool immediate = false)
        {
            Vehicle t = c.Turret;
            c.Turret = null;
            if (t == null || t.IsDead || t.bCondemned)
                return;
            if (t.SeatedBot != null)
                t.SeatedBot.SeatVehicle = null;   // (its gunner out of the seat on every client first)
            if (!immediate)
            {   // (never edit the hull's child list here - the engine may be walking it as the hull dies; a destroyed parent
                // destroys its children itself, and a condemned child is skipped)
                EnqueueVehicleDespawn(t, force: true);
                return;
            }
            try { t.destroy(false, true); }
            catch (Exception ex) { SafeLog("harrier turret", ex); }
            Vehicle hull = t._parent;
            if (hull != null && hull._childs != null)
                hull._childs.Remove(t);
        }

        /// <summary>
        /// Bot.Death: a Harrier destroyed - its crew gets out on the spot (no kill reward for the vehicle, no death for the
        /// crew). True = it was one.
        /// </summary>
        bool OnHarrierLost(Bots.Bot dead)
        {
            if (dead == null || !IsHarrierCrewTeam(dead._team) || dead._type == null || !IsHarrierVeh(dead._type.Id))
                return false;
            HarrierCrew c = _harrierCrews.Find(x => ReferenceEquals(x.Harrier, dead));
            if (c == null)
                return false;
            c.Harrier = null;
            DropHarrierTurret(c);
            DropHarrierRider(c);
            short x0 = dead._state != null ? dead._state.positionX : (short)0, y0 = dead._state != null ? dead._state.positionY : (short)0;
            _arena.HandOverBotAlias(dead);   // (the Chief gets out under his name)
            DropHarrierReward(x0, y0);
            _pendingHarrierFoot.Add(new PendingHarrierFoot { Crew = c, X = x0, Y = y0, ChiefAlias = c.ChiefAlias, Bounty = BotBountyOf(dead) });
            Log.write(TLog.Normal, "[Eol] Low Life Thugs: {0} destroyed - the crew is on foot.", HarrierName(c));
            return true;
        }

        /// <summary>(2026-11-26, owner: "add a reward for the harrier if you kill them, when the vehicle dies they drop a large
        /// stim and large energizer ... they still have to kill the bots that are on foot after") the wreck drops a Large Stim
        /// Pack and a Large Energizer on the spot (the crew getting out pays nothing extra - they are killed as usual).</summary>
        const int ItmLargeStimPack = 1652, ItmLargeEnergizer = 107;
        void DropHarrierReward(short x, short y)
        {
            try
            {
                foreach (int id in new[] { ItmLargeStimPack, ItmLargeEnergizer })
                {
                    ItemInfo it = Itm(id);
                    if (it != null)
                        _arena.itemSpawn(it, 1, x, y, 48, null);
                }
            }
            catch (Exception ex) { SafeLog("harrier reward", ex); }
        }

        void PollPendingHarrierFoot(int now)
        {
            if (_pendingHarrierFoot.Count == 0)
                return;
            List<PendingHarrierFoot> todo = new List<PendingHarrierFoot>(_pendingHarrierFoot);
            _pendingHarrierFoot.Clear();
            foreach (PendingHarrierFoot f in todo)
            {
                HarrierCrew c = f.Crew;
                Helpers.ObjectState a = findOpenWarpBot(_arena, f.X, f.Y, 64) ?? new Helpers.ObjectState { positionX = f.X, positionY = f.Y };
                Helpers.ObjectState b = findOpenWarpBot(_arena, f.X, f.Y, 96) ?? a;
                c.Chief = NewHarrierCrewBot(c, ClsChiefEngineer, a, f.ChiefAlias, now);
                c.Gunner = NewHarrierCrewBot(c, c.GunnerCls, b, c.GunnerAlias, now);
                c.ChiefCycled = c.GunnerCycled = false;   // (they get back in only after the dropship)
                c.BuildDoneTick = 0;
                if (c.Chief != null)
                {
                    lock (_botBounty) _botBounty[c.Chief] = f.Bounty;
                    c.Chief.DisplayBounty = f.Bounty;
                }
                if (c.Gunner != null)
                {
                    lock (_botBounty) _botBounty[c.Gunner] = c.GunnerBounty;
                    c.Gunner.DisplayBounty = c.GunnerBounty;
                }
                c.NextSpawnTick = now + 5000;
            }
        }
    }
}
