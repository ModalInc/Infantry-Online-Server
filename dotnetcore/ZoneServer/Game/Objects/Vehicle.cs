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
using Bnoerj.AI.Steering;
using InfServer.Bots;

namespace InfServer.Game
{
    // Vehicle Class
    /// Represents a single vehicle in an arena
    ///////////////////////////////////////////////////////
    public class Vehicle : CustomObject, ILocatable
    {	// Member variables
        ///////////////////////////////////////////////////
        public bool bCondemned;				//Is the vehicle ready to be deleted?
        public Arena _arena;				//The arena we belong to
        public VehInfo _type;				//The type of vehicle we represent

        private VehicleAbstract _abstract;	//Used for communicating with the opensteer framework

        public Team _team;					//The team we belong to
        public Player _creator;				//The player which created us
        public Team _oldTeam;               //Our original owners
        public bool _reprogrammed;          //Did this vehicle get reprogrammed?

        public List<Vehicle> _childs;		//Our child vehicles
        public Vehicle _parent;				//Our parent vehicle, if we're a dependent vehicle
        public int _parentSlot;				//The slot we occupy in the parent vehicle

        public bool _bBotVehicle;			//Are we a bot-owned vehicle?
        public bool _bBaseVehicle;			//Are we a base vehicle, implied by a player?
        public Player _inhabitant;			//The player, if any, that's inside the vehicle
        public int _lane;

        public ushort _id;					//Our vehicle ID

        private int _relativeID;            //Relative ID of the vehicle, can be overridden
        public int relativeID               //when the vehicle spawns
        {
            get { return (_relativeID == 0 ? _type.RelativeId : _relativeID); }
            set { _relativeID = value; }
        }

        #region Game state
        public Helpers.ObjectState _state;	//The state of our vehicle!
        public List<Player> _attackers;		//The list of players which have damaged this vehicle

        //Game timers
        public int _tickCreation;			//The time at which the vehicle was created
        public int _tickUnoccupied;			//The time at which the vehicle was last unoccupied
        public int _tickDead;				//The time at which the vehicle was last dead
        public int _tickControlTime;        //The time at which the vehicle was taken control of
        public int _tickControlEnd;         //How long the duration is

        public int _tickAntiFire;           //The time until fire has been disabled
        public int _tickAntiRotate;         //The time until rotation has been disabled
        public int _tickAntiRecharge;       //The time until energy regen has been disabled
        public int _tickAntiThrust;         //(2026-11-18) the time until movement is slowed (stunner) - bots
        #endregion

        #region Events
        public event Action<Vehicle> Destroyed;	//Called when the vehicle has been destroyed
        #endregion

        ///////////////////////////////////////////////////
        // Accessors
        ///////////////////////////////////////////////////
        /// <summary>
        /// Is this player currently dead?
        /// </summary>
        public IVehicle Abstract
        {
            get
            {
                _abstract.calculate();
                return _abstract;
            }
        }

        /// <summary>
        /// Is this player currently dead?
        /// </summary>
        public bool IsDead
        {
            get
            {
                return _state.health == 0 || bCondemned;
            }
        }

        ///////////////////////////////////////////////////
        // Member Classes
        ///////////////////////////////////////////////////
        #region Member Classes

        #endregion

        ///////////////////////////////////////////////////
        // Member Functions
        ///////////////////////////////////////////////////
        /// <summary>
        /// Generic constructor
        /// </summary>
        public Vehicle(VehInfo type, Arena arena)
        {	//Populate variables
            _type = type;
            _arena = arena;

            _childs = new List<Vehicle>();

            _state = new Helpers.ObjectState();
            _attackers = new List<Player>();

            _abstract = new VehicleAbstract(this);
        }

        /// <summary>
        /// Generic constructor
        /// </summary>
        public Vehicle(VehInfo type, Helpers.ObjectState state, Arena arena)
        {	//Populate variables
            _type = type;
            _arena = arena;

            _childs = new List<Vehicle>();

            _state = state;
            _attackers = new List<Player>();

            _abstract = new VehicleAbstract(this);
        }

        /// <summary>
        /// Initialize the state with the default health, energy, etc
        /// </summary>
        public void assignDefaultState()
        {
            _state.health = (short)(_type.Hitpoints == 0 ? 1 : _type.Hitpoints);
            _state.energy = (short)_type.EnergyMax;
        }

        /// <summary>
        /// Determines whether the vehicle is unoccupied and sets the flag if neccessary
        /// </summary>
        public void testForUnoccupied()
        {	//Are we unoccupied?
            if (_tickUnoccupied != 0 && _inhabitant == null)
            {	//Check children
                bool bUnoccupied = true;

                foreach (Vehicle child in _childs)
                    if (child._inhabitant != null)
                    {
                        bUnoccupied = false;
                        _tickUnoccupied = 0;
                    }

                if (bUnoccupied)
                    _tickUnoccupied = Environment.TickCount;
            }

            //Check parent
            if (_parent != null)
                _parent.testForUnoccupied();
        }

        /// <summary>
        /// Updates the state for any child vehicles if necessary
        /// </summary>
        public void propagateState()
        {
            foreach (Vehicle child in _childs)
            {
                var dep = child._type as VehInfo.Dependent;

                if (dep != null)
                {
                    //
                    // Force an angle lock, more work may be needed here, because
                    // we may need to keep track of a child's yaw as a separate value
                    // from the parent so that we can add the two of them when needed.
                    //
                    // For now we only care about what is called an "absolute constraint".
                    // This means that the child vehicle cannot rotate at all, so that it
                    // _always_ faces the exactly same angle of the parent vehicle.
                    //
                    // Later on, we will implement variable angle constraints as well.
                    //

                    var absoluteConstraint = dep.ChildAngleLength == 0
                        && dep.ChildAngleStart == 0
                        && dep.ChildRotateLeft == 0
                        && dep.ChildRotateRight == 0;

                    if (dep.ChildParentRelativeRotation == 1 || absoluteConstraint)
                    {
                        child._state.positionX = _state.positionX;
                        child._state.positionY = _state.positionY;
                        child._state.positionZ = _state.positionZ;

                        child._state.velocityX = _state.velocityX;
                        child._state.velocityY = _state.velocityY;
                        child._state.velocityZ = _state.velocityZ;

                        child._state.yaw = _state.yaw;
                        child._state.pitch = _state.pitch;
                    }
                }

                //If it's occupied, this isn't necessary
                if (child._inhabitant != null)
                {
                    continue;
                }

                child._state.positionX = _state.positionX;
                child._state.positionY = _state.positionY;
                child._state.positionZ = _state.positionZ;

                child._state.velocityX = _state.velocityX;
                child._state.velocityY = _state.velocityY;
                child._state.velocityZ = _state.velocityZ;

                //no changes
                child._state.yaw = _state.yaw;
            }
        }

        #region ILocatable functions
        public ushort getID() { return _id; }
        public Helpers.ObjectState getState() { return _state; }
        #endregion

        #region State
        /// <summary>
        /// Heals a vehicle with a specific item
        /// </summary>
        public void heal(Player from, ItemInfo.RepairItem item)
        {
            //New formula
            float percentage = (float)item.repairPercentage / 100;

            //For old formula, too lazy to switch out all item files.. dont judge!
            if (item.repairPercentage > 100)
                percentage = (float)item.repairPercentage / 1000;

            int repairAmount = item.repairAmount;

            //Occupied vehicle?
            if (this._inhabitant != null)
            {
                Helpers.Player_RouteItemUsed(this._inhabitant, from, this._id,
                (short)item.id, from._state.positionX, from._state.positionY, (byte)from._state.yaw);
            }
            //Unoccupied or Computer vehicle
            else
            {
                this._state.health = (short)Math.Min(this._type.Hitpoints, (int)(this._state.health + (percentage * this._state.health) + repairAmount));
              
                if (this is Computer)
                 (this as Computer)._sendUpdate = true;
            }
        }

        /// <summary>(2026-11-23) This vehicle's full health bar (bots: their spawn health can be above the class's).</summary>
        public virtual int FullHealth { get { return _type != null ? _type.Hitpoints : 0; } }

        /// <summary>(2026-11-23) Energy a recharge gives this vehicle (repairType 2); default none. Returns true if any was given.</summary>
        public virtual bool RestoreEnergy(int amount) { return false; }

        /// <summary>(2026-11-23) Is this vehicle's energy below full (bots with player-style energy)? Default: no.</summary>
        public virtual bool EnergyBelowFull { get { return false; } }

        /// <summary>
        /// (2026-11-23, owner: "Healing does not work on bots ... same with the healing turret") heals a bot (or any
        /// vehicle that is not a player) with a player heal item, the way the client heals a player: repairAmount plus
        /// repairPercentage tenths of a percent of the full bar (Area Heal 100 = 10 %, Stim Pack M 150 = 15 %); recharge
        /// items (repairType 2) give energy. Negative items (toxins) are skipped. Returns true if anything changed.
        /// </summary>
        public bool healAsPlayer(ItemInfo.RepairItem item)
        {
            if (item == null || IsDead || _state == null)
                return false;
            if (item.repairType == 2)
                return item.repairAmount > 0 && RestoreEnergy(item.repairAmount);
            int full = FullHealth;
            if (full <= 0 || _state.health <= 0 || _state.health >= full)
                return false;
            double gain = Math.Max(0, item.repairAmount) + Math.Max(0, item.repairPercentage) / 1000.0 * full;
            if (gain <= 0)
                return false;
            _state.health = (short)Math.Min(full, _state.health + Math.Max(1, (int)Math.Round(gain)));
            if (this is Computer)
                (this as Computer)._sendUpdate = true;
            return true;
        }

        /// <summary>
        /// Causes the vehicle to die
        /// </summary>
        public virtual void kill(Player killer)
        {
            kill(killer, 0);
        }

        /// <summary>
        /// Causes the vehicle to die
        /// </summary>
        public virtual void kill(Player killer, int weaponID)
        {	//Set our health to 0
            _state.health = 0;

            _tickDead = Environment.TickCount;

            //Notify the arena
            _arena.handleVehicleDeath(this, killer, _inhabitant);
        }

        /// <summary>
        /// The vehicle is being destroyed, clean up assets
        /// </summary>
        public void destroy(bool bRestoreBase)
        {	//Redirect
            destroy(bRestoreBase, true);
        }

        /// <summary>
        /// The vehicle is being destroyed, clean up assets
        /// </summary>
        public virtual void destroy(bool bRestoreBase, bool bRemove)
        {	//If we're already condemned, abort
            if (bCondemned)
                return;

            //If we have a player, kick him out
            playerLeave(bRestoreBase);
            // (2026-12-05, owner: "the zone crashed ... the vehicle dieing before the child") a bot sitting in this vehicle or
            // one of its seats leaves it first - as a player does (playerLeave) - never removed with someone still in it
            try
            {
                if (SeatedBot != null)
                    SeatedBot.SeatVehicle = null;
                foreach (Vehicle child in _childs)
                    if (child != null && child.SeatedBot != null)
                        child.SeatedBot.SeatVehicle = null;
            }
            catch (Exception ex) { Log.write(TLog.Warning, "Vehicle {0}: unseat before destroy: {1}", _id, ex.Message); }

            // Bot pop is maintained by Arena.lostBot / SyncBotsInArenaCount — do not
            // decrement a sticky counter here (condemn-before-destroy skipped this path).

            //Destroy all child vehicles too
            foreach (Vehicle child in _childs)
                child.destroy(bRestoreBase, bRemove);

            //Notify the arena of our destruction
            _arena.lostVehicle(this, bRemove);

            _attackers?.Clear();

            if (Destroyed != null)
                Destroyed(this);
        }
        #endregion

        #region Game State
        /// <summary>
        /// Called when a player is entering the vehicle
        /// </summary>
        public bool playerEnter(Player player)
        {	//If we have an inhabitant already this isn't going to happen
            if (_inhabitant != null)
            {
                Log.write(TLog.Warning, "Player {0} attempted to enter vehicle which already had an inhabitant.", player._alias);
                return false;
            }

            //We want to ignore new updates until we
            //have confirmation that the player has changed vehicle
            player._bIgnoreUpdates = true;

            //Free up the old vehicle
            if (player._occupiedVehicle != null)
                player._occupiedVehicle.playerLeave(false);

            //Set the inhabitants
            _inhabitant = player;
            player._baseVehicle._inhabitant = null;

            //We're now occupied
            player._occupiedVehicle = this;
            _tickUnoccupied = 0;

            //Transport-only vehicle (Eol: Dart Bike): the rider's own items are held back until he leaves it
            if (_type != null && ScriptArena.TransportOnlyVehicles.Contains(_type.Id))
                player.stashInventoryForTransport();

            //Disable our base vehicle and enable the new
            Helpers.Object_VehicleBind(_arena.Players, player._baseVehicle, null);
            Helpers.Object_VehicleBind(_arena.Players, this, player._baseVehicle,
                delegate ()
                {
                    player._bIgnoreUpdates = false;
                }
            );

            //Reset his movement timer
            player._lastMovement = Environment.TickCount;
            player._maxTimeCalled = false;

            return true;
        }

        /// <summary>
        /// Called when a player is exiting the vehicle
        /// </summary>
        public void playerLeave(bool bRestoreBase)
        {	//Do we even have an inhabitant?
            if (_inhabitant == null)
                return;

            if (bRestoreBase)
            {	//We want to ignore new updates until we
                //have confirmation that the player has changed vehicle
                Player exInhabitant = _inhabitant;
                exInhabitant._bIgnoreUpdates = true;

                _inhabitant._baseVehicle._inhabitant = _inhabitant;
                Helpers.Object_VehicleBind(_arena.Players, _inhabitant._baseVehicle, _inhabitant._baseVehicle,
                    delegate ()
                    {
                        exInhabitant._bIgnoreUpdates = false;
                    });
            }

            //Give back anything held while riding a transport-only vehicle
            _inhabitant.restoreTransportStash();

            //We're no longer inhabited
            _inhabitant._occupiedVehicle = null;
            _inhabitant = null;
            _tickUnoccupied = Environment.TickCount;

            testForUnoccupied();

            Helpers.Object_VehicleBind(_arena.Players, this, null);
        }

        /// <summary>
        /// Handles damage from explosions triggered nearby
        /// </summary>		
        public virtual void applyExplosion(Player attacker, int dmgX, int dmgY, ItemInfo.Projectile wep)
        {
            // (2026-12-02, Eol owner: a driver who moves to the gunner seat of a Harrier / Slick "becomes basically
            // invincible") a player's vehicle only takes damage on its driver's client, and the gunner seat itself
            // can't be hit - with nobody driving, nothing ever damaged it. Now the server does, until a driver is back.
            Team crew = CrewTeamWithoutDriver();
            // (2026-12-04, Eol owner: "PDBs being built everywhere without dieing") an emplacement with nobody in it (no
            // client counts damage on it either): the server damages it; its own team (the builder's) decides who can
            bool emptyEmplacement = crew == null && IsEmptyEmplacement();
            if (emptyEmplacement)
                crew = _team;
            if ((crew == null && !emptyEmplacement) || IsDead || wep == null)
                return;
            if (attacker != null && crew != null)
            {   // the vehicle has no team of its own: its gunners' team decides who can hurt it
                bool sameTeam = attacker._team == crew;
                if (wep.damageMode == 2 && sameTeam)
                    return;
                if ((wep.damageMode == 3 || wep.damageMode == 4) && !sameTeam)
                    return;
            }
            applyExplosionDamage(false, attacker, dmgX, dmgY, wep);
        }

        /// <summary>(2026-12-02) A player vehicle (not a bot or turret) that nobody drives while someone sits in one of
        /// its gunner seats: the gunner's team, else null. No client counts damage on it, so the server does.</summary>
        /// <summary>(2026-12-04) Vehicle types (by id) the server damages while nobody is in them at all - set by the zone
        /// script (Eol: the PDBs).</summary>
        public static readonly HashSet<int> DamagedWhenEmptyVehicles = new HashSet<int>();

        /// <summary>A player-built emplacement of a DamagedWhenEmptyVehicles type with no one in it or in any of its seats.</summary>
        public bool IsEmptyEmplacement()
        {
            if (_bBotVehicle || _parent != null || _inhabitant != null || this is Computer || _type == null
                || DamagedWhenEmptyVehicles.Count == 0 || !DamagedWhenEmptyVehicles.Contains(_type.Id))
                return false;
            if (_childs != null)
                foreach (Vehicle child in _childs)
                    if (child._inhabitant != null)
                        return false;
            return true;
        }

        public Team CrewTeamWithoutDriver()
        {
            if (_bBotVehicle || _parent != null || _inhabitant != null || _childs == null || this is Computer)
                return null;
            foreach (Vehicle child in _childs)
                if (child._inhabitant != null && child._inhabitant._team != null)
                    return child._inhabitant._team;
            return null;
        }

        /// <summary>
        /// Calculates how much damage the vehicle should receive from an explosion
        /// </summary>		
        public void applyExplosionDamage(bool bImpliedExplosion, Player attacker, int dmgX, int dmgY, ItemInfo.Projectile wep)
        {	//Quick check to make sure that the weapon is even damaging before we do math
            bool diag = wep != null && ExplosionDiagIds.Contains(wep.id);
            if (IsDamageImmune)
            {
                if (diag) ExplosionDiag(wep, "skipped: spawn-protected / damage immune");
                return;
            }
            // (2026-11-22) the stun radius counts too - a round whose stun reaches further than its damage (or has only a
            // stun) still stuns what it reaches
            int maxRadius = Math.Max(Helpers.getMaxBlastRadius(wep), wep.antiEffectsRadius);
            if (maxRadius == 0)
                return;

            //Will this weapon even harm us?
            if (attacker != null)
            {
                switch (wep.damageMode)
                {
                    case 2:			//Enemy
                        if (attacker._team == _team)
                        {
                            if (diag) ExplosionDiag(wep, "skipped: same team as the shooter (enemy-only weapon)");
                            return;
                        }
                        break;

                    case 3:			//Friendly but self
                        if (attacker._team != _team)
                            return;
                        break;

                    case 4:			//Friendly
                        if (attacker._team != _team)
                            return;
                        break;
                }
            }

            // (2026-11-23, owner: "all explosive / plasma damage etc should not do any damage through red physics ... people
            // walling bots from the other side and milking xp") a wall between the blast and this vehicle stops it all
            // (damage and stun)
            if (BlastBlockedByWall(dmgX, dmgY))
            {
                if (diag) ExplosionDiag(wep, "skipped: wall between the blast and it");
                return;
            }

            //Find the radius at which we were closest to the blast
            double radius = getImpliedRadius(dmgX, dmgY, maxRadius + _type.TriggerRadius);

            radius -= _type.TriggerRadius;
            if (radius < 1)
                radius = 1;

            //Calculate the damage for each type
            double fraction = 0;
            double grossDamage = 0;
            double netDamage = 0;

            if (radius <= wep.kineticDamageRadius)
            {
                fraction = 1 - radius / wep.kineticDamageRadius;
                grossDamage = (wep.kineticDamageInner - wep.kineticDamageOuter) * fraction + wep.kineticDamageOuter;
                netDamage += ApplyArmorChannel(grossDamage, _type.Armors[0], 0);
            }

            if (radius <= wep.explosiveDamageRadius)
            {
                fraction = 1 - radius / wep.explosiveDamageRadius;
                grossDamage = (wep.explosiveDamageInner - wep.explosiveDamageOuter) * fraction + wep.explosiveDamageOuter;
                netDamage += ApplyArmorChannel(grossDamage, _type.Armors[1], 1);
            }

            if (radius <= wep.electronicDamageRadius)
            {
                fraction = 1 - radius / wep.electronicDamageRadius;
                grossDamage = (wep.electronicDamageInner - wep.electronicDamageOuter) * fraction + wep.electronicDamageOuter;
                netDamage += ApplyArmorChannel(grossDamage, _type.Armors[2], 2);
            }

            if (radius <= wep.psionicDamageRadius)
            {
                fraction = 1 - radius / wep.psionicDamageRadius;
                grossDamage = (wep.psionicDamageInner - wep.psionicDamageOuter) * fraction + wep.psionicDamageOuter;
                netDamage += ApplyArmorChannel(grossDamage, _type.Armors[3], 3);
            }

            if (radius <= wep.bypassDamageRadius)
            {
                fraction = 1 - radius / wep.bypassDamageRadius;
                grossDamage = (wep.bypassDamageInner - wep.bypassDamageOuter) * fraction + wep.bypassDamageOuter;
                netDamage += ApplyArmorChannel(grossDamage, _type.Armors[4], 4);
            }

            if (radius <= wep.energyDamageRadius)
            {
                // (2026-11-17) energy damage: bots with player-style energy lose energy first, the rest is health
                // (OnEnergyHit); every other vehicle still ignores it, as before
                fraction = 1 - radius / wep.energyDamageRadius;
                grossDamage = (wep.energyDamageInner - wep.energyDamageOuter) * fraction + wep.energyDamageOuter;
                netDamage += OnEnergyHit(ApplyArmorChannel(grossDamage, _type.Armors[5], 5));
            }

            //anti effects (2026-11-23: a player-reported blast gets the lag allowance - the shooter sees the bot late)
            // (a player's round on a bot: the arena stuns only the bot it hit - ScriptArena.StunFromHitReport)
            if (radius <= wep.antiEffectsRadius && !(attacker != null && _bBotVehicle))
                ApplyAntiEffects(wep);

            if (diag)
                ExplosionDiag(wep, string.Format("blast {0},{1} reach {2:0} px (stun reach {3}): damage {4:0.0} hp, stun {5}, hp now {6}",
                    dmgX, dmgY, radius, wep.antiEffectsRadius, netDamage * DamageTakenPercent / 100.0 / 1000,
                    radius <= wep.antiEffectsRadius && HasAntiEffects(wep) ? (!(attacker != null && _bBotVehicle) ? "yes" : "via hit report") : "no",
                    _state.health - (netDamage > 0 ? (int)Math.Round(netDamage * DamageTakenPercent / 100.0 / 1000) : 0)));

            //Apply the damage
            if (netDamage > 0)
            {
                netDamage = netDamage * DamageTakenPercent / 100.0;
                _state.health -= (short)Math.Round((netDamage / 1000));
                if (attacker != null)
                    if (!_attackers.Contains(attacker))
                        _attackers.Add(attacker);
            }

            //Have we been killed?
            if (_state.health <= 0)
            {
                if (attacker != null)
                    kill(attacker, wep.id);
                else
                    kill(null, wep.id);
                _state.health = 0;
            }
        }

        /// <summary>(2026-11-30) Local diagnostics: weapon ids whose blasts are logged per vehicle they reach (server log,
        /// "[blast]"). Empty = off (live). The Eol script fills it only when a file explosion_diag.on sits next to the server.</summary>
        public static readonly HashSet<int> ExplosionDiagIds = new HashSet<int>();

        void ExplosionDiag(ItemInfo.Projectile wep, string what)
        {
            Log.write(TLog.Normal, "[blast] {0} (#{1}) on {2} '{3}' team {4} at {5},{6}: {7}", wep.name, wep.id,
                this is InfServer.Bots.Bot ? "bot" : (this is Computer ? "computer" : "vehicle"),
                _type != null ? _type.Name : "?", _team != null ? _team._name : "-", _state.positionX, _state.positionY, what);
        }

        /// <summary>(2026-11-23) Does this round stun (any anti effect)?</summary>
        public static bool HasAntiEffects(ItemInfo.Projectile wep)
        {
            return wep != null && (wep.antiEffectsFire > 0 || wep.antiEffectsRecharge > 0 || wep.antiEffectsRotate > 0 || wep.antiEffectsThrust > 0);
        }

        /// <summary>(2026-11-23) The round's stun on this vehicle, as a player gets it: no firing / no recharge / no turning /
        /// crawling for the listed times (10 ms units). A longer stun already running is kept.</summary>
        public void ApplyAntiEffects(ItemInfo.Projectile wep)
        {
            if (!HasAntiEffects(wep) || IsDamageImmune)
                return;
            int now = Environment.TickCount;
            if (wep.antiEffectsFire > 0) _tickAntiFire = Later(_tickAntiFire, now + wep.antiEffectsFire * 10, now);
            if (wep.antiEffectsRecharge > 0) _tickAntiRecharge = Later(_tickAntiRecharge, now + wep.antiEffectsRecharge * 10, now);
            if (wep.antiEffectsRotate > 0) _tickAntiRotate = Later(_tickAntiRotate, now + wep.antiEffectsRotate * 10, now);
            if (wep.antiEffectsThrust > 0) _tickAntiThrust = Later(_tickAntiThrust, now + wep.antiEffectsThrust * 10, now);
        }

        static int Later(int current, int candidate, int now)
        {
            int c = candidate == 0 ? 1 : candidate;
            return (current != 0 && current - now > 0 && current - c > 0) ? current : c;
        }

        /// <summary>Physics at least this tall is a wall for blasts (orange 64, purple 124, red 496 on Pioneer Station;
        /// green 16 / yellow 32 are low cover a blast goes over).</summary>
        public static int BlastWallMinHeight = 33;

        /// <summary>
        /// (2026-11-23) Is there a ground wall between the blast point and this vehicle? The blast's own tile and the
        /// vehicle's tile are not checked (a shell bursting against a wall reports a point on its face). Overhead
        /// physics (roofs / bridges that don't start at the ground) doesn't count.
        /// </summary>
        public bool BlastBlockedByWall(int dmgX, int dmgY)
        {
            if (_arena == null || _state == null)
                return false;
            LvlInfo level = _arena._server?._assets?.Level;
            if (level == null || level.PhysicsHigh == null || level.PhysicsLow == null)
                return false;
            if (dmgX < 0 || dmgY < 0 || dmgX / 16 >= _arena._levelWidth || dmgY / 16 >= _arena._levelHeight)
                return false;
            List<LvlInfo.Tile> tiles = Helpers.calcBresenhems(_arena, (short)dmgX, (short)dmgY, _state.positionX, _state.positionY);
            if (tiles == null)
                return false;
            for (int i = 1; i < tiles.Count - 1; i++)
            {
                LvlInfo.Tile t = tiles[i];
                if (!t.Blocked || t.Physics >= level.PhysicsHigh.Length || t.Physics >= level.PhysicsLow.Length)
                    continue;
                if (level.PhysicsLow[t.Physics] > 0)
                    continue;   // overhead
                if (level.PhysicsHigh[t.Physics] >= BlastWallMinHeight)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A projectile from a bot that hit this vehicle dead-on (local change 2026-11-13; bot-vs-bot shots are not
        /// hit-tested by any client). Full inner damage on every channel the weapon has, through this vehicle's armour -
        /// including direct-fire guns whose damage radius is 0, which <see cref="applyExplosionDamage"/> would ignore.
        /// </summary>
        public void applyBotHit(ItemInfo.Projectile wep)
        {
            if (wep == null || IsDead || _type == null || IsDamageImmune)
                return;
            // Real bullet damage (local fix 2026-11-14 - bots were one-shotting each other): a direct-fire round
            // (damage radius 0) does its listed damage; a splash round lands somewhere in its blast, not always
            // dead centre, so it does inner..outer by where it burst (the old code gave the full centre damage of
            // EVERY channel at once).
            double f = 0.35 + _botHitRng.NextDouble() * 0.65;   // 1 = dead centre
            // (2026-11-18, owner: "the stun from the medic should effect bots aswell") a bot's direct hit carries the
            // round's anti effects (stunner: no fire / no turning / crawl) like a player's
            // (2026-11-22, owner: stuns must work for everyone) any stun on the round - not only ones with a stun radius
            ApplyAntiEffects(wep);
            double net = 0;
            net += BotHitChannel(wep.kineticDamageInner, wep.kineticDamageOuter, wep.kineticDamageRadius, f, 0);
            net += BotHitChannel(wep.explosiveDamageInner, wep.explosiveDamageOuter, wep.explosiveDamageRadius, f, 1);
            net += BotHitChannel(wep.electronicDamageInner, wep.electronicDamageOuter, wep.electronicDamageRadius, f, 2);
            net += BotHitChannel(wep.psionicDamageInner, wep.psionicDamageOuter, wep.psionicDamageRadius, f, 3);
            net += BotHitChannel(wep.bypassDamageInner, wep.bypassDamageOuter, wep.bypassDamageRadius, f, 4);
            net += OnEnergyHit(BotHitChannel(wep.energyDamageInner, wep.energyDamageOuter, wep.energyDamageRadius, f, 5));

            if (net > 0)
                _state.health -= (short)Math.Max(1, Math.Round(net * DamageTakenPercent / 100.0 / 1000));
            if (_state.health <= 0)
            {
                kill(null, wep.id);
                _state.health = 0;
            }
        }

        static readonly Random _botHitRng = new Random();

        /// <summary>
        /// (2026-11-17) Energy damage that got through the armour (item units, 1000 = 1). Returns the part that still
        /// hurts health. Default: none (vehicles ignore energy damage, as before); bots with PlayerEnergy override it.
        /// </summary>
        protected virtual double OnEnergyHit(double netDamage) { return 0; }

        /// <summary>
        /// (2026-11-16) Share of the armour-reduced damage this vehicle really takes, in percent (100 = all of it).
        /// Eol bots use 67 = 50 % more armour.
        /// </summary>
        public int DamageTakenPercent = 100;

        /// <summary>(2026-11-17) Bounty shown next to this vehicle's name when it is routed as a player (bots); 0 = none.</summary>
        public int DisplayBounty;

        /// <summary>
        /// (2026-11-16) Takes no damage at all until this tick (0 = off): spawn protection, and bots walking through
        /// the safe dropship to the portal.
        /// </summary>
        public int DamageImmuneUntilTick;
        /// <summary>(2026-12-05) a bot sitting in this vehicle / seat (Bot.SeatVehicle) - taken out before the vehicle goes.</summary>
        public InfServer.Bots.Bot SeatedBot;

        public bool IsDamageImmune
        {
            get { return DamageImmuneUntilTick != 0 && Environment.TickCount - DamageImmuneUntilTick < 0; }
        }

        double BotHitChannel(int inner, int outer, int radius, double f, int channel)
        {
            if (inner <= 0 && outer <= 0)
                return 0;
            double gross = radius > 0 ? outer + (inner - outer) * f : Math.Max(inner, outer);
            return ApplyArmorChannel(gross, _type.Armors[channel], channel);
        }

        /// <summary>
        /// Determines how close the vehicle may have passed near the explosion in recent history
        /// </summary>
        private float getImpliedRadius(int posX, int posY, int radiusLimit)
        {	//Are we still?
            if (_state.velocityX == 0 && _state.velocityY == 0 && _state.velocityZ == 0)
            {	//Perform a simple calculation
                return (float)Helpers.distanceTo(posX, posY, _state.positionX, _state.positionY);
            }

            //Calculate the start and end of our velocity 'ray' (giving 400ms leeway)
            float rayStartX = _state.positionX - (((float)_state.velocityX) * (float)(400.0 / 10000.0));
            float rayStartY = _state.positionY - (((float)_state.velocityY) * (float)(400.0 / 10000.0));

            return distanceFromLineSegForPoint(posX, posY, rayStartX, rayStartY, _state.positionX, _state.positionY);
        }

        private float distanceFromLineSegForPoint(float x, float y, float x1, float y1, float x2, float y2)
        {
            float A = x - x1;
            float B = y - y1;
            float C = x2 - x1;
            float D = y2 - y1;

            float dot = A * C + B * D;
            float len_sq = C * C + D * D;
            float param = dot / len_sq;

            float xx, yy;

            if (param < 0)
            {
                xx = x1;
                yy = y1;
            }
            else if (param > 1)
            {
                xx = x2;
                yy = y2;
            }
            else
            {
                xx = x1 + param * C;
                yy = y1 + param * D;
            }

            return distance(x, y, xx, yy);
        }

        private float distance(float aX, float aY, float bX, float bY)
        {
            float dx = aX - bX;
            float dy = aY - bY;

            return (float)Math.Sqrt((dx * dx) + (dy * dy));
        }

        /// <summary>
        /// Extra utility armor for bots; default is none.
        /// </summary>
        protected virtual void GetUtilityArmorForChannel(int channel, out int ignore, out int percent)
        {
            ignore = 0;
            percent = 0;
        }

        /// <summary>
        /// Armour table to use instead of this vehicle's own (null = own). Local 2026-11-14: bots riding a personal
        /// vehicle (Deathboard / Shimmerboard / Drop Pack) - those pass all damage to the rider (100 % reduction),
        /// and a bot IS the vehicle, so it was invincible; it uses its rider class's armour instead.
        /// </summary>
        public VehInfo ArmorSource;

        protected double ApplyArmorChannel(double grossDamage, ArmorValues vehicleArmor, int channel)
        {
            if (ArmorSource != null && ArmorSource.Armors != null && channel >= 0 && channel < ArmorSource.Armors.Length)
                vehicleArmor = ArmorSource.Armors[channel];
            GetUtilityArmorForChannel(channel, out int utilIgnore, out int utilPercent);
            return BotUtilityEffects.ApplyArmorChannel(grossDamage, vehicleArmor, utilIgnore, utilPercent);
        }
        #endregion

        #region Helpers
        /// <summary>
        /// Updates the vehicle state with the arena
        /// </summary>
        public void update(bool bSelfOccupy)
        {	//Do it!
            if (!bSelfOccupy)
                Helpers.Object_VehicleBind(_arena.Players, this);
            else
                Helpers.Object_VehicleBind(_arena.Players, this, this);
        }
        #endregion
    }
}