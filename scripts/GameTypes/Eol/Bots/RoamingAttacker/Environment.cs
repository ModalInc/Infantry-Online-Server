using System;
using System.Collections.Generic;
using System.Linq;

using InfServer.Game;
using InfServer.Protocol;
using InfServer.Bots;

using Assets;

namespace InfServer.Script.GameType_Eol
{   // Script Class
    /// Provides the interface between the script and bot
    ///////////////////////////////////////////////////////
    public partial class RoamingAttacker : Bot
    {
        protected List<InfServer.Game.Player> enemiesInRange()
        {
            return _arena.getPlayersInRange(_state.positionX, _state.positionY, c_playerMaxRangeEnemies)
                .FindAll((InfServer.Game.Player p) => p._team != _team && !p.IsDead && EolBotSenseUtil.BotCanSeePlayer(_state, p)
                    && !(_baseScript != null && _baseScript.RaidIgnoresPlayer(this, p)));   // (2026-12-20: attacking the 5-flag team)
        }

        protected List<InfServer.Game.Player> friendliesInRange()
        {
            return _arena.getPlayersInRange(_state.positionX, _state.positionY, c_playerMaxRangeEnemies)
                .FindAll((InfServer.Game.Player p) => p._team == _team && !p.IsDead);
        }

        protected List<Vehicle> getFriendlyBotsInRange()
        {
            return _arena.getVehiclesInRange(_state.positionX, _state.positionY, Script_Eol.EolBotSelfAggroRange,
                delegate (Vehicle v)
                {
                    return (v is Bot) && v._team == _team;
                });
        }

        protected List<Vehicle> getEnemyBotsInRange()
        {
            Script_Eol script = _baseScript;
            return _arena.getVehiclesInRange(_state.positionX, _state.positionY, Script_Eol.EolBotSelfAggroRange,
                delegate (Vehicle v)
                {
                    Bot enemy = v as Bot;
                    if (enemy == null || script == null || !script.ShouldEolBotTeamsFight(_team, enemy._team))
                        return false;
                    // No wall-hug: only sense enemy bots with clear weapon LOS.
                    return BotCombat.CanDirectEngage(this, enemy._state);
                });
        }

        protected bool PlayerNearRaiderObjectiveEngage(InfServer.Game.Player p)
        {
            if (_baseScript != null && _baseScript.IsBountyHunterBotTeam(_team))
                return _baseScript.IsBountyHunterEngageTarget(p)
                    && Helpers.isInRange(Script_Eol.EolBotSelfAggroRange, _state, p._state);
            if (_baseScript != null && _baseScript.RaidIgnoresPlayer(this, p))
                return false;   // (2026-12-20) attacking the 5-flag team: other players only when they shot it
            return BotHostileInEngageRange(p);
        }

        protected bool BotNearRaiderObjectiveEngage(Vehicle v)
        {
            // BHB ignore other bots — hunt players only.
            if (_baseScript != null && _baseScript.IsBountyHunterBotTeam(_team))
                return false;
            return BotHostileVehicleInEngageRange(v);
        }

        protected bool BotHostileInEngageRange(InfServer.Game.Player p)
        {
            if (p == null)
                return false;
            if (_baseScript != null && _baseScript.IsBountyHunterBotTeam(_team))
                return _baseScript.IsBountyHunterEngageTarget(p)
                    && Helpers.isInRange(Script_Eol.EolBotSelfAggroRange, _state, p._state);
            if (_target == p && !p.IsDead
                && Helpers.isInRange(Script_Eol.EolBotSelfAggroRange, _state, p._state))
                return true;
            return Helpers.isInRange(Script_Eol.EolBotSelfAggroRange, _state, p._state);
        }

        protected bool BotHostileVehicleInEngageRange(Vehicle v)
        {
            if (v == null)
                return false;
            if (_baseScript != null && _baseScript.IsBountyHunterBotTeam(_team))
                return false;
            if (!Helpers.isInRange(Script_Eol.EolBotSelfAggroRange, _state, v._state))
                return false;
            Bot enemy = v as Bot;
            if (enemy == null)
                return false;
            return BotCombat.CanDirectEngage(this, enemy._state);
        }

        /// <summary>Keep fighting during flag march when hostiles are nearby or we already have a live target in range.</summary>
        protected bool BotShouldEngageInsteadOfIdle(int now)
        {
            return EolBotSenseUtil.ShouldBreakIdleForCombat(
                _arena, _state, _team, Script_Eol.EolBotSelfAggroRange, _target,
                () => HostilesNearbyCached(now));
        }

        /// <summary>
        /// Obtains a suitable target player
        /// </summary>
        protected InfServer.Game.Player getTargetPlayer(ref bool bInSight)
        {
            if (_baseScript != null && _baseScript.IsBountyHunterBotTeam(_team))
            {
                if (!_baseScript.IsBountyHunterMarkInField())
                {
                    bInSight = false;
                    return null;
                }
                InfServer.Game.Player mark = _baseScript.BountyHuntMarked;
                if (mark != null && !mark.IsDead && !mark.IsSpectator)
                {
                    _baseScript.NoteBountyHunterMarkSighting(mark);
                    bInSight = EolBotSenseUtil.BotCanSeePlayer(_state, mark)
                        && Helpers.isInRange(c_playerMaxRangeEnemies, _state, mark._state);
                    return mark;
                }
                bInSight = false;
                return null;
            }

            InfServer.Game.Player callPrefer = null;
            if (_baseScript != null)
            {
                InfServer.Game.Player callP;
                Vehicle callV;
                if (_baseScript.TryGetCombatCallAssistTarget(_team, this, Environment.TickCount, out callP, out callV, false)
                    && callP != null && !callP.IsDead)
                    callPrefer = callP;
            }

            return EolBotSenseUtil.PickHostilePlayerDistanceFirst(
                _arena, _state, _team, _type, c_playerMaxRangeEnemies, _target, callPrefer,
                delegate (InfServer.Game.Player p)
                {
                    return PlayerNearRaiderObjectiveEngage(p);
                },
                useFireHeightLos: false,
                ref bInSight,
                this,
                _baseScript);
        }

        public override void applyExplosion(Player attacker, int dmgX, int dmgY, ItemInfo.Projectile wep)
        {
            if (_baseScript != null && _baseScript.TryRejectBountyHunterHit(this, attacker))
                return;
            base.applyExplosion(attacker, dmgX, dmgY, wep);
        }
    }
}
