using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;

namespace CoopCaptain
{
    /// <summary>
    /// Keeps this server on the Steam server list (see ServerListing): one public lobby, opened
    /// once, whose data is rewritten whenever what it describes changes.
    ///
    /// Needs Steam running on this machine, logged in to an account that owns the game, exactly
    /// like the DLC check. While the lobby is open, Steam shows that account as playing.
    /// </summary>
    internal sealed class ServerDirectory:IDisposable
    {
        readonly Action<string> log;
        readonly Dictionary<string,string> written=new Dictionary<string,string>();
        Lobby? lobby;
        Task<Lobby?> creating;
        DateTime retryAt=DateTime.MinValue,rewriteAt=DateTime.MinValue;
        bool reportedOffline;

        public ServerDirectory(Action<string> log){this.log=log;}

        public void Update(ServerListing listing)
        {
            if(!SteamClient.IsValid)
            {
                if(!reportedOffline){reportedOffline=true;log("Liste des serveurs : Steam indisponible, serveur non listé.");}
                return;
            }
            if(lobby==null)
            {
                if(creating==null)
                {
                    if(DateTime.UtcNow<retryAt)return;
                    creating=SteamMatchmaking.CreateLobbyAsync(Math.Max(2,listing.MaxPlayers+1));
                }
                if(!creating.IsCompleted)return;
                Lobby? made=null;
                try{made=creating.Result;}catch(Exception e){log("Liste des serveurs : "+e.GetBaseException().Message);}
                creating=null;
                if(made==null)
                {
                    retryAt=DateTime.UtcNow.AddMinutes(1);
                    log("Liste des serveurs : Steam n'a pas créé l'annonce ; nouvel essai dans une minute.");
                    return;
                }
                lobby=made;written.Clear();
                lobby.Value.SetPublic();lobby.Value.SetJoinable(true);
                log($"Liste des serveurs : annoncé sur Steam (salon {lobby.Value.Id.Value}) comme {listing.Address}:{listing.Port}.");
            }
            // Everything is written again now and then, in case Steam lost some of it.
            if(DateTime.UtcNow>=rewriteAt){written.Clear();rewriteAt=DateTime.UtcNow.AddMinutes(5);}
            foreach(var pair in listing.ToData())
            {
                if(written.TryGetValue(pair.Key,out var old)&&old==pair.Value)continue;
                if(lobby.Value.SetData(pair.Key,pair.Value))written[pair.Key]=pair.Value;
            }
        }

        public void Dispose()
        {
            try{lobby?.Leave();}catch{}
            lobby=null;
        }
    }
}
