using System;
using Axiom.Math;
using Bnoerj.AI.Steering;
using Assets;
using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Bots
{
    internal enum BotMotionKind
    {
        None,
        Hold,
        FollowNavigation,
        CustomSteer,
        Drive,
    }

    internal struct BotMotionRequest
    {
        public BotMotionKind Kind;
        public Func<InfantryVehicle, Vector3>? Steer;
        public bool SkipBodyRotate;
        public bool AimEnabled;
        public float AimAngle;
        public float DriveForward;
        public float DriveStrafe;
        public float DriveRotate;

        public static BotMotionRequest HoldPosition => new BotMotionRequest { Kind = BotMotionKind.Hold };

        public static BotMotionRequest FollowNavigation() =>
            new BotMotionRequest { Kind = BotMotionKind.FollowNavigation };

        public static BotMotionRequest Custom(Func<InfantryVehicle, Vector3> steer, bool skipBodyRotate = false) =>
            new BotMotionRequest { Kind = BotMotionKind.CustomSteer, Steer = steer, SkipBodyRotate = skipBodyRotate };

        public static BotMotionRequest Drive(float forward, float strafe, float rotate) =>
            new BotMotionRequest
            {
                Kind = BotMotionKind.Drive,
                DriveForward = forward,
                DriveStrafe = strafe,
                DriveRotate = rotate,
            };
    }

    internal static class BotMotionApplier
    {
        public static void Apply(Bot bot, BotMotionRequest motion)
        {
            if (bot._movement is not SteeringController steering)
                return;

            // Drive / CustomSteer / None: keep analog alive across polls (ClearSteerInputs zeros it).
            // Multi Legacy rewrites steerDelegate every poll without wiping coast — match that.
            if (motion.Kind != BotMotionKind.Drive
                && motion.Kind != BotMotionKind.None
                && motion.Kind != BotMotionKind.CustomSteer)
                steering.ClearSteerInputs();

            if (motion.AimEnabled)
            {
                steering.bSkipAim = true;
                steering.angle = motion.AimAngle;
            }

            steering.bSkipRotate = motion.SkipBodyRotate;

            switch (motion.Kind)
            {
                case BotMotionKind.Hold:
                    steering.ClearAnalogDrive();
                    steering.ClearNavigationPath();
                    break;

                case BotMotionKind.Drive:
                    steering.ClearNavigationPath();
                    steering.SetAnalogDrive(motion.DriveForward, motion.DriveStrafe, motion.DriveRotate);
                    break;

                case BotMotionKind.FollowNavigation:
                    if (bot.Navigation.HasPath)
                    {
                        bot.Navigation.ApplyToSteering(steering, null!);
                    }
                    else if (motion.Steer != null)
                    {
                        steering.ClearNavigationPath();
                        steering.steerDelegate = motion.Steer;
                    }
                    else
                    {
                        bot.Navigation.ApplyToSteering(steering, null!);
                    }
                    break;

                case BotMotionKind.CustomSteer:
                    steering.ClearNavigationPath();
                    steering.steerDelegate = motion.Steer;
                    break;

                default:
                    if (bot.Navigation.HasPath)
                        bot.Navigation.ApplyToSteering(steering, null!);
                    break;
            }
        }
    }

    /// <summary>
    /// Combat helpers for bot scripts (LOS, aim, fire).
    /// </summary>
    public static class BotCombat
    {
        /// <summary>
        /// Fire height used when the shooter isn't known (local change 2026-11-13): learnt from the bots that
        /// shoot, so low physics (green/yellow) that shots fly over doesn't count as cover.
        /// </summary>
        public static int DefaultFireHeight;

        /// <summary>Shots clear a tile when it isn't blocked, or its physics top is below the fire height.</summary>
        /// <summary>Shots clear low physics up to this height (green 16 / yellow 32 on Pioneer Station) - nothing taller.</summary>
        public static int ShotOverPhysicsHeight = 32;
        /// <summary>
        /// Sight is blocked by physics at least this tall: orange (64), purple (124) and red (496) are WALLS;
        /// green / yellow below it are see-through (local 2026-11-14). Maser carriers see through everything.
        /// </summary>
        public static int SightBlockPhysicsHeight = 64;

        /// <summary>
        /// Overhead physics (local 2026-11-14): physics that doesn't start at ground level - the light-blue roofs /
        /// bridges on Pioneer Station (low 68 and low 124) - is above everyone's head. Bots see, shoot and walk
        /// under it like players do; it was treated as a wall, so a player under it was invisible to bots.
        /// </summary>
        public static bool IsOverheadPhysics(LvlInfo level, LvlInfo.Tile t)
        {
            if (level?.PhysicsLow == null || t.Physics >= level.PhysicsLow.Length)
                return false;
            return level.PhysicsLow[t.Physics] > 0;
        }

        /// <summary>Is this tile a wall a bot can't walk / see / shoot through? (Blocked and starting at the ground.)</summary>
        public static bool IsGroundWall(LvlInfo level, LvlInfo.Tile t)
        {
            return t.Blocked && !IsOverheadPhysics(level, t);
        }

        /// <summary>
        /// (2026-11-15) A vehicle that rides at or above a physics' top flies over it, as in the client: hover boards
        /// and drop packs (LowZ 16) cross green (0-16), but not yellow (0-32) or walls (0-496). Everyone else (LowZ 0)
        /// is stopped by every ground physics, as before.
        /// </summary>
        public static bool CanFlyOver(LvlInfo level, LvlInfo.Tile t, VehInfo type)
        {
            if (type == null || type.LowZ <= 0 || level?.PhysicsHigh == null || t.Physics >= level.PhysicsHigh.Length)
                return false;
            return level.PhysicsHigh[t.Physics] <= type.LowZ;
        }

        /// <summary>A wall for THIS vehicle: a ground wall it can't fly over.</summary>
        public static bool IsWallFor(LvlInfo level, LvlInfo.Tile t, VehInfo type)
        {
            return (IsGroundWall(level, t) && !CanFlyOver(level, t, type)) || TerrainForbidden(level, t, type);
        }

        /// <summary>
        /// (2026-12-05, owner: "make it so no vehicles can go inside, similar to how if i drove a slick it would stop me before i
        /// went inside a building. do the same for bots") a terrain this vehicle may not roll on at all (its .veh terrain speed
        /// "RollAllowed" = -1 - the Slick, Harriers, tanks on terrain 5 Indoors, most on Mountainous / Hilltop) is a wall for it,
        /// exactly as the client stops a player driving it.
        /// </summary>
        public static bool TerrainForbidden(LvlInfo level, LvlInfo.Tile t, VehInfo type)
        {
            VehInfo.Car car = type as VehInfo.Car;
            if (car == null || car.TerrainSpeeds == null || level?.TerrainLookup == null)
                return false;
            int look = t.TerrainLookup;
            if (look < 0 || look >= level.TerrainLookup.Length)
                return false;
            int ti = level.TerrainLookup[look];
            return ti >= 0 && ti < car.TerrainSpeeds.Length && car.TerrainSpeeds[ti] != null && car.TerrainSpeeds[ti].RollAllowed == -1;
        }

        static bool ShotPasses(Arena arena, LvlInfo.Tile t, int fireHeight)
        {
            if (!t.Blocked)
                return true;
            if (IsOverheadPhysics(arena._server._assets.Level, t))
                return true;   // overhead (light blue): shots go under it
            short[] high = arena._server._assets.Level.PhysicsHigh;
            if (high == null || t.Physics >= high.Length)
                return false;
            // only the low physics; orange / purple / red stop shots like they stop sight
            return high[t.Physics] <= ShotOverPhysicsHeight;
        }

        /// <summary>Can a bot SEE along this line? Only full-height walls block sight (local 2026-11-13).</summary>
        public static bool SightLineClear(Arena arena, short fromX, short fromY, short toX, short toY)
        {
            if (arena == null)
                return false;
            LvlInfo level = arena._server._assets.Level;
            short[] high = level.PhysicsHigh;
            return Helpers.calcBresenhemsPredicate(arena, fromX, fromY, toX, toY,
                delegate (LvlInfo.Tile t)
                {
                    if (!t.Blocked)
                        return true;
                    if (IsOverheadPhysics(level, t))
                        return true;   // overhead (light blue): they see under it
                    return high != null && t.Physics < high.Length && high[t.Physics] < SightBlockPhysicsHeight;
                });
        }

        public static bool TileLineClearForWeaponFire(Arena arena, short fromX, short fromY, short toX, short toY)
        {
            return ShotLineClear(arena, DefaultFireHeight, fromX, fromY, toX, toY);
        }

        /// <summary>Tile LOS for a projectile fired at <paramref name="fireHeight"/> (low walls don't block it).</summary>
        public static bool ShotLineClear(Arena arena, int fireHeight, short fromX, short fromY, short toX, short toY)
        {
            if (arena == null)
                return false;

            return Helpers.calcBresenhemsPredicate(arena, fromX, fromY, toX, toY,
                delegate (LvlInfo.Tile t) { return ShotPasses(arena, t, fireHeight); });
        }

        static int FireHeightOf(Bot bot)
        {
            int fh = bot?._type != null ? bot._type.FireHeight : 0;
            if (fh > 0 && fh > DefaultFireHeight)
                DefaultFireHeight = fh;
            return fh > 0 ? fh : DefaultFireHeight;
        }

        public static void SetAim(SteeringController steering, float angle, bool enabled = true)
        {
            if (steering == null)
                return;

            steering.bSkipAim = enabled;
            if (enabled)
                steering.angle = angle;
        }

        public static void StrafeOrbit(Bot bot, Helpers.ObjectState targetState, float forwardStrength = 0.5f, float strafeStrength = 0.42f, float orbitSign = 0f)
        {
            BotDrive.StrafeOrbit(bot, targetState, forwardStrength, strafeStrength, orbitSign);
        }

        /// <summary>True when tile LOS allows shooting (walls ahead of feet do not block fire).</summary>
        public static bool CanDirectEngage(Bot bot, Helpers.ObjectState targetState)
        {
            if (bot == null || targetState == null)
                return false;

            // (No wall-seeing for anyone - local 2026-11-14: masers no longer make targets behind walls "engageable";
            // a maser can still fire through a wall at a target in TryAimAndFire, but targeting needs a clear line.)
            return ShotLineClear(
                    bot._arena,
                    FireHeightOf(bot),
                    bot._state.positionX,
                    bot._state.positionY,
                    targetState.positionX,
                    targetState.positionY);
        }

        /// <summary>True when the bot can press straight in without immediately ramming a wall.</summary>
        public static bool CanPressStraightIn(Bot bot)
        {
            return bot != null && BotWallAvoidance.ProbeAheadClear(bot);
        }

        public static void EngageOrApproach(
            Bot bot,
            Helpers.ObjectState targetState,
            Func<InfantryVehicle, Vector3>? fallbackSteer,
            float orbitForward = 0.5f,
            float orbitStrafe = 0.42f)
        {
            if (bot == null || targetState == null)
                return;

            if (CanDirectEngage(bot, targetState))
                StrafeOrbit(bot, targetState, orbitForward, orbitStrafe);
            else if (bot.MovementMode == BotMovementMode.Api)
                bot.ApplyNavigationApproach(targetState, fallbackSteer, new BotNavigateOptions { RequeueMinMs = 1100, PathStartIndex = 0 });
            else if (fallbackSteer != null && bot._movement is SteeringController steering)
                steering.steerDelegate = fallbackSteer;
        }

        /// <summary>
        /// Farthest a bot fires a weapon from. Guns: 1.5x their reach (min 320 - shots lead / travel). Short-range
        /// weapons (melee slashes, bites, flamers - reach under 200): only within reach (local fix 2026-11-14: the
        /// 320 floor let a Deathboard "slash" kill from across the screen).
        /// </summary>
        public static double MaxFireDistance(int reach)
        {
            return MaxFireDistance(reach, false);
        }

        /// <param name="melee">True for weapons whose shot doesn't travel (slash, bite: muzzle velocity 0).</param>
        public static double MaxFireDistance(int reach, bool melee)
        {
            if (reach <= 0)
                return double.MaxValue;
            return melee ? reach + 16 : Math.Max(reach * 1.5, 320);
        }

        /// <summary>A weapon whose shot doesn't fly (board slash, alien bite): it only lands within its own radius.</summary>
        public static bool IsMeleeWeapon(WeaponController w)
        {
            return w?.Projectile != null && w.Projectile.muzzleVelocity <= 0;
        }

        public static bool TryAimAndFire(
            Bot bot,
            WeaponController weapon,
            Helpers.ObjectState targetState,
            bool requireLineOfSight = true,
            int freezeMs = 0)
        {
            if (bot == null || weapon == null || targetState == null || bot._movement is not SteeringController steering)
                return false;
            if (bot.HoldFire)
                return false;   // (2026-12-05) a driver: its gunner in the turret does the shooting

            if (requireLineOfSight && !BotWeaponUtil.IsWallPiercing(weapon)
                && !ShotLineClear(bot._arena, FireHeightOf(bot), bot._state.positionX, bot._state.positionY, targetState.positionX, targetState.positionY))
            {
                return false;
            }

            if (!weapon.ableToFire())
                return false;
            // One trigger, like a player (local 2026-11-14): after firing one weapon, a different one (grenade,
            // opener, the other gun) waits that weapon's fireDelayOther - never two weapons at once.
            // (2026-12-01) and one gun in hand: a different gun only once the one in hand is done (Bot.TakeTrigger)
            if (!bot.TakeTrigger(weapon))
                return false;

            // Splash weapons: never point blank; and nobody fires beyond the gun's reach (safety net for every
            // fire path - bots were trading shots from miles away that could never land).
            double fireDist = Helpers.distanceTo(bot._state, targetState);
            int minRange = BotWeaponUtil.GetMinFireRangeRaw(weapon);
            if (minRange > 0 && fireDist < minRange)
                return false;
            int reach = weapon.ItemID != 0 ? BotWeaponUtil.GetCombatRangeRaw(AssetManager.Manager?.getItemByID(weapon.ItemID)) : 0;
            if (reach > 0 && fireDist > MaxFireDistance(reach, IsMeleeWeapon(weapon)))
                return false;
            // (2026-11-17, owner: "make sure all weapons respect the physics and laws") a gun whose charge-up moving cancels
            // only fires planted and charged, on every fire path (pirates included) - checked only once the target is in reach, so a bot never plants for nothing; and a gun with an energy cost needs it
            int aimResult = weapon.getAimAngle(targetState);

            if (bot.MovementMode == BotMovementMode.Api)
                bot.SetAim(aimResult, true);
            else
                SetAim(steering, aimResult, true);

            // (2026-12-04) a stand-still gun plants only once it is on target: it planted (froze 1.5-2.5 s) while still
            // turning, fired nothing, moved, planted again - a stutter with no shots
            int gateNow = Environment.TickCount;
            bool aimed = weapon.isAimed(aimResult);
            if (!aimed && weapon.RequiresStationaryFire && !(bot.IsPlanted(gateNow) && bot.PlantedItemId == weapon.ItemID))
                return false;
            if (!bot.StationaryFireGate(weapon, gateNow))
                return false;
            if (!bot.HasEnergyFor(weapon))
                return false;
            if (!aimed)
                return false;

            if (freezeMs > 0)
                bot.freezeMovement(freezeMs);
            bot.SpendEnergyFor(weapon);

            bot._itemUseID = weapon.ItemID;
            weapon.shotFired();
            bot.NoteWeaponFired(weapon);
            try { BotShotFired?.Invoke(bot, weapon, targetState); }
            catch { /* script hook must never break firing */ }
            return true;
        }

        /// <summary>
        /// Raised after every bot shot (local change 2026-11-13). Bot projectiles are only hit-tested by player
        /// clients, so a shot at another BOT never lands on its own - the gametype resolves those hits here.
        /// </summary>
        public static Action<Bot, WeaponController, Helpers.ObjectState> BotShotFired;

        public static void ApplyBackpedalSteer(
            Bot bot,
            SteeringController steering,
            Helpers.ObjectState botState,
            WeaponController weapon,
            Helpers.ObjectState targetState)
        {
            if (bot != null && bot.MovementMode == BotMovementMode.Api)
            {
                BotDrive.BackpedalWhileAiming(bot, weapon, targetState);
                return;
            }

            if (steering == null || botState == null || targetState == null)
                return;

            BotDrive.BackpedalWhileAiming(bot, weapon, targetState);
        }

        public static void ApplyBackpedalSteer(
            SteeringController steering,
            Helpers.ObjectState botState,
            WeaponController weapon,
            Helpers.ObjectState targetState)
        {
            ApplyBackpedalSteer(null, steering, botState, weapon, targetState);
        }
    }
}
