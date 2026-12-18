using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;

namespace CoopCaptain
{
    /// <summary>
    /// The list of dedicated servers, kept by Steam.
    ///
    /// A server that wants to be found on the Internet opens a public Steam lobby under the game's
    /// own app id and writes its description into the lobby's data; players ask Steam for every
    /// lobby carrying the CoopFoundry tag. Nobody joins that lobby: it is only a notice board, and
    /// the connection itself is the ordinary direct-IP one, to the address the server announces.
    /// This needs no web site of our own and nothing from the game's publisher - lobbies are the
    /// same Steam feature the mod already uses for invitations.
    ///
    /// Steam cannot tell a player the server's Internet address, so the server has to state it
    /// (public_address in server.cfg). Without it the server is not listed; it can still be found
    /// on the local network.
    /// </summary>
    internal sealed class ServerListing
    {
        public const string Tag="coopfoundry_server";
        public const int MaxListed=60;

        public string Name="",Address="",Version="";
        public int Port,Protocol,Players,MaxPlayers,Speed;
        public bool Password,Paused,Running;
        public string Mods="";
        public ulong LobbyId;

        public override string ToString()=>Address+":"+Port;

        /// <summary>The lobby data describing a server. Every value is text, as Steam stores it.</summary>
        public Dictionary<string,string> ToData()
        {
            string I(int v)=>v.ToString(CultureInfo.InvariantCulture);
            return new Dictionary<string,string>
            {
                {Tag,"1"},
                {"cf_protocol",I(Protocol)},
                {"cf_version",Version??""},
                {"cf_name",Clip(Name,64)},
                {"cf_address",Clip(Address,253)},
                {"cf_port",I(Port)},
                {"cf_password",Password?"1":"0"},
                {"cf_players",I(Players)},
                {"cf_max",I(MaxPlayers)},
                {"cf_speed",I(Speed)},
                {"cf_paused",Paused?"1":"0"},
                {"cf_running",Running?"1":"0"},
                {"cf_mods",Clip(Mods,400)},
            };
        }

        /// <summary>Reads a description written by someone else's server. Null when it is unusable; nothing in it is trusted further than display and a TCP address.</summary>
        public static ServerListing FromData(Func<string,string> get)
        {
            if(get(Tag)!="1")return null;
            int I(string key,int min,int max){return int.TryParse(get(key),NumberStyles.Integer,CultureInfo.InvariantCulture,out var v)&&v>=min&&v<=max?v:-1;}
            var listing=new ServerListing
            {
                Protocol=I("cf_protocol",0,1000000),
                Version=Clip(get("cf_version"),32),
                Name=Clip(get("cf_name"),64),
                Address=(get("cf_address")??"").Trim(),
                Port=I("cf_port",1024,65535),
                Password=get("cf_password")=="1",
                Players=Math.Max(0,I("cf_players",0,64)),
                MaxPlayers=Math.Max(0,I("cf_max",0,64)),
                Speed=Math.Max(0,I("cf_speed",0,100)),
                Paused=get("cf_paused")=="1",
                Running=get("cf_running")=="1",
                Mods=Clip(get("cf_mods"),400),
            };
            if(listing.Port<0||!ValidAddress(listing.Address))return null;
            if(listing.Name.Length==0)listing.Name=listing.Address;
            return listing;
        }

        static string Clip(string s,int max)
        {
            s=new string((s??"").Where(c=>!char.IsControl(c)).ToArray()).Trim();
            return s.Length>max?s.Substring(0,max):s;
        }

        /// <summary>A host name or an IP address, nothing else: it goes straight into a TCP connect.</summary>
        public static bool ValidAddress(string address)
        {
            if(string.IsNullOrEmpty(address)||address.Length>253)return false;
            if(System.Net.IPAddress.TryParse(address,out _))return true;
            foreach(var label in address.Split('.'))
                if(label.Length==0||label.Length>63||label.StartsWith("-")||label.EndsWith("-")
                    ||!label.All(c=>c<128&&(char.IsLetterOrDigit(c)||c=='-')))return false;
            return true;
        }

        /// <summary>One line for the server list in the CoopFoundry panel.</summary>
        /// <summary>The short line for a button: name, players, state, padlock. Never long.</summary>
        public string Title()
        {
            var state=!Running?Text.T("en attente","waiting"):Paused?Text.T("en pause","paused"):"×"+Speed;
            var name=Name.Length>40?Name.Substring(0,39)+"…":Name;
            return $"{name}   {Players}/{MaxPlayers}   {state}"+(Password?Text.T("   [mot de passe]","   [password]"):"");
        }

        /// <summary>The small print under it: incompatibility first, then the mods, cut short.</summary>
        public string Details()
        {
            var parts=new List<string>();
            if(Protocol!=Wire.Protocol)parts.Add(Text.T($"version {Version} incompatible",$"version {Version}, incompatible"));
            if(Mods.Length>0)parts.Add(Text.T("mods : ","mods: ")+(Mods.Length>140?Mods.Substring(0,139)+"…":Mods));
            return string.Join(" — ",parts.ToArray());
        }

        public string Describe()
        {
            var state=!Running?Text.T("en attente","waiting"):Paused?Text.T("en pause","paused"):"×"+Speed;
            var line=$"{Name} — {Players}/{MaxPlayers} — {state}";
            if(Password)line+=Text.T(" — mot de passe"," — password");
            if(Protocol!=Wire.Protocol)line+=Text.T($" — version {Version} incompatible",$" — version {Version}, incompatible");
            if(Mods.Length>0)line+=Text.T(" — mods : "," — mods: ")+Mods;
            return line;
        }

        /// <summary>Asks Steam for every listed server, worldwide. Runs on the game's Steam client.</summary>
        public static async Task<List<ServerListing>> QueryAsync()
        {
            var result=new List<ServerListing>();
            if(!SteamClient.IsValid)throw new InvalidOperationException(Text.T("Steam n'est pas disponible.","Steam is not available."));
            var lobbies=await SteamMatchmaking.LobbyList.FilterDistanceWorldwide().WithKeyValue(Tag,"1").WithMaxResults(MaxListed).RequestAsync();
            if(lobbies==null)return result;
            foreach(var lobby in lobbies)
            {
                var listing=FromData(key=>lobby.GetData(key));
                if(listing==null)continue;
                listing.LobbyId=lobby.Id.Value;
                result.Add(listing);
            }
            return result.OrderBy(x=>x.Protocol!=Wire.Protocol).ThenByDescending(x=>x.Players).ThenBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
