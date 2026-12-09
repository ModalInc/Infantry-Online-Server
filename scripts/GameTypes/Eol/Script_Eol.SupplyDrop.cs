using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-09, owner: "there is a supply drop type thing that happens random places on the map that makes sense, maybe
    /// its like a crate or something you can kill that has i.e 1000hp. and it drops 30k total credits, 2 energizers lage, and
    /// 2 stimpack large. and there is bots in Mechs that defend it. maybe like 4 of them. the message Reads there has been a
    /// supply drop at X ... have these guys as 2 infantry, 2 marines")
    ///
    /// Every SupplyDropMinGapMs-SupplyDropMaxGapMs a Supply Drop crate (veh 846: 1000 HP, the o_crates BigCrate art) lands on
    /// open ground somewhere in the open sectors, with four ExoSuit mechs (veh 430) round it on the bot-only "Supply Guard"
    /// team. The mechs use the squads' "@ home" guard brain (Bots/RoamingAttacker/Elite.cs): they hold round the crate and
    /// fight anything that comes within its guard leash. A mech destroyed: its pilot climbs out on the spot as an Infantry
    /// (two of them) or a Marine (the other two), same name, and fights on guarding the crate; a pilot killed is gone.
    /// The crate broken open drops 3 x Credit - 10,000, 2 Large Energizers and 2 Large Stim Packs where it stood. Nobody opens
    /// it within SupplyDropLifeMs: it is flown out (crate and guards gone). Guards left after it's opened stay round the spot
    /// for SupplyGuardLingerMs, then leave.
    /// </summary>
    public partial class Script_Eol
    {
        public const bool SupplyDropEnabled = true;
        public const string SupplyGuardTeamName = "Supply Guard";
        public Team botTeamSupply;

        const int VehSupplyDrop = 846;
        const int VehExoSuit = 430;
        const int ItmExoMg = 1393, ItmExoLaw = 1438, ItmExoIncinerator = 1443;

        const int SupplyDropFirstMs = 5 * 60000;        // the first drop: 5 min after the zone has players
        const int SupplyDropMinGapMs = 15 * 60000;      // then 15-25 min after the last one ended
        const int SupplyDropMaxGapMs = 25 * 60000;
        const int SupplyDropLifeMs = 20 * 60000;        // not opened in 20 min: flown out
        const int SupplyGuardLingerMs = 60000;          // guards left after it's opened: a minute round the spot

        /// <summary>The four guards: two Infantry, two Marines - each in an ExoSuit.</summary>
        static readonly int[] SupplyGuardClasses = { ClsInfantry, ClsInfantry, ClsMarine, ClsMarine };
        static readonly string[] SupplyGuardNames = { "Kovac", "Reyes", "Hollis", "Brandt", "Okafor", "Lindqvist", "Marsh",
            "Tanaka", "Duvall", "Petrov", "Shaw", "Ibarra", "Kessler", "Vance", "Moreau", "Novak", "Quinn", "Ruiz", "Strand", "Volkov" };

        sealed class SupplyGuard { public Bots.Bot Bot; public int Cls; public bool OnFoot; }
        sealed class PendingSupplyPilot { public short X, Y; public int Cls; public Bots.Bot Mech; }

        Vehicle _supplyCrate;
        Helpers.ObjectState _supplySpot;
        int _supplyNextTick, _supplyCrateTick, _supplyOpenedTick;
        readonly List<SupplyGuard> _supplyGuards = new List<SupplyGuard>();
        readonly List<PendingSupplyPilot> _supplyPilots = new List<PendingSupplyPilot>();
        int _tickSupplyPoll;

        void CreateSupplyGuardTeam()
        {
            botTeamSupply = CreateAndRegisterBotTeam(SupplyGuardTeamName);
        }

        public bool IsSupplyGuardTeam(Team t) { return t != null && SupplyDropEnabled && t == botTeamSupply; }

        /// <summary>The spot the Supply Guard holds (SquadDefendPoint): the crate, then where it stood while they linger.</summary>
        public Helpers.ObjectState SupplyGuardPoint(Team t)
        {
            if (!IsSupplyGuardTeam(t) || _supplySpot == null)
                return null;
            return new Helpers.ObjectState { positionX = _supplySpot.positionX, positionY = _supplySpot.positionY };
        }

        /// <summary>(2026-12-09, owner: "if your shooting from a far the mech being hit goes to you to stop that and then goes
        /// back to hte crate") a guard hit by someone goes after him - its guard spot is the shooter - for SupplyChaseMs after
        /// the last hit, as long as he's within SupplyChaseRadius of the crate and alive; then back to the crate.</summary>
        public Helpers.ObjectState SupplyGuardChaseSpot(Bots.Bot b, int now)
        {
            if (b == null || !IsSupplyGuardTeam(b._team) || _supplySpot == null)
                return null;
            if (b.LastHurtBy != null && now - b.LastHurtTick < 1500)
            {
                Helpers.ObjectState att = HurtByState(b);
                object who = b.LastHurtBy;
                Team wt = who is InfServer.Game.Player wp ? wp._team : who is Vehicle wv ? wv._team : null;
                if (att != null && wt != b._team && Helpers.distanceTo(att, _supplySpot) <= SupplyChaseRadius)
                    _supplyChase[b] = new KeyValuePair<object, int>(who, now + SupplyChaseMs);
            }
            KeyValuePair<object, int> c;
            if (!_supplyChase.TryGetValue(b, out c))
                return null;
            Helpers.ObjectState at = c.Key is InfServer.Game.Player p ? (p.IsDead || p.IsSpectator ? null : p._state)
                : c.Key is Vehicle v ? (v.IsDead || v.bCondemned ? null : v._state) : null;
            if (now - c.Value >= 0 || at == null || Helpers.distanceTo(at, _supplySpot) > SupplyChaseRadius)
            {
                _supplyChase.Remove(b);
                return null;   // (back to the crate)
            }
            return new Helpers.ObjectState { positionX = at.positionX, positionY = at.positionY };
        }
        readonly Dictionary<Bots.Bot, KeyValuePair<object, int>> _supplyChase = new Dictionary<Bots.Bot, KeyValuePair<object, int>>();
        const int SupplyChaseMs = 15000, SupplyChaseRadius = 3000;

        public bool IsSupplyCrate(Vehicle v) { return v != null && v._type != null && v._type.Id == VehSupplyDrop; }

        void PollSupplyDrop(int now)
        {
            if (!SupplyDropEnabled || _arena == null || botTeamSupply == null)
                return;
            if (now - _tickSupplyPoll < 500)
                return;
            _tickSupplyPoll = now;
            PollSupplyPilots(now);

            if (!_arena._bGameRunning || !EolHasArenaPresence())
            {   // (nobody here: no drop; the timer starts again when people come back)
                if (_supplyCrate == null && _supplySpot == null)
                    _supplyNextTick = 0;
                return;
            }
            if (_supplyCrate == null && _supplySpot == null)
            {
                if (_supplyNextTick == 0)
                    _supplyNextTick = NonZeroTick(now + SupplyDropFirstMs);
                if (now - _supplyNextTick >= 0)
                    StartSupplyDrop(now);
                return;
            }

            _supplyGuards.RemoveAll(g => g.Bot == null || g.Bot.bCondemned || (g.Bot.IsDead && !_supplyPilots.Exists(p => p.Mech == g.Bot)));

            if (_supplyCrate != null)
            {
                if (_supplyCrate.IsDead || _supplyCrate.bCondemned)
                {   // (gone without our death hook - treat as opened)
                    _supplyCrate = null;
                    _supplyOpenedTick = NonZeroTick(now);
                }
                else if (now - _supplyCrateTick >= SupplyDropLifeMs)
                {
                    _arena.sendArenaMessage("&The supply drop at " + Helpers.posToLetterCoord(_supplySpot.positionX, _supplySpot.positionY)
                        + " was flown out - nobody broke it open.");
                    EndSupplyDrop(now, removeCrate: true);
                    return;
                }
            }
            // opened: the guards that are left hold the spot a minute, then go
            if (_supplyCrate == null && _supplyOpenedTick != 0
                && (now - _supplyOpenedTick >= SupplyGuardLingerMs || (_supplyGuards.Count == 0 && _supplyPilots.Count == 0)))
                EndSupplyDrop(now, removeCrate: false);
        }

        /// <summary>*supplydrop [here] (moderators): a drop now (any old one ends) - "here" lands it beside you (for testing).</summary>
        bool TrySupplyDropCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (cmd != "supplydrop")
                return false;
            if (!IsEolModerator(player))
            {
                player.sendMessage(-1, "Moderators only.");
                return true;
            }
            int now = Environment.TickCount;
            if (_supplyCrate != null || _supplySpot != null)
                EndSupplyDrop(now, removeCrate: true);
            Helpers.ObjectState here = null;
            if ((payload ?? "").Trim().Equals("here", StringComparison.OrdinalIgnoreCase) && player._state != null)
                here = findOpenWarpBot(_arena, player._state.positionX, (short)(player._state.positionY - 250), 200);
            StartSupplyDrop(now, here);
            player.sendMessage(0, _supplySpot != null ? "Supply drop started." : "No supply drop - no open spot found (see the log).");
            return true;
        }

        void StartSupplyDrop(int now, Helpers.ObjectState forcedSite = null)
        {
            VehInfo crateInfo = _arena._server._assets.getVehicleByID(VehSupplyDrop);
            if (crateInfo == null || !(_arena._server._assets.getVehicleByID(VehExoSuit) is VehInfo.Car))
            {
                Log.write(TLog.Warning, "[Eol] Supply drop: veh {0} / {1} missing - off.", VehSupplyDrop, VehExoSuit);
                _supplyNextTick = NonZeroTick(now + SupplyDropMaxGapMs);
                return;
            }
            Helpers.ObjectState site = forcedSite ?? PickSupplyDropSite();
            if (site == null)
            {
                _supplyNextTick = NonZeroTick(now + 60000);
                return;
            }
            Vehicle crate = _arena.newVehicle(crateInfo, botTeamSupply, null, site);
            if (crate == null)
            {
                _supplyNextTick = NonZeroTick(now + 60000);
                return;
            }
            _supplyCrate = crate;
            _supplySpot = new Helpers.ObjectState { positionX = site.positionX, positionY = site.positionY };
            _supplyCrateTick = now;
            _supplyOpenedTick = 0;
            _supplyGuards.Clear();
            _supplyPilots.Clear();
            int made = 0;
            for (int i = 0; i < SupplyGuardClasses.Length; i++)
            {
                double a = i * Math.PI / 2 + Math.PI / 4;
                short gx = (short)(site.positionX + Math.Cos(a) * 140), gy = (short)(site.positionY + Math.Sin(a) * 140);
                Helpers.ObjectState at = findOpenWarpBot(_arena, gx, gy, 120) ?? findOpenWarpBot(_arena, site.positionX, site.positionY, 240);
                if (at != null && SpawnSupplyMech(SupplyGuardClasses[i], at, now))
                    made++;
            }
            string where = Helpers.posToLetterCoord(site.positionX, site.positionY);
            _arena.sendArenaMessage("&There has been a supply drop at " + where + "! Break the crate open for 30,000 credits, Large Energizers and Large Stim Packs - "
                + made + " mechs guard it.", _config.flag.victoryWarningBong);
            Log.write(TLog.Normal, "[Eol] Supply drop at {0} ({1},{2}), {3} mechs.", where, site.positionX, site.positionY, made);
        }

        /// <summary>Open ground in an open sector: clear of walls, outdoors, connected, away from HQs and the new player zone.</summary>
        Helpers.ObjectState PickSupplyDropSite()
        {
            int w = _arena._levelWidth * 16, h = _arena._levelHeight * 16;
            for (int attempt = 0; attempt < 600; attempt++)
            {
                short x = (short)(200 + _arena._rand.Next(Math.Max(1, w - 400)));
                short y = (short)(200 + _arena._rand.Next(Math.Max(1, h - 400)));
                if (!InPlayArea(x, y, 300) || NearNewPlayerBuffer(x, y) || IsIndoors(x, y) || NearKothArena(x, y, 400))
                    continue;
                if (!BossGroundClear(x, y, attempt < 400 ? 96 : 64))
                    continue;
                if (!IsOpenConnectedGround(x, y))
                    continue;
                List<Vehicle> near = _arena.getVehiclesInRange(x, y, 1200, v => v != null && v._type != null && !v.IsDead
                    && (IsHqVehId(v._type.Id) || IsSwarmNest(v)));
                if (near != null && near.Count > 0)
                    continue;
                return new Helpers.ObjectState { positionX = x, positionY = y };
            }
            Log.write(TLog.Warning, "[Eol] Supply drop: no open spot found - trying again in a minute.");
            return null;
        }

        string PickSupplyGuardName(int cls)
        {
            HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Bots.Bot b in _arena.ActiveBots)
                if (b != null && b._alias != null) taken.Add(b._alias);
            foreach (InfServer.Game.Player p in _arena.Players)
                if (p != null && p._alias != null) taken.Add(p._alias);
            string rank = cls == ClsMarine ? "Marine " : "Pvt. ";
            int start = _arena._rand.Next(SupplyGuardNames.Length);
            for (int i = 0; i < SupplyGuardNames.Length; i++)
            {
                string n = rank + SupplyGuardNames[(start + i) % SupplyGuardNames.Length];
                if (!taken.Contains(n))
                    return n;
            }
            return rank + (100 + _arena._rand.Next(900));
        }

        /// <summary>A guard in its ExoSuit: the suit's guns (MGs far, Incinerator close, the LAW as its extra); "Pvt." = an Infantry pilot, "Marine" = a Marine.</summary>
        bool SpawnSupplyMech(int cls, Helpers.ObjectState at, int now)
        {
            if (!CanSpawnBotOnTeam(botTeamSupply))
                return false;
            _arena.NextBotAlias = PickSupplyGuardName(cls);
            RoamingAttacker m = _arena.newBot(typeof(RoamingAttacker), (ushort)VehExoSuit, botTeamSupply, null, at, this, null) as RoamingAttacker;
            _arena.NextBotAlias = null;
            if (m == null)
                return false;
            EquipCloseFar(m, ItmExoIncinerator, ItmExoMg);
            ItemInfo law = Itm(ItmExoLaw);
            WeaponController wl = new WeaponController(m._state, new WeaponController.WeaponSettings());
            if (law != null && wl.equip(law)) { wl.Owner = m; EolBotBrain.SetMiscWeapon(m, wl); }
            m.SkillModeOverride = "veteran";
            m.ShowHealthToAll = true;   // (the mech's real HP on its label, like a player's vehicle)
            m.bRespawn = false;         // (destroyed: the pilot climbs out - OnSupplyMechLost)
            m.DamageImmuneUntilTick = NonZeroTick(now + 1500);
            if (_bots == null)
                _bots = new List<Bots.Bot>();
            _bots.Add(m);
            _supplyGuards.Add(new SupplyGuard { Bot = m, Cls = cls });
            return true;
        }

        /// <summary>Bot.Death: a guard's mech destroyed - its pilot gets out on the spot (next poll). True = it was a mech
        /// (no kill reward for the suit, as the other vehicle bots).</summary>
        bool OnSupplyMechLost(Bots.Bot dead)
        {
            if (dead == null || dead._state == null || !IsSupplyGuardTeam(dead._team))
                return false;
            SupplyGuard g = _supplyGuards.Find(x => x.Bot == dead);
            if (g == null || g.OnFoot)
                return false;
            _supplyPilots.Add(new PendingSupplyPilot { X = dead._state.positionX, Y = dead._state.positionY, Cls = g.Cls, Mech = dead });
            return true;
        }

        void PollSupplyPilots(int now)
        {
            if (_supplyPilots.Count == 0)
                return;
            List<PendingSupplyPilot> todo = new List<PendingSupplyPilot>(_supplyPilots);
            _supplyPilots.Clear();
            foreach (PendingSupplyPilot p in todo)
            {
                _supplyGuards.RemoveAll(g => g.Bot == p.Mech);
                if (_supplySpot == null)
                    continue;   // (the drop is over)
                Helpers.ObjectState at = findOpenWarpBot(_arena, p.X, p.Y, 48) ?? new Helpers.ObjectState { positionX = p.X, positionY = p.Y };
                _arena.NextBotAlias = _arena.HandOverBotAlias(p.Mech);   // (the same person climbs out)
                RoamingAttacker bot = _arena.newBot(typeof(RoamingAttacker), (ushort)p.Cls, botTeamSupply, null, at, this, null) as RoamingAttacker;
                _arena.NextBotAlias = null;
                if (bot == null)
                    continue;
                bot.SkillModeOverride = "veteran";
                ApplyHumanLoadout(bot, p.Cls, botTeamSupply);
                bot.bRespawn = false;   // (killed on foot = gone)
                bot.DamageImmuneUntilTick = NonZeroTick(now + 800);
                if (_bots == null)
                    _bots = new List<Bots.Bot>();
                _bots.Add(bot);
                _supplyGuards.Add(new SupplyGuard { Bot = bot, Cls = p.Cls, OnFoot = true });
            }
        }

        /// <summary>Vehicle.Death: the crate broken open - the loot drops where it stood. True = it was the crate.</summary>
        bool OnSupplyCrateDeath(Vehicle dead, InfServer.Game.Player killer)
        {
            if (!IsSupplyCrate(dead))
                return false;
            short x = dead._state.positionX, y = dead._state.positionY;
            try
            {
                ItemInfo credit = Itm(ItmCredit10k), en = Itm(ItmLargeEnergizer), stim = Itm(ItmLargeStimPack);
                if (credit != null) _arena.itemSpawn(credit, 3, x, y, 48, null);
                if (en != null) _arena.itemSpawn(en, 2, x, y, 48, null);
                if (stim != null) _arena.itemSpawn(stim, 2, x, y, 48, null);
            }
            catch (Exception ex) { SafeLog("supply drop loot", ex); }
            string where = Helpers.posToLetterCoord(x, y);
            _arena.sendArenaMessage(killer != null && killer._team != null
                ? "&" + killer._alias + " (" + killer._team._name + ") broke open the supply drop at " + where + "!"
                : "&The supply drop at " + where + " has been broken open!");
            if (dead == _supplyCrate)
            {
                _supplyCrate = null;
                _supplyOpenedTick = NonZeroTick(Environment.TickCount);
            }
            return true;
        }

        void EndSupplyDrop(int now, bool removeCrate)
        {
            if (removeCrate && _supplyCrate != null && !_supplyCrate.IsDead && !_supplyCrate.bCondemned)
                _supplyCrate.destroy(false);
            foreach (SupplyGuard g in _supplyGuards)
                if (g.Bot != null && !g.Bot.IsDead && !g.Bot.bCondemned)
                    EnqueueVehicleDespawn(g.Bot, force: true);
            _supplyGuards.Clear();
            _supplyPilots.Clear();
            _supplyChase.Clear();
            _supplyCrate = null;
            _supplySpot = null;
            _supplyOpenedTick = 0;
            _supplyNextTick = NonZeroTick(now + SupplyDropMinGapMs + _arena._rand.Next(SupplyDropMaxGapMs - SupplyDropMinGapMs));
        }
    }
}
