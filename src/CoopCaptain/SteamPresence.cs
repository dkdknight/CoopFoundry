using System;
using Steamworks;

namespace CoopCaptain
{
    /// <summary>
    /// What Steam shows friends about a CoopFoundry session.
    ///
    /// The headline under the game's name in the friends list can only come from text the publisher
    /// has declared on Steamworks, and the game declares none, so a mod cannot change it. What a mod
    /// can set without the publisher: the "status" line (shown in View game info), the "connect"
    /// string that turns on Steam's own "Join game" button, and a player group that keeps the people
    /// of one session together in the friends list.
    ///
    /// Only a Steam session publishes "connect": it carries the Steam lobby, which friends could join
    /// by invitation anyway. A direct-IP session never does, because that would hand the host's
    /// address to every friend.
    /// </summary>
    internal static class SteamPresence
    {
        static string lastStatus,lastConnect,lastGroup,lastSize;
        static bool cleared=true;

        public static void Show(string status,string connect,string group,int groupSize)
        {
            try
            {
                if(!SteamClient.IsValid)return;
                var size=groupSize>0?groupSize.ToString():null;
                if(status==lastStatus&&connect==lastConnect&&group==lastGroup&&size==lastSize&&!cleared)return;
                SteamFriends.SetRichPresence("status",status??"");
                SteamFriends.SetRichPresence("connect",connect??"");
                SteamFriends.SetRichPresence("steam_player_group",group??"");
                SteamFriends.SetRichPresence("steam_player_group_size",group==null?"":size??"");
                lastStatus=status;lastConnect=connect;lastGroup=group;lastSize=size;cleared=false;
            }
            catch{}
        }

        public static void Clear()
        {
            if(cleared)return;
            try{if(SteamClient.IsValid)SteamFriends.ClearRichPresence();}catch{}
            lastStatus=lastConnect=lastGroup=lastSize=null;cleared=true;
        }

        /// <summary>The lobby a "connect" string names, as Steam passes it back when a friend clicks Join.</summary>
        public static ulong LobbyFrom(string connect)
        {
            if(string.IsNullOrEmpty(connect))return 0;
            var parts=connect.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            for(int i=0;i+1<parts.Length;i++)
                if(parts[i].Equals("+connect_lobby",StringComparison.OrdinalIgnoreCase)&&ulong.TryParse(parts[i+1],out var id))return id;
            return 0;
        }
    }
}
