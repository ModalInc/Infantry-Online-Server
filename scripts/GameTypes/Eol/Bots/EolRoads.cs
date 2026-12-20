using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;
using Axiom.Math;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-10, owner: "every bot should know the map exactly just like harriers have a road path ... there shouldnt ever be
    /// bots stuck in doors or weird pockets ... most of the red physics are buildings where the bots should know how to navigate
    /// through ... update this map everytime we compile a new map") the bot ROAD NETWORK, built from the loaded level at server
    /// start (so a newly compiled map is always picked up - nothing to upload). Same rules as tools\bot_roads.py:
    ///  - walkable = no physics, or overhead physics (shield roof, light blue: low height >= 40). Green (16 high) = bots never
    ///    walk on it; yellow / orange / purple / red block. Only the main connected area (not the dropship, D1 arena, pockets).
    ///  - nodes: one per walkable patch of every 6x6-tile cell (at its most open tile) - rooms included; every doorway (a 1-tile
    ///    gap with walls on both sides) gets its middle tile + an approach point in front and behind, lined up.
    ///  - edges: two nodes within 14 tiles a bot can walk between in a straight line. Any stray group is joined along a real
    ///    tile path, so the network covers the whole map.
    /// Bots use it through <see cref="EolNav.Approach"/>: a long trip is cut into road hops (each a straight, clear walk).
    /// </summary>
    internal static class EolRoads
    {
        const int Cell = 6, Radius = 14, Knn = 14, Bucket = 16;
        public static volatile bool Ready;
        static int W, H;
        static bool[] M;            // main walkable area
        static int[] Comp;          // walkable component id per tile (-1 = blocked)
        static int MainComp;
        static int[] CompMinX;      // smallest tile x of each component (pockets west of the dropship strip)
        static byte[] Clr;          // chessboard distance to the nearest non-walkable tile (capped)
        static short[] NX, NY; static byte[] NK;
        static int[] AdjStart, Adj; static float[] AdjCost;
        static List<int>[] Buckets; static int BW, BH;
        public static int NodeCount => NX == null ? 0 : NX.Length;
        // (2026-12-10) usage counters for the 30 s summary
        public static int StatPlans, StatNoRoute, StatHops, StatReplans, StatDoorHops, StatSpread, StatDirect; public static long StatPathLen;

        /// <summary>Start building in the background (call once at script start). Bots use the old paths until it's ready.</summary>
        public static void BuildAsync(LvlInfo lvl)
        {
            if (lvl == null) return;
            Task.Run(() =>
            {
                try
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    Build(lvl);
                    Ready = true;
                    Log.write(TLog.Normal, "[roads] bot road network built from the map: {0} points ({1} doorways), {2} links, {3} ms",
                        NX.Length, CountKind(1), Adj.Length / 2, sw.ElapsedMilliseconds);
                }
                catch (Exception ex) { Log.write(TLog.Warning, "[roads] build failed: " + ex); }
            });
        }

        static int CountKind(byte k) { int n = 0; foreach (byte b in NK) if (b == k) n++; return n; }

        static void Build(LvlInfo lvl)
        {
            int w = lvl.Width, h = lvl.Height, n = w * h;
            bool[] walk = new bool[n];
            for (int i = 0; i < n; i++)
            {
                int p = lvl.Tiles[i].Physics;
                walk[i] = p == 0 || lvl.PhysicsLow[p] >= 40;
            }
            // components (4-neighbour)
            int[] comp = new int[n]; for (int i = 0; i < n; i++) comp[i] = -1;
            List<int> sizes = new List<int>(), minx = new List<int>();
            int[] stack = new int[n];
            for (int s = 0; s < n; s++)
            {
                if (!walk[s] || comp[s] != -1) continue;
                int c = sizes.Count, sp = 0, cnt = 0, mx = int.MaxValue; comp[s] = c; stack[sp++] = s;
                while (sp > 0)
                {
                    int i = stack[--sp]; cnt++; int x = i % w, y = i / w; if (x < mx) mx = x;
                    if (x > 0 && walk[i - 1] && comp[i - 1] == -1) { comp[i - 1] = c; stack[sp++] = i - 1; }
                    if (x < w - 1 && walk[i + 1] && comp[i + 1] == -1) { comp[i + 1] = c; stack[sp++] = i + 1; }
                    if (y > 0 && walk[i - w] && comp[i - w] == -1) { comp[i - w] = c; stack[sp++] = i - w; }
                    if (y < h - 1 && walk[i + w] && comp[i + w] == -1) { comp[i + w] = c; stack[sp++] = i + w; }
                }
                sizes.Add(cnt); minx.Add(mx);
            }
            int main = 0; for (int c = 1; c < sizes.Count; c++) if (sizes[c] > sizes[main]) main = c;
            bool[] m = new bool[n]; for (int i = 0; i < n; i++) m[i] = comp[i] == main;
            // clearance (chessboard, two passes, map edge counts as wall)
            byte[] clr = new byte[n];
            for (int i = 0; i < n; i++) clr[i] = m[i] ? (byte)60 : (byte)0;
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                int i = y * w + x; if (clr[i] == 0) continue; int v = clr[i];
                v = Math.Min(v, x > 0 ? clr[i - 1] + 1 : 1); v = Math.Min(v, y > 0 ? clr[i - w] + 1 : 1);
                v = Math.Min(v, x > 0 && y > 0 ? clr[i - w - 1] + 1 : 1); v = Math.Min(v, x < w - 1 && y > 0 ? clr[i - w + 1] + 1 : 1);
                clr[i] = (byte)v;
            }
            for (int y = h - 1; y >= 0; y--) for (int x = w - 1; x >= 0; x--)
            {
                int i = y * w + x; if (clr[i] == 0) continue; int v = clr[i];
                v = Math.Min(v, x < w - 1 ? clr[i + 1] + 1 : 1); v = Math.Min(v, y < h - 1 ? clr[i + w] + 1 : 1);
                v = Math.Min(v, x < w - 1 && y < h - 1 ? clr[i + w + 1] + 1 : 1); v = Math.Min(v, x > 0 && y < h - 1 ? clr[i + w - 1] + 1 : 1);
                clr[i] = (byte)v;
            }
            W = w; H = h; M = m; Comp = comp; MainComp = main; CompMinX = minx.ToArray(); Clr = clr;

            List<short> nx = new List<short>(), ny = new List<short>(); List<byte> nk = new List<byte>();
            Dictionary<int, int> nodeAt = new Dictionary<int, int>();
            Func<int, int, byte, int> add = (x, y, k) =>
            {
                int key = y * w + x, idx;
                if (nodeAt.TryGetValue(key, out idx)) { if (k != 0) nk[idx] = (byte)Math.Max(nk[idx], k); return idx; }
                idx = nx.Count; nx.Add((short)x); ny.Add((short)y); nk.Add(k); nodeAt[key] = idx; return idx;
            };
            // (a) area nodes: each walkable patch of each cell
            int[] lab = new int[Cell * Cell]; int[] q = new int[Cell * Cell];
            for (int cy = 0; cy < h; cy += Cell)
                for (int cx = 0; cx < w; cx += Cell)
                {
                    int cw = Math.Min(Cell, w - cx), ch = Math.Min(Cell, h - cy);
                    Array.Clear(lab, 0, lab.Length); int next = 0;
                    for (int s = 0; s < cw * ch; s++)
                    {
                        int sx = s % cw, sy = s / cw;
                        if (lab[sy * Cell + sx] != 0 || !m[(cy + sy) * w + cx + sx]) continue;
                        next++; int qh = 0, qt = 0; q[qt++] = sy * Cell + sx; lab[sy * Cell + sx] = next;
                        int cnt = 0; double mxs = 0, mys = 0; int bestC = -1;
                        List<int> cellTiles = new List<int>();
                        while (qh < qt)
                        {
                            int t = q[qh++]; int tx = t % Cell, ty = t / Cell; cnt++; mxs += tx; mys += ty; cellTiles.Add(t);
                            int[] dxs = { 1, -1, 0, 0 }, dys = { 0, 0, 1, -1 };
                            for (int d = 0; d < 4; d++)
                            {
                                int ux = tx + dxs[d], uy = ty + dys[d];
                                if (ux < 0 || uy < 0 || ux >= cw || uy >= ch) continue;
                                int u = uy * Cell + ux;
                                if (lab[u] != 0 || !m[(cy + uy) * w + cx + ux]) continue;
                                lab[u] = next; q[qt++] = u;
                            }
                        }
                        if (cnt < 3) continue;
                        mxs /= cnt; mys /= cnt; double bestD = 1e9; int pick = cellTiles[0];
                        foreach (int t in cellTiles) { int c = clr[(cy + t / Cell) * w + cx + t % Cell]; if (c > bestC) bestC = c; }
                        foreach (int t in cellTiles)
                        {
                            int tx = t % Cell, ty = t / Cell;
                            if (clr[(cy + ty) * w + cx + tx] != bestC) continue;
                            double dd = (tx - mxs) * (tx - mxs) + (ty - mys) * (ty - mys);
                            if (dd < bestD) { bestD = dd; pick = t; }
                        }
                        add(cx + pick % Cell, cy + pick / Cell, 0);
                    }
                }
            // (b) doorways
            for (int pass = 0; pass < 2; pass++)
            {
                bool[] mask = new bool[n];
                for (int y = 1; y < h - 1; y++) for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x; if (!m[i]) continue;
                    mask[i] = pass == 0 ? (!m[i - 1] && !m[i + 1]) : (!m[i - w] && !m[i + w]);
                }
                bool[] seen = new bool[n];
                for (int s = 0; s < n; s++)
                {
                    if (!mask[s] || seen[s]) continue;
                    List<int> cl = new List<int>(); int sp = 0; stack[sp++] = s; seen[s] = true;
                    while (sp > 0)
                    {
                        int i = stack[--sp]; cl.Add(i); int x = i % w, y = i / w;
                        for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                        {
                            int ux = x + dx, uy = y + dy; if (ux < 0 || uy < 0 || ux >= w || uy >= h) continue;
                            int u = uy * w + ux; if (mask[u] && !seen[u]) { seen[u] = true; stack[sp++] = u; }
                        }
                    }
                    if (cl.Count > 12) continue;   // a long 1-wide corridor: the area nodes cover it
                    double ax = 0, ay = 0; foreach (int i in cl) { ax += i % w; ay += i / w; } ax /= cl.Count; ay /= cl.Count;
                    int best = cl[0]; double bd = 1e9;
                    foreach (int i in cl) { double dd = (i % w - ax) * (i % w - ax) + (i / w - ay) * (i / w - ay); if (dd < bd) { bd = dd; best = i; } }
                    int x0 = best % w, y0 = best / w;
                    add(x0, y0, 1);
                    for (int sgn = -1; sgn <= 1; sgn += 2)
                        foreach (int step in new[] { 3, 2 })
                        {
                            int axx = pass == 0 ? x0 : x0 + sgn * step, ayy = pass == 0 ? y0 + sgn * step : y0;
                            if (axx >= 0 && ayy >= 0 && axx < w && ayy < h && m[ayy * w + axx]) { add(axx, ayy, 2); break; }
                        }
                }
            }
            // spatial buckets
            BW = (w + Bucket - 1) / Bucket; BH = (h + Bucket - 1) / Bucket;
            List<int>[] buckets = new List<int>[BW * BH];
            for (int i = 0; i < nx.Count; i++)
            {
                int b = (ny[i] / Bucket) * BW + nx[i] / Bucket;
                (buckets[b] ?? (buckets[b] = new List<int>())).Add(i);
            }
            // edges
            Dictionary<long, float> edges = new Dictionary<long, float>();
            List<KeyValuePair<double, int>> cand = new List<KeyValuePair<double, int>>();
            for (int a = 0; a < nx.Count; a++)
            {
                cand.Clear();
                int bx = nx[a] / Bucket, by = ny[a] / Bucket;
                for (int yy = by - 1; yy <= by + 1; yy++) for (int xx = bx - 1; xx <= bx + 1; xx++)
                {
                    if (xx < 0 || yy < 0 || xx >= BW || yy >= BH || buckets[yy * BW + xx] == null) continue;
                    foreach (int b in buckets[yy * BW + xx])
                    {
                        if (b == a) continue;
                        double d = Math.Sqrt((nx[a] - nx[b]) * (nx[a] - nx[b]) + (ny[a] - ny[b]) * (ny[a] - ny[b]));
                        if (d <= Radius) cand.Add(new KeyValuePair<double, int>(d, b));
                    }
                }
                cand.Sort((p1, p2) => p1.Key.CompareTo(p2.Key));
                int lim = Math.Min(cand.Count, nk[a] != 0 ? Knn * 3 : Knn);
                for (int k = 0; k < lim; k++)
                {
                    int b = cand[k].Value; long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    if (edges.ContainsKey(key)) continue;
                    int mc = LineMinClear(nx[a], ny[a], nx[b], ny[b]);
                    if (mc > 0) edges[key] = (float)(cand[k].Key * (mc <= 1 && nk[a] == 0 && nk[b] == 0 ? 1.6 : 1.0));
                }
            }
            // join stray groups along real tile paths
            for (int round = 0; round < 40; round++)
            {
                int[] nc = NodeComponents(nx.Count, edges, out int[] csize);
                int big = 0; for (int c = 1; c < csize.Length; c++) if (csize[c] > csize[big]) big = c;
                bool any = false;
                HashSet<int> bigTiles = new HashSet<int>();
                for (int i = 0; i < nx.Count; i++) if (nc[i] == big) bigTiles.Add(ny[i] * w + nx[i]);
                HashSet<int> doneComp = new HashSet<int>();
                for (int i = 0, ncount = nc.Length; i < ncount && doneComp.Count < 400; i++)
                {
                    if (nc[i] == big || doneComp.Contains(nc[i])) continue;
                    doneComp.Add(nc[i]); any = true;
                    List<int> path = TilePathTo(ny[i] * w + nx[i], bigTiles, w, h, m);
                    if (path == null) continue;
                    int last = i;
                    for (int k = 1; k < path.Count; k++)
                    {
                        bool end = k == path.Count - 1;
                        if (!end)
                        {
                            int p0 = path[k - 1], p1 = path[k], p2 = path[k + 1];
                            if (p1 - p0 == p2 - p1) continue;   // straight on: no waypoint
                        }
                        int j = add(path[k] % w, path[k] / w, 3);
                        long key = last < j ? ((long)last << 32) | (uint)j : ((long)j << 32) | (uint)last;
                        edges[key] = (float)Math.Sqrt((nx[last] - nx[j]) * (nx[last] - nx[j]) + (ny[last] - ny[j]) * (ny[last] - ny[j]));
                        last = j;
                    }
                }
                if (!any) break;
                for (int i = 0; i < nx.Count; i++)
                {   // re-bucket the joining points
                    int b = (ny[i] / Bucket) * BW + nx[i] / Bucket;
                    if (buckets[b] == null) buckets[b] = new List<int>();
                    if (!buckets[b].Contains(i)) buckets[b].Add(i);
                }
            }
            // adjacency (CSR)
            int nn = nx.Count; int[] deg = new int[nn + 1];
            foreach (long key in edges.Keys) { deg[(int)(key >> 32)]++; deg[(int)(key & 0xffffffff)]++; }
            int[] start = new int[nn + 1]; for (int i = 0; i < nn; i++) start[i + 1] = start[i] + deg[i];
            int[] fill = new int[nn]; int[] adj = new int[start[nn]]; float[] cost = new float[start[nn]];
            foreach (KeyValuePair<long, float> e in edges)
            {
                int a = (int)(e.Key >> 32), b = (int)(e.Key & 0xffffffff);
                adj[start[a] + fill[a]] = b; cost[start[a] + fill[a]++] = e.Value;
                adj[start[b] + fill[b]] = a; cost[start[b] + fill[b]++] = e.Value;
            }
            NX = nx.ToArray(); NY = ny.ToArray(); NK = nk.ToArray(); AdjStart = start; Adj = adj; AdjCost = cost; Buckets = buckets;
        }

        static int[] NodeComponents(int nn, Dictionary<long, float> edges, out int[] csize)
        {
            List<int>[] adj = new List<int>[nn];
            foreach (long key in edges.Keys)
            {
                int a = (int)(key >> 32), b = (int)(key & 0xffffffff);
                (adj[a] ?? (adj[a] = new List<int>())).Add(b); (adj[b] ?? (adj[b] = new List<int>())).Add(a);
            }
            int[] c = new int[nn]; for (int i = 0; i < nn; i++) c[i] = -1;
            List<int> sz = new List<int>(); Stack<int> st = new Stack<int>();
            for (int s = 0; s < nn; s++)
            {
                if (c[s] != -1) continue; int id = sz.Count, cnt = 0; c[s] = id; st.Push(s);
                while (st.Count > 0) { int u = st.Pop(); cnt++; if (adj[u] != null) foreach (int v in adj[u]) if (c[v] == -1) { c[v] = id; st.Push(v); } }
                sz.Add(cnt);
            }
            csize = sz.ToArray(); return c;
        }

        static List<int> TilePathTo(int from, HashSet<int> goals, int w, int h, bool[] m)
        {
            Dictionary<int, int> prev = new Dictionary<int, int> { { from, -1 } };
            Queue<int> q = new Queue<int>(); q.Enqueue(from);
            while (q.Count > 0 && prev.Count < 400000)
            {
                int i = q.Dequeue(); int x = i % w, y = i / w;
                int[] nb = { x > 0 ? i - 1 : -1, x < w - 1 ? i + 1 : -1, y > 0 ? i - w : -1, y < h - 1 ? i + w : -1 };
                foreach (int j in nb)
                {
                    if (j < 0 || !m[j] || prev.ContainsKey(j)) continue;
                    prev[j] = i;
                    if (goals.Contains(j))
                    {
                        List<int> path = new List<int>(); for (int t = j; t != -1; t = prev[t]) path.Add(t);
                        path.Reverse(); return path;
                    }
                    q.Enqueue(j);
                }
            }
            return null;
        }

        /// <summary>0 = blocked; else the smallest clearance along a straight walk from tile a to tile b.</summary>
        static int LineMinClear(int x0, int y0, int x1, int y1)
        {
            int dx = x1 - x0, dy = y1 - y0, steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) * 2, minc = 99;
            if (steps == 0) return InMain(x0, y0) ? Clr[y0 * W + x0] : 0;
            for (int i = 0; i <= steps; i++)
            {
                double fx = x0 + dx * (double)i / steps, fy = y0 + dy * (double)i / steps;
                for (int o = 0; o < 3; o++)
                {
                    double off = o == 0 ? .5 : o == 1 ? .25 : .75;
                    int xx = (int)Math.Floor(fx + off), yy = (int)Math.Floor(fy + off);
                    if (!InMain(xx, yy)) return 0;
                    if (Clr[yy * W + xx] < minc) minc = Clr[yy * W + xx];
                }
            }
            return minc;
        }

        static bool InMain(int x, int y) { return x >= 0 && y >= 0 && x < W && y < H && M[y * W + x]; }

        /// <summary>Straight walk between two raw (pixel) points stays on walkable ground (bots' green / walls rules).</summary>
        public static bool WalkClear(int ax, int ay, int bx, int by)
        {
            if (!Ready) return true;
            return LineMinClear(ax / 16, ay / 16, bx / 16, by / 16) > 0;
        }

        /// <summary>Raw point on the main walkable area (not a wall, not green, not a sealed pocket).</summary>
        public static bool OnMainArea(int px, int py) { return !Ready || InMain(px / 16, py / 16); }

        /// <summary>A walled-off pocket west of the dropship strip (not the dropship / D1 arena, which have portals).</summary>
        public static bool InTrapPocket(int px, int py)
        {
            if (!Ready) return false;
            int x = px / 16, y = py / 16;
            if (x < 0 || y < 0 || x >= W || y >= H) return false;
            int c = Comp[y * W + x];
            return c >= 0 && c != MainComp && CompMinX[c] < 1590;
        }

        /// <summary>Nearest road point reachable in a straight walk from raw (px, py); -1 if none near.</summary>
        public static int NearestNode(int px, int py, bool needClearLine = true)
        {
            int tx = px / 16, ty = py / 16, bx = tx / Bucket, by = ty / Bucket, best = -1; double bd = double.MaxValue;
            for (int r = 0; r <= 3 && best < 0; r++)
                for (int yy = by - r; yy <= by + r; yy++) for (int xx = bx - r; xx <= bx + r; xx++)
                {
                    if (Math.Max(Math.Abs(yy - by), Math.Abs(xx - bx)) != r) continue;
                    if (xx < 0 || yy < 0 || xx >= BW || yy >= BH || Buckets[yy * BW + xx] == null) continue;
                    foreach (int i in Buckets[yy * BW + xx])
                    {
                        double d = (NX[i] - tx) * (NX[i] - tx) + (NY[i] - ty) * (NY[i] - ty);
                        if (d >= bd) continue;
                        if (needClearLine && LineMinClear(tx, ty, NX[i], NY[i]) == 0) continue;
                        bd = d; best = i;
                    }
                }
            return best;
        }

        /// <summary>(2026-12-10) Tiles of room around a raw point (1 = touching a wall / green; 0 = not on the main walkable area).</summary>
        public static int ClearanceAt(int px, int py)
        {
            if (!Ready) return 99;
            int x = px / 16, y = py / 16;
            return InMain(x, y) ? Clr[y * W + x] : 0;
        }

        /// <summary>(2026-12-10) The nearest road point with at least <paramref name="minClear"/> tiles of room, within
        /// <paramref name="maxTiles"/> tiles and a straight clear walk away; null if none.</summary>
        public static Helpers.ObjectState OpenSpotNear(int px, int py, int minClear, int maxTiles)
        {
            if (!Ready) return null;
            int tx = px / 16, ty = py / 16, bx = tx / Bucket, by = ty / Bucket, best = -1; double bd = double.MaxValue;
            for (int yy = by - 1; yy <= by + 1; yy++) for (int xx = bx - 1; xx <= bx + 1; xx++)
            {
                if (xx < 0 || yy < 0 || xx >= BW || yy >= BH || Buckets[yy * BW + xx] == null) continue;
                foreach (int i in Buckets[yy * BW + xx])
                {
                    if (Clr[NY[i] * W + NX[i]] < minClear) continue;
                    double d = (NX[i] - tx) * (NX[i] - tx) + (NY[i] - ty) * (NY[i] - ty);
                    if (d > maxTiles * maxTiles || d >= bd) continue;
                    if (LineMinClear(tx, ty, NX[i], NY[i]) == 0) continue;
                    bd = d; best = i;
                }
            }
            return best < 0 ? null : NodeState(best);
        }

        public static Helpers.ObjectState NodeState(int i)
        {
            return new Helpers.ObjectState { positionX = (short)(NX[i] * 16 + 8), positionY = (short)(NY[i] * 16 + 8) };
        }
        public static bool IsDoorway(int i) { return NK[i] == 1 || NK[i] == 2; }

        static readonly object AstarLock = new object();
        static float[] G; static int[] From, Seen; static int Stamp;

        /// <summary>A* over the roads: node list from a to b (inclusive), or null.</summary>
        public static List<int> Route(int a, int b)
        {
            if (a < 0 || b < 0) return null;
            if (a == b) return new List<int> { a };
            lock (AstarLock)
            {
                int nn = NX.Length;
                if (G == null || G.Length != nn) { G = new float[nn]; From = new int[nn]; Seen = new int[nn]; Stamp = 0; }
                Stamp++;
                PriorityQueue<int, float> open = new PriorityQueue<int, float>();
                G[a] = 0; From[a] = -1; Seen[a] = Stamp; open.Enqueue(a, H2(a, b));
                int pops = 0;
                while (open.Count > 0 && pops++ < 60000)
                {
                    int u = open.Dequeue();
                    if (u == b)
                    {
                        List<int> path = new List<int>(); for (int t = b; t != -1; t = From[t]) path.Add(t);
                        path.Reverse(); return path;
                    }
                    for (int k = AdjStart[u]; k < AdjStart[u + 1]; k++)
                    {
                        int v = Adj[k]; float g = G[u] + AdjCost[k];
                        if (Seen[v] == Stamp && g >= G[v]) continue;
                        Seen[v] = Stamp; G[v] = g; From[v] = u; open.Enqueue(v, g + H2(v, b));
                    }
                }
                return null;
            }
        }
        static float H2(int a, int b) { return (float)Math.Sqrt((NX[a] - NX[b]) * (NX[a] - NX[b]) + (NY[a] - NY[b]) * (NY[a] - NY[b])); }

        // ---------------- per-bot road walk ----------------
        sealed class Walk { public List<int> Path; public int Idx, GoalTile, Tick; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bot, Walk> Walks = new System.Runtime.CompilerServices.ConditionalWeakTable<Bot, Walk>();

        /// <summary>
        /// Where the bot should walk next to reach <paramref name="goal"/> by road: the farthest of the next few road points it
        /// can walk to in a straight line (doorways never skipped - it goes through the middle). Null = walk straight / no road.
        /// </summary>
        public static Helpers.ObjectState NextHop(Bot self, Helpers.ObjectState goal, int now)
        {
            if (!Ready || self?._state == null || goal == null) return null;
            int sx = self._state.positionX, sy = self._state.positionY;
            int goalTile = (goal.positionY / 16) * W + goal.positionX / 16;
            Walk wk = Walks.GetOrCreateValue(self);
            bool stale = wk.Path == null || now - wk.Tick > 5000 || Math.Abs(goalTile % W - wk.GoalTile % W) + Math.Abs(goalTile / W - wk.GoalTile / W) > 6;
            if (!stale && wk.Idx < wk.Path.Count)
            {   // drifted off the road (pushed in a fight)? re-plan
                int cur = wk.Path[wk.Idx];
                if (LineMinClear(sx / 16, sy / 16, NX[cur], NY[cur]) == 0) stale = true;
            }
            if (stale)
            {
                int a = NearestNode(sx, sy), b = NearestNode(goal.positionX, goal.positionY);
                if (a < 0 || b < 0) { wk.Path = null; return null; }
                if (wk.Path != null) StatReplans++;
                wk.Path = Route(a, b); wk.Idx = 0; wk.GoalTile = goalTile; wk.Tick = now;
                StatPlans++;
                if (wk.Path == null) { StatNoRoute++; return null; }
                StatPathLen += wk.Path.Count;
            }
            // arrived at the current point: next one
            while (wk.Idx < wk.Path.Count)
            {
                int c = wk.Path[wk.Idx];
                double dd = Math.Sqrt((NX[c] * 16 + 8 - sx) * (double)(NX[c] * 16 + 8 - sx) + (NY[c] * 16 + 8 - sy) * (double)(NY[c] * 16 + 8 - sy));
                if (dd > (IsDoorway(c) ? 14 : 28)) break;
                wk.Idx++;
            }
            if (wk.Idx >= wk.Path.Count) return null;   // at the end: walk straight to the goal
            // look ahead: the farthest point in a straight, clear line - but never past a doorway point not yet reached
            int pick = wk.Idx;
            for (int k = wk.Idx + 1; k < Math.Min(wk.Path.Count, wk.Idx + 8); k++)
            {
                if (IsDoorway(wk.Path[k - 1]) && k - 1 > wk.Idx) break;
                int c = wk.Path[k];
                if (LineMinClear(sx / 16, sy / 16, NX[c], NY[c]) < 1) break;
                pick = k;
            }
            // the goal itself in a clear line and closer than the next point: go straight
            if (LineMinClear(sx / 16, sy / 16, goal.positionX / 16, goal.positionY / 16) > 0)
            {
                int c = wk.Path[pick];
                double toGoal = Math.Abs(goal.positionX - sx) + Math.Abs(goal.positionY - sy);
                double toNode = Math.Abs(NX[c] * 16 + 8 - sx) + Math.Abs(NY[c] * 16 + 8 - sy);
                if (toGoal <= toNode || wk.Path.Count - pick <= 2) return null;
            }
            StatHops++; if (IsDoorway(wk.Path[pick])) StatDoorHops++;
            return LaneOffset(self, NodeState(wk.Path[pick]), sx, sy);
        }

        /// <summary>(2026-12-10, owner: "see how the bots are all clunked together") each bot passes road points a little to its
        /// own side (up to 24 px, fixed per bot) where that is still clear - groups walk side by side, not stacked on one spot.
        /// Doorway points are never offset (through the middle).</summary>
        static Helpers.ObjectState LaneOffset(Bot self, Helpers.ObjectState hop, int sx, int sy)
        {
            int node = NearestNode(hop.positionX, hop.positionY, false);
            if (node >= 0 && IsDoorway(node)) return hop;
            double dx = hop.positionX - sx, dy = hop.positionY - sy, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) return hop;
            int lane = ((self._id * 2654435761u) >> 28) is uint u ? (int)(u % 5) - 2 : 0;   // -2..2
            if (lane == 0) return hop;
            int ox = (int)(hop.positionX + (-dy / len) * lane * 12), oy = (int)(hop.positionY + (dx / len) * lane * 12);
            if (!OnMainArea(ox, oy) || !WalkClear(sx, sy, ox, oy)) return hop;
            return new Helpers.ObjectState { positionX = (short)ox, positionY = (short)oy };
        }

        public static void Forget(Bot self) { Walks.Remove(self); }
    }

    /// <summary>
    /// (2026-12-10) Every bot trip goes through here: a long trip, or one whose straight line is blocked, is walked by road
    /// (<see cref="EolRoads.NextHop"/>), each hop a short clear walk the engine's pathing can't get wrong. Vehicles (Harriers,
    /// tanks: their own routes) and short clear trips keep the old direct approach.
    /// </summary>
    internal static class EolNav
    {
        internal const int VehicleMinWeight = 90000;
        const int SpreadRadius = 56, SpreadPush = 48;

        /// <summary>(2026-12-10, owner: "see how the bots are all clunked together ... thats not good") spacing on every move,
        /// not only in fights: teammates within ~3.5 tiles push the bot's goal away from them (onto open, reachable ground only).</summary>
        static Helpers.ObjectState Spread(Bot self, Helpers.ObjectState dest)
        {
            if (dest == null || self?._state == null || self._arena == null || self._type == null || self._type.Weight >= VehicleMinWeight)
                return dest;
            double px = 0, py = 0; int n = 0;
            foreach (Vehicle v in self._arena.getVehiclesInRange(self._state.positionX, self._state.positionY, SpreadRadius))
            {
                if (!(v is Bot ob) || ob == self || ob.IsDead || ob._team != self._team || ob._state == null || ob.SeatVehicle != null) continue;
                double dx = self._state.positionX - ob._state.positionX, dy = self._state.positionY - ob._state.positionY, d = Math.Sqrt(dx * dx + dy * dy);
                if (d < 1) { dx = (self._id % 2 == 0) ? 1 : -1; dy = (self._id % 3) - 1; d = 1; }
                double wgt = (SpreadRadius - Math.Min(SpreadRadius, d)) / SpreadRadius;
                px += dx / d * wgt; py += dy / d * wgt; n++;
            }
            if (n == 0) return dest;
            double pl = Math.Sqrt(px * px + py * py);
            if (pl < 0.05) return dest;
            int nx = (int)(dest.positionX + px / pl * SpreadPush * Math.Min(1.0, pl)), ny = (int)(dest.positionY + py / pl * SpreadPush * Math.Min(1.0, pl));
            if (!EolRoads.OnMainArea(nx, ny) || !EolRoads.WalkClear(dest.positionX, dest.positionY, nx, ny)) return dest;
            EolRoads.StatSpread++;
            return new Helpers.ObjectState { positionX = (short)nx, positionY = (short)ny, positionZ = dest.positionZ, velocityX = dest.velocityX, velocityY = dest.velocityY };
        }

        sealed class Going { public short X, Y; public int Tick; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bot, Going> Goals = new System.Runtime.CompilerServices.ConditionalWeakTable<Bot, Going>();

        /// <summary>(2026-12-20) Where this bot was last walking to, in the last 2 s; null = nowhere (Script_Eol.WallDynamite.cs).</summary>
        public static Helpers.ObjectState GoalOf(Bot self, int now)
        {
            Going g;
            return self != null && Goals.TryGetValue(self, out g) && now - g.Tick < 2000 ? new Helpers.ObjectState { positionX = g.X, positionY = g.Y } : null;
        }

        public static void Approach(Bot self, Helpers.ObjectState dest, Func<InfantryVehicle, Vector3> fallback, BotNavigateOptions options = null)
        {
            if (self != null && dest != null)
            {
                Going g = Goals.GetOrCreateValue(self);
                g.X = dest.positionX; g.Y = dest.positionY; g.Tick = Environment.TickCount;
            }
            try { dest = Spread(self, dest); } catch { }
            try
            {
                // (2026-12-10 fix) roads are for TRAVEL: a fight's chase (combat priority) keeps the direct approach - a road
                // that first leads away failed the brain's "getting closer" check and bots gave up and re-targeted in a loop
                if (EolRoads.Ready && dest != null && self?._state != null && self._type != null && self._type.Weight < VehicleMinWeight
                    && self.SeatVehicle == null && !(options != null && options.Priority == PathPriority.Combat))
                {
                    int sx = self._state.positionX, sy = self._state.positionY;
                    int far = Math.Abs(dest.positionX - sx) + Math.Abs(dest.positionY - sy);
                    if (far > 25 * 16 || (far > 6 * 16 && !EolRoads.WalkClear(sx, sy, dest.positionX, dest.positionY)))
                    {
                        Helpers.ObjectState hop = EolRoads.NextHop(self, dest, Environment.TickCount);
                        if (hop != null)
                        {
                            self.ApplyNavigationApproach(hop, EolHqPatrol.MakeLineClearPendingSeek(self, () => hop), options);
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.write(TLog.Warning, "[roads] approach: " + ex.Message); }
            EolRoads.StatDirect++;
            self.ApplyNavigationApproach(dest, fallback, options);
        }
    }
}
