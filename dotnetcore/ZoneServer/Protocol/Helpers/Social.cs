using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using InfServer.Network;
using InfServer.Game;


namespace InfServer.Protocol
{	/// <summary>
	/// Provides a series of functions for easily serialization of packets
	/// </summary>
	public partial class Helpers
	{	// Member Classes
		//////////////////////////////////////////////////
		public enum ChartType
		{
			ScoreOnlinePlayers = 0,
			ScoreLifetime = 1,
			ScoreCurrentGame = 2,
			ScoreDaily = 3,
			ScoreWeekly = 4,
			ScoreMonthly = 5,
			ScoreYearly = 6,
			ScoreHistoryDaily = 7,
			ScoreHistoryWeekly = 8,
			ScoreHistoryMonthly = 9,
			ScoreHistoryYearly = 10,
			ScorePreviousGame = 17,
			ScoreCurrentSession = 18,
		}
		
		///////////////////////////////////////////////////
		// Member Functions
		//////////////////////////////////////////////////
		/// <summary>
		/// Sends arena messages to a player
		/// </summary>
		static public void Social_ArenaChat(Player target, string message, int bong)
		{	//Prepare the chat packet
			// (2026-11-29) long text crashes the client: split into short lines (ChatLines)
			foreach (string line in ChatLines(message))
			{
				SC_Chat chat = new SC_Chat();

				chat.bong = (byte)bong;
				chat.chatType = Chat_Type.Arena;
				chat.message = line;
				chat.from = "";

				//Send it
				target._client.sendReliable(chat);
				bong = 0;   // (the sound only once)
			}
		}

		/// <summary>(2026-11-29, owner: "make sure no long strings like that are anywhere so it does not crash the game") the
		/// game client crashes on a chat line that is too long (a ~340 character line did; ~210 has always been fine). Server
		/// messages longer than <see cref="SC_Chat.SafeLineLength"/> are split at a space into several lines; a leading colour
		/// code (&amp;, #, @, ~, !, ^, *) is repeated on each line.</summary>
		static public List<string> ChatLines(string message)
		{
			List<string> lines = new List<string>();
			if (message == null || message.Length <= SC_Chat.SafeLineLength)
			{
				lines.Add(message);
				return lines;
			}
			string code = "&#@~!^*".IndexOf(message[0]) >= 0 ? message.Substring(0, 1) : "";
			string rest = message;
			int safety = 20;
			while (rest.Length > 0 && safety-- > 0)
			{
				int room = SC_Chat.SafeLineLength - (lines.Count == 0 ? 0 : code.Length);
				if (rest.Length <= room)
				{
					lines.Add((lines.Count == 0 ? "" : code) + rest);
					break;
				}
				int cut = rest.LastIndexOf(' ', room);
				if (cut < room / 2)
					cut = room;
				lines.Add((lines.Count == 0 ? "" : code) + rest.Substring(0, cut).TrimEnd());
				rest = rest.Substring(cut).TrimStart();
			}
			return lines;
		}

        ///////////////////////////////////////////////////
        // Member Functions
        //////////////////////////////////////////////////
        /// <summary>
        /// Sends arena messages to a player
        /// </summary>
        static public void Social_ArenaChat(Arena target, string chat, string from, string message)
        {	//Prepare the chat packet
            SC_Chat schat = new SC_Chat();

            schat.chatType = Chat_Type.PrivateChat;
            schat.message = chat + ":" + message;
            schat.from = from;
            

            foreach (Player p in target.Players)
            {
                if (p._alias == from)
                    continue;

                p._client.sendReliable(schat);
            }
        }

		/// <summary>
		/// Sends arena messages to players
		/// </summary>
		static public void Social_ArenaChat(IChatTarget a, string message, int bong)
		{	//Prepare the chat packet
			List<Player> targets = new List<Player>(a.getChatTargets());
			foreach (string line in ChatLines(message))
			{
				SC_Chat chat = new SC_Chat();

				chat.bong = (byte)bong;
				chat.chatType = Chat_Type.Arena;
				chat.message = line;
				chat.from = "";

				//Send it to all arena participants
				foreach (Player player in targets)
					player._client.sendReliable(chat);
				bong = 0;
			}
		}

		/// <summary>
		/// Sends arena messages to players
		/// </summary>
		static public void Social_ArenaChat(IEnumerable<Player> players, string message, int bong)
		{	//Prepare the chat packet
			List<Player> targets = new List<Player>(players);
			foreach (string line in ChatLines(message))
			{
				SC_Chat chat = new SC_Chat();

				chat.bong = (byte)bong;
				chat.chatType = Chat_Type.Arena;
				chat.message = line;
				chat.from = "";

				//Send it to all arena participants
				foreach (Player player in targets)
					player._client.sendReliable(chat);
				bong = 0;
			}
		}

		/// <summary>
		/// Sends a player banner update to a list of players
		/// </summary>
		static public void Social_ArenaBanners(IEnumerable<Player> players, Player player)
		{	//Got a banner? 
            if (player._bannerData == null)
                return;

			//Send each player's banner
			SC_Banner banner = new SC_Banner();
			banner.player = player;

			foreach (Player plyr in player._arena.Players)
			{
                if (plyr != player)
				{
                    plyr._client.sendReliable(banner);
                }
            }                
		}

		/// <summary>
		/// Sends all player banners in an arena to a specific player
		/// </summary>
		static public void Social_ArenaBanners(Player player, Arena arena)
		{	//Send each player's banner
			foreach (Player plyr in player._arena.Players)
			{	//Got a banner?
				if (plyr._bannerData == null)
					continue;

				SC_Banner banner = new SC_Banner();
				banner.player = plyr;

                if (plyr != player)
                    player._client.sendReliable(banner);
			}
		}

		/// <summary>
		/// Sets a player's banner
		/// </summary>
		static public void Social_UpdateBanner(Player player)
		{	//Got a banner?
			if (player._bannerData == null)
				return;

			SC_Banner banner = new SC_Banner();
			banner.player = player;

			player._client.sendReliable(banner);
		}

		/// <summary>
		/// Updates/sends an arena message
		/// </summary>
		static public void Social_TickerMessage(Player p, byte colour, int timer, string tickerMessage)
		{	//Prepare the packet
			SC_ArenaMessage msg = new SC_ArenaMessage();

			msg.colour = colour;
			msg.tickerMessage = tickerMessage;
			msg.timer = (uint)timer;

			p._client.sendReliable(msg);
		}
	}
}
