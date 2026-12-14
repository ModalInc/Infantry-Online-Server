using System;
using System.Collections.Generic;

using InfServer.Game;
using InfServer.Protocol;
using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-11-15, the zone owner: "the second team base did not go next to a fixed objective") Bot bases stand at the
    /// map's fixed objectives - the "Major Resource Point" flags in the .lio. One HQ slot per Major Resource Point in an
    /// open sector (away from the spawn zones): the HQ goes on open ground right next to the flag and gets a turret ring
    /// spread all round it (PlaceObjectiveBaseTurrets). A destroyed base comes back at another point (PollEngineerSpawning
    /// prefers a slot away from the one just destroyed), so the bases rotate over the objectives.
    /// No Major Resource Point in the open sectors: the old hand-made base spots as before.
    /// </summary>
    public partial class Script_Eol
    {
        const int ObjectiveHqDistanceRaw = 128;   // HQ this far from the flag (right next to it, not on it)
        const int ObjectiveHqClearRaw = 48;       // open ground this far around the HQ
        const string ObjectiveFlagName = "Major Resource Point";

        /// <summary>(2026-12-14, owner: "remove the static flags, the resource ones ... memorize where the static flags are so
        /// the bot bases have spawn points") the 17 Major Resource Point flags are gone from the .lio; their spots (px, as
        /// they were in the .lio) stay here so the bot bases still build exactly where they did.</summary>
        static readonly KeyValuePair<string, short[]>[] ObjectivePoints =
        {
            ObjPt("B1", 1944, 504), ObjPt("F6", 7608, 7288), ObjPt("B4", 2008, 3976), ObjPt("Q1", 20968, 904), ObjPt("I4", 10616, 4056),
            ObjPt("M11", 16472, 13528), ObjPt("E10", 6216, 11624), ObjPt("L7", 14264, 7784), ObjPt("K2", 13752, 1336), ObjPt("F1", 7176, 440),
            ObjPt("Q10", 20680, 11896), ObjPt("E2", 6056, 2456), ObjPt("F5", 6712, 5720), ObjPt("B8", 2296, 9528), ObjPt("N4", 17176, 5000),
            ObjPt("D10", 4184, 11704), ObjPt("A11", 584, 14152),
        };
        static KeyValuePair<string, short[]> ObjPt(string sq, int x, int y) { return new KeyValuePair<string, short[]>(ObjectiveFlagName + " " + sq, new short[] { (short)x, (short)y }); }

        /// <summary>HQ slots at the Major Resource Points of the open sectors (empty: none found).</summary>
        List<pylonObject> BuildObjectiveHqSlots()
        {
            List<pylonObject> slots = new List<pylonObject>();
            if (_arena == null || _eol == null)
                return slots;
            foreach (KeyValuePair<string, short[]> op in ObjectivePoints)
            {
                string name = op.Key;
                short fx = op.Value[0], fy = op.Value[1];
                if (!_eol.IsInAnyActiveSector(fx, fy) || NearNewPlayerBuffer(fx, fy))
                    continue;

                // right next to the flag (owner: the old hand-made spots were in the same building, not at the flag)
                Helpers.ObjectState at = FindHqSpotNextTo(fx, fy);
                // (2026-11-17, owner: "no bots can spawn in the building 361,348") a flag inside a no-spawn building
                // (Major Resource Point Sector A sits inside it): the base goes up on open ground just outside instead
                if (at != null && InNoBotSpawnBuilding(at.positionX, at.positionY))
                {
                    Helpers.ObjectState outside = HqSpotOutsideNoSpawn(fx, fy);
                    Log.write(TLog.Normal, "[Eol] Objective base: {0} is inside a no-spawn building - HQ slot {1}.", name,
                        outside != null ? (outside.positionX / 16) + "," + (outside.positionY / 16) + " (outside)" : "none");
                    at = outside;
                }
                if (at == null)
                {
                    Log.write(TLog.Warning, "[Eol] Objective base: no open ground next to {0} ({1},{2}).", name, fx, fy);
                    continue;
                }
                // (two points close together must not give two slots on the same spot)
                bool dup = false;
                foreach (pylonObject s in slots)
                {
                    long dx = s.getX() - at.positionX, dy = s.getY() - at.positionY;
                    if (dx * dx + dy * dy < (long)BotHqAnchorNearRaw * BotHqAnchorNearRaw * 4) { dup = true; break; }
                }
                if (!dup)
                    slots.Add(new pylonObject(at.positionX, at.positionY));
            }
            return slots;
        }

        /// <summary>(2026-11-21) Of the free HQ slots, one of the two farthest from every live HQ (spread out); random when
        /// there is no live HQ yet.</summary>
        KeyValuePair<int, pylonObject> PickSpreadHqSlot(List<KeyValuePair<int, pylonObject>> slots)
        {
            List<Vehicle> live = new List<Vehicle>();
            foreach (Vehicle v in _arena.Vehicles)
                if (v != null && v._type != null && IsHqVehId(v._type.Id) && !v.IsDead && !v.bCondemned && v._state != null)
                    live.Add(v);
            if (live.Count == 0 || slots.Count < 2)
                return slots[_rand.Next(slots.Count)];
            List<KeyValuePair<int, pylonObject>> byFar = new List<KeyValuePair<int, pylonObject>>(slots);
            Func<KeyValuePair<int, pylonObject>, double> nearest = kv =>
            {
                double m = double.MaxValue;
                foreach (Vehicle v in live)
                    m = Math.Min(m, Helpers.distanceTo(kv.Value.getX(), kv.Value.getY(), v._state.positionX, v._state.positionY));
                return m;
            };
            byFar.Sort((a, b) => nearest(b).CompareTo(nearest(a)));
            return byFar[_rand.Next(Math.Min(2, byFar.Count))];
        }

        /// <summary>Open ground ObjectiveHqDistanceRaw from the flag (8 directions, then a bit further out).</summary>
        Helpers.ObjectState FindHqSpotNextTo(short fx, short fy)
        {
            // (2026-11-21, owner: "the baes in i9 had the turrets outside, they should be near the flag around 658,661")
            short[] pin;
            if (HqSpotOverrides.TryGetValue(fx / 16 * 10000 + fy / 16, out pin))
                return new Helpers.ObjectState { positionX = (short)(pin[0] * 16 + 8), positionY = (short)(pin[1] * 16 + 8) };
            // (2026-11-21, owner: "turrets and bases should always be INside the building") a flag indoors: the HQ on the
            // building floor round it, never out in the street
            HashSet<int> area = FlagIsIndoors(fx, fy) ? IndoorArea(fx, fy) : null;
            if (area != null)
            {
                Helpers.ObjectState inside = FindIndoorHqSpot(area, fx, fy);
                if (inside != null)
                    return inside;
                Log.write(TLog.Warning, "[Eol] Objective base: no room for the HQ inside the building at {0},{1} - old placement.", fx / 16, fy / 16);
            }
            int[] dists = { ObjectiveHqDistanceRaw, ObjectiveHqDistanceRaw + 48, ObjectiveHqDistanceRaw + 112, ObjectiveHqDistanceRaw + 192 };
            foreach (int d in dists)
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    int x = fx + (int)Math.Round(Math.Cos(a) * d), y = fy + (int)Math.Round(Math.Sin(a) * d);
                    if (!AreaOpen(x, y, ObjectiveHqClearRaw) || NearNewPlayerBuffer((short)x, (short)y)
                        || !_eol.IsInAnyActiveSector((short)x, (short)y))
                        continue;
                    return new Helpers.ObjectState { positionX = (short)x, positionY = (short)y };
                }
            return null;
        }

        /// <summary>HQ spots the owner placed by hand: flag tile (x * 10000 + y) -> HQ tile.</summary>
        static readonly Dictionary<int, short[]> HqSpotOverrides = new Dictionary<int, short[]>
        {
            { 636 * 10000 + 659, new short[] { 658, 661 } },   // I9 / H9 (Major Resource Point id 64): on the red floor inside
        };

        const int IndoorAreaMaxTiles = 30;

        bool TileOpen(int tx, int ty) { return tx > 0 && ty > 0 && tx < _arena._levelWidth - 1 && ty < _arena._levelHeight - 1 && !_arena.getTile(tx * 16 + 8, ty * 16 + 8).Blocked; }
        int TileTerrain(int tx, int ty) { return _arena.getTerrainID(tx * 16 + 8, ty * 16 + 8); }

        /// <summary>Indoors = most of the open ground within 3 tiles of the flag is a building floor (not terrain 0).</summary>
        bool FlagIsIndoors(int fx, int fy)
        {
            int tx = fx / 16, ty = fy / 16, inside = 0, open = 0;
            for (int dy = -3; dy <= 3; dy++)
                for (int dx = -3; dx <= 3; dx++)
                    if (TileOpen(tx + dx, ty + dy)) { open++; if (TileTerrain(tx + dx, ty + dy) != 0) inside++; }
            return open > 0 && inside * 2 > open;
        }

        /// <summary>
        /// The building floor round a point: from the nearest open building tile, every open tile of the same floor kind
        /// (terrain) reachable without crossing a wall, within IndoorAreaMaxTiles. A small patch: any building floor instead.
        /// null = no building floor there. Tile index = y * level width + x.
        /// </summary>
        HashSet<int> IndoorArea(int px, int py)
        {
            int W = _arena._levelWidth, sx = px / 16, sy = py / 16, seed = -1, best = int.MaxValue;
            for (int dy = -6; dy <= 6; dy++)
                for (int dx = -6; dx <= 6; dx++)
                    if (TileOpen(sx + dx, sy + dy) && TileTerrain(sx + dx, sy + dy) != 0 && dx * dx + dy * dy < best)
                    { best = dx * dx + dy * dy; seed = (sy + dy) * W + sx + dx; }
            if (seed < 0)
                return null;
            int want = TileTerrain(seed % W, seed / W);
            HashSet<int> area = FloodFloor(seed, sx, sy, t => t == want);
            if (area.Count < 120)
                area = FloodFloor(seed, sx, sy, t => t != 0);
            return area;
        }

        HashSet<int> FloodFloor(int seed, int cx, int cy, Func<int, bool> floorOk)
        {
            int W = _arena._levelWidth;
            HashSet<int> area = new HashSet<int> { seed };
            Queue<int> q = new Queue<int>(); q.Enqueue(seed);
            int[] ddx = { 1, -1, 0, 0 }, ddy = { 0, 0, 1, -1 };
            while (q.Count > 0)
            {
                int i = q.Dequeue(), x = i % W, y = i / W;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + ddx[k], ny = y + ddy[k], ni = ny * W + nx;
                    if (Math.Abs(nx - cx) > IndoorAreaMaxTiles || Math.Abs(ny - cy) > IndoorAreaMaxTiles || area.Contains(ni))
                        continue;
                    if (!TileOpen(nx, ny) || !floorOk(TileTerrain(nx, ny)))
                        continue;
                    area.Add(ni); q.Enqueue(ni);
                }
            }
            return area;
        }

        /// <summary>The indoor area of a base whose HQ stands on a building floor; null for an outdoor base.</summary>
        HashSet<int> HqIndoorArea(Helpers.ObjectState hq)
        {
            if (hq == null || TileTerrain(hq.positionX / 16, hq.positionY / 16) == 0)
                return null;
            return IndoorArea(hq.positionX, hq.positionY);
        }

        /// <summary>Every tile within r (raw) of (x,y) is in the area (no area = anywhere).</summary>
        bool InArea(HashSet<int> area, int x, int y, int r)
        {
            if (area == null)
                return true;
            int W = _arena._levelWidth;
            for (int dx = -r; dx <= r; dx += 16)
                for (int dy = -r; dy <= r; dy += 16)
                    if (!area.Contains(((y + dy) / 16) * W + (x + dx) / 16))
                        return false;
            return true;
        }

        /// <summary>The HQ inside the building: the area spot closest to about 8 tiles from the flag, with room round it.</summary>
        Helpers.ObjectState FindIndoorHqSpot(HashSet<int> area, int fx, int fy)
        {
            int W = _arena._levelWidth;
            foreach (int clear in new[] { ObjectiveHqClearRaw, 32 })
            {
                int bestI = -1; double bestD = double.MaxValue;
                foreach (int i in area)
                {
                    int x = (i % W) * 16 + 8, y = (i / W) * 16 + 8;
                    double d = Math.Abs(Helpers.distanceTo(x, y, fx, fy) - ObjectiveHqDistanceRaw);
                    if (d >= bestD || !AreaOpen(x, y, clear) || !InArea(area, x, y, clear) || !_eol.IsInAnyActiveSector((short)x, (short)y))
                        continue;
                    bestD = d; bestI = i;
                }
                if (bestI >= 0)
                    return new Helpers.ObjectState { positionX = (short)((bestI % W) * 16 + 8), positionY = (short)((bestI / W) * 16 + 8) };
            }
            return null;
        }

        /// <summary>No blocked tile within r (raw) of (x,y), and inside the map.</summary>
        bool AreaOpen(int x, int y, int r)
        {
            int maxX = _arena._levelWidth * 16 - 17, maxY = _arena._levelHeight * 16 - 17;
            if (x - r < 16 || y - r < 16 || x + r > maxX || y + r > maxY)
                return false;
            for (int dx = -r; dx <= r; dx += 16)
                for (int dy = -r; dy <= r; dy += 16)
                    if (_arena.getTile((short)(x + dx), (short)(y + dy)).Blocked)
                        return false;
            return true;
        }

        /// <summary>
        /// (2026-11-17, owner: "have the turrets re arrange in different spots. make sure it makes sense and the turrets
        /// basically cover each other") the turret layout of an objective base, different every time it spawns: an INNER
        /// ring (MG, Sentry, Plasma ~120-150 px out) and an OUTER ring (Rocket, Maser, MG ~190-240 px) in the inner ring's
        /// gaps, from a random starting angle. Every turret must see the HQ or a turret already placed (clear tiles between
        /// them) - spots that see more of the others score higher, then long sight lines (open ground), so the guns cover
        /// each other and every approach. A piece with no such spot is left out.
        /// </summary>
        void PlaceObjectiveBaseTurrets(Team team, Helpers.ObjectState hq)
        {
            Random r = _rand ?? new Random(Environment.TickCount);
            double start = r.NextDouble() * 2 * Math.PI, step = 2 * Math.PI / 3;
            // (inner first, so the outer ring can be covered by it)
            var plan = new[] {
                new { veh = 457, a = start,                 radii = new[] { 128, 144, 112 } },   // MG
                new { veh = 466, a = start + step,          radii = new[] { 128, 144, 112 } },   // Sentry
                new { veh = 460, a = start + 2 * step,      radii = new[] { 128, 144, 112 } },   // Plasma
                new { veh = 467, a = start + step / 2,      radii = new[] { 208, 224, 192 } },   // Rocket
                new { veh = 823, a = start + step * 1.5,    radii = new[] { 208, 224, 192 } },   // Maser
                new { veh = 457, a = start + step * 2.5,    radii = new[] { 208, 224, 192 } },   // MG
            };
            List<KeyValuePair<int, int>> taken = new List<KeyValuePair<int, int>>();
            HashSet<int> area = HqIndoorArea(hq);   // (indoor base: every turret inside the building)
            foreach (var piece in plan)
            {
                int bestX = 0, bestY = 0, bestScore = -1;
                foreach (int rad in piece.radii)
                    foreach (double jitter in new[] { 0.0, 0.18, -0.18, 0.36, -0.36 })
                    {
                        int x = hq.positionX + (int)Math.Round(Math.Cos(piece.a + jitter) * rad);
                        int y = hq.positionY + (int)Math.Round(Math.Sin(piece.a + jitter) * rad);
                        if (!AreaOpen(x, y, 24) || NearNewPlayerBuffer((short)x, (short)y) || !InArea(area, x, y, 24))
                            continue;
                        bool close = false; int sees = LineClear(x, y, hq.positionX, hq.positionY) ? 1 : 0;
                        foreach (KeyValuePair<int, int> t in taken)
                        {
                            long dsq = (long)(t.Key - x) * (t.Key - x) + (long)(t.Value - y) * (t.Value - y);
                            if (dsq < 80L * 80) { close = true; break; }
                            if (dsq < 320L * 320 && LineClear(x, y, t.Key, t.Value)) sees++;
                        }
                        if (close || sees == 0)
                            continue;   // (never a turret nobody can cover)
                        int score = sees * 40 + OpenScore(x, y);
                        if (score > bestScore) { bestScore = score; bestX = x; bestY = y; }
                    }
                if (bestScore < 0)
                    continue;
                taken.Add(new KeyValuePair<int, int>(bestX, bestY));
                createVehicleAtObjectState(piece.veh, bestX - hq.positionX, bestY - hq.positionY, team, hq);
            }
            Log.write(TLog.Normal, "[Eol] Objective base at {0},{1}: {2} turrets placed (random layout, mutual cover).", hq.positionX / 16, hq.positionY / 16, taken.Count);
        }

        // (2026-11-19, owner: "there should always be 1 rocket ap, 2 mgs, 1 maser, 1 sentry, 1 hq, and 2 plasma. spread out
        // protecting the hq and each other ... this should be in all base locations") the full set every bot base must have
        static readonly int[][] BaseTurretSet = {
            new[] { 467, 1 },   // Rocket
            new[] { 457, 2 },   // MG
            new[] { 823, 1 },   // Maser
            new[] { 466, 1 },   // Sentry
            new[] { 460, 2 },   // Plasma
        };

        /// <summary>
        /// After any base layout (the hand-made ones and the random rings): every turret of <see cref="BaseTurretSet"/> the
        /// base is missing is added round the HQ - a spot that sees the HQ or a turret already there (cover), away from the
        /// others (spread), on open ground. A cramped site relaxes step by step (smaller footprint, closer spacing, no sight
        /// rule, further out) so a turret is never just left out.
        /// </summary>
        void EnsureBaseTurretSet(Team team, Helpers.ObjectState hq)
        {
            if (team == null || hq == null || _arena == null)
                return;
            List<KeyValuePair<int, int>> taken = new List<KeyValuePair<int, int>>();
            Dictionary<int, int> have = new Dictionary<int, int>();
            List<Vehicle> mine = GetDefenseBaseVehiclesForTeam(team);
            if (mine != null)
                foreach (Vehicle v in mine)
                {
                    if (v == null || v.IsDead || v._type == null || v._state == null || !(v is Computer))
                        continue;
                    if (Helpers.distanceTo(v._state.positionX, v._state.positionY, hq.positionX, hq.positionY) > 900)
                        continue;   // (not this base)
                    int n; have.TryGetValue(v._type.Id, out n); have[v._type.Id] = n + 1;
                    taken.Add(new KeyValuePair<int, int>(v._state.positionX, v._state.positionY));
                }
            int added = 0, failed = 0;
            foreach (int[] want in BaseTurretSet)
            {
                int n; have.TryGetValue(want[0], out n);
                for (; n < want[1]; n++)
                {
                    int x, y;
                    if (!FindCoverSpot(hq, taken, out x, out y)) { failed++; continue; }
                    taken.Add(new KeyValuePair<int, int>(x, y));
                    createVehicleAtObjectState(want[0], x - hq.positionX, y - hq.positionY, team, hq);
                    added++;
                }
            }
            if (added > 0 || failed > 0)
                Log.write(TLog.Normal, "[Eol] Base at {0},{1}: {2} missing turret(s) added to complete the set{3}.", hq.positionX / 16, hq.positionY / 16,
                    added, failed > 0 ? string.Format(", {0} found no room at all", failed) : "");
        }

        /// <summary>The best open spot round the HQ for one more turret, relaxing the rules tier by tier; false = no room.</summary>
        bool FindCoverSpot(Helpers.ObjectState hq, List<KeyValuePair<int, int>> taken, out int bx, out int by)
        {
            // tiers: footprint, spacing to the others (and the HQ), must see the HQ / a turret, farthest ring
            int[][] tiers = { new[] { 24, 80, 1, 260 }, new[] { 16, 64, 1, 320 }, new[] { 16, 56, 0, 380 }, new[] { 8, 40, 0, 460 } };
            HashSet<int> area = HqIndoorArea(hq);   // (indoor base: inside the building)
            foreach (int[] t in tiers)
            {
                int bestScore = int.MinValue; bx = by = 0;
                for (int rad = 104; rad <= t[3]; rad += 24)
                    for (int k = 0; k < 24; k++)
                    {
                        double a = k * Math.PI / 12 + rad * 0.01;
                        int x = hq.positionX + (int)Math.Round(Math.Cos(a) * rad), y = hq.positionY + (int)Math.Round(Math.Sin(a) * rad);
                        if (!AreaOpen(x, y, t[0]) || NearNewPlayerBuffer((short)x, (short)y) || !InPlayArea((short)x, (short)y, 0) || !InArea(area, x, y, t[0]))
                            continue;
                        if (!IsOpenConnectedGround((short)x, (short)y))
                            continue;   // (not boxed in behind walls)
                        long nearest = long.MaxValue; bool close = false;
                        int sees = LineClear(x, y, hq.positionX, hq.positionY) ? 1 : 0;
                        foreach (KeyValuePair<int, int> o in taken)
                        {
                            long dsq = (long)(o.Key - x) * (o.Key - x) + (long)(o.Value - y) * (o.Value - y);
                            if (dsq < (long)t[1] * t[1]) { close = true; break; }
                            if (dsq < nearest) nearest = dsq;
                            if (dsq < 320L * 320 && LineClear(x, y, o.Key, o.Value)) sees++;
                        }
                        if (close || (t[2] == 1 && sees == 0))
                            continue;
                        // cover first, then spread (room to the nearest turret, up to 200 px), then open ground, closer in a little better
                        int spread = nearest == long.MaxValue ? 200 : (int)Math.Min(200, Math.Sqrt(nearest));
                        int score = sees * 40 + spread + OpenScore(x, y) - rad / 8;
                        if (score > bestScore) { bestScore = score; bx = x; by = y; }
                    }
                if (bestScore != int.MinValue)
                    return true;
            }
            bx = by = 0;
            return false;
        }

        /// <summary>No blocked tile on the straight line between two points (16 px steps).</summary>
        bool LineClear(int x0, int y0, int x1, int y1)
        {
            double dx = x1 - x0, dy = y1 - y0, len = Math.Sqrt(dx * dx + dy * dy);
            int n = Math.Max(1, (int)(len / 16));
            for (int i = 1; i < n; i++)
            {
                int px = x0 + (int)Math.Round(dx * i / n), py = y0 + (int)Math.Round(dy * i / n);
                if (_arena.getTile((short)px, (short)py).Blocked)
                    return false;
            }
            return true;
        }

        /// <summary>How open the ground is around a spot: open tiles along 8 sight lines out to ~20 tiles.</summary>
        int OpenScore(int x, int y)
        {
            int maxX = _arena._levelWidth * 16 - 17, maxY = _arena._levelHeight * 16 - 17, score = 0;
            for (int d = 0; d < 8; d++)
            {
                double a = d * Math.PI / 4;
                for (int step = 1; step <= 20; step++)
                {
                    int px = x + (int)Math.Round(Math.Cos(a) * step * 16), py = y + (int)Math.Round(Math.Sin(a) * step * 16);
                    if (px < 16 || py < 16 || px > maxX || py > maxY || _arena.getTile((short)px, (short)py).Blocked)
                        break;
                    score++;
                }
            }
            return score;
        }
    }
}
