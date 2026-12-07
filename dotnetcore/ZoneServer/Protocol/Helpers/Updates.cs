using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using InfServer.Network;
using InfServer.Game;
using InfServer.Bots;

using Assets;

namespace InfServer.Protocol
{	/// <summary>
	/// Provides a series of functions for easily serialization of packets
	/// </summary>
	public partial class Helpers
	{	///////////////////////////////////////////////////
		// Member Functions
		//////////////////////////////////////////////////
		/// <summary>
		/// Snapshot a live equip list so deferred packet serialization cannot race
		/// against Clear/Add on the source (bots sync utilities on another path).
		/// </summary>
		static List<ItemInfo.UtilityItem> SnapshotActiveUtilities(List<ItemInfo.UtilityItem> source)
		{
			if (source == null)
				return null;

			lock (source)
				return new List<ItemInfo.UtilityItem>(source);
		}

		static List<ushort> SnapshotActiveEquip(List<ushort> source)
		{
			if (source == null)
				return null;

			lock (source)
				return new List<ushort>(source);
		}

		/// <summary>
		/// Obtains a list of valid targets to route the update to
		/// </summary>
		static public List<Player> getRouteList(Arena arena, Helpers.ObjectState state, bool bWeapon, int weaponRouteRange, IEnumerable<Player> additionals, int oldPosX, int oldPosY)
		{	//Which range does it qualify for?
			int range = Arena.routeRange;

			//If the weapon has a route range, use it
			if (bWeapon && weaponRouteRange != 0)
				range = weaponRouteRange;
			else
			{
				if (bWeapon)
					range = Arena.routeWeaponRange;
				else if (state.updateNumber % Arena.routeRadarRangeFarFactor == 0)
					range = Arena.routeRadarRangeFar;
				else if (state.updateNumber % Arena.routeRadarRangeFactor == 0)
					range = Arena.routeRadarRange;
			}

			//Get the eligible players
			List<Player> audience = arena.getPlayersAndSpecInRange(state.positionX, state.positionY, range);

			if (additionals != null)
			{
				foreach (Player p in additionals)
					if (!audience.Contains(p))
						audience.Add(p);
			}

			//Is our old position far from our new? (warped?)
			if (Math.Sqrt(Math.Pow(state.positionX - oldPosX, 2) + Math.Pow(state.positionY - oldPosY, 2)) > Arena.routeRange)
			{	//We want our old audience to be notified too
				List<Player> extraAudience = arena.getPlayersAndSpecInRange(oldPosX, oldPosY, Arena.routeRadarRangeFar);
				foreach (Player p in extraAudience)
					if (!audience.Contains(p))
						audience.Add(p);
			}

			return audience;
		}

		/// <summary>
		/// Provides an easy means of routing computer vehicle update messages
		/// </summary>
		static public void Update_RouteComputer(Computer update)
		{	//Prepare the appropriate packets
			SC_PlayerTeamUpdate tu = new SC_PlayerTeamUpdate();

			tu.tickUpdate = Environment.TickCount;
			tu.player = null;
			tu.vehicle = update;
			tu.itemID = (short)(update._shouldFire ? update._primaryGun.id : -1);

            //We only route active utilities if we're not broken
            if (update._state.health > update._type.HitpointsRequiredToOperate)
                tu.activeUtilities = SnapshotActiveUtilities(update._activeEquip);

			//TODO: Should we use SC_PlayerUpdate for computers too?

			//Get the audience
			int weaponRouteRange = 0;
			if (update._primaryGun != null)
				update._primaryGun.getRouteRange(out weaponRouteRange);

			List<Player> audience = getRouteList(update._arena, update._state, update._shouldFire, weaponRouteRange, null, 
				update._state.positionX, update._state.positionY);

			if (update._shouldFire && update._primaryGun != null)
				update._arena?.NoteProjectileFired(update._team, update,
					update._state.positionX, update._state.positionY, update._state.yaw, update._primaryGun.id);

			//Send our updates..
			foreach (Player player in audience)
				player._client.send(tu);				

			// Disable fire
			update._shouldFire = false;
			update._sendUpdate = false;
		}

		/// <summary>
		/// (2026-11-15) Health stream for a computer (turret, HQ, vendor...): its state - no shot - to everyone within
		/// far radar range. The normal route only went to players close by at that moment, so anyone further away (or
		/// arriving later) kept a stale health bar until the turret happened to send again.
		/// </summary>
		static public void Update_RouteComputerHealth(Computer update)
		{
			if (update?._arena == null || update._state == null)
				return;
			SC_PlayerTeamUpdate tu = new SC_PlayerTeamUpdate();
			tu.tickUpdate = Environment.TickCount;
			tu.player = null;
			tu.vehicle = update;
			tu.itemID = -1;
			if (update._state.health > update._type.HitpointsRequiredToOperate)
				tu.activeUtilities = SnapshotActiveUtilities(update._activeEquip);
			foreach (Player player in update._arena.getPlayersAndSpecInRange(update._state.positionX, update._state.positionY, Arena.routeRadarRangeFar))
				player._client?.send(tu);
		}

		/// <summary>
		/// Provides an easy means of routing movement update messages between players
		/// </summary>
		static public void Update_RoutePlayer(Player update, CS_PlayerUpdate pkt, int updateTick, int oldPosX, int oldPosY)
		{	//Prepare the appropriate packets
			SC_PlayerTeamUpdate tu = new SC_PlayerTeamUpdate();

			tu.tickUpdate = updateTick;
			tu.player = update;
			tu.vehicle = update.ActiveVehicle;
			tu.itemID = pkt.itemID;
			
			tu.activeEquip = SnapshotActiveEquip(pkt.activeEquip);

			SC_PlayerUpdate up = new SC_PlayerUpdate();

			up.tickUpdate = updateTick;
			up.player = update;
			up.vehicle = update.ActiveVehicle;
			up.itemID = pkt.itemID;

			up.activeEquip = SnapshotActiveEquip(pkt.activeEquip);

            //Get the routing audience

            bool itemUpdate = false;
            bool itemRouteFriendly = false;
            int weaponRouteRange = 0;

            if (pkt.itemID != 0)
            {
                itemUpdate = true;
                ItemInfo item = _server._assets.getItemByID(pkt.itemID);
                if (item != null)
                {
                    itemRouteFriendly = item.routeFriendly;
                    item.getRouteRange(out weaponRouteRange);
                }
                else
                {
                    Log.write(TLog.Warning, "Update_RoutePlayer(): item is null");
                }
            }

			List<Player> audience = getRouteList(update._arena, update._state, itemUpdate, weaponRouteRange, update._spectators, oldPosX, oldPosY);

			//Send our updates..
			foreach (Player player in audience)
			{	//Don't send duplicates
				if (player == update)
					continue;

                //Are we updating an item?
                if (itemUpdate)
                {
                    //Route friendly?
                    if (itemRouteFriendly)
                    {
                        //Route only to teammates.
                        if (player._team == update._team)
                            player._client.send(tu);
                        continue;
                    }
                }
                
				if (player.IsSpectator || player._team == update._team)
					player._client.send(tu);
				else
					player._client.send(up);
			}
		}

		/// <summary>
		/// Soft player-mimic: bots egress like real players —
		/// same updateTick formula, getRouteList audience, SC_PlayerEnter+Vehicles create,
		/// and SC_PlayerUpdate with bBot=false / wirePlayerId = bot id.
		/// </summary>
		static public void Update_RouteBot(Bot update)
		{
			if (update?._arena == null || update._state == null)
				return;

			int updateTick = update.AdvancePlayerStyleUpdateTick();
			update.PreparePlayerMimicWireVelocity();

			int oldPosX = update._hasPlayerRoutePos ? update._lastPlayerRoutePosX : update._state.positionX;
			int oldPosY = update._hasPlayerRoutePos ? update._lastPlayerRoutePosY : update._state.positionY;

			bool itemUpdate = update._itemUseID != 0;
			int weaponRouteRange = 0;
			if (itemUpdate && _server?._assets != null)
			{
				ItemInfo item = _server._assets.getItemByID(update._itemUseID);
				if (item != null)
					item.getRouteRange(out weaponRouteRange);
				update._arena.NoteProjectileFired(update._team, update,
					update._state.positionX, update._state.positionY, update._state.yaw, update._itemUseID);
			}

			// Same audience rules as Update_RoutePlayer (incl. radar factor ticks).
            List<Player> audience = getRouteList(
				update._arena, update._state, itemUpdate, weaponRouteRange,
				update._spectators, oldPosX, oldPosY);

			RouteBotAsPlayerToAudience(update, audience, updateTick);

			// (2026-12-07 test) the bot's pose as clients get it, in the same format as a player's (KnockbackDiag), when a
			// player is within 700 px - to compare a bot's movement with a real player's
			if (InfServer.Bots.KnockbackDiag.On && audience != null)
				foreach (Player near in audience)
					if (near != null && !near.IsSpectator && near._state != null
						&& Math.Abs(near._state.positionX - update._state.positionX) < 700 && Math.Abs(near._state.positionY - update._state.positionY) < 700)
					{
						InfServer.Bots.KnockbackDiag.Write(string.Format("Q {0}#{1} t={2} pos={3},{4} vel={5},{6} dir={7} yaw={8} item={9} veh={10}",
							update._alias, update._id, Environment.TickCount / 10, update._state.positionX, update._state.positionY,
							update._state.velocityX, update._state.velocityY, (ushort)update._state.direction, update._state.yaw, update._itemUseID, update._type.Id));
						break;
					}

			update._lastPlayerRoutePosX = update._state.positionX;
			update._lastPlayerRoutePosY = update._state.positionY;
			update._hasPlayerRoutePos = true;
			update._tickLastPlayerRoute = Environment.TickCount;
			update._lastRoutedHealth = update._state.health;
			update._wireVelOverride = false;
		}

		/// <summary>
		/// Ensure each observer has PlayerEnter + Vehicles (human base-vehicle layout),
		/// then send player-style pose packets (never bBot).
		/// </summary>
		/// <summary>How long after firing a bot's cloak / stealth stays off (a player's breaks the same way).</summary>
		public const int BotCloakBreakMs = 3000;

		/// <summary>The active utilities to send for a bot (null = none); cloak / stealth ones left out while it's firing.</summary>
		static List<ItemInfo.UtilityItem> BotWireUtilities(Bot b)
		{
			List<ItemInfo.UtilityItem> src = b?._activeEquip;
			if (src == null)
				return null;
			List<ItemInfo.UtilityItem> snap;
			lock (src)
				snap = new List<ItemInfo.UtilityItem>(src);
			if (snap.Count == 0)
				return null;
			if (!b.KeepCloakOn && b.LastShotTick != 0 && Environment.TickCount - b.LastShotTick < BotCloakBreakMs)
				snap.RemoveAll(u => u != null && (u.cloakDistance > 0 || u.stealthDistance > 0));
			return snap.Count > 0 ? snap : null;
		}

		static void RouteBotAsPlayerToAudience(Bot update, List<Player> audience, int updateTick)
		{
			if (audience == null || audience.Count == 0)
				return;

			if (string.IsNullOrEmpty(update._alias))
				update._alias = "Bot " + update._id;

			if (update.SeatVehicle != null)
			{	// (2026-12-05) a gunner in a turret seat: routed like a player gunner
				RouteSeatedBot(update, audience, updateTick);
				return;
			}

			short itemID = (short)update._itemUseID;
			// (2026-11-17, owner: cloaked Infiltrators / Black Ops / SciOps) the bot's switched-on utilities go out like a
			// player's, so clients apply cloak / stealth / shimmer; a bot that fired in the last 3 s is out of stealth
			List<ItemInfo.UtilityItem> wireUtils = BotWireUtilities(update);
			bool onNamelist = Arena.ShouldBotAppearOnNamelist(update);
			bool alreadyNamelist = update._arena != null
				&& update._arena.IsBotNamelistAdvertised(update._id);

			// Corpse after MaxDeaths (or otherwise off-roster) must not re-SC_PlayerEnter.
			if (!onNamelist && alreadyNamelist && update._arena != null)
			{
				update._arena.RemoveBotFromNamelist(update);
				alreadyNamelist = false;
			}

			for (int i = 0; i < audience.Count; i++)
			{
				Player player = audience[i];
				if (player?._client == null)
					continue;

				if (!update.IsClientAwareOfBot(player))
				{
					// Soft-mimic: never send Vehicles without a prior PlayerEnter — empty / hull-only
					// state is a known client crash. Off-roster corpses must not invent a new entity.
					if (!onNamelist)
						continue;

					update._arena?.EnsureRealBotAlias(update);   // (2026-11-19) back on the list: a real name, not "Bot <id>"
					if (string.IsNullOrEmpty(update._alias))
						update._alias = "Bot " + update._id;

					// After death, the client still has the namelist row but dropped the car body.
					// Re-send Vehicles only — Leave/Enter reprints "Player entered" and can desync.
					bool known = update._arena != null
						&& update._arena.IsBotNamelistKnownBy(player, update._id);
					// (2026-11-15, "bots spec out and come back in, spams entering") a client that already has the
					// bot on its list only needs the hull again (after a respawn, or coming back in range) - the old
					// Leave + Enter here showed the bot leaving and re-entering the zone every time.
					if (!known)
						update._arena?.SendBotNamelistEntryTo(player, update, leaveFirst: false);

					SC_Vehicles vehicles = new SC_Vehicles();
					vehicles.singleUpdate = update;
					if (player._client.sendReliable(vehicles))
						update.MarkClientAwareOfBot(player);
				}

				// Off-roster corpses: no player-wire pose (that recreates the namelist entity).
				if (!onNamelist)
					continue;

				if (player.IsSpectator || player._team == update._team)
				{
					SC_PlayerTeamUpdate tu = new SC_PlayerTeamUpdate
					{
						tickUpdate = updateTick,
						player = null,
						vehicle = update,
						itemID = itemID,
						activeUtilities = wireUtils,
						activeEquip = null,
						bBot = false,
						wirePlayerId = update._id
					};
					// (2026-11-17, owner) the bot's own team sees its real health; enemies and spectators still a full bar
					tu.CaptureBotPose(update, teamHealth: !player.IsSpectator && player._team == update._team);
					player._client.send(tu);
				}
				else
				{
					SC_PlayerUpdate up = new SC_PlayerUpdate
					{
						tickUpdate = updateTick,
						player = null,
						vehicle = update,
						itemID = itemID,
						activeUtilities = wireUtils,
						activeEquip = null,
						bBot = false,
						wirePlayerId = update._id
					};
					up.CaptureBotPose(update);
					player._client.send(up);
				}
			}

			// LogBotWirePoseThrottled(update, updateTick);
		}

		/// <summary>
		/// (2026-12-05, owner: "when the gunner is aiming and shooting the actual turret moves") a gunner bot in a turret seat
		/// (Bot.SeatVehicle, a Dependent child of a bot hull). Each client gets exactly what it gets for a player gunner:
		///   1. the gunner on the player list and its own body (as for any bot), only once the client has the hull + turret;
		///   2. SC_BindVehicle: its body bound away, then the turret bound to it (Vehicle.playerEnter's two packets) - again
		///      whenever the hull or the gunner was re-sent to that client;
		///   3. its pose as the turret's (SC_PlayerUpdate on the Dependent): the turret's yaw is the gunner's aim, and a shot
		///      (itemID) leaves the turret.
		/// </summary>
		static void RouteSeatedBot(Bot update, List<Player> audience, int updateTick)
		{
			Vehicle seat = update.SeatVehicle;
			bool driving = seat._type != null && seat._type.Type == VehInfo.Types.Car;
			// (2026-12-05) the vehicle the seat belongs to: a turret's parent (a bot hull - the Harrier - or a normal vehicle),
			// or the driving seat itself (a normal, engine-made vehicle the bot drives - the tanks)
			Vehicle hullVeh = driving ? seat : seat._parent;
			Bot hullBot = hullVeh as Bot;
			if (hullVeh == null || hullVeh.IsDead || hullVeh.bCondemned || seat.IsDead || seat.bCondemned || hullVeh._state == null)
				return;
			if (!Arena.ShouldBotAppearOnNamelist(update))
				return;

			if (driving)
			{	// the vehicle goes where its driver goes, as with a player driving it
				seat._state.positionX = update._state.positionX;
				seat._state.positionY = update._state.positionY;
				seat._state.positionZ = update._state.positionZ;
				seat._state.velocityX = update._wireVelOverride ? update._wireVelX : update._state.velocityX;
				seat._state.velocityY = update._wireVelOverride ? update._wireVelY : update._state.velocityY;
				seat._state.velocityZ = update._state.velocityZ;
				seat._state.yaw = update._state.yaw;
				seat._state.direction = (Helpers.ObjectState.Direction)Helpers.ObjectState.EnsureBotWireDirection((ushort)update._state.direction, seat._state.velocityX, seat._state.velocityY, update._state.yaw);
				seat._state.unk1 = update._state.unk1;
				seat._state.health = update._state.health;
			}
			else
			{	// the turret's pose: on the hull (where the gunner rides - a tank's driver bot, always current), facing the gunner's aim
				Helpers.ObjectState hs = (update.RideOn != null && update.RideOn._state != null) ? update.RideOn._state : hullVeh._state;
				seat._state.positionX = hs.positionX;
				seat._state.positionY = hs.positionY;
				seat._state.positionZ = hs.positionZ;
				seat._state.velocityX = hs.velocityX;
				seat._state.velocityY = hs.velocityY;
				seat._state.velocityZ = hs.velocityZ;
				seat._state.yaw = update.SeatYaw;   // (2026-12-05: the smoothed turret yaw - nothing else can bump it)
				seat._state.pitch = update.SeatPitch;   // (2026-12-05: the turret's elevation - a lobbed gun's range)
			}
			seat.DisplayBounty = update.DisplayBounty;
			short itemID = (short)update._itemUseID;

			for (int i = 0; i < audience.Count; i++)
			{
				Player player = audience[i];
				if (player?._client == null)
					continue;
				if (hullBot != null && !hullBot.IsClientAwareOfBot(player))
					continue;   // (no hull / turret on this client yet: never a seat it doesn't know; a normal vehicle every client has)

				if (!update.IsClientAwareOfBot(player))
				{
					update._arena?.EnsureRealBotAlias(update);
					if (string.IsNullOrEmpty(update._alias))
						update._alias = "Bot " + update._id;
					bool known = update._arena != null && update._arena.IsBotNamelistKnownBy(player, update._id);
					if (!known)
						update._arena?.SendBotNamelistEntryTo(player, update, leaveFirst: false);
					if (!driving)
					{	// (a driver's body is never sent: PlayerEnter makes it on the client, as for a player)
						SC_Vehicles vehicles = new SC_Vehicles();
						vehicles.singleUpdate = update;
						if (!player._client.sendReliable(vehicles))
							continue;
					}
					update.MarkClientAwareOfBot(player);
				}

				long key = ((long)(hullBot != null ? hullBot.AwareSerialFor(player) : 0) << 32) | (uint)update.AwareSerialFor(player);
				if (!update.SeatBoundAt(player, key))
				{
					Player[] one = { player };
					Object_VehicleBind(one, update, null);   // its own body out of sight
					Object_VehicleBind(one, seat, update);   // and into the turret
					update.NoteSeatBound(player, key);
				}

				if (player.IsSpectator || player._team == update._team)
				{
					SC_PlayerTeamUpdate tu = new SC_PlayerTeamUpdate
					{
						tickUpdate = updateTick,
						player = null,
						vehicle = seat,
						itemID = itemID,
						activeUtilities = null,
						activeEquip = null,
						bBot = false,
						wirePlayerId = update._id
					};
					player._client.send(tu);
				}
				else
				{
					SC_PlayerUpdate up = new SC_PlayerUpdate
					{
						tickUpdate = updateTick,
						player = null,
						vehicle = seat,
						itemID = itemID,
						activeUtilities = null,
						activeEquip = null,
						bBot = false,
						wirePlayerId = update._id
					};
					player._client.send(up);
				}
			}
		}

		// Debug (disabled) — BotWire pose logging helpers.
		// static int _tickLastBotWirePoseLog;
		// static ushort _lastBotWirePoseLogId;

		static void LogBotWirePoseThrottled(Bot update, int tickUpdate)
		{
			// Debug (disabled) — restore call site + fields above to re-enable.
			/*
			if (update?._state == null)
				return;

			int now = Environment.TickCount;
			bool moving = Math.Abs(update._state.velocityX) > 2 || Math.Abs(update._state.velocityY) > 2;
			if (!moving && now - _tickLastBotWirePoseLog < 5000)
				return;
			if (now - _tickLastBotWirePoseLog < 2000)
				return;

			_tickLastBotWirePoseLog = now;
			_lastBotWirePoseLogId = update._id;
			short vx = update._wireVelOverride ? update._wireVelX : update._state.velocityX;
			short vy = update._wireVelOverride ? update._wireVelY : update._state.velocityY;
			Log.write(TLog.Normal,
				"[BotWire] id={0} style=playerMimic tickMs={1} vx={2} vy={3} dir={4} yaw={5} item={6} synVel={7}",
				update._id,
				tickUpdate & 0xFFFF,
				vx,
				vy,
				(ushort)update._state.direction,
				update._state.yaw,
				update._itemUseID,
				update._wireVelOverride ? 1 : 0);
			*/
		}
	}
}
