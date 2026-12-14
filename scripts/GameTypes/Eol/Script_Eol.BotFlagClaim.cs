using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>Server-side flag capture for script bots (no <see cref="CS_PlayerFlag"/> / player carrier).</summary>
    public partial class Script_Eol
    {
        static readonly Regex FlagSkillAtReq = new Regex(@"@(\d+)", RegexOptions.Compiled);
        static readonly Regex FlagSkillHashReq = new Regex(@"#(\d+)", RegexOptions.Compiled);

        /// <summary>Human player teams only — bot factions hold flags visually but never earn periodic payouts.</summary>
        bool TeamQualifiesForFlagRewards(Team team)
        {
            // (2026-11-18, owner: "if you are on a bot team and have flags, there is no rewards ... so the real human
            // players get the rewards") a bot team with players on it is paid like any team - only its players get it
            // (the payout loops over ActivePlayers); a bot team with nobody on it still gets nothing
            return team != null && (!IsManagedEolBotFactionTeam(team) || team.ActivePlayerCount > 0);
        }

        /// <summary>
        /// Raise bot exp/points to satisfy this flag's SkillLogic @ / # gates (from flaginfo).
        /// Class (%) and attribute (-) gates still use the vehicle class / skills.
        /// </summary>
        static void EnsureBotMeetsFlagExpPointsGates(Bot bot, Arena.FlagState fs)
        {
            if (bot == null || fs?.flag == null)
                return;

            string skill = fs.flag.FlagData.SkillLogic;
            if (string.IsNullOrWhiteSpace(skill) || skill == "\"\"")
                return;

            int needExp = 0;
            foreach (Match m in FlagSkillAtReq.Matches(skill))
            {
                int v;
                if (int.TryParse(m.Groups[1].Value, out v) && v > needExp)
                    needExp = v;
            }
            int needPts = 0;
            foreach (Match m in FlagSkillHashReq.Matches(skill))
            {
                int v;
                if (int.TryParse(m.Groups[1].Value, out v) && v > needPts)
                    needPts = v;
            }

            if (needExp > bot._experience)
                bot._experience = needExp;
            if (needPts > bot._killPoints)
                bot._killPoints = needPts;
        }

        /// <summary>
        /// Active on-map flag belonging to <paramref name="team"/> — same rules as the client team list
        /// (bActive + team id), not only object reference.
        /// </summary>
        /// <summary>
        /// (2026-11-18, owner: "make sure the amount of flags they have is accurately captured in the team, yesterday i
        /// saw ... 10 ... flags held, but it was not the case") a flag counts for its team only while it's in play: up and
        /// lying in an open sector, or carried by a live player / bot that is in one. Flags left behind in a sector that
        /// closed (radiation) kept their owner and were counted - and shown in the team list - forever.
        /// </summary>
        bool FlagInPlay(Arena.FlagState fs)
        {
            if (fs == null || !fs.bActive)
                return false;
            if (_eol == null)
                return true;
            if (fs.carrier != null)
                return !fs.carrier.IsDead && fs.carrier._state != null && _eol.IsInAnyActiveSector(fs.carrier._state.positionX, fs.carrier._state.positionY);
            return _eol.IsInAnyActiveSector(fs.posX, fs.posY);
        }

        int _tickOffSectorFlags;

        /// <summary>Every 15 s: an owned flag lying outside the open sectors goes back to no owner, and every client is
        /// told - so the team list's flag count (the client counts the flags' owners) is right too.</summary>
        void PollOffSectorFlags(int now)
        {
            if (_arena == null || _arena._flags == null || _eol == null || now - _tickOffSectorFlags < 15000)
                return;
            _tickOffSectorFlags = now;
            int cleared = 0;
            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                if (fs == null || !fs.bActive || fs.team == null || fs.carrier != null)
                    continue;
                if (_eol.IsInAnyActiveSector(fs.posX, fs.posY))
                    continue;
                fs.team = null;
                Helpers.Object_Flags(_arena.Players, fs);
                cleared++;
            }
            if (cleared > 0)
                Log.write(TLog.Normal, "[Eol] {0} flag(s) in closed sectors lost their owner (not in play).", cleared);
        }

        /// <summary>
        /// (2026-11-19, owner: "make it so no flags are showing on the map in sector B/C.. i had a complaint someone said its
        /// confusing. so it looks like only sector A is alive") a flag lying in a closed sector (not carried) is taken off the
        /// map - inactive, no owner - and every client is sent the flag list again without it (the engine has no packet that
        /// hides just one flag: the clients' flags are cleared and the visible ones resent). It comes back when its sector
        /// opens (PollMissingFlags spawns it then). Only once the sector layout is set. Returns how many were hidden.
        /// </summary>
        int HideFlagsInClosedSectors()
        {
            if (_arena == null || _arena._flags == null || _eol == null || !_eol.MatchSectorPlayReady)
                return 0;
            // (2026-11-26, owner: "make sure that the eol roamers flags do NOT reset if you get a kill") hiding re-sends every
            // flag to every client, and that restarts the drop timer of every carried flag - a roamer carrier's too (a carrier
            // killed in a closed part dropped his flag there, and the hide restarted everybody's timers). Now a flag in a
            // closed part is moved to an open spot of its own box and only that flag is sent; the full hide only runs while
            // nobody is carrying a roamer flag (otherwise it waits - the flag just loses its owner, PollOffSectorFlags).
            List<Arena.FlagState> toHide = new List<Arena.FlagState>();
            bool roamerCarried = false;
            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                if (fs == null || fs.flag == null || !fs.bActive)
                    continue;
                if (fs.carrier != null)
                {
                    if (IsRoamerFlag(fs.flag)) roamerCarried = true;
                    continue;
                }
                // (2026-12-10, owner: "make sure no roamers spawn in the KOTH arena") a flag lying in the KOTH arena is moved too
                if (_eol.IsInAnyActiveSector(fs.posX, fs.posY) && !NearKothArena(fs.posX, fs.posY, 32)
                    && (!IsRoamerFlag(fs.flag) || RoamerSpotReachable(fs.posX, fs.posY)))
                    continue;
                short ox, oy;
                Helpers.ObjectState near = IsRoamerFlag(fs.flag) ? NearestRoamerSpot(fs.posX, fs.posY) : null;
                if (near != null)
                {   // (2026-12-14) a roamer off the reachable ground (pocket, wall, KOTH arena): the nearest open spot
                    fs.team = null;
                    fs.oldTeam = null;
                    fs.posX = near.positionX; fs.posY = near.positionY; fs.oldPosX = near.positionX; fs.oldPosY = near.positionY;
                    Helpers.Object_Flags(_arena.Players, fs);
                    continue;
                }
                if (FindOpenSpotInFlagBox(fs, out ox, out oy))
                {
                    fs.team = null;
                    fs.oldTeam = null;
                    fs.posX = ox; fs.posY = oy; fs.oldPosX = ox; fs.oldPosY = oy;
                    Helpers.Object_Flags(_arena.Players, fs);
                    continue;
                }
                toHide.Add(fs);
            }
            if (toHide.Count == 0 || roamerCarried)
                return 0;
            int n = 0;
            foreach (Arena.FlagState fs in toHide)
            {
                fs.bActive = false;
                fs.team = null;
                fs.oldTeam = null;
                n++;
            }
            if (n > 0)
            {
                List<Arena.FlagState> shown = new List<Arena.FlagState>();
                foreach (Arena.FlagState fs in _arena._flags.Values)
                    if (fs != null && fs.bActive)
                        shown.Add(fs);
                Helpers.Object_FlagsReset(_arena.Players);
                if (shown.Count > 0)
                    Helpers.Object_Flags(_arena.Players, shown);
            }
            return n;
        }

        /// <summary>(2026-11-22) An Eol Roamer flag (Alpha / Beta / Cappa / Delta, every sector's copy).</summary>
        static bool IsRoamerFlag(LioInfo.Flag f)
        {
            string n = f == null ? null : f.GeneralData.Name;
            return n != null && n.IndexOf("Roamer", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>(2026-11-22, owner: flags reset every reward, the roamers never) each flag that is not a roamer goes back to
        /// no owner and respawns on an open spot of its box, sent on its own - the roamers and their carriers' drop timers are
        /// left alone. A flag with no open spot (or that can't spawn now) stays where it is, unowned.</summary>
        void ResetFlagsExceptRoamers()
        {
            if (_arena == null || _arena._flags == null)
                return;
            foreach (Arena.FlagState fs in new List<Arena.FlagState>(_arena._flags.Values))
            {
                if (fs == null || fs.flag == null || IsRoamerFlag(fs.flag))
                    continue;
                bool wasActive = fs.bActive;
                fs.oldTeam = null;
                fs.team = null;
                fs.carrier = null;
                fs.lastOperation = 0;
                short openX, openY;
                if (FindOpenSpotInFlagBox(fs, out openX, out openY))
                {
                    fs.bActive = false;
                    _arena.flagSpawn(fs);
                    if (fs.bActive && _eol != null && _eol.MatchSectorPlayReady && !_eol.IsInAnyActiveSector(fs.posX, fs.posY))
                    {
                        fs.posX = openX; fs.posY = openY; fs.oldPosX = openX; fs.oldPosY = openY;
                        Helpers.Object_Flags(_arena.Players, fs);
                    }
                    if (fs.bActive || !wasActive)
                        continue;
                    fs.bActive = true;   // (couldn't spawn now: left where it was)
                }
                if (fs.bActive)
                    Helpers.Object_Flags(_arena.Players, fs);
            }
        }

        /// <summary>(2026-11-22) A random spot in the flag's spawn box that is in an open sector, not blocked, on ground the flag
        /// may sit on (its droppable terrains). False = none found (the box's open part is too small - don't spawn it).</summary>
        bool FindOpenSpotInFlagBox(Arena.FlagState fs, out short x, out short y)
        {
            x = y = 0;
            if (fs?.flag == null || _arena == null)
                return false;
            int lx = _arena._server._assets.Level.OffsetX * 16, ly = _arena._server._assets.Level.OffsetY * 16;
            int cx = fs.flag.GeneralData.OffsetX - lx, cy = fs.flag.GeneralData.OffsetY - ly;
            int hw = fs.flag.GeneralData.Width / 2, hh = fs.flag.GeneralData.Height / 2;
            if (_eol == null || !_eol.MatchSectorPlayReady)
            {   // (no sector layout yet: wherever the engine puts it)
                x = (short)cx; y = (short)cy;
                return true;
            }
            int maxX = _arena._levelWidth * 16 - 17, maxY = _arena._levelHeight * 16 - 17;
            bool roamer = IsRoamerFlag(fs.flag);
            for (int i = 0; i < (hw == 0 && hh == 0 ? 1 : 600); i++)
            {
                int px = Math.Max(16, Math.Min(maxX, cx + (hw > 0 ? _arena._rand.Next(-hw, hw + 1) : 0)));
                int py = Math.Max(16, Math.Min(maxY, cy + (hh > 0 ? _arena._rand.Next(-hh, hh + 1) : 0)));
                if (!_eol.IsInAnyActiveSector((short)px, (short)py) || _arena.getTile(px, py).Blocked)
                    continue;
                if (NearKothArena(px, py, 32))
                    continue;   // (2026-12-10, owner) never in the KOTH arena
                // (2026-12-14, owner: "make sure they spawn in places they can get people to grab them. and NOT in koth arena")
                // a roamer only on the main walkable ground (no sealed pocket, roof, wall or green), with room round it
                if (roamer && (!EolRoads.OnMainArea(px, py) || EolRoads.ClearanceAt(px, py) < RoamerSpawnClearTiles))
                    continue;
                int terr = _arena.getTerrainID(px, py);
                if (terr < 0 || terr > 15 || fs.flag.FlagData.FlagDroppableTerrains[terr] != 1)
                    continue;
                x = (short)px; y = (short)py;
                return true;
            }
            return false;
        }

        /// <summary>(2026-12-14) tiles of open ground a roamer needs round its spawn spot (1 = touching a wall).</summary>
        const int RoamerSpawnClearTiles = 2;

        /// <summary>(2026-12-14) a roamer lying here can be reached on foot: main walkable ground, open sector, not the KOTH arena.</summary>
        bool RoamerSpotReachable(int px, int py)
        {
            return EolRoads.OnMainArea(px, py) && !NearKothArena(px, py, 32)
                && (_eol == null || _eol.IsInAnyActiveSector((short)px, (short)py));
        }

        /// <summary>(2026-12-14) the nearest open road spot (2 tiles of room, up to 40 tiles away) a roamer can lie on; null = none.</summary>
        Helpers.ObjectState NearestRoamerSpot(int px, int py)
        {
            Helpers.ObjectState s = EolRoads.OpenSpotNear(px, py, RoamerSpawnClearTiles, 40);
            if (s == null || !RoamerSpotReachable(s.positionX, s.positionY))
                return null;
            return s;
        }

        /// <summary>Any part of the flag's spawn area (its centre or a corner) in an open sector.</summary>
        bool FlagAreaTouchesOpenSector(Arena.FlagState fs)
        {
            if (_eol == null || !_eol.MatchSectorPlayReady || fs?.flag == null)
                return true;
            int lx = _arena._server._assets.Level.OffsetX * 16, ly = _arena._server._assets.Level.OffsetY * 16;
            int cx = fs.flag.GeneralData.OffsetX - lx, cy = fs.flag.GeneralData.OffsetY - ly;
            int hw = fs.flag.GeneralData.Width / 2, hh = fs.flag.GeneralData.Height / 2;
            // (2026-12-14) a grid over the box, not just its centre and corners: the roamer strips run the map's full height,
            // so their corners are in the edge walls - Eol Roamer India (centre not in a sector) never spawned
            for (int gx = 0; gx <= 8; gx++)
                for (int gy = 0; gy <= 8; gy++)
                {
                    int px = cx - hw + (2 * hw) * gx / 8, py = cy - hh + (2 * hh) * gy / 8;
                    if (_eol.IsInAnyActiveSector((short)Math.Max(0, Math.Min(short.MaxValue, px)), (short)Math.Max(0, Math.Min(short.MaxValue, py))))
                        return true;
                    if (hw == 0 && hh == 0)
                        return false;
                }
            return false;
        }

        static bool TeamOwnsArenaFlag(Team team, Arena.FlagState fs)
        {
            if (team == null || fs == null || !fs.bActive || fs.team == null)
                return false;
            if (fs.team == team)
                return true;
            return fs.team._id == team._id;
        }

        Arena.FlagState FindActiveFlagNear(short x, short y, int rangeRaw)
        {
            if (_arena == null || _arena._flags == null)
                return null;

            long rangeSq = (long)rangeRaw * rangeRaw;
            Arena.FlagState best = null;
            long bestDsq = long.MaxValue;

            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                if (fs == null || !fs.bActive)
                    continue;

                long dx = (long)fs.posX - x;
                long dy = (long)fs.posY - y;
                long dsq = dx * dx + dy * dy;
                if (dsq > rangeSq || dsq >= bestDsq)
                    continue;

                best = fs;
                bestDsq = dsq;
            }

            return best;
        }

        /// <summary>
        /// Assign <paramref name="fs"/> to <paramref name="bot"/>._team via Arena claim path
        /// (SkillLogic / points / exp / class / pickup delay / range — same gates as players).
        /// </summary>
        /// <summary>(2026-12-05, owner) only real players capture flags (the base raids still carry flags off - unowned).</summary>
        public const bool BotsMayCaptureFlags = false;

        public bool TryBotClaimFlag(Bot bot, Arena.FlagState fs, bool force = false)
        {
            // (2026-12-05, owner: "there was only 5 showing in the team list but there was actually 10. even in ?flags ...
            // make it so bots cant capture flags ... only real players") bots never own a flag any more
            if (!BotsMayCaptureFlags)
                return false;
            if (_arena == null || bot == null || bot.IsDead || fs == null || !fs.bActive || bot._team == null)
                return false;
            if (!IsManagedEolBotFactionTeam(bot._team))
                return false;
            if (fs.team == bot._team)
                return false;

            // Static (FlagCarriable==0) and holdable flags both claim in place for bots —
            // own-on-carry / own-on-drop from flaginfo still gates via Arena.flagClaimByBot.
            if (!force)
                EnsureBotMeetsFlagExpPointsGates(bot, fs);

            return _arena.flagClaimByBot(bot, fs, force);
        }

        /// <summary>Live raider captain near the current collective objective claims that flag if not already owned.</summary>
        void TryRaiderClaimCurrentFlagObjective()
        {
            if (!_pirateRaidWaveActive || !RaiderCollectiveRoamValid || _bots == null)
                return;

            Arena.FlagState fs = FindActiveFlagNear(RaiderCollectiveRoamX, RaiderCollectiveRoamY, RaiderHordeGroupArrivalRaw);
            if (fs == null)
                return;
            if (fs.team == botTeam4)
                return;

            foreach (Bot b in _bots)
            {
                if (b == null || b.IsDead || b._team != botTeam4)
                    continue;
                // Captains only — roamers / grunts must not capture.
                if (!(b is RoamingCaptain))
                    continue;
                if (!TryBotClaimFlag(b, fs))
                    continue;

                _arena.sendArenaMessage(
                    string.Format("&Pirate raiders have captured a flag at {0}.",
                        Helpers.posToLetterCoord(fs.posX, fs.posY)),
                    _config.flag.periodicBong);
                return;
            }
        }

        const short BotTauntProjDefenseRaiderA = 1260;
        const short BotTauntProjDefenseRaiderB = 1261;
        const short BotTauntProjAlienA = 1262;
        const short BotTauntProjAlienB = 1263;

        /// <summary>GG/EZ-style taunt at the victim's death position when a bot gets a kill (player or bot).</summary>
        /// <summary>Local 2026-11-14: off - real players don't drop GG/EZ grenades on you; bots shouldn't either.</summary>
        public const bool BotKillTauntsEnabled = false;

        void QueueBotKillTauntExplosion(Bot killerBot, short posX, short posY)
        {
            if (!BotKillTauntsEnabled || _arena == null || killerBot == null)
                return;

            short projId;
            if (killerBot is AlienHorde || IsAlienBotTeam(killerBot._team))
                projId = (_rand.Next(0, 2) == 0) ? BotTauntProjAlienA : BotTauntProjAlienB;
            else if (killerBot is BasicDefense || killerBot is Captain || killerBot is Engineer
                || killerBot is RoamingAttacker || killerBot is RoamingCaptain
                || IsDefenseBotTeam(killerBot._team) || IsRoamBotTeam(killerBot._team))
                projId = (_rand.Next(0, 2) == 0) ? BotTauntProjDefenseRaiderA : BotTauntProjDefenseRaiderB;
            else
                // Any other bot kill still taunts (soft-mimic ids / unknown teams).
                projId = (_rand.Next(0, 2) == 0) ? BotTauntProjDefenseRaiderA : BotTauntProjDefenseRaiderB;

            EnqueueExplosionRoute(projId, posX, posY, 0, 0, (ushort)killerBot._id);
        }

        /// <summary>GG/EZ taunt when a bot kills a player — uses death packet coords when available.</summary>
        void QueueBotKillTauntExplosion(Bot killerBot, InfServer.Game.Player victim, CS_VehicleDeath deathUpdate)
        {
            if (killerBot == null || victim == null)
                return;
            if (victim._team != null && killerBot._team != null && victim._team == killerBot._team)
                return;

            short posX;
            short posY;
            if (deathUpdate != null)
            {
                posX = deathUpdate.positionX;
                posY = deathUpdate.positionY;
            }
            else
            {
                posX = victim._state.positionX;
                posY = victim._state.positionY;
            }

            QueueBotKillTauntExplosion(killerBot, posX, posY);
        }
    }
}
