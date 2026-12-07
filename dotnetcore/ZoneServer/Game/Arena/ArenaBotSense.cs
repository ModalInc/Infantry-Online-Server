using System;
using System.Collections.Generic;

using Assets;
using InfServer.Bots;
using InfServer.Protocol;

namespace InfServer.Game
{
    /// <summary>
    /// Arena-wide bot sense data: shots in flight (for dodging) and the per-human set of bots that
    /// get the full-rate pose stream.
    /// </summary>
    public abstract partial class Arena
    {
        /// <summary>(2026-12-07) Script hook: is a shot fired with this item (id as used) one a bot's repulsor field reacts to?
        /// Null = every explosive shot.</summary>
        public static Func<int, bool> RepulsorWorthyItem;

        sealed class TrackedShot
        {
            public Team Team;
            public object Owner;
            public double X, Y;     // world px (map y / 0.7)
            public double Vx, Vy;   // world px per 10 ms tick
            public int Born, Until;
            public double Reach;    // body this close to the shot's line is hit (blast + body)
            public bool FromPlayer; // (2026-12-01) fired by a player (bot shots at bots are settled the moment they're fired)
            public bool Explosive;  // (2026-12-01) a grenade / rocket / RR - something a repulsor field is worth popping for
            // (2026-12-07) a gravity shot (Graviton Gun / Pistol: vehicleGravity) pulls bodies near it towards it in flight
            public int Gravity, GravRadius, DamageMode, TriggerWeight, Proximity;
            public double Friction;  // per-tick speed loss of the shot (horizontalFriction)
        }

        /// <summary>(2026-12-07) a shot's per-tick speed loss from its horizontalFriction (per-mille-of-a-thousand guess:
        /// 10000 = 1 % a tick; tuned against a real client).</summary>
        public static double GravityShotFrictionScale = 1.0 / 1000000.0;
        static double GravityShotFriction(ItemInfo.Projectile p)
        {
            double f = p.horizontalFriction * GravityShotFrictionScale;
            return f > 0 && f < 0.5 ? f : 0;
        }

        /// <summary>(2026-12-07, measured / tuned) gravity-shot pull: velocity units per second per point of vehicleGravity.</summary>
        public static double GravityPullScale = 15.0, GravityPullBase = 5500.0;   // (measured: Gun 200 ~8,000/s, Pistol 100 ~7,000/s)

        /// <summary>
        /// (2026-12-07, owner: "make sure the graviton gun and pistol also effect the bots ... they do a pull towards the
        /// projectile ... for real people") the pull of every enemy gravity shot in flight near this bot, as an acceleration
        /// (velocity units per second, world axes). A player's client does this to its own player while the shot passes;
        /// the bot gets the same here. Follows the shot's team rule and trigger weight.
        /// </summary>
        readonly List<TrackedShot> _gravityShots = new List<TrackedShot>();

        /// <summary>(2026-12-07) is map point (x, y) inside a solid (blocked) tile?</summary>
        bool ShotInWall(double x, double y)
        {
            if (_tiles == null || _levelWidth <= 0)
                return false;
            int tx = (int)(x / 16), ty = (int)(y / 16);
            if (tx < 0 || ty < 0 || tx >= _levelWidth)
                return true;
            int i = ty * _levelWidth + tx;
            if (i < 0 || i >= _tiles.Length)
                return true;
            LvlInfo.Tile t = _tiles[i];
            if (!t.Blocked)
                return false;
            // only a real wall stops a shot (as for blasts): low rims it flies over and overhead physics don't count
            LvlInfo level = _server?._assets?.Level;
            if (level == null || level.PhysicsHigh == null || level.PhysicsLow == null
                || t.Physics >= level.PhysicsHigh.Length || t.Physics >= level.PhysicsLow.Length)
                return false;
            return level.PhysicsLow[t.Physics] <= 0 && level.PhysicsHigh[t.Physics] >= Vehicle.BlastWallMinHeight;
        }

        public bool GravityPullOn(Bot bot, int now, out double ax, out double ay)
        {
            ax = ay = 0;
            if (bot?._state == null || _gravityShots.Count == 0)
                return false;
            double bx = bot._state.positionX, by = bot._state.positionY / 0.7;
            double body = bot._type != null ? Math.Max(8, (int)bot._type.TriggerRadius) : 16;
            int weight = bot._type != null ? bot._type.Weight : 10000;
            bool any = false;
            lock (_gravityShots)
            {
                foreach (TrackedShot s in _gravityShots)
                {
                    if (s.Gravity == 0 || !s.FromPlayer || now - s.Until > 0 || ReferenceEquals(s.Owner, bot))
                        continue;
                    bool same = s.Team != null && s.Team == bot._team;
                    if (!Bot.BlastTeamRuleReaches(s.DamageMode, same))
                        continue;
                    if ((s.TriggerWeight > 0 && weight < s.TriggerWeight) || (s.TriggerWeight < 0 && weight > -s.TriggerWeight))
                        continue;
                    double t = (now - s.Born) / 10.0;   // ticks in flight
                    double travel;                        // distance covered (speed falls by Friction each tick)
                    if (s.Friction > 0 && s.Friction < 1)
                        travel = (1 - Math.Pow(1 - s.Friction, t)) / s.Friction;
                    else
                        travel = t;
                    double sx = s.X + s.Vx * travel, sy = s.Y + s.Vy * travel;
                    if (ShotInWall(sx, sy * 0.7))
                    {   // it hit a wall and burst there - no pull through walls
                        s.Until = now;
                        continue;
                    }
                    double dx = sx - bx, dy = sy - by, d = Math.Sqrt(dx * dx + dy * dy);
                    if (s.TriggerWeight != 0 && d <= s.Proximity + body)
                    {   // a shot that triggers on bodies (Graviton Gun) bursts on reaching one: its pull ends (measured);
                        // one that doesn't (Graviton Pistol) flies on past, still pulling (measured)
                        s.Until = now;
                        continue;
                    }
                    if (d > s.GravRadius + body)
                        continue;
                    // (measured on a player's client: Gun 200 ~8,000/s, Pistol 100 ~7,000/s - not in proportion)
                    double a = GravityPullBase + s.Gravity * GravityPullScale;
                    ax += dx / d * a;
                    ay += dy / d * a;
                    any = true;
                }
            }
            return any;
        }

        /// <summary>(2026-12-01) Track shots in flight even when bot dodging is off (the gametype's repulsor reflex needs them).</summary>
        public static bool TrackShotsAlways;
        /// <summary>(2026-12-01) A shot counts as explosive (repulsor-worthy) from this much explosive damage at its centre (item units).</summary>
        public static int RepulsorWorthyExplosive = 20000;
        readonly Dictionary<int, bool> _shotExplosiveByItem = new Dictionary<int, bool>();

        const int MaxTrackedShots = 160;
        const double InboundRangeRaw = 520.0;
        readonly List<TrackedShot> _trackedShots = new List<TrackedShot>(MaxTrackedShots);
        readonly Dictionary<int, double> _shotReachByItem = new Dictionary<int, double>();

        /// <summary>
        /// Record a projectile fired at (x, y) facing yaw so bots on other teams can dodge it.
        /// Called for player, bot and turret fire; no-op when dodging is off or there are no bots.
        /// </summary>
        /// <summary>Gunfire "noise" for curious bots (team, owner, x, y) - local 2026-11-14; set by the gametype.</summary>
        public static Action<Team, object, short, short> GunfireNoise;

        public void NoteProjectileFired(Team team, object owner, short x, short y, byte yaw, int itemId)
        {
            try { GunfireNoise?.Invoke(team, owner, x, y); }
            catch { /* script hook must never break routing */ }

            if ((!BotFeatures.Dodge && !TrackShotsAlways) || itemId <= 0 || _bots.Count == 0)
                return;

            ItemInfo it = _server?._assets?.getItemByID(itemId);
            bool multi = false;
            if (it is ItemInfo.MultiUse mu && mu.childItems != null && mu.childItems.Count > 0)
            {
                multi = mu.childItems.Count > 1;
                it = _server._assets.getItemByID(mu.childItems[0].id);
            }
            if (!(it is ItemInfo.Projectile p) || p.muzzleVelocity <= 0)
                return;

            double reach;
            bool explosive;
            lock (_shotReachByItem)
            {
                if (!_shotReachByItem.TryGetValue(p.id, out reach))
                {
                    int blast = 0;
                    try { blast = Helpers.getMaxBlastRadius(p); } catch (Exception) { }
                    reach = blast + 14.0;
                    _shotReachByItem[p.id] = reach;
                }
                if (!_shotExplosiveByItem.TryGetValue(p.id, out explosive))
                {
                    explosive = p.explosiveDamageRadius > 0 && Math.Max(p.explosiveDamageInner, p.explosiveDamageOuter) >= RepulsorWorthyExplosive;
                    _shotExplosiveByItem[p.id] = explosive;
                }
            }

            // (2026-12-07, owner: repulsor coil only "on things like grenades and laws and mortars") the gametype decides
            // which fired items a repulsor is worth popping for (by the item the shooter used, e.g. the GL, not its grenade)
            Func<int, bool> worthy = RepulsorWorthyItem;
            if (explosive && worthy != null)
            {
                try { explosive = worthy(itemId); } catch { }
            }

            double r = yaw * 1.5 * Math.PI / 180.0;
            double v = Math.Max(1.0, p.muzzleVelocity / 1000.0);
            int grav = p.vehicleGravity;
            int now = Environment.TickCount;
            TrackedShot s = new TrackedShot
            {
                Team = team,
                Owner = owner,
                X = x,
                Y = y / 0.7,
                Vx = Math.Sin(r) * v,
                Vy = -Math.Cos(r) * v,
                Born = now,
                Until = now + (int)Math.Min(1500.0, Math.Max(150.0, Math.Abs(p.aliveTime) * 10.0)),
                Reach = reach + (multi ? 12.0 : 0.0),
                FromPlayer = owner is Player,
                Explosive = explosive,
                Gravity = grav,
                // (measured: the pull reaches about twice the shot's event radius - a Pistol shot passing ~60 px off pulled)
                GravRadius = Math.Max(16, 2 * (p.damageEventRadius > 0 ? p.damageEventRadius : Helpers.getMaxBlastRadius(p))),
                DamageMode = p.damageMode,
                TriggerWeight = p.triggerWeight,
                Proximity = Math.Max(4, (int)p.proximityRadius),
                Friction = GravityShotFriction(p),
            };
            if (grav != 0)
            {   // a gravity shot pulls for its whole flight; kept in its own list (the shared one turns over in a second or
                // two with every bot's shots - graviton shots were dropped before they got anywhere: "sometimes doesnt do
                // anything"); it carries the shooter's own speed (inheritedSpeed, per mille) and doesn't slow in flight
                s.Until = now + Math.Max(150, Math.Abs(p.aliveTime) * 10);
                s.Friction = 0;
                Player shooter = owner as Player;
                if (shooter?._state != null && p.inheritedSpeed != 0)
                {
                    double inh = p.inheritedSpeed / 1000.0;
                    s.Vx += shooter._state.velocityX / 1000.0 * inh;
                    s.Vy += shooter._state.velocityY / 1000.0 * inh;
                }
                lock (_gravityShots)
                {
                    _gravityShots.RemoveAll(g => now - g.Until > 0);
                    if (_gravityShots.Count >= 64)
                        _gravityShots.RemoveAt(0);
                    _gravityShots.Add(s);
                }
                return;
            }

            lock (_trackedShots)
            {
                if (_trackedShots.Count >= MaxTrackedShots)
                    _trackedShots.RemoveAt(0);
                _trackedShots.Add(s);
            }
        }

        /// <summary>
        /// Enemy shots near <paramref name="bot"/>: 6 doubles each (x, y relative to the bot in world px,
        /// vx, vy per tick, reach, ticks left). Returns how many were written.
        /// </summary>
        internal int CollectInboundShots(Bot bot, int now, double[] buf, int max)
        {
            int n = 0;
            if (bot?._state == null || _trackedShots.Count == 0)
                return 0;

            double bx = bot._state.positionX;
            double by = bot._state.positionY / 0.7;
            double lim2 = InboundRangeRaw * InboundRangeRaw;
            lock (_trackedShots)
            for (int i = _trackedShots.Count - 1; i >= 0; i--)
            {
                TrackedShot s = _trackedShots[i];
                if (now - s.Until > 0)
                {
                    _trackedShots.RemoveAt(i);
                    continue;
                }
                if (n >= max || ReferenceEquals(s.Owner, bot))
                    continue;
                if (s.Team != null && s.Team == bot._team)
                    continue;

                double t0 = (now - s.Born) / 10.0;
                double sx = s.X + s.Vx * t0 - bx;
                double sy = s.Y + s.Vy * t0 - by;
                if (sx * sx + sy * sy > lim2)
                    continue;

                int o = n * 6;
                buf[o] = sx;
                buf[o + 1] = sy;
                buf[o + 2] = s.Vx;
                buf[o + 3] = s.Vy;
                buf[o + 4] = s.Reach;
                buf[o + 5] = (s.Until - now) / 10.0;
                n++;
            }
            return n;
        }

        /// <summary>
        /// (2026-12-01) An enemy PLAYER's explosive shot (grenade, rocket, RR...) on course to hit this bot: it passes within its
        /// blast + the bot's body, still alive, arriving within <paramref name="maxEtaMs"/>. <paramref name="etaMs"/> = soonest.
        /// </summary>
        public bool IncomingExplosive(Bot bot, int now, int maxEtaMs, out int etaMs)
        {
            etaMs = int.MaxValue;
            if (bot?._state == null || _trackedShots.Count == 0)
                return false;
            double bx = bot._state.positionX, by = bot._state.positionY / 0.7;
            double body = bot._type != null ? Math.Max(8, (int)bot._type.TriggerRadius) : 16;
            bool found = false;
            lock (_trackedShots)
            {
                foreach (TrackedShot s in _trackedShots)
                {
                    if (!s.Explosive || !s.FromPlayer || now - s.Until > 0 || ReferenceEquals(s.Owner, bot))
                        continue;
                    if (s.Team != null && s.Team == bot._team)
                        continue;
                    double t0 = (now - s.Born) / 10.0;
                    double sx = s.X + s.Vx * t0 - bx, sy = s.Y + s.Vy * t0 - by;
                    double v2 = s.Vx * s.Vx + s.Vy * s.Vy;
                    if (v2 <= 0)
                        continue;
                    double t = -(sx * s.Vx + sy * s.Vy) / v2;          // ticks to the closest point
                    if (t < 0)
                        continue;                                       // already going away
                    int eta = (int)(t * 10);
                    if (eta > maxEtaMs || s.Until - now < eta)
                        continue;                                       // too far off, or it bursts before it gets here
                    double cx = sx + s.Vx * t, cy = sy + s.Vy * t;
                    if (cx * cx + cy * cy > (s.Reach + body) * (s.Reach + body))
                        continue;                                       // it will miss
                    if (eta < etaMs) etaMs = eta;
                    found = true;
                }
            }
            return found;
        }

        readonly HashSet<ushort> _fastRoutedBots = new HashSet<ushort>();
        readonly List<KeyValuePair<long, ushort>> _fastRouteScratch = new List<KeyValuePair<long, ushort>>(64);
        int _tickFastRouteRefresh;
        const int FastRouteRefreshMs = 100;

        /// <summary>True when this bot is among some human's nearest <see cref="BotFeatures.RouteNearCap"/> bots.</summary>
        internal bool IsBotFastRouted(ushort botId, int now)
        {
            if (BotFeatures.RouteNearCap <= 0)
                return true;
            if (_tickFastRouteRefresh == 0 || now - _tickFastRouteRefresh >= FastRouteRefreshMs || now - _tickFastRouteRefresh < 0)
                RefreshFastRoutedBots(now);
            return _fastRoutedBots.Contains(botId);
        }

        void RefreshFastRoutedBots(int now)
        {
            _tickFastRouteRefresh = now == 0 ? 1 : now;
            _fastRoutedBots.Clear();
            int cap = BotFeatures.RouteNearCap;
            long range = GetBotHighRateViewRange();
            long r2 = range * range;

            foreach (Player p in Players)
            {
                Helpers.ObjectState v = p?._state;
                if (v == null)
                    continue;
                _fastRouteScratch.Clear();
                foreach (Bot b in _bots)
                {
                    if (b == null || b.IsDead || b._state == null)
                        continue;
                    long dx = b._state.positionX - v.positionX;
                    long dy = b._state.positionY - v.positionY;
                    long d = dx * dx + dy * dy;
                    if (d <= r2)
                        _fastRouteScratch.Add(new KeyValuePair<long, ushort>(d, b._id));
                }
                if (_fastRouteScratch.Count > cap)
                    _fastRouteScratch.Sort((a, c) => a.Key.CompareTo(c.Key));
                for (int i = 0; i < _fastRouteScratch.Count && i < cap; i++)
                    _fastRoutedBots.Add(_fastRouteScratch[i].Value);
            }
        }
    }
}
