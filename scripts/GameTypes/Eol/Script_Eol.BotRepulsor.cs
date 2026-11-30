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
    /// .IncomingExplosive) is really about to hit it: on course to land within its blast of the bot, arriving in 0.15-0.6 s
    /// (a human reaction, not a prediction). Not every time: it notices a given threat about 2 times in 3, and a missed one
    /// isn't looked at again for a moment. Once used, nothing more until it dies and comes back with a fresh coil.
    /// </summary>
    public partial class Script_Eol
    {
        const int RepulsorFieldItemId = 1074;
        const int RepulsorPauseMs = 500;               // the field's own fireDelayOther (50): guns wait this long after it
        const int RepulsorReactMinMs = 150, RepulsorReactMaxMs = 600;
        const int RepulsorNoticePercent = 65;
        const int RepulsorLookAgainMs = 700;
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
            _tickBotRepulsor = now;
            foreach (Bots.Bot b in _arena.ActiveBots)
            {
                if (b == null || b.IsDead || b.bCondemned || b._state == null || _repulsorUsed.Contains(b) || !CarriesRepulsorCoil(b) || IsDeploying(b))
                    continue;
                int until;
                if (_repulsorIgnoreUntil.TryGetValue(b, out until) && now - until < 0)
                    continue;
                int eta;
                if (!_arena.IncomingExplosive(b, now, RepulsorReactMaxMs, out eta) || eta < RepulsorReactMinMs)
                    continue;
                if (CoveredByTeammateField(b, now))
                    continue;   // a teammate right here already popped one

                if (_arena._rand.Next(100) >= RepulsorNoticePercent)
                {   // didn't see this one coming
                    _repulsorIgnoreUntil[b] = now + RepulsorLookAgainMs;
                    continue;
                }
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
        }

        /// <summary>A bot died: it comes back with a fresh repulsor coil.</summary>
        void ResetBotRepulsor(Bots.Bot b)
        {
            if (b == null) return;
            _repulsorUsed.Remove(b);
            _repulsorIgnoreUntil.Remove(b);
        }
    }
}
