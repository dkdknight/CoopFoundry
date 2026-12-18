using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CoopCaptain
{
    /// <summary>
    /// The dedicated server's settings, read from server.cfg beside the server and overridable on
    /// the command line with --key=value (for example --port=28090).
    ///
    /// The file is plain "key = value" lines with # comments, so that an operator can edit it with
    /// Notepad. Unknown keys are reported, never silently ignored: a misspelt "pasword" that left a
    /// server open to everyone would be the worst kind of typo.
    /// </summary>
    internal sealed class ServerConfig
    {
        public string Name="CoopFoundry dedicated server";
        /// <summary>Save to host: a file name (with or without .save), a path, or empty for the most recent.</summary>
        public string Save="";
        public string Bind="0.0.0.0";
        public int Port=28080;
        /// <summary>Human players, the server not counted.</summary>
        public int MaxPlayers=4;
        /// <summary>Empty means no password. Players must type the same one (see ServerPassword).</summary>
        public string Password="";
        public bool JoinInProgress=true;
        /// <summary>
        /// When true (the default) the island stands still while nobody is connected. When false it
        /// keeps running on its own once a game has started. Before the first player arrives the
        /// island is not even loaded, so it cannot run then either way.
        /// </summary>
        public bool PauseWhenEmpty=true;
        /// <summary>Whether players may use the chat commands /speed, /pause and /resume.</summary>
        public bool PlayersCanChangeSpeed=true;
        public int MaxSpeed=3;
        /// <summary>pace = smooth (one step per frame, as 0.7.1) or fast (several, to reach ×2/×3).</summary>
        public bool SmoothPace=true;
        /// <summary>Minutes between synchronised autosaves; 0 turns them off.</summary>
        public int AutosaveMinutes=10;
        /// <summary>
        /// Where the game's Saves and Mods folders are. Empty means the normal player profile,
        /// %APPDATA%\Captain of Industry. Point it elsewhere to give the server its own saves and mods.
        /// </summary>
        public string DataRoot="";
        /// <summary>Ask the local Steam client which DLCs are installed, as the game itself does.</summary>
        public bool SteamDlcCheck=true;
        /// <summary>
        /// The address players on the Internet reach this server at (an IP or a host name). When set,
        /// the server is put on the Steam server list with it; empty keeps it off the list.
        /// </summary>
        public string PublicAddress="";
        /// <summary>
        /// Put the server on the Steam server list. Off by default: it needs a Steam session for the
        /// server's whole life, which shows the account as in game and stops it from playing on
        /// another machine (Steam allows one at a time). Only useful with an account kept for the server.
        /// </summary>
        public bool SteamListRequested;
        public bool SteamList=>SteamListRequested&&PublicAddress.Length>0;
        /// <summary>Optional secret file (live-token.txt style) instead of a password; used by the test bench.</summary>
        public string TokenFile="";

        public readonly List<string> Warnings=new List<string>();

        public static ServerConfig Load(string path,string[] args)
        {
            var config=new ServerConfig();
            if(File.Exists(path))
            {
                int number=0;
                foreach(var raw in File.ReadAllLines(path,Encoding.UTF8))
                {
                    number++;
                    var line=raw.Trim();
                    if(line.Length==0||line.StartsWith("#")||line.StartsWith(";"))continue;
                    var equal=line.IndexOf('=');
                    if(equal<=0){config.Warnings.Add($"server.cfg ligne {number} ignorée (pas de « = ») : {line}");continue;}
                    config.Set(line.Substring(0,equal).Trim(),line.Substring(equal+1).Trim(),$"server.cfg ligne {number}");
                }
            }
            else config.Warnings.Add("server.cfg introuvable ("+path+") : réglages par défaut.");
            foreach(var arg in args)
            {
                if(!arg.StartsWith("--"))continue;
                var equal=arg.IndexOf('=');
                if(equal<0)continue;
                config.Set(arg.Substring(2,equal-2),arg.Substring(equal+1),"ligne de commande");
            }
            if(config.SteamListRequested&&config.PublicAddress.Length==0)
                config.Warnings.Add("steam_list = true demande aussi public_address : serveur non listé.");
            return config;
        }

        void Set(string key,string value,string where)
        {
            value=value.Trim().Trim('"');
            switch(key.Trim().ToLowerInvariant().Replace('-','_'))
            {
                case "name":Name=value;break;
                case "save":Save=value;break;
                case "bind":Bind=value;break;
                case "port":Port=Int(value,Port,1024,65535,key,where);break;
                case "max_players":MaxPlayers=Int(value,MaxPlayers,1,7,key,where);break;
                case "password":Password=value;break;
                case "join_in_progress":JoinInProgress=Bool(value,JoinInProgress,key,where);break;
                case "pause_when_empty":PauseWhenEmpty=Bool(value,PauseWhenEmpty,key,where);break;
                case "players_can_change_speed":PlayersCanChangeSpeed=Bool(value,PlayersCanChangeSpeed,key,where);break;
                case "pace":
                    var pace=value.ToLowerInvariant();
                    if(pace=="smooth"||pace=="fluide")SmoothPace=true;
                    else if(pace=="fast"||pace=="rapide")SmoothPace=false;
                    else Warnings.Add($"{where} : pace={value} invalide (attendu smooth ou fast) ; {(SmoothPace?"smooth":"fast")} conservé.");
                    break;
                case "max_speed":MaxSpeed=Int(value,MaxSpeed,1,10,key,where);break;
                case "autosave_minutes":AutosaveMinutes=Int(value,AutosaveMinutes,0,240,key,where);break;
                case "data_root":DataRoot=value;break;
                case "steam_dlc_check":SteamDlcCheck=Bool(value,SteamDlcCheck,key,where);break;
                case "token_file":TokenFile=value;break;
                case "steam_list":SteamListRequested=Bool(value,SteamListRequested,key,where);break;
                case "public_address":
                    if(value.Length==0||ServerListing.ValidAddress(value))PublicAddress=value;
                    else Warnings.Add($"{where} : public_address={value} invalide (adresse IP ou nom d'hôte attendu) ; serveur non listé.");
                    break;
                case "game_root":break; // read by the launcher, not by the server
                default:Warnings.Add($"{where} : réglage inconnu « {key} » ignoré.");break;
            }
        }

        int Int(string value,int fallback,int min,int max,string key,string where)
        {
            int result;
            if(int.TryParse(value,NumberStyles.Integer,CultureInfo.InvariantCulture,out result)&&result>=min&&result<=max)return result;
            Warnings.Add($"{where} : {key}={value} invalide (attendu {min} à {max}) ; {fallback} conservé.");
            return fallback;
        }

        bool Bool(string value,bool fallback,string key,string where)
        {
            switch(value.ToLowerInvariant())
            {
                case "1":case "true":case "yes":case "oui":case "on":return true;
                case "0":case "false":case "no":case "non":case "off":return false;
            }
            Warnings.Add($"{where} : {key}={value} invalide (attendu true/false) ; {fallback} conservé.");
            return fallback;
        }

        public string ResolvedDataRoot=>string.IsNullOrWhiteSpace(DataRoot)
            ?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Captain of Industry")
            :Path.GetFullPath(Environment.ExpandEnvironmentVariables(DataRoot));

        public string Describe()
            =>$"nom=« {Name} » adresse={Bind}:{Port} joueurs={MaxPlayers} mot-de-passe={(Password.Length>0?"oui":"non")} "
             +$"rejoindre-en-cours={JoinInProgress} pause-si-vide={PauseWhenEmpty} vitesse-par-les-joueurs={PlayersCanChangeSpeed} "
             +$"(max {MaxSpeed}) rythme={(SmoothPace?"fluide":"rapide")} sauvegarde-auto={AutosaveMinutes} min données={ResolvedDataRoot} "
             +$"liste-steam={(SteamList?PublicAddress+":"+Port:"non")}";
    }
}
