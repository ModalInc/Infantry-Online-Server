using System;
using System.Collections.Generic;

using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// FLAG ATTACK HQs (2026-12-20, owner: "make it closer ... 5 flags is 6 teams and they spawn around them and we spawn a HQ
    /// for there team, if there is a HQ already on a public team, that gets replaced with this one. UNLESS the public team them
    /// selves is the one holding the 5 flags, then that should not be moved").
    ///   - Only a team with a live HQ and all 5 Eol Roamer flags is attacked (Script_Eol.BaseRaids.cs): each public squad sent after it gets an HQ at its landing spot, so it keeps
    ///     coming back there (a squad with a live HQ respawns round it - Script_Eol.BotDropshipRespawn.cs).
    ///   - An HQ that squad already had somewhere else goes. The HQ of a team that holds roamer flags is never touched.
    ///   - Destroyed = not rebuilt during that attack: the squad comes by dropship again. The attack over: the HQ goes.
    ///   - (owner: "attacking teams have to prioritize the 5 flag team to kill, so they dont end up fighitng eachotehr outside the
    ///     base ... they also have to kill the turrets and HQ") an attacking squad fights only that team - its players, bots,
    ///     turrets and HQ. Every other bot team and the attackers leave each other alone while it lasts; another team's player
    ///     is only fought back.
    /// </summary>
    public partial class Script_Eol
    {
        /// <summary>The HQ each attacking squad got (a destroyed one stays in here until the attack is over: no second one).</summary>
        readonly Dictionary<Team, Vehicle> _raidHq = new Dictionary<Team, Vehicle>();

        /// <summary>The landing spots go round the target in six slices, filled in this order so few squads are spread out too.</summary>
        static readonly int[] RaidSliceOrder = { 0, 2, 4, 1, 3, 5 };
        const double RaidSliceWidth = Math.PI / 3;

        /// <summary><paramref name="self"/> is attacking a flag team and <paramref name="other"/> isn't that team.</summary>
        public bool RaidLeavesAlone(Team self, Team other)
        {
            BaseRaid r;
            return _raidOf.Count > 0 && self != null && _raidOf.TryGetValue(self, out r) && r.Target != other;
        }

        /// <summary>The same for a player: an attacker passes by a player of any other team, unless they just shot it.</summary>
        public bool RaidIgnoresPlayer(Bots.Bot b, InfServer.Game.Player p)
        {
            return b != null && p != null && RaidLeavesAlone(b._team, p._team)
                && !(ReferenceEquals(b.LastHurtBy, p) && Environment.TickCount - b.LastHurtTick < 5000);
        }

        /// <summary>The flag team's nearest live turret to a spot; null = none left.</summary>
        Vehicle NearestRaidTurret(BaseRaid r, Helpers.ObjectState from)
        {
            int now = Environment.TickCount;
            if (r.TurretsAt == 0 || now - r.TurretsAt >= 2000)
            {
                r.TurretsAt = NonZeroTick(now);
                r.Turrets.Clear();
                foreach (Vehicle v in _arena.Vehicles)
                    if (v is Computer c && c._primaryGun != null && v._team == r.Target && !v.IsDead && !v.bCondemned && v._state != null)
                        r.Turrets.Add(v);
            }
            Vehicle best = null; double bd = double.MaxValue;
            foreach (Vehicle v in r.Turrets)
            {
                if (v.IsDead || v.bCondemned || v._state == null)
                    continue;
                double d = Helpers.distanceTo(from, v._state);
                if (d < bd) { bd = d; best = v; }
            }
            return best;
        }

        bool RaidHqAlive(Team s)
        {
            Vehicle v;
            return s != null && _raidHq.TryGetValue(s, out v) && v != null && !v.IsDead && !v.bCondemned;
        }

        /// <summary>The squad is off the attack: back to roaming, its attack HQ goes.</summary>
        void ReleaseRaidSquad(BaseRaid r, Team s)
        {
            _raidOf.Remove(s);
            _raidStage.Remove(s);
            r.Slice.Remove(s);
            if (RaidHqAlive(s))
                EnqueueVehicleDespawn(_raidHq[s]);
            _raidHq.Remove(s);
        }

        /// <summary>The direction (radians, from the target) this squad comes from.</summary>
        double RaidSliceAngle(BaseRaid r, Team s)
        {
            int slice;
            if (!r.Slice.TryGetValue(s, out slice))
            {
                slice = RaidSliceOrder[r.Slice.Count % RaidSliceOrder.Length];
                foreach (int k in RaidSliceOrder)
                    if (!r.Slice.ContainsValue(k)) { slice = k; break; }
                r.Slice[s] = slice;
            }
            return r.Turn + slice * RaidSliceWidth;
        }

        /// <summary>Room for an HQ on or next to a landing spot, in a straight clear walk from it; null = none.</summary>
        Helpers.ObjectState RaidHqSpotNear(Helpers.ObjectState stage)
        {
            for (int ring = 0; ring <= 144; ring += 48)
                for (int k = 0; k < (ring == 0 ? 1 : 8); k++)
                {
                    int x = stage.positionX + (int)(Math.Cos(k * Math.PI / 4) * ring), y = stage.positionY + (int)(Math.Sin(k * Math.PI / 4) * ring);
                    if (x < 64 || y < 64 || x > short.MaxValue - 64 || y > short.MaxValue - 64 || !AreaOpen(x, y, ObjectiveHqClearRaw))
                        continue;
                    short sx = (short)x, sy = (short)y;
                    if (!InPlayArea(sx, sy, 0) || InNoBotSpawnBuilding(sx, sy) || NearKothArena(x, y, KothArenaHqGap)
                        || (_eol != null && _eol.IsInPioneerDropshipSafeZone(sx, sy))
                        || (ring > 0 && !WideLineClear(stage.positionX, stage.positionY, sx, sy)))
                        continue;
                    bool taken = false;
                    foreach (Vehicle v in _arena.getVehiclesInRange(x, y, 160))
                        if (v is Computer && !v.IsDead && !v.bCondemned) { taken = true; break; }
                    if (!taken)
                        return new Helpers.ObjectState { positionX = sx, positionY = sy };
                }
            return null;
        }

        /// <summary>An HQ for each public squad on this attack that had none yet.</summary>
        void PlaceRaidHqs(BaseRaid r)
        {
            VehInfo info = _arena._server._assets.getVehicleByID(_hqVehId);
            if (info == null)
                return;
            foreach (Team s in r.Squads)
            {
                if (_raidHq.ContainsKey(s) || !IsJoinableSquadTeam(s) || SquadHumans(s) > 0 || s == r.Target || RoamerFlagsHeld(s) > 0)
                    continue;
                Helpers.ObjectState stage, at = null;
                if (_raidStage.TryGetValue(s, out stage) && stage != null)
                    at = RaidHqSpotNear(stage);
                if (at == null && (stage = PickRaidStage(s, r, true)) != null)
                    at = RaidHqSpotNear(stage);
                if (at == null)
                {
                    Log.write(TLog.Warning, "[Eol] Flag attack: no room for {0}'s HQ near {1} - trying again.", s._name, r.Target._name);
                    continue;
                }
                // the HQ it already had is replaced by this one
                foreach (Vehicle v in new List<Vehicle>(_arena.Vehicles))
                    if (IsAnyHqVeh(v) && v._team == s && !v.IsDead && !v.bCondemned && !IsVehicleDespawnQueued(v))
                    {
                        EnqueueVehicleDespawn(v);
                        if (v._state != null)
                            Log.write(TLog.Normal, "[Eol] Flag attack: {0}'s old HQ at {1} goes.", s._name, Helpers.posToLetterCoord(v._state.positionX, v._state.positionY));
                    }
                Vehicle hq = _arena.newVehicle(info, s, null, at);
                if (hq == null || hq.IsDead || hq.bCondemned)
                    continue;
                _raidHq[s] = hq;
                _raidStage[s] = at;
                Log.write(TLog.Normal, "[Eol] Flag attack: HQ for {0} at {1},{2} ({3}), {4:0} tiles from {5}.", s._name, at.positionX / 16, at.positionY / 16,
                    Helpers.posToLetterCoord(at.positionX, at.positionY), Helpers.distanceTo(at, r.Base) / 16, r.Target._name);
            }
        }

        /// <summary>(2026-12-20, owner) Told to the whole zone when the attack squads are sent. Three lines: long ones wrap.</summary>
        void AnnounceFlagAttack(Team t, string where)
        {
            _arena.sendArenaMessage(string.Format("&{0} has captured all {1} flags! Their base is at {2}.", t._name, RaidFlagsNeeded, where), _config.flag.periodicBong);
            _arena.sendArenaMessage(string.Format("&{0}, prepare to defend it - attack squads have been sent!", t._name));
            _arena.sendArenaMessage(string.Format("&{0} will receive a bonus reward for holding all {1} flags.", t._name, RaidFlagsNeeded));
        }

        /// <summary>(2026-12-20, owner: "a bonus reward for holding 5 flags ... show it separately ... half of the full 5 flag
        /// reward") The share of what the 5 Eol Roamers alone pay that comes on top, on its own line, at every flag reward.</summary>
        const double FiveFlagBonusShare = 0.5;

        /// <summary>Pays the 5-flag bonus to a team; the amounts are the roamers' own base sums from rewards() (before the
        /// multipliers). Returns false when it doesn't hold them all, or has no live HQ (2026-12-20, owner: "a live hq is needed").</summary>
        bool PayFiveFlagBonus(Team t, int roamers, int baseCash, int baseExp, int basePoints)
        {
            if (roamers < RaidFlagsNeeded)
                return false;
            Vehicle hq = FindHqVehicleForTeam(t);
            if (hq == null || hq.IsDead || hq.bCondemned)
                return false;
            int weight = roamers * RoamerFlagWeight;
            int cash = (int)Math.Round(ScaleEolFlagPeriodicReward(baseCash, weight) * EolFlagCashExpFactor * FiveFlagBonusShare);
            int exp = (int)Math.Round(ScaleEolFlagPeriodicReward(baseExp, weight) * EolFlagCashExpFactor * FiveFlagBonusShare);
            int points = (int)Math.Round(ScaleEolFlagPeriodicReward(basePoints, weight) * FiveFlagBonusShare);
            t.sendArenaMessage(string.Format("&5-FLAG BONUS (Cash={0} Experience={1} Points={2}) for holding all {3} flags!", cash, exp, points, RaidFlagsNeeded));
            foreach (InfServer.Game.Player p in t.ActivePlayers)
            {
                p.Cash += ApplyEolLifetimeRewardScale(p, cash);
                p.Experience += ApplyEolLifetimeRewardScale(p, exp);
                p.BonusPoints += ApplyEolLifetimeRewardScale(p, points);
                p.syncState();
            }
            Log.write(TLog.Normal, "[Eol] 5-flag bonus for {0}: cash {1}, exp {2}, points {3}.", t._name, cash, exp, points);
            return true;
        }

        /// <summary>*flagtest [off] (moderators): your team gets every Eol Roamer flag, laid down round you - to try the
        /// flag attack without collecting them. off = they belong to nobody again.</summary>
        bool TryFlagTestCommand(InfServer.Game.Player player, string cmd, string payload)
        {
            if (!cmd.Equals("flagtest"))
                return false;
            if (!IsEolModerator(player))
            {
                player.sendMessage(-1, "Moderators only.");
                return true;
            }
            bool off = (payload ?? "").Trim().Equals("off", StringComparison.OrdinalIgnoreCase);
            if (_arena?._flags == null || (!off && (player.IsSpectator || player.IsDead || player._team == null || player._state == null
                || !InPlayArea(player._state.positionX, player._state.positionY, 0))))
            {
                player.sendMessage(-1, "Stand on the map (not in spec or the dropship) and try again.");
                return true;
            }
            int n = 0;
            foreach (Arena.FlagState fs in _arena._flags.Values)
            {
                if (!IsRoamerFlag(fs) || fs.carrier != null || !fs.bActive)
                    continue;
                fs.oldTeam = fs.team;
                fs.team = off ? null : player._team;
                if (!off)
                {
                    Helpers.ObjectState at = OpenSpotNear(player._state.positionX, player._state.positionY, 200) ?? player._state;
                    fs.posX = at.positionX; fs.posY = at.positionY;
                }
                SendFlagState(fs);
                n++;
            }
            _tickRaids = 0;   // (the attack is worked out on the next poll)
            player.sendMessage(0, off ? "&Flag test off: the roamer flags belong to nobody." : "&Flag test: your team holds " + n + " roamer flags.");
            return true;
        }
    }
}
