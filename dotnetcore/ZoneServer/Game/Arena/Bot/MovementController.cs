using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using InfServer.Game;
using InfServer.Protocol;

using Assets;

using Axiom.Math;

namespace InfServer.Bots
{
	// MovementController Class
	/// Maintains the bot's object state based on simple movement instructions
	///////////////////////////////////////////////////////
    public class MovementController
	{	// Member variables
		///////////////////////////////////////////////////
		protected VehInfo.Car _type;					//The type of vehicle we represent
		protected Helpers.ObjectState _state;			//Our internal object state
		protected Arena _arena;                         //The arena we're in
		public bool bEnabled;							//Are we able to accept movement commands?

		internal Arena MovementArena => _arena;
		internal Helpers.ObjectState MovementState => _state;
		internal VehInfo.Car MovementCarType => _type;
		/// <summary>(2026-11-26) a bot that swaps its body (mounts / dismounts a board) moves as the new type.</summary>
		public void SetCarType(VehInfo.Car type) { if (type != null) _type = type; }
        public bool bCollision;
        public Vector3 _lastCollision;

        /// <summary>
        /// The vehicle's terrain-speed row in use: the terrain under the bot, like the client does for a player
        /// (local 2026-11-15: it was hard-coded to 0, so bots kept full speed / low friction on slow terrain - e.g. the
        /// Eol map's terrain 9, where every infantry vehicle is ~10% slower with more friction - and out-ran players).
        /// </summary>
        private int _terrainType = 0;
        private BotUtilityMovementModifiers _movementMods;
        private int _tickTerrainCheck;
		
		//Our internal representation of position/velocity/direction
		//These are vectors using float precision
		private Vector2 _position;
		private Vector2 _velocity;
		private double _direction;
		private double _thrustDirection;

		//Our vehicle movement statistics, we use these as they may be
		//changed due to various things in the game world
		private int _rollTopSpeed;
		private int _rollThrust;
		private int _rollThrustStrafe;
		private int _rollThrustBack;
		private double _rollFriction;
		private int _rollRotate;

		//Internals which define what the bot should do each update
		private bool _isThrustingForward = false;
		private bool _isThrustingBackward = false;
		private bool _isStrafingLeft = false;
		private bool _isStrafingRight = false;
		private bool _isRotatingLeft = false;
		private bool _isRotatingRight = false;

		private int _tickMovementFrozenUntil;

		private int _tickStuckCheckStart;
		private Vector2 _stuckCheckPosition;
		private int _stuckCollisionCount;
		public bool IsStuck { get; private set; }
		private bool _isThrusting;
		private int _wallContactAxisX;
		private int _wallContactAxisY;

		protected float _analogForward;
		protected float _analogStrafe;
		protected float _analogRotate;
		protected bool _useAnalogDrive;
		/// <summary>Smoothed drive axes — survive ClearSteerInputs so Drive commits blend across polls.</summary>
		protected float _smoothForward;
		protected float _smoothStrafe;
		protected float _smoothRotate;

		private const int MaxFreezeDurationMs = 350;
		private const double AnalogDeadzone = 0.07;
		/// <summary>Blend drive inputs over several polls — high rates cause vel snap / client leaps.</summary>
		private const float AnalogBlendRate = 0.22f;

		/// <summary>Ignore further explosion recoil until this tick (weapon IgnoreTime).</summary>
		private int _tickRecoilIgnoreUntil;
		/// <summary>Sustained recoil acceleration (when WeaponDuration &gt; 0).</summary>
		private double _recoilAccelX;
		private double _recoilAccelY;
		private int _tickRecoilForceUntil;
		/// <summary>(2026-12-07 test, owner: "firing neo gl at bots ... not impacting it at all") a blast may push the bot
		/// faster than it can run: the speed cap is lifted to this (it fades with friction), and the bot's own thrust is
		/// off until <see cref="_tickKnockbackNoThrustUntil"/> so it doesn't run straight back through the shove.</summary>
		private double _knockbackSpeedCap;
		private int _tickKnockbackNoThrustUntil;
		double SpeedCap => Math.Max(_rollTopSpeed, _knockbackSpeedCap);
		/// <summary>(2026-12-07 test) KnockbackDiag: who this is in the log, and how long to log its velocity after a blast.</summary>
		public string DiagName;
		/// <summary>(2026-12-07, owner: "the bots bug out a little when they get repped ... fluid motions it should always be")
		/// while a blast is carrying the bot (its push + a moment to coast) it is not "stuck" against a wall it was thrown at:
		/// no stuck count, no wall-escape re-route - it rides the push out and carries on, as a player would.</summary>
		int _tickKnockbackUntil;
		public bool InKnockback { get { return _tickKnockbackUntil != 0 && _tickKnockbackUntil - Environment.TickCount > 0; } }
		/// <summary>(2026-12-07) a wall only bounces the bot back when it hits it hard (a blast throw); walking into it just
		/// stops (no buzzing back and forth against a wall).</summary>
		public const double BounceMinSpeed = 450;
		/// <summary>(2026-12-07, owner: "behave EXACTLY like real players mechanics") a player has keys, not a stick: each axis
		/// is full thrust or none, and diagonal keys give each axis 1/sqrt(2) (measured: a player's client sends 38/35 for
		/// forward+strafe, 55 / 50 alone). The AI's analog wish is played as key taps (sigma-delta): over time the same
		/// thrust, every tick a real key state. No blend lag - a key is down the moment it's pressed.</summary>
		public static bool PlayerKeys = true;
		float _keyForwardTarget, _keyStrafeTarget;
		double _keyForwardAcc, _keyStrafeAcc;
		const double DiagonalKeyScale = 0.70710678;
		/// <summary>(2026-12-07, measured) blast kick = recoil x 1.6 for a 10,000-weight body; coasting friction 1.25 % per 10 ms
		/// (RollFriction 35) where the old formula gave 1.09 %; thrust 0.385 per unit per 10 ms (old 0.375).</summary>
		/// <summary>(2026-12-07, measured: a kicked player hit a wall at 2,338 and came off at ~2,300) the body's BouncePercent
		/// (per mille, 900 = 90 %): the speed into a wall comes back out, as a player's does.</summary>
		double WallBounce => _type != null && _type.BouncePercent > 0 ? Math.Min(1.0, _type.BouncePercent / 1000.0) : 0.0;
		public const double MeasuredKickScale = 1.6, MeasuredFrictionScale = 1.143, MeasuredThrustScale = 1.027;
		/// <summary>One axis as a key: -1, 0 or +1 this tick (taps for a part-way wish).</summary>
		static int KeyTap(float wish, ref double acc)
		{
			double w = Math.Abs(wish);
			if (w < AnalogDeadzone) { acc = 0; return 0; }
			if (w >= 0.85) { acc = 0; return Math.Sign(wish); }
			acc += w;
			if (acc >= 1.0) { acc -= 1.0; return Math.Sign(wish); }
			return 0;
		}
		int _tickDiagUntil;

        public bool IsMoving =>
			_isThrusting || _isStrafingLeft || _isStrafingRight ||
			_velocity.LengthSquared > 4 ||
			(_useAnalogDrive && (Math.Abs(_analogForward) > AnalogDeadzone || Math.Abs(_analogStrafe) > AnalogDeadzone));

		/// <summary>Current analog axes (for aim-only rotate without wiping drive).</summary>
		public float AnalogForward => _analogForward;
		public float AnalogStrafe => _analogStrafe;
		public float AnalogRotate => _analogRotate;
		/// <summary>True while a <see cref="freezeMovement"/> hold is in effect.</summary>
		public bool IsMovementFrozen => _tickMovementFrozenUntil != 0 && _tickMovementFrozenUntil - Environment.TickCount > 0;

		/// <summary>
		/// (2026-11-23, owner: "the stunning on bots still does not impact them") stun ticks (0 = none), set by the bot
		/// before each update: until StunThrustUntil the bot crawls at <see cref="StunSpeedShare"/> of its top speed,
		/// until StunRotateUntil it can't turn. Done here, on the real velocity / direction - the old fix only cut the
		/// velocity sent to clients after the move, so the bot still moved and turned at full speed.
		/// </summary>
		public int StunThrustUntil, StunRotateUntil;
		public const double StunSpeedShare = 0.1;   // (2026-11-23: was 0.2 - "move VERY slowly")
		bool StunActive(int until) { return until != 0 && until - Environment.TickCount > 0; }
		// Member Functions
		///////////////////////////////////////////////////
		/// <summary>
		/// Generic Constructor
		/// </summary>
        public MovementController(VehInfo.Car type, Helpers.ObjectState state, Arena arena)
        {
			_type = type;
			_state = state;
            _arena = arena;
			bEnabled = true;

			_position = new Vector2(state.positionX, state.positionY);
			_velocity = new Vector2(state.velocityX, state.velocityY);
			_direction = state.yaw;

			//Copy over the relevant vehicle values
			SpeedValues t0 = type.TerrainSpeeds[0];

			_rollFriction = t0.RollFriction;
			_rollThrust = t0.RollThrust * 4800 / 128;
			_rollThrustStrafe = t0.StrafeThrust * 4800 / 128;
			_rollThrustBack = t0.BackwardThrust * 4800 / 128;
			_rollRotate = t0.RollRotate;
			_rollTopSpeed = t0.RollTopSpeed;
        }

        /// <summary>
        /// Reapplies base terrain stats plus utility item movement bonuses.
        /// </summary>
        static int Floor35(int baseValue, int value)
        {
            if (baseValue <= 0) return value;
            return Math.Max((int)Math.Ceiling(baseValue * 0.35), value);
        }

        public void ApplyUtilityMovementModifiers(BotUtilityMovementModifiers mods)
        {
            _movementMods = mods;
            SpeedValues t0 = _type.TerrainSpeeds[_terrainType];

            _rollFriction = t0.RollFriction;
            // (2026-11-17) utility thrust / rotate are on a 10x scale of the vehicle's own (Carapace -75 thrust, Infantry 55):
            // added raw they drove an armoured bot's thrust negative and it rocked in place. Scaled, and never below 35 %.
            _rollThrust = Floor35(t0.RollThrust, t0.RollThrust + (mods.ThrustBonus + mods.ForwardThrustBonus) / 10) * 4800 / 128;
            _rollThrustStrafe = Floor35(t0.StrafeThrust, t0.StrafeThrust + (mods.StrafeThrustBonus + mods.ThrustBonus) / 10) * 4800 / 128;
            _rollThrustBack = Floor35(t0.BackwardThrust, t0.BackwardThrust + (mods.ReverseThrustBonus + mods.ThrustBonus) / 10) * 4800 / 128;
            _rollRotate = Floor35(t0.RollRotate, t0.RollRotate + mods.RotateBonus / 10);
            _rollTopSpeed = Floor35(t0.RollTopSpeed, t0.RollTopSpeed + mods.TopSpeedBonus);
        }

        /// <summary>
        /// Switch to the terrain-speed row of the tile under the bot (an all-zero row = not set for that terrain: the
        /// vehicle's base row 0, as the client treats it).
        /// </summary>
        private void UpdateTerrainSpeeds()
        {
            int now = Environment.TickCount;
            if (_tickTerrainCheck != 0 && now - _tickTerrainCheck < 200)
                return;
            _tickTerrainCheck = now;
            if (_arena == null || _type == null || _type.TerrainSpeeds == null)
                return;

            int terrain = 0;
            try
            {
                int x = _state.positionX, y = _state.positionY;
                if (x >= 0 && y >= 0 && x / 16 < _arena._levelWidth && y / 16 < _arena._levelHeight)
                    terrain = _arena.getTerrainID(x, y);
            }
            catch (Exception)
            {
                terrain = 0;
            }
            if (terrain < 0 || terrain >= _type.TerrainSpeeds.Length)
                terrain = 0;
            SpeedValues row = _type.TerrainSpeeds[terrain];
            // (a row without a top speed is not set up for that terrain - e.g. alien vehicles carry only a friction
            // value there; using it would freeze the bot at speed 0)
            if (row == null || row.RollTopSpeed <= 0)
                terrain = 0;
            if (terrain == _terrainType)
                return;
            _terrainType = terrain;
            ApplyUtilityMovementModifiers(_movementMods);
        }

		/// <summary>
		/// Calculates the new angle direction based on a change
		/// </summary>
        public double calculateNewDirection(double direction, int change)
        {
            direction += change;
            direction %= 240;

            if (direction < 0)
                direction = 240 + direction;

            return direction;
        }

        /// <summary>
        /// Updates the state in accordance with movement instructions
        /// </summary>
        public virtual bool updateState(double delta)
        {   //If we're dead
            if (delta <= 0 || !bEnabled)
                return false;

            //Are we frozen?
            if (_tickMovementFrozenUntil != 0 && _tickMovementFrozenUntil > Environment.TickCount)
            {
                _isThrustingForward = false;
                _isThrustingBackward = false;
                _isStrafingLeft = false;
                _isStrafingRight = false;
                // Analog bots ignored freeze before — that let them keep accelerating
                // through "stationary fire" locks and look like hops.
                if (_useAnalogDrive)
                {
                    _analogForward = 0f;
                    _analogStrafe = 0f;
                    _smoothForward *= 0.5f;
                    _smoothStrafe *= 0.5f;
                }
            }
            else
                _tickMovementFrozenUntil = 0;

            //Speeds for the terrain we're on (checked a few times a second)
            UpdateTerrainSpeeds();

            //Apply our rotation (none while stunned)
            if (StunActive(StunRotateUntil))
            { }
            else if (_useAnalogDrive)
            {
                if (Math.Abs(_analogRotate) > AnalogDeadzone)
                {
                    double rotateScale = Math.Min(1.0, Math.Abs(_analogRotate));
                    _direction += ((_rollRotate / 10000.0d) * delta) * rotateScale * Math.Sign(_analogRotate);
                }
            }
            else if (_isRotatingLeft)
                _direction -= ((_rollRotate / 10000.0d) * delta);
            else if (_isRotatingRight)
                _direction += ((_rollRotate / 10000.0d) * delta);

            _direction %= 240;

            if (_direction < 0)
                _direction = 240 + _direction;

            //Vectorize our direction, unf.
            Vector2 directionVector = Vector2.createUnitVector(_direction);
            Vector2 accelVector = Vector2.Zero;

            //Apply our thrusting instructions
            _thrustDirection = 0;
            _isThrusting = false;

            if (_useAnalogDrive)
                applyAnalogThrust(directionVector, ref accelVector);
            else
                applyBooleanThrust(directionVector, ref accelVector);

            //Apply our acceleration (2026-11-26: not while stunned - a stunned bot can't thrust, like a stunned player)
            if (!StunActive(StunThrustUntil) && !(_tickKnockbackNoThrustUntil != 0 && _tickKnockbackNoThrustUntil - Environment.TickCount > 0))
            {
                double ts = PlayerKeys ? MeasuredThrustScale : 1.0;
                _velocity.x += accelVector.x * ts * (delta / 1000.0d);
                _velocity.y += accelVector.y * ts * (delta / 1000.0d);
            }

            // Sustained explosion recoil (WeaponDuration), if any.
            if (_tickRecoilForceUntil != 0)
            {
                if (_tickRecoilForceUntil > Environment.TickCount)
                {
                    _velocity.x += _recoilAccelX * (delta / 1000.0d);
                    _velocity.y += _recoilAccelY * (delta / 1000.0d);
                }
                else
                {
                    _tickRecoilForceUntil = 0;
                    _recoilAccelX = 0;
                    _recoilAccelY = 0;
                }
            }

            //Apply friction
            double frictionMod = 1000 - ((((((double)_rollFriction) * 800) / 256) / 10) * (delta / 10.0d)) * (PlayerKeys ? MeasuredFrictionScale : 1.0);

            _velocity.x = ((_velocity.x * frictionMod) / 1000.0d);
            _velocity.y = ((_velocity.y * frictionMod) / 1000.0d);

            //Clamp our resulting velocity (a blast's shove may go past the run speed; the extra fades with friction)
            if (_knockbackSpeedCap > 0)
                _knockbackSpeedCap = _knockbackSpeedCap * frictionMod / 1000.0d;
            if (_knockbackSpeedCap < _rollTopSpeed)
                _knockbackSpeedCap = 0;
            if (_velocity.Length >= SpeedCap)
                _velocity.Normalize(SpeedCap);
            if (_tickDiagUntil != 0 && _tickDiagUntil - Environment.TickCount > 0)
                KnockbackDiag.Write(string.Format("B {0} vel={1:0},{2:0} |v|={3:0} top={4} cap={5:0} thrustOff={6}", DiagName, _velocity.x, _velocity.y,
                    _velocity.Length, _rollTopSpeed, _knockbackSpeedCap, _tickKnockbackNoThrustUntil - Environment.TickCount > 0));
            // stunned: stands still, like a stunned player who can't thrust (2026-11-23, owner: "not making them stand
            // still"; it was a 10-20 % crawl)
            // (2026-11-26, owner: "the knock back works perfect for real players, but not on bots ... make it so it works the
            // same on the bots") a stun used to zero the bot's speed every tick - which wiped out the blast's knockback the
            // moment it was given (the CL5 / CL7 and the sonics stun AND push). Now, like a stunned player, it only loses its
            // own thrust (above): the knockback still carries it, and friction slows it to a stop.
            // (never let a bad value through: Normalize of a zero vector gives NaN)
            if (double.IsNaN(_velocity.x) || double.IsNaN(_velocity.y) || double.IsInfinity(_velocity.x) || double.IsInfinity(_velocity.y))
            {
                _velocity.x = 0;
                _velocity.y = 0;
            }

            //Calculate our new position
            double xPerTick = _velocity.x / 10000.0d;
            double yPerTick = _velocity.y / 10000.0d;

            yPerTick *= 0.70f;          //Y coordinates are bigger than x by 0.7?

            Vector2 newPosition = new Vector2(_position.x + (xPerTick * delta), _position.y + (yPerTick * delta));

            //Clamp our position
            newPosition.x = Math.Min(newPosition.x, (AssetManager.Manager.Level.Width - 1) * 16);
            newPosition.x = Math.Max(newPosition.x, 0);
            newPosition.y = Math.Min(newPosition.y, (AssetManager.Manager.Level.Height - 1) * 16);
            newPosition.y = Math.Max(newPosition.y, 0);

            //Check for collisions
            int tileX = (int)Math.Floor(_position.x / 16);
            int tileY = (int)Math.Floor(_position.y / 16);
            int newTileX = (int)Math.Floor(newPosition.x / 16);
            int newTileY = (int)Math.Floor(newPosition.y / 16);

            // Never touch physics (local rework 2026-11-13): move each axis separately and stop that axis
            // ClearanceRaw short of any tile this vehicle can't cross, so the bot slides along walls with a gap
            // instead of entering them. (The old code slowed down on contact but still moved INTO the blocked
            // tile, so bots ended up on green/yellow physics and got snapped back - the visible "jumping".)
            // (2026-11-26, owner: "it is still stuttering when it hits physics like jolting ... it should respect the physics around
            // it with the vehicle circle under. like a real harrier" / "it should be buttery smooth") a big vehicle (the Harriers)
            // moves as a circle: pushed gently out of whatever it touches, keeping only the part of its speed along the wall -
            // it glides along walls instead of stopping dead and lurching (the speed sent to clients is the speed it really has).
            if (NeverTouchPhysics && WallClearance > ClearanceRaw)
            {
                CollectNearbySolids();
                double px = newPosition.x, py = newPosition.y, accX = 0, accY = 0;
                bool touched = false;
                for (int iter = 0; iter < 6; iter++)
                {
                    double pushX, pushY;
                    if (!CirclePush(px, py, out pushX, out pushY))
                        break;
                    touched = true;
                    px += pushX; py += pushY; accX += pushX; accY += pushY;
                }
                // a smooth correction: never more than the step plus a few px in one tick (no snapping)
                double stepX = newPosition.x - _position.x, stepY = newPosition.y - _position.y;
                double maxFix = Math.Sqrt(stepX * stepX + stepY * stepY) + 4;
                double fix = Math.Sqrt(accX * accX + accY * accY);
                if (fix > maxFix && fix > 0)
                {
                    px = newPosition.x + accX / fix * maxFix;
                    py = newPosition.y + accY / fix * maxFix;
                }
                double before = Math.Sqrt(_velocity.x * _velocity.x + _velocity.y * _velocity.y);
                if (touched && fix > 0)
                {   // keep only the speed along the wall (position space: y moves at 0.7 of its speed)
                    double ux = accX / fix, uy = accY / fix;
                    double vx = _velocity.x, vy = _velocity.y * 0.70;
                    double vn = vx * ux + vy * uy;
                    if (vn < 0)
                    {
                        vx -= vn * ux; vy -= vn * uy;
                        _velocity.x = vx;
                        _velocity.y = vy / 0.70;
                    }
                }
                double after = Math.Sqrt(_velocity.x * _velocity.x + _velocity.y * _velocity.y);
                bCollision = touched && after < before * 0.25;   // (only a real stop counts as a collision - sliding isn't)
                _wallContactAxisX = bCollision ? Math.Sign(stepX) : 0;
                _wallContactAxisY = bCollision ? Math.Sign(stepY) : 0;
                if (bCollision)
                {
                    _lastCollision = new Vector3(((float)_position.x) / 100.0, ((float)_position.y) / 100.0, 0);
                    _stuckCollisionCount++;
                }
                updateStuckDetection(delta, bCollision);
                _position.x = Math.Max(0, Math.Min(px, (AssetManager.Manager.Level.Width - 1) * 16));
                _position.y = Math.Max(0, Math.Min(py, (AssetManager.Manager.Level.Height - 1) * 16));
                writeStateFromPhysics();
                return !bCollision;
            }

            if (NeverTouchPhysics)
            {
                CollectNearbySolids();
                double clr = WallClearance;   // (2026-11-26: a big vehicle keeps its own radius off the wall - the Harriers)
                bool insideNow = BlockedForMe(_position.x, _position.y);
                double nx = newPosition.x, ny = newPosition.y;
                double mx = nx - _position.x, my = ny - _position.y;
                bool hitX = false, hitY = false;
                if (!insideNow)
                {
                    if (mx != 0 && (BlockedForMe(nx + Math.Sign(mx) * ClearanceRaw, _position.y)
                                    || BlockedForMe(nx + Math.Sign(mx) * ClearanceRaw, _position.y - ClearanceRaw * 0.6)
                                    || BlockedForMe(nx + Math.Sign(mx) * ClearanceRaw, _position.y + ClearanceRaw * 0.6)
                                    || (clr > ClearanceRaw && (TallWallAt(nx + Math.Sign(mx) * clr, _position.y)
                                        || TallWallAt(nx + Math.Sign(mx) * clr, _position.y - clr * 0.6)
                                        || TallWallAt(nx + Math.Sign(mx) * clr, _position.y + clr * 0.6)))))
                    {
                        hitX = true;
                        nx = _position.x;
                        _velocity.x = PlayerKeys && Math.Abs(_velocity.x) >= BounceMinSpeed ? -_velocity.x * WallBounce : 0;   // (2026-12-07 measured: a player bounces off at BouncePercent)
                    }
                    if (my != 0 && (BlockedForMe(nx, ny + Math.Sign(my) * ClearanceRaw)
                                    || BlockedForMe(nx - ClearanceRaw * 0.6, ny + Math.Sign(my) * ClearanceRaw)
                                    || BlockedForMe(nx + ClearanceRaw * 0.6, ny + Math.Sign(my) * ClearanceRaw)
                                    || (clr > ClearanceRaw && (TallWallAt(nx, ny + Math.Sign(my) * clr)
                                        || TallWallAt(nx - clr * 0.6, ny + Math.Sign(my) * clr)
                                        || TallWallAt(nx + clr * 0.6, ny + Math.Sign(my) * clr)))))
                    {
                        hitY = true;
                        ny = _position.y;
                        _velocity.y = PlayerKeys && Math.Abs(_velocity.y) >= BounceMinSpeed ? -_velocity.y * WallBounce : 0;
                    }
                }
                // (already inside physics: move freely so it can walk straight back out)

                bCollision = hitX || hitY;
                _wallContactAxisX = hitX ? Math.Sign(mx) : 0;
                _wallContactAxisY = hitY ? Math.Sign(my) : 0;
                if (bCollision)
                {
                    _lastCollision = new Vector3(((float)_position.x) / 100.0, ((float)_position.y) / 100.0, 0);
                    _stuckCollisionCount++;
                }
                updateStuckDetection(delta, bCollision);

                _position.x = nx;
                _position.y = ny;
                writeStateFromPhysics();
                return !bCollision;
            }

            LvlInfo.Tile tile = _arena._tiles[(newTileY * _arena._levelWidth) + newTileX];
            LvlInfo level = _arena._server._assets.Level;
            //Collision detection. Will expand on this later
            if (tile.Blocked && canRollOver((int)newPosition.x, (int)newPosition.y, _type))
            {
                bCollision = true;
                _lastCollision = new Vector3(((float)_position.x) / 100.0, ((float)newPosition.y) / 100.0, 0);

                _wallContactAxisX = Math.Abs(tileX - newTileX) > 0 ? Math.Sign(newPosition.x - _position.x) : 0;
                _wallContactAxisY = Math.Abs(tileY - newTileY) > 0 ? Math.Sign(newPosition.y - _position.y) : 0;

                // Slide along the wall instead of bouncing into it.
                if (_wallContactAxisX != 0 && _wallContactAxisY == 0)
                    _velocity.x *= 0.15;
                else if (_wallContactAxisY != 0 && _wallContactAxisX == 0)
                    _velocity.y *= 0.15;
                else
                {
                    _velocity.x *= 0.35;
                    _velocity.y *= 0.35;
                }

                _stuckCollisionCount++;

                _state.yaw = (byte)_direction;
                _state.direction = getDirection();
                if (_state.direction == Helpers.ObjectState.Direction.None
                    && _velocity.LengthSquared > 4)
                {
                    _state.direction = synthesizeDirectionFromVelocity();
                    if (_state.direction == Helpers.ObjectState.Direction.None)
                        _state.direction = Helpers.ObjectState.Direction.Forward;
                }

                //Clamp our resulting velocity
                if (_velocity.Length >= SpeedCap)
                    _velocity.Normalize(SpeedCap);

                //Calculate our new position
                xPerTick = _velocity.x / 10000.0d;
                yPerTick = _velocity.y / 10000.0d;

                yPerTick *= 0.70f;          //Y coordinates are bigger than x by 0.7?

                newPosition = new Vector2(_position.x + (xPerTick * delta), _position.y + (yPerTick * delta));

                //Clamp our position
                newPosition.x = Math.Min(newPosition.x, (AssetManager.Manager.Level.Width - 1) * 16);
                newPosition.x = Math.Max(newPosition.x, 0);
                newPosition.y = Math.Min(newPosition.y, (AssetManager.Manager.Level.Height - 1) * 16);
                newPosition.y = Math.Max(newPosition.y, 0);

                _position.x = newPosition.x;
                _position.y = newPosition.y;

                writeStateFromPhysics();
                return false;
            }
            else
                bCollision = false;
            
            updateStuckDetection(delta, bCollision);

            _position.x = newPosition.x;
            _position.y = newPosition.y;

            writeStateFromPhysics();

			//TODO: Apply vector tolerance to decide whether to update
			return true;
		}

        private void writeStateFromPhysics()
        {
            _state.positionX = (short)Math.Clamp(Math.Round(_position.x), short.MinValue, short.MaxValue);
            _state.positionY = (short)Math.Clamp(Math.Round(_position.y), short.MinValue, short.MaxValue);
            _state.velocityX = (short)Math.Clamp(Math.Round(_velocity.x), short.MinValue, short.MaxValue);
            _state.velocityY = (short)Math.Clamp(Math.Round(_velocity.y), short.MinValue, short.MaxValue);
            _state.yaw = (byte)_direction;
            _state.direction = getDirection();
            // Client run anim needs direction + velocity. Never wire Direction.None
            // while still sliding (combat aim often drops analog under deadzone).
            if (_state.direction == Helpers.ObjectState.Direction.None
                && _velocity.LengthSquared > 4)
            {
                _state.direction = synthesizeDirectionFromVelocity();
                if (_state.direction == Helpers.ObjectState.Direction.None)
                    _state.direction = Helpers.ObjectState.Direction.Forward;
            }
            _state.lastUpdate = Environment.TickCount;
        }

        /// <summary>(2026-12-07) an outside pull for this tick (a gravity shot): acceleration in velocity units per second,
        /// world axes. It isn't the bot's own thrust, so the run-speed cap is lifted to what it adds (friction takes it back).</summary>
        public void AddPull(double ax, double ay, double deltaMs)
        {
            if (deltaMs <= 0 || double.IsNaN(ax) || double.IsNaN(ay))
                return;
            double dt = Math.Min(100, deltaMs) / 1000.0;
            _velocity.x += ax * dt;
            _velocity.y += ay * dt;
            _knockbackSpeedCap = Math.Max(_knockbackSpeedCap, _velocity.Length);
            int until = Environment.TickCount + 600;
            if (_tickKnockbackUntil == 0 || until - _tickKnockbackUntil > 0)
                _tickKnockbackUntil = until;
            if (KnockbackDiag.On)
                KnockbackDiag.Write(string.Format("B {0} PULL a={1:0},{2:0} vel={3:0},{4:0}", DiagName, ax, ay, _velocity.x, _velocity.y));
        }

        /// <summary>(2026-12-07 test, *kbtest) turn to this yaw at once.</summary>
        public void FaceYaw(byte yaw)
        {
            _direction = yaw;
            _state.yaw = yaw;
        }

        public void SetAnalogDrive(float forward, float strafe, float rotate)
        {
            _useAnalogDrive = true;
            float tf = BotDrive.ClampAxis(forward);
            float ts = BotDrive.ClampAxis(strafe);
            float tr = BotDrive.ClampAxis(rotate);
            _keyForwardTarget = tf;
            _keyStrafeTarget = ts;
            _smoothForward += (tf - _smoothForward) * AnalogBlendRate;
            _smoothStrafe += (ts - _smoothStrafe) * AnalogBlendRate;
            _smoothRotate += (tr - _smoothRotate) * AnalogBlendRate;
            _analogForward = BotDrive.ClampAxis(_smoothForward);
            _analogStrafe = BotDrive.ClampAxis(_smoothStrafe);
            _analogRotate = BotDrive.ClampAxis(_smoothRotate);
        }

        public void ClearAnalogDrive()
        {
            _useAnalogDrive = false;
            _analogForward = 0f;
            _analogStrafe = 0f;
            _analogRotate = 0f;
            _smoothForward = 0f;
            _smoothStrafe = 0f;
            _smoothRotate = 0f;
            stop();
        }

        /// <summary>(2026-12-07) thrust exactly as a player's keys give it: forward / back / strafe at the vehicle's thrust,
        /// each axis x 1/sqrt(2) when two keys are down.</summary>
        private void ApplyKeyThrust(Vector2 directionVector, ref Vector2 accelVector, int kf, int ks)
        {
            double diag = (kf != 0 && ks != 0) ? DiagonalKeyScale : 1.0;
            if (kf > 0)
            {
                accelVector.x += directionVector.x * _rollThrust * diag;
                accelVector.y += directionVector.y * _rollThrust * diag;
                _thrustDirection = _direction;
                _isThrusting = true;
            }
            else if (kf < 0)
            {
                accelVector.x += directionVector.x * -_rollThrustBack * diag;
                accelVector.y += directionVector.y * -_rollThrustBack * diag;
                _thrustDirection = calculateNewDirection(_direction, 120);
                _isThrusting = true;
            }
            if (ks > 0)
            {   // right
                accelVector.x += -directionVector.y * _rollThrustStrafe * diag;
                accelVector.y += directionVector.x * _rollThrustStrafe * diag;
                _isThrusting = true;
            }
            else if (ks < 0)
            {   // left
                accelVector.x += directionVector.y * _rollThrustStrafe * diag;
                accelVector.y += -directionVector.x * _rollThrustStrafe * diag;
                _isThrusting = true;
            }
        }

        private void applyBooleanThrust(Vector2 directionVector, ref Vector2 accelVector)
        {
            if (PlayerKeys)
            {
                ApplyKeyThrust(directionVector, ref accelVector,
                    _isThrustingForward ? 1 : _isThrustingBackward ? -1 : 0,
                    _isStrafingRight ? 1 : _isStrafingLeft ? -1 : 0);
                return;
            }
            if (_isThrustingForward)
            {
                accelVector.x += directionVector.x * _rollThrust;
                accelVector.y += directionVector.y * _rollThrust;
                _thrustDirection = _direction;
                _isThrusting = true;
            }
            else if (_isThrustingBackward)
            {
                accelVector.x += directionVector.x * -_rollThrustBack;
                accelVector.y += directionVector.y * -_rollThrustBack;
                _thrustDirection = calculateNewDirection(_direction, 120);
                _isThrusting = true;
            }

            if (_isStrafingLeft)
            {
                double tmpX = directionVector.x;
                accelVector.x += directionVector.y * _rollThrustStrafe;
                accelVector.y += -tmpX * _rollThrustStrafe;
            }
            else if (_isStrafingRight)
            {
                double tmpX = directionVector.x;
                accelVector.x += -directionVector.y * _rollThrustStrafe;
                accelVector.y += tmpX * _rollThrustStrafe;
            }
        }

        private void applyAnalogThrust(Vector2 directionVector, ref Vector2 accelVector)
        {
            if (PlayerKeys)
            {
                int kf = KeyTap(_keyForwardTarget, ref _keyForwardAcc);
                int ks = KeyTap(_keyStrafeTarget, ref _keyStrafeAcc);
                ApplyKeyThrust(directionVector, ref accelVector, kf, ks);
                return;
            }
            if (_analogForward > AnalogDeadzone)
            {
                accelVector.x += directionVector.x * (_rollThrust * _analogForward);
                accelVector.y += directionVector.y * (_rollThrust * _analogForward);
                _thrustDirection = _direction;
                _isThrusting = true;
            }
            else if (_analogForward < -AnalogDeadzone)
            {
                double backScale = -_analogForward;
                accelVector.x += directionVector.x * (-_rollThrustBack * backScale);
                accelVector.y += directionVector.y * (-_rollThrustBack * backScale);
                _thrustDirection = calculateNewDirection(_direction, 120);
                _isThrusting = true;
            }

            if (_analogStrafe > AnalogDeadzone)
            {
                double tmpX = directionVector.x;
                double scale = _analogStrafe;
                accelVector.x += -directionVector.y * (_rollThrustStrafe * scale);
                accelVector.y += tmpX * (_rollThrustStrafe * scale);
                _isThrusting = true;
            }
            else if (_analogStrafe < -AnalogDeadzone)
            {
                double tmpX = directionVector.x;
                double scale = -_analogStrafe;
                accelVector.x += directionVector.y * (_rollThrustStrafe * scale);
                accelVector.y += -tmpX * (_rollThrustStrafe * scale);
                _isThrusting = true;
            }
        }

		#region Movement Controls
		/// <summary>
		/// Apply explosion knockback from a projectile blast (server-side stand-in for
		/// client explosionRecoil* physics). Uses radial falloff inside RecoilRadius.
		/// </summary>
		public void ApplyExplosionRecoil(
			int blastX,
			int blastY,
			ItemInfo.Projectile wep,
			byte? blastDirectionYaw = null)
		{
			if (!bEnabled || wep == null)
				return;
			if (wep.explosionRecoilRadius <= 0)
				return;

			// Bots are vehicles: many weapons (GLs) put knockback in Vehicle with Weapon=0.
			// Repulsors put the big shove in Weapon. Use the stronger of the two.
			int weaponRecoil = wep.explosionRecoilWeapon;
			int vehicleRecoil = wep.explosionRecoilVehicle;
			int strengthBase = Math.Abs(weaponRecoil) >= Math.Abs(vehicleRecoil)
				? weaponRecoil
				: vehicleRecoil;
			if (strengthBase == 0)
				return;

			int now = Environment.TickCount;
			if (_tickRecoilIgnoreUntil != 0 && now < _tickRecoilIgnoreUntil)
				return;

			double dist = Helpers.distanceTo(blastX, blastY, (int)Math.Round(_position.x), (int)Math.Round(_position.y));
			dist -= _type.TriggerRadius;
			if (dist < 0)
				dist = 0;
			if (dist > wep.explosionRecoilRadius)
				return;

			double falloff = 1.0 - (dist / wep.explosionRecoilRadius);
			if (falloff <= 0)
				return;

			// Radial: away from blast centre.
			double dx = _position.x - blastX;
			double dy = _position.y - blastY;
			double len = Math.Sqrt(dx * dx + dy * dy);
			if (len < 1.0)
			{
				// Standing on the blast — push along facing (or blast yaw).
				byte yaw = blastDirectionYaw ?? (byte)_direction;
				double yawRad = yaw * (Math.PI / 120.0);
				dx = Math.Sin(yawRad);
				dy = -Math.Cos(yawRad);   // (2026-12-07) the game's convention (Vector2.createUnitVector): yaw 0 = up = -y
				len = 1.0;
			}
			dx /= len;
			dy /= len;

			// Blend radial with weapon/attacker facing when DirectionPercent is set.
			int dirPct = wep.explosionRecoilDirectionPercent;
			if (dirPct < 0) dirPct = 0;
			if (dirPct > 100) dirPct = 100;
			if (dirPct > 0 && blastDirectionYaw.HasValue)
			{
				double yawRad = blastDirectionYaw.Value * (Math.PI / 120.0);
				double wx = Math.Sin(yawRad);
				double wy = -Math.Cos(yawRad);   // (2026-12-07, owner: "knocked around in the wrong direction") was +cos: north/south flipped
				double t = PlayerKeys ? Math.Min(1.0, wep.explosionRecoilDirectionPercent / 1000.0) : dirPct / 100.0;   // (2026-12-07: per mille - 500 = half shot line, half away from the blast)
				dx = dx * (1.0 - t) + wx * t;
				dy = dy * (1.0 - t) + wy * t;
				len = Math.Sqrt(dx * dx + dy * dy);
				if (len > 0.0001)
				{
					dx /= len;
					dy /= len;
				}
			}

			if (PlayerKeys)
			{
				ApplyPlayerRecoil(wep, dx, dy, falloff, now);
				return;
			}
			double strength = strengthBase * falloff;
			if (PlayerKeys)
			{   // (2026-12-07, measured on a real player's client with *kbtest: a Neo GL grenade, recoil Vehicle 2000, kicked a
				// standing 10,000-weight player to ~3,200 at once - 1.6 x - and the kicks stack; heavier bodies move less)
				double weight = _type != null && _type.Weight > 0 ? _type.Weight : 10000;
				strength *= MeasuredKickScale * 10000.0 / weight;
			}
			if (KnockbackDiag.On)
			{
				_tickDiagUntil = now + 1500;
				KnockbackDiag.Write(string.Format("B {0} BLAST {1} (#{2}) dist={3:0} falloff={4:0.00} strength={5:0} veh={6} wpn={7} dur={8}cs ignore={9}cs dirPct={10} vel before={11:0},{12:0} top={13}",
					DiagName, wep.name, wep.id, dist, falloff, strength, wep.explosionRecoilVehicle, wep.explosionRecoilWeapon, wep.explosionRecoilWeaponDuration,
					wep.explosionRecoilIgnoreTime, wep.explosionRecoilDirectionPercent, _velocity.x, _velocity.y, _rollTopSpeed));
			}
			// (2026-12-07 test) the shove may beat the run speed, and the bot stops running for the push (+150 ms)
			_knockbackSpeedCap = Math.Max(_knockbackSpeedCap, _velocity.Length + Math.Abs(strength));
			// (a real player keeps holding his keys while shoved - so does the bot: no thrust pause in PlayerKeys mode)
			if (!PlayerKeys)
				_tickKnockbackNoThrustUntil = now + Math.Max(250, (wep.explosionRecoilWeaponDuration > 0 ? wep.explosionRecoilWeaponDuration * 10 : 0) + 150);
			bool absolute = wep.explosionRecoilWeaponAbsolute || wep.explosionRecoilVehicleAbsolute;
			int durationMs = wep.explosionRecoilWeaponDuration > 0
				? wep.explosionRecoilWeaponDuration * 10
				: 0;

			if (PlayerKeys)
				durationMs = 0;   // (2026-12-07 measured: the client gives the whole kick at once)
			// Soften AI drive so thrust doesn't instantly cancel the shove.
			if (!PlayerKeys)
			_smoothForward *= 0.25f;
			_smoothStrafe *= 0.25f;
			_analogForward *= 0.25f;
			_analogStrafe *= 0.25f;

			if (durationMs >= 40 && !absolute)
			{
				// Spread impulse over WeaponDuration (centiseconds → ms).
				_recoilAccelX = dx * strength * (1000.0 / durationMs);
				_recoilAccelY = dy * strength * (1000.0 / durationMs);
				_tickRecoilForceUntil = now + durationMs;
			}
			else if (absolute)
			{
				_velocity.x = dx * strength;
				_velocity.y = dy * strength;
				_tickRecoilForceUntil = 0;
				_recoilAccelX = 0;
				_recoilAccelY = 0;
			}
			else
			{
				_velocity.x += dx * strength;
				_velocity.y += dy * strength;
				_tickRecoilForceUntil = 0;
				_recoilAccelX = 0;
				_recoilAccelY = 0;
			}

			if (_velocity.Length >= SpeedCap)
				_velocity.Normalize(SpeedCap);
			if (double.IsNaN(_velocity.x) || double.IsNaN(_velocity.y))
			{
				_velocity.x = 0;
				_velocity.y = 0;
			}

			writeStateFromPhysics();

			int ignoreCs = wep.explosionRecoilIgnoreTime;
			if (ignoreCs > 0)
				_tickRecoilIgnoreUntil = now + Math.Max(40, ignoreCs * 10);
			else
				_tickRecoilIgnoreUntil = now + 40;
		}

		/// <summary>(2026-12-07) Tunable per kind, from measurements on a real player's client (*kbtest): the instant
		/// Vehicle kick (measured 1.6 with the Neo GL), the Vehicle kick when Absolute (sets the speed), and the Weapon push
		/// that runs over WeaponDuration (repulsors, vector bubbles).</summary>
		public static double KickScaleVehicle = MeasuredKickScale, KickScaleVehicleAbsolute = MeasuredKickScale, KickScaleWeapon = 1.0;

		/// <summary>(2026-12-07) a blast's push exactly as a player's client gives it: the Vehicle value is one instant kick
		/// (added, or the new speed when Absolute), the Weapon value a steady push spread over WeaponDuration; both scale
		/// with distance (falloff) and the body's weight (players weigh 10,000); no speed cap - friction brings it down.</summary>
		void ApplyPlayerRecoil(ItemInfo.Projectile wep, double dx, double dy, double falloff, int now)
		{
			double weight = _type != null && _type.Weight > 0 ? _type.Weight : 10000;
			// (2026-12-07, owner: "the repulsor coil didnt work on bots that are in flightpack") weight does NOT scale the push
			// (the 1/weight guess made a 95,000 Flight Pack feel a tenth of it); the item's trigger weight decides who it
			// reaches: positive = only bodies at least that heavy, negative = only bodies up to that weight (repulsors -146,000:
			// soldiers, packs and boards - not tanks)
			int tw = wep.triggerWeight;
			if ((tw > 0 && weight < tw) || (tw < 0 && weight > -tw))
				return;
			double wscale = 1.0;
			double before = _velocity.Length;
			double kick = 0;
			if (wep.explosionRecoilVehicle != 0)
			{
				kick = wep.explosionRecoilVehicle * falloff * wscale
					* (wep.explosionRecoilVehicleAbsolute ? KickScaleVehicleAbsolute : KickScaleVehicle);
				if (wep.explosionRecoilVehicleAbsolute)
				{
					_velocity.x = dx * kick;
					_velocity.y = dy * kick;
				}
				else
				{
					_velocity.x += dx * kick;
					_velocity.y += dy * kick;
				}
			}
			double push = 0;
			int durationMs = Math.Max(10, wep.explosionRecoilWeaponDuration * 10);
			if (wep.explosionRecoilWeapon != 0)
			{
				push = wep.explosionRecoilWeapon * falloff * wscale * KickScaleWeapon;
				if (wep.explosionRecoilWeaponAbsolute)
				{   // the push replaces the speed: start from rest along the line
					_velocity.x = 0;
					_velocity.y = 0;
				}
				_recoilAccelX = dx * push * (1000.0 / durationMs);
				_recoilAccelY = dy * push * (1000.0 / durationMs);
				_tickRecoilForceUntil = now + durationMs;
			}
			_knockbackSpeedCap = Math.Max(_knockbackSpeedCap, Math.Max(before, _velocity.Length) + Math.Abs(push));
			_tickKnockbackUntil = now + Math.Max(900, (wep.explosionRecoilWeapon != 0 ? durationMs : 0) + 700);
			if (double.IsNaN(_velocity.x) || double.IsNaN(_velocity.y))
			{
				_velocity.x = 0;
				_velocity.y = 0;
			}
			if (KnockbackDiag.On)
			{
				_tickDiagUntil = now + 1500;
				KnockbackDiag.Write(string.Format("B {0} BLAST {1} (#{2}) falloff={3:0.00} kick={4:0}{5} push={6:0}/{7}ms{8} dir={9:0.00},{10:0.00} weight={11} vel before={12:0} after={13:0}",
					DiagName, wep.name, wep.id, falloff, kick, wep.explosionRecoilVehicleAbsolute ? "(abs)" : "", push, durationMs,
					wep.explosionRecoilWeaponAbsolute ? "(abs)" : "", dx, dy, weight, before, _velocity.Length));
			}
			writeStateFromPhysics();
			int ignoreCs = wep.explosionRecoilIgnoreTime;
			_tickRecoilIgnoreUntil = now + (ignoreCs > 0 ? Math.Max(40, ignoreCs * 10) : 40);
		}

		/// <summary>
		/// Causes the zombie to cease movement for the specified period of time
		/// </summary>		
		public void freezeMovement(int duration)
		{
            if (duration > MaxFreezeDurationMs)
                duration = MaxFreezeDurationMs;

			_tickMovementFrozenUntil = Environment.TickCount + duration;
		}

		/// <summary>
		/// Causes the bot to thrust forward
		/// </summary>
		public void thrustForward()
        {
            _isThrustingForward = true;
			_isThrustingBackward = false;
        }

		/// <summary>
		/// Causes the bot to thrust backwards
		/// </summary>
        public void thrustBackward()
        {
			_isThrustingForward = false;
            _isThrustingBackward = true;
        }

		/// <summary>
		/// Causes the bot to strafe left
		/// </summary>
        public void strafeLeft()
        {
            _isStrafingLeft = true;
			_isStrafingRight = false;
        }

		/// <summary>
		/// Causes the bot to strafe right
		/// </summary>
        public void strafeRight()
        {
			_isStrafingLeft = false;
            _isStrafingRight = true;
        }

		/// <summary>
		/// Stops all thrust movement
		/// </summary>
        public void stopThrusting()
        {
            _isThrustingForward = false;
            _isThrustingBackward = false;
        }

		/// <summary>
		/// Stops all strafe movement
		/// </summary>
        public void stopStrafing()
        {
            _isStrafingLeft = false;
            _isStrafingRight = false;
        }

		/// <summary>
		/// Causes the bot to rotate left
		/// </summary>
        public void rotateLeft()
        {
            _isRotatingLeft = true;
			_isRotatingRight = false;
        }

		/// <summary>
		/// Causes the bot to rotate right
		/// </summary>
        public void rotateRight()
        {
			_isRotatingLeft = false;
            _isRotatingRight = true;
        }

		/// <summary>
		/// Stops all rotational movement
		/// </summary>
        public void stopRotating()
        {
            _isRotatingLeft = false;
            _isRotatingRight = false;
        }

		/// <summary>
		/// Stops all movement completely
		/// </summary>
		/// <remarks>May take a while for the bot to come to a stop.</remarks>
        public void stop()
        {
            stopThrusting();
            stopStrafing();
            stopRotating();
		}
        #endregion

        #region Utility functions


        /// <summary>Bots keep this gap (raw px) from any physics they can't cross, and never enter it.</summary>
        public static bool NeverTouchPhysics = true;
        public const double ClearanceRaw = 10;
        /// <summary>(2026-11-26, owner: "the vehicle circle under them should be the same as the harrier, so they dont jump around in
        /// physics") a big vehicle (radius 24 px and up - the Harriers, 50) stops its own radius short of a tall wall, like the client
        /// does for a player driving one; people, bugs and boards keep the 10 px gap.</summary>
        // (2026-12-05, owner: "respects their vehicle collision circle") the vehicle's own radius - the tanks' routes keep to
        // ground with room for it (Script_Eol.TankCrews.cs), so they don't get squeezed between walls and judder
        double WallClearance { get { return _type != null && _type.PhysicalRadius >= 24 ? _type.PhysicalRadius : ClearanceRaw; } }

        /// <summary>
        /// True when this vehicle can't occupy the point: ANY physics tile, off-map, or inside a built object.
        /// Local fix 2026-11-14: bots never cross physics of any colour, whatever they ride - hover boards and
        /// packs sit above the ground, and the old "Z above the tile's low physics = passable" rule let them
        /// glide straight through red walls. Built walls (Tier 1-5, bot base walls), turrets and the HQ are
        /// computer vehicles, not tiles, so they are checked separately - bots can't smash or slip through them.
        /// </summary>
        bool BlockedForMe(double x, double y)
        {
            int tx = (int)Math.Floor(x / 16), ty = (int)Math.Floor(y / 16);
            if (tx < 0 || ty < 0 || tx >= _arena._levelWidth || ty >= _arena._server._assets.Level.Height)
                return true;
            LvlInfo.Tile t = _arena._tiles[ty * _arena._levelWidth + tx];
            // (overhead / light-blue physics: walk under it; boards and packs fly over low green - BotCombat.IsWallFor)
            if (BotCombat.IsWallFor(_arena._server._assets.Level, t, _type))
            {
                // (2026-11-17) in the air (a pack's jump): over any physics lower than the bot is right now
                short[] high = _arena._server._assets.Level.PhysicsHigh;
                bool over = _state != null && _state.positionZ > 0 && high != null && t.Physics < high.Length
                    && high[t.Physics] < _state.positionZ;
                if (!over)
                    return true;
            }
            return IsSolidObjectAt(x, y);
        }

        /// <summary>(2026-11-26, owner: "it should not get stuck in these trees") a big vehicle keeps its radius off real walls
        /// only - a block of tall physics (200 high and up) of BigWallMinTiles tiles or more, and built objects. Tree trunks,
        /// posts and other small or low physics keep the normal 10 px gap, so it fits between them like a player's Harrier.</summary>
        public const int TallWallMinHeight = 17, BigWallMinTiles = 16;   // (2026-11-26: any wall taller than green - the orange / purple building walls too, not only red)
        static bool[] _bigWall;
        static LvlInfo _bigWallLevel;
        static readonly object _bigWallLock = new object();

        static bool[] BigWallMap(LvlInfo level)
        {
            lock (_bigWallLock)
            {
                if (_bigWall != null && ReferenceEquals(_bigWallLevel, level))
                    return _bigWall;
                int w = level.Width, h = level.Height, n = w * h;
                bool[] tall = new bool[n], big = new bool[n], seen = new bool[n];
                for (int i = 0; i < n; i++)
                {
                    LvlInfo.Tile t = level.Tiles[i];
                    int ph = t.Physics;
                    tall[i] = t.Blocked && ph < level.PhysicsHigh.Length && ph < level.PhysicsLow.Length
                        && level.PhysicsLow[ph] == 0 && level.PhysicsHigh[ph] >= TallWallMinHeight;
                }
                List<int> comp = new List<int>();
                Stack<int> st = new Stack<int>();
                for (int i = 0; i < n; i++)
                {
                    if (!tall[i] || seen[i])
                        continue;
                    comp.Clear();
                    seen[i] = true;
                    st.Push(i);
                    while (st.Count > 0)
                    {
                        int c = st.Pop();
                        comp.Add(c);
                        int cx = c % w, cy = c / w;
                        if (cx > 0 && tall[c - 1] && !seen[c - 1]) { seen[c - 1] = true; st.Push(c - 1); }
                        if (cx < w - 1 && tall[c + 1] && !seen[c + 1]) { seen[c + 1] = true; st.Push(c + 1); }
                        if (cy > 0 && tall[c - w] && !seen[c - w]) { seen[c - w] = true; st.Push(c - w); }
                        if (cy < h - 1 && tall[c + w] && !seen[c + w]) { seen[c + w] = true; st.Push(c + w); }
                    }
                    if (comp.Count >= BigWallMinTiles)
                        foreach (int c in comp) big[c] = true;
                }
                _bigWall = big;
                _bigWallLevel = level;
                return big;
            }
        }

        /// <summary>
        /// (2026-11-26) how far to push this vehicle's circle at (x, y) out of what it touches: physics it can't fly over (a
        /// real wall: the full radius; a tree trunk / post / other small cluster: SmallObstacleRadius, so it fits between trees)
        /// and built objects. False = touching nothing.
        /// </summary>
        bool CirclePush(double x, double y, out double pushX, out double pushY)
        {
            pushX = 0; pushY = 0;
            LvlInfo level = _arena._server._assets.Level;
            bool[] big = BigWallMap(level);
            double r = WallClearance, rSmall = Math.Min(r, SmallObstacleRadius);
            int tx0 = (int)Math.Floor((x - r) / 16), tx1 = (int)Math.Floor((x + r) / 16);
            int ty0 = (int)Math.Floor((y - r) / 16), ty1 = (int)Math.Floor((y + r) / 16);
            double sumX = 0, sumY = 0, deepest = 0;
            int n = 0;
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    bool wall, isBig;
                    if (tx < 0 || ty < 0 || tx >= level.Width || ty >= level.Height) { wall = true; isBig = true; }
                    else
                    {
                        LvlInfo.Tile t = _arena._tiles[ty * _arena._levelWidth + tx];
                        wall = BotCombat.IsWallFor(level, t, _type);
                        isBig = wall && big[ty * level.Width + tx];
                    }
                    if (!wall)
                        continue;
                    double rr = isBig ? r : rSmall;
                    double cx = Math.Max(tx * 16, Math.Min(x, tx * 16 + 16)), cy = Math.Max(ty * 16, Math.Min(y, ty * 16 + 16));
                    double dx = x - cx, dy = y - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d >= rr)
                        continue;
                    if (d < 0.001)
                    {   // centre inside the tile: straight back out the way it came
                        dx = _position.x - x; dy = _position.y - y; d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < 0.001) { dx = 0; dy = -1; d = 1; }
                    }
                    double pen = rr - d;
                    sumX += dx / d * pen; sumY += dy / d * pen; n++;
                    if (pen > deepest) deepest = pen;
                }
            // built objects (walls, turrets, HQs) as circles
            for (int i = 0; i < _solidCount; i++)
            {
                Vehicle v = _solids[i];
                if (v == null || v.IsDead || v._state == null || v._type == null)
                    continue;
                double dx = x - v._state.positionX, dy = y - v._state.positionY, d = Math.Sqrt(dx * dx + dy * dy);
                double rr = r + v._type.PhysicalRadius;
                if (d >= rr)
                    continue;
                if (d < 0.001) { dx = 0; dy = -1; d = 1; }
                double pen = rr - d;
                sumX += dx / d * pen; sumY += dy / d * pen; n++;
                if (pen > deepest) deepest = pen;
            }
            if (n == 0)
                return false;
            // (2026-11-26, owner: "if a harrier goes indoors, it starts to stutter") the average of the overlaps: walls on both
            // sides (a corridor, a doorway) balance out and it glides down the middle; the deepest one at full strength overshot
            // to the other wall and bounced back every tick. (The few iterations per tick still clear a single wall fully.)
            pushX = sumX / n;
            pushY = sumY / n;
            return Math.Sqrt(pushX * pushX + pushY * pushY) > 0.05;
        }

        /// <summary>The circle a big vehicle keeps round small obstacles (tree trunks, posts).</summary>
        public const double SmallObstacleRadius = 12;   // (2026-11-26: 22 -> 12, it drives between the trees)

        bool TallWallAt(double x, double y)
        {
            LvlInfo level = _arena._server._assets.Level;
            int tx = (int)Math.Floor(x / 16), ty = (int)Math.Floor(y / 16);
            if (tx < 0 || ty < 0 || tx >= level.Width || ty >= level.Height)
                return true;
            if (BigWallMap(level)[ty * level.Width + tx])
                return true;
            return IsSolidObjectAt(x, y);
        }

        /// <summary>Inside a built object (wall / turret / HQ) near this bot? Uses the cached nearby list.</summary>
        public bool IsSolidObjectAt(double x, double y)
        {
            for (int i = 0; i < _solidCount; i++)
            {
                Vehicle v = _solids[i];
                if (v == null || v.IsDead || v._state == null || v._type == null)
                    continue;
                int r = v._type.PhysicalRadius;
                if (Math.Abs(x - v._state.positionX) <= r && Math.Abs(y - v._state.positionY) <= r)
                    return true;
            }
            return false;
        }

        readonly Vehicle[] _solids = new Vehicle[24];
        int _solidCount;
        int _tickSolidsScan;

        /// <summary>Built objects (computer vehicles with a body) near the bot - refreshed every 250 ms.</summary>
        void CollectNearbySolids()
        {
            int now = Environment.TickCount;
            if (_tickSolidsScan != 0 && now - _tickSolidsScan < 250)
                return;
            _tickSolidsScan = now;
            _solidCount = 0;
            if (_arena == null)
                return;
            List<Vehicle> near;
            try { near = _arena.getVehiclesInRange((int)_position.x, (int)_position.y, 160); }
            catch { return; }
            if (near == null)
                return;
            foreach (Vehicle v in near)
            {
                if (_solidCount >= _solids.Length)
                    break;
                if (!(v is Computer) || v.IsDead || v._type == null || v._type.PhysicalRadius < 4)
                    continue;
                _solids[_solidCount++] = v;
            }
        }

        public bool canRollOver(int x, int y, VehInfo type)
        {
            LvlInfo level = _arena._server._assets.Level;

            bool blocked = level.isTileBlocked(x, y, type);
            if (blocked)
            {
                x /= 16;
                y /= 16;
                int phy = level.Tiles[y * level.Width + x].Physics;
                short low = level.PhysicsLow[phy];
                short high = level.PhysicsHigh[phy];

                //Typical man vehicle: LowZ = 0 HighZ = 55
                //Physic (Green): LowZ = 0 HighZ = 16

                //Can we pass under or over?
                if (_state.positionZ > low)
                    blocked = false;   //Not blocked
            }
            return blocked;
        }
        /// <summary>
        /// Determines the hardcoded direction value from our movement instructions
        /// </summary>
        public Helpers.ObjectState.Direction getDirection()
		{
            if (_useAnalogDrive)
                return getDirectionFromAnalog();

			if (_isThrustingForward)
			{
				if (_isStrafingLeft)
					return Helpers.ObjectState.Direction.NorthWest;
				else if (_isStrafingRight)
					return Helpers.ObjectState.Direction.NorthEast;
				else
					return Helpers.ObjectState.Direction.Forward;
			}
			else if (_isThrustingBackward)
			{
				if (_isStrafingLeft)
					return Helpers.ObjectState.Direction.SouthWest;
				else if (_isStrafingRight)
					return Helpers.ObjectState.Direction.SouthEast;
				else
					return Helpers.ObjectState.Direction.Backward;
			}
			else if (_isStrafingLeft)
				return Helpers.ObjectState.Direction.StrafeLeft;
			else if (_isStrafingRight)
				return Helpers.ObjectState.Direction.StrafeRight;

			return Helpers.ObjectState.Direction.None;
		}

        private Helpers.ObjectState.Direction getDirectionFromAnalog()
        {
            if (_analogForward > AnalogDeadzone)
            {
                if (_analogStrafe > AnalogDeadzone)
                    return Helpers.ObjectState.Direction.NorthEast;
                if (_analogStrafe < -AnalogDeadzone)
                    return Helpers.ObjectState.Direction.NorthWest;
                return Helpers.ObjectState.Direction.Forward;
            }

            if (_analogForward < -AnalogDeadzone)
            {
                if (_analogStrafe > AnalogDeadzone)
                    return Helpers.ObjectState.Direction.SouthWest;
                if (_analogStrafe < -AnalogDeadzone)
                    return Helpers.ObjectState.Direction.SouthEast;
                return Helpers.ObjectState.Direction.Backward;
            }

            if (_analogStrafe > AnalogDeadzone)
                return Helpers.ObjectState.Direction.StrafeRight;
            if (_analogStrafe < -AnalogDeadzone)
                return Helpers.ObjectState.Direction.StrafeLeft;

            return Helpers.ObjectState.Direction.None;
        }

        /// <summary>
        /// Map world velocity into body-relative direction flags for client run anim
        /// when analog inputs are below the deadzone.
        /// </summary>
        Helpers.ObjectState.Direction synthesizeDirectionFromVelocity()
        {
            if (_velocity.LengthSquared < 4)
                return Helpers.ObjectState.Direction.None;

            double yawRad = _direction * (Math.PI / 120.0);
            double fx = Math.Sin(yawRad);
            double fy = Math.Cos(yawRad);
            double speed = Math.Sqrt(_velocity.x * _velocity.x + _velocity.y * _velocity.y);
            if (speed < 1)
                return Helpers.ObjectState.Direction.Forward;

            double nx = _velocity.x / speed;
            double ny = _velocity.y / speed;
            double forward = nx * fx + ny * fy;
            double strafe = nx * fy - ny * fx;

            const double axis = 0.35;
            if (forward > axis)
            {
                if (strafe > axis)
                    return Helpers.ObjectState.Direction.NorthEast;
                if (strafe < -axis)
                    return Helpers.ObjectState.Direction.NorthWest;
                return Helpers.ObjectState.Direction.Forward;
            }
            if (forward < -axis)
            {
                if (strafe > axis)
                    return Helpers.ObjectState.Direction.SouthEast;
                if (strafe < -axis)
                    return Helpers.ObjectState.Direction.SouthWest;
                return Helpers.ObjectState.Direction.Backward;
            }
            if (strafe > axis)
                return Helpers.ObjectState.Direction.StrafeRight;
            if (strafe < -axis)
                return Helpers.ObjectState.Direction.StrafeLeft;
            return Helpers.ObjectState.Direction.Forward;
        }
        #endregion

        /// <summary>
        /// Returns true once when the bot appears stuck against geometry while trying to move.
        /// </summary>
        public bool TryConsumeStuck()
        {
            if (!IsStuck)
                return false;

            IsStuck = false;
            return true;
        }

        private void updateStuckDetection(double delta, bool collided)
        {
            int now = Environment.TickCount;
            if (InKnockback)
            {   // (2026-12-07) thrown by a blast: not stuck
                _stuckCollisionCount = 0;
                _tickStuckCheckStart = now;
                _stuckCheckPosition = _position;
                IsStuck = false;
                return;
            }

            if (_tickStuckCheckStart == 0)
            {
                _tickStuckCheckStart = now;
                _stuckCheckPosition = _position;
                return;
            }

            if (now - _tickStuckCheckStart < 300)
                return;

            double moved = (_position - _stuckCheckPosition).Length;

            if (_isThrusting && (moved < 10 || _stuckCollisionCount >= 4))
                IsStuck = true;

            _tickStuckCheckStart = now;
            _stuckCheckPosition = _position;
            _stuckCollisionCount = collided ? _stuckCollisionCount : 0;
        }

        #region State Modifiers

        /// <summary>
        /// Warps the bot to the specified location
        /// </summary>
        public void warp(Helpers.ObjectState warpTo)
        {
            //Modify it's position first
            _position = new Vector2(warpTo.positionX, warpTo.positionY);
            _state.positionX = warpTo.positionX;
            _state.positionY = warpTo.positionY;

            //Update
            updateState(0);
        }

        #endregion
    }
}