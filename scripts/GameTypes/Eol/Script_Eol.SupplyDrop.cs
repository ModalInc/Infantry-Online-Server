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
    /// (2026-12-09, owner: "please have two supply drops happen in the map in random places thats out in the open, and have one
    /// team a different color mechs" / "make sure there is no crashing if the mech dies etc.")
    ///
    /// Two supply drops run side by side, each on its own bot team with its own colours (the .cfg teams "Iron Talons" and
    /// "Cobalt Reapers"): a Supply Drop crate (veh 846: 2000 HP, the o_crates BigCrate art) on open ground in the open
    /// sectors, with four ExoSuit mechs (veh 430) round it. The mechs use the squads' "@ home" guard brain
    /// (Bots/RoamingAttacker/Elite.cs): they hold round the crate and fight anything that comes near; one shot from afar goes
    /// after the shooter (SupplyGuardChaseSpot). A mech destroyed: its pilot climbs out on the spot as an Infantry (two) or a
    /// Marine (two), same name, and fights on; a pilot killed is gone. The crate broken open drops 3 x Credit - 10,000, 2 Large
    /// Energizers and 2 Large Stim Packs where it stood. Not opened within SupplyDropLifeMs: flown out. The crate broken open: its guards (mechs and pilots) are removed
    /// at once (2026-12-09 owner). Each drop comes back SupplyDropMinGapMs-MaxGapMs after
    /// it ended.
    /// Crash safety: nothing is made or removed inside a death hook - the pilots, the loot and the teardown all happen in the
    /// next poll (making bots / items inside the death hook is what brought the zone down with the tanks), and every poll and
    /// hook here is wrapped so an error is logged, never thrown into the engine.
    /// </summary>
    public partial class Script_Eol
    {
        public const bool SupplyDropEnabled = true;
        /// <summary>The two guard teams (.cfg TeamInfo47 / 48: gold and teal jackets).</summary>
        static readonly string[] SupplyGuardTeamNames = { "Iron Talons", "Cobalt Reapers" };   // (2026-12-09, owner: "change the team name to something else cooler" - were Supply Guard / Supply Guard Bravo)

        const int VehSupplyDrop = 846;
        const int VehExoSuit = 430;
        const int ItmExoMg = 1393, ItmExoLaw = 1438, ItmExoIncinerator = 1443;

        const int SupplyDropFirstMs = 5 * 60000;        // the first drops: 5 min after the zone has players (the second 2 min later)
        const int SupplyDropMinGapMs = 15 * 60000;      // then 15-25 min after that drop ended
        const int SupplyDropMaxGapMs = 25 * 60000;
        const int SupplyDropLifeMs = 20 * 60000;        // not opened in 20 min: flown out
        const int SupplyGuardLingerMs = 0;              // (2026-12-09, owner: "if the supply crate dies, the mechs should also be removed") the guards go as soon as it is opened (was a minute)
        const int SupplyDropApart = 3200;               // px: the two drops never land closer than this

        /// <summary>The four guards: two Infantry, two Marines - each in an ExoSuit.</summary>
        static readonly int[] SupplyGuardClasses = { ClsInfantry, ClsInfantry, ClsMarine, ClsMarine };
        static readonly string[] SupplyGuardNames = { "Kovac", "Reyes", "Hollis", "Brandt", "Okafor", "Lindqvist", "Marsh",
            "Tanaka", "Duvall", "Petrov", "Shaw", "Ibarra", "Kessler", "Vance", "Moreau", "Novak", "Quinn", "Ruiz", "Strand", "Volkov" };

        sealed class SupplyGuard { public Bots.Bot Bot; public int Cls; public bool OnFoot; }
        sealed class PendingSupplyPilot { public short X, Y; public int Cls; public Bots.Bot Mech; }

        sealed class SupplyRun
        {
            public int No;
            public Team Team;
            public Vehicle Crate;
            public Helpers.ObjectState Spot;
            public int NextTick, CrateTick, OpenedTick;
            public bool LootPending; public short LootX, LootY; public string OpenedBy;
            public readonly List<SupplyGuard> Guards = new List<SupplyGuard>();
            public readonly List<PendingSupplyPilot> Pilots = new List<PendingSupplyPilot>();
            public bool Active { get { return Crate != null || Spot != null; } }
        }
        readonly List<SupplyRun> _supplyRuns = new List<SupplyRun>();
        readonly Dictionary<Bots.Bot, KeyValuePair<object, int>> _supplyChase = new Dictionary<Bots.Bot, KeyValuePair<object, int>>();
        const int SupplyChaseMs = 15000, SupplyChaseRadius = 3000;
        int _tickSupplyPoll;

        void CreateSupplyGuardTeam()
        {
            _supplyRuns.Clear();
            for (int i = 0; i < SupplyGuardTeamNames.Length; i++)
                _supplyRuns.Add(new SupplyRun { No = i, Team = CreateAndRegisterBotTeam(SupplyGuardTeamNames[i]) });
        }

        SupplyRun SupplyRunOf(Team t)
        {
            if (t == null || !SupplyDropEnabled)
                return null;
            foreach (SupplyRun r in _supplyRuns)
                if (r.Team == t) return r;
            return null;
        }

        public bool IsSupplyGuardTeam(Team t) { return SupplyRunOf(t) != null; }

        /// <summary>The spot a Supply Guard team holds (SquadDefendPoint): its crate, then where it stood while they linger.</summary>
        public Helpers.ObjectState SupplyGuardPoint(Team t)
        {
            SupplyRun r = SupplyRunOf(t);
            if (r == null || r.Spot == null)
                return null;
            return new Helpers.ObjectState { positionX = r.Spot.positionX, positionY = r.Spot.positionY };
        }

        /// <summary>(2026-12-09, owner: "if your shooting from a far the mech being hit goes to you to stop that and then goes
        /// back to hte crate") a guard hit by someone goes after him - its guard spot is the shooter - for SupplyChaseMs after
        /// the last hit, as long as he's within SupplyChaseRadius of the crate and alive; then back to the crate.</summary>
        public Helpers.ObjectState SupplyGuardChaseSpot(Bots.Bot b, int now)
        {
            try
            {
                SupplyRun r = b == null ? null : SupplyRunOf(b._team);
                if (r == null || r.Spot == null)
                    return null;
                if (b.LastHurtBy != null && now - b.LastHurtTick < 1500)
                {
                    Helpers.ObjectState att = HurtByState(b);
                    object who = b.LastHurtBy;
                    Team wt = who is InfServer.Game.Player wp ? wp._team : who is Vehicle wv ? wv._team : null;
                    if (att != null && wt != b._team && Helpers.distanceTo(att, r.Spot) <= SupplyChaseRadius)
                        _supplyChase[b] = new KeyValuePair<object, int>(who, now + SupplyChaseMs);
                }
                KeyValuePair<object, int> c;
                if (!_supplyChase.TryGetValue(b, out c))
                    return null;
                Helpers.ObjectState at = c.Key is InfServer.Game.Player p ? (p.IsDead || p.IsSpectator ? null : p._state)
                    : c.Key is Vehicle v ? (v.IsDead || v.bCondemned ? null : v._state) : null;
                if (now - c.Value >= 0 || at == null || Helpers.distanceTo(at, r.Spot) > SupplyChaseRadius)
                {
                    _supplyChase.Remove(b);
                    return null;   // (back to the crate)
                }
                return new Helpers.ObjectState { positionX = at.positionX, positionY = at.positionY };
            }
            catch (Exception ex) { SafeLog("supply guard chase", ex); return null; }
        }

        public bool IsSupplyCrate(Vehicle v) { return v != null && v._type != null && v._type.Id == VehSupplyDrop; }

        void PollSupplyDrop(int now)
        {
            if (!SupplyDropEnabled || _arena == null || _supplyRuns.Count == 0)
                return;
            if (now - _tickSupplyPoll < 500)
                return;
            _tickSupplyPoll = now;
            bool present = _arena._bGameRunning && EolHasArenaPresence();
            foreach (SupplyRun r in _supplyRuns)
            {
                try { PollSupplyRun(r, now, present); }
                catch (Exception ex) { SafeLog("supply drop " + r.No, ex); }
            }
        }

        void PollSupplyRun(SupplyRun r, int now, bool present)
        {
            PollSupplyLoot(r);
            PollSupplyPilots(r, now);
            if (!present)
            {   // (nobody here: no new drop; the timer starts again when people come back)
                if (!r.Active)
                    r.NextTick = 0;
                return;
            }
            if (!r.Active)
            {
                if (r.NextTick == 0)
                    r.NextTick = NonZeroTick(now + SupplyDropFirstMs + r.No * 120000);
                if (now - r.NextTick >= 0)
                    StartSupplyDrop(r, now);
                return;
            }

            r.Guards.RemoveAll(g => g.Bot == null || g.Bot.bCondemned || (g.Bot.IsDead && !r.Pilots.Exists(p => p.Mech == g.Bot)));

            if (r.Crate != null)
            {
                if (r.Crate.IsDead || r.Crate.bCondemned)
                {   // (gone without our death hook - treat as opened)
                    r.Crate = null;
                    r.OpenedTick = NonZeroTick(now);
                }
                else if (now - r.CrateTick >= SupplyDropLifeMs)
                {
                    _arena.sendArenaMessage("&The supply drop at " + Helpers.posToLetterCoord(r.Spot.positionX, r.Spot.positionY)
                        + " was flown out - nobody broke it open.");
                    EndSupplyDrop(r, now, removeCrate: true);
                    return;
                }
            }
            // opened: the guards that are left hold the spot a minute, then go
            if (r.Crate == null && r.OpenedTick != 0 && !r.LootPending
                && (now - r.OpenedTick >= SupplyGuardLingerMs || (r.Guards.Count == 0 && r.Pilots.Count == 0)))
                EndSupplyDrop(r, now, removeCrate: false);
        }

        /// <summary>*supplydrop [here] (moderators): a drop now on the first team that has none (if both are out, the first one
        /// ends and starts again) - "here" lands it beside you (for testing).</summary>
        bool TrySupplyDropCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (cmd != "supplydrop")
                return false;
            if (!IsEolModerator(player))
            {
                player.sendMessage(-1, "Moderators only.");
                return true;
            }
            if (_supplyRuns.Count == 0)
            {
                player.sendMessage(-1, "Supply drops are off.");
                return true;
            }
            int now = Environment.TickCount;
            SupplyRun r = _supplyRuns.Find(x => !x.Active) ?? _supplyRuns[0];
            if (r.Active)
                EndSupplyDrop(r, now, removeCrate: true);
            Helpers.ObjectState here = null;
            if ((payload ?? "").Trim().Equals("here", StringComparison.OrdinalIgnoreCase) && player._state != null)
                here = findOpenWarpBot(_arena, player._state.positionX, (short)(player._state.positionY - 250), 200);
            StartSupplyDrop(r, now, here);
            player.sendMessage(0, r.Spot != null ? "Supply drop started (" + r.Team._name + ")." : "No supply drop - no open spot found (see the log).");
            return true;
        }

        void StartSupplyDrop(SupplyRun r, int now, Helpers.ObjectState forcedSite = null)
        {
            VehInfo crateInfo = _arena._server._assets.getVehicleByID(VehSupplyDrop);
            if (crateInfo == null || !(_arena._server._assets.getVehicleByID(VehExoSuit) is VehInfo.Car) || r.Team == null)
            {
                Log.write(TLog.Warning, "[Eol] Supply drop: veh {0} / {1} missing - off.", VehSupplyDrop, VehExoSuit);
                r.NextTick = NonZeroTick(now + SupplyDropMaxGapMs);
                return;
            }
            Helpers.ObjectState site = forcedSite ?? PickSupplyDropSite(r);
            if (site == null)
            {
                r.NextTick = NonZeroTick(now + 60000);
                return;
            }
            Vehicle crate = _arena.newVehicle(crateInfo, r.Team, null, site);
            if (crate == null)
            {
                r.NextTick = NonZeroTick(now + 60000);
                return;
            }
            r.Crate = crate;
            r.Spot = new Helpers.ObjectState { positionX = site.positionX, positionY = site.positionY };
            r.CrateTick = now;
            r.OpenedTick = 0;
            r.LootPending = false;
            r.Guards.Clear();
            r.Pilots.Clear();
            int made = 0;
            for (int i = 0; i < SupplyGuardClasses.Length; i++)
            {
                double a = i * Math.PI / 2 + Math.PI / 4;
                short gx = (short)(site.positionX + Math.Cos(a) * 140), gy = (short)(site.positionY + Math.Sin(a) * 140);
                Helpers.ObjectState at = findOpenWarpBot(_arena, gx, gy, 120) ?? findOpenWarpBot(_arena, site.positionX, site.positionY, 240);
                if (at != null && SpawnSupplyMech(r, SupplyGuardClasses[i], at, now))
                    made++;
            }
            string where = Helpers.posToLetterCoord(site.positionX, site.positionY);
            _arena.sendArenaMessage("&There has been a supply drop at " + where + "! The " + r.Team._name + " protect it.", _config.flag.victoryWarningBong);   // (2026-12-09, owner: simpler, no rewards)
            Log.write(TLog.Normal, "[Eol] Supply drop at {0} ({1},{2}), {3} mechs ({4}).", where, site.positionX, site.positionY, made, r.Team._name);
        }

        /// <summary>Open ground in an open sector: clear of walls, outdoors, connected, away from HQs, bosses, the new player
        /// zone, the D1 Arena and the other supply drop.</summary>
        Helpers.ObjectState PickSupplyDropSite(SupplyRun r)
        {
            int w = _arena._levelWidth * 16, h = _arena._levelHeight * 16;
            for (int attempt = 0; attempt < 600; attempt++)
            {
                short x = (short)(200 + _arena._rand.Next(Math.Max(1, w - 400)));
                short y = (short)(200 + _arena._rand.Next(Math.Max(1, h - 400)));
                if (!InPlayArea(x, y, 300) || NearNewPlayerBuffer(x, y) || IsIndoors(x, y) || NearKothArena(x, y, 400))
                    continue;
                bool nearOther = false;
                foreach (SupplyRun o in _supplyRuns)
                    if (o != r && o.Spot != null && Helpers.distanceTo(x, y, o.Spot.positionX, o.Spot.positionY) < (attempt < 450 ? SupplyDropApart : SupplyDropApart / 2))
                        nearOther = true;
                if (nearOther)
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

        /// <summary>A guard in its ExoSuit: the suit's guns (MGs far, Incinerator close, the LAW as its extra); "Pvt." = an
        /// Infantry pilot, "Marine" = a Marine.</summary>
        bool SpawnSupplyMech(SupplyRun r, int cls, Helpers.ObjectState at, int now)
        {
            if (!CanSpawnBotOnTeam(r.Team))
                return false;
            _arena.NextBotAlias = PickSupplyGuardName(cls);
            RoamingAttacker m;
            try { m = _arena.newBot(typeof(RoamingAttacker), (ushort)VehExoSuit, r.Team, null, at, this, null) as RoamingAttacker; }
            finally { _arena.NextBotAlias = null; }
            if (m == null)
                return false;
            EquipCloseFar(m, ItmExoIncinerator, ItmExoMg);
            ItemInfo law = Itm(ItmExoLaw);
            WeaponController wl = new WeaponController(m._state, new WeaponController.WeaponSettings());
            if (law != null && wl.equip(law)) { wl.Owner = m; EolBotBrain.SetMiscWeapon(m, wl); }
            m.SkillModeOverride = "ace";   // (2026-12-09: was veteran - sharper, quicker on the trigger)
            EolBotBrain.MakeTriggerHappy(m);   // (2026-12-09, owner: "trigger happy when they are locked on")
            m.ShowHealthToAll = true;   // (the mech's real HP on its label, like a player's vehicle)
            m.bRespawn = false;         // (destroyed: the pilot climbs out - OnSupplyMechLost)
            m.DamageImmuneUntilTick = NonZeroTick(now + 1500);
            if (_bots == null)
                _bots = new List<Bots.Bot>();
            _bots.Add(m);
            r.Guards.Add(new SupplyGuard { Bot = m, Cls = cls });
            return true;
        }

        /// <summary>Bot.Death: a guard's mech destroyed - its pilot gets out on the spot (next poll, never in this hook). True = it
        /// was a mech (no kill reward for the suit, as the other vehicle bots).</summary>
        bool OnSupplyMechLost(Bots.Bot dead)
        {
            try
            {
                SupplyRun r = dead == null || dead._state == null ? null : SupplyRunOf(dead._team);
                if (r == null)
                    return false;
                SupplyGuard g = r.Guards.Find(x => x.Bot == dead);
                if (g == null || g.OnFoot || r.Pilots.Exists(p => p.Mech == dead))
                    return false;
                r.Pilots.Add(new PendingSupplyPilot { X = dead._state.positionX, Y = dead._state.positionY, Cls = g.Cls, Mech = dead });
                return true;
            }
            catch (Exception ex) { SafeLog("supply mech lost", ex); return false; }
        }

        void PollSupplyPilots(SupplyRun r, int now)
        {
            if (r.Pilots.Count == 0)
                return;
            List<PendingSupplyPilot> todo = new List<PendingSupplyPilot>(r.Pilots);
            r.Pilots.Clear();
            foreach (PendingSupplyPilot p in todo)
            {
                try
                {
                    r.Guards.RemoveAll(g => g.Bot == p.Mech);
                    _supplyChase.Remove(p.Mech);
                    if (r.Spot == null)
                        continue;   // (the drop is over)
                    Helpers.ObjectState at = findOpenWarpBot(_arena, p.X, p.Y, 48) ?? new Helpers.ObjectState { positionX = p.X, positionY = p.Y };
                    _arena.NextBotAlias = _arena.HandOverBotAlias(p.Mech);   // (the same person climbs out)
                    RoamingAttacker bot;
                    try { bot = _arena.newBot(typeof(RoamingAttacker), (ushort)p.Cls, r.Team, null, at, this, null) as RoamingAttacker; }
                    finally { _arena.NextBotAlias = null; }
                    if (bot == null)
                        continue;
                    bot.SkillModeOverride = "ace";
                    EolBotBrain.MakeTriggerHappy(bot);
                    ApplyHumanLoadout(bot, p.Cls, r.Team);
                    bot.bRespawn = false;   // (killed on foot = gone)
                    bot.DamageImmuneUntilTick = NonZeroTick(now + 800);
                    if (_bots == null)
                        _bots = new List<Bots.Bot>();
                    _bots.Add(bot);
                    r.Guards.Add(new SupplyGuard { Bot = bot, Cls = p.Cls, OnFoot = true });
                }
                catch (Exception ex) { SafeLog("supply pilot", ex); }
            }
        }

        /// <summary>Vehicle.Death: a crate broken open - its loot drops on the next poll (never inside this hook). True = a crate.</summary>
        bool OnSupplyCrateDeath(Vehicle dead, InfServer.Game.Player killer)
        {
            try
            {
                if (!IsSupplyCrate(dead))
                    return false;
                SupplyRun r = _supplyRuns.Find(x => x.Crate == dead) ?? SupplyRunOf(dead._team);
                if (r == null || dead._state == null)
                    return true;
                r.LootPending = true;
                r.LootX = dead._state.positionX; r.LootY = dead._state.positionY;
                r.OpenedBy = killer != null && killer._team != null ? killer._alias + " (" + killer._team._name + ")" : null;
                r.Crate = null;
                r.OpenedTick = NonZeroTick(Environment.TickCount);
                return true;
            }
            catch (Exception ex) { SafeLog("supply crate death", ex); return true; }
        }

        void PollSupplyLoot(SupplyRun r)
        {
            if (!r.LootPending)
                return;
            r.LootPending = false;
            short x = r.LootX, y = r.LootY;
            try
            {
                ItemInfo credit = Itm(ItmCredit10k), en = Itm(ItmLargeEnergizer), stim = Itm(ItmLargeStimPack);
                if (credit != null) _arena.itemSpawn(credit, 3, x, y, 48, null);
                if (en != null) _arena.itemSpawn(en, 2, x, y, 48, null);
                if (stim != null) _arena.itemSpawn(stim, 2, x, y, 48, null);
            }
            catch (Exception ex) { SafeLog("supply drop loot", ex); }
            string where = Helpers.posToLetterCoord(x, y);
            _arena.sendArenaMessage(r.OpenedBy != null
                ? "&" + r.OpenedBy + " broke open the supply drop at " + where + "!"
                : "&The supply drop at " + where + " has been broken open!");
        }

        void EndSupplyDrop(SupplyRun r, int now, bool removeCrate)
        {
            try
            {
                if (removeCrate && r.Crate != null && !r.Crate.IsDead && !r.Crate.bCondemned)
                    r.Crate.destroy(false);
                foreach (SupplyGuard g in r.Guards)
                {
                    _supplyChase.Remove(g.Bot);
                    if (g.Bot != null && !g.Bot.IsDead && !g.Bot.bCondemned)
                        EnqueueVehicleDespawn(g.Bot, force: true);
                }
            }
            catch (Exception ex) { SafeLog("supply drop end", ex); }
            r.Guards.Clear();
            r.Pilots.Clear();
            r.Crate = null;
            r.Spot = null;
            r.OpenedTick = 0;
            r.LootPending = false;
            r.NextTick = NonZeroTick(now + SupplyDropMinGapMs + _arena._rand.Next(SupplyDropMaxGapMs - SupplyDropMinGapMs));
        }
    }
}
