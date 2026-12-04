using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using InfServer.Network;
using InfServer.Protocol;

using Assets;

namespace InfServer.Game
{
    // Computer Class
    /// Represents a computer vehicle
    ///////////////////////////////////////////////////////
    public class Computer : Vehicle
    {	// Member variables
        ///////////////////////////////////////////////////
        public new VehInfo.Computer _type;				//The type of vehicle we represent

        public byte _fireAngle;							//The angle we're to fire at
        public bool _shouldFire;						//Should we fire?
        public bool _sendUpdate;						//Should we send an update?
        public short _hpLastStreamed = -1;              //(2026-11-15) health stream (ArenaComputer): last health sent
        public int _tickHpStreamed;                     //  and when

        protected int _tickLastUpdate;					//The last time at which we sent an update packet
        protected int _tickShotTime;					//The last time at which we fired a shot
        protected int _tickReloadTime;					//The last time at which we started reloading
        protected int _ammoRemaining;					//The amount of ammo we have remaining in our clip

        //Turret settings
        public ItemInfo _primaryGun;					//The weapon we're using to shoot
        public ItemInfo.Projectile _primaryProjectile;	//The main projectile we're considering for aiming
        public List<ItemInfo.UtilityItem> _activeEquip;	//Our active equipment
        protected int _fireDelay;						//The delay between firing shots
        protected int _reloadTime;						//The time taken to reload
        protected int _ammoType;						//Ammo settings
        protected int _ammoCount;						//
        protected int _ammoCapacity;					//

        protected double _getHealth;                    //For health repair - sends update when reaches a whole number
        protected double _getEnergy;                    //For energy repair


        ///////////////////////////////////////////////////
        // Member Functions
        ///////////////////////////////////////////////////
        /// <summary>
        /// Generic constructor
        /// </summary>
        public Computer(VehInfo.Computer type, Arena arena)
            : base(type, arena)
        {
            _type = type;

            //Load the appropriate turret settings
            AssetManager am = Helpers._server._assets;

            //What is the gun we're going to be shooting?			
            int wepID = type.InventoryItems[0];

            if (wepID != 0)
            {	//Find our primary weapon
                _primaryGun = am.getItemByID(wepID);
                _primaryGun.getAmmoType(out _ammoType, out _ammoCount, out _ammoCapacity);
                _ammoRemaining = _ammoCapacity;

                //What sort of 
                if (_primaryGun is ItemInfo.MultiUse)
                {
                    ItemInfo.MultiUse mug = (ItemInfo.MultiUse)_primaryGun;
                    _reloadTime = mug.reloadDelayNormal * 10;
                    _fireDelay = mug.fireDelay * 10;

                    //Assume the first item is the tracking projectile
                    _primaryProjectile = ((ItemInfo.Projectile)am.getItemByID(mug.childItems[0].id));
                }
                else if (_primaryGun is ItemInfo.Projectile)
                {
                    _primaryProjectile = (ItemInfo.Projectile)_primaryGun;
                    _reloadTime = _primaryProjectile.reloadDelayNormal * 10;
                    _fireDelay = _primaryProjectile.fireDelay * 10;
                }
                else
                    //Treat it as no weapon
                    _primaryGun = null;

                // (2026-11-15) A support turret: its round bursts into a repair item (Auto Turret - Heal -> Area Heal,
                // Auto Turret - Recharge -> Broadcast Recharge). It works on its OWN team - see pollSupport.
                // (only a round that does no damage itself - a gun whose shell happens to burst into a repair item
                //  stays a gun)
                // (the repair item's id sits in the column Assets parses as projectileRadarMode - Auto Heal I: 432
                //  Area Heal, Auto Recharge I: 1719 Broadcast Recharge - so both that and explodeItem are checked)
                ItemInfo.Projectile pr = _primaryProjectile;
                if (pr != null
                    && pr.kineticDamageInner == 0 && pr.explosiveDamageInner == 0 && pr.electronicDamageInner == 0
                    && pr.psionicDamageInner == 0 && pr.bypassDamageInner == 0 && pr.energyDamageInner == 0)
                {
                    if (pr.explodeItem > 0)
                        _supportItem = am.getItemByID(pr.explodeItem) as ItemInfo.RepairItem;
                    if (_supportItem == null && pr.projectileRadarMode > 0)
                        _supportItem = am.getItemByID(pr.projectileRadarMode) as ItemInfo.RepairItem;
                }
            }
            else
            {
                _primaryGun = null;
            }

            configureComp();
        }

        /// <summary>The repair item a support (heal / recharge) turret hands out; null = an ordinary gun turret.</summary>
        protected ItemInfo.RepairItem _supportItem;
        int _tickSupport;
        const int SupportMinIntervalMs = 1000;
        /// <summary>(2026-11-15) Heal / recharge turrets only help teammates close by (raw units, ~12 tiles) - they used the
        /// gun's full tracking radius, which reached across half the base.</summary>
        const int SupportMaxRange = 200;

        /// <summary>Recharge items (repairType 2) restore energy; everything else restores health.</summary>
        bool SupportIsEnergy { get { return _supportItem != null && _supportItem.repairType == 2; } }

        /// <summary>
        /// (2026-11-15) Heal / recharge turrets did nothing for their team: the targeting only ever picks enemies, so the
        /// healing round was fired at (and healed) the other side, or not at all. Now: the nearest hurt teammate in range
        /// (player or bot, same angle / LOS rules as a gun) is healed by the server directly - the same SC_ItemUsed a
        /// medic's heal sends, so it shows the repair effect and can't be lost. No projectile is fired, so it can never
        /// heal an enemy or count twice. Returns true when an update should be sent.
        /// </summary>
        protected bool pollSupport(int now)
        {
            int interval = Math.Max(SupportMinIntervalMs, _fireDelay);
            // (_tickSupport 0 = never yet: TickCount goes negative after ~25 days of host uptime, and "now - 0" would
            //  then never pass the interval)
            if ((_tickSupport != 0 && now - _tickSupport < interval) || _tickAntiFire > now)
                return false;

            Player best = null;
            Vehicle bestBot = null;
            double bestD = double.MaxValue;
            int range = Math.Min((int)_type.TrackingRadius, SupportMaxRange);
            foreach (Player p in _arena.getPlayersInRange(_state.positionX, _state.positionY, range))
            {
                if (p == null || p.IsSpectator || p.IsDead || p._team != _team || p.ActiveVehicle == null)
                    continue;
                if (!NeedsSupport(p._state, p.ActiveVehicle._type) || !InRange(p))
                    continue;
                if (!InTurretAngle(p._state.positionX, p._state.positionY) || (_type.ObeyLos != 0 && IsPlayerOccluded(p)))
                    continue;
                double d = squaredDistanceTo(p);
                if (d < bestD) { bestD = d; best = p; }
            }
            // (2026-11-23) bots too, for heal AND recharge turrets (the recharge turret skipped bots: it fills a bot's
            // player-style energy now)
            foreach (Vehicle v in _arena.getVehiclesInRange(_state.positionX, _state.positionY, range,
                v => v != null && v != this && v._bBotVehicle && !v.IsDead && !v.bCondemned))
                {
                    // (2026-11-23) a bot's full bar can be above its class's (100-HP bots in 75/80-HP classes): they read
                    // as "not hurt" until below the class value and the heal stopped there
                    if (v._team == null || v._team != _team || v._state == null || v._state.health <= 0 || !InRange(v))
                        continue;
                    if (SupportIsEnergy ? !v.EnergyBelowFull : v._state.health >= v.FullHealth)
                        continue;
                    if (!InTurretAngle(v._state.positionX, v._state.positionY) || (_type.ObeyLos != 0 && IsPositionOccluded(v._state.positionX, v._state.positionY)))
                        continue;
                    double d = squaredDistanceTo(v);
                    if (d < bestD) { bestD = d; best = null; bestBot = v; }
                }

            if (best == null && bestBot == null)
                return false;
            _tickSupport = now == 0 ? 1 : now;
            Helpers.ObjectState at = best != null ? best._state : bestBot._state;
            if (_tickAntiRotate < now)
                _state.fireAngle = Helpers.computeLeadFireAngle(_state, at, Math.Max(1, (_primaryProjectile?.muzzleVelocity ?? 1000) / 1000));
            if (best != null)
                best.heal(_supportItem, best, best._state.positionX, best._state.positionY);
            else
            {
                // (2026-11-23, owner: the healing turret must heal bots) the player heal amount (repairPercentage tenths of
                // a percent of the full bar) - Vehicle.heal read Area Heal's 100 as "100 % of the CURRENT health", capped
                // at the class bar
                bestBot.healAsPlayer(_supportItem);
            }
            return true;
        }

        bool NeedsSupport(Helpers.ObjectState s, VehInfo type)
        {
            if (s == null || type == null)
                return false;
            if (SupportIsEnergy)
                return type.EnergyMax > 0 && s.energy < type.EnergyMax;
            return type.Hitpoints > 0 && s.health > 0 && s.health < type.Hitpoints;
        }

        /// <summary>
        /// Configures the computer based on the vehicle information
        /// </summary>
        protected virtual void configureComp()
        {	//Are we using any equipment?
            _activeEquip = new List<ItemInfo.UtilityItem>();
            foreach (int item in _type.InventoryItems)
            {
                if (item != 0)
                {
                    ItemInfo.UtilityItem util = AssetManager.Manager.getItemByID(item) as ItemInfo.UtilityItem;
                    if (util == null)
                    {
                        //Log.write(TLog.Inane, "configureComp(): computer inventory item ({0}) not found", item);
                        continue;
                    }
                    else
                        _activeEquip.Add(util);
                }
            }
        }

        /// <summary>
        /// Keeps the vehicle state updated, and sends an update packet if necessary
        /// </summary>
        /// <returns>A boolean indicating whether an update packet should be sent</returns>
        public virtual bool poll()
        {	//If it isn't a turret then send an update tick every now and then for health
            int now = Environment.TickCount;

            ResolveTurretShotsInFlight(now);   // bullets fired at bots land (or miss) when they arrive

            if (_primaryGun == null)
            {
                if (now - _tickLastUpdate > 2000)
                {
                    _tickLastUpdate = now;
                    return true;
                }

                return false;
            }

            //If below non-operational HP don't fire
            if (_state.health < _type.HitpointsRequiredToOperate)
                return false;

            //Check repair rate
            int tick = now - _tickLastUpdate;
            if (_type.RepairRate > 0 && tick >= (_type.RepairRate * 10))
            {
                short check = _state.health;
                double _incHealth = ((double)_type.RepairRate / 100);
                double temp = _incHealth;
                _getHealth -= ((int)temp - _incHealth);
                if ((check + (int)_incHealth) > _state.health)
                {
                    //Added hp bonus every other tick
                    if (_getHealth >= 1)
                    {
                        _state.health = (short)Math.Min(_type.Hitpoints, _state.health + (int)_incHealth + (int)_getHealth);
                        _getHealth = 0;
                    }
                    else
                        _state.health = (short)Math.Min(_type.Hitpoints, _state.health + (int)_incHealth);
                }
            }

            //If below required amount of energy, don't fire
            if (_type.ComputerEnergyMax > 0 && _state.energy < _type.ComputerEnergyMax)
                return false;

            //Check energy rate, look at if we are being anti recharged
            if (_tickAntiRecharge < now)
            {
                if (_type.EnergyMax > 0 && _type.ComputerEnergyRate > 0 && tick >= (_type.ComputerEnergyRate * 10))
                {
                    short check = _state.energy;
                    double _incEnergy = ((double)_type.ComputerEnergyRate / 100);
                    double temp = _incEnergy;
                    _getEnergy -= ((int)temp - _incEnergy);
                    if ((check + (int)_incEnergy) > _state.energy)
                    {
                        //Added energy bonus every other tick
                        if (_getEnergy >= 1)
                        {
                            _state.energy = (short)Math.Min(_type.EnergyMax, _state.energy + (int)_incEnergy + (int)_getEnergy);
                            _getEnergy = 0;
                        }
                        else
                            _state.energy = (short)Math.Min(_type.EnergyMax, _state.energy + (int)_incEnergy);
                    }
                }
            }

            //Are we a peaceful vehicle?
            if (_team == null || _team._id == -1)
                return false;

            // Heal / recharge turret: works on its own team, never shoots (pollSupport)
            if (_supportItem != null)
                return pollSupport(now);

            //See if there are any valid targets within the tracking radius (players or bots, not our team)
            Helpers.ObjectState aim = getClosestValidAimState();
            if (aim == null)
                return false;

            //Look at our target if we're allowed to rotate
            if (_tickAntiRotate < now)
                _state.fireAngle = Helpers.computeLeadFireAngle(_state, aim, _primaryProjectile.muzzleVelocity / 1000);

            //If not reloaded yet don't fire
            if (_tickShotTime + _fireDelay > now ||
                _tickReloadTime > now || _tickAntiFire > now)
            {	//But maybe send an update packet?
                if (now - _tickLastUpdate > 300)
                {
                    _tickLastUpdate = now;
                    return true;
                }

                return false;
            }

            _shouldFire = true;
            _tickShotTime = Environment.TickCount;

            //A bot target can't report its own hits - apply the shot server-side
            if (_aimBot != null)
                applyTurretShotToBot(_aimBot);

            //Adjust ammo accordingly
            if (_ammoCapacity != 0 && --_ammoRemaining <= 0)
            {
                _tickReloadTime = Environment.TickCount + _reloadTime;
                _ammoRemaining = _ammoCapacity;
            }

            return true;
        }

        /// <summary>
        /// Player-deployable bases and occupied gun seats: the occupant aims and fires.
        /// Unattended auto-turrets (HQ, sentries) still track and shoot.
        /// </summary>
        protected bool IsPlayerOperatedComputer()
        {
            if (_inhabitant != null)
                return true;

            if (IsPlayerOperatedType(_type))
                return true;

            if (_parent != null)
            {
                if (_parent._inhabitant != null)
                    return true;
                if (IsPlayerOperatedType(_parent._type))
                    return true;
            }

            if (_childs != null)
            {
                for (int i = 0; i < _childs.Count; i++)
                {
                    Vehicle child = _childs[i];
                    if (child != null && child._inhabitant != null)
                        return true;
                }
            }

            return false;
        }

        static bool IsPlayerOperatedType(VehInfo type)
        {
            if (type == null)
                return false;
            if (type.IsControllable)
                return true;
            if (String.IsNullOrEmpty(type.Name))
                return false;
            return type.Name.IndexOf("PDB", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Closest valid aim point: enemy player or enemy bot, whichever is nearer.
        /// </summary>
        protected Helpers.ObjectState getClosestValidAimState()
        {
            _aimBot = null;
            Player player = getClosestValidTarget();
            Vehicle bot = getClosestValidBotTarget();
            if (player == null && bot == null)
                return null;
            if (player == null)
            { _aimBot = bot; return bot._state; }
            if (bot == null)
                return player._state;

            double pd = squaredDistanceTo(player);
            double bd = squaredDistanceTo(bot);
            if (bd < pd)
            { _aimBot = bot; return bot._state; }
            return player._state;
        }

        /// <summary>The bot this turret is aiming at this poll (null = a player or nothing).</summary>
        protected Vehicle _aimBot;

        /// <summary>
        /// Turret shots at BOTS (local change 2026-11-13): projectiles are simulated on players' clients and only players
        /// report their own hits, so a turret's bullets never damaged a bot (no client). When a turret fires at a bot
        /// target that already passed the turret's rules (team, range, weight, angle, LOS), apply the projectile's damage
        /// server-side - the same way Eol applies bot-vs-bot shots (applyExplosionDamage).
        /// </summary>
        public static bool TurretShotsDamageBots = true;

        /// <summary>
        /// Local change 2026-11-14 - the bullet has to CONNECT: a turret shot at a bot used to hurt it the instant it
        /// was fired, wherever the bot went. Now the shot flies like the real projectile: it travels along the
        /// turret's lead aim at the projectile's muzzle speed, stops at walls it can't fly over, and only when it
        /// arrives does it check whether a bot is actually there. A bot that strafed or ducked behind a wall is
        /// missed; splash rounds burst at the impact point and hurt by distance from it.
        /// </summary>
        struct TurretShotInFlight
        {
            public Vehicle Target;
            public short FromX, FromY, ImpactX, ImpactY;
            public int Due;
            public ItemInfo.Projectile Proj;
        }

        readonly List<TurretShotInFlight> _shotsInFlight = new List<TurretShotInFlight>();

        protected void applyTurretShotToBot(Vehicle target)
        {
            if (!TurretShotsDamageBots || target == null || target.IsDead || target.bCondemned || _primaryProjectile == null)
                return;
            if (_shotsInFlight.Count >= 32)
                return;
            try
            {
                // Same lead the turret's visible fire angle uses (Helpers.computeLeadFireAngle): 10 ms ticks,
                // velocities in 1/1000 px per tick, map y scaled by ZoneLevelYScale.
                double ys = Helpers.ZoneLevelYScale > 0 ? Helpers.ZoneLevelYScale : 1.0;
                double x1 = target._state.positionX - _state.positionX;
                double x2 = (target._state.positionY - _state.positionY) / ys;
                double v1 = target._state.velocityX / 1000.0, v2 = target._state.velocityY / 1000.0;
                double r = Math.Max(0.5, _primaryProjectile.muzzleVelocity / 1000.0);
                double a = v1 * v1 + v2 * v2 - r * r, b = 2 * (x1 * v1 + x2 * v2), c = x1 * x1 + x2 * x2;
                double tTicks;
                double disc = b * b - 4 * a * c;
                if (Math.Abs(a) < 1e-9 || disc < 0)
                    tTicks = Math.Sqrt(c) / r;
                else
                {
                    double t0 = (-b + Math.Sqrt(disc)) / (2 * a), t1 = (-b - Math.Sqrt(disc)) / (2 * a);
                    tTicks = (t0 > 0 && t1 > 0) ? Math.Min(t0, t1) : Math.Max(t0, t1);
                    if (tTicks <= 0)
                        tTicks = Math.Sqrt(c) / r;
                }
                double ix = target._state.positionX + v1 * tTicks;
                double iy = target._state.positionY + v2 * tTicks * ys;
                int flightMs = (int)Math.Max(20, Math.Min(2000, tTicks * 10));

                _shotsInFlight.Add(new TurretShotInFlight
                {
                    Target = target,
                    FromX = _state.positionX,
                    FromY = _state.positionY,
                    ImpactX = (short)Math.Max(0, Math.Min(short.MaxValue, ix)),
                    ImpactY = (short)Math.Max(0, Math.Min(short.MaxValue, iy)),
                    Due = Environment.TickCount + flightMs,
                    Proj = _primaryProjectile,
                });
            }
            catch (Exception ex)
            {
                Log.write(TLog.Warning, "Turret shot at bot failed: " + ex.Message);
            }
        }

        void ResolveTurretShotsInFlight(int now)
        {
            if (_shotsInFlight.Count == 0)
                return;
            for (int i = _shotsInFlight.Count - 1; i >= 0; i--)
            {
                TurretShotInFlight s = _shotsInFlight[i];
                if (now - s.Due < 0)
                    continue;
                _shotsInFlight.RemoveAt(i);
                try { LandTurretShot(s); }
                catch (Exception ex) { Log.write(TLog.Warning, "Turret shot at bot failed: " + ex.Message); }
            }
        }

        void LandTurretShot(TurretShotInFlight s)
        {
            if (_arena == null || s.Proj == null)
                return;

            // (2026-12-04, owner: "maser turret does not hurt bots") a maser is a beam that passes walls: no wall check,
            // and a shot that reaches the bot is a direct hit. As a 20 px "blast" it only hurt a bot when the lead landed
            // dead centre - its outer damage (4) is under the bots' electronic armour (pirates ignore 6), so most shots did 0.
            if (InfServer.Bots.BotWeaponUtil.IsWallPiercing(s.Proj))
            {
                Vehicle mt = s.Target;
                if (mt == null || mt.IsDead || mt.bCondemned || mt._state == null)
                    return;
                int reach = Math.Max(10, mt._type != null ? (int)mt._type.PhysicalRadius : 10) + Math.Max(4, Helpers.getMaxBlastRadius(s.Proj));
                double mdx = mt._state.positionX - s.ImpactX, mdy = mt._state.positionY - s.ImpactY;
                if (mdx * mdx + mdy * mdy > (double)reach * reach)
                    return;   // it moved - clean miss
                if (mt is InfServer.Bots.Bot masered)
                    masered.NoteHurtBy(this);
                mt.applyBotHit(s.Proj);
                return;
            }

            // stopped by a wall on the way (it flies over low green / yellow physics only, like a bot's shots)
            if (!InfServer.Bots.BotCombat.ShotLineClear(_arena, InfServer.Bots.BotCombat.DefaultFireHeight, s.FromX, s.FromY, s.ImpactX, s.ImpactY))
                return;

            int blast = Helpers.getMaxBlastRadius(s.Proj);
            if (blast > 0)
            {
                // splash round: bursts at the impact point - every bot in the blast (the turret's own team too,
                // turrets can team-kill) takes damage by its distance from the burst
                foreach (Vehicle v in _arena.getVehiclesInRange(s.ImpactX, s.ImpactY, blast + 24))
                {
                    if (v == this || v.IsDead || v.bCondemned || !(v is InfServer.Bots.Bot splashBot))
                        continue;
                    splashBot.NoteHurtBy(this);
                    v.applyExplosion(null, s.ImpactX, s.ImpactY, s.Proj);
                }
                return;
            }

            // bullet: only the body it actually reaches
            Vehicle t = s.Target;
            if (t == null || t.IsDead || t.bCondemned || t._state == null)
                return;
            int body = Math.Max(10, t._type != null ? (int)t._type.PhysicalRadius : 10) + 4;
            double dx = t._state.positionX - s.ImpactX, dy = t._state.positionY - s.ImpactY;
            if (dx * dx + dy * dy > (double)body * body)
                return;   // it moved - clean miss
            // a bullet that connects does its listed damage (applyBotHit: direct-fire rounds have damage radius 0,
            // which the blast path would treat as no damage)
            if (t is InfServer.Bots.Bot hurtBot)
                hurtBot.NoteHurtBy(this);
            t.applyBotHit(s.Proj);
        }

        /// <summary>
        /// Returns the closest valid target, if any
        /// </summary>		
        protected Player getClosestValidTarget()
        {
            List<Player> inTrackingRange = _arena.getPlayersInRange(
            _state.positionX, _state.positionY, _type.TrackingRadius);

            // Sort by distance to turret
            inTrackingRange.Sort(delegate(Player p, Player q)
            {
                return Comparer<double>.Default.Compare(squaredDistanceTo(p), squaredDistanceTo(q));
            }
            );

            foreach (Player p in inTrackingRange)
            {
                if (p == null)
                    continue;

                // Since we used the box to look for players, quit if we're looking beyond tracking range (in corners)
                if (isValidTarget(p)) return p;
            }

            return null;
        }

        /// <summary>
        /// Closest enemy bot vehicle in tracking range.
        /// </summary>
        protected Vehicle getClosestValidBotTarget()
        {
            if (_arena == null)
                return null;

            List<Vehicle> inTrackingRange = _arena.getVehiclesInRange(
                _state.positionX, _state.positionY, _type.TrackingRadius,
                delegate (Vehicle v)
                {
                    return v != null && v != this && v._bBotVehicle && !v.IsDead && !v.bCondemned;
                });

            inTrackingRange.Sort(delegate (Vehicle a, Vehicle b)
            {
                return Comparer<double>.Default.Compare(squaredDistanceTo(a), squaredDistanceTo(b));
            });

            foreach (Vehicle v in inTrackingRange)
            {
                if (isValidBotTarget(v))
                    return v;
            }

            return null;
        }

        /// <summary>
        /// Same team / range / weight / angle / LOS rules as players, for bot vehicles.
        /// </summary>
        protected virtual bool isValidBotTarget(Vehicle v)
        {
            if (v == null || v._state == null)
                return false;
            if (v._team != null && v._team == _team)
                return false;
            if (v.IsDead || v.bCondemned)
                return false;
            if (!InRange(v))
                return false;

            int weight = v._type != null ? v._type.Weight : 0;
            if (weight < _type.TrackingWeightLow || weight > _type.TrackingWeightHigh)
                return false;

            if (!InTurretAngle(v._state.positionX, v._state.positionY))
                return false;

            if (_type.ObeyLos != 0 && IsPositionOccluded(v._state.positionX, v._state.positionY))
                return false;

            return true;
        }

        /// <summary>
        /// Compute if a player is a valid target that satisfies the turret's config parameters
        /// </summary>		
        protected virtual bool isValidTarget(Player p)
        {
            if (p == null)
            {
                Log.write(TLog.Error, "isValidTarget(): Called with null player.");
                return false;
            }

            // Don't fire at spectators
            if (p.IsSpectator) return false;

            // Don't fire at teammates (temporary or not)
            if (p._team == _team) return false;

            // Don't fire at dead people
            if (p.IsDead) return false;

            // Don't fire at people outside of turret's firing range
            if (!InRange(p)) return false;

            //Don't fire at people outside of our weight limits.
            int pWeight = p.ActiveVehicle._type.Weight;
            bool trackPlayer = (pWeight >= _type.TrackingWeightLow && pWeight <= _type.TrackingWeightHigh);
            if (!trackPlayer)
                return false;

            // Do not fire at people out of turret angle limits
            if (!InTurretAngle(p._state.positionX, p._state.positionY))
                return false;

            //Check if player is within turrets vision
            if (_type.ObeyLos != 0)
            {
                if (IsPlayerOccluded(p))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Returns true if the player is hidden from the vehicle's view, likely by a tile.
        /// </summary>
        /// <param name="p">player to check</param>
        /// <returns>true if player cannot be seen</returns>
        protected Boolean IsPlayerOccluded(Player p)
        {
            if (p == null || p._arena == null)
            {
                Log.write(TLog.Error, "IsPlayerOccluded(): Called with null player and / or arena.");
                return true;
            }

            return IsPositionOccluded(p._state.positionX, p._state.positionY);
        }

        protected Boolean IsPositionOccluded(short posX, short posY)
        {
            if (_arena == null)
                return true;

            // (2026-11-15) A computer standing indoors (its own tile has vision - a roof): every tile of the building
            // has vision too, so the vision rule below called everything "hidden" and indoor turrets / spider hives
            // never fired at anyone, even in the same room. Indoors only real walls block its sight.
            try
            {
                LvlInfo.Tile own = _arena.getTile(_state.positionX, _state.positionY);
                if (own.Vision > 0)
                    return !InfServer.Bots.BotCombat.SightLineClear(_arena, _state.positionX, _state.positionY, posX, posY);
            }
            catch { }

            //Pretty ugly way to get it done but it works perfectly. Vision tiles are all calculated seemingly fine. If you have a better way of doing it, by all means. - Super-man
            int tileSize = 8; //8 is nonexistant.
            int tileDistance = 0;
            List<LvlInfo.Tile> tiles = Helpers.calcBresenhems(_arena, _state.positionX, _state.positionY, posX, posY);
            for (int i = 0; i <= tiles.Count - 1; i++)
            {
                if (tiles[i].Vision > 0)
                {
                    if (tiles[i].Vision <= tileSize)
                    {
                        //Take note of this vision tile
                        tileSize = tiles[i].Vision;
                        tileDistance = i;
                    }
                }
            }
            if (tileSize == 8 || tiles.Count < Math.Floor(tileSize * 1.8) + tileDistance)
                return false;

            return true;
        }

        protected Boolean InTurretAngle(short posX, short posY)
        {
            double pAngle = Helpers.calcDegreesBetweenPoints(posX, posY, _state.positionX, _state.positionY);
            if (_type.AngleStart > 0)
                if ((short)pAngle < _type.AngleStart)
                    return false;

            if (_type.AngleLength < 360)
                if ((short)pAngle > _type.AngleLength)
                    return false;

            return true;
        }

        /// <summary>
        /// Returns true if the player is in turret's firing range.
        /// </summary>
        /// <param name="p">Player to check</param>
        /// <returns>true if player is in firing range</returns>
        protected Boolean InRange(Player p)
        {
            double d = Math.Sqrt(squaredDistanceTo(p));

            if (d <= _type.FireRadius)
                return true;

            return false;
        }

        protected Boolean InRange(Vehicle v)
        {
            if (v == null)
                return false;
            double d = Math.Sqrt(squaredDistanceTo(v));
            return d <= _type.FireRadius;
        }

        /// <summary>
        /// Returns squared norm distance from turret to this player
        /// </summary>		
        protected double squaredDistanceTo(Player p)
        {
            return Math.Pow(p._state.positionX - _state.positionX, 2) + Math.Pow(p._state.positionY - _state.positionY, 2);
        }

        protected double squaredDistanceTo(Vehicle v)
        {
            return Math.Pow(v._state.positionX - _state.positionX, 2) + Math.Pow(v._state.positionY - _state.positionY, 2);
        }

        /// <summary>
        /// Causes the vehicle to die
        /// </summary>
        public override void kill(Player killer)
        {	//Set our health to 0
            _state.health = 0;
            _tickDead = Environment.TickCount;

            _arena._turretGroups.Remove(this);

            //Computer vehicles don't linger, so destroy it
            destroy(true);
        }

        /// <summary>
        /// (2026-11-15) Killed by server-side damage (a bot's shot - applyBotHit): the base Vehicle.kill only routed
        /// the death, so the turret stayed on the map at 0 health - it never went away, and it still counted toward
        /// the team's computer limits (players couldn't build any more). Now: a non-destroyable one stays up (1 hp);
        /// otherwise the death goes to the script + clients (explosion, HQ-destroyed handling, drops) and the
        /// computer is removed, like a turret a player destroys.
        /// </summary>
        public override void kill(Player killer, int weaponID)
        {
            if (bCondemned || _bKillHandled)
                return;
            if (_type.Destroyable == 0)
            {
                _state.health = 1;
                _sendUpdate = true;
                return;
            }
            _bKillHandled = true;
            _state.health = 0;
            _tickDead = Environment.TickCount;
            try { _arena.handleVehicleDeath(this, killer, null); }
            catch (Exception ex) { Log.write(TLog.Warning, "Computer death routing failed: " + ex.Message); }
            _arena._turretGroups.Remove(this);
            destroy(true);
        }
        bool _bKillHandled;

        /// <summary>(2026-11-17, owner: "make turrets take damage on all weapons" / "too squishy ... other weapons can hurt
        /// it slightly") a turret has no energy to drain: energy damage (plasma) that gets through its armour hurts its
        /// health at a tenth - energy damage is sized to drain a player's ~600 energy (100-350 a hit), so full value
        /// melted turrets in a few shots. Explosives stay the turret killer.</summary>
        protected override double OnEnergyHit(double netDamage) { return netDamage > 0 ? netDamage * 0.1 : 0; }

        /// <summary>
        /// Handles damage from explosions triggered nearby
        /// </summary>		
        public override void applyExplosion(Player attacker, int dmgX, int dmgY, ItemInfo.Projectile wep)
        {   //Apply our damage
            applyExplosionDamage(false, attacker, dmgX, dmgY, wep);

            //Did we die?
            if (_state.health <= 0)
            {	//Are we destroyable?
                if (_type.Destroyable == 0)
                    //We arent, set health to 0
                    _state.health = 0;
                else
                    //Computer vehicles don't linger, so destroy it
                    kill(null);
            }

            _sendUpdate = true;
        }
    }
}