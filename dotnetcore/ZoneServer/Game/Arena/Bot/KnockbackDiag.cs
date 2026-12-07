using System;
using System.IO;

namespace InfServer.Bots
{
    /// <summary>
    /// (2026-12-07 test) Knockback measurement: a real player's own client reports its velocity after a blast, so the
    /// player's curve is the truth the bots must copy. While the file "knockback_diag.on" sits next to ZoneServer.exe,
    /// every player update (pos, velocity, thrust direction, item) and every bot blast (+ its velocity for 1.5 s after) goes
    /// to eol-knockback.log. Same units on both sides (velocity as on the wire).
    /// </summary>
    public static class KnockbackDiag
    {
        static int _tickChecked;
        static bool _on;
        static readonly object _lock = new object();

        public static bool On
        {
            get
            {
                int now = Environment.TickCount;
                if (now - _tickChecked > 1000 || _tickChecked == 0)
                {
                    _tickChecked = now;
                    try { _on = File.Exists("knockback_diag.on"); } catch { _on = false; }
                }
                return _on;
            }
        }

        public static void Write(string line)
        {
            if (!On)
                return;
            try
            {
                lock (_lock)
                    File.AppendAllText("eol-knockback.log",
                        DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine);
            }
            catch { }
        }
    }
}
