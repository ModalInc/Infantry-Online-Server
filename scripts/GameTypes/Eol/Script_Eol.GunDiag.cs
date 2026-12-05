using System;
using System.Collections.Generic;
using System.Text;

using InfServer.Bots;
using InfServer.Game;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>(2026-12-05, local test only) *gundiag: for 20 s logs, every poll, each seated gunner's turret yaw (what is
    /// sent), its body yaw, its vehicle's yaw / position - Harrier and tank side by side - to compare how smooth they are.</summary>
    public partial class Script_Eol
    {
        int _gunDiagUntil, _gunDiagFlush;
        readonly Dictionary<Bots.Bot, StringBuilder> _gunDiag = new Dictionary<Bots.Bot, StringBuilder>();

        bool TryGunDiagCommand(InfServer.Game.Player player, string cmd)
        {
            if (!cmd.Equals("gundiag"))
                return false;
            if (!IsEolModerator(player)) { player.sendMessage(-1, "Moderators only."); return true; }
            _gunDiagUntil = Environment.TickCount + 20000;
            _gunDiag.Clear();
            player.sendMessage(0, "&Gunner diagnostics: logging for 20 s.");
            return true;
        }

        void PollGunDiag(int now)
        {
            if (_gunDiagUntil == 0)
                return;
            if (now - _gunDiagUntil >= 0)
            {
                _gunDiagUntil = 0;
                FlushGunDiag();
                return;
            }
            foreach (Bots.Bot b in _arena.ActiveBots)
            {
                if (b == null || b.SeatVehicle == null || b.IsDead || b.SeatVehicle._type == null)
                    continue;
                StringBuilder sb;
                if (!_gunDiag.TryGetValue(b, out sb))
                    _gunDiag[b] = sb = new StringBuilder();
                Vehicle ride = b.RideOn;
                sb.AppendFormat(" {0}:{1}/aim{6:0}({7})/{2}/{3}@{4},{5}", now % 100000, b.SeatYaw, b._state.yaw,
                    ride != null ? ride._state.yaw : -1, ride != null ? ride._state.positionX : -1, ride != null ? ride._state.positionY : -1,
                    b.LastAimAngle, b.LastAimAgeMs);
            }
            if (now - _gunDiagFlush > 2000)
            {
                _gunDiagFlush = now;
                FlushGunDiag();
            }
        }

        void FlushGunDiag()
        {
            foreach (KeyValuePair<Bots.Bot, StringBuilder> kv in _gunDiag)
                if (kv.Value.Length > 0)
                {
                    Log.write(TLog.Normal, "[gundiag] {0} {1} in {2} (tick:sentYaw/bodyYaw/vehYaw@x,y):{3}", kv.Key._alias, kv.Key._type.Name,
                        kv.Key.SeatVehicle != null && kv.Key.SeatVehicle._type != null ? kv.Key.SeatVehicle._type.Name : "?", kv.Value);
                    kv.Value.Clear();
                }
        }
    }
}
