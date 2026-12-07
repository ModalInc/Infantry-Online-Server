 using System;
using System.Collections.Generic;
using System.Text;

using InfServer;
using InfServer.Game;
using InfServer.Protocol;

using Assets;
using Axiom.Math;
using Bnoerj.AI.Steering;

namespace InfServer.Bots
{
    // Bot Class
    /// Represents a bot, inherited from a vehicle
    ///////////////////////////////////////////////////////
    public partial class Bot : Vehicle, IEventObject
    {   // Member variables
        ///////////////////////////////////////////////////
        public new VehInfo.Car _type;                   //The car type we represent
        public string _alias;                           //Display name for killfeed and team list
        /// <summary>Current-game kills (score charts / Eol reflection).</summary>
        public int _kills;
        /// <summary>Current-game deaths (score charts / Eol reflection).</summary>
        public int _deaths;
        /// <summary>Current-game kill points for chart sorting.</summary>
        public int _killPoints;
        /// <summary>Experience used by SkillLogic (@N) for flag / item gates.</summary>
        public int _experience;
        /// <summary>Optional skill / attribute quantities for SkillLogic (bare id / -attr).</summary>
        public Dictionary<int, int> _skills;
        /// <summary>Snapshot of stats from the previous game (ScorePreviousGame chart).</summary>
        public Data.PlayerStats _statsLastGame;
        public MovementController _movement;            //Our movement controller
        public WeaponController _weapon;                //Active combat gun (may swap close/far each tick)
        /// <summary>Stable close / slot-0 controller (never overwritten by engage swaps).</summary>
        public WeaponController _weaponClose;
        /// <summary>Optional far weapon (slot 1). When set, engage uses range-based selection.</summary>
        public WeaponController _weaponFar;
        /// <summary>Item meta for <see cref="_weaponClose"/> (close).</summary>
        public ItemInfo _weaponCloseItem;
        /// <summary>Item meta for <see cref="_weaponFar"/>.</summary>
        public ItemInfo _weaponFarItem;

        /// <summary>
        /// Who last hurt this bot (a Player, a Bot or a turret Computer) and when (local change 2026-11-13) - lets
        /// scripts react like players: retaliate, or protect a teammate who is taking damage.
        /// </summary>
        /// <summary>(2026-11-22, owner: the shimmer board bot keeps turning its shimmer off - leave it on) true = this bot's
        /// cloak / stealth / shimmer stays on: not hidden after it fires, not switched off at low energy.</summary>
        public bool KeepCloakOn;
        public object LastHurtBy;
        public int LastHurtTick;
        public void NoteHurtBy(object who)
        {
            if (who == null || who == this)
                return;
            LastHurtBy = who;
            LastHurtTick = Environment.TickCount;
            if (LastHurtTick == 0) LastHurtTick = 1;
        }
        /// <summary>Sticky combat gun (reload / fire-delay aware).</summary>
        public WeaponController _combatWeaponLocked;
        /// <summary>
        /// Optional override for combat weapon pick (e.g. alien lure filter).
        /// Args: bot, target state, has LOS. Return null to use default range select.
        /// </summary>
        public Func<Bot, Helpers.ObjectState, bool, WeaponController> CombatWeaponSelector;

        /// <summary>Combat drive commit — holds thrust/strafe briefly to reduce rubber-band vel flips.</summary>
        public int _combatDriveCommitTick;
        public float _combatDriveCommitF;
        public float _combatDriveCommitS;

        public int _itemUseID;                          //The item we're using

        public List<ItemInfo.UtilityItem> _activeEquip;	//Our active equipment

        /// <summary>Player ids that already received <c>SC_Vehicles</c> for this bot (ranged spawn / walk-in).</summary>
        readonly HashSet<int> _clientsAwareOfBot = new HashSet<int>();

        /// <summary>Spectators following this player-mimic bot hull (right-click spectate).</summary>
        public readonly List<Player> _spectators = new List<Player>();

        public BotMovementMode MovementMode { get; set; } = BotMovementMode.Legacy;

        public BotLoadout Loadout { get; private set; }

        public BotNavigator Navigation { get; private set; }

        /// <summary>Shared action runtime (AttackPlayer, CaptureFlag, …). Always available.</summary>
        public InfServer.Game.Modules.BotActions.BotActionRuntime Actions { get; private set; }

        private BotMotionRequest _motionRequest;
        private int _tickWallEscapeUntil;
        private int _stuckWatchTick;
        private short _stuckWatchX, _stuckWatchY;
        private int _stuckStrikes;
        private int _insidePhysicsTries;
        private int _droppedForDeathTick = int.MinValue;

        // ---- wall sense (local 2026-11-14): never face a wall and stay there
        private int _wallSenseTick, _wallSampleTick, _wallPressStrikes;
        private short _wallSampleX, _wallSampleY;
        private static int _wallSenseLogTick;
        private int _escapeStreak;
        private short _escapeX, _escapeY;

        /// <summary>Tick of this bot's last wall / corner escape (0 = never) - scripts drop the goal that walled it in.</summary>
        public int LastWallEscapeTick { get; private set; }

        /// <summary>How many of 8 directions are blocked within <paramref name="r"/> px (3+ = boxed into a corner).</summary>
        private int CountBlockedAround(int r)
        {
            int n = 0;
            for (int k = 0; k < 8; k++)
                if (BotWallAvoidance.ProbeOpen(this, _state.positionX, _state.positionY, k * 30.0, r) < r - 8)
                    n++;
            return n;
        }

        /// <summary>
        /// Every 0.4 s: a bot that wants to move, has a wall right ahead of where it's going, and has covered
        /// under 48 px in the last 1.2 s is "pressing a wall". After ~1 s of that it looks round 16 directions for
        /// the longest clear run (a doorway / open ground), prefers ones not straight back where it came from,
        /// drives through it for ~1 s, then re-paths from there. Applies to every bot, in or out of combat.
        /// </summary>
        /// <summary>(2026-11-26, owner: "it needs to be SMOOTH ALWAYS") a big vehicle (radius 24 px and up - the Harriers) slides
        /// along walls as a circle (MovementController); the wall-escape kicks below threw it onto sudden new routes - the
        /// jolts. They're off for it (its own script brings it back to its route if it really gets stuck).</summary>
        bool BigVehicle { get { return _type != null && _type.PhysicalRadius >= 24; } }

        private void WallSense(int now)
        {
            if (MovementMode != BotMovementMode.Api || _state == null || _movement == null || _arena == null || IsDead || BigVehicle
                || RideOn != null || _seatVehicle != null)   // (2026-12-05: a riding / seated bot goes with its vehicle)
                return;
            if (_movement.IsMovementFrozen || now - _pinUntil < 0)
                return;
            if (_wallSenseTick != 0 && now - _wallSenseTick < 400)
                return;
            _wallSenseTick = now == 0 ? 1 : now;

            if (_wallSampleTick == 0 || now - _wallSampleTick >= 1200)
            {
                _wallSampleTick = now == 0 ? 1 : now;
                _wallSampleX = _state.positionX;
                _wallSampleY = _state.positionY;
            }

            SteeringController steering = _movement as SteeringController;
            bool wants = steering != null
                && (Math.Abs(steering.AnalogForward) > 0.25f || Math.Abs(steering.AnalogStrafe) > 0.25f
                    || steering.FollowPath != null || Navigation.HasPath);
            double travel = TravelYaw();
            if (double.IsNaN(travel))
            {
                // standing: the direction it is trying to go (body-relative drive), else where it faces
                if (steering != null && (Math.Abs(steering.AnalogForward) > 0.05f || Math.Abs(steering.AnalogStrafe) > 0.05f))
                    travel = BotWallAvoidance.WrapYaw(_state.yaw + Math.Atan2(steering.AnalogStrafe, steering.AnalogForward) * 120.0 / Math.PI);
                else
                    travel = _state.yaw;
            }
            int ahead = BotWallAvoidance.ProbeOpen(this, _state.positionX, _state.positionY, travel, 40);
            int mdx = _state.positionX - _wallSampleX, mdy = _state.positionY - _wallSampleY;
            bool slow = mdx * mdx + mdy * mdy < 48 * 48 && now - _wallSampleTick >= 800;
            // escaped far enough from the last escape spot: the streak is over
            int edx = _state.positionX - _escapeX, edy = _state.positionY - _escapeY;
            if (_escapeStreak > 0 && edx * edx + edy * edy > 200 * 200)
                _escapeStreak = 0;
            // Pressing a wall, OR wedged in a corner (wants to move, hardly moving - the wall may be off to the
            // side, not dead ahead): after ~1.2 s, scan for the way out.
            bool cornered = slow && CountBlockedAround(56) >= 3;
            if (!(wants && slow && (ahead < 28 || cornered)))
            {
                _wallPressStrikes = 0;
                return;
            }
            if (++_wallPressStrikes < 3)
                return;
            _wallPressStrikes = 0;

            // Scan all round (24 directions, out to 480 px) for the longest clear run - a doorway or open
            // ground - preferring roughly the way it wanted to go, never straight back into the same wall.
            double bestYaw = double.NaN;
            double bestScore = -1;
            for (int k = 0; k < 24; k++)
            {
                double yaw = BotWallAvoidance.WrapYaw(travel + k * 10.0);
                int free = BotWallAvoidance.ProbeOpen(this, _state.positionX, _state.positionY, yaw, 480);
                if (free < 64)
                    continue;
                double off = Math.Abs(Helpers.calculateDifferenceInAngles(travel, yaw));   // yaw units, 0..120
                double score = free * (1.0 - 0.25 * off / 120.0) + (HumanRng.NextDouble() * 24);
                if (off < 15)
                    score *= 0.5;   // that's the wall we're pressing
                if (score > bestScore) { bestScore = score; bestYaw = yaw; }
            }
            if (double.IsNaN(bestYaw))
                return;

            // Each repeat escape near the same spot commits longer, so it really leaves the corner instead of
            // being steered straight back in; the brain is told to drop that goal (LastWallEscapeTick).
            if (_escapeStreak == 0)
            {
                _escapeX = _state.positionX;
                _escapeY = _state.positionY;
            }
            _escapeStreak++;
            int hold = _escapeStreak <= 1 ? 900 + HumanRng.Next(400) : _escapeStreak == 2 ? 1700 : 2600;
            _pinYaw = bestYaw;
            _pinUntil = now + hold;
            LastWallEscapeTick = now == 0 ? 1 : now;
            Navigation.Clear();   // re-path from the new spot once through
            if (now - _wallSenseLogTick > 5000)
            {
                _wallSenseLogTick = now;
                Log.write(TLog.Normal, "[bot] {0} was pressing a wall - heading for the opening at yaw {1:F0}", _id, bestYaw);
            }
        }
        private int _tickHullRefresh;
        private readonly HashSet<int> _playersSeenDead = new HashSet<int>();

        /// <summary>
        /// No invisible bots (local 2026-11-14): a client can drop a bot's body (death graphic, respawn screen)
        /// while the server still believes it has it - the bot then shoots from nowhere. Every ~6 s re-send the
        /// hull (SC_Vehicles repair, no Leave/Enter) to players near the bot so it can never stay invisible.
        /// </summary>
        private void RefreshHullForNearbyClients(int now)
        {
            if (_arena == null || _state == null || IsDead)
                return;
            if (_tickHullRefresh == 0)
            {
                _tickHullRefresh = now + 3000 + (_id % 3000);   // stagger bots
                return;
            }
            if (now - _tickHullRefresh < 0)
                return;
            _tickHullRefresh = now + 500;
            // ONE re-send per player, at the moment they respawn (dead -> alive): that's when a client may have
            // dropped bot bodies, and the screen is changing anyway so nothing visibly jumps. No periodic
            // re-sends at all (those showed as bots "teleporting" - every 6 s, even while you were dead).
            List<Player> near = _arena.getPlayersAndSpecInRange(_state.positionX, _state.positionY, Arena.GetBotHighRateViewRange());
            if (near == null)
                return;
            bool any = false;
            foreach (Player p in near)
            {
                if (p == null)
                    continue;
                if (p.IsDead)
                {
                    _playersSeenDead.Add(p._id);
                    continue;
                }
                if (_playersSeenDead.Remove(p._id))
                {
                    ClearClientAwareOfBot(p);
                    any = true;
                }
            }
            if (any)
                RequestHullReattach(now + 3000);
        }

        /// <summary>Nearest spot (8 px steps out to <paramref name="maxR"/>) this bot can stand on with clear tiles around it.</summary>
        private Helpers.ObjectState? NearestFreeSpot(int maxR)
        {
            for (int r = 8; r <= maxR; r += 8)
            {
                for (int i = 0; i < 16; i++)
                {
                    double a = i * Math.PI / 8;
                    short x = (short)(_state.positionX + Math.Cos(a) * r);
                    short y = (short)(_state.positionY + Math.Sin(a) * r);
                    if (BotWallAvoidance.IsImpassable(this, x, y))
                        continue;
                    bool clear = true;
                    for (int k = 0; k < 8 && clear; k++)
                    {
                        double b = k * Math.PI / 4;
                        if (BotWallAvoidance.IsImpassable(this, (short)(x + Math.Cos(b) * 12), (short)(y + Math.Sin(b) * 12)))
                            clear = false;
                    }
                    if (clear)
                        return new Helpers.ObjectState { positionX = x, positionY = y };
                }
            }
            return null;
        }

        /// <summary>
        /// Last-resort stuck watchdog (local change 2026-11-13): a bot that wants to move but hasn't gone 20 px in
        /// ~2.4 s gets out - wedged inside / against physics it is nudged to the nearest open spot; otherwise it
        /// takes a fresh escape route. No bot stays stuck on a wall.
        /// </summary>
        private void StuckWatchdog(int now)
        {
            if (MovementMode != BotMovementMode.Api || _state == null || _movement == null || _arena == null || BigVehicle)
                return;
            // (2026-12-05) a bot riding a vehicle (a seated gunner) goes where the vehicle goes - over walls too: never nudged
            // or sent on escape routes (it was nudged off "physics" under a Harrier every tick and snapped back: turret jitter)
            if (RideOn != null || _seatVehicle != null)
                return;
            if (_stuckWatchTick != 0 && now - _stuckWatchTick < 600)
                return;

            // Standing ON physics it can't occupy (landed / knocked onto a green or yellow patch): walk off it
            // toward the nearest clear spot first; only if that fails twice, a tiny nudge (no visible "respawn").
            if (BotWallAvoidance.IsImpassable(this, _state.positionX, _state.positionY))
            {
                _stuckWatchTick = now == 0 ? 1 : now;
                Helpers.ObjectState free = NearestFreeSpot(96);
                if (free == null)
                    return;
                if (_insidePhysicsTries < 2)
                {
                    _insidePhysicsTries++;
                    double ddx = free.positionX - _state.positionX, ddy = free.positionY - _state.positionY;
                    _pinYaw = BotWallAvoidance.WrapYaw(Math.Atan2(ddx, -ddy) * 180.0 / Math.PI / 1.5);
                    _pinUntil = now + 500;
                    return;
                }
                _insidePhysicsTries = 0;
                Navigation.Clear();
                Log.write(TLog.Normal, "[bot] {0} (veh {1}) was on physics at ({2},{3}) - nudged to ({4},{5})",
                    _id, _type?.Id, _state.positionX, _state.positionY, free.positionX, free.positionY);
                _movement.warp(new Helpers.ObjectState { positionX = free.positionX, positionY = free.positionY, positionZ = _state.positionZ, yaw = _state.yaw });
                return;
            }
            _insidePhysicsTries = 0;
            if (_movement != null && _movement.InKnockback)
            {   // (2026-12-07) thrown by a blast: the stuck watch starts again after it
                _stuckStrikes = 0;
                _stuckWatchTick = 0;
                return;
            }
            if (_stuckWatchTick != 0 && now - _stuckWatchTick < 1200)
                return;

            SteeringController steering = _movement as SteeringController;
            bool wants = steering != null && !_movement.IsMovementFrozen
                && (Math.Abs(steering.AnalogForward) > 0.25f || Math.Abs(steering.AnalogStrafe) > 0.25f
                    || steering.FollowPath != null || Navigation.HasPath);
            int dx = _state.positionX - _stuckWatchX, dy = _state.positionY - _stuckWatchY;
            bool moved = _stuckWatchTick == 0 || dx * dx + dy * dy >= 20 * 20;
            _stuckWatchTick = now == 0 ? 1 : now;
            _stuckWatchX = _state.positionX;
            _stuckWatchY = _state.positionY;
            if (!wants || moved)
            {
                _stuckStrikes = 0;
                return;
            }
            if (++_stuckStrikes < 2)
                return;
            _stuckStrikes = 0;

            // Boxed in but not on physics: take a fresh route out (never teleport for this).
            Helpers.ObjectState? escape = BotWallAvoidance.FindEscapeWaypoint(this);
            if (escape == null)
                return;
            Navigation.Clear();
            Navigation.NavigateTo(escape, new BotNavigateOptions
            {
                ForceRequeue = true,
                PathStartIndex = 0,
                RequeueMinMs = 400,
                Priority = PathPriority.Combat,
            });
            FollowNavigationPath();
            _tickWallEscapeUntil = now + 900;
        }
        /// <summary>
        /// When true, death uses scripted revive at the spawn anchor (same identity/name) instead of permanent removal.
        /// Set at spawn by the game script; default false = die and leave arena lists.
        /// </summary>
        public bool bRespawn;
        /// <summary>
        /// Deathmatch-style life limit. <c>0</c> = unlimited respawns; <c>N &gt; 0</c> = leave the game after <c>N</c> deaths
        /// (no further anchor revive). Compared against <see cref="_deaths"/> after each kill.
        /// </summary>
        public int MaxDeaths;
        /// <summary>True when <see cref="MaxDeaths"/> &gt; 0 and <see cref="_deaths"/> has reached that limit.</summary>
        public bool HasExhaustedDeaths => MaxDeaths > 0 && _deaths >= MaxDeaths;
        /// <summary>Script-owned anchor revive in progress — corpse stays at death site until revived or cancelled.</summary>
        public bool bDropshipRespawnPending;
        /// <summary>A corpse waiting for a script respawn longer than this is removed (the script lost it).</summary>
        public const int BotPendingCorpseMaxMs = 45000;

        // ---------- jumps (2026-11-17) ----------
        int _jumpStartTick, _jumpDurationMs;
        short _jumpPeakZ, _jumpBaseZ;
        /// <summary>True while a jump arc is running.</summary>
        public bool IsJumping => _jumpStartTick != 0;

        /// <summary>Start a jump: up to <paramref name="peakZ"/> above the bot's normal height and back down over
        /// <paramref name="durationMs"/>. Ignored while already in the air.</summary>
        public bool StartJump(short peakZ, int durationMs)
        {
            if (_jumpStartTick != 0 || IsDead || _state == null || durationMs <= 0 || peakZ <= 0)
                return false;
            _jumpBaseZ = _state.positionZ;
            _jumpPeakZ = peakZ;
            _jumpDurationMs = durationMs;
            _jumpStartTick = Environment.TickCount == 0 ? 1 : Environment.TickCount;
            return true;
        }

        void ApplyJumpArc(int now)
        {
            if (_jumpStartTick == 0 || _state == null)
                return;
            double t = (now - _jumpStartTick) / (double)_jumpDurationMs;
            if (t >= 1 || t < 0 || IsDead)
            {
                _state.positionZ = _jumpBaseZ;
                _state.velocityZ = 0;
                _jumpStartTick = 0;
                return;
            }
            // a parabola: 0 at the start and end, the peak half way
            _state.positionZ = (short)(_jumpBaseZ + 4 * _jumpPeakZ * t * (1 - t));
            _state.velocityZ = (short)(t < 0.5 ? 1 : -1);
        }
        /// <summary>Health in the last routed update (a change routes the bot at once - team health bars).</summary>
        public short _lastRoutedHealth = -1;
        /// <summary>The most health this bot has had (its full bar - bots can have more HP than their vehicle type).</summary>
        public short _peakHealth;
        /// <summary>(2026-11-17, owner: "the HP does not show for the queen ... not other alien hp, just the queen") everyone
        /// sees this bot's real health bar (other bots report full health to enemies).</summary>
        public bool ShowHealthToAll;
        /// <summary>(2026-11-26) a bot riding another vehicle (a Harrier's gunner): every tick it takes that vehicle's position
        /// (+ RideOffsetY) and speed, right before its update goes out - so it never trails behind it.</summary>
        public Vehicle RideOn;
        public short RideOffsetY;
        /// <summary>(2026-12-05, owner: "when the gunner is aiming and shooting the actual turret moves ... the driver shoots not
        /// the gunner") a gunner bot sitting in a vehicle's turret seat (a Dependent child of a bot hull): clients are told it
        /// is in that seat exactly like a player gunner (SC_BindVehicle), and its pose goes out as the seat's - so the turret
        /// turns with its aim and its shots leave the turret. Set RideOn to the hull too.</summary>
        public Vehicle SeatVehicle
        {
            get { return _seatVehicle; }
            set
            {
                if (ReferenceEquals(value, _seatVehicle))
                    return;
                if (_seatVehicle != null)
                    UnseatOnClients(_seatVehicle);
                if (_seatVehicle != null && ReferenceEquals(_seatVehicle.SeatedBot, this))
                    _seatVehicle.SeatedBot = null;
                _seatVehicle = value;
                if (value != null)
                    value.SeatedBot = this;
                _seatYaw = -1; _seatAimF = -1;
            }
        }
        Vehicle _seatVehicle;

        /// <summary>(2026-12-05) out of the seat on every client it was put in: its body back (Bind body, body) and the seat empty
        /// (Bind seat, none) - the two packets Vehicle.playerLeave sends for a player. Only to clients it was bound for.</summary>
        void UnseatOnClients(Vehicle seat)
        {
            try
            {
                if (_arena == null || _seatBound.Count == 0)
                    return;
                foreach (Player p in _arena.Players)
                {
                    if (p?._client == null || !_seatBound.ContainsKey(p._id))
                        continue;
                    Player[] one = { p };
                    if (!IsDead && !bCondemned)
                        Helpers.Object_VehicleBind(one, this, this);
                    if (!seat.bCondemned)
                        Helpers.Object_VehicleBind(one, seat, null);
                }
            }
            catch (Exception ex) { Log.write(TLog.Warning, "Bot {0}: unseat: {1}", _id, ex.Message); }
            _seatBound.Clear();
        }
        /// <summary>(2026-12-05) the class it shows as on the player list (PlayerEnter) - a driver bot whose own type is the
        /// vehicle it drives (for the vehicle's movement) shows as its crew class (0 = its own type).</summary>
        public ushort WireBaseTypeId;
        /// <summary>A driver in a normal (engine-made) vehicle's driving seat: its own body is never sent (the client makes it
        /// from PlayerEnter, as for a player) - it would be a second copy of the vehicle.</summary>
        public bool DrivesSeat { get { return SeatVehicle != null && SeatVehicle._type != null && SeatVehicle._type.Type == Assets.VehInfo.Types.Car; } }
        /// <summary>(2026-12-05) a driver whose gunner does the shooting: it keeps its guns (for ranges and the fight AI) but
        /// never fires or turns to aim (BotCombat.TryAimAndFire).</summary>
        public bool HoldFire;
        /// <summary>Per client: bumped every time this bot's vehicle create is (re)sent - a seated gunner re-binds when it changes.</summary>
        readonly Dictionary<int, int> _awareSerial = new Dictionary<int, int>();
        int _awareSerialNext;
        /// <summary>Per client: the (hull, gunner) aware serials this gunner was last bound into its seat at.</summary>
        readonly Dictionary<int, long> _seatBound = new Dictionary<int, long>();
        public int AwareSerialFor(Player p)
        {
            int s;
            return p != null && _awareSerial.TryGetValue(p._id, out s) ? s : 0;
        }
        public bool SeatBoundAt(Player p, long key)
        {
            long k;
            return p != null && _seatBound.TryGetValue(p._id, out k) && k == key;
        }
        public void NoteSeatBound(Player p, long key)
        {
            if (p != null) _seatBound[p._id] = key;
        }
        /// <summary>(2026-12-06, owner: games crashing in fights) out of the seat on ONE client, before that client is told
        /// this bot left (a list refresh): a seat whose gunner the game no longer knows crashes it. RouteSeatedBot binds it
        /// again once the client has it back.</summary>
        public void UnseatOnClient(Player p)
        {
            if (p?._client == null || _seatVehicle == null || !_seatBound.ContainsKey(p._id))
                return;
            try
            {
                Player[] one = { p };
                if (!IsDead && !bCondemned)
                    Helpers.Object_VehicleBind(one, this, this);
                if (!_seatVehicle.bCondemned)
                    Helpers.Object_VehicleBind(one, _seatVehicle, null);
            }
            catch (Exception ex) { Log.write(TLog.Warning, "Bot {0}: unseat for one: {1}", _id, ex.Message); }
            _seatBound.Remove(p._id);
        }
        /// <summary>(2026-11-18) never on the team list again (a vehicle bot whose rider carries on as another bot).</summary>
        public bool HideFromNamelist;
        private int[] _utilityArmorIgnore = new int[6];
        private int[] _utilityArmorPercent = new int[6];
        private BotUtilityMovementModifiers _utilityMovementMods;

        private int _tickLastPoll;                      //The last tick at which poll was called
        private int _tickLastUpdate;                    //HACK: For stemming the flow of updates
        private short _lastSentPosX;
        private short _lastSentPosY;
        private byte _lastSentYaw;
        /// <summary>Fake client tick (low 16 bits of player-style updateTick).</summary>
        internal ushort _clientTick;
        /// <summary>Last position sent through player-mimic route (warp audience).</summary>
        internal short _lastPlayerRoutePosX;
        internal short _lastPlayerRoutePosY;
        internal bool _hasPlayerRoutePos;
        /// <summary>Wall clock of last player-mimic route (for Δpos→wire velocity).</summary>
        internal int _tickLastPlayerRoute;
        /// <summary>Wire velocity overrides for the next CaptureBotPose (0 = use state).</summary>
        internal short _wireVelX;
        internal short _wireVelY;
        internal bool _wireVelOverride;

        /// <summary>
        /// Align outbound velocity with actual position travel so client coast matches
        /// the next absolute pose (kills residual lag when sim vel under-reports).
        /// </summary>
        public void PreparePlayerMimicWireVelocity()
        {
            _wireVelOverride = false;
            if (!_hasPlayerRoutePos || _tickLastPlayerRoute == 0 || _state == null)
                return;

            int now = Environment.TickCount;
            int dt = now - _tickLastPlayerRoute;
            if (dt < 8 || dt > 250)
                return;

            int ddx = _state.positionX - _lastPlayerRoutePosX;
            int ddy = _state.positionY - _lastPlayerRoutePosY;
            if (ddx == 0 && ddy == 0)
                return;

            // Server integrates: pos += (vel/10000)*dt ; Y also *= 0.70 in MovementController.
            long synX = (long)ddx * 10000L / dt;
            long synY = (long)(ddy * 10000L / (dt * 0.70));
            if (synX > short.MaxValue) synX = short.MaxValue;
            if (synX < short.MinValue) synX = short.MinValue;
            if (synY > short.MaxValue) synY = short.MaxValue;
            if (synY < short.MinValue) synY = short.MinValue;

            short simX = _state.velocityX;
            short simY = _state.velocityY;
            // Prefer synthesized when it better explains the observed travel.
            if (Math.Abs(synX) > Math.Abs(simX) + 40 || Math.Abs(synY) > Math.Abs(simY) + 40)
            {
                _wireVelX = (short)synX;
                _wireVelY = (short)synY;
                _wireVelOverride = true;
            }
        }

        /// <summary>
        /// Player-mimic updateTick: low 16 bits must be wall-clock ms (GetTickCount &amp; 0xFFFF),
        /// same as real <c>CS_PlayerUpdate.tickCount</c>. The client steps remote car physics
        /// by that delta — advancing +1 per packet under-stepped ~40x and looked laggy.
        /// </summary>
        public int AdvancePlayerStyleUpdateTick()
        {
            int now = Environment.TickCount;
            _clientTick = (ushort)(now & 0xFFFF);
            int updateTick = ((now >> 16) << 16) + _clientTick;
            // Do not overwrite _state.lastUpdate with the wire tick — server extrapolation
            // and bot AI use Environment.TickCount space via writeStateFromPhysics.
            _state.lastUpdateServer = now;
            return updateTick;
        }

        /// <summary>~60 Hz while moving under observation (player-like density without flood).</summary>
        private const int MovingUpdateIntervalMs = 33;   // local 2026-11-13: 30 Hz (was 16 = 60 Hz) - smooth with client extrapolation, half the traffic
        /// <summary>~50 Hz while paused under observation (aim / fire stalls).</summary>
        private const int ObservedIdleUpdateIntervalMs = 50;   // local 2026-11-13 (was 20)
        /// <summary>No observer in weapon/view probe — radar-only pose.</summary>
        private const int RadarOnlyUpdateIntervalMs = 1500;
        /// <summary>Warps / teleports only; normal motion relies on <see cref="MovingUpdateIntervalMs"/>.</summary>
        private const short WarpPosDeltaForImmediateUpdate = 32;
        /// <summary>Any position change while observed (idle path).</summary>
        private const short MinPosDeltaForUpdate = 1;
        private const byte MinYawDeltaForUpdate = 1;
        /// <summary>Reuse observer sample briefly to avoid alloc every poll.</summary>
        private const int NearbyPlayerSampleMs = 40;

        int _tickNearbyPlayerSample;
        int _cachedNearbyPlayerCount;

        /// <summary>True if this client was already sent the bot vehicle create.</summary>
        public bool IsClientAwareOfBot(Player player)
        {
            return player != null && _clientsAwareOfBot.Contains(player._id);
        }

        /// <summary>Mark clients that received <c>SC_Vehicles</c> for this bot.</summary>
        public void MarkClientsAwareOfBot(IEnumerable<Player> players)
        {
            if (players == null)
                return;
            foreach (Player p in players)
            {
                if (p != null)
                {
                    _clientsAwareOfBot.Add(p._id);
                    _awareSerial[p._id] = ++_awareSerialNext;
                }
            }
        }

        public void MarkClientAwareOfBot(Player player)
        {
            if (player != null)
            {
                _clientsAwareOfBot.Add(player._id);
                _awareSerial[player._id] = ++_awareSerialNext;
            }
        }

        public void ClearClientAwareOfBot(Player player)
        {
            if (player != null)
                _clientsAwareOfBot.Remove(player._id);
        }

        /// <summary>Forget every observer so the next in-range update can recreate the hull.</summary>
        public void ClearClientsAwareOfBot()
        {
            _clientsAwareOfBot.Clear();
        }

        int _hullReattachUntil;

        /// <summary>
        /// After a death graphic, clients drop the car body. For a short window, re-send
        /// <c>SC_Vehicles</c> without Leave/Enter (that prints "Player entered" and can desync).
        /// </summary>
        public void RequestHullReattach(int untilTick)
        {
            if (untilTick == 0)
                untilTick = 1;
            _hullReattachUntil = untilTick;
        }

        public bool NeedsHullReattach
        {
            get { return _hullReattachUntil != 0 && (Environment.TickCount - _hullReattachUntil) < 0; }
        }

        /// <summary>Score-chart points (kill + assist + bonus style for bots = kill points).</summary>
        public long Points => _killPoints;

        /// <summary>Experience for SkillLogic (@N). Defaults to 0 unless scripts award it.</summary>
        public int Experience => _experience;

        /// <summary>Look up a skill/attribute quantity for SkillLogic checks.</summary>
        public bool TryGetSkillQuantity(int skillId, out int quantity)
        {
            quantity = 0;
            if (_skills == null)
                return false;
            return _skills.TryGetValue(skillId, out quantity);
        }

        /// <summary>Grant or set a skill/attribute quantity used by SkillLogic.</summary>
        public void SetSkillQuantity(int skillId, int quantity)
        {
            if (_skills == null)
                _skills = new Dictionary<int, int>();
            if (quantity <= 0)
                _skills.Remove(skillId);
            else
                _skills[skillId] = quantity;
        }

        /// <summary>Record a kill for charts (optional kill-points for sorting).</summary>
        public void RecordKill(int killPoints = 0)
        {
            _kills++;
            if (killPoints > 0)
                _killPoints += killPoints;
            else
                _killPoints++;
        }

        /// <summary>Record a death for charts.</summary>
        public void RecordDeath()
        {
            _deaths++;
        }

        /// <summary>Build a PlayerStats row for SC_ScoreChart.</summary>
        public Data.PlayerStats GetChartStats()
        {
            return new Data.PlayerStats
            {
                kills = _kills,
                deaths = _deaths,
                killPoints = _killPoints,
                deathPoints = 0,
                assistPoints = 0,
                bonusPoints = 0,
                vehicleKills = 0,
                vehicleDeaths = 0,
                playSeconds = 0
            };
        }

        /// <summary>Snapshot current game into last-game and zero current counters.</summary>
        public void ClearGameStats()
        {
            _statsLastGame = GetChartStats();
            _kills = 0;
            _deaths = 0;
            _killPoints = 0;
        }

        #region EventObject
        /// <summary>
        /// The event logger, if exists, for this class
        /// </summary>
        public EventHandlers events
        {
            get;
            set;
        }

        #region ThreadedObject
        /// <summary>
        /// The event logger, if exists, for this class
        /// </summary>
        public LogClient _eventLogger
        {
            get;
            set;
        }

        /// <summary>
        /// The sync object for this class
        /// </summary>
        public object _sync
        {
            get;
            set;
        }
        #endregion

        /// <summary>
        /// Initializes events for the event object
        /// </summary>
        public void eventInit(bool bParseEvents)
        {
            EventObjects.eventInit(this, bParseEvents);
        }

        /// <summary>
        /// Triggers an event
        /// </summary>
        public void trigger(string name, params object[] args)
        {
            EventObjects.trigger(this, name, true, args);
        }

        /// <summary>
        /// Calls a singlecast event, returning a value
        /// </summary>
        public object call(string name, params object[] args)
        {
            return EventObjects.callsync(this, name, true, args);
        }

        /// <summary>
        /// Calls a singlecast event, returning a value
        /// </summary>
        public object callsync(string name, bool bSync, params object[] args)
        {
            return EventObjects.callsync(this, name, bSync, args);
        }

        /// <summary>
        /// Determines if a event type exists
        /// </summary>
        public bool exists(string name)
        {   //Does the event exist?
            HandlerList list;
            return events.TryGetValue(name, out list);
        }

        /// <summary>
        /// Flushes the handlerlist - removing all handlers
        /// </summary>
        public void flushEvents()
        {   //Kill all the handlers!
            using (DdMonitor.Lock(_sync))
                events.Clear();
        }
        #endregion

        ///////////////////////////////////////////////////
        // Member Functions
        ///////////////////////////////////////////////////
        /// <summary>
        /// Generic constructor
        /// </summary>
        public Bot(VehInfo.Car type, Arena arena)
            : base(type, arena)
        {   //Initialize the event object
            eventInit(true);

            //Populate variables
            _type = type;

            _movement = new MovementController(_type, _state, arena);
            _weapon = new WeaponController(_state, new WeaponController.WeaponSettings());
            _activeEquip = new List<ItemInfo.UtilityItem>();
            InitBotApi();

            _tickLastPoll = Environment.TickCount;
            _lastSentPosX = _state.positionX;
            _lastSentPosY = _state.positionY;
            _lastSentYaw = _state.yaw;

            _bBotVehicle = true;

            configureBot();
        }

        /// <summary>
        /// Generic constructor
        /// </summary>
        public Bot(VehInfo.Car type, Helpers.ObjectState state, Arena arena)
            : base(type, state, arena)
        {   //Initialize the event object
            eventInit(true);

            //Populate variables
            _type = type;

            _movement = new MovementController(_type, _state, arena);
            _weapon = new WeaponController(_state, new WeaponController.WeaponSettings());
            _activeEquip = new List<ItemInfo.UtilityItem>();
            InitBotApi();

            _tickLastPoll = Environment.TickCount;
            _lastSentPosX = _state.positionX;
            _lastSentPosY = _state.positionY;
            _lastSentYaw = _state.yaw;

            _bBotVehicle = true;

            configureBot();
        }



        /// <summary>
        /// Generic constructor
        /// </summary>
        public Bot(VehInfo.Car type, Helpers.ObjectState state, Arena arena, MovementController movement)
            : base(type, state, arena)
        {	//Initialize the event object
            eventInit(true);

            //Populate variables
            _type = type;

            _movement = movement;
            _weapon = new WeaponController(_state, new WeaponController.WeaponSettings());
            _activeEquip = new List<ItemInfo.UtilityItem>();
            InitBotApi();

            _tickLastPoll = Environment.TickCount;
            _lastSentPosX = _state.positionX;
            _lastSentPosY = _state.positionY;
            _lastSentYaw = _state.yaw;

            _bBotVehicle = true;

            configureBot();
        }
        /// <summary>
        /// Configures the bot based on the vehicle information (weapons + AlwaysOn utilities).
        /// </summary>
        protected virtual void configureBot()
        {
            Loadout.ConfigureFromVehicle();

            if (_type is VehInfo.Car car)
            {
                BotWeaponUtil.ResolveWeaponItems(car, out _, out ItemInfo farItem, includeFarSlot: true);
                if (farItem != null && _weaponFar == null)
                    _weaponFar = new WeaponController(_state, new WeaponController.WeaponSettings());
                BotWeaponUtil.EquipAndWire(this, _weapon, _weaponFar, includeFarWeapon: farItem != null);
            }
            else
            {
                RefreshUtilityEffects();
            }
        }

        private void InitBotApi()
        {
            Loadout = new BotLoadout(this);
            Navigation = new BotNavigator(this);

            var module = _arena?.BotActionModule;
            if (module != null)
                Actions = module.CreateRuntime(this);
            else
            {
                Actions = new InfServer.Game.Modules.BotActions.BotActionRuntime(
                    this,
                    new InfServer.Game.Modules.BotActions.BotActionRegistry(),
                    _arena != null
                        ? new InfServer.Game.Modules.BotActions.ArenaDefaultObjectives(_arena)
                        : InfServer.Game.Modules.BotActions.NullObjectives.Instance);
            }
        }

        public void RefreshUtilityEffects()
        {
            Loadout.SyncActiveEquipBroadcast();
            BotUtilityEffects.AccumulateUtilityArmor(Loadout.GetActiveUtilities(), out _utilityArmorIgnore, out _utilityArmorPercent);
            if (ExtraArmorIgnore > 0 || ExtraArmorPercent > 0)
            {   // every damage channel, no immunity (local 2026-11-14: human-class bots as tough as the pirates)
                for (int c = 0; c < _utilityArmorIgnore.Length; c++)
                {
                    _utilityArmorIgnore[c] += ExtraArmorIgnore;
                    // channels 4-5 = bypass / energy (the pirates are immune there; human bots get a big cut)
                    int pct = c >= 4 && ExtraArmorPercentBypassEnergy > 0 ? ExtraArmorPercentBypassEnergy : ExtraArmorPercent;
                    _utilityArmorPercent[c] = Math.Min(1000, _utilityArmorPercent[c] + pct);
                }
            }
            // Movement = the vehicle's own speeds plus the utility items the bot really carries - nothing else
            // (local 2026-11-15: AgilityBonusPercent added up to +35% thrust/strafe/top speed beyond the vehicle,
            // which players called out as a strafe-speed cheat; it no longer changes movement).
            _utilityMovementMods = BotUtilityEffects.ComputeMovementModifiers(Loadout.GetActiveUtilities());
            _movement.ApplyUtilityMovementModifiers(_utilityMovementMods);
        }

        int _lastFiredItemId, _tickOtherWeaponReady;
        /// <summary>(2026-12-01, owner: respect "the laws of the guns i.e time inbetween guns") the longest switch pause a bot pays.
        /// Was 350 ms (a grenade went off 0.35 s after an AR shot - "two weapons at once"); now the gun's own fireDelayOther,
        /// as for a player (the one-trigger hold, TakeTrigger, keeps bots from wasting that pause by changing their mind).</summary>
        public static int BotMaxSwitchDelayMs = 10000;

        // (2026-12-01) one trigger finger: the gun in hand, when it was taken, its first / last shot, and when the switch to it
        // may fire (the previous gun's fireDelayOther). Per-item next shot, so two controllers of one item can't both fire.
        WeaponController _heldWeapon;
        int _heldFirstShot, _heldLastShot, _heldReadyTick;
        readonly System.Collections.Generic.Dictionary<int, int> _itemNextShot = new System.Collections.Generic.Dictionary<int, int>();
        /// <summary>After a new gun's first shot the bot keeps it at least this long (no flip-flopping), unless it has to reload.</summary>
        public static int BotCommitMinMs = 1500;
        /// <summary>A gun just taken that still hasn't fired this long after it could have is given up (e.g. the target left its reach).</summary>
        public static int BotSwitchGiveUpMs = 2500;

        #region Stand-still guns + weapon energy (2026-11-17)
        int _plantItem, _plantFireFrom, _plantUntil, _nextPlant;
        static readonly Random _plantRng = new Random();

        /// <summary>
        /// May this weapon fire now? Normal guns: yes. A stand-still gun (charge-up cancelled by moving): the bot plants
        /// (frozen), waits the weapon's real charge-up, then blasts for 1.5-2.5 s; after that 1-2.5 s free to dodge, when
        /// the gun can't fire, then it plants again.
        /// </summary>
        public bool StationaryFireGate(WeaponController w, int now)
        {
            // (2026-11-18) stunned (Electro Stunner etc.): no firing until it wears off
            if (_tickAntiFire != 0 && now - _tickAntiFire < 0)
                return false;
            if (w == null || !w.RequiresStationaryFire)
                return true;
            if (_plantItem == w.ItemID && now - _plantUntil < 0)
            {   // planted: stay put; fire once charged
                freezeMovement(Math.Max(50, Math.Min(400, _plantUntil - now)));
                return now - _plantFireFrom >= 0;
            }
            if (_nextPlant != 0 && now - _nextPlant < 0)
                return false;   // dodging between bursts
            _plantItem = w.ItemID;
            _plantFireFrom = now + w.PrefireDelayMs;
            _plantUntil = _plantFireFrom + 1500 + _plantRng.Next(1000);
            _nextPlant = _plantUntil + 1000 + _plantRng.Next(1500);
            freezeMovement(400);
            return false;
        }

        public bool IsPlanted(int now) { return _plantItem != 0 && now - _plantUntil < 0; }
        public int PlantedItemId { get { return _plantItem; } }
        /// <summary>Between bursts of a stand-still gun (it can't fire it now; another gun may).</summary>
        public bool InStationaryCooldown(int now) { return _nextPlant != 0 && now - _plantUntil >= 0 && now - _nextPlant < 0; }

        public static int WeaponEnergyCost(WeaponController w)
        {
            ItemInfo it = w != null && w.ItemID != 0 ? AssetManager.Manager?.getItemByID(w.ItemID) : null;
            // item energy costs are in 1/1000 energy (Maklov plasma rifle 27000 = 27 energy) - raw, no plasma gun could ever fire
            int raw = it is ItemInfo.MultiUse mu ? mu.energyCostTerrain0 : it is ItemInfo.Projectile pj ? pj.terrain0EnergyCost : 0;
            return raw <= 0 ? 0 : (raw + 999) / 1000;
        }

        /// <summary>Player-energy bots need the weapon's energy cost (plasma guns etc.); others always may fire.</summary>
        public bool HasEnergyFor(WeaponController w)
        {
            if (!PlayerEnergy || _energy < 0) return true;
            int cost = WeaponEnergyCost(w);
            return cost <= 0 || _energy >= cost;
        }

        public void SpendEnergyFor(WeaponController w)
        {
            if (!PlayerEnergy || _energy < 0) return;
            int cost = WeaponEnergyCost(w);
            if (cost <= 0) return;
            _energy = Math.Max(0, _energy - cost);
            if (_state != null) _state.energy = (short)Math.Round(_energy);
        }
        #endregion

        #region Player-style energy (2026-11-17)
        /// <summary>
        /// (2026-11-17, owner: "same armor setups as real players ... energy drain becomes important") the bot runs a
        /// player's energy: the vehicle's EnergyMax + its items' extraCapacity, recharging at the vehicle's EnergyRate +
        /// its items' rechargeRate (the Suit SuperCharger adds, fields take away). Energy damage drains it first and the
        /// rest hurts health; at 0 every energy item (fields, cloaks - rechargeRate below 0) switches off until the bot
        /// is back to 30 %. Off unless a script turns it on.
        /// </summary>
        public bool PlayerEnergy;
        /// <summary>Recharge rate units per energy point per second (vehicle 250 = 25 energy a second).</summary>
        public static double EnergyRateDivisor = 10.0;
        double _energy = -1;
        int _tickEnergy;
        bool _energyItemsDown;
        readonly bool[] _energyItemWasOn = new bool[BotLoadout.SlotCount];

        public double Energy { get { return _energy < 0 ? 0 : _energy; } }
        /// <summary>(2026-11-18) energy now / max (1 when the bot doesn't run player energy).</summary>
        public double EnergyFraction { get { if (!PlayerEnergy || _energy < 0) return 1; int m = EnergyMaxNow(); return m <= 0 ? 1 : _energy / m; } }
        public bool EnergyItemsDown { get { return _energyItemsDown; } }

        int EnergyMaxNow()
        {
            VehInfo ev = ArmorSource ?? _type;   // (a rider / pirate uses its class's energy, like its armour)
            int m = ev != null ? Math.Max(0, ev.EnergyMax) : 0;
            if (Loadout != null)
                foreach (ItemInfo.UtilityItem u in Loadout.GetActiveUtilities())
                    m += u.extraCapacity;
            return Math.Max(0, m);
        }

        void PollEnergy(int now)
        {
            if (!PlayerEnergy || Loadout == null || _state == null)
                return;
            if (_energy < 0 || _tickEnergy == 0)
            {
                _energy = EnergyMaxNow();
                _tickEnergy = now;
                return;
            }
            double dt = (now - _tickEnergy) / 1000.0;
            if (dt < 0.1)
                return;
            _tickEnergy = now;
            if (dt > 2) dt = 2;
            VehInfo ev = ArmorSource ?? _type;
            int rate = ev != null ? Math.Max(0, ev.EnergyRate) : 0;
            foreach (ItemInfo.UtilityItem u in Loadout.GetActiveUtilities())
                rate += u.rechargeRate;
            if (_tickAntiRecharge != 0 && now - _tickAntiRecharge < 0 && rate > 0)
                rate = 0;   // (2026-11-18) an anti-recharge hit: no regen while it lasts
            int max = EnergyMaxNow();
            _energy = Math.Min(max, _energy + rate / EnergyRateDivisor * dt);
            if (_energy <= 0)
            {
                _energy = 0;
                if (!_energyItemsDown)
                    SetEnergyItems(false);
            }
            else if (_energyItemsDown && _energy >= max * 0.3)
                SetEnergyItems(true);
            _state.energy = (short)Math.Max(0, Math.Min(short.MaxValue, Math.Round(_energy)));
        }

        /// <summary>Switch the energy-using items (rechargeRate below 0) off at empty, back on once recharged.</summary>
        void SetEnergyItems(bool on)
        {
            _energyItemsDown = !on;
            for (int i = 0; i < BotLoadout.SlotCount; i++)
            {
                if (Loadout.GetSlotKind(i) != BotLoadoutSlotKind.Utility)
                    continue;
                ItemInfo.UtilityItem u = AssetManager.Manager?.getItemByID(Loadout.GetItemId(i)) as ItemInfo.UtilityItem;
                if (u == null || u.rechargeRate >= 0)
                    continue;
                if (KeepCloakOn && (u.cloakDistance > 0 || u.stealthDistance > 0))
                    continue;   // (stays on)
                if (!on)
                {
                    _energyItemWasOn[i] = Loadout.IsActive(i);
                    if (_energyItemWasOn[i]) Loadout.SetUtilityActive(i, false);
                }
                else if (_energyItemWasOn[i])
                {
                    Loadout.SetUtilityActive(i, true);
                    _energyItemWasOn[i] = false;
                }
            }
        }

        public override int FullHealth { get { return Math.Max(base.FullHealth, (int)_peakHealth); } }

        public override bool EnergyBelowFull { get { return PlayerEnergy && _energy >= 0 && _energy < EnergyMaxNow(); } }

        public override bool RestoreEnergy(int amount)
        {
            if (!PlayerEnergy || amount <= 0)
                return false;
            int max = EnergyMaxNow();
            if (_energy < 0)
                _energy = max;
            if (_energy >= max)
                return false;
            _energy = Math.Min(max, _energy + amount);
            if (_state != null)
                _state.energy = (short)Math.Max(0, Math.Round(_energy));
            return true;
        }

        protected override double OnEnergyHit(double netDamage)
        {
            if (!PlayerEnergy || netDamage <= 0)
                return base.OnEnergyHit(netDamage);
            if (_energy < 0)
                _energy = EnergyMaxNow();
            double drain = netDamage / 1000.0;
            double fromEnergy = Math.Min(_energy, drain);
            _energy -= fromEnergy;
            if (_state != null)
                _state.energy = (short)Math.Max(0, Math.Round(_energy));
            // (2026-11-17, owner: "the bots still feel a bit squishy") energy damage only drains energy (fields / cloak drop at
            // 0), like a player's - it no longer spills into health (400-1000 energy hits were killing bots through any armour)
            return 0;
        }
        #endregion

        /// <summary>
        /// One trigger finger (local 2026-11-14): the same weapon follows its own cooldown; a DIFFERENT weapon has
        /// to wait the last weapon's fireDelayOther, exactly like a player switching guns.
        /// </summary>
        public bool IsFireStunned { get { return _tickAntiFire != 0 && Environment.TickCount - _tickAntiFire < 0; } }

        public bool CanFireWeaponNow(WeaponController w)
        {
            if (w == null)
                return false;
            // (2026-11-23) stunned: no firing on ANY path (the bot-vs-bot shot path never checked the stun)
            if (IsFireStunned)
                return false;
            int now = Environment.TickCount, next;
            // (2026-12-01) the same item never fires twice inside its own shot gap, whichever controller holds it
            if (_itemNextShot.TryGetValue(w.ItemID, out next) && now - next < 0)
                return false;
            if (_lastFiredItemId == 0 || w.ItemID == _lastFiredItemId)
                return true;
            return now - _tickOtherWeaponReady >= 0;
        }

        /// <summary>
        /// (2026-12-01, owner: "they shouldnt be able to shoot an AR and grenade at same time ... ok i will shoot ar, now i want to
        /// shoot a grenade so i do, then i want to go back to AR etc. no changing mind") one gun in hand, like a player:
        ///  - the gun in hand: only its own timing;
        ///  - a different gun is taken only when the one in hand is done: it has fired and been held BotCommitMinMs, or it is
        ///    reloading, or it hasn't fired for BotSwitchGiveUpMs (taken and never fired: BotSwitchGiveUpMs after it could);
        ///  - once taken, nothing else fires until it has fired (or been given up) - the switch pause (the last gun's
        ///    fireDelayOther) is waited out on that gun, never wasted by swapping back.
        /// Every bot shot goes through here (BotCombat.TryAimAndFire). True = this gun may fire now.
        /// </summary>
        public bool TakeTrigger(WeaponController w)
        {
            if (w == null)
                return false;
            int now = Environment.TickCount;
            WeaponController held = _heldWeapon;
            if (held == null || held.ItemID == w.ItemID)
            {
                if (held == null) { _heldFirstShot = 0; _heldReadyTick = now; }
                _heldWeapon = w;
                return CanFireWeaponNow(w);
            }
            bool heldDone;
            if (_heldFirstShot == 0)
                heldDone = now - _heldReadyTick >= BotSwitchGiveUpMs;
            else
                heldDone = now - _heldFirstShot >= BotCommitMinMs
                    || (held.IsReloading && held.ReloadMsLeft > 300)
                    || now - _heldLastShot >= BotSwitchGiveUpMs;
            if (!heldDone)
                return false;
            // take the new gun: it may fire once the last gun's switch pause is over
            _heldWeapon = w;
            _heldFirstShot = 0;
            _heldReadyTick = _lastFiredItemId != 0 && _lastFiredItemId != w.ItemID && _tickOtherWeaponReady - now > 0 ? _tickOtherWeaponReady : now;
            return CanFireWeaponNow(w);
        }

        /// <summary>
        /// (2026-12-01, owner: bots use repulsor coils "natural ... if a grenade is coming towards them or a rocket or RR") a suit
        /// device used as a reflex (the repulsor field): it goes off at once - the gun in hand keeps its place - unless the bot is
        /// stunned, it already fired something this instant, or the item is inside its own shot gap. Afterwards every gun waits
        /// the item's own pause (<paramref name="pauseMs"/>, its fireDelayOther). Clients see the item used like a player's.
        /// </summary>
        /// <summary>(2026-12-07 test, *kbtest) face <paramref name="yaw"/> now (movement + pose).</summary>
        public void FaceYawNow(byte yaw)
        {
            _movement?.FaceYaw(yaw);
            if (_state != null) _state.yaw = yaw;
        }

        public bool FireReflexItem(int itemId, int pauseMs)
        {
            if (itemId <= 0 || IsFireStunned || _itemUseID != 0)
                return false;
            int now = Environment.TickCount, next;
            if (_itemNextShot.TryGetValue(itemId, out next) && now - next < 0)
                return false;
            _itemUseID = itemId;
            _lastFiredItemId = itemId;
            _tickOtherWeaponReady = now + Math.Max(0, pauseMs);
            _itemNextShot[itemId] = now + 250;
            LastShotTick = now == 0 ? 1 : now;
            return true;
        }

        /// <summary>The gun this bot has in hand (null = none yet).</summary>
        public WeaponController HeldWeapon { get { return _heldWeapon; } }
        /// <summary>The gun in hand was just taken and hasn't fired yet (the bot is waiting out the switch pause on it).</summary>
        public bool HeldWeaponPending { get { return _heldWeapon != null && _heldFirstShot == 0; } }

        public void NoteWeaponFired(WeaponController w)
        {
            if (w == null)
                return;
            int now = Environment.TickCount;
            _lastFiredItemId = w.ItemID;
            // (2026-12-01) the full switch pause (was capped at 0.35 s - "two weapons at once")
            _tickOtherWeaponReady = now + Math.Min(BotMaxSwitchDelayMs, Math.Max(0, w.FireDelayOtherMs));
            _itemNextShot[w.ItemID] = now + Math.Max(WeaponController.MinShotGapMs, w.FireDelayMs);
            if (_heldWeapon == null || _heldWeapon.ItemID != w.ItemID) { _heldWeapon = w; _heldFirstShot = 0; }
            if (_heldFirstShot == 0) _heldFirstShot = now == 0 ? 1 : now;
            _heldLastShot = now;
            LastShotTick = now == 0 ? 1 : now;
            LastFiredWeapon = w;
        }

        /// <summary>The weapon this bot fired last (keeps using it rather than paying a switch delay).</summary>
        public WeaponController LastFiredWeapon { get; private set; }

        /// <summary>Tick of this bot's last shot (0 = never) - scripts use it to spot bots doing nothing.</summary>
        public int LastShotTick { get; private set; }

        bool _killedByPlayer;
        /// <summary>(2026-11-27) the last death was a player on this bot's own team (a team kill): no helmet drop.</summary>
        public bool KilledByTeammate;
        /// <summary>Death drops (helmets) only when a player made the kill.</summary>
        public static bool DropOnlyForPlayerKills = true;

        /// <summary>Script hook: item id this bot drops on death (0 = the vehicle's own DropItemId).</summary>
        public static Func<Bot, int> DeathDropResolver;

        /// <summary>Script hook (2026-11-21): true = this death sends no killfeed line (e.g. only a bot's vehicle was lost and
        /// its rider carries on on foot). The death graphic still plays.</summary>
        public static Func<Bot, bool> SuppressKillfeed;

        int _extraArmorIgnore, _extraArmorPercent;
        /// <summary>Extra armour on every channel: damage ignored per hit (item damage units, 1000 = 1 HP).</summary>
        public int ExtraArmorIgnore
        {
            get { return _extraArmorIgnore; }
            set { _extraArmorIgnore = value; if (_movement != null && Loadout != null) RefreshUtilityEffects(); }
        }
        /// <summary>Extra armour on every channel: damage reduction in tenths of a percent (100 = 10 %).</summary>
        public int ExtraArmorPercent
        {
            get { return _extraArmorPercent; }
            set { _extraArmorPercent = value; if (_movement != null && Loadout != null) RefreshUtilityEffects(); }
        }

        int _extraArmorPercentBE;
        /// <summary>Damage reduction for bypass + energy damage (tenths of a percent; 0 = use ExtraArmorPercent).</summary>
        public int ExtraArmorPercentBypassEnergy
        {
            get { return _extraArmorPercentBE; }
            set { _extraArmorPercentBE = value; if (_movement != null && Loadout != null) RefreshUtilityEffects(); }
        }

        int _agilityBonusPercent;
        /// <summary>
        /// Kept for scripts that set it; it no longer changes movement (2026-11-15) - bots move at their vehicle's
        /// own speeds plus the utility items they carry, exactly like a player.
        /// </summary>
        public int AgilityBonusPercent
        {
            get { return _agilityBonusPercent; }
            set
            {
                if (_agilityBonusPercent == value)
                    return;
                _agilityBonusPercent = value;
                if (_movement != null && Loadout != null)
                    RefreshUtilityEffects();
            }
        }

        /// <summary>(2026-11-18) the worn-armour totals for one damage channel (for logs / checks).</summary>
        public void GetWornArmor(int channel, out int ignore, out int percent) { GetUtilityArmorForChannel(channel, out ignore, out percent); }

        protected override void GetUtilityArmorForChannel(int channel, out int ignore, out int percent)
        {
            if (channel < 0 || channel >= 6)
            {
                ignore = 0;
                percent = 0;
                return;
            }

            ignore = _utilityArmorIgnore[channel];
            percent = _utilityArmorPercent[channel];
        }

        #region Bot API

        public void HoldPosition()
        {
            // Natural idle (local 2026-11-14): a live bot never just stands there turning - it shuffles side to
            // side like a player waiting. Dead / condemned / frozen bots really stop.
            if (NaturalIdle && !IsDead && !bCondemned && MovementMode == BotMovementMode.Api
                && _movement != null && !_movement.IsMovementFrozen)
            {
                // Held still for more than 4 s: nobody just waits around - go roam to a point of interest the
                // script picks (a base, a flag, the ground between them; inside the open sectors). Local 2026-11-14.
                int now = Environment.TickCount;
                if (_holdSince == 0 || now - _lastHoldCall > 1500)
                    _holdSince = now;
                _lastHoldCall = now;
                if (IdleRoamTarget != null && now - _holdSince > 4000)
                {
                    if (_idleRoamDest == null || now - _idleRoamUntil > 0
                        || Helpers.distanceTo(_state, _idleRoamDest) < 60)
                    {
                        _idleRoamDest = null;
                        try { _idleRoamDest = IdleRoamTarget(this); } catch { }
                        _idleRoamUntil = now + 12000;
                    }
                    if (_idleRoamDest != null)
                    {
                        Helpers.ObjectState d = _idleRoamDest;
                        ApplyNavigationApproach(d, IdleRoamSteer != null ? IdleRoamSteer(this, d) : null, new BotNavigateOptions
                        {
                            RequeueMinMs = 1500,
                            PathStartIndex = 0,
                            Priority = PathPriority.Idle,
                        });
                        return;
                    }
                }
                SetDrive(0f, 0f, 0f);
                return;
            }
            _motionRequest = BotMotionRequest.HoldPosition;
        }

        int _holdSince, _lastHoldCall, _idleRoamUntil;
        Helpers.ObjectState? _idleRoamDest;

        /// <summary>Script hook: where an idle bot should roam to (null = keep the idle shuffle).</summary>
        public static Func<Bot, Helpers.ObjectState?>? IdleRoamTarget;
        /// <summary>Script hook: wall-aware steer toward a point while the path is pending.</summary>
        public static Func<Bot, Helpers.ObjectState, Func<InfantryVehicle, Vector3>?>? IdleRoamSteer;

        /// <summary>Live bots strafe instead of standing still (only weapon freezes really stop them).</summary>
        public static bool NaturalIdle = true;
        float _idleStrafeSign = 1f;
        int _idleFlipTick;
        float _idleForward;

        /// <summary>A small side-to-side shuffle with a hint of forward/back, re-rolled every 0.5-1.4 s.</summary>
        void ApplyIdleShuffle(ref float forward, ref float strafe)
        {
            int now = Environment.TickCount;
            if (_idleFlipTick == 0 || now - _idleFlipTick >= 0)
            {
                _humanRng ??= new Random(unchecked(_id * 31337 + now));
                _idleStrafeSign = -_idleStrafeSign;
                _idleForward = (float)(_humanRng.NextDouble() * 0.4 - 0.2);
                _idleFlipTick = now + 500 + _humanRng.Next(900);
            }
            strafe = 0.5f * _idleStrafeSign;
            forward = _idleForward;
        }

        public void SetSteer(Func<InfantryVehicle, Vector3> steer, bool skipBodyRotate = false)
        {
            _motionRequest = BotMotionRequest.Custom(steer, skipBodyRotate);
        }

        public void FollowNavigationPath(Func<InfantryVehicle, Vector3>? fallbackWhilePending = null)
        {
            _motionRequest = BotMotionRequest.FollowNavigation();
            if (fallbackWhilePending != null)
                _motionRequest.Steer = fallbackWhilePending;
        }

        public void Approach(Helpers.ObjectState dest, Func<InfantryVehicle, Vector3>? fallbackSteer, BotNavigateOptions? options = null)
        {
            Navigation.Approach(dest, fallbackSteer, options);
            FollowNavigationPath(fallbackSteer);
        }

        byte _lastSentSeatYaw;
        /// <summary>(2026-12-05) a seated gunner's turret elevation (pitch), sent with the seat - the client lobs a "cursor"
        /// weapon (fire angle -1000: the Rhino's mortar) by it: lower = shorter. 0 = flat (the old behaviour).</summary>
        public byte SeatPitch;
        int _tickSeatAim;
        double _seatYaw = -1, _seatAimF = -1;
        /// <summary>The turret yaw a seated gunner shows (0-239) - what its seat's updates carry.</summary>
        public byte SeatYaw { get { return _seatYaw < 0 ? _state.yaw : (byte)((int)Math.Round(_seatYaw) % 240); } }

        static double Wrap240(double a)
        {
            if (double.IsNaN(a) || double.IsInfinity(a)) return 0;
            a %= 240.0;
            return a < 0 ? a + 240.0 : a;
        }

        static double Diff240(double to, double from)
        {
            double d = Wrap240(to) - Wrap240(from);
            if (d > 120) d -= 240;
            if (d < -120) d += 240;
            return d;
        }

        /// <summary>A turret seat's yaw: 240 directions a second towards the aim (while aiming in the last 1.5 s), else the
        /// vehicle's own facing.</summary>
        void SteerSeatYaw(Helpers.ObjectState vehicle, int now, int delta)
        {
            // (2026-12-05, owner: "all the gunners move the turret SMOOTHLY and not spazzing out") the aim point is smoothed first
            // (the human-aim wobble changed it every tick and the turret chased it), then the turret turns to it at a steady
            // 180 directions a second - and settles exactly on it
            const double turnPerMs = 180.0 / 1000.0;
            int dt = Math.Max(1, Math.Min(200, delta));
            // (the last aim it was given - every SetDrive replaces the motion request and clears its aim, so the turret flipped
            // between the target and the hull's facing several times a second: the "spazzing")
            double raw = (_tickSeatAim != 0 && now - _tickSeatAim < 1500) ? _lastAimAngle : vehicle.yaw;
            if (_seatAimF < 0) _seatAimF = Wrap240(raw);
            _seatAimF = Wrap240(_seatAimF + Diff240(raw, _seatAimF) * Math.Min(1.0, dt / 120.0));
            if (_seatYaw < 0) _seatYaw = Wrap240(vehicle.yaw);
            double diff = Diff240(_seatAimF, _seatYaw);
            double step = turnPerMs * dt;
            _seatYaw = Wrap240(_seatYaw + (Math.Abs(diff) <= step ? diff : Math.Sign(diff) * step));
            _state.yaw = SeatYaw;
        }

        float _lastAimAngle;
        /// <summary>The last aim it was given (0-239) and how long ago (ms) - diagnostics.</summary>
        public float LastAimAngle { get { return _lastAimAngle; } }
        public int LastAimAgeMs { get { return _tickSeatAim == 0 ? -1 : Environment.TickCount - _tickSeatAim; } }

        public void SetAim(float angle, bool enabled = true)
        {
            if (enabled)
            {
                _tickSeatAim = Environment.TickCount;
                _lastAimAngle = angle;
            }
            // (2026-12-05, owner: "the grizzly turret is bugged and not moving properly") a driver whose gunner shoots never
            // turns to aim - it drives its own way and only the turret follows the target (a quick-turning hull like the
            // Grizzly's snapped onto every target, so its turret looked frozen on it)
            if (HoldFire && enabled)
                return;
            _motionRequest.AimEnabled = enabled;
            if (enabled)
                _motionRequest.AimAngle = angle;
        }

        /// <summary>(2026-12-05, owner: "if they dont have a strafe option they should not be strafing") its vehicle has strafe
        /// thrust (the tanks and Harriers have none).</summary>
        public bool CanStrafe
        {
            get
            {
                VehInfo.Car car = _type as VehInfo.Car;
                return car == null || car.TerrainSpeeds == null || car.TerrainSpeeds.Length == 0 || car.TerrainSpeeds[0] == null
                    || car.TerrainSpeeds[0].StrafeThrust > 0;
            }
        }

        public void SetDrive(float forward, float strafe, float rotate)
        {
            bool canStrafe = CanStrafe;
            // never "stand still and only move the mouse": an idle or aim-only drive becomes a strafe shuffle
            if (canStrafe && NaturalIdle && !IsDead && !bCondemned && Math.Abs(forward) < 0.08f && Math.Abs(strafe) < 0.08f
                && _movement != null && !_movement.IsMovementFrozen)
                ApplyIdleShuffle(ref forward, ref strafe);
            if (!canStrafe)
                strafe = 0;   // (no strafe thrust: it can't slide sideways - it turns and drives, like a player in it)
            BotWallAvoidance.AdjustDrive(this, ref forward, ref strafe, ref rotate);
            _motionRequest = BotMotionRequest.Drive(forward, strafe, rotate);
        }

        public void Strafe(float amount)
        {
            if (!CanStrafe)
                amount = 0;   // (2026-12-05: no strafe thrust, no strafing)
            _motionRequest = BotMotionRequest.Drive(_motionRequest.DriveForward, amount, _motionRequest.DriveRotate);
            if (_motionRequest.Kind != BotMotionKind.Drive)
                _motionRequest = BotMotionRequest.Drive(0f, amount, 0f);
        }

        public void Thrust(float amount)
        {
            if (_motionRequest.Kind == BotMotionKind.Drive)
                _motionRequest = BotMotionRequest.Drive(amount, _motionRequest.DriveStrafe, _motionRequest.DriveRotate);
            else
                _motionRequest = BotMotionRequest.Drive(amount, 0f, 0f);
        }

        public void Rotate(float amount)
        {
            if (_motionRequest.Kind == BotMotionKind.Drive)
                _motionRequest = BotMotionRequest.Drive(_motionRequest.DriveForward, _motionRequest.DriveStrafe, amount);
            else
                _motionRequest = BotMotionRequest.Drive(0f, 0f, amount);
        }

        /// <summary>Request a catalog action (AttackPlayer, CaptureFlag, …).</summary>
        public bool RequestAction(InfServer.Game.Modules.BotActions.BotActionId action, bool ignoreCooldown = false)
            => Actions != null && Actions.Request(action, ignoreCooldown);

        /// <summary>Tick the current action (sets Bot API motion). Call before base.poll / ApplyMotionRequest.</summary>
        public InfServer.Game.Modules.BotActions.BehaviorResult TickAction(int now = 0)
            => Actions != null
                ? Actions.Tick(now)
                : InfServer.Game.Modules.BotActions.BehaviorResult.Failed;

        /// <summary>Request + tick in one step for script action bodies.</summary>
        public InfServer.Game.Modules.BotActions.BehaviorResult RunAction(
            InfServer.Game.Modules.BotActions.BotActionId action, int now = 0, bool ignoreCooldown = true)
        {
            if (!RequestAction(action, ignoreCooldown))
                return InfServer.Game.Modules.BotActions.BehaviorResult.Failed;
            return TickAction(now);
        }

        public void FollowPath(Func<InfantryVehicle, Vector3>? fallbackWhilePending = null)
        {
            FollowNavigationPath(fallbackWhilePending);
        }

        public bool TryAimAndFire(WeaponController weapon, Helpers.ObjectState targetState, bool requireLineOfSight = true, int freezeMs = 0)
        {
            return BotCombat.TryAimAndFire(this, weapon, targetState, requireLineOfSight, freezeMs);
        }

        /// <summary>
        /// Routes steering to the Bot API in Api mode, or directly to SteeringController in Legacy mode.
        /// </summary>
        public void ApplySteer(Func<InfantryVehicle, Vector3>? steer, bool skipBodyRotate = false)
        {
            if (MovementMode == BotMovementMode.Api)
            {
                if (steer == null)
                    HoldPosition();
                else
                    SetSteer(steer, skipBodyRotate);
            }
            else if (_movement is SteeringController steering)
            {
                steering.steerDelegate = steer;
            }
        }

        /// <summary>
        /// Queues navigation and applies follow-path motion (Api) or leaves path handling to the script (Legacy).
        /// </summary>
        public void ApplyNavigationApproach(Helpers.ObjectState dest, Func<InfantryVehicle, Vector3>? fallbackSteer, BotNavigateOptions? options = null)
        {
            if (MovementMode == BotMovementMode.Api)
            {
                Approach(dest, fallbackSteer, options);
                FollowNavigationPath(fallbackSteer);
            }
        }

        #endregion

        protected void ApplyMotionRequest()
        {
            if (MovementMode != BotMovementMode.Api)
                return;

            // Keep last Drive/Follow/Custom sticky across polls. Scripts throttle action
            // bodies (~50ms); clearing to Kind.None here made every other poll
            // ClearAnalogDrive → velocity dies → client hop + no run anim.
            BotMotionApplier.Apply(this, _motionRequest);
        }

        #region State
        /// <summary>
        /// Causes the vehicle to die
        /// </summary>
        public override void kill(Player killer, int weaponID)
        {   // (2026-12-06, owner: games crashing in fights) a seated bot (a gunner in a turret) gets out of the seat on every
            // client BEFORE it dies - while still alive, so its body comes back - as a player leaves a vehicle. It used to die
            // in the seat and stay bound until the script noticed.
            try { if (_seatVehicle != null) SeatVehicle = null; } catch { }
            //Die, and then cease movement
            _state.health = 0;
            _tickDead = Environment.TickCount;
            _killedByPlayer = killer != null;
            KilledByTeammate = killer != null && killer._team == _team;   // (2026-11-27: a team kill drops nothing)

            _movement.stop();
            _movement.bEnabled = false;
            // Invalidate pending pathfinder work immediately so callbacks are ignored.
            Navigation?.Clear();
            if (_movement is SteeringController steeringKill)
                steeringKill.steerDelegate = null;

            // (2026-11-26, owner: "the game crashed on the harrier death") a bot with child vehicles (the Harrier's turret):
            // the children go FIRST, while the hull still exists - as when a vehicle is destroyed normally. The death went out
            // first and the turret was removed after it, with its parent already gone - that crashed the game clients.
            if (_childs != null && _childs.Count > 0)
            {
                foreach (Vehicle child in _childs.ToArray())
                    if (child != null && !child.bCondemned)
                    {
                        try { child.destroy(false, true); }
                        catch (Exception ex) { Log.write(TLog.Warning, "Bot {0}: child {1} teardown: {2}", _id, child._id, ex.Message); }
                    }
                _childs.Clear();
            }

            //Notify the arena
            _arena.handleBotDeath(this, killer, weaponID);
        }

        /// <summary>
        /// The vehicle is being destroyed, clean up assets
        /// </summary>
        public override void destroy(bool bRestoreBase, bool bRemove)
        {
            // (2026-12-05) a seated bot leaves its seat on every client before it goes (as a player leaves a vehicle)
            try { if (_seatVehicle != null) SeatVehicle = null; } catch { }
            // Drop path / steer before arena teardown (safe if kill() already cleared).
            try
            {
                ClearSpectators();
                Navigation?.Clear();
                Actions?.Clear();
                _motionRequest = BotMotionRequest.HoldPosition;
                if (_movement is SteeringController steeringDestroy)
                    steeringDestroy.steerDelegate = null;
            }
            catch
            {
                // Ignore teardown races.
            }

            bool alreadyCondemned = bCondemned;
            if (!alreadyCondemned)
                base.destroy(bRestoreBase, bRemove);
            else if (bRemove && _arena != null)
            {
                // Script flipped condemned without destroy — still notify clients / drop vehicle.
                try { _arena.lostVehicle(this, bRemove); }
                catch { /* teardown race */ }
            }

            // Drop from live bot tracker immediately (idempotent).
            _arena?.lostBot(this);
        }

        /// <summary>Drop any players currently spectating this bot hull.</summary>
        public void ClearSpectators()
        {
            if (_spectators == null || _spectators.Count == 0)
                return;

            foreach (Player p in _spectators.ToList())
            {
                if (p == null)
                    continue;
                if (p._spectatingBot == this)
                {
                    p._spectatingBot = null;
                    Helpers.Player_SpectateTarget(p, 0, stop: true);
                }
            }
            _spectators.Clear();
        }


        /// <summary>
        /// Looks after the bot's functionality
        /// </summary>
        public virtual bool poll()
        {   //Calculate our delta time..
            int tickCount = Environment.TickCount;
            int delta = tickCount - _tickLastPoll;

            //Don't need to update too much
            if (delta < 0)
                return false;

            _tickLastPoll = tickCount;

            // Scripts swap / create guns freely; every one picks up this bot's skill profile.
            WireWeaponOwners();
            PollEnergy(tickCount);

            //If it's a ridiculous delta, clamp rather than fully skipping the tick
            if (delta > 600)
            {
                // Log.write(TLog.Warning, "Encountered excessive bot delta of {0}", delta);
                delta = 100;
            }
            else if (delta > 100)
            {
                delta = 100;
            }

            //Are we dead?
            if (IsDead)
            {
                // Drop our items ONCE per death (local fix 2026-11-13: this ran every poll while dead, spamming item
                // spawns to every client until the corpse was removed - with many kills it flooded and DC'd players).
                // (local 2026-11-14) also for bots that will respawn - every death drops its helmet, like a
                // player; a script can pick the item (DeathDropResolver: e.g. pirate helmets per class)
                // (local 2026-11-14) only a PLAYER's kill drops the helmet - bots killing bots all day littered
                // the map with helmets nobody had earned
                if (_droppedForDeathTick != _tickDead && (_killedByPlayer || !DropOnlyForPlayerKills))
                {
                    _droppedForDeathTick = _tickDead;
                    VehInfo vehicle = _arena._server._assets.getVehicleByID(_type.Id);
                    int dropId = vehicle != null ? vehicle.DropItemId : 0;
                    int qty = vehicle != null ? vehicle.DropItemQuantity : 0;
                    if (DeathDropResolver != null)
                    {
                        try
                        {
                            int over = DeathDropResolver(this);
                            if (over != 0) { dropId = over; qty = 1; }
                        }
                        catch { }
                    }
                    ItemInfo item = dropId > 0 ? _arena._server._assets.getItemByID(dropId) : null;   // (negative = no drop: DeathDropResolver -1)
                    if (item != null)
                        _arena.itemSpawn(item, (ushort)Math.Max(1, qty), _state.positionX, _state.positionY, null);
                }

                //Should we remove ourself from the world?
                // (local 2026-11-14) at least 4.5 s on the ground so every client plays the death animation;
                // player classes have no remove timer at all (players respawn) - their bot corpses never went
                // away, so 6 s for those
                int corpseMs = _type.RemoveDeadTimer != 0 ? Math.Max(4500, _type.RemoveDeadTimer * 1000) : 6000;
                // (2026-11-17, owner: "bodies on the floor not disappearing") a script respawn revives the bot within
                // ~20 s; a corpse still "pending" after 45 s was forgotten by the script - let it go like any other
                if (bDropshipRespawnPending && _tickDead != 0 && tickCount - _tickDead > BotPendingCorpseMaxMs)
                {
                    bDropshipRespawnPending = false;
                    Log.write(TLog.Warning, "[bot] {0} ({1}) corpse pending respawn for 45 s - removed.", _id, _alias);
                }
                if (!bDropshipRespawnPending && _tickDead != 0 && tickCount - _tickDead > corpseMs)
                    destroy(true);
                else
                {   //Keep sending 'corpse' updates
                    if (tickCount - _tickLastUpdate > 1500)
                    {
                        _tickLastUpdate = tickCount;
                        return true;
                    }
                }
            }
            else
            {
                // Equip sync / utility armor refresh only on loadout change — not every poll.

                if (Actions != null && Actions.AutoTick && Actions.IsRunning)
                    Actions.Tick(tickCount);

                if (_tickWallEscapeUntil > tickCount)
                    FollowNavigationPath();

                ApplyCombatSenseOverrides(tickCount);

                ApplyMotionRequest();

                // (2026-11-17, owner: packs "can fly when necessary, i.e when running away or to jump over physics")
                // a jump is a rise-and-fall arc on Z; while high enough the bot passes over lower physics
                // (MovementController.BlockedForMe), and clients see the height in the pose
                ApplyJumpArc(tickCount);

                //Allow our controller to update our vehicle state
                byte yawBefore = _state.yaw;
                // (2026-11-18 / 2026-11-23) stunned: crawl, can't turn - applied inside the move (real speed and turn),
                // not only to the velocity sent to clients
                _movement.StunThrustUntil = _tickAntiThrust;
                _movement.StunRotateUntil = _tickAntiRotate;
                // (2026-12-07) enemy gravity shots (Graviton Gun / Pistol) flying close pull the bot towards them
                double gax, gay;
                if (_arena != null && RideOn == null && _seatVehicle == null && _arena.GravityPullOn(this, tickCount, out gax, out gay))
                {
                    _movement.DiagName = _alias + "#" + _id;
                    _movement.AddPull(gax, gay, delta);
                }
                _movement.updateState(delta);
                if (_tickAntiRotate != 0 && tickCount - _tickAntiRotate < 0)
                    _state.yaw = yawBefore;
                if (RideOn != null && !RideOn.IsDead && RideOn._state != null)
                {   // (2026-11-26) riding: exactly where the vehicle is, at its speed (clients carry it along smoothly)
                    Helpers.ObjectState rs = RideOn._state;
                    _movement.warp(new Helpers.ObjectState { positionX = rs.positionX, positionY = (short)(rs.positionY + RideOffsetY) });
                    _state.positionZ = rs.positionZ;
                    _state.velocityX = rs.velocityX;
                    _state.velocityY = rs.velocityY;
                    _state.velocityZ = rs.velocityZ;
                    // (2026-12-05, owner: "the turret gunners are spazzing out ... make sure they are smooth like the harrier
                    // gunners") a gunner in a turret seat: the turret turns at a steady rate - onto its target while it is
                    // aiming, else back to facing forward with the vehicle - never with the gunner's own walking about
                    if (SeatVehicle != null && SeatVehicle._type != null && SeatVehicle._type.Type == Assets.VehInfo.Types.Dependent)
                        SteerSeatYaw(rs, tickCount, delta);
                }

                // Keep Api navigator path index in sync with what steering actually advanced.
                if (MovementMode == BotMovementMode.Api
                    && _movement is SteeringController steerSync)
                {
                    Navigation.SyncPathTargetFromSteering(steerSync.FollowPathTarget);
                }

                TryWallEscapeRecovery(tickCount);
                StuckWatchdog(tickCount);
                WallSense(tickCount);
                RefreshHullForNearbyClients(tickCount);
                if (MovementMode == BotMovementMode.Api)
                    EvaluatePinned(tickCount);

                if (shouldBroadcastUpdate(tickCount))
                {
                    rememberBroadcastState();
                    return true;
                }
                return false;
            }

            return false;
        }

        private bool shouldBroadcastUpdate(int tickCount)
        {
            // Shots must go out immediately so clients see the fire.
            if (_itemUseID != 0)
            {
                _tickLastUpdate = tickCount;
                return true;
            }

            // Warps / large snaps — don't wait for the moving interval.
            if (hasWarpOrLargeSnap())
            {
                _tickLastUpdate = tickCount;
                return true;
            }

            int observers = countObservingPlayers(tickCount);
            bool observed = observers > 0;
            bool moving = _movement != null && (_movement.IsMoving
                || Math.Abs(_state.velocityX) > 2
                || Math.Abs(_state.velocityY) > 2);
            // (2026-12-05, owner: the Trident gunner "having troubles moving") a seated gunner whose turret is turning counts as
            // moving: a tank holding still to fight sent its gunner at the idle rate, so the turret reached clients in jerks
            if (!moving && _seatVehicle != null && SeatYaw != _lastSentSeatYaw)
                moving = true;

            int interval = observed
                ? (moving ? MovingUpdateIntervalMs : ObservedIdleUpdateIntervalMs)
                : RadarOnlyUpdateIntervalMs;
            // Only each human's nearest few bots get the full-rate stream; a crowd on screen cannot flood a client.
            if (observed && _arena != null && !_arena.IsBotFastRouted(_id, tickCount))
                interval = Math.Max(interval, BotFeatures.RouteSlowMs);

            // interval 0 = every poll while moving under observation
            if (interval > 0 && tickCount - _tickLastUpdate <= interval)
                return false;

            // Under observation while moving: always send — skip delta gate so clients
            // never miss frames between tiny steps.
            if (observed && moving)
            {
                _tickLastUpdate = tickCount;
                _lastSentSeatYaw = SeatYaw;
                return true;
            }

            if (!hasMeaningfulMoveOrTurn())
                return false;

            _tickLastUpdate = tickCount;
            return true;
        }

        /// <summary>
        /// In-game / spectating players who should get high-rate poses (route + weapon + sniper view).
        /// </summary>
        private int countObservingPlayers(int tickCount)
        {
            if (_arena == null)
                return 0;
            if (_tickNearbyPlayerSample != 0
                && tickCount - _tickNearbyPlayerSample >= 0
                && tickCount - _tickNearbyPlayerSample < NearbyPlayerSampleMs)
                return _cachedNearbyPlayerCount;

            int probe = Arena.GetBotObserverProbeRange();
            List<Player> candidates = _arena.getPlayersAndSpecInRange(
                _state.positionX, _state.positionY, probe);
            int count = 0;
            if (candidates != null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    Player p = candidates[i];
                    // Dead players still watch the screen (local fix 2026-11-13): skipping them dropped every
                    // bot to the 1.5 s radar rate while you were dead - everything jumped around.
                    if (p == null || p._state == null)
                        continue;

                    double dist = Helpers.distanceTo(_state, p._state);
                    int view = p.GetBotObservationRange();
                    if (dist <= view)
                        count++;
                }
            }

            _cachedNearbyPlayerCount = count;
            _tickNearbyPlayerSample = tickCount;
            return _cachedNearbyPlayerCount;
        }

        private bool hasWarpOrLargeSnap()
        {
            return Math.Abs(_state.positionX - _lastSentPosX) >= WarpPosDeltaForImmediateUpdate
                || Math.Abs(_state.positionY - _lastSentPosY) >= WarpPosDeltaForImmediateUpdate;
        }

        private bool hasMeaningfulMoveOrTurn()
        {
            if (Math.Abs(_state.positionX - _lastSentPosX) >= MinPosDeltaForUpdate)
                return true;
            if (Math.Abs(_state.positionY - _lastSentPosY) >= MinPosDeltaForUpdate)
                return true;

            // Keep velocity extrapolation fresh even when position rounds flat.
            if (Math.Abs(_state.velocityX) > 20 || Math.Abs(_state.velocityY) > 20)
                return true;

            int yawDelta = Math.Abs(_state.yaw - _lastSentYaw);
            if (yawDelta > 120)
                yawDelta = 240 - yawDelta;
            return yawDelta >= MinYawDeltaForUpdate;
        }

        private void TryWallEscapeRecovery(int tickCount)
        {
            if (MovementMode != BotMovementMode.Api || BigVehicle || RideOn != null || _seatVehicle != null)
                return;
            if (_movement != null && _movement.InKnockback)
                return;   // (2026-12-07) thrown by a blast - no escape re-route

            if (_tickWallEscapeUntil > tickCount)
                return;

            if (!_movement.bCollision)
                return;

            Helpers.ObjectState? escape = BotWallAvoidance.FindEscapeWaypoint(this);
            if (escape == null)
                return;

            Navigation.Clear();
            Navigation.NavigateTo(escape, new BotNavigateOptions
            {
                ForceRequeue = true,
                PathStartIndex = 0,
                RequeueMinMs = 400,
                Priority = PathPriority.Combat,
            });
            FollowNavigationPath();
            _tickWallEscapeUntil = tickCount + 700;
        }

        private void rememberBroadcastState()
        {
            _lastSentPosX = _state.positionX;
            _lastSentPosY = _state.positionY;
            _lastSentYaw = _state.yaw;
        }


        /// <summary>
        /// Handles damage from explosions triggered nearby
        /// </summary>		
        public override void applyExplosion(Player attacker, int dmgX, int dmgY, ItemInfo.Projectile wep)
        {
            // (2026-11-23) a teammate's healing round (Stim Dart, Gamma Heal rays...) heals the bot: the heal sits in the
            // round's burst item (explodeItem, or the column Assets parses as projectileRadarMode)
            if (attacker != null && wep != null && attacker._team == _team && TryHealFromRound(dmgX, dmgY, wep))
                return;
            if (attacker != null)
                NoteHurtBy(attacker);
            applyExplosionDamage(true, attacker, dmgX, dmgY, wep);

            if (IsDead || _movement == null || wep == null)
                return;
            if (BlastBlockedByWall(dmgX, dmgY))
                return;   // (2026-11-23) no knockback through a wall either
            // (2026-12-07, owner: "team mates should not be impacting by repulsor coil") the push follows the weapon's own team
            // rule, as a player's client does: damage mode 2 = enemies only (every repulsor), 3 / 4 = own team only
            if (attacker != null && attacker._team != null && !BlastTeamRuleReaches(wep.damageMode, attacker._team == _team))
                return;

            // (2026-12-07) the push follows the round's flight: shooter -> blast point (the shooter's facing at report time
            // had often turned since it fired); facing only when the blast is on top of the shooter
            byte? blastYaw = attacker?._state != null ? attacker._state.yaw : (byte?)null;
            if (attacker?._state != null)
            {
                double fx = dmgX - attacker._state.positionX, fy = dmgY - attacker._state.positionY;
                if (fx * fx + fy * fy > 16 * 16)
                {
                    double deg = Math.Atan2(fx, -fy) * 180.0 / Math.PI;
                    if (deg < 0) deg += 360.0;
                    blastYaw = (byte)((int)Math.Round(deg / 1.5) % 240);
                }
            }
            _movement.DiagName = _alias + "#" + _id;
            _movement.ApplyExplosionRecoil(dmgX, dmgY, wep, blastYaw);

            // Let knockback coast on the wire before combat drive re-commits.
            _combatDriveCommitTick = 0;
            _combatDriveCommitF = 0f;
            _combatDriveCommitS = 0f;
            _tickLastUpdate = 0;
        }

        /// <summary>(2026-12-07) Does a blast with this damage mode reach a body on the shooter's own team (or not)?</summary>
        public static bool BlastTeamRuleReaches(int damageMode, bool sameTeam)
        {
            switch (damageMode)
            {
                case 2: return !sameTeam;
                case 3:
                case 4: return sameTeam;
                default: return true;
            }
        }

        /// <summary>
        /// A friendly round whose burst item is a positive heal / recharge: heal this bot if the burst reached it.
        /// Returns true when the round was a heal round (it then does no damage to a teammate).
        /// </summary>
        bool TryHealFromRound(int dmgX, int dmgY, ItemInfo.Projectile wep)
        {
            AssetManager am = AssetManager.Manager;
            if (am == null)
                return false;
            ItemInfo.RepairItem fx = null;
            if (wep.explodeItem > 0)
                fx = am.getItemByID(wep.explodeItem) as ItemInfo.RepairItem;
            if (fx == null && wep.projectileRadarMode > 0)
                fx = am.getItemByID(wep.projectileRadarMode) as ItemInfo.RepairItem;
            if (fx == null || fx.repairType == 1 || (fx.repairAmount <= 0 && fx.repairPercentage <= 0))
                return false;
            // (2026-11-23) area heals (negative distance) reach their radius round the burst; a single heal (First Aid
            // Effect 8, StimD Effect 20) is the bot the round hit - its distance + body + the lag allowance
            int body = _type != null ? _type.TriggerRadius : 16;
            int reach = fx.repairDistance < 0 ? -fx.repairDistance + body
                : Math.Max(8, fx.repairDistance) + body + InfServer.Game.ScriptArena.HitReportLagSlackPx;
            double d = Helpers.distanceTo(dmgX, dmgY, _state.positionX, _state.positionY);
            bool healed = d <= reach && healAsPlayer(fx);
            if (InfServer.Game.ScriptArena.StunDebugLog && d <= reach + 200)
                Log.write(TLog.Normal, "[heal] round {0} (burst {1}) on bot {2}: d={3:0} reach {4} -> {5}", wep.name, fx.name, _alias, d, reach, healed ? "healed" : "not healed");
            return true;
        }

        /// <summary>
        /// Causes the zombie to cease movement for the specified period of time
        /// </summary>
        public void freezeMovement(int duration)
        {
            _movement.freezeMovement(duration);
        }

        /// <summary>
        /// Queues a path request and enables smooth corridor following when the path arrives.
        /// </summary>
        protected void QueuePath(
            short startX,
            short startY,
            short endX,
            short endY,
            Action<List<Vector3>, int> onPathReceived,
            PathPriority priority = PathPriority.Idle)
        {
            if (_arena._pathfinder == null)
            {
                onPathReceived?.Invoke(null, 0);
                return;
            }

            _arena.QueueBotPathRequest(this, startX, startY, endX, endY, (path, pathLength) =>
            {
                onPathReceived?.Invoke(path, pathLength);

                if (MovementMode == BotMovementMode.Api && path != null && pathLength > 0)
                {
                    Navigation.OnPathReceived(path, pathLength, pathLength > 1 ? 1 : 0);
                }
            }, priority);
        }

        #endregion
    }
}
