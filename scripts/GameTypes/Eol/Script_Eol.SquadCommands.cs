using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-11-16b, owner) Team-chat orders for a player who joined a bot squad - the usual Infantry calls:
    ///   S / SSS   summon me home: you are suit-teleported to your squad (beside its leader);
    ///   X / XXX   summon me to the enemy: you go to the squad bot nearest the fight (or nearest an enemy base);
    ///   @ (or "@ me")  the squad's bots suit-teleport to you, one after the other.
    ///   H         the squad's medics come to you and heal you (far ones suit-teleport).
    ///   follow    the squad loosely follows you (a good angle on a base); "stop" = back to attacking bases.
    /// Heard from team chat only (like CTF:X), 10 s apart per player, never into a closed sector.
    /// (2026-11-17, owner) S / X summon you after 3 s; @ brings the bots after 2 s and only every 30 s.
    /// </summary>
    public partial class Script_Eol
    {
        const int SquadOrderCooldownMs = 10000;
        const int SquadSummonDelayMs = 3000;      // S / X: you go after 3 s
        const int SquadToMeDelayMs = 2000;        // @: the first bot arrives after 2 s
        const int SquadToMeCooldownMs = 45000;    // @ / @ home: once every 45 s (2026-11-24, owner: was 30 s)
        const int SquadSummonMeCooldownMs = 45000; // S / X: you can be summoned by the squad once every 45 s (2026-11-24, owner)
        const int SquadHealCallMs = 20000;        // H: the medics stay on you this long (or until you're full)
        const int SquadHealWarpBeyond = 900;      // H: a medic further away than this suit-teleports to you
        const int SquadFollowMs = 10 * 60 * 1000; // follow: up to 10 min

        readonly Dictionary<InfServer.Game.Player, int> _squadToMeNext = new Dictionary<InfServer.Game.Player, int>();
        readonly Dictionary<InfServer.Game.Player, int> _squadSummonMeNext = new Dictionary<InfServer.Game.Player, int>();

        /// <summary>(2026-11-24, owner: "if anyone is under a teleport disrupt they cant be summoned by bots") within an enemy
        /// teleport disruptor (a player's, a bot's or a turret's anti-warp).</summary>
        bool UnderTeleportDisrupt(InfServer.Game.Player p)
        {
            ScriptArena sa = _arena as ScriptArena;
            return p != null && sa != null && sa.isTeleportDisrupted(p);
        }

        struct PendingSummon
        {
            public InfServer.Game.Player Player;
            public int Order;
            public int Due;
        }
        readonly List<PendingSummon> _pendingSummons = new List<PendingSummon>();

        class SquadCall { public InfServer.Game.Player Player; public int Until; public int HealsLeft; public short LastX, LastY; public bool HasLast; }
        /// <summary>(2026-11-17, owner: "not overpowered ... only a few") an H call gives the caller this many heals.</summary>
        public const int SquadHealCallHeals = 3;
        readonly Dictionary<Team, SquadCall> _squadHealCall = new Dictionary<Team, SquadCall>();
        readonly Dictionary<Team, SquadCall> _squadFollow = new Dictionary<Team, SquadCall>();

        /// <summary>The player this squad's medics were called to with H (null = none, or done).</summary>
        public InfServer.Game.Player SquadHealCaller(Team t, int now)
        {
            SquadCall c;
            if (t == null || !_squadHealCall.TryGetValue(t, out c))
                return null;
            InfServer.Game.Player p = c.Player;
            if (now - c.Until >= 0 || p == null || p.IsDead || p.IsSpectator || p._team != t || p._state == null
                || p._state.health >= PlayerMaxHealth(p))
            {
                _squadHealCall.Remove(t);
                return null;
            }
            return p;
        }

        /// <summary>The player this squad follows ("follow"), or null.</summary>
        public InfServer.Game.Player SquadFollowTarget(Team t, int now)
        {
            SquadCall c;
            if (t == null || !_squadFollow.TryGetValue(t, out c))
                return null;
            InfServer.Game.Player p = c.Player;
            if (now - c.Until >= 0 || p == null || p._team != t || p.IsSpectator)
            {
                _squadFollow.Remove(t);
                return null;
            }
            // (dead or back in the dropship: the bots carry on round where they are until the player is out again)
            if (p.IsDead || p._state == null || !InPlayArea(p._state.positionX, p._state.positionY, 0)
                || _eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY))
                return null;
            c.LastX = p._state.positionX; c.LastY = p._state.positionY; c.HasLast = true;
            return p;
        }

        /// <summary>
        /// (2026-11-24, owner: "follow is basically YOU are the area that the bots follow ... instead of forgetting about the
        /// follow and going off elsewhere") the follow order is still on but the player is dead / in the dropship for now:
        /// the squad waits round the player's last spot instead of marching off on its own objectives.
        /// </summary>
        public Helpers.ObjectState SquadFollowWaitSpot(Team t, int now)
        {
            SquadCall c;
            if (t == null || !_squadFollow.TryGetValue(t, out c) || !c.HasLast)
                return null;
            if (now - c.Until >= 0 || c.Player == null || c.Player._team != t || c.Player.IsSpectator)
                return null;
            return new Helpers.ObjectState { positionX = c.LastX, positionY = c.LastY };
        }
        static Script_Eol _chatScript;
        static bool _chatHooked;

        readonly Dictionary<InfServer.Game.Player, int> _squadOrderNext = new Dictionary<InfServer.Game.Player, int>();   // (H only since 2026-12-04)

        /// <summary>(2026-12-04) bots that were dead when "@" was said come to the caller when they respawn, this long after.</summary>
        const int SquadCallRespawnMs = 60000;
        readonly Dictionary<Team, SquadCall> _squadRecentCall = new Dictionary<Team, SquadCall>();

        /// <summary>A squad bot respawning within a minute of an "@" (not "@ home"): beside the caller, if he's out in the field.</summary>
        Helpers.ObjectState SquadRecentCallRespawnSpot(Bots.Bot bot)
        {
            Team t = bot?._team;
            SquadCall c;
            if (t == null || _arena == null || !_squadRecentCall.TryGetValue(t, out c))
                return null;
            InfServer.Game.Player p = c.Player;
            if (Environment.TickCount - c.Until >= 0 || p == null || p._team != t || p.IsDead || p.IsSpectator || p._arena != _arena || p._state == null)
            {
                _squadRecentCall.Remove(t);
                return null;
            }
            if (_squadDefend.ContainsKey(t))
                return null;   // @ home: they respawn at the HQ / the defended spot
            if (_eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY))
                return null;
            if (!InPlayArea(p._state.positionX, p._state.positionY, 0) || InSummonSafeZone(p._state.positionX, p._state.positionY))
                return null;
            return SquadLandingSpot(bot, p);
        }

        /// <summary>(2026-12-04, owner: "the HQ was killed and the bots kept spawning on the HQ. please make sure that does not
        /// happen") "@ home" made a squad respawn at the spot it defends (usually its HQ) until someone changed it - even with the
        /// HQ gone. A team HQ dying ends a DEFEND task held near it: the bots go back to the player / dropship rule.</summary>
        void OnSquadHqDestroyed(Vehicle dead)
        {
            if (dead == null || dead._team == null || dead._state == null || !IsAnyHqVeh(dead))
                return;
            Team t = dead._team;
            SquadDefend d;
            if (!_squadDefend.TryGetValue(t, out d))
                return;
            if (Helpers.distanceTo(d.X, d.Y, dead._state.positionX, dead._state.positionY) > 1200)
                return;   // they defend somewhere else
            _squadDefend.Remove(t);
            SquadTeamSay(t, "Our HQ is down! Task: ATTACK - we come back beside you or in the dropship now. Say @ home to defend again.");
            Log.write(TLog.Normal, "[Eol] {0}: HQ destroyed - squad DEFEND task ended.", t._name);
        }

        struct PendingSuitWarp
        {
            public Bots.Bot Bot;
            public InfServer.Game.Player To;
            public int Due;
            public int Tries;   // (2026-11-29) retries when no landing spot was free
        }
        readonly List<PendingSuitWarp> _pendingSuitWarps = new List<PendingSuitWarp>();

        readonly Dictionary<Team, int> _squadTaskNext = new Dictionary<Team, int>();

        /// <summary>(2026-12-03) a line in team chat from the squad's leader bot (no cooldown - it answers an order).</summary>
        void SquadTeamSay(Team team, string text)
        {
            if (team == null || string.IsNullOrEmpty(text))
                return;
            Bots.Bot from = EliteSquadLeader(team);
            Helpers.Player_RouteChatRaw(team, from != null ? from._alias : "Squad", text, 0, Helpers.Chat_Type.Team);
        }

        /// <summary>(2026-12-03) "task": what the squad is doing and how to change it.</summary>
        void SquadTaskReport(Team team, int now)
        {
            string task;
            SquadCall fc;
            if (SquadDefendPoint(team, now) != null)
                task = "Task: DEFEND - holding the area we were called to (@ home), respawning at the HQ.";
            else if (_squadFollow.TryGetValue(team, out fc) && fc.Player != null && fc.Player._team == team && now - fc.Until < 0)
                task = String.Format("Task: FOLLOW {0} - {1} min left.", fc.Player._alias, Math.Max(1, (fc.Until - now + 59999) / 60000));
            else
                task = "Task: ATTACK - going for the enemy bases.";
            int alive = EliteSquadMembers(team).Count;
            SquadTeamSay(team, task + String.Format(" ({0} bot{1} out)", alive, alive == 1 ? "" : "s"));
            SquadTeamSay(team, "Change it: @ home = defend here, @ / @ nme = come attack with me, follow = follow me, attack = back on the bases");
        }

        /// <summary>(2026-12-03) the last player on each squad who called the bots with @.</summary>
        readonly Dictionary<Team, InfServer.Game.Player> _squadLastCaller = new Dictionary<Team, InfServer.Game.Player>();

        /// <summary>
        /// (2026-12-03, owner: "when they respawn they go default to the HQ if its up. if not then they just teleport to you or
        /// another squad member") a squad with no HQ: its bot comes back beside a player on the squad who is out in the field
        /// (the one who last called @ first, else any of them). Null = no such player (the dropship as before).
        /// </summary>
        Helpers.ObjectState SquadPlayerRespawnSpot(Bots.Bot bot)
        {
            Team t = bot?._team;
            if (t == null || _arena == null || !IsJoinableSquadTeam(t))
                return null;
            List<InfServer.Game.Player> pool = new List<InfServer.Game.Player>();
            InfServer.Game.Player last;
            _squadLastCaller.TryGetValue(t, out last);
            foreach (InfServer.Game.Player p in t.ActivePlayers)
            {
                if (p == null || p.IsDead || p.IsSpectator || p._state == null || p._arena != _arena)
                    continue;
                if (_eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY))
                    continue;   // (in the dropship: the bot comes through the dropship anyway)
                if (!InPlayArea(p._state.positionX, p._state.positionY, 0) || InSummonSafeZone(p._state.positionX, p._state.positionY))
                    continue;
                if (p == last) { pool.Clear(); pool.Add(p); break; }
                pool.Add(p);
            }
            if (pool.Count == 0)
                return null;
            return SquadLandingSpot(bot, pool[_arena._rand.Next(pool.Count)]);
        }

        /// <summary>Hook team chat once (called from poll, so it survives a script reload).</summary>
        void EnsureSquadChatHook()
        {
            _chatScript = this;
            if (_chatHooked)
                return;
            _chatHooked = true;
            CS_Chat.Handlers += OnSquadChat;
        }

        /// <summary>Network thread: only picks out team chat of squad players and hands it to the arena thread.</summary>
        static void OnSquadChat(CS_Chat pkt, InfServer.Game.Player player)
        {
            try
            {
                Script_Eol s = _chatScript;
                if (s == null || pkt == null || player == null || pkt.chatType != Helpers.Chat_Type.Team)
                    return;
                if (s._arena == null || player._arena != s._arena)
                    return;
                string low = pkt.message != null ? pkt.message.Trim().ToLowerInvariant() : "";
                if (IsChangeSquadText(low))
                {   // (2026-11-17) "change squad Jump Trooper, SciOps" (Script_Eol.SquadClasses.cs)
                    string text = pkt.message;
                    player._arena.handleEvent(delegate (Arena a)
                    {
                        try { if (_chatScript == s) s.HandleChangeSquad(player, text); }
                        catch (Exception ex) { Log.write(TLog.Warning, "[Eol] change squad: " + ex.Message); }
                    });
                    return;
                }
                int order = ParseSquadOrder(pkt.message);
                if (order == 0)
                    return;
                player._arena.handleEvent(delegate (Arena a)
                {
                    try { if (_chatScript == s) s.HandleSquadOrder(player, order); }
                    catch (Exception ex) { Log.write(TLog.Warning, "[Eol] squad order: " + ex.Message); }
                });
            }
            catch (Exception) { }
        }

        const int OrderHome = 1, OrderEnemy = 2, OrderToMe = 3, OrderDefendHere = 4, OrderHeal = 5, OrderFollow = 6, OrderStop = 7, OrderHelp = 8, OrderTask = 9;
        /// <summary>"@ home": the squad holds the spot it was called to this long (then back to attacking bases).
        /// (2026-11-24, owner: "@home ... should stay at home in the area you summoned them to defend") 5 -> 10 min.
        /// (2026-12-03, owner: "if you @ home the bots, they stay at home and keep respawning in HQ if they die ... have them set
        /// to that as their task") it's the squad's task now - held until someone changes it (12 h is just the safety net).</summary>
        const int SquadDefendMs = 12 * 60 * 60 * 1000;

        class SquadDefend { public short X, Y; public int Until; }
        readonly Dictionary<Team, SquadDefend> _squadDefend = new Dictionary<Team, SquadDefend>();

        /// <summary>The spot this squad was told to defend ("@ home"), or null.</summary>
        public Helpers.ObjectState SquadDefendPoint(Team t, int now)
        {
            Helpers.ObjectState supply = SupplyGuardPoint(t);   // (2026-12-09) the supply drop's mechs guard their crate
            if (supply != null)
                return supply;
            SquadDefend d;
            if (t == null || !_squadDefend.TryGetValue(t, out d))
                return null;
            if (now - d.Until >= 0 || SquadHumans(t) == 0)
            {
                _squadDefend.Remove(t);
                return null;
            }
            return new Helpers.ObjectState { positionX = d.X, positionY = d.Y };
        }

        /// <summary>S.. = home, X.. = enemy, @ / "@ me" = bots to me; anything else = 0.</summary>
        static int ParseSquadOrder(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg))
                return 0;
            string t = msg.Trim().ToLowerInvariant();
            if (t.StartsWith("@"))
            {
                // (2026-12-04) lenient: "@home!", "@ nme pls", "@ me now", "@@" all count (first word decides)
                string rest = t.Substring(1).Trim().TrimStart('@').Trim();
                string[] words = rest.Split(new[] { ' ', '!', '.', ',', '?' }, StringSplitOptions.RemoveEmptyEntries);
                string first = words.Length > 0 ? words[0] : "";
                if (first == "home" || first == "base" || first == "def" || first == "defend" || first == "hq")
                    return OrderDefendHere;
                return first.Length == 0 || first == "me" || first == "nme" || first == "enemy" || first == "pls" || first == "plz"
                    || first == "here" || first == "now" || first == "attack" ? OrderToMe : 0;
            }
            if (OnlyLetter(t, 's') || t == "sum home" || t == "summon home" || t == "s me")
                return OrderHome;
            if (OnlyLetter(t, 'x') || t == "sum nme" || t == "summon nme" || t == "sum to nme" || t == "x me")
                return OrderEnemy;
            if (OnlyLetter(t, 'h') || t == "heal" || t == "heal me" || t == "h me" || t == "h pls" || t == "medic")
                return OrderHeal;
            if (t == "follow" || t == "follow me" || t == "fm" || t == "f me")
                return OrderFollow;
            if (t == "stop" || t == "unfollow" || t == "stop follow" || t == "stop following"
                || t == "attack" || t == "attack base" || t == "attack bases" || t == "atk")   // (2026-12-03: attack = back on the bases)
                return OrderStop;
            // (2026-12-03, owner: "people can type task in the team chat to see what their current task is and if they want to
            // change it") task = the squad says what it's doing and how to change it
            if (t == "task" || t == "tasks" || t == "orders" || t == "task?")
                return OrderTask;
            // (2026-11-17, owner: "if someone types help in team chat, the bots say the message again")
            if (t == "help" || t == "commands" || t == "cmds" || t == "?" || t == "help pls")
                return OrderHelp;
            int build = ParseBuildOrder(t);   // (2026-11-17) "mg here" ... "hq here" for the squad's Chief Engineer
            if (build != 0)
                return build;
            return 0;
        }

        static bool OnlyLetter(string t, char c)
        {
            int n = 0;
            foreach (char ch in t)
            {
                if (ch == ' ')
                    continue;
                if (ch != c)
                    return false;
                n++;
            }
            return n > 0 && n <= 12;
        }

        void HandleSquadOrder(InfServer.Game.Player player, int order)
        {
            if (player == null || player.IsDead || player.IsSpectator || _arena == null)
                return;
            Team team = player._team;
            if (!IsJoinableSquadTeam(team))
                return;
            int now = Environment.TickCount;
            int next;

            // stop / follow need no cooldown (they cost nothing)
            if (order == OrderRepair)
            {   // (2026-12-01) "repair": the engineer fixes the vehicle you're in / the turret next to you
                HandleRepairOrder(player);
                return;
            }
            if (order >= OrderRemoveBase)
            {   // (2026-11-17) "remove mg" ... : the engineer dismantles the nearest one
                HandleRemoveOrder(player, order - OrderRemoveBase);
                return;
            }
            if (order >= OrderBuildBase)
            {   // (2026-11-17) engineer build orders have their own 2-minute timer (Script_Eol.EngineerOrders.cs)
                HandleBuildOrder(player, order - OrderBuildBase);
                return;
            }
            if (order == OrderHelp)
            {   // the squad leader repeats how the squad can support you (once per 10 s per team - it's 4 lines)
                int hn;
                if (_squadHelpNext.TryGetValue(team, out hn) && now - hn < 0)
                    return;
                _squadHelpNext[team] = now + 10000;
                QueueSquadGreeting(team, now, helpOnly: true);
                return;
            }
            if (order == OrderTask)
            {
                int tn;
                if (_squadTaskNext.TryGetValue(team, out tn) && now - tn < 0)
                    return;
                _squadTaskNext[team] = now + 3000;
                SquadTaskReport(team, now);
                return;
            }
            if (order == OrderStop)
            {
                bool was = _squadFollow.Remove(team) | _squadDefend.Remove(team);
                SquadTeamSay(team, was ? "Task: ATTACK - back on the attack, going for the enemy bases." : "Task: ATTACK - we're already attacking the enemy bases.");
                return;
            }
            if (order == OrderFollow)
            {
                if (EliteSquadMembers(team).Count == 0)
                {
                    player.sendMessage(-1, "Squad: nobody left to follow you.");
                    return;
                }
                _squadFollow[team] = new SquadCall { Player = player, Until = now + SquadFollowMs };
                _squadDefend.Remove(team);
                SquadTeamSay(team, String.Format("Task: FOLLOW {0} (10 min). Say attack to send us back on the bases.", player._alias));
                RoamingAttacker l = EliteSquadLeader(team);
                if (l != null)
                    SquadSay(l, Pick3("on you", "right behind you", "lead the way"));
                return;
            }

            // (2026-12-04, owner: "make sure the squad ALWAYS listens to the person commanding them ... everytime without fail")
            // no shared 10 s timer across orders any more (an @ blocked the next H / S): each order has only its own timer

            bool inField = !(_eol != null && _eol.IsInPioneerDropshipSafeZone(player._state.positionX, player._state.positionY))
                && InPlayArea(player._state.positionX, player._state.positionY, 0);
            // (2026-11-17, owner: "i meant the g6 zone ... that new player friendly zone ... the green area") "@" works from
            // the new player zone too: the bots come to you there and stay round you until you leave it
            bool onSafe = InSummonSafeZone(player._state.positionX, player._state.positionY);

            if (order == OrderHeal)
            {
                if (_squadOrderNext.TryGetValue(player, out next) && now - next < 0)
                {
                    player.sendMessage(-1, String.Format("Squad: the medics are already on you - again in {0} s.", (next - now + 999) / 1000));
                    return;
                }
                if (!inField)
                {
                    player.sendMessage(-1, "Squad: get out into the field first.");
                    return;
                }
                List<RoamingAttacker> medics = EliteSquadMembers(team).FindAll(b => IsSquadMedic(b) && !b.IsDead);
                if (medics.Count == 0)
                {
                    player.sendMessage(-1, "Squad: no medic in the squad right now.");
                    return;
                }
                _squadHealCall[team] = new SquadCall { Player = player, Until = now + SquadHealCallMs, HealsLeft = SquadHealCallHeals };
                foreach (RoamingAttacker m in medics)
                    _medicNextPulse.Remove(m);   // (2026-11-17: heals as soon as it's there - no waiting out its last pulse)
                int warped = 0;
                foreach (RoamingAttacker m in medics)
                    if (IsDeploying(m) || Helpers.distanceTo(m._state, player._state) > SquadHealWarpBeyond)
                        _pendingSuitWarps.Add(new PendingSuitWarp { Bot = m, To = player, Due = now + SquadToMeDelayMs + warped++ * 450 });
                _squadOrderNext[player] = now + SquadOrderCooldownMs;
                player.sendMessage(0, String.Format("&Squad: {0} on the way to heal you.", medics.Count == 1 ? "medic" : medics.Count + " medics"));
                SquadSay(medics[0], Pick3("medic coming", "hold on, healing you", "omw, stay alive"));
                return;
            }

            if (order == OrderToMe || order == OrderDefendHere)
            {
                // (2026-11-17, owner: "allow team members to summon bots into the safe zone") "@" also works from the
                // dropship - the bots wait round you there and walk out through the portal when you leave
                if (!inField && !onSafe && order == OrderDefendHere)
                {
                    player.sendMessage(-1, "Squad: get out into the field first.");
                    return;
                }
                int tnext;
                if (_squadToMeNext.TryGetValue(player, out tnext) && now - tnext < 0)
                {   // (2026-12-04) the teleport waits out its 45 s, but the order itself is always taken
                    _squadLastCaller[team] = player;
                    _squadFollow.Remove(team);
                    _squadRecentCall[team] = new SquadCall { Player = player, Until = now + SquadCallRespawnMs };
                    if (order == OrderDefendHere)
                    {
                        _squadDefend[team] = new SquadDefend { X = player._state.positionX, Y = player._state.positionY, Until = now + SquadDefendMs };
                        SquadTeamSay(team, String.Format("Task: DEFEND here, near {0}. Teleport ready again in {1} s - we're making our way.", player._alias, (tnext - now + 999) / 1000));
                    }
                    else
                    {
                        _squadDefend.Remove(team);
                        SquadTeamSay(team, String.Format("Task: ATTACK with {0}. Teleport ready again in {1} s - we're making our way.", player._alias, (tnext - now + 999) / 1000));
                    }
                    return;
                }
                List<RoamingAttacker> all = EliteSquadMembers(team);
                if (all.Count == 0)
                {
                    player.sendMessage(-1, "Squad: nobody left to send.");
                    return;
                }
                int i = 0;
                foreach (RoamingAttacker b in all)
                {
                    if (Helpers.distanceTo(b._state, player._state) < 300
                        && EolHqPatrol.TileLineClear(_arena, b._state.positionX, b._state.positionY, player._state.positionX, player._state.positionY, b._type))
                        continue;   // already with you (2026-11-29: and not just behind a wall)
                    // (2026-11-17, owner: "2 second delay for bots to teleport to you")
                    _pendingSuitWarps.Add(new PendingSuitWarp { Bot = b, To = player, Due = now + SquadToMeDelayMs + i * 450 + _arena._rand.Next(300) });
                    i++;
                }
                _squadToMeNext[player] = now + SquadToMeCooldownMs;   // (owner: "only every 30 seconds to avoid spam")
                _squadRecentCall[team] = new SquadCall { Player = player, Until = now + SquadCallRespawnMs };   // dead ones come too
                _squadLastCaller[team] = player;   // (2026-12-03) no HQ: the squad's dead bots come back to this player
                _squadFollow.Remove(team);
                if (order == OrderDefendHere)
                {   // hold this spot: fight round it instead of marching on enemy bases
                    _squadDefend[team] = new SquadDefend { X = player._state.positionX, Y = player._state.positionY, Until = now + SquadDefendMs };
                    SquadTeamSay(team, (i == 0 ? "Task: DEFEND here" : String.Format("Task: DEFEND - {0} suit-teleporting to {1} in 2 s", i, player._alias))
                        + ". We hold this area and respawn at the HQ until you change it - say attack, follow or @.");
                    SquadSay(all[0], Pick3("holding here", "we got the base", "defending, nothing gets through"));
                    return;
                }
                _squadDefend.Remove(team);   // (a plain @: back on the move with you)
                SquadTeamSay(team, i == 0 ? String.Format("Task: ATTACK with {0} - we're with you.", player._alias)
                    : String.Format("Task: ATTACK - {0} suit-teleporting to {1} in 2 s, attacking with you.", i, player._alias));
                if (i > 0)
                    SquadSay(all[0], Pick3("omw", "coming to you", "on you in a sec"));
                return;
            }

            // S / X: (2026-11-17, owner: "a 3 second delay for someone to get summoned by a bot, not instant")
            int snext;
            if (_squadSummonMeNext.TryGetValue(player, out snext) && now - snext < 0)
            {
                player.sendMessage(-1, String.Format("Squad: we can summon you again in {0} s.", (snext - now + 999) / 1000));
                return;
            }
            if (UnderTeleportDisrupt(player))
            {
                player.sendMessage(-1, "Squad: you're inside a teleport disruptor - we can't summon you.");
                return;
            }
            string noSummon = NoSummonReason(player);
            if (noSummon != null)
            {   // (2026-11-26) a flag goes nowhere except by HQ recall; (2026-12-02) nor does a Dart Bike / Harrier / Slick / Atlas rider
                player.sendMessage(-1, "Squad: you can't be summoned while " + noSummon + ".");
                return;
            }
            if (SummonTarget(team, order) == null)
            {
                player.sendMessage(-1, "Squad: no commander, medic or Chief Engineer out in the field to summon you.");
                return;
            }
            _pendingSummons.RemoveAll(s => s.Player == player);
            _pendingSummons.Add(new PendingSummon { Player = player, Order = order, Due = now + SquadSummonDelayMs });
            _squadSummonMeNext[player] = now + SquadSummonMeCooldownMs;
            player.sendMessage(0, "&Squad: summoning you in 3 s...");
        }

        /// <summary>(2026-11-29, owner: "in the teams ONLY command classes summon the player, if there is more than one command
        /// then one of them do it. at random. also Medic is able to summon. and chief engy") the bots that may summon:
        /// the command classes (officers, pirate commander, vehicle squad captain), medics and the Chief Engineer.</summary>
        bool CanSummonPlayers(RoamingAttacker b)
        {
            if (b == null || b._type == null)
                return false;
            int id = b._type.Id;
            return IsSquadLeaderVehicle(id) || IsVehicleSquadCaptain(b) || IsSquadMedic(b) || id == ClsChiefEngineer;
        }

        static bool IsCommandSummoner(Script_Eol s, RoamingAttacker b)
        {
            return b != null && b._type != null && (IsSquadLeaderVehicle(b._type.Id) || s.IsVehicleSquadCaptain(b));
        }

        /// <summary>Who an S or X summons you to - only a commander, medic or Chief Engineer out in the field. S: one of the
        /// commanders at random (none out: a medic / Chief Engineer at random). X: of those, the one nearest the fight /
        /// an enemy base.</summary>
        RoamingAttacker SummonTarget(Team team, int order)
        {
            List<RoamingAttacker> squad = EliteSquadMembers(team).FindAll(b => !b.IsDead && !IsDeploying(b) && InPlayArea(b._state.positionX, b._state.positionY, 0) && CanSummonPlayers(b)
                && !InKothArena(b._state));   // (2026-12-09) never summoned onto a bot fighting in the D1 Arena
            RoamingAttacker to = null;
            if (order == OrderHome)
            {
                List<RoamingAttacker> cmd = squad.FindAll(b => IsCommandSummoner(this, b));
                List<RoamingAttacker> pool = cmd.Count > 0 ? cmd : squad;
                to = pool.Count > 0 ? pool[_arena._rand.Next(pool.Count)] : null;
            }
            else
            {
                double best = double.MaxValue;
                foreach (RoamingAttacker b in squad)
                {
                    double score;
                    if (b.InLiveCombat)
                        score = 0;
                    else
                    {
                        Helpers.ObjectState hq = NearestEnemyBaseHq(b);
                        score = hq != null ? Helpers.distanceTo(b._state, hq) : 1e6;
                    }
                    if (score < best) { best = score; to = b; }
                }
            }
            return to;
        }

        /// <summary>The S / X summons whose 3 s are up: to wherever that bot is NOW.</summary>
        void PollPendingSummons(int now)
        {
            for (int i = _pendingSummons.Count - 1; i >= 0; i--)
            {
                PendingSummon s = _pendingSummons[i];
                if (now - s.Due < 0)
                    continue;
                _pendingSummons.RemoveAt(i);
                InfServer.Game.Player player = s.Player;
                if (player == null || player.IsDead || player.IsSpectator || player._arena != _arena || !IsJoinableSquadTeam(player._team))
                    continue;
                string noSummon = NoSummonReason(player);
                if (noSummon != null)
                {   // (2026-11-18, owner) no teleporting away with a flag; (2026-12-02) nor out of one of those vehicles
                    player.sendMessage(-1, "Squad: you can't be summoned while " + noSummon + ".");
                    _squadOrderNext.Remove(player);
                    _squadSummonMeNext.Remove(player);
                    continue;
                }
                if (UnderTeleportDisrupt(player))
                {   // (2026-11-24) walked into a teleport disruptor during the 3 s: no summon (and no cooldown spent)
                    player.sendMessage(-1, "Squad: you're inside a teleport disruptor - we can't summon you.");
                    _squadOrderNext.Remove(player);
                    _squadSummonMeNext.Remove(player);
                    continue;
                }
                RoamingAttacker to = SummonTarget(player._team, s.Order);
                if (to == null)
                {
                    player.sendMessage(-1, "Squad: no commander, medic or Chief Engineer out in the field to summon you.");
                    _squadOrderNext.Remove(player);
                    _squadSummonMeNext.Remove(player);
                    continue;
                }
                Helpers.ObjectState at = OpenSpotNear(to._state.positionX, to._state.positionY, 140);
                if (at == null)
                {
                    player.sendMessage(-1, "Squad: no room there right now - try again.");
                    _squadOrderNext.Remove(player);
                    _squadSummonMeNext.Remove(player);
                    continue;
                }
                warp(player, at);
                SquadSay(to, s.Order == OrderHome ? Pick3("sum'd", "got you, regroup on me", "here") : Pick3("sum'd, they're right here", "in the fight, careful", "go go"));
                player.sendMessage(0, String.Format("&Squad: summoned to {0}.", InfServer.Game.Modules.BotNameModule.GetDisplayName(to)));
            }
        }

        // ---------- greeting (2026-11-16f, owner) ----------

        readonly Dictionary<Team, int> _squadGreetDue = new Dictionary<Team, int>();

        /// <summary>A player joined: a moment later (once they're on the team) the squad leader greets them.</summary>
        readonly HashSet<Team> _squadGreetHelpOnly = new HashSet<Team>();
        readonly Dictionary<Team, int> _squadHelpNext = new Dictionary<Team, int>();

        void QueueSquadGreeting(Team team, int now, bool helpOnly = false)
        {
            if (team == null)
                return;
            if (helpOnly && _squadGreetDue.ContainsKey(team) && !_squadGreetHelpOnly.Contains(team))
                return;   // (a full greeting is already on its way - it has the help lines)
            _squadGreetDue[team] = now + (helpOnly ? 600 : 1500);
            if (helpOnly) _squadGreetHelpOnly.Add(team); else _squadGreetHelpOnly.Remove(team);
        }

        /// <summary>Team chat from the squad leader: "S for S" then "Support ready! Say @ nme or @ home".</summary>
        void PollSquadGreetings(int now)
        {
            if (_squadGreetDue.Count == 0)
                return;
            List<Team> due = null;
            foreach (KeyValuePair<Team, int> kv in _squadGreetDue)
                if (now - kv.Value >= 0)
                    (due ?? (due = new List<Team>())).Add(kv.Key);
            if (due == null)
                return;
            foreach (Team t in due)
            {
                _squadGreetDue.Remove(t);
                if (t == null || t.ActivePlayerCount == 0)
                    continue;
                Bots.Bot from = EliteSquadLeader(t);
                if (from == null)
                    foreach (Bots.Bot b in _arena.ActiveBots)
                        if (b != null && b._team == t && !b.IsDead && !b.bCondemned) { from = b; break; }
                string name = from != null ? from._alias : t._name;
                bool helpOnly = _squadGreetHelpOnly.Remove(t);
                if (!helpOnly)
                    Helpers.Player_RouteChatRaw(t, name, "S for S", 0, Helpers.Chat_Type.Team);
                Helpers.Player_RouteChatRaw(t, name, "Support ready! @ nme = we come attack with you, @ home = we come defend with you", 0, Helpers.Chat_Type.Team);
                Helpers.Player_RouteChatRaw(t, name, "H = medic heals you, follow = we follow you, attack = back on the bases, task = what we're doing now", 0, Helpers.Chat_Type.Team);
                Helpers.Player_RouteChatRaw(t, name, "Engineer: mg / plasma / rocket / rocket ap / sentry here = I build it (every 30 s), remove mg / shield etc = I dismantle it", 0, Helpers.Chat_Type.Team);
                Helpers.Player_RouteChatRaw(t, name, "Engineer: repair (or r) = I fix the vehicle you're in, or the turret next to you (once every 5 s)", 0, Helpers.Chat_Type.Team);
                if (IsStrikeTeam(t))   // (2026-11-17, owner) pick the squad's other classes
                    Helpers.Player_RouteChatRaw(t, name, "Want other classes? In the dropship say: change squad Jump Trooper, SciOps - we come to you (F11 names, once every 10 min)", 0, Helpers.Chat_Type.Team);
                if (IsStrikeTeam(t))   // (2026-12-16, owner) private teams choose their bots (Script_Eol.SquadClasses.cs)
                    Helpers.Player_RouteChatRaw(t, name, "If you are in a private team, say change squad none to remove all.", 0, Helpers.Chat_Type.Team);
                // (2026-11-17, owner) the last line: how to see this again
                Helpers.Player_RouteChatRaw(t, name, "Say help and we'll tell you again how we can support you. Bot taunts too much? ?mute bots", 0, Helpers.Chat_Type.Team);
            }
        }

        // ---------- bots summoned into the dropship (2026-11-17) ----------
        readonly Dictionary<Bots.Bot, InfServer.Game.Player> _shipSummoned = new Dictionary<Bots.Bot, InfServer.Game.Player>();

        /// <summary>Open ground round a player in the dropship / safe zone, in clear sight of them (never across a wall).</summary>
        Helpers.ObjectState SummonSpotInSafe(Helpers.ObjectState p)
        {
            Random r = _rand ?? (_rand = new Random(Environment.TickCount));
            for (int i = 0; i < 24; i++)
            {
                double a = r.NextDouble() * 2 * Math.PI; int rad = 48 + r.Next(i < 12 ? 72 : 112);
                short x = (short)(p.positionX + Math.Cos(a) * rad), y = (short)(p.positionY + Math.Sin(a) * rad);
                if (x < 32 || y < 32 || _arena.getTile(x, y).Blocked || InNoBotSpawnBuilding(x, y))
                    continue;
                if (LineClear(x, y, p.positionX, p.positionY))
                    return new Helpers.ObjectState { positionX = x, positionY = y };
            }
            return new Helpers.ObjectState { positionX = p.positionX, positionY = p.positionY };   // (right on them)
        }

        /// <summary>The new player zone (the green spawn-zone buffer, at / near its edge) - bots normally keep out of it.</summary>
        bool InSummonSafeZone(short x, short y)
        {
            return NearNewPlayerBuffer(x, y);
        }

        /// <summary>(2026-11-19) the bot is in the dropship (a safe zone: no fighting in there).</summary>
        public bool BotInDropshipSafeZone(Bots.Bot b)
        {
            return b != null && b._state != null && _eol != null && _eol.IsInPioneerDropshipSafeZone(b._state.positionX, b._state.positionY);
        }

        /// <summary>A bot summoned into the dropship: the player's spot while they're still in there (it waits round them), else null.</summary>
        public Helpers.ObjectState ShipSummonHold(Bots.Bot b)
        {
            InfServer.Game.Player p;
            if (b == null || !_shipSummoned.TryGetValue(b, out p) || p == null || p.IsDead || p.IsSpectator || p._arena != _arena
                || p._state == null || p._team != b._team)
                return null;
            if (!(_eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY))
                && !InSummonSafeZone(p._state.positionX, p._state.positionY))
                return null;
            return p._state;
        }

        /// <summary>The player left the dropship (or died / left): the bots summoned in there walk out through the portal.</summary>
        void PollShipSummoned(int now)
        {
            if (_shipSummoned.Count == 0)
                return;
            List<Bots.Bot> done = null;
            foreach (KeyValuePair<Bots.Bot, InfServer.Game.Player> kv in _shipSummoned)
            {
                Bots.Bot b = kv.Key;
                if (b == null || b.IsDead || b.bCondemned) { (done ??= new List<Bots.Bot>()).Add(b); continue; }
                if (ShipSummonHold(b) != null)
                    continue;
                if (_eol != null && b._state != null && _eol.IsInPioneerDropshipSafeZone(b._state.positionX, b._state.positionY) && !IsDeploying(b))
                    BeginDeploy(b, now);
                (done ??= new List<Bots.Bot>()).Add(b);
            }
            if (done != null) foreach (Bots.Bot b in done) _shipSummoned.Remove(b);
        }

        /// <summary>(2026-11-29) where an "@" bot lands round player <paramref name="p"/>: rings 48-208 px out, 16 directions
        /// each, nearest first; a spot counts when its tile and the 8 round it are open for the bot (not touching a wall /
        /// red physics), the player can see it (a straight open line - same room, not over a wall), it's in an open sector
        /// and not in a no-spawn building. None open: the player's own spot (they stand on open ground). Null only when the
        /// player stands where bots may not go.</summary>
        Helpers.ObjectState SquadLandingSpot(Bots.Bot b, InfServer.Game.Player p)
        {
            short px = p._state.positionX, py = p._state.positionY;
            int start = _arena._rand.Next(16);
            for (int r = 48; r <= 208; r += 32)
                for (int k = 0; k < 16; k++)
                {
                    double a = (start + k) * Math.PI / 8;
                    short x = (short)(px + Math.Cos(a) * r), y = (short)(py + Math.Sin(a) * r);
                    if (x < 24 || y < 24)
                        continue;
                    bool open = true;
                    for (int dx = -1; dx <= 1 && open; dx++)
                        for (int dy = -1; dy <= 1 && open; dy++)
                            if (BotWallAvoidance.IsImpassable(b, (short)(x + dx * 16), (short)(y + dy * 16)))
                                open = false;
                    if (!open || !EolHqPatrol.TileLineClear(_arena, px, py, x, y, b._type))
                        continue;
                    if (!InPlayArea(x, y, 0) || InNoBotSpawnBuilding(x, y))
                        continue;
                    return new Helpers.ObjectState { positionX = x, positionY = y };
                }
            if (InPlayArea(px, py, 0) && !InNoBotSpawnBuilding(px, py) && !_arena.getTile(px, py).Blocked)
                return new Helpers.ObjectState { positionX = px, positionY = py };
            return null;
        }

        /// <summary>The queued "@" teleports, one bot at a time, onto open ground around the player.</summary>
        void PollSquadCommands(int now)
        {
            EnsureSquadChatHook();
            PollSquadGreetings(now);
            PollPendingSummons(now);
            PollBoardMedicSummons(now);   // (2026-11-17) the Ghost Reapers' board medic's summon kit
            PollShipSummoned(now);        // (2026-11-17) bots summoned into the dropship walk out when their player does
            if (_pendingSuitWarps.Count == 0)
                return;
            for (int i = _pendingSuitWarps.Count - 1; i >= 0; i--)
            {
                PendingSuitWarp w = _pendingSuitWarps[i];
                if (now - w.Due < 0)
                    continue;
                _pendingSuitWarps.RemoveAt(i);
                InfServer.Game.Player p = w.To;
                Bots.Bot b = w.Bot;
                if (b == null || b.IsDead || b.bCondemned || p == null || p.IsDead || p.IsSpectator || p._team != b._team)
                    continue;
                // (2026-11-26, owner: 'no one should be able to get summoned by anyone ... if they have a TD on them' / 'team mates
                // can't teleport to you if YOU're in a teleport disrupt. that makes no sense ... its only for summons the TD') a bot
                // (no double quotes in comments past 32767 chars: the old script reader crashed on them - see ScriptParser fix)
                // inside an enemy disruptor can't suit-teleport out of it (it comes on foot); teleporting TO a player inside one is fine
                // (2026-12-03, owner: "Sometimes the bots do not attach to you when you type @ or @ nme or @ home ... i suspect its
                // to do with the HQ being out ... please make sure they STILL warp to you on command") that skip was it - a bot near
                // an enemy HQ / turret with an anti-warp field was dropped without a word. An @ order now always brings them.
                bool ship = _eol != null && _eol.IsInPioneerDropshipSafeZone(p._state.positionX, p._state.positionY);
                bool safe = !ship && InSummonSafeZone(p._state.positionX, p._state.positionY);
                if (!ship && !safe && !InPlayArea(p._state.positionX, p._state.positionY, 0))
                    continue;
                // (2026-11-29, owner: "sometimes the bots do not teleport to you when you say @ ... i suspect its because they
                // are close to red physics? make sure they always teleport to you within the limits set already") the old spot
                // was 10 random tries round the player that also had to join 700 open tiles - beside walls / red physics or in
                // a room every try could miss, and that bot was skipped without a word. Now SquadLandingSpot searches rings
                // round the player in order and only takes open ground the player can see (same room), else the player's
                // own spot - so it always lands unless a limit (disruptor, closed sector, no-spawn building) says no.
                Helpers.ObjectState at = ship || safe ? SummonSpotInSafe(p._state) : SquadLandingSpot(b, p);
                if (at == null)
                {   // (no spot right now, e.g. a crowd: try again shortly, a few times)
                    if (w.Tries < 4)
                        _pendingSuitWarps.Add(new PendingSuitWarp { Bot = b, To = p, Due = now + 600, Tries = w.Tries + 1 });
                    else if (!_arena.getTile(p._state.positionX, p._state.positionY).Blocked)
                    {   // (2026-12-03) still nothing after the retries: right on the player rather than not at all
                        _deployStartTick.Remove(b);
                        WarpBot(b, new Helpers.ObjectState { positionX = p._state.positionX, positionY = p._state.positionY });
                        b.DamageImmuneUntilTick = NonZeroTick(now + 1500);
                        _shipSummoned.Remove(b);
                    }
                    continue;
                }
                _deployStartTick.Remove(b);   // (one still in the dropship comes straight out)
                WarpBot(b, at);
                b.DamageImmuneUntilTick = NonZeroTick(now + 1500);
                if (ship || safe) _shipSummoned[b] = p; else _shipSummoned.Remove(b);
            }
        }
    }
}
