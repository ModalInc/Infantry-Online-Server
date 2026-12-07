using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-01, owner: "add the bots using repulsor coils but i do NOT want them to keep spamming it ... each bot should only
    /// have 1 ammo of a repulsor coil. when they die they get a new one ... natural i.e if a grenade is coming towards them or a
    /// rocket or RR, etc ... realistic")
    ///
    /// Every human / pirate bot on foot carries ONE repulsor coil a life. It pops its repulsor field (itm 1074, the standard suit
    /// field - pushes incoming projectiles away) only when an enemy PLAYER's explosive shot (grenade, rocket, RR - Arena
    /// .IncomingExplosive) is really about to hit it: on course to land within its blast of the bot. It has to see the shot
    /// first (up to 1.5 s out) and then react (0.45-0.8 s), so a quick shot lands before the coil goes off. Not every time: it notices a given threat about 2 times in 3, and a missed one
    /// isn't looked at again for a moment. Once used, nothing more until it dies and comes back with a fresh coil.
    /// </summary>
    public partial class Script_Eol
    {
        const int RepulsorFieldItemId = 1074;
        const int RepulsorPauseMs = 500;               // the field's own fireDelayOther (50): guns wait this long after it
        // (2026-12-03, owner: "make the repulsor coil reaction a bit slower. its way to instant. they can rep snipes easily which
        // is not realistic") a bot first has to SEE the shot coming (up to 1.5 s out), then needs a human reaction time before the
        // coil goes off - a quick shot (point-blank rocket, snipe) lands before it can react
        const int RepulsorSeeAheadMs = 1500;
        // (2026-12-07, owner: "its way too quick ... only ... grenades and laws and mortars. but they must be slow reactions.
        // half the time would miss etc so its realistic") a human's reaction to a lobbed grenade / LAW / mortar: 0.7-1.2 s, and
        // only every other one is noticed in time - with the flight time, roughly half the shots land before the coil goes off
        const int RepulsorReactMinMs = 700, RepulsorReactMaxMs = 1200;
        const int RepulsorNoticePercent = 50;

        /// <summary>(2026-12-07) the weapons a bot pops its coil for: hand grenades, grenade launchers (GL), LAWs, mortars -
        /// not rockets, RRs, flak or snipes.</summary>
        bool RepulsorWorthyWeapon(int itemId)
        {
            Assets.ItemInfo it = _arena != null && _arena._server != null && _arena._server._assets != null ? _arena._server._assets.getItemByID(itemId) : null;
            if (it == null || string.IsNullOrEmpty(it.name))
                return false;
            string n = it.name;
            if (n.IndexOf("Flak", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return n.StartsWith("Grenade", StringComparison.OrdinalIgnoreCase)
                || System.Text.RegularExpressions.Regex.IsMatch(n, @"\bGL\b")
                || System.Text.RegularExpressions.Regex.IsMatch(n, @"\bLAW\b|\bVLAW\b|S-LAW", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                || n.IndexOf("Mortar", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        const int RepulsorLookAgainMs = 900;
        readonly Dictionary<Bots.Bot, int> _repulsorReadyAt = new Dictionary<Bots.Bot, int>();
        readonly HashSet<Bots.Bot> _repulsorUsed = new HashSet<Bots.Bot>();
        readonly Dictionary<Bots.Bot, int> _repulsorIgnoreUntil = new Dictionary<Bots.Bot, int>();
        // (2026-12-01, owner: "the whole squad did it at once. please make it more real so one person does it") a field just
        // popped covers its teammates nearby for a moment: they leave it to that one (and keep their own coil)
        sealed class RepulsorCover { public Team Team; public short X, Y; public int Until; }
        readonly List<RepulsorCover> _repulsorCovers = new List<RepulsorCover>();
        const int RepulsorCoverRadius = 320, RepulsorCoverMs = 1500;

        bool CoveredByTeammateField(Bots.Bot b, int now)
        {
            _repulsorCovers.RemoveAll(c => now - c.Until >= 0);
            foreach (RepulsorCover c in _repulsorCovers)
                if (c.Team == b._team && Math.Abs(b._state.positionX - c.X) <= RepulsorCoverRadius && Math.Abs(b._state.positionY - c.Y) <= RepulsorCoverRadius
                    && Helpers.distanceTo(c.X, c.Y, b._state.positionX, b._state.positionY) <= RepulsorCoverRadius)
                    return true;
            return false;
        }
        int _tickBotRepulsor;

        bool CarriesRepulsorCoil(Bots.Bot b)
        {
            // human / pirate bots on foot (class bodies are vehicle class 0); never in a vehicle (the field's own rule)
            return CarriesMedikits(b) && b._type != null && b._type.ClassId == 0;
        }

        void PollBotRepulsors(int now)
        {
            if (_arena == null || now - _tickBotRepulsor < 60)
                return;
            if (Arena.RepulsorWorthyItem == null)
                Arena.RepulsorWorthyItem = RepulsorWorthyWeapon;
            _tickBotRepulsor = now;
            foreach (Bots.Bot b in _arena.ActiveBots)
            {
                if (b == null || b.IsDead || b.bCondemned || b._state == null || _repulsorUsed.Contains(b) || !CarriesRepulsorCoil(b) || IsDeploying(b))
                    continue;
                int until;
                if (_repulsorIgnoreUntil.TryGetValue(b, out until) && now - until < 0)
                    continue;
                int eta, readyAt;
                if (!_arena.IncomingExplosive(b, now, RepulsorSeeAheadMs, out eta))
                {
                    _repulsorReadyAt.Remove(b);   // nothing coming (any more): start over next time
                    continue;
                }
                if (!_repulsorReadyAt.TryGetValue(b, out readyAt))
                {   // just spotted a shot: notice it (or not), then react a moment later
                    if (_arena._rand.Next(100) >= RepulsorNoticePercent)
                        _repulsorIgnoreUntil[b] = now + RepulsorLookAgainMs;   // didn't see this one coming
                    else
                        _repulsorReadyAt[b] = now + _arena._rand.Next(RepulsorReactMinMs, RepulsorReactMaxMs + 1);
                    continue;
                }
                if (now - readyAt < 0)
                    continue;   // still reacting
                _repulsorReadyAt.Remove(b);
                if (CoveredByTeammateField(b, now))
                    continue;   // a teammate right here already popped one

                if (b.FireReflexItem(RepulsorFieldItemId, RepulsorPauseMs))
                {
                    _repulsorUsed.Add(b);
                    _repulsorCovers.Add(new RepulsorCover { Team = b._team, X = b._state.positionX, Y = b._state.positionY, Until = now + RepulsorCoverMs });
                    if (ScriptArena.StunDebugLog)   // (local diagnostics only - explosion_diag.on)
                        Log.write(TLog.Normal, "[repulsor] {0} popped its repulsor field, blast due in {1} ms", b._alias, eta);
                }
            }
            if (_repulsorIgnoreUntil.Count > 300)
                _repulsorIgnoreUntil.Clear();
            if (_repulsorReadyAt.Count > 300)
                _repulsorReadyAt.Clear();
        }

        /// <summary>A bot died: it comes back with a fresh repulsor coil.</summary>
        void ResetBotRepulsor(Bots.Bot b)
        {
            if (b == null) return;
            _repulsorUsed.Remove(b);
            _repulsorIgnoreUntil.Remove(b);
            _repulsorReadyAt.Remove(b);
        }
    }
}
