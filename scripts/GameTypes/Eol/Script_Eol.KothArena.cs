using System;
using System.Collections.Generic;
using System.Linq;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-09, owner: "have the KOTH game run, if it goes longer than 20 minutes - the remaining people with the crown get
    /// teleported into this area and they fight to the death. once the koth game finishes, the winner gets teleported out to
    /// the dropship ... no spawn points in this inside ring. and no vendor ammo drops ... announce ... 5 minutes untill the
    /// surviving crowns will be teleported to the battle arena ... D1 Arena ... you shuold not be able to summon someone in
    /// there or if someone places a HQ near it ... if anyone happens to go in there, to teleport them out. only people with
    /// crowns are allowed in there ... real players and bots with crowns included")
    ///
    /// The D1 Arena: the Classic hall pasted into Pioneer (island7), inside its red-physics ring - tiles x 261-390, y 17-63
    /// (the bottom corners cut off on the diagonal, as the ring runs). A KOTH round still going at KothArenaAtMs: every
    /// crowned player and bot is put in it, spread across the floor, and they fight to the death - crowns no longer run out
    /// on the timer in there, a death in there takes the crown. The round ends as before (the last crowned team wins); then
    /// everyone still in the arena goes to the dropship. Nobody else is ever let in: anyone in it who isn't a crowned
    /// fighter during the fight is put in the dropship. No spawns, vendors, supply drops or HQs (none within
    /// KothArenaHqGap of it), no summons or warps in or out.
    /// </summary>
    public partial class Script_Eol
    {
        public const bool KothArenaEnabled = true;
        const int KothArenaAtMs = 15 * 60000;          // a round still going after 15 min goes to the arena (2026-12-11, owner: was 20)
        const int KothArenaWarnMs = 5 * 60000;         // the first warning 5 min before
        const string KothArenaName = "D1 Arena";
        const int KothArenaX0 = 261, KothArenaX1 = 390, KothArenaY0 = 17, KothArenaY1 = 63, KothArenaDiagFrom = 43;   // tiles
        const int KothArenaHqGap = 640;                // px: no HQ this close to the arena's box

        bool _kothArenaWarned5, _kothArenaWarned1, _kothArenaLive;
        int _tickKothArenaPoll;
        readonly HashSet<InfServer.Game.Player> _kothArenaPlayers = new HashSet<InfServer.Game.Player>();
        readonly HashSet<Bots.Bot> _kothArenaBots = new HashSet<Bots.Bot>();

        static bool KothArenaMapHasIt { get { return EolMap.OpenWorld; } }   // (the Pioneer map - island7 and later)

        /// <summary>Inside the arena ring (raw map units)?</summary>
        public static bool InKothArena(int x, int y)
        {
            if (!KothArenaEnabled || !KothArenaMapHasIt)
                return false;
            int tx = x / 16, ty = y / 16;
            if (ty < KothArenaY0 || ty > KothArenaY1)
                return false;
            int cut = ty > KothArenaDiagFrom ? ty - KothArenaDiagFrom : 0;
            return tx >= KothArenaX0 + cut && tx <= KothArenaX1 - cut;
        }

        /// <summary>Within px of the arena's box (raw map units)?</summary>
        public static bool NearKothArena(int x, int y, int px)
        {
            if (!KothArenaEnabled || !KothArenaMapHasIt)
                return false;
            return x >= KothArenaX0 * 16 - px && x <= (KothArenaX1 + 1) * 16 + px
                && y >= KothArenaY0 * 16 - px && y <= (KothArenaY1 + 1) * 16 + px;
        }

        static bool InKothArena(Helpers.ObjectState s) { return s != null && InKothArena(s.positionX, s.positionY); }

        public bool IsKothArenaFighter(Bots.Bot b) { return _kothArenaLive && b != null && _kothArenaBots.Contains(b); }

        /// <summary>A fighter with nothing in its sights: off to the nearest enemy fighter in the arena (its middle if none).</summary>
        public void KothArenaMove(Bots.Bot b, int now)
        {
            try
            {
                if (b?._state == null)
                    return;
                Helpers.ObjectState best = null; double bestD = double.MaxValue;
                foreach (InfServer.Game.Player p in _kothArenaPlayers)
                    if (p != null && !p.IsDead && p._team != b._team && p._state != null && InKothArena(p._state.positionX, p._state.positionY))
                    {
                        double d = Helpers.distanceTo(b._state, p._state);
                        if (d < bestD) { bestD = d; best = p._state; }
                    }
                foreach (Bots.Bot o in _kothArenaBots)
                    if (o != null && o != b && !o.IsDead && !o.bCondemned && o._team != b._team && InKothArena(o._state))
                    {
                        double d = Helpers.distanceTo(b._state, o._state);
                        if (d < bestD) { bestD = d; best = o._state; }
                    }
                Helpers.ObjectState goal = best != null
                    ? new Helpers.ObjectState { positionX = best.positionX, positionY = best.positionY }
                    : new Helpers.ObjectState { positionX = (short)((KothArenaX0 + KothArenaX1) * 8 + 8), positionY = (short)((KothArenaY0 + 30) * 16 + 8) };
                if (Helpers.distanceTo(b._state, goal) < 60)
                {
                    b.HoldPosition();
                    return;
                }
                if (WideLineClear(b._state.positionX, b._state.positionY, goal.positionX, goal.positionY))
                {
                    b.Navigation?.Clear();
                    SteerStraight(b, goal.positionX, goal.positionY);
                }
                else
                    InfServer.Script.GameType_Eol.EolNav.Approach(b, goal, EolHqPatrol.MakeLineClearPendingSeek(b, () => goal), new BotNavigateOptions
                    {
                        RequeueMinMs = 1200,
                        PathStartIndex = 0,
                        Priority = PathPriority.Combat,
                    });
            }
            catch (Exception ex) { SafeLog("koth arena move", ex); }
        }

        /// <summary>Every half second: the warnings, the move into the arena, the fight's rules, and the arena kept empty.</summary>
        void PollKothArena(int now)
        {
            if (!KothArenaEnabled || !KothArenaMapHasIt || _arena == null)
                return;
            if (now - _tickKothArenaPoll < 500)
                return;
            _tickKothArenaPoll = now;

            bool round = _kothGameRunning && _tickKothGameStart > 0;
            if (!round)
            {
                if (_kothArenaLive)
                    EndKothArena();
                _kothArenaWarned5 = _kothArenaWarned1 = false;
            }
            else
            {
                int elapsed = now - _tickKothGameStart;
                if (!_kothArenaLive && !_kothArenaWarned5 && elapsed >= KothArenaAtMs - KothArenaWarnMs && elapsed < KothArenaAtMs - 60000)
                {
                    _kothArenaWarned5 = true;
                    _arena.sendArenaMessage("&KOTH: 5 minutes until the surviving squad crowns (5-man squads) are teleported to the Battle Arena (" + KothArenaName
                        + ") to fight to the death!", _config.flag.victoryWarningBong);
                }
                if (!_kothArenaLive && !_kothArenaWarned1 && elapsed >= KothArenaAtMs - 60000 && elapsed < KothArenaAtMs)
                {
                    _kothArenaWarned1 = true;
                    _arena.sendArenaMessage("&KOTH: 1 minute until the surviving squad crowns (5-man squads) are teleported to the Battle Arena (" + KothArenaName + ")!",
                        _config.flag.victoryWarningBong);
                }
                if (!_kothArenaLive && elapsed >= KothArenaAtMs)
                    StartKothArena(now);
            }

            if (_kothArenaLive)
                PollKothArenaFight(now);
            KeepKothArenaClear();
        }

        /// <summary>(2026-12-09, owner: "the pirate raiders seem to be bugging out ... only 5man squad teams go into the koth
        /// arena? bots and real players") only the 5-man squads go in - the public squads, the vehicle squad and player-made
        /// squads. Pirates, bases, Harrier / tank crews, supply guards etc. stay out; their crowns come off when the fight starts.</summary>
        bool KothArenaTeamAllowed(Team t) { return t != null && IsJoinableSquadTeam(t); }

        void StartKothArena(int now)
        {
            _kothArenaLive = true;
            _kothArenaPlayers.Clear();
            _kothArenaBots.Clear();
            List<InfServer.Game.Player> players = new List<InfServer.Game.Player>();
            foreach (InfServer.Game.Player p in _activeCrowns)
                if (p != null && !p.IsSpectator && !p.IsDead && p._arena == _arena && KothArenaTeamAllowed(p._team))
                    players.Add(p);
            List<Bots.Bot> bots = new List<Bots.Bot>();
            foreach (Bots.Bot b in _botCrownExpire.Keys)
                if (b != null && !b.IsDead && !b.bCondemned && KothArenaTeamAllowed(b._team))
                    bots.Add(b);

            List<Helpers.ObjectState> spots = KothArenaSpots(players.Count + bots.Count);
            int i = 0;
            foreach (InfServer.Game.Player p in players)
            {
                Helpers.ObjectState at = spots[i++ % spots.Count];
                _kothArenaPlayers.Add(p);
                p.warp(at.positionX, at.positionY);
                p.sendMessage(0, "&You've been teleported to the Battle Arena - fight to the death! The last crowned team wins.");
            }
            foreach (Bots.Bot b in bots)
            {
                Helpers.ObjectState at = spots[i++ % spots.Count];
                _kothArenaBots.Add(b);
                WarpBot(b, at);
            }
            _arena.sendArenaMessage("&KOTH: " + (players.Count + bots.Count) + " surviving squad crowns have been teleported to the Battle Arena ("
                + KothArenaName + ") - fight to the death!", _config.flag.victoryWarningBong);
            Log.write(TLog.Normal, "[Eol] KOTH arena: {0} players + {1} bots in.", players.Count, bots.Count);
        }

        /// <summary>Open spots spread over the arena floor (as far apart as there are people), shuffled.</summary>
        List<Helpers.ObjectState> KothArenaSpots(int n)
        {
            List<Helpers.ObjectState> open = new List<Helpers.ObjectState>();
            for (int ty = KothArenaY0 + 2; ty <= KothArenaY1 - 2; ty += 2)
                for (int tx = KothArenaX0 + 2; tx <= KothArenaX1 - 2; tx += 2)
                {
                    short x = (short)(tx * 16 + 8), y = (short)(ty * 16 + 8);
                    if (InKothArena(x - 32, y) && InKothArena(x + 32, y) && InKothArena(x, y + 32) && TileOpenAround(x, y))
                        open.Add(new Helpers.ObjectState { positionX = x, positionY = y });
                }
            if (open.Count == 0)
                open.Add(new Helpers.ObjectState { positionX = (short)((KothArenaX0 + KothArenaX1) * 8), positionY = (short)((KothArenaY0 + 30) * 16) });
            // spread: farthest-point picks from a random start
            List<Helpers.ObjectState> pick = new List<Helpers.ObjectState>();
            pick.Add(open[_arena._rand.Next(open.Count)]);
            while (pick.Count < Math.Max(1, n) && pick.Count < open.Count)
            {
                Helpers.ObjectState best = null; double bestD = -1;
                for (int k = 0; k < open.Count; k++)
                {
                    double d = double.MaxValue;
                    foreach (Helpers.ObjectState q in pick)
                        d = Math.Min(d, Helpers.distanceTo(open[k], q));
                    if (d > bestD) { bestD = d; best = open[k]; }
                }
                pick.Add(best);
            }
            return pick.OrderBy(x => _arena._rand.Next()).ToList();
        }

        /// <summary>The fight: crowns don't run out in there; a fighter who dies loses the crown.</summary>
        void PollKothArenaFight(int now)
        {
            _kothArenaPlayers.RemoveWhere(p => p == null || p._arena != _arena || p.IsSpectator);
            List<InfServer.Game.Player> lost = null;
            // (2026-12-09, owner: "if the team is left, then it counts as a win too ... a team thats IN the koth arena") once the
            // fight is on only the crowned fighters IN the arena are in the running: a crown anywhere else is taken off, so the
            // last team standing in the arena wins at once (it waited for crowns outside to run out)
            if (_playerCrownStatus != null)
                foreach (KeyValuePair<InfServer.Game.Player, PlayerCrownStatus> kv in _playerCrownStatus)
                {
                    InfServer.Game.Player p = kv.Key;
                    if (kv.Value == null || !kv.Value.crown || p == null)
                        continue;
                    if (_kothArenaPlayers.Contains(p) && (p.IsDead || (p._state != null && InKothArena(p._state.positionX, p._state.positionY))))
                        continue;
                    kv.Value.crown = false;
                    (lost ?? (lost = new List<InfServer.Game.Player>())).Add(p);
                }
            List<Bots.Bot> outside = null;
            foreach (Bots.Bot b in _botCrownExpire.Keys)
                if (b != null && !b.IsDead && !b.bCondemned && (!_kothArenaBots.Contains(b) || !InKothArena(b._state)))
                    (outside ?? (outside = new List<Bots.Bot>())).Add(b);
            if (outside != null)
                foreach (Bots.Bot b in outside)
                {
                    _kothArenaBots.Remove(b);
                    RemoveBotCrown(b);
                }
            foreach (InfServer.Game.Player p in _kothArenaPlayers)
            {
                PlayerCrownStatus cs;
                if (_playerCrownStatus == null || !_playerCrownStatus.TryGetValue(p, out cs) || cs == null || !cs.crown)
                    continue;
                if (p.IsDead)
                {   // (fight to the death: one life in the arena)
                    cs.crown = false;
                    (lost ?? (lost = new List<InfServer.Game.Player>())).Add(p);
                }
                else
                    cs.expireTime = now + KothCrownMs;
            }
            if (lost != null)
            {
                QueueKothCrownBroadcast(false, lost);
                QueueKothCrownResync();
            }
            _kothArenaBots.RemoveWhere(b => b == null || b.IsDead || b.bCondemned || !_botCrownExpire.ContainsKey(b));
            foreach (Bots.Bot b in _kothArenaBots)
                _botCrownExpire[b] = now + KothCrownMs;
        }

        bool AllowedInKothArena(InfServer.Game.Player p)
        {
            if (!_kothArenaLive || !_kothArenaPlayers.Contains(p))
                return false;
            PlayerCrownStatus cs;
            return _playerCrownStatus != null && _playerCrownStatus.TryGetValue(p, out cs) && cs != null && cs.crown;
        }

        /// <summary>Anyone in the arena who isn't a crowned fighter in a live fight goes to the dropship.</summary>
        void KeepKothArenaClear()
        {
            foreach (InfServer.Game.Player p in _arena.PlayersIngame.ToList())
            {
                if (p == null || p.IsDead || p._state == null || !InKothArena(p._state.positionX, p._state.positionY) || AllowedInKothArena(p))
                    continue;
                Helpers.ObjectState out_ = KothArenaExitSpot();
                if (out_ == null)
                    continue;
                p.warp(out_.positionX, out_.positionY);
                p.sendMessage(-1, "&The Battle Arena (" + KothArenaName + ") is only for crowned KOTH fighters - you've been sent to the dropship.");
            }
            foreach (Bots.Bot b in _arena.ActiveBots.ToList())
            {
                if (b == null || b.IsDead || b.bCondemned || b._state == null || !InKothArena(b._state.positionX, b._state.positionY)
                    || (_kothArenaLive && _kothArenaBots.Contains(b)))
                    continue;
                Helpers.ObjectState out_ = PickDropshipSpawn() ?? KothArenaExitSpot();
                if (out_ != null)
                    WarpBot(b, out_);
            }
        }

        /// <summary>A free spot in the players' dropship.</summary>
        Helpers.ObjectState KothArenaExitSpot()
        {
            // (2026-12-09, owner: "make sure the spawn point in dropship is above near the helmet traders, so they dont spawn out
            // straihgt away") the open floor under the north Helmet Trader (tiles 1657-1703 x 120-133), well away from the portal
            short cx = 1680 * 16 + 8, cy = 127 * 16 + 8;
            return findOpenWarpBot(_arena, cx, cy, 90) ?? new Helpers.ObjectState { positionX = cx, positionY = cy };
        }

        /// <summary>The round is over (a winner, no winner, or reset): everyone in the arena goes to the dropship.</summary>
        void EndKothArena()
        {
            _kothArenaLive = false;
            int moved = 0;
            foreach (InfServer.Game.Player p in _arena.PlayersIngame.ToList())
                if (p != null && !p.IsDead && p._state != null && InKothArena(p._state.positionX, p._state.positionY))
                {
                    Helpers.ObjectState out_ = KothArenaExitSpot();
                    p.warp(out_.positionX, out_.positionY);
                    p.sendMessage(0, "&The Battle Arena fight is over - you've been teleported to the dropship.");
                    moved++;
                }
            foreach (Bots.Bot b in _kothArenaBots)
                if (b != null && !b.IsDead && !b.bCondemned && InKothArena(b._state))
                {
                    Helpers.ObjectState out_ = PickDropshipSpawn() ?? KothArenaExitSpot();
                    WarpBot(b, out_);
                }
            _kothArenaPlayers.Clear();
            _kothArenaBots.Clear();
            Log.write(TLog.Normal, "[Eol] KOTH arena over: {0} players sent to the dropship.", moved);
        }

        /// <summary>*kotharena (moderators, for testing): starts a KOTH round if none is on, and sends the crowns to the arena
        /// now. *kotharena end = ends the round (the arena empties to the dropship).</summary>
        bool TryKothArenaCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (cmd != "kotharena")
                return false;
            if (!IsEolModerator(player))
            {
                player.sendMessage(-1, "Moderators only.");
                return true;
            }
            if (!KothArenaMapHasIt)
            {
                player.sendMessage(-1, "This map has no Battle Arena.");
                return true;
            }
            if ((payload ?? "").Trim().Equals("end", StringComparison.OrdinalIgnoreCase))
            {
                if (_kothGameRunning)
                    endKOTH();
                if (_kothArenaLive)
                    EndKothArena();
                player.sendMessage(0, "KOTH ended - the arena is cleared.");
                return true;
            }
            int now = Environment.TickCount;
            if (!_kothGameRunning || _tickKothGameStart <= 0)
                startKOTH(true);
            if (_kothArenaLive)
            {
                player.sendMessage(-1, "The Battle Arena fight is already on (*kotharena end to stop it).");
                return true;
            }
            _kothArenaWarned5 = _kothArenaWarned1 = true;
            StartKothArena(now);
            return true;
        }

        /// <summary>A warp item: nobody teleports out of the arena, or onto someone in it. Null = allowed, else why not.</summary>
        string KothArenaWarpBlock(InfServer.Game.Player player, ushort targetPlayerID, bool summon = false)
        {
            if (!KothArenaEnabled || !KothArenaMapHasIt || player == null)
                return null;
            if (player._state != null && InKothArena(player._state.positionX, player._state.positionY))
                return "No teleporting in the Battle Arena - fight to the death!";
            InfServer.Game.Player target = targetPlayerID != 0 ? _arena.getPlayerById(targetPlayerID) : null;
            if (target != null && target != player && target._state != null && InKothArena(target._state.positionX, target._state.positionY))
                return summon ? "You can't summon anyone out of the Battle Arena." : "You can't teleport into the Battle Arena.";
            return null;
        }

        /// <summary>(2026-12-16, owner: "in the koth arena ... you are not able to build any turrets") nothing is built in the
        /// arena: not by a player's kit, not by a squad engineer's "mg here" etc. Null = fine, else the reason.</summary>
        string KothArenaBuildBlock(InfServer.Game.Player player, short x, short y)
        {
            if (!KothArenaEnabled || !KothArenaMapHasIt)
                return null;
            bool playerIn = player != null && player._state != null && InKothArena(player._state.positionX, player._state.positionY);
            if (playerIn || InKothArena(x, y))
                return "You can't build anything in the Battle Arena.";
            return null;
        }

        /// <summary>Building an HQ this close to the arena? (no team gets an HQ recall into it)</summary>
        bool KothArenaBlocksHq(ItemInfo.VehicleMaker item, short x, short y)
        {
            if (item == null || !KothArenaEnabled || !KothArenaMapHasIt)
                return false;
            int vid = item.vehicleID;
            return (IsHqVehId(vid) || vid == 473) && NearKothArena(x, y, KothArenaHqGap);
        }
    }
}
