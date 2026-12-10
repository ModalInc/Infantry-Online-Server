using System;
using System.Collections.Generic;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-10, owner: "there shouldnt ever be bots stuck in doors. or stuck in weird pockets of the map") a foot bot in a
    /// walled-off pocket, or standing inside physics (a wall, green) for a few seconds, is put back on the nearest road point.
    /// The road network itself (EolRoads) is built from the loaded map at start.
    /// </summary>
    public partial class Script_Eol
    {
        const int RoadRescueCheckMs = 1000, RoadRescuePocketMs = 2000, RoadRescueWallMs = 3000;
        readonly Dictionary<Bots.Bot, int> _roadBadSince = new Dictionary<Bots.Bot, int>();
        int _tickRoadRescue;

        int _tickClumpReport, _tickRoadStats;

        /// <summary>(2026-12-10, owner: screenshots of bot "blobs") every 10 s: groups of 4+ live foot bots packed within 48 px are
        /// logged with where they are, their teams and what each brain is doing; every 30 s: how the road network is used.</summary>
        void PollBotDiagnostics(int now)
        {
            try
            {
                if (now - _tickRoadStats >= 30000)
                {
                    _tickRoadStats = now;
                    Log.write(TLog.Normal, "[roads] last 30 s: {0} trips planned by road ({1} no route, avg {2:0} points), {3} road hops ({4} through doorways), {5} re-plans, {6} direct moves, {7} spacing nudges",
                        EolRoads.StatPlans, EolRoads.StatNoRoute, EolRoads.StatPlans > 0 ? (double)EolRoads.StatPathLen / Math.Max(1, EolRoads.StatPlans - EolRoads.StatNoRoute) : 0,
                        EolRoads.StatHops, EolRoads.StatDoorHops, EolRoads.StatReplans, EolRoads.StatDirect, EolRoads.StatSpread);
                    EolRoads.StatPlans = EolRoads.StatNoRoute = EolRoads.StatHops = EolRoads.StatReplans = EolRoads.StatDoorHops = EolRoads.StatSpread = EolRoads.StatDirect = 0;
                    EolRoads.StatPathLen = 0;
                }
                if (now - _tickClumpReport < 10000)
                    return;
                _tickClumpReport = now;
                List<Bots.Bot> live = new List<Bots.Bot>();
                foreach (Bots.Bot b in _arena.ActiveBots)
                    if (b != null && !b.IsDead && b._state != null && b._type != null && b._type.Weight < 90000 && b.SeatVehicle == null)
                        live.Add(b);
                HashSet<Bots.Bot> used = new HashSet<Bots.Bot>();
                int reported = 0;
                foreach (Bots.Bot b in live)
                {
                    if (used.Contains(b) || reported >= 4) continue;
                    List<Bots.Bot> clump = new List<Bots.Bot>();
                    foreach (Bots.Bot o in live)
                        if (!used.Contains(o) && Helpers.distanceTo(b._state, o._state) <= 48) clump.Add(o);
                    if (clump.Count < 4) continue;
                    foreach (Bots.Bot o in clump) used.Add(o);
                    reported++;
                    Dictionary<string, int> teams = new Dictionary<string, int>();
                    foreach (Bots.Bot o in clump) { string tn = o._team != null ? o._team._name : "?"; int c; teams.TryGetValue(tn, out c); teams[tn] = c + 1; }
                    List<string> parts = new List<string>();
                    foreach (KeyValuePair<string, int> kv in teams) parts.Add(kv.Value + " " + kv.Key);
                    Log.write(TLog.Normal, "[clump] {0} bots within 3 tiles at {1},{2}: {3}", clump.Count, b._state.positionX / 16, b._state.positionY / 16, string.Join(", ", parts));
                    foreach (Bots.Bot o in clump)
                    {
                        double sp = Math.Sqrt((double)o._state.velocityX * o._state.velocityX + (double)o._state.velocityY * o._state.velocityY);
                        Log.write(TLog.Normal, "[clump]   {0} ({1}, {2}) speed {3:0} - {4}", InfServer.Game.Modules.BotNameModule.GetDisplayName(o),
                            o._team != null ? o._team._name : "?", o._type.Name, sp, EolBotBrain.Describe(o));
                    }
                }
            }
            catch (Exception ex) { SafeLog("bot diagnostics", ex); }
        }

        void PollBotRoadRescue(int now)
        {
            PollBotDiagnostics(now);
            if (!EolRoads.Ready || now - _tickRoadRescue < RoadRescueCheckMs)
                return;
            _tickRoadRescue = now;
            try
            {
                List<Bots.Bot> gone = null;
                foreach (Bots.Bot b in _arena.ActiveBots)
                {
                    if (b == null || b.IsDead || b._state == null || b._type == null || b._type.Weight >= 90000 || b.SeatVehicle != null)
                        continue;
                    int x = b._state.positionX, y = b._state.positionY;
                    bool pocket = EolRoads.InTrapPocket(x, y);
                    bool inWall = !pocket && _arena.getTile(x, y).Blocked && !EolRoads.OnMainArea(x, y)
                        && _arena._server._assets.Level.PhysicsLow[_arena.getTile(x, y).Physics] < 40;
                    if (!pocket && !inWall)
                    {
                        _roadBadSince.Remove(b);
                        continue;
                    }
                    int since;
                    if (!_roadBadSince.TryGetValue(b, out since)) { _roadBadSince[b] = now; continue; }
                    if (now - since < (pocket ? RoadRescuePocketMs : RoadRescueWallMs))
                        continue;
                    int node = EolRoads.NearestNode(x, y, needClearLine: false);
                    if (node < 0)
                        continue;
                    Helpers.ObjectState to = EolRoads.NodeState(node);
                    WarpBot(b, to);
                    try { b.Navigation?.Clear(); } catch { }
                    EolRoads.Forget(b);
                    (gone ?? (gone = new List<Bots.Bot>())).Add(b);
                    Log.write(TLog.Normal, "[roads] {0} was {1} at {2},{3} - put on the road at {4},{5}.", InfServer.Game.Modules.BotNameModule.GetDisplayName(b),
                        pocket ? "in a walled-off pocket" : "stuck in a wall", x / 16, y / 16, to.positionX / 16, to.positionY / 16);
                }
                if (gone != null) foreach (Bots.Bot b in gone) _roadBadSince.Remove(b);
                if (_roadBadSince.Count > 400) _roadBadSince.Clear();
            }
            catch (Exception ex) { SafeLog("road rescue", ex); }
        }
    }
}
