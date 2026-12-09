using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using InfServer.Bots;
using InfServer.Game;
using InfServer.Protocol;

using Assets;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-12-09, owner: "the bots were having a tough time walking around the art shields ... they should never be blocked
    /// on any of the turrets, i.e auto gun at, mg, plasma, rocket, rocket ap etc. ... or walls. they should always know how to
    /// walk aroudn it") the bots' straight-line checks only looked at the map's physics, so they walked straight at a built
    /// turret / wall / HQ / Artillery Shield and pushed into it. Now a straight walk that would touch one (the same objects the
    /// bots' movement treats as solid: every built computer with a body) steers to a point just beside it instead - the side it
    /// is already on, kept until it's past - and carries on once the way is clear.
    /// </summary>
    public static class EolSolidDetour
    {
        const int MinSolidRadius = 4;     // (as the movement code: smaller computers have no body)
        const int Margin = 6;             // extra gap for the line test
        const int DetourGap = 22;         // how far beside the object the detour point is
        const int SideKeepMs = 2500;      // keep the chosen side this long (no flip-flopping)

        sealed class Side { public Vehicle V; public int Sign; public int Until; }
        static readonly ConditionalWeakTable<Bot, Side> Sides = new ConditionalWeakTable<Bot, Side>();

        static int BodyRadius(VehInfo t) { return t != null && t.PhysicalRadius > 0 ? t.PhysicalRadius : 12; }

        static bool IsSolid(Vehicle v, Vehicle self)
        {
            return v != null && v != self && v is Computer && !v.IsDead && !v.bCondemned && v._state != null && v._type != null
                && v._type.PhysicalRadius >= MinSolidRadius;
        }

        /// <summary>The first built object (nearest along the way) that a walk from (x0,y0) to (x1,y1) would touch, or null.</summary>
        public static Vehicle SolidOnLine(Arena arena, short x0, short y0, short x1, short y1, int bodyRadius, Vehicle self = null)
        {
            if (arena == null)
                return null;
            double dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy, len = Math.Sqrt(len2);
            List<Vehicle> near;
            try { near = arena.getVehiclesInRange((x0 + x1) / 2, (y0 + y1) / 2, (int)(len / 2) + 140); }
            catch { return null; }
            if (near == null)
                return null;
            Vehicle best = null;
            double bestT = double.MaxValue;
            foreach (Vehicle v in near)
            {
                if (!IsSolid(v, self))
                    continue;
                double cx = v._state.positionX, cy = v._state.positionY;
                double t = len2 < 1 ? 0 : Math.Max(0, Math.Min(1, ((cx - x0) * dx + (cy - y0) * dy) / len2));
                double px = x0 + dx * t - cx, py = y0 + dy * t - cy;
                double clear = v._type.PhysicalRadius + bodyRadius + Margin;
                if (px * px + py * py >= clear * clear)
                    continue;
                // (already inside / touching it at the start: it's being pushed out - ignore it unless it's ahead)
                if (t <= 0 && ((cx - x0) * dx + (cy - y0) * dy) < 0)
                    continue;
                if (t < bestT) { bestT = t; best = v; }
            }
            return best;
        }

        public static Vehicle SolidOnLine(Bot bot, short x0, short y0, short x1, short y1)
        {
            return bot == null ? null : SolidOnLine(bot._arena, x0, y0, x1, y1, BodyRadius(bot._type), bot);
        }

        /// <summary>A point just beside <paramref name="v"/> to walk to on the way to <paramref name="dest"/>, or null.</summary>
        public static Helpers.ObjectState DetourAround(Bot bot, Vehicle v, Helpers.ObjectState dest)
        {
            if (bot?._state == null || v?._state == null || dest == null)
                return null;
            int now = Environment.TickCount;
            double bx = bot._state.positionX, by = bot._state.positionY, cx = v._state.positionX, cy = v._state.positionY;
            double ux = dest.positionX - bx, uy = dest.positionY - by, ul = Math.Sqrt(ux * ux + uy * uy);
            if (ul < 1)
                return null;
            ux /= ul; uy /= ul;
            double nx = -uy, ny = ux;   // the left-hand side of the way
            double R = v._type.PhysicalRadius + BodyRadius(bot._type) + DetourGap;
            Side s;
            int sign = 0;
            if (Sides.TryGetValue(bot, out s) && s.V == v && now - s.Until < 0)
                sign = s.Sign;
            if (sign == 0)
            {   // the side the bot is already on (the shorter way round), the other if that one is blocked
                double side = (bx - cx) * nx + (by - cy) * ny;
                sign = side >= 0 ? 1 : -1;
            }
            for (int k = 0; k < 2; k++, sign = -sign)
            {
                // beside the object, a little past its middle along the way
                short px = (short)(cx + nx * R * sign + ux * R * 0.35), py = (short)(cy + ny * R * sign + uy * R * 0.35);
                if (!EolHqPatrol.IsOpenForBot(bot, px, py) || SolidOnLine(bot, (short)bx, (short)by, px, py) != null)
                    continue;
                if (s == null) { s = new Side(); Sides.Add(bot, s); }
                s.V = v; s.Sign = sign; s.Until = now + SideKeepMs;
                return new Helpers.ObjectState { positionX = px, positionY = py };
            }
            return null;
        }

        sealed class AimCache { public int Tick; public short AimX, AimY; public Helpers.ObjectState Result; }
        static readonly ConditionalWeakTable<Bot, AimCache> Cache = new ConditionalWeakTable<Bot, AimCache>();

        /// <summary>The aim adjusted round a built object in the way (the aim itself when nothing is).</summary>
        public static Helpers.ObjectState AdjustAim(Bot bot, Helpers.ObjectState aim)
        {
            try
            {
                if (bot?._state == null || aim == null)
                    return aim;
                // (checked at most every 150 ms per bot for the same aim - this runs on every movement tick)
                int now = Environment.TickCount;
                AimCache c;
                if (Cache.TryGetValue(bot, out c) && now - c.Tick < 150 && c.AimX == aim.positionX && c.AimY == aim.positionY)
                    return c.Result ?? aim;
                if (c == null) { c = new AimCache(); Cache.Add(bot, c); }
                c.Tick = now; c.AimX = aim.positionX; c.AimY = aim.positionY; c.Result = null;
                Vehicle blk = SolidOnLine(bot, bot._state.positionX, bot._state.positionY, aim.positionX, aim.positionY);
                if (blk == null || Helpers.distanceTo(bot._state, blk._state) > 360)
                    return aim;   // (nothing in the way, or it's far ahead: deal with it when closer)
                c.Result = DetourAround(bot, blk, aim);
                return c.Result ?? aim;
            }
            catch { return aim; }
        }
    }
}
