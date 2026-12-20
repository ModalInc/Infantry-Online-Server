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
    /// BASE RAIDS (2026-11-19, owner: "if a human player builds a HQ, and they start getting the roamer flags in the base. i
    /// wanted the roamer bots running around to start attacking that base to kill the HQ and to grab the flags and put
    /// somewhere ... if the team holds all roamers then more roamer teams come ... 1 roamer less come, 2 more, 3 more, 4 even
    /// more ... it doesn't really matter where they ... drop them, somewhere else so the players have to get them again ...
    /// add a point of interest to the roamers to rotate in").
    ///   - A player team with a live HQ that holds Eol Roamer flags is raided: every 10 s the roaming squads (pirate roamers,
    ///     Ghost Reapers, the human squads, the pirate raiders while they're out - never a squad with a player on it) are
    ///     shared out: 1 roamer flag held = 1 squad comes, 2 = 2, 3 = 3, all 4 = 5. Nearest squads first; fewer flags,
    ///     the extra squads go back to roaming. No HQ or no roamer flag: the raid is over.
    ///   - A raiding squad marches on the base (out of its usual territory) - its leader to a roamer flag the team holds
    ///     (near the squad) or the HQ, the rest in formation - fights what it finds there and shoots the HQ (bots treat
    ///     an HQ like a turret), except while one of the team's roamer flags is close: that first.
    ///   - A raider that reaches one of the team's roamer flags lying on the ground takes it: the flag goes to the bot's
    ///     team and moves with the bot, which runs (no fighting) to a spot 3,000+ px from the base and drops it there.
    ///     Killed on the way, it drops where it fell; a player who touches the flag takes it back as usual.
    ///   - The raided base is also a point of interest for every roaming bot (more weight with more flags held).
    /// (2026-11-26, owner: "make sure if a team has more eol roamers the existing teams of 6 start to come attack them to take
    /// the flags. do not call them raiders just say Other squads are coming for your flags ... they should spawn close to that
    /// area and go in to start attacking" / "1 flag is 1 team, 2 flag 2, 3 flags 3, etc.")
    ///   - Any player team holding Eol Roamer flags is attacked - an HQ is no longer needed: the target is its HQ if it has
    ///     one, else where its roamer flags are (lying or carried). 1 flag = 1 squad, 2 = 2, 3 = 3, 4 = 4.
    ///   - A squad sent comes out close by: its bots (and any still in the dropship) land at a staging spot 1,100-1,600 px
    ///     from the target, out of the players' sight, and walk in from there. With no flag on the ground they go for the
    ///     players carrying them (a carrier killed drops his roamer flags).
    ///   - Messages: "Other squads are coming for your flags", never "raid".
    /// </summary>
    public partial class Script_Eol
    {
        /// <summary>(2026-12-20, owner: "5 flags is 6 teams ... this only happens if 5 flags are held") a team holding all 5 Eol
        /// Roamers is attacked by this many squads, each with its HQ (Script_Eol.FlagAttackHq.cs); fewer flags = nobody comes
        /// (was 1-5 squads by flags held). (2026-12-20, owner: "a HQ and 5 flags trigger the attack") and only with a live HQ.
        /// (2026-12-20, owner: "4 squads, spread out evenly. so not 6")</summary>
        const int RaidSquads = 4;
        const int RaidFlagsNeeded = 5;
        /// <summary>A flag changing hands for a moment (its carrier dies) doesn't end the attack: it goes on this long.</summary>
        const int RaidKeepMs = 30000;
        /// <summary>(2026-12-05, owner: "dont worry about them capturing the flag just attack the base and the HQ and people
        /// there") false = the squads never take flags: they go for the HQ and the players at the base.</summary>
        const bool RaidStealsFlags = false;
        /// (2026-12-20, owner: "make it closer", then "bigger again") 55-80 tiles from the target (was 1100-1600 px, 900 from players; 640-960 tried)
        const int RaidStageMinRaw = 880, RaidStageMaxRaw = 1280, RaidStageAwayFromPlayersRaw = 480, RaidStageSeenRaw = 1400;
        /// <summary>Where each sent squad comes out (its staging spot near the target).</summary>
        readonly Dictionary<Team, Helpers.ObjectState> _raidStage = new Dictionary<Team, Helpers.ObjectState>();
        const int RaidPollMs = 10000;
        const int RaidStealRangeRaw = 120;
        const int RaidDropMinFromBaseRaw = 3000;
        const int RaidStolenMaxMs = 150000;   // a thief that can't get there in 2.5 min drops it where it is
        const int RaidAfterHqMs = 300000;     // the HQ down: the raid goes on for the flags up to 5 min more
        const int RaidFlagFirstRaw = 700;     // a roamer flag this close: a raider goes for it before shooting the HQ

        sealed class BaseRaid
        {
            public Team Target;
            public Vehicle Hq;                 // null / dead once it's down
            public Helpers.ObjectState Base;   // where the base is (the HQ's spot)
            public int Flags, HqLostAt, FullAt;
            public bool Announced;             // (2026-12-20) the zone was told
            public int TurretsAt;             // (2026-12-20) when Turrets was last filled
            public readonly List<Vehicle> Turrets = new List<Vehicle>();   // the team's live turrets
            public readonly List<Team> Squads = new List<Team>();
            public double Turn;                // (2026-12-20) the squads come from all round: one slice each, from this angle
            public readonly Dictionary<Team, int> Slice = new Dictionary<Team, int>();
        }

        sealed class StolenFlag
        {
            public Arena.FlagState Fs;
            public Bot Carrier;
            public Team From;
            public Helpers.ObjectState Drop;
            public int Since, LastSend;
            public short SentX, SentY;
        }

        readonly Dictionary<Team, BaseRaid> _raids = new Dictionary<Team, BaseRaid>();     // raided team -> raid
        readonly Dictionary<Team, BaseRaid> _raidOf = new Dictionary<Team, BaseRaid>();    // raiding squad team -> raid
        readonly Dictionary<Arena.FlagState, StolenFlag> _stolen = new Dictionary<Arena.FlagState, StolenFlag>();
        int _tickRaids, _tickStolen;

        /// <summary>(2026-12-14, owner: "have only 5 roamer flags, but to match the same 10 flag reward it is now") the .lio
        /// has 5 Eol Roamers (was 10); each one counts as this many flags - for its pay, the hold multiplier and the raids.</summary>
        public const int RoamerFlagWeight = 2;

        static bool IsRoamerFlag(Arena.FlagState fs)
        {
            return fs?.flag != null && (fs.flag.GeneralData.Name ?? "").IndexOf("Eol Roamer", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>The Eol Roamer flags <paramref name="team"/> holds right now (in play).</summary>
        int RoamerFlagsHeld(Team team)
        {
            int n = 0;
            if (_arena?._flags == null || team == null)
                return 0;
            foreach (Arena.FlagState fs in _arena._flags.Values)
                if (IsRoamerFlag(fs) && fs.team == team && FlagInPlay(fs))
                    n++;
            return n;
        }

        /// <summary>The roaming squads that could be sent (no player on them, a leader out in the field).</summary>
        IEnumerable<Team> RaidCandidateSquads()
        {
            List<Team> all = new List<Team> { botTeam6, botTeam8, botTeamStrike1, EolMap.OpenWorld ? botTeamHarrier2 : null,
                EolMap.OpenWorld ? botTeamHarrier3 : null, EolMap.OpenWorld ? botTeamHarrier4 : null };
            all.AddRange(_mixedTeams);
            all.Add(botTeam4); all.Add(botTeamRaid2);
            foreach (Team t in all.Distinct())
            {
                if (t == null || !IsRoamingSquadTeam(t) || IsAssassinTeam(t) || SquadHumans(t) > 0)
                    continue;
                RoamingAttacker lead = EliteSquadLeader(t);
                if (lead == null || lead._state == null || IsDeploying(lead))
                    continue;
                yield return t;
            }
        }

        void PollBaseRaids(int now)
        {
            if (_arena == null || !_arena._bGameRunning)
                return;
            if (now - _tickStolen >= 250)
            {
                _tickStolen = now;
                PollRaidSteals(now);
                PollStolenFlags(now);
            }
            if (_tickRaids != 0 && now - _tickRaids < RaidPollMs)
                return;
            _tickRaids = now;

            // the player teams holding roamer flags (2026-11-26: with or without a base)
            HashSet<Team> raided = new HashSet<Team>();
            foreach (Team t in _arena.Teams)
            {
                // (2026-12-20) any team with players on it. This skipped every "bot faction" team - and the public squads and the
                // private teams count as those since they get bots, so no team players can join was ever attacked
                if (t == null || t.IsSpec || SquadHumans(t) == 0)
                    continue;
                int k = RoamerFlagsHeld(t);
                BaseRaid r;
                _raids.TryGetValue(t, out r);
                Vehicle hq = FindHqVehicleForTeam(t);
                bool hqUp = hq != null && !hq.IsDead && hq._state != null;
                if (r == null && (k < RaidFlagsNeeded || !hqUp))
                    continue;   // it takes all the flags and an HQ to start one
                if (k < RaidFlagsNeeded && now - r.FullAt >= RaidKeepMs)
                    continue;
                if (r != null && !hqUp)
                {   // the HQ is down: they finish off the turrets, then it's over
                    if (r.HqLostAt == 0)
                        r.HqLostAt = NonZeroTick(now);
                    if (now - r.HqLostAt >= RaidAfterHqMs || NearestRaidTurret(r, r.Base) == null)
                        continue;
                }
                raided.Add(t);
                if (r == null)
                    _raids[t] = r = new BaseRaid { Target = t, Turn = (_rand ?? (_rand = new Random(Environment.TickCount))).NextDouble() * 2 * Math.PI };
                if (hqUp) { r.Hq = hq; r.HqLostAt = 0; r.Base = new Helpers.ObjectState { positionX = hq._state.positionX, positionY = hq._state.positionY }; }
                else r.Hq = null;   // (Base stays where the HQ stood)
                int before = r.Squads.Count, flagsBefore = r.Flags;
                r.Flags = k;
                if (k >= RaidFlagsNeeded)
                    r.FullAt = now;
                const int want = RaidSquads;

                // squads that can't go on (a player joined it, it's wiped out): released
                for (int i = r.Squads.Count - 1; i >= 0; i--)
                {
                    Team s = r.Squads[i];
                    // (2026-12-20: one with its attack HQ up comes back there)
                    if (SquadHumans(s) > 0 || (EliteSquadLeader(s) == null && !RaidHqAlive(s)))
                    { r.Squads.RemoveAt(i); ReleaseRaidSquad(r, s); }
                }
                while (r.Squads.Count > want)
                {
                    Team s = r.Squads[r.Squads.Count - 1];
                    r.Squads.RemoveAt(r.Squads.Count - 1); ReleaseRaidSquad(r, s);
                }
                if (r.Squads.Count < want)
                {   // the nearest free public squads (only those can have an HQ; too few out yet = the rest join on a later poll)
                    foreach (Team s in RaidCandidateSquads().Where(s => !_raidOf.ContainsKey(s) && s != t && IsJoinableSquadTeam(s) && RoamerFlagsHeld(s) == 0)
                        .OrderBy(s => Helpers.distanceTo(EliteSquadLeader(s)._state, r.Base)).ToList())
                    {
                        if (r.Squads.Count >= want)
                            break;
                        r.Squads.Add(s); _raidOf[s] = r;
                        StageRaidSquad(s, r);   // (2026-11-26: comes out close by, then walks in)
                    }
                }
                PlaceRaidHqs(r);
                if (r.Squads.Count > before || (before == 0 && r.Squads.Count > 0))
                {
                    string where = Helpers.posToLetterCoord(r.Base.positionX, r.Base.positionY);
                    if (!r.Announced)
                    {   // (2026-12-20, owner: the whole zone hears it, "so others get hyped")
                        r.Announced = true;
                        AnnounceFlagAttack(t, where);
                    }
                    Log.write(TLog.Normal, "[Eol] Base raid on {0} ({1} roamer flags): {2} squads ({3}).", t._name, k, r.Squads.Count,
                        string.Join(", ", r.Squads.Select(s => s._name)));
                }
                else if (k != flagsBefore)
                    Log.write(TLog.Normal, "[Eol] Base raid on {0}: {1} roamer flags, {2} squads.", t._name, k, r.Squads.Count);
            }
            // raids that are over (HQ down, no roamer flags left, the team gone)
            foreach (Team t in _raids.Keys.Where(t => !raided.Contains(t)).ToList())
            {
                foreach (Team s in _raids[t].Squads) ReleaseRaidSquad(_raids[t], s);
                _raids.Remove(t);
                Log.write(TLog.Normal, "[Eol] Base raid on {0} over.", t._name);
            }
        }

        BaseRaid RaidOf(Bot b)
        {
            BaseRaid r;
            return b?._team != null && _raidOf.TryGetValue(b._team, out r) && r.Base != null ? r : null;
        }

        /// <summary>The raided team's roamer flags a raider can take: on the ground, not carried, not already stolen.</summary>
        IEnumerable<Arena.FlagState> StealableFlags(BaseRaid r)
        {
            if (_arena?._flags == null)
                yield break;
            foreach (Arena.FlagState fs in _arena._flags.Values)
                if (IsRoamerFlag(fs) && fs.team == r.Target && fs.carrier == null && FlagInPlay(fs) && !_stolen.ContainsKey(fs))
                    yield return fs;
        }

        /// <summary>The nearest of the raided team's roamer flags on the ground; null = none.</summary>
        Arena.FlagState NearestStealable(BaseRaid r, Bot b, out double dist)
        {
            Arena.FlagState best = null; dist = double.MaxValue;
            foreach (Arena.FlagState fs in StealableFlags(r))
            {
                double d = Helpers.distanceTo(b._state.positionX, b._state.positionY, fs.posX, fs.posY);
                if (d < dist) { dist = d; best = fs; }
            }
            return best;
        }

        /// <summary>A raiding squad's goal (the leader marches on it): a roamer flag of the team's near the squad (or any, once
        /// the HQ is down), else the HQ; null = not raiding.</summary>
        public Helpers.ObjectState RaidGoalFor(Bot b)
        {
            BaseRaid r = RaidOf(b);
            if (r == null || b._state == null)
                return null;
            double d = double.MaxValue;
            Arena.FlagState fs = RaidStealsFlags ? NearestStealable(r, b, out d) : null;
            bool hqUp = r.Hq != null && !r.Hq.IsDead && r.Hq._state != null;
            if (fs != null && (!hqUp || d <= 1800 || d < Helpers.distanceTo(b._state, r.Hq._state)))
                return new Helpers.ObjectState { positionX = fs.posX, positionY = fs.posY };
            if (hqUp)
                return new Helpers.ObjectState { positionX = r.Hq._state.positionX, positionY = r.Hq._state.positionY };
            // (2026-12-20, owner: "they also have to kill the turrets and HQ") the HQ down (or none): its turrets, nearest first
            Vehicle turret = NearestRaidTurret(r, b._state);
            if (turret != null)
                return new Helpers.ObjectState { positionX = turret._state.positionX, positionY = turret._state.positionY };
            if (!RaidStealsFlags)
                return r.Base;   // (nothing standing: the base - where the flags and the players are)
            // (2026-11-26) no base and nothing on the ground: after the players carrying them
            InfServer.Game.Player carrier = NearestRoamerCarrier(r.Target, b._state);
            if (carrier != null)
                return new Helpers.ObjectState { positionX = carrier._state.positionX, positionY = carrier._state.positionY };
            return r.Base;
        }

        /// <summary>A live player of <paramref name="team"/> carrying one of its roamer flags, nearest first; null = none.</summary>
        InfServer.Game.Player NearestRoamerCarrier(Team team, Helpers.ObjectState from)
        {
            InfServer.Game.Player best = null; double bd = double.MaxValue;
            if (_arena?._flags == null)
                return null;
            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                InfServer.Game.Player c = fs.carrier;
                if (!IsRoamerFlag(fs) || fs.team != team || c == null || c.IsDead || c._state == null || !FlagInPlay(fs))
                    continue;
                double d = Helpers.distanceTo(c._state, from);
                if (d < bd) { bd = d; best = c; }
            }
            return best;
        }

        /// <summary>The middle of where <paramref name="team"/>'s roamer flags are (lying or carried); null = none in play.</summary>
        Helpers.ObjectState RoamerFlagsCentre(Team team)
        {
            long sx = 0, sy = 0; int n = 0;
            if (_arena?._flags == null)
                return null;
            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                if (!IsRoamerFlag(fs) || fs.team != team || !FlagInPlay(fs))
                    continue;
                bool carried = fs.carrier != null && fs.carrier._state != null;
                sx += carried ? fs.carrier._state.positionX : fs.posX;
                sy += carried ? fs.carrier._state.positionY : fs.posY;
                n++;
            }
            return n == 0 ? null : new Helpers.ObjectState { positionX = (short)(sx / n), positionY = (short)(sy / n) };
        }

        /// <summary>
        /// (2026-11-26, owner: "they should spawn close to that area and go in") a squad just sent: a staging spot 1,100-1,600
        /// px from the target, on open ground in play and away from players; its bots that no player can see right now are
        /// moved there (the rest walk), and the ones still in the dropship land there (PickDeployLanding).
        /// </summary>
        void StageRaidSquad(Team s, BaseRaid r)
        {
            if (s == null || r?.Base == null)
                return;
            Helpers.ObjectState stage = PickRaidStage(s, r, IsJoinableSquadTeam(s));
            if (stage == null)
            {
                Log.write(TLog.Warning, "[Eol] Flag attack: no staging spot near {0} for {1} - it walks.", r.Target._name, s._name);
                return;
            }
            _raidStage[s] = stage;
            int moved = 0;
            int now = Environment.TickCount;
            foreach (RoamingAttacker b in EliteSquadMembers(s))
            {
                if (b == null || b._state == null || IsDeploying(b) || PlayerNear(b._state.positionX, b._state.positionY, RaidStageSeenRaw))
                    continue;
                Helpers.ObjectState spot = OpenSpotNear(stage.positionX, stage.positionY, 200) ?? stage;
                WarpBot(b, spot);
                try { b.Navigation?.Clear(); } catch { }
                b.DamageImmuneUntilTick = NonZeroTick(now + BotSpawnProtectMs);
                moved++;
            }
            Log.write(TLog.Normal, "[Eol] Flag attack: {0} staged at {1} ({2} bots moved) for {3}.", s._name,
                Helpers.posToLetterCoord(stage.positionX, stage.positionY), moved, r.Target._name);
        }

        /// <summary>(2026-12-20) A landing spot for a squad: RaidStageMin-MaxRaw from the target, in the squad's own direction
        /// (nothing there fits: the spot round it farthest from the other squads' sides), with room for an HQ when it gets one; null = none.</summary>
        Helpers.ObjectState PickRaidStage(Team s, BaseRaid r, bool needHqRoom)
        {
            Random rnd = _rand ?? (_rand = new Random(Environment.TickCount));
            double mid = RaidSliceAngle(r, s), bestApart = -1;
            Helpers.ObjectState best = null;
            for (int tries = 0; tries < 96; tries++)
            {
                // (15 degrees either way first, then 35, then all round)
                double a = tries < 48 ? mid + (rnd.NextDouble() - 0.5) * RaidSliceWidth * (tries < 24 ? 0.33 : 0.78) : rnd.NextDouble() * 2 * Math.PI;
                int dist = RaidStageMinRaw + rnd.Next(RaidStageMaxRaw - RaidStageMinRaw);
                int x = r.Base.positionX + (int)(Math.Cos(a) * dist), y = r.Base.positionY + (int)(Math.Sin(a) * dist);
                if (x < 64 || y < 64 || x > short.MaxValue - 64 || y > short.MaxValue - 64)
                    continue;
                Helpers.ObjectState at = OpenSpotNear((short)x, (short)y, 160);
                if (at == null || NearNewPlayerBuffer(at.positionX, at.positionY)
                    || (_eol != null && (!_eol.IsInAnyActiveSector(at.positionX, at.positionY) || _eol.IsInPioneerDropshipSafeZone(at.positionX, at.positionY)))
                    || PlayerNear(at.positionX, at.positionY, tries < 40 ? RaidStageAwayFromPlayersRaw : RaidStageAwayFromPlayersRaw / 2))
                    continue;
                if (needHqRoom && RaidHqSpotNear(at) == null)
                    continue;
                if (tries < 48)
                    return at;
                double side = Math.Atan2(at.positionY - r.Base.positionY, at.positionX - r.Base.positionX), apart = Math.PI;
                foreach (Team other in r.Squads)
                {
                    Helpers.ObjectState st;
                    if (other == s || !_raidStage.TryGetValue(other, out st) || st == null)
                        continue;
                    double d = Math.Abs(Math.Atan2(st.positionY - r.Base.positionY, st.positionX - r.Base.positionX) - side);
                    apart = Math.Min(apart, Math.Min(d, 2 * Math.PI - d));
                }
                if (apart > bestApart) { bestApart = apart; best = at; }
            }
            return best;
        }

        /// <summary>Where a bot of a sent squad comes out of the dropship (its staging spot); null = not sent.</summary>
        public Helpers.ObjectState RaidStageFor(Bot b)
        {
            Helpers.ObjectState st;
            if (b?._team == null || RaidOf(b) == null || !_raidStage.TryGetValue(b._team, out st) || st == null)
                return null;
            return OpenSpotNear(st.positionX, st.positionY, 200);
        }

        /// <summary>The HQ this bot's squad is raiding (bots shoot HQs like turrets), while one of the team's
        /// roamer flags is close: leave the HQ for now - the flag first.</summary>
        public bool RaidFlagBeforeHq(Bot b, Vehicle v)
        {
            BaseRaid r = RaidOf(b);
            if (!RaidStealsFlags || r == null || !ReferenceEquals(r.Hq, v) || b._state == null)
                return false;
            double d;
            return NearestStealable(r, b, out d) != null && d <= RaidFlagFirstRaw;
        }

        /// <summary>A raiding bot: no territory limit.</summary>
        public bool IsRaidingBot(Bot b) { return RaidOf(b) != null || StolenFlagDropFor(b) != null; }

        /// <summary>Where this bot is taking a stolen flag; null = it carries none.</summary>
        public Helpers.ObjectState StolenFlagDropFor(Bot b)
        {
            if (b == null || _stolen.Count == 0)
                return null;
            foreach (StolenFlag s in _stolen.Values)
                if (ReferenceEquals(s.Carrier, b))
                    return s.Drop;
            return null;
        }

        /// <summary>Raiders next to one of the team's roamer flags on the ground take it.</summary>
        void PollRaidSteals(int now)
        {
            if (!RaidStealsFlags || _raidOf.Count == 0 || _arena == null)
                return;
            foreach (Bot b in _arena.ActiveBots)
            {
                if (b == null || b.IsDead || b.bCondemned || b._state == null || IsDeploying(b))
                    continue;
                BaseRaid r = RaidOf(b);
                if (r == null || StolenFlagDropFor(b) != null)
                    continue;
                foreach (Arena.FlagState fs in StealableFlags(r).ToList())
                {
                    if (Helpers.distanceTo(b._state.positionX, b._state.positionY, fs.posX, fs.posY) > RaidStealRangeRaw)
                        continue;
                    // (2026-12-05, owner: only real players capture flags) the thief carries it off with NO owner (it was the
                        // bot's team's): the robbed team loses it, no bot team ever holds it, players take it as usual
                    fs.oldTeam = fs.team;
                    fs.team = null;
                    fs.carrier = null;
                    fs.lastOperation = Environment.TickCount;
                    Helpers.Object_Flags(_arena.Players, fs);
                    Helpers.ObjectState drop = PickRaidDropSpot(r.Base);
                    _stolen[fs] = new StolenFlag { Fs = fs, Carrier = b, From = r.Target, Drop = drop, Since = now, LastSend = now, SentX = fs.posX, SentY = fs.posY };
                    string name = InfServer.Game.Modules.BotNameModule.GetDisplayName(b);
                    r.Target.sendArenaMessage(string.Format("&{0} grabbed your {1}! Stop them!", name, fs.flag.GeneralData.Name), _config.flag.periodicBong);
                    Log.write(TLog.Normal, "[Eol] Base raid: {0} ({1}) stole {2} from {3}, taking it to {4}.", name, b._team._name,
                        fs.flag.GeneralData.Name, r.Target._name, Helpers.posToLetterCoord(drop.positionX, drop.positionY));
                    break;
                }
            }
        }

        /// <summary>Stolen flags move with their thief; at the drop spot (or the thief down, or too long) they're left there.</summary>
        void PollStolenFlags(int now)
        {
            if (_stolen.Count == 0)
                return;
            foreach (StolenFlag s in _stolen.Values.ToList())
            {
                Arena.FlagState fs = s.Fs;
                if (fs == null || !fs.bActive || fs.carrier != null)
                {   // a player took it back (or it reset)
                    _stolen.Remove(fs);
                    continue;
                }
                Bot b = s.Carrier;
                string where;
                if (b == null || b.IsDead || b.bCondemned || b._state == null)
                {   // the thief is down: the flag lies where it fell
                    _stolen.Remove(fs);
                    // (2026-12-04, owner: "it told him there is 5 flags at the base ... but there was in fact 8") it stayed the
                    // bots' flag, so it never counted for the team ("your flag lies at ..."): it is theirs again
                    GiveStolenFlagBack(fs, s.From);
                    SendFlagState(fs);
                    where = Helpers.posToLetterCoord(fs.posX, fs.posY);
                    s.From?.sendArenaMessage(string.Format("&The thief is down: your {0} lies at {1}.", fs.flag.GeneralData.Name, where), 0);
                    continue;
                }
                if (fs.team != null)
                {   // someone claimed it meanwhile (2026-12-05: a stolen flag is carried with no owner)
                    _stolen.Remove(fs);
                    continue;
                }
                fs.posX = b._state.positionX; fs.posY = b._state.positionY;
                bool there = Helpers.distanceTo(b._state, s.Drop) <= 160, tooLong = now - s.Since > RaidStolenMaxMs;
                if (there || tooLong)
                {
                    if (there) { fs.posX = s.Drop.positionX; fs.posY = s.Drop.positionY; }
                    _stolen.Remove(fs);
                    // (2026-12-04) dumped still inside the base (a stuck thief, or no drop spot found = the HQ): still theirs
                    BaseRaid br;
                    if (s.From != null && _raids.TryGetValue(s.From, out br) && br.Base != null
                        && Helpers.distanceTo(fs.posX, fs.posY, br.Base.positionX, br.Base.positionY) < RaidDropMinFromBaseRaw)
                        GiveStolenFlagBack(fs, s.From);
                    SendFlagState(fs);
                    where = Helpers.posToLetterCoord(fs.posX, fs.posY);
                    s.From?.sendArenaMessage(string.Format("&Your {0} was dumped at {1}. Go get it back!", fs.flag.GeneralData.Name, where), 0);
                    Log.write(TLog.Normal, "[Eol] Base raid: {0} dropped at {1}.", fs.flag.GeneralData.Name, where);
                    continue;
                }
                // (the moving flag: sent every 0.7 s when it has moved)
                int dx = fs.posX - s.SentX, dy = fs.posY - s.SentY;
                if (now - s.LastSend >= 700 && dx * dx + dy * dy > 16 * 16)
                {
                    s.LastSend = now; s.SentX = fs.posX; s.SentY = fs.posY;
                    SendFlagState(fs);
                }
            }
        }

        /// <summary>A stolen roamer flag back to the robbed team (it lies on the ground, nobody carries it).</summary>
        static void GiveStolenFlagBack(Arena.FlagState fs, Team from)
        {
            if (fs == null || from == null || from.ActivePlayerCount == 0 || fs.carrier != null || fs.team == from)
                return;
            fs.oldTeam = fs.team;
            fs.team = from;
        }

        void SendFlagState(Arena.FlagState fs)
        {
            fs.oldPosX = fs.posX; fs.oldPosY = fs.posY;
            Helpers.Object_Flags(_arena.Players, fs);
        }

        /// <summary>Open ground in play, 3,000+ px from the raided base (near another base, flag or point - anywhere else).</summary>
        Helpers.ObjectState PickRaidDropSpot(Helpers.ObjectState hq)
        {
            Random r = _rand ?? (_rand = new Random(Environment.TickCount));
            List<Helpers.ObjectState> spots = new List<Helpers.ObjectState>();
            if (_arena._flags != null)
                foreach (Arena.FlagState f in _arena._flags.Values)
                    if (f != null && f.bActive && f.carrier == null)
                        spots.Add(new Helpers.ObjectState { positionX = f.posX, positionY = f.posY });
            foreach (Vehicle v in _arena.Vehicles)
                if (v != null && !v.IsDead && v._type != null && IsHqVehId(v._type.Id) && v._state != null)
                    spots.Add(v._state);
            for (int tries = 0; tries < 40 && spots.Count > 0; tries++)
            {
                Helpers.ObjectState c = spots[r.Next(spots.Count)];
                double a = r.NextDouble() * 2 * Math.PI; int off = 150 + r.Next(350);
                short x = (short)Math.Max(64, Math.Min(short.MaxValue - 64, c.positionX + Math.Cos(a) * off));
                short y = (short)Math.Max(64, Math.Min(short.MaxValue - 64, c.positionY + Math.Sin(a) * off));
                if (Helpers.distanceTo(x, y, hq.positionX, hq.positionY) < RaidDropMinFromBaseRaw || NearNewPlayerBuffer(x, y)
                    || (_eol != null && _eol.IsInPioneerDropshipSafeZone(x, y)))
                    continue;
                Helpers.ObjectState at = OpenSpotNear(x, y, 120);
                if (at != null && Helpers.distanceTo(at.positionX, at.positionY, hq.positionX, hq.positionY) >= RaidDropMinFromBaseRaw)
                    return at;
            }
            // nothing suitable: straight away from the base, as far as the play area goes
            for (int dist = 4000; dist >= RaidDropMinFromBaseRaw; dist -= 250)
                for (int k = 0; k < 8; k++)
                {
                    double a = r.NextDouble() * 2 * Math.PI;
                    short x = (short)Math.Max(64, Math.Min(short.MaxValue - 64, hq.positionX + Math.Cos(a) * dist));
                    short y = (short)Math.Max(64, Math.Min(short.MaxValue - 64, hq.positionY + Math.Sin(a) * dist));
                    if (NearNewPlayerBuffer(x, y))
                        continue;
                    Helpers.ObjectState at = OpenSpotNear(x, y, 160);
                    if (at != null)
                        return at;
                }
            return new Helpers.ObjectState { positionX = hq.positionX, positionY = hq.positionY };
        }

        /// <summary>(2026-12-20) off: the squads sent are the attack - other squads aren't drawn there too (they would
        /// fight each other outside the base).</summary>
        static readonly bool RaidDrawsRoamers = false;

        /// <summary>The raided bases as extra points of interest for every roaming bot (twice per roamer flag held).</summary>
        List<KeyValuePair<short, short>> RaidPointsOfInterest()
        {
            List<KeyValuePair<short, short>> list = new List<KeyValuePair<short, short>>();
            if (!RaidDrawsRoamers)
                return list;
            foreach (BaseRaid r in _raids.Values)
                if (r.Base != null)
                    for (int i = 0; i < r.Flags * 2; i++)
                        list.Add(new KeyValuePair<short, short>(r.Base.positionX, r.Base.positionY));
            return list;
        }
    }
}
