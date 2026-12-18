using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;

namespace CoopCaptain
{
    internal sealed class SteamLobbyBridge : IDisposable
    {
        const string Marker="CoopCaptain";
        readonly ConcurrentQueue<Action> mainThread=new ConcurrentQueue<Action>();
        Lobby? lobby;
        ulong pendingLaunchLobby;
        bool disposed,busy;
        public bool Available=>SteamClient.IsValid&&SteamClient.IsLoggedOn;
        public bool Busy=>busy;
        public bool HasLobby=>lobby.HasValue;
        /// <summary>The lobby this player is in, host or guest, or 0.</summary>
        public ulong LobbyId=>lobby.HasValue?lobby.Value.Id.Value:0;
        public string Status {get;private set;}="";
        public event Action<SteamId,string> JoinRequested;
        public event Action<string> Failed;

        public SteamLobbyBridge()
        {
            SteamFriends.OnGameLobbyJoinRequested+=OnJoinRequested;
            SteamFriends.OnGameRichPresenceJoinRequested+=OnPresenceJoin;
            var args=Environment.GetCommandLineArgs();
            for(int i=0;i+1<args.Length;i++)if(args[i].Equals("+connect_lobby",StringComparison.OrdinalIgnoreCase)&&ulong.TryParse(args[i+1],out pendingLaunchLobby))break;
        }

        public void Pump()
        {
            while(mainThread.TryDequeue(out var action))action();
            if(pendingLaunchLobby!=0&&Available&&!busy)
            {var id=pendingLaunchLobby;pendingLaunchLobby=0;BeginJoin((SteamId)id);}
        }

        /// <summary>
        /// How many Steam accounts the lobby takes, host included. It used to be two, whatever the
        /// host had chosen: with three players the third was refused by Steam at the lobby door,
        /// read the lobby's blank details and was told the versions differed. Two spare places let a
        /// player whose game crashed come back before Steam notices they left; the real limit is the
        /// host's, enforced when the connection is made.
        /// </summary>
        static int LobbySize(int players)=>Math.Min(250,Math.Max(2,players)+2);

        public void CreateAndInvite(string token,int players)
        {
            if(!Available)throw new InvalidOperationException("Steam doit être connecté pour créer une invitation.");
            if(busy)throw new InvalidOperationException("Une opération Steam est déjà en cours.");
            Wire.Token(token);busy=true;Status=Text.T("Création du salon Steam…","Creating the Steam lobby…");_ = CreateAsync(token,LobbySize(players));
        }

        async Task CreateAsync(string token,int size)
        {
            try
            {
                var created=await SteamMatchmaking.CreateLobbyAsync(size);
                if(!created.HasValue)throw new InvalidOperationException("Steam n'a pas créé le salon.");
                var value=created.Value;value.SetFriendsOnly();value.SetJoinable(true);value.MaxMembers=size;
                if(!value.SetData("cc_mod",Marker)||!value.SetData("cc_protocol",Wire.Protocol.ToString())||!value.SetData("cc_token",token))
                    throw new InvalidOperationException("Les informations de connexion Steam n'ont pas été publiées.");
                lobby=value;
                mainThread.Enqueue(()=>
                {
                    busy=false;Status=Text.T("Salon Steam prêt. Invitez un ami, ou il peut cliquer « Rejoindre la partie » dans sa liste d'amis Steam.","Steam lobby ready. Invite a friend, or they can click \"Join game\" in their Steam friends list.");
                    SteamFriends.OpenGameInviteOverlay(value.Id);
                });
            }
            catch(Exception e){QueueFailure(e);}
        }

        public void OpenInviteOverlay()
        {
            if(!lobby.HasValue)throw new InvalidOperationException("Aucun salon Steam n'est ouvert.");
            SteamFriends.OpenGameInviteOverlay(lobby.Value.Id);
        }

        void OnJoinRequested(Lobby requested,SteamId friend)=>BeginJoin(requested.Id);
        /// <summary>A friend clicked "Join game" in the Steam friends list while this game was already running.</summary>
        void OnPresenceJoin(Friend friend,string connect)
        {
            var id=SteamPresence.LobbyFrom(connect);
            if(id!=0)mainThread.Enqueue(()=>BeginJoin((SteamId)id));
        }
        void BeginJoin(SteamId id)
        {
            if(disposed||busy)return;busy=true;Status=Text.T("Connexion au salon Steam…","Joining the Steam lobby…");_ = JoinAsync(id);
        }

        async Task JoinAsync(SteamId id)
        {
            try
            {
                var joined=await SteamMatchmaking.JoinLobbyAsync(id);
                if(!joined.HasValue)throw new InvalidOperationException(Text.T("Impossible de rejoindre le salon Steam.","Could not join the Steam lobby."));
                var value=joined.Value;
                // Steam answers a refused entry (lobby full or closed) with a lobby whose details
                // are blank. That is not a version difference, and must not be called one.
                if(string.IsNullOrEmpty(value.GetData("cc_mod")))
                {
                    try{value.Leave();}catch{}
                    throw new InvalidOperationException(Text.T(
                        "Le salon Steam est complet ou fermé. Demandez à l'hôte de vérifier le nombre de joueurs choisi.",
                        "The Steam lobby is full or closed. Ask the host to check the number of players they chose."));
                }
                if(value.GetData("cc_mod")!=Marker||value.GetData("cc_protocol")!=Wire.Protocol.ToString())
                    throw new InvalidOperationException(Text.T(
                        "Cette invitation utilise une version incompatible de CoopFoundry.",
                        "This invitation uses an incompatible version of CoopFoundry."));
                var token=value.GetData("cc_token");Wire.Token(token);
                var owner=value.Owner.Id;if(!owner.IsValid)throw new InvalidOperationException("Hôte Steam introuvable.");
                lobby=value;
                mainThread.Enqueue(()=>{busy=false;Status=Text.T("Invitation Steam acceptée.","Steam invitation accepted.");JoinRequested?.Invoke(owner,token);});
            }
            catch(Exception e){QueueFailure(e);}
        }

        void QueueFailure(Exception e)
        {
            var message=e.GetBaseException().Message;
            mainThread.Enqueue(()=>{busy=false;Status=Text.T("Erreur Steam : ","Steam error: ")+message;Failed?.Invoke(message);});
        }

        public void Leave()
        {
            if(lobby.HasValue)try{lobby.Value.Leave();}catch{}
            lobby=null;busy=false;Status="";
        }
        public void Dispose()
        {
            if(disposed)return;disposed=true;SteamFriends.OnGameLobbyJoinRequested-=OnJoinRequested;SteamFriends.OnGameRichPresenceJoinRequested-=OnPresenceJoin;Leave();
        }
    }
}
