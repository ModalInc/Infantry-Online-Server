using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-20, owner: "if someone builds a wall tier1/2/3 and the bots get stuck, then they pile up and drop helmets. ...
    /// make it so if bots see a wall then 2/5 members carry 1 dynamites each that take out the walls"; then, the same day: "please
    /// only make 1 person in the squad carry 1 dynamite") one bot of every roaming squad carries one Dynamite Bundle. When an enemy
    /// team's built wall closes the squad's way, it runs up, sets it against the wall and gets clear.
    ///   - (owner: "do not change the damage") the stick is the zone's own item: its own fuse, blast and damage through the wall's
    ///     armour, so a wall takes several. It picks the most damaged wall of the ones in the way, so the sticks add up.
    ///   - (owner: "they will keep trying when they die and come back") one stick a life: a new one only after dying.
    ///   - (owner: "the ones with the dynamite also dynamite the HQ") a carrier that can walk up to an enemy HQ sets its stick there;
    ///     a wall that closes the way comes first.
    /// </summary>
    public partial class Script_Eol
    {
        static readonly HashSet<int> DynamiteWalls = new HashSet<int> { 407, 801, 436 };   // Wall - Tier1 / Tier2 / Tier3
        const int ItmDynamiteBundle = 1436;
        const int SquadDynamiteCarriers = 1;
        const int WallSightRaw = 480;          // a wall this close, on its way, counts as seen
        const int WallCarrierReachRaw = 1600;  // a carrier this close to the wall is sent
        const int WallRoundRaw = 400;          // a way round no longer than this much extra: no dynamite, they walk round
        const int WallStuckMs = 2500;          // up against a wall this long without moving: dynamite, whatever the map says
        const int WallRunMaxMs = 20000;        // couldn't get to the wall in this time: give up, keep the stick
        const int HqStickSightRaw = 480;       // a carrier this close to an enemy HQ runs up to it with its stick
        const int HqStickWalkRaw = 900;        // ... if the walk there (round walls) is no longer than this
        const int DynamiteClearRaw = 150;
        const int WallRoundKeepMs = 15000;     // a way round, once chosen, is walked to its end (or this long)

        sealed class DynamiteRun { public Vehicle Wall; public short X, Y; public int Since; }
        sealed class DynamiteStick { public Team Squad, Target; public int PlantedBy; public short X, Y; public int BlowAt; }
        sealed class WallLook { public int HqTick, Tick, MoveTick, RouteTick, GoalX, GoalY; public short MoveX, MoveY, WayX, WayY, PastX, PastY; public int WayUntil, PastUntil, PastGoalX, PastGoalY; public List<int> Route; }

        readonly List<Vehicle> _builtWalls = new List<Vehicle>(), _builtHqs = new List<Vehicle>();
        readonly Dictionary<Team, List<RoamingAttacker>> _dynamiteCarriers = new Dictionary<Team, List<RoamingAttacker>>();
        readonly HashSet<Bot> _dynamiteUsed = new HashSet<Bot>();
        readonly Dictionary<Bot, DynamiteRun> _dynamiteRuns = new Dictionary<Bot, DynamiteRun>();
        readonly Dictionary<Bot, int> _dynamiteRunFailed = new Dictionary<Bot, int>();
        readonly List<DynamiteStick> _dynamiteSticks = new List<DynamiteStick>();
        readonly ConditionalWeakTable<Bot, WallLook> _wallLooks = new ConditionalWeakTable<Bot, WallLook>();
        int _tickWallScan;

        static bool WallUp(Vehicle w) { return w != null && !w.IsDead && !w.bCondemned && w._state != null; }

        bool IsEnemyWall(Team self, Vehicle w)
        {
            return WallUp(w) && w._team != null && w._team != self && !(IsPirateRaidTeam(self) && IsPirateRaidTeam(w._team));
        }

        /// <summary>Every poll: sticks whose fuse is out, and (twice a second) the walls standing and who carries a stick.</summary>
        void PollWallDynamite(int now)
        {
            if (_arena == null)
                return;
            for (int i = _dynamiteSticks.Count - 1; i >= 0; i--)
                if (now - _dynamiteSticks[i].BlowAt >= 0)
                {
                    DynamiteStick s = _dynamiteSticks[i];
                    _dynamiteSticks.RemoveAt(i);
                    BlowDynamite(s);
                }
            if (_tickWallScan != 0 && now - _tickWallScan < 500)
                return;
            _tickWallScan = NonZeroTick(now);
            _builtWalls.Clear(); _builtHqs.Clear();
            foreach (Vehicle v in _arena.Vehicles)
                if (v is Computer && v._type != null && WallUp(v))
                {
                    if (DynamiteWalls.Contains(v._type.Id)) _builtWalls.Add(v);
                    else if (IsAnyHqVeh(v)) _builtHqs.Add(v);
                }
            foreach (List<RoamingAttacker> squad in _dynamiteCarriers.Values)
                for (int i = squad.Count - 1; i >= 0; i--)
                {
                    RoamingAttacker b = squad[i];
                    if (b.IsDead)
                    {   // dead: it comes back with a new stick (its place in the squad stays its own until it's gone for good)
                        _dynamiteUsed.Remove(b);
                        _dynamiteRuns.Remove(b);
                    }
                    if (b.bCondemned || (b.IsDead && !b.bDropshipRespawnPending))
                    {
                        squad.RemoveAt(i);
                        _dynamiteUsed.Remove(b); _dynamiteRuns.Remove(b); _dynamiteRunFailed.Remove(b);
                    }
                }
        }

        /// <summary>The squad's carrier: its Chief Engineer first, then a fighter; the leader or the medic last.</summary>
        List<RoamingAttacker> DynamiteCarriersOf(Team t)
        {
            List<RoamingAttacker> list;
            if (!_dynamiteCarriers.TryGetValue(t, out list))
                _dynamiteCarriers[t] = list = new List<RoamingAttacker>();
            if (list.Count >= SquadDynamiteCarriers)
                return list;
            List<RoamingAttacker> squad = EliteSquadMembers(t);
            squad.Sort((a, b) => DynamiteRank(a) != DynamiteRank(b) ? DynamiteRank(a).CompareTo(DynamiteRank(b)) : a._id.CompareTo(b._id));
            foreach (RoamingAttacker b in squad)
                if (list.Count < SquadDynamiteCarriers && WalksOnFoot(b) && !list.Contains(b))
                    list.Add(b);
            return list;
        }

        int DynamiteRank(RoamingAttacker b)
        {
            int id = b._type != null ? b._type.Id : 0;
            return id == ClsChiefEngineer ? 0 : IsSquadMedic(b) ? 3 : IsSquadLeaderVehicle(id) || id == EliteCommanderVehId ? 2 : 1;
        }

        static bool WalksOnFoot(Bot b)
        {
            return b != null && b._type != null && b._state != null && b.SeatVehicle == null && b.RideOn == null && b._type.Weight < EolNav.VehicleMinWeight;
        }

        /// <summary>A squad bot's poll: sends the carriers at a wall that closes the way, and moves the carriers. True = this bot is
        /// busy with it (running up with a stick, or getting clear of one).</summary>
        public bool WallDynamiteMove(RoamingAttacker b, Helpers.ObjectState target, int now)
        {
            if ((_builtWalls.Count == 0 && _builtHqs.Count == 0 && _dynamiteSticks.Count == 0) || !WalksOnFoot(b) || b._team == null)
                return false;
            DynamiteRun run;
            if (_dynamiteRuns.TryGetValue(b, out run))
            {
                if (!WallUp(run.Wall) || now - run.Since > WallRunMaxMs)
                {
                    _dynamiteRuns.Remove(b);
                    if (WallUp(run.Wall)) _dynamiteRunFailed[b] = now;
                    return false;
                }
                if (Helpers.distanceTo(b._state, run.Wall._state) <= run.Wall._type.PhysicalRadius + 34)
                {
                    _dynamiteRuns.Remove(b);
                    PlantDynamite(b, run.Wall, now);
                    return true;
                }
                Helpers.ObjectState spot = new Helpers.ObjectState { positionX = run.X, positionY = run.Y };
                Vehicle on = EolSolidDetour.SolidOnLine(b, b._state.positionX, b._state.positionY, run.X, run.Y);
                if ((on == null || on == run.Wall) && EolRoads.WalkClear(b._state.positionX, b._state.positionY, run.X, run.Y))
                {
                    b.Navigation?.Clear();
                    SteerStraight(b, run.X, run.Y);
                }
                else
                    EolNav.Approach(b, spot, EolHqPatrol.MakeLineClearPendingSeek(b, () => spot), new BotNavigateOptions { RequeueMinMs = 800, PathStartIndex = 0, Priority = PathPriority.Idle });
                return true;
            }
            // a lit stick of its own squad right here: away from it (the one who set it always; the others unless they're shooting)
            foreach (DynamiteStick s in _dynamiteSticks)
            {
                if (s.Squad != b._team || Helpers.distanceTo(b._state.positionX, b._state.positionY, s.X, s.Y) >= DynamiteClearRaw)
                    continue;
                if (s.PlantedBy != b._id && b.LastShotTick != 0 && now - b.LastShotTick < 1500)
                    continue;
                double away = Math.Atan2(b._state.positionY - s.Y, b._state.positionX - s.X);
                foreach (double turn in new[] { 0, 0.5, -0.5, 1.0, -1.0, 1.5, -1.5 })
                {
                    short x = (short)(s.X + Math.Cos(away + turn) * (DynamiteClearRaw + 40)), y = (short)(s.Y + Math.Sin(away + turn) * (DynamiteClearRaw + 40));
                    if (!EolRoads.WalkClear(b._state.positionX, b._state.positionY, x, y) || EolSolidDetour.SolidOnLine(b, b._state.positionX, b._state.positionY, x, y) != null)
                        continue;
                    b.Navigation?.Clear();
                    SteerStraight(b, x, y);
                    return true;
                }
            }
            LookForWall(b, target, now);
            if (!_dynamiteRuns.ContainsKey(b))
                LookForHq(b, now);
            if (_dynamiteRuns.ContainsKey(b))
                return true;
            // a way round the wall (an opening another stick made, too): through there, unless it's busy shooting
            WallLook l;
            if (!_wallLooks.TryGetValue(b, out l) || l.WayUntil == 0 || now - l.WayUntil >= 0 || (b.LastShotTick != 0 && now - b.LastShotTick < 1500))
                return false;
            if (Math.Abs(b._state.positionX - l.WayX) + Math.Abs(b._state.positionY - l.WayY) < 14)
            {   // there: the next stretch straight away
                l.Tick = 0; l.WayUntil = 0;
                return false;
            }
            b.Navigation?.Clear();
            SteerStraight(b, l.WayX, l.WayY);
            return true;
        }

        void PlantDynamite(RoamingAttacker b, Vehicle wall, int now)
        {
            ItemInfo.Projectile stick = _arena._server._assets.getItemByID(ItmDynamiteBundle) as ItemInfo.Projectile;
            if (stick == null)
                return;
            _dynamiteUsed.Add(b);
            // on the ground between the bot and the wall
            double dx = b._state.positionX - wall._state.positionX, dy = b._state.positionY - wall._state.positionY, d = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            double gap = Math.Min(d, wall._type.PhysicalRadius + 6);
            short x = (short)(wall._state.positionX + dx / d * gap), y = (short)(wall._state.positionY + dy / d * gap);
            // (the placed charges count their fuse in the item's inactive time: 600 = the Dynamite Bundle's 6 seconds)
            _dynamiteSticks.Add(new DynamiteStick { Squad = b._team, Target = wall._team, PlantedBy = b._id, X = x, Y = y, BlowAt = now + Math.Max(100, stick.inactiveTime) * 10 });
            // the players' games show the stick, its fuse and its blast, and hurt players near it as any other
            Helpers.Player_RouteExplosion(_arena.Players, (short)ItmDynamiteBundle, x, y, 0, 0, b._id);
            Log.write(TLog.Normal, "[Eol] {0} ({1}) set dynamite at {2} of {3} ({4},{5}), {6} hp.", b._alias, b._team._name, wall._type.Name,
                wall._team._name, wall._state.positionX / 16, wall._state.positionY / 16, wall._state.health);
        }

        /// <summary>The blast on what no player's game counts damage for: built objects and the wall team's bots. The item's own damage.</summary>
        void BlowDynamite(DynamiteStick s)
        {
            ItemInfo.Projectile stick = _arena._server._assets.getItemByID(ItmDynamiteBundle) as ItemInfo.Projectile;
            if (stick == null)
                return;
            EolBotBrain.BlastBuiltObjects(_arena, s.Squad, stick, s.X, s.Y, s.Target);
            foreach (Vehicle v in _arena.getVehiclesInRange(s.X, s.Y, Helpers.getMaxBlastRadius(stick) + 100))
                if (v is Bot && !v.IsDead && !v.bCondemned && v._team == s.Target)
                    v.applyExplosionDamage(false, null, s.X, s.Y, stick);
        }

        /// <summary>This carrier still has this life's stick and isn't on its way with it.</summary>
        bool HasStickReady(RoamingAttacker c, int now)
        {
            int failed;
            return !c.IsDead && !c.bCondemned && !_dynamiteUsed.Contains(c) && !_dynamiteRuns.ContainsKey(c) && WalksOnFoot(c) && !IsDeploying(c)
                && !(_dynamiteRunFailed.TryGetValue(c, out failed) && now - failed < 8000);
        }

        /// <summary>A carrier close to an enemy HQ it can walk up to: there with its stick.</summary>
        void LookForHq(RoamingAttacker b, int now)
        {
            if (_builtHqs.Count == 0 || !EolRoads.Ready)
                return;
            Vehicle hq = null; double hd = HqStickSightRaw;
            foreach (Vehicle h in _builtHqs)
            {
                if (!IsEnemyWall(b._team, h) || (EolBotBrain.BlastSpares != null && EolBotBrain.BlastSpares(b._team, h._team)))
                    continue;
                double d = Helpers.distanceTo(b._state, h._state);
                if (d < hd) { hd = d; hq = h; }
            }
            if (hq == null || !DynamiteCarriersOf(b._team).Contains(b) || !HasStickReady(b, now))
                return;
            WallLook l;
            if (!_wallLooks.TryGetValue(b, out l))
                _wallLooks.Add(b, l = new WallLook { MoveTick = now, MoveX = b._state.positionX, MoveY = b._state.positionY });
            if (l.HqTick != 0 && now - l.HqTick < 500)
                return;
            l.HqTick = NonZeroTick(now);
            int bx = b._state.positionX, by = b._state.positionY, ox = bx - WSize * WCell / 2, oy = by - WSize * WCell / 2;
            FloodFrom(bx, by);
            int at = CellBeside(hq, ox, oy);
            if (at < 0 || _wSteps[at] * WCell > HqStickWalkRaw * 1.42)
                return;
            _dynamiteRuns[b] = new DynamiteRun { Wall = hq, X = (short)(ox + at % WSize * WCell + WCell / 2), Y = (short)(oy + at / WSize * WCell + WCell / 2), Since = now };
        }

        // ---------------- does a wall close the way? ----------------

        const int WCell = 8, WSize = 128;   // a 1024 x 1024 px window round the bot, 8 px cells
        readonly bool[] _wBlocked = new bool[WSize * WSize];
        readonly int[] _wSteps = new int[WSize * WSize], _wQueue = new int[WSize * WSize];

        /// <summary>Looks along the bot's way (twice a second, only with an enemy wall near). If one closes it, with no short way
        /// round, every carrier of the squad that still has its stick is sent at the most damaged wall there.</summary>
        void LookForWall(RoamingAttacker b, Helpers.ObjectState target, int now)
        {
            if (!EolRoads.Ready)
                return;
            int bx = b._state.positionX, by = b._state.positionY;
            List<Vehicle> walls = null;
            Vehicle touching = null;
            foreach (Vehicle w in _builtWalls)
            {
                if (!IsEnemyWall(b._team, w))
                    continue;
                double d = Helpers.distanceTo(b._state, w._state);
                if (d > WallSightRaw + 200)
                    continue;
                (walls ??= new List<Vehicle>()).Add(w);
                if (d < w._type.PhysicalRadius + 40)
                    touching = w;
            }
            if (walls == null)
                return;
            WallLook l;
            if (!_wallLooks.TryGetValue(b, out l))
                _wallLooks.Add(b, l = new WallLook { MoveTick = now, MoveX = (short)bx, MoveY = (short)by });
            if (touching == null || Math.Abs(bx - l.MoveX) + Math.Abs(by - l.MoveY) > 40)
            { l.MoveTick = now; l.MoveX = (short)bx; l.MoveY = (short)by; }
            if (l.Tick != 0 && now - l.Tick < 500)
                return;
            l.Tick = NonZeroTick(now);

            // anyone with a stick left? (nothing to look for otherwise)
            List<RoamingAttacker> free = null;
            foreach (RoamingAttacker c in DynamiteCarriersOf(b._team))
            {
                if (!HasStickReady(c, now) || Helpers.distanceTo(c._state, b._state) > WallCarrierReachRaw)
                    continue;
                (free ??= new List<RoamingAttacker>()).Add(c);
            }
            l.WayUntil = 0;
            Helpers.ObjectState goal = RaidGoalFor(b) ?? target ?? EolNav.GoalOf(b, now);
            if (goal == null)
                return;
            bool stuck = touching != null && now - l.MoveTick >= WallStuckMs && !Fighting(b, now);

            int ox = bx - WSize * WCell / 2, oy = by - WSize * WCell / 2;
            // already walking round one: to the end of that first (looked at afresh from every spot, it went in and out of the
            // opening: in by the road, out again for the way round the next wall)
            if (l.PastUntil != 0 && now - l.PastUntil < 0 && !(stuck && free != null) && Math.Abs(goal.positionX - l.PastGoalX) + Math.Abs(goal.positionY - l.PastGoalY) <= 160
                && Helpers.distanceTo(b._state.positionX, b._state.positionY, l.PastX, l.PastY) > 40)
            {
                FloodFrom(bx, by);
                if (StepsTo(l.PastX - ox, l.PastY - oy) >= 0)
                {
                    WayTo((l.PastY - oy) / WCell * WSize + (l.PastX - ox) / WCell, l, ox, oy, now);
                    return;
                }
            }
            l.PastUntil = 0;

            // along its road to the goal: the first enemy wall on it, and the first clear spot past it
            bool hit = false, past = false;
            int hitX = 0, hitY = 0, px = 0, py = 0;
            double walked = 0, toPast = 0;
            List<int> xs, ys;
            RoadAhead(b, goal, l, now, out xs, out ys);
            for (int i = 1; i < xs.Count && !past; i++)
            {
                int dx = xs[i] - xs[i - 1], dy = ys[i] - ys[i - 1];
                double len = Math.Sqrt((double)dx * dx + (double)dy * dy);
                int n = Math.Max(1, (int)(len / WCell));
                for (int k = 1; k <= n && !past; k++)
                {
                    int x = xs[i - 1] + dx * k / n, y = ys[i - 1] + dy * k / n;
                    walked += len / n;
                    if (Math.Max(Math.Abs(x - bx), Math.Abs(y - by)) > WSize * WCell / 2 - 24 || (!hit && walked > WallSightRaw))
                        goto looked;
                    bool onWall = false;
                    foreach (Vehicle w in walls)
                    {
                        double wx = x - w._state.positionX, wy = y - w._state.positionY, r = w._type.PhysicalRadius + 12;
                        if (wx * wx + wy * wy < r * r) { onWall = true; break; }
                    }
                    if (onWall) { if (!hit) { hit = true; hitX = x; hitY = y; } }
                    else if (hit) { past = true; px = x; py = y; toPast = walked; }
                }
            }
        looked:
            if (!hit)
            {
                if (!stuck)
                    return;
                hitX = touching._state.positionX; hitY = touching._state.positionY;
            }
            FloodFrom(bx, by);
            if (past && !(stuck && free != null))
            {   // (steps are up / down / sideways: up to 1.4 times the real walk)
                int steps = StepsTo(px - ox, py - oy);
                if (steps >= 0 && (free == null || steps * WCell <= toPast * 1.42 + WallRoundRaw))
                {   // there's a way round: no dynamite needed
                    l.PastX = (short)px; l.PastY = (short)py; l.PastUntil = NonZeroTick(now + WallRoundKeepMs);
                    l.PastGoalX = goal.positionX; l.PastGoalY = goal.positionY;
                    WayTo((py - oy) / WCell * WSize + (px - ox) / WCell, l, ox, oy, now);
                    return;
                }
            }
            if (free == null)
                return;

            // of the walls it can get up to, round the spot where the way is closed: the most damaged, then the nearest
            Vehicle best = null; double bestScore = double.MaxValue; short sx = 0, sy = 0;
            foreach (Vehicle w in walls)
            {
                double fromHit = Helpers.distanceTo(w._state.positionX, w._state.positionY, (short)hitX, (short)hitY);
                if (fromHit > 80)
                    continue;
                double score = w._state.health + fromHit * 0.5;
                if (score >= bestScore)
                    continue;
                int at = CellBeside(w, ox, oy);
                if (at < 0)
                    continue;
                best = w; bestScore = score;
                sx = (short)(ox + at % WSize * WCell + WCell / 2); sy = (short)(oy + at / WSize * WCell + WCell / 2);
            }
            if (best == null)
                return;
            foreach (RoamingAttacker c in free)
                _dynamiteRuns[c] = new DynamiteRun { Wall = best, X = sx, Y = sy, Since = now };
        }

        /// <summary>The cell next to a built object the flood reached first; -1 = none.</summary>
        int CellBeside(Vehicle w, int ox, int oy)
        {
            int reach = w._type.PhysicalRadius + 30, at = -1;
            for (int y = Math.Max(0, (w._state.positionY - reach - oy) / WCell); y <= Math.Min(WSize - 1, (w._state.positionY + reach - oy) / WCell); y++)
                for (int x = Math.Max(0, (w._state.positionX - reach - ox) / WCell); x <= Math.Min(WSize - 1, (w._state.positionX + reach - ox) / WCell); x++)
                {
                    int i = y * WSize + x;
                    if (_wSteps[i] < 0 || (at >= 0 && _wSteps[i] >= _wSteps[at]))
                        continue;
                    double wx = ox + x * WCell + WCell / 2 - w._state.positionX, wy = oy + y * WCell + WCell / 2 - w._state.positionY;
                    if (wx * wx + wy * wy <= reach * reach)
                        at = i;
                }
            return at;
        }

        /// <summary>The flood's steps to a spot (px from the window's corner); -1 = outside it, or no way there.</summary>
        int StepsTo(int x, int y)
        {
            return x >= 0 && y >= 0 && x < WSize * WCell && y < WSize * WCell ? _wSteps[y / WCell * WSize + x / WCell] : -1;
        }

        /// <summary>The first straight stretch (up to 300 px) of the way the flood found to this cell.</summary>
        void WayTo(int cell, WallLook l, int ox, int oy, int now)
        {
            List<int> way = new List<int> { cell };
            while (_wSteps[cell] > 0)
            {
                int x = cell % WSize, y = cell / WSize, next = -1;
                for (int k = 0; k < 4 && next < 0; k++)
                {
                    int nx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                    if (nx >= 0 && ny >= 0 && nx < WSize && ny < WSize && _wSteps[ny * WSize + nx] == _wSteps[cell] - 1)
                        next = ny * WSize + nx;
                }
                if (next < 0)
                    return;
                way.Add(cell = next);
            }
            // (from the bot outwards: the farthest point still in a clear straight line)
            int sx = cell % WSize, sy = cell / WSize, pick = -1;
            for (int i = way.Count - 2; i >= 0 && way.Count - 2 - i < 60; i--)
            {
                int x = way[i] % WSize, y = way[i] / WSize, n = Math.Max(Math.Abs(x - sx), Math.Abs(y - sy)) * 2;
                if (n > 300 / WCell * 2)
                    break;
                bool clear = true;
                for (int k = 1; k <= n && clear; k++)
                    clear = !_wBlocked[(int)Math.Round(sy + (y - sy) * (double)k / n) * WSize + (int)Math.Round(sx + (x - sx) * (double)k / n)];
                if (clear)
                    pick = way[i];
            }
            if (pick < 0)
                return;
            l.WayX = (short)(ox + pick % WSize * WCell + WCell / 2); l.WayY = (short)(oy + pick / WSize * WCell + WCell / 2);
            l.WayUntil = NonZeroTick(now + 900);
        }

        /// <summary>The next stretch of the bot's way to its goal (raw points, from the bot itself): its road, or straight there.</summary>
        void RoadAhead(RoamingAttacker b, Helpers.ObjectState goal, WallLook l, int now, out List<int> xs, out List<int> ys)
        {
            xs = new List<int> { b._state.positionX }; ys = new List<int> { b._state.positionY };
            bool near = Helpers.distanceTo(b._state, goal) < 320 && EolRoads.WalkClear(b._state.positionX, b._state.positionY, goal.positionX, goal.positionY);
            if (!near)
            {
                if (l.Route == null || now - l.RouteTick > 5000 || Math.Abs(goal.positionX - l.GoalX) + Math.Abs(goal.positionY - l.GoalY) > 128)
                {
                    l.RouteTick = now; l.GoalX = goal.positionX; l.GoalY = goal.positionY;
                    l.Route = EolRoads.Route(EolRoads.NearestNode(b._state.positionX, b._state.positionY), EolRoads.NearestNode(goal.positionX, goal.positionY)) ?? new List<int>();
                }
                int from = 0; double bd = double.MaxValue;
                for (int i = 0; i < Math.Min(l.Route.Count, 60); i++)
                {
                    double d = Helpers.distanceTo(b._state, EolRoads.NodeState(l.Route[i]));
                    if (d < bd) { bd = d; from = i; }
                }
                // (the nearest road point can be behind it: from the farthest of the next few it can walk straight to)
                for (int i = Math.Min(l.Route.Count - 1, from + 4); i > from; i--)
                {
                    Helpers.ObjectState p = EolRoads.NodeState(l.Route[i]);
                    if (Helpers.distanceTo(b._state, p) < 400 && EolRoads.WalkClear(b._state.positionX, b._state.positionY, p.positionX, p.positionY))
                    { from = i; break; }
                }
                for (int i = from; i < Math.Min(l.Route.Count, from + 24); i++)
                {
                    Helpers.ObjectState p = EolRoads.NodeState(l.Route[i]);
                    xs.Add(p.positionX); ys.Add(p.positionY);
                }
                if (from + 24 < l.Route.Count)
                    return;
            }
            xs.Add(goal.positionX); ys.Add(goal.positionY);
        }

        /// <summary>Steps from (x, y) to every cell of the window a bot can walk to: the map's walls and every built object are solid.</summary>
        void FloodFrom(int bx, int by)
        {
            int ox = bx - WSize * WCell / 2, oy = by - WSize * WCell / 2;
            for (int y = 0; y < WSize; y++)
                for (int x = 0; x < WSize; x++)
                {
                    _wSteps[y * WSize + x] = -1;
                    _wBlocked[y * WSize + x] = !EolRoads.OnMainArea(ox + x * WCell + WCell / 2, oy + y * WCell + WCell / 2);
                }
            foreach (Vehicle v in _arena.getVehiclesInRange(bx, by, WSize * WCell * 3 / 4 + 100))
            {
                if (!(v is Computer) || v.IsDead || v.bCondemned || v._type == null || v._state == null || v._type.PhysicalRadius < 4)
                    continue;
                int r = v._type.PhysicalRadius + 10;   // (the 10 px the bots' movement keeps)
                for (int y = Math.Max(0, (v._state.positionY - r - oy) / WCell); y <= Math.Min(WSize - 1, (v._state.positionY + r - oy) / WCell); y++)
                    for (int x = Math.Max(0, (v._state.positionX - r - ox) / WCell); x <= Math.Min(WSize - 1, (v._state.positionX + r - ox) / WCell); x++)
                    {
                        double dx = ox + x * WCell + WCell / 2 - v._state.positionX, dy = oy + y * WCell + WCell / 2 - v._state.positionY;
                        if (dx * dx + dy * dy < r * r)
                            _wBlocked[y * WSize + x] = true;
                    }
            }
            // (pressed against a wall its own cell can count as solid: the nearest open one)
            int start = -1, bestD = int.MaxValue, mid = WSize / 2;
            for (int y = mid - 4; y <= mid + 4; y++)
                for (int x = mid - 4; x <= mid + 4; x++)
                {
                    int d = (x - mid) * (x - mid) + (y - mid) * (y - mid);
                    if (!_wBlocked[y * WSize + x] && d < bestD) { bestD = d; start = y * WSize + x; }
                }
            if (start < 0)
                return;
            int head = 0, tail = 0;
            _wSteps[start] = 0; _wQueue[tail++] = start;
            while (head < tail)
            {
                int i = _wQueue[head++], x = i % WSize, y = i / WSize;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                    if (nx < 0 || ny < 0 || nx >= WSize || ny >= WSize)
                        continue;
                    int j = ny * WSize + nx;
                    if (_wBlocked[j] || _wSteps[j] >= 0)
                        continue;
                    _wSteps[j] = _wSteps[i] + 1;
                    _wQueue[tail++] = j;
                }
            }
        }
    }
}
