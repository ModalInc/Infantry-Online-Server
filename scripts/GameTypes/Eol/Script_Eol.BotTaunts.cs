using System;

using InfServer.Game;
using InfServer.Protocol;

namespace InfServer.Script.GameType_Eol
{
    /// <summary>
    /// (2026-11-27, owner: "when bot kills a real player have a funny kill macro that eolers used to do.. Playername is the
    /// player the bot killed") the bot says one of these in public chat, under its own name, when it kills a real player.
    /// At most one taunt every BotTauntGapMs arena-wide so a big fight doesn't flood the chat.
    /// </summary>
    public partial class Script_Eol
    {
        public const bool BotKillTauntChatEnabled = true;
        const int BotTauntGapMs = 3000;
        int _tickLastBotTaunt;

        static readonly string[] BotKillTaunts =
        {
            "Eased. {0}, get good.",
            "2ez {0}, rofl.",
            "L0L get absolutely pwnd {0}",
            "Everyone saw that, you got smoked, {0}.",
            "Was it as good for you as it was for me, {0}?",
            "GG ez, {0}.",
            // (2026-11-29, owner: "add more kill macros ... include their playername in there always")
            "Get pwnt {0}.",
            "Way2Ez {0}.",
            "Lmao! That was hilarious {0}.",
            "Ez {0}.",
            "Sit down {0}.",
            "{0}, respawn and try again lol",
            "Owned. Next. Sorry {0}.",
            "Not even close {0}.",
            "Thanks for the free kill {0}.",
            "{0} has left the chat. Permanently.",
            "Did you even shoot back {0}?",
            "Pwned and owned, {0}.",
            "Rekt. Absolutely rekt {0}.",
            "{0}, were you lagging or just bad?",
            "{0}, that one's going in the highlight reel.",
            "Too slow {0}.",
            "That's going on my wall {0}.",
            "Ez clap {0}.",
            "{0}, try turning your monitor on.",
            "Back to the dropship {0}.",
            "Imagine losing to a bot. Couldn't be me {0}.",
            "That one's for my squad, {0}.",
            "hahaha {0} what was that",
            "Get rolled {0}.",
            "Bye bye {0}.",
            "Was that your best {0}?",
            "{0}, uninstall.",
            "Free exp, thanks {0}.",
            "lol nice try {0}.",
            "Don't worry {0}, it happens to everyone. Mostly you.",
        };

        void BotKillTauntChat(Bots.Bot bot, InfServer.Game.Player victim)
        {
            if (!BotKillTauntChatEnabled || _arena == null || bot == null || victim == null || string.IsNullOrEmpty(victim._alias))
                return;
            int now = Environment.TickCount;
            if (_tickLastBotTaunt != 0 && now - _tickLastBotTaunt < BotTauntGapMs)
                return;
            _tickLastBotTaunt = now;
            string from = string.IsNullOrEmpty(bot._alias) ? "Bot" : bot._alias;
            string line = string.Format(BotKillTaunts[_arena._rand.Next(BotKillTaunts.Length)], victim._alias);
            Helpers.Player_RouteChatRaw(_arena, from, line, 0, Helpers.Chat_Type.Normal);
        }
    }
}
