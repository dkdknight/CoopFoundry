using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using Mafi;
using Mafi.Core;
#if !COOP_SERVER
using Mafi.Unity;
#endif
using Steamworks;

namespace CoopCaptain
{
    internal sealed class Session : IDisposable
    {
        public Link Link { get; private set; }
        public bool Active=>Link!=null;
        public bool Host=>Link?.Host==true;
        public bool Running {get;private set;}
        public bool Loading {get;private set;}
        public bool CanReconnect=>failed&&game!=null&&Link!=null&&(!UsesSteam||Host);
        public bool UsesSteam {get;private set;}
        public string Status=Text.T("Hors ligne","Offline");
        public long Frame {get;private set;}
        public int Resyncs {get;private set;}
        public string LastDesyncReason {get;private set;}="";

        /// <summary>
        /// A sentence a player can read, in their own language. The full reason runs to several
        /// hundred characters of hashes, step budgets and per-vehicle gaps; it belongs in the log,
        /// where someone is reading it to fix the mod, not in a panel in the corner of a game.
        /// </summary>
        public string LastDesyncSummary=>Resyncs==0?"":Text.T(
            $"Les deux parties se sont écartées {Resyncs} fois ; l'état de l'hôte a été rechargé. "
            +"Le détail est dans le journal de session.",
            $"The two games drifted apart {Resyncs} time(s); the host's state was reloaded. "
            +"The details are in the session log.");
        public readonly List<string> Chat=new List<string>();
        internal long Epoch=>epoch;
        internal bool AwaitingAck=>awaitingAck;
        internal bool Failed=>failed;
        internal GameBridge TestBridge=>game;
        internal void InjectTestDivergence(){if(Host||game==null)throw new InvalidOperationException();game.Sim.SetSimPause(true);}
#if COOP_SERVER
        // The dedicated server (src/Server) has no Unity menu: it loads islands itself.
        public IServerGameLoader Main;
#else
        public IMain Main;
#endif
        readonly string cache;
        readonly Action<string> log;
        SaveReceiver receiver;
        GameBridge game;
        string hostPath;
        bool transferStarted, ownReady, failed,rawMismatchReported;

        /// <summary>
        /// What the host knows about one of the other players. There used to be one of each of
        /// these fields, because there was one other player; each of them now belongs to somebody in
        /// particular, which is what lets the host wait for all of them, tell their actions apart,
        /// and eventually put one of them right without disturbing the rest.
        /// </summary>
        sealed class PeerState
        {
            public int Id;
            /// <summary>Who this player is in a command's <c>Owner</c> field.</summary>
            public byte Owner;
            public bool Ready;
            public int Step;
            public byte[] Hash;
            /// <summary>Last command identifier accepted from them, so none is replayed.</summary>
            public long CommandId;
            public bool AwaitingAck;
            public DateTime FrameSentAt;
            public bool Started;
            /// <summary>The next frame this player still has to be sent.</summary>
            public long NextFrame;
            public long RecoveredAtFrame;
            /// <summary>Whether the wait for them to finish loading has already been mentioned.</summary>
            public bool WaitReported;
            /// <summary>Acknowledgements let through unverified while they were behind.</summary>
            public int CatchUpAcks;
            public DateTime LastRecoveredAt;
            public int RapidRecoveries;
            /// <summary>
            /// True once they are playing the same frame as everyone else. Until then they are
            /// catching up and are deliberately left out of the wait for acknowledgements, so that
            /// one player being behind never holds the others still.
            /// </summary>
            public bool InStep;
        }

        readonly Dictionary<int,PeerState> peerStates=new Dictionary<int,PeerState>();

        PeerState StateOf(int peerId)
        {
            PeerState state;
            if(!peerStates.TryGetValue(peerId,out state))
            {
                // Peer identifiers start at one and a command's owner is a single byte, so the host
                // is nought and there is room for two hundred and fifty-five others.
                if(peerId<1||peerId>255)throw new InvalidDataException(
                    Text.T("Identifiant de joueur hors limite.","Player identifier out of range."));
                state=new PeerState{Id=peerId,Owner=(byte)peerId};
                peerStates.Add(peerId,state);
                log($"Joueur {peerId} suivi par l'hôte (propriétaire de commande {state.Owner}).");
            }
            return state;
        }

        /// <summary>
        /// How many people may share the island, host included. Two keeps the mod exactly as it has
        /// always been; more needs the host to press start, or to wait until the room is full.
        /// </summary>
        public int MaxPlayers=2;

        /// <summary>
        /// Whether someone may still join once the game has started. They are handed the world as it
        /// is and catch up on their own; nobody else stops.
        ///
        /// On by default. It was off, on the reasoning that an unexpected guest mid-session is a
        /// surprise rather than a feature — but the same switch governs whether somebody who has
        /// dropped out may come back, and being unable to return to the game you were just playing
        /// is not a surprise anyone wants protecting from. A host who truly wants a sealed room can
        /// still say so.
        /// </summary>
        public bool AllowJoinInProgress=true;

        /// <summary>
        /// Host side: whether the other players may change the game speed. Their own speed buttons
        /// still never reach the simulation directly - a request goes to the host, which issues the
        /// change itself, so it stays one command at one frame on every machine. Told to each player
        /// in Kind.Start.
        /// </summary>
        public int PlayerSpeedLimit;
        /// <summary>
        /// One simulation step per frame, as up to 0.7.1: the cleanest picture and the quickest answer
        /// to building, at the cost of not always reaching ×2 or ×3. Off, frames grow with the round
        /// trip so the chosen speed is reached (0.7.2 onwards). Only the host's setting counts.
        /// </summary>
        public bool SmoothPace=true;
        /// <summary>Joining side: the highest speed the host accepts from players, 0 when it accepts none.</summary>
        public int HostSpeedLimit {get;private set;}
        DateTime lastSpeedRequest;
        bool startRequested;
        int lastAnnouncedPlayers=-1;

        /// <summary>Whether the host is still in the room, able to start or to wait for more.</summary>
        public bool CanStart=>Host&&!transferStarted&&!Running&&Link!=null&&Link.PeerCount>0;

        /// <summary>How many are in the room, host included.</summary>
        public int PlayerCount=>Link==null?1:Link.PeerCount+1;

        /// <summary>Starts the game with whoever is here.</summary>
        public void StartWithCurrentPlayers()
        {
            if(!CanStart)throw new InvalidOperationException(
                Text.T("Aucun joueur à attendre.","No player to start with."));
            startRequested=true;
        }

        static string[] Names(IReadOnlyList<Link.Peer> peers)
        {
            var list=new List<string>();
            foreach(var p in peers)list.Add($"joueur {p.Id} ({p.Origin})");
            return list.ToArray();
        }

        /// <summary>Everyone the host is currently arbitrating for.</summary>
        IEnumerable<PeerState> ActivePeers=>peerStates.Values;

        // Small helpers rather than LINQ, to keep allocations out of a loop that runs every frame.
        static bool AllOf(IEnumerable<PeerState> items,Func<PeerState,bool> test)
        {foreach(var x in items)if(!test(x))return false;return true;}
        static PeerState FirstOrNull(IEnumerable<PeerState> items,Func<PeerState,bool> test)
        {foreach(var x in items)if(test(x))return x;return null;}
        static int Count(IEnumerable<PeerState> items,Func<PeerState,bool> test)
        {int n=0;foreach(var x in items)if(test(x))n++;return n;}
        static string[] Map(IEnumerable<PeerState> items,Func<PeerState,string> text)
        {var list=new List<string>();foreach(var x in items)list.Add(text(x));return list.ToArray();}

        bool awaitingAck{get{foreach(var p in peerStates.Values)if(p.AwaitingAck)return true;return false;}}

        /// <summary>
        /// Who this machine is in a command's <c>Owner</c> field. The host is nought and knows it
        /// from the start; everyone else is told by the host when the game begins, because only the
        /// host knows how many players there are and in what order they arrived.
        /// </summary>
        byte myOwner;
        bool resumeAfterLoad;
        /// <summary>
        /// The shared game is held paused while somebody loads the world they were just sent, and
        /// let go once every player is back in the present. Left running, a player who needs fifty
        /// seconds to load comes back hundreds of frames behind, replays them more slowly than the
        /// host produces new ones, and is recovered again before ever catching up.
        /// </summary>
        public bool HoldingForLoad { get; private set; }
        bool resumeAfterHold;
        /// <summary>What a pause or resume asked for during a hold means once the hold ends.</summary>
        public void SetResumeAfterHold(bool resume){resumeAfterHold=resume;}
        long epoch;
        int lastBatchSteps=1,lastPacingMs=100;
        byte[] ownHash, frameHash;
        int frameEntityCount;
        long frameVehicleFingerprint,framePathFindingFingerprint;
        long frameVehicleMotionFingerprint,frameVehicleIntentFingerprint;
        int motionPhaseReports,intentReports;
        long pathFindingPhaseReports;
        int automaticResyncs,matchingDigestStreak;
        DateTime lastResyncAt=DateTime.MinValue;
        /// <summary>
        /// Recoveries closer together than this are treated as one failing sequence. Further apart,
        /// each is an isolated incident and the count starts again. The guard exists to stop a
        /// reload loop, and a loop is defined by how quickly recoveries repeat, not by how many
        /// have happened since the session began.
        /// </summary>
        internal static readonly TimeSpan RapidResyncWindow=TimeSpan.FromMinutes(3);
        bool pendingDigestMismatch;
        bool pendingVehicleMismatch;
        string pendingVehicleReason="";
        long pendingVehicleSinceFrame;
        int softDivergencesHealed,softDivergencesConfirmed;
        int pathFinderIdCorrections;
        /// <summary>
        /// How long a vehicle-only difference is given to resolve itself before the host replaces
        /// the client's state. Structural checks — entity count, command results, the full state
        /// check — are unaffected and still recover on the frame they fire, so this window only
        /// covers differences with no visible consequence yet.
        /// </summary>
        /// Measured over a seventy-minute session: every difference that resolved itself did so
        /// within fifteen frames, so a longer window only delayed the recoveries that were going to
        /// happen anyway.
        internal const int VehicleGraceFrames=40;
        int autosavesRequested;
        bool autosaveOnNextFrame;
        /// <summary>
        /// Players waiting for a copy of the world, and why. They are served together: one save
        /// serves them all, and taking it is the one save this host performs on that frame.
        /// </summary>
        readonly List<PeerState> pendingWorldPeers=new List<PeerState>();
        string pendingWorldWhy="";
        bool snapshotOnNextFrame;
        /// <summary>
        /// How many actions the host will hold before deciding something is wrong. Reaching it is
        /// not fatal for the other player's queue: it is dropped and their state is taken from the
        /// host, which is what a recovery does anyway. Defined in <see cref="Wire"/> so that a test
        /// can check it against what one frame carries.
        /// </summary>
        internal const int MaxPendingCommands=Wire.MaxPendingCommands;
        /// <summary>
        /// Largest positional gap, in raw fixed-point units, that is treated as two peers being
        /// momentarily out of phase rather than two simulations having parted company. A tile is
        /// 4096 units, so this is a sixteenth of a tile — far less than a vehicle moves in one step.
        /// Measurements showed the residual divergences to be exactly this: identical destination,
        /// identical load, identical heading, one peer having begun its next path search a frame
        /// before the other and so having set off a frame earlier. Reloading an island for that is
        /// the wrong answer; watching it is the right one.
        /// </summary>
        internal const int PhaseGapTolerance=256;
        /// <summary>
        /// How long a tolerated gap may persist before it is treated as real. A gap that is genuinely
        /// a phase offset closes when the vehicle reaches the destination both peers agree on. One
        /// that is still there after this many frames is not a phase offset, whatever its size.
        /// </summary>
        internal const int PhaseGapPatience=1200;
        int vehicleTablesRequested,phasesTolerated,phasesEscalated;
        /// <summary>
        /// How long the host waits for the detail it asked for. A request that goes unanswered must
        /// not leave a difference unjudged forever, so the wait ends in the recovery the request was
        /// trying to avoid.
        /// </summary>
        internal const int VehicleTableTimeoutFrames=200;
        long vehicleTableRequestedAtFrame=-1;
        long phaseToleratedSinceFrame=-1;
        int phaseWorstGap;
        bool awaitingVehicleTable;
        string pendingDigestReason="";
        DateTime lastFrame=DateTime.MinValue, phaseSince=DateTime.UtcNow;
        readonly List<Command> pending=new List<Command>();
        struct IncomingFrame
        {
            public long Frame;public int Step;public int Steps;public int PathFinderId;
            public bool SaveNow;public List<Command> Commands;
        }

        /// <summary>
        /// Frames waiting to be played, in the order the host sent them.
        ///
        /// There used to be room for exactly one, and a second arriving before the first was played
        /// was treated as a protocol error — which was true while the host sent one frame and waited
        /// for the answer before sending the next. Someone who has just joined, or who has just been
        /// put right, is deliberately sent everything they missed at once, and plays it back faster
        /// than real time until they have caught up with everyone else. That is the queue.
        /// </summary>
        readonly Queue<IncomingFrame> incomingFrames=new Queue<IncomingFrame>();

        /// <summary>
        /// How long one update may spend replaying a backlog. Long enough to catch up quickly,
        /// short enough that the game keeps drawing and answering while it does.
        /// </summary>
        internal const int CatchUpBudgetMs=25;

        /// <summary>How far behind the host this player is, in frames.</summary>
        public int Backlog=>incomingFrames.Count;

        /// <summary>
        /// How many frames this catching-up episode started with, so the screen can say how far
        /// through it is. Ten seconds of replay looks exactly like a crash without it.
        /// </summary>
        public int CatchUpTotal { get; private set; }

        /// <summary>Whether this machine is replaying frames to reach everyone else's present.</summary>
        public bool CatchingUp=>incomingFrames.Count>1;

        /// <summary>
        /// What to put on screen for this player right now, or null when nothing needs saying.
        /// Drawn whether or not the mod's menu is open, because somebody who thinks their game has
        /// crashed does not go looking through menus.
        /// </summary>
        public string Notice
        {
            get
            {
                if(!Active)return null;
                if(Loading)
                    return UsesSteam
                        ?Text.T("CoopFoundry — réception de la partie par Steam. C'est normalement plus lent "
                            +"qu'une connexion IP directe : comptez plusieurs minutes sur une grande île. "
                            +"Le jeu chargera ensuite, puis rattrapera le retard. Rien n'est planté.",
                            "CoopFoundry — receiving the game through Steam. This is normally slower than a "
                            +"direct IP connection: allow several minutes on a large island. The game will "
                            +"then load and catch up. Nothing has crashed.")
                        :Text.T("CoopFoundry — réception de la partie. Le jeu va charger, puis rattraper "
                            +"le retard. Comptez une minute ; rien n'est planté.",
                            "CoopFoundry — receiving the game. It will load, then catch up. Give it about a "
                            +"minute; nothing has crashed.");
                if(CatchingUp)
                {
                    var done=CatchUpTotal-incomingFrames.Count;
                    var percent=CatchUpTotal>0?Math.Max(0,Math.Min(100,done*100/CatchUpTotal)):0;
                    return Text.T($"CoopFoundry — rattrapage {percent} % ({incomingFrames.Count} trame(s) "
                        +"restante(s)). Le jeu avance vite et répond mal pendant quelques secondes : "
                        +"c'est normal, ne quittez pas.",
                        $"CoopFoundry — catching up {percent}% ({incomingFrames.Count} frame(s) left). "
                        +"The game runs fast and answers poorly for a few seconds: this is normal, "
                        +"do not quit.");
                }
                if(Host)
                {
                    var waiting=0;var behind=0;var worst=0;
                    foreach(var peer in ActivePeers)
                    {
                        if(!peer.Started||!peer.Ready){waiting++;continue;}
                        if(peer.InStep)continue;
                        behind++;
                        var late=(int)(Frame-peer.NextFrame+1);
                        if(late>worst)worst=late;
                    }
                    if(waiting>0)
                        return UsesSteam
                            ?Text.T($"CoopFoundry — {waiting} joueur(s) reçoi(ven)t la partie par Steam, "
                                +"ce qui prend plusieurs minutes. Vous pouvez continuer à jouer.",
                                $"CoopFoundry — {waiting} player(s) receiving the game through Steam, which "
                                +"takes several minutes. You can carry on playing.")
                            :Text.T($"CoopFoundry — {waiting} joueur(s) charge(nt) la partie. "
                                +"Vous pouvez continuer à jouer.",
                                $"CoopFoundry — {waiting} player(s) loading the game. You can carry on playing.");
                    if(behind>0)
                        return Text.T($"CoopFoundry — {behind} joueur(s) rattrape(nt) son retard "
                            +$"({worst} trame(s)). Vous pouvez continuer à jouer.",
                            $"CoopFoundry — {behind} player(s) catching up ({worst} frame(s) behind). "
                            +"You can carry on playing.");
                }
                return null;
            }
        }

        bool catchingUpAnnounced;
        long LastQueuedFrame;
        /// <summary>Whether this machine has asked the host for a fresh state and is waiting for it.</summary>
        bool resyncRequested;
        int framesDroppedAfterResync;
        /// <summary>
        /// How many replayed frames have been traced step by step in this catching-up episode.
        ///
        /// One simulation step per requested step is the invariant the whole thing rests on, and
        /// Run() reaches it through an accumulated delta rather than by counting. Replaying frames
        /// faster than real time is the one situation where that accumulator is not fed as usual, so
        /// the first frames of every catch-up say plainly what was asked of the simulation and what
        /// it did. If the two ever differ, the next session's log names the frame.
        /// </summary>
        int catchUpTraced;
        DateTime catchUpStartedAt;
        long pendingLoadFrame;

        /// <summary>
        /// The frames the host has produced, kept so that a player who is behind can be given what
        /// they missed instead of everyone waiting for them. A frame is packed once and handed to
        /// whoever still needs it; entries are dropped as soon as every player has had them.
        /// </summary>
        struct SentFrame
        {
            public long Frame;
            /// <summary>How many simulation steps this one frame covers.</summary>
            public int Steps;
            public byte[] Payload;
        }

        readonly List<SentFrame> frameHistory=new List<SentFrame>();

        /// <summary>
        /// How many missed frames one player may be sent in a single update. Enough to catch up
        /// quickly, few enough that feeding them never starves the players who are up to date.
        /// </summary>
        internal const int CatchUpFramesPerUpdate=24;

        int framesResent;
        public Session(string cache,Action<string> log){this.cache=cache;this.log=log;Directory.CreateDirectory(cache);CleanupCache();}
        void CleanupCache()
        {
            // Only files created by CoopCaptain are eligible. Keep recent recovery points for diagnostics.
            foreach(var pattern in new[]{"received-*.save","host-*.save","received-*.part"})
            {
                var files=Directory.GetFiles(cache,pattern).Select(p=>new FileInfo(p)).OrderByDescending(f=>f.LastWriteTimeUtc).ToArray();
                for(int i=6;i<files.Length;i++)try{files[i].Delete();}catch(IOException){}
                for(int i=0;i<files.Length;i++)if(files[i].Extension==".part"&&DateTime.UtcNow-files[i].LastWriteTimeUtc>TimeSpan.FromHours(24))try{files[i].Delete();}catch(IOException){}
            }
        }

        public void Open(bool host,string ip,int port,string token,string save,byte[] fingerprint)
        {
            if(Active)throw new InvalidOperationException("Une session est déjà ouverte.");
            if(Main==null)throw new InvalidOperationException("Le menu principal n'est pas encore disponible.");
            if(host&&(!File.Exists(save)||!save.EndsWith(".save",StringComparison.OrdinalIgnoreCase)))throw new IOException("Choisissez une sauvegarde .save existante.");
            UsesSteam=false;failed=false;Running=false;Loading=false;Frame=0;Resyncs=0;automaticResyncs=0;matchingDigestStreak=0;pendingDigestMismatch=false;pendingDigestReason="";ClearPendingVehicleMismatch();LastDesyncReason="";Chat.Clear();epoch=1;hostPath=save;HoldingForLoad=false;
            transferStarted=ownReady=rawMismatchReported=false;game=null;pending.Clear();incomingFrames.Clear();playing=false;hostStepsLeft=0;
            peerStates.Clear();snapshotOnNextFrame=false;pendingWorldPeers.Clear();
            resyncRequested=false;framesDroppedAfterResync=0;myOwner=(byte)(host?0:1);phaseSince=DateTime.UtcNow;
            resumeAfterLoad=true;
            ReleasePreviousConnection();
            receiver=new SaveReceiver(cache);Link=new Link(host){Trace=log,MaxPeers=Math.Max(1,MaxPlayers-1)};
            try {Link.Open(ip,port,token,fingerprint);Status=host?Text.T("Ouverture du salon…","Opening the lobby…"):Text.T("Connexion…","Connecting…");}
            catch {Dispose();throw;}
        }
        public void OpenSteam(bool host,SteamId remoteHost,string token,string save,byte[] fingerprint)
        {
            if(Active)throw new InvalidOperationException("Une session est déjà ouverte.");
            if(Main==null)throw new InvalidOperationException("Le menu principal n'est pas encore disponible.");
            if(host&&(!File.Exists(save)||!save.EndsWith(".save",StringComparison.OrdinalIgnoreCase)))throw new IOException("Choisissez une sauvegarde .save existante.");
            UsesSteam=true;failed=false;Running=false;Loading=false;Frame=0;Resyncs=0;automaticResyncs=0;matchingDigestStreak=0;pendingDigestMismatch=false;pendingDigestReason="";ClearPendingVehicleMismatch();LastDesyncReason="";Chat.Clear();epoch=1;hostPath=save;HoldingForLoad=false;
            transferStarted=ownReady=rawMismatchReported=false;game=null;pending.Clear();incomingFrames.Clear();playing=false;hostStepsLeft=0;
            peerStates.Clear();snapshotOnNextFrame=false;pendingWorldPeers.Clear();
            resyncRequested=false;framesDroppedAfterResync=0;myOwner=(byte)(host?0:1);phaseSince=DateTime.UtcNow;resumeAfterLoad=true;
            ReleasePreviousConnection();
            receiver=new SaveReceiver(cache);Link=new Link(host){Trace=log,MaxPeers=Math.Max(1,MaxPlayers-1)};
            try{Link.OpenSteam(remoteHost,token,fingerprint);Status=host?Text.T("Ouverture du salon Steam…","Opening the Steam lobby…"):Text.T("Connexion Steam…","Connecting through Steam…");}
            catch{Dispose();throw;}
        }
        /// <summary>
        /// Reopens a Steam lobby from the host's current state. The client rejoins by accepting a
        /// new invitation, which is the only route Steam offers once a connection has been torn
        /// down — a client cannot reopen a session on its own, which is why CanReconnect refuses it.
        /// </summary>
        public void ReconnectSteam(string token,byte[] fingerprint)
        {
            if(!CanReconnect||!Host)throw new InvalidOperationException("Seul l'hôte peut rouvrir un salon Steam depuis son état local.");
            PrepareReconnect();
            try{Link.OpenSteam(default(SteamId),token,fingerprint);Status=Text.T("Salon Steam rouvert ; invitez de nouveau votre ami.","Steam lobby reopened; invite your friend again.");}
            catch(Exception e){FailFrom(e);throw;}
        }

        public void Reconnect(string ip,int port,string token,byte[] fingerprint)
        {
            if(!CanReconnect)throw new InvalidOperationException("Cette session ne possède pas d'état local utilisable pour une reconnexion.");
            bool asHost=Host;
            PrepareReconnect();
            try{Link.Open(ip,port,token,fingerprint);Status=asHost?Text.T("Salon rouvert ; attente du client…","Lobby reopened; waiting for the other player…"):Text.T("Nouvelle tentative de connexion…","Trying to connect again…");}
            catch(Exception e){FailFrom(e);throw;}
        }
        /// <summary>Captures the host's current state and resets the session for a new connection.</summary>
        void PrepareReconnect()
        {
            bool asHost=Host;
            Link.Dispose();receiver?.Dispose();
            if(asHost)
            {
                // Only a game actually in progress says anything about pause. An island that was
                // loaded and never started is always held still, and reading that as "the host had
                // paused" made a reopened dedicated server start every game paused, for good.
                if(Running)resumeAfterLoad=HoldingForLoad?resumeAfterHold:!game.Sim.IsSimPaused;
                HoldingForLoad=false;
                var checkpoint=Path.Combine(cache,"host-"+Guid.NewGuid().ToString("N")+".save");
                game.Save(checkpoint);hostPath=checkpoint;
            }
            ReleasePreviousConnection();
            Link=new Link(asHost){Trace=log,MaxPeers=Math.Max(1,MaxPlayers-1)};receiver=new SaveReceiver(cache);
            failed=false;Running=false;Loading=false;Frame=0;Resyncs=0;automaticResyncs=0;matchingDigestStreak=0;
            pendingDigestMismatch=false;pendingDigestReason="";ClearPendingVehicleMismatch();LastDesyncReason="";epoch=1;
            transferStarted=ownReady=rawMismatchReported=false;pending.Clear();incomingFrames.Clear();playing=false;hostStepsLeft=0;
            peerStates.Clear();snapshotOnNextFrame=false;pendingWorldPeers.Clear();
            resyncRequested=false;framesDroppedAfterResync=0;myOwner=(byte)(asHost?0:1);frameHash=null;lastResyncAt=DateTime.MinValue;phaseSince=DateTime.UtcNow;
        }

        public void Pump()
        {
            if(!Active)return;
            try
            {
                Link.PumpTransport();
                while(Link.Notices.TryDequeue(out var notice)){Status=notice;log(notice);}
                if(Link.Closed)
                {
                    if(!failed)
                    {
                        if(Link.FailureDetail!=null)log("Détail technique : "+Link.FailureDetail);
                        Fail(Link.Failure??"Le deuxième joueur s'est déconnecté.");
                    }
                    return;
                }
                if(Host&&!transferStarted)
                {
                    var joined=Link.PeerCount;
                    if(joined!=lastAnnouncedPlayers)
                    {
                        lastAnnouncedPlayers=joined;
                        Status=joined==0
                            ?Text.T("En attente de joueurs…","Waiting for players…")
                            :Text.T($"{joined+1} joueur(s) sur {MaxPlayers} — en attente ou prêt à lancer.",
                                    $"{joined+1} of {MaxPlayers} players — waiting, or ready to start.");
                        if(joined>0)log($"Salon : {joined+1} joueur(s) sur {MaxPlayers} ; "
                            +string.Join(", ",Names(Link.Peers)));
                    }
                    // The game starts when the host says so, or by itself once nobody else can join.
                    if(joined>0&&(startRequested||joined>=MaxPlayers-1))
                    {
                        transferStarted=true;startRequested=false;
                        if(!AllowJoinInProgress||Link.PeerCount>=Link.MaxPeers)Link.StopAccepting();
                        else log("La partie reste ouverte : un joueur peut encore rejoindre en cours.");
                        phaseSince=DateTime.UtcNow;
                        Status=Text.T("Envoi de la sauvegarde de l'hôte…","Sending the host's save…");
                        log($"Lancement demandé avec {joined+1} joueur(s) ; envoi de la sauvegarde.");
                        SendSave(hostPath);Load(hostPath);
                    }
                }
                if(Host&&!transferReported&&Link.LastSaveMs>0)
                {
                    transferReported=true;
                    var seconds=Link.LastSaveMs/1000.0;
                    log($"Transfert terminé : {Link.LastSaveBytes/1048576.0:F1} Mio en {seconds:F1} s"
                        +(seconds>0.05?$" ({Link.LastSaveBytes/1048576.0/seconds:F1} Mio/s)":"")+".");
                }
                int count=0;
                while(count++<128&&Link.Inbox.TryTake(out var message))Handle(message.peer,message.kind,message.data);
                DropLostPeers();
                AdmitNewPeers();
                // Everyone has to be standing on the same island before anyone takes a step on it.
                if(Host&&ownReady&&peerStates.Count>0&&!Running&&!Loading&&!failed
                    &&AllOf(ActivePeers,x=>x.Ready))
                {
                    var wrong=FirstOrNull(ActivePeers,x=>x.Step!=game.Step||!Wire.Equal(ownHash,x.Hash));
                    if(wrong!=null)
                    {
                        var reason=$"États initiaux différents après chargement : hôte {ShortHash(ownHash)}, "
                            +$"joueur {wrong.Id} {ShortHash(wrong.Hash)} (pas {wrong.Step} contre {game.Step}).";
                        if(!rawMismatchReported)
                        {
                            rawMismatchReported=true;
                            var localPath=game.SaveLastDigest(cache,"host",epoch,Frame);log("Diagnostic initial hôte écrit : "+localPath);
                            Link.Send(Kind.DiagnosticRequest,Wire.Pack(w=>{w.Write(epoch);w.Write(Frame);}));
                        }
                        Resynchronize(reason,true);return;
                    }
                    // Each player is told which owner they are as the game begins, because only the
                    // host knows how many there are and in what order they arrived.
                    frameHistory.Clear();
                    if(!AllowJoinInProgress||Link.PeerCount>=Link.MaxPeers)
                    {
                        Link.StopAccepting();
                        log("Partie fermée au lancement : "
                            +(AllowJoinInProgress
                                ?$"la salle est pleine ({Link.PeerCount} sur {Link.MaxPeers}). "
                                 +"La porte se rouvrira dès qu'une place se libérera."
                                :"« rejoindre en cours » est désactivé. Personne ne pourra rejoindre, "
                                 +"ni revenir après une déconnexion."));
                    }
                    else log($"Partie laissée ouverte : {Link.MaxPeers-Link.PeerCount} place(s) libre(s).");
                    foreach(var peer in ActivePeers)
                    {
                        Link.SendTo(peer.Id,Kind.Start,Wire.Pack(w=>{w.Write(epoch);w.Write(peer.Owner);w.Write((byte)Math.Max(0,Math.Min(255,PlayerSpeedLimit)));}));
                        peer.Started=true;peer.NextFrame=Frame+1;peer.InStep=true;
                    }
                    Running=true;Status=Text.T("Partie coopérative — hôte de référence","Co-op game — host is the reference");
                    log($"Partie lancée avec {peerStates.Count} joueur(s) : "
                        +string.Join(", ",Map(ActivePeers,x=>$"joueur {x.Id} (propriétaire {x.Owner})")));
                    game.QueuePause(!resumeAfterLoad);
                    phaseSince=DateTime.UtcNow;
                }
                if(Host&&Running&&HoldingForLoad&&pendingWorldPeers.Count==0
                    &&AllOf(ActivePeers,x=>x.Ready&&x.Started&&x.InStep))
                {
                    HoldingForLoad=false;
                    if(peerStates.Count>0&&resumeAfterHold)
                    {
                        game.QueuePause(false);
                        log("Tous les joueurs sont prêts : la partie reprend.");
                        AddChat(Text.T("Tout le monde est prêt, la partie reprend.","Everyone is ready; the game resumes."));
                    }
                    else log("Tous les joueurs sont prêts ; la partie reste en pause.");
                }
                // A host nobody has joined yet is waiting, not stalled: a dedicated server used to
                // give up after five empty minutes and reopen, again and again.
                if(Host&&peerStates.Count==0&&!Running)phaseSince=DateTime.UtcNow;
                if(!failed&&DateTime.UtcNow-phaseSince>TimeSpan.FromMinutes(5)&&!Running)
                    throw new TimeoutException("Chargement ou synchronisation sans réponse depuis cinq minutes.");
                var silent=FirstOrNull(ActivePeers,x=>x.AwaitingAck&&DateTime.UtcNow-x.FrameSentAt>TimeSpan.FromSeconds(30));
                if(silent!=null)
                    throw new TimeoutException($"Le joueur {silent.Id} ne confirme plus la simulation.");
            }
            catch(Exception e){FailFrom(e);}
        }
        /// <summary>
        /// Tidies up after anyone the transport lost. For the host with others still connected this
        /// is one player leaving a game that carries on; the transport has already decided whether
        /// losing them ends the session.
        /// </summary>
        /// <summary>
        /// Lets go of whatever the previous attempt was holding.
        ///
        /// Opening a session used to simply overwrite the old one, which left its listening socket
        /// bound and its threads running. Nothing complained at the time — the port only refused to
        /// be taken again later, when the host tried to reopen its door for somebody rejoining, and
        /// the error arrived so far from its cause that it looked like a different bug entirely.
        /// </summary>
        void ReleasePreviousConnection()
        {
            if(Link!=null)
            {
                log("Fermeture de la connexion précédente avant d'en ouvrir une nouvelle.");
                try{Link.Dispose();}catch{}
                Link=null;
            }
            try{receiver?.Dispose();}catch{}
            receiver=null;
        }

        void DropLostPeers()
        {
            int lost;
            while(Link.LostPeers.TryDequeue(out lost))
            {
                if(!peerStates.Remove(lost))continue;
                log($"Joueur {lost} retiré de la simulation ; {peerStates.Count} encore suivi(s).");
                AddChat(Text.T($"Un joueur a quitté la partie ({peerStates.Count} restant(s)).",
                    $"A player left the game ({peerStates.Count} remaining)."));
                // Their place is free again, and a free place is worth nothing if the door stays
                // shut. Before the game starts anyone may take it; once it is running that is what
                // joining in progress means, so it follows the same setting — except when nobody is
                // left at all, in which case the game has stopped anyway and shutting the door would
                // serve nothing but to strand the host.
                if(Host&&(!Running||AllowJoinInProgress||peerStates.Count==0))
                {
                    if(Link.ResumeAccepting())
                        log($"Place libérée : les joueurs peuvent de nouveau rejoindre "
                            +$"({peerStates.Count+1} sur {MaxPlayers}).");
                    else if(Link.AlreadyAccepting)
                        log($"Place libérée ; la porte était déjà ouverte "
                            +$"({peerStates.Count+1} joueur(s) sur {MaxPlayers}).");
                    else log($"Place libérée mais la porte n'a pas pu être rouverte ; "
                        +$"{peerStates.Count+1} joueur(s) sur {MaxPlayers}.");
                }
                else if(Host)
                    log($"Place libérée mais la porte reste fermée : « rejoindre en cours » est "
                        +$"désactivé. Ce joueur ne pourra pas revenir tant que la partie dure.");
                if(Host&&Running&&peerStates.Count==0)
                {
                    Status=Text.T("Plus aucun joueur — la simulation attend.",
                        "No players left — the simulation is waiting.");
                    log("Plus aucun joueur connecté ; la simulation est en attente et le salon rouvert.");
                }
            }
        }

        /// <summary>
        /// Lets in anyone who has just arrived. Before the game starts they simply join the room.
        /// Once it is running they are handed a copy of the world as it is at this moment, and then
        /// everything that happens from here on, which they play back until they are in the present
        /// — exactly what a player being put back in step goes through.
        /// </summary>
        void AdmitNewPeers()
        {
            int joined;
            while(Link.JoinedPeers.TryDequeue(out joined))
            {
                if(!Host)continue;
                var peer=StateOf(joined);
                if(!Running){log($"Joueur {joined} entré dans le salon.");continue;}
                if(game==null||Loading)
                {
                    log($"Joueur {joined} arrivé pendant un chargement ; il attendra la partie suivante.");
                    continue;
                }
                log($"Joueur {joined} rejoint la partie en cours à la trame {Frame} (pas {game.Step}).");
                AddChat(Text.T("Un joueur rejoint la partie en cours.","A player is joining the game in progress."));
                SendWorldTo(peer,"arrivée en cours de partie");
                if(Link.PeerCount>=Link.MaxPeers)Link.StopAccepting();
            }
        }

        /// <summary>
        /// Asks for one player to be handed the world and to receive everything that happens next.
        /// Used both for someone arriving late and for someone being put back in step: from here the
        /// two are the same thing.
        ///
        /// The copy is NOT taken here. Writing a save changes the simulation — the pathfinding
        /// manager restarts whatever search is in flight and forgets which vehicles had failed to
        /// navigate — which is the whole reason both machines are made to save on the same frame.
        /// Taking a copy the moment somebody asks would have the host alone make that change,
        /// mid-game, and desynchronise it from every player still in step: putting one player right
        /// would put all the others wrong. So the request waits for the next frame, where it is
        /// announced to everyone and the host's copy IS that frame's save.
        /// </summary>
        void SendWorldTo(PeerState peer,string why)
        {
            peer.Ready=false;peer.Started=false;peer.AwaitingAck=false;peer.InStep=false;
            peer.CommandId=0;peer.WaitReported=false;peer.CatchUpAcks=0;
            if(!pendingWorldPeers.Contains(peer))pendingWorldPeers.Add(peer);
            pendingWorldWhy=why;
            if(snapshotOnNextFrame)
            {
                log($"État demandé pour le joueur {peer.Id} — {why} ; il recevra celui déjà prévu.");
                return;
            }
            snapshotOnNextFrame=true;
            log($"État demandé pour le joueur {peer.Id} à la trame {Frame} (pas {game.Step}) — {why}. "
                +"Il sera pris à la trame suivante, au même instant de simulation que la sauvegarde "
                +"des autres joueurs.");
        }

        /// <summary>
        /// Writes the world once, at the point in the frame where every other machine is writing its
        /// own save, and hands it to everyone who was waiting for it.
        /// </summary>
        void TakeWorldSnapshot(long atFrame)
        {
            var path=Path.Combine(cache,"world-"+atFrame+"-"+Guid.NewGuid().ToString("N")+".save");
            var started=DateTime.UtcNow;
            game.Save(path);
            var ms=(long)(DateTime.UtcNow-started).TotalMilliseconds;
            var sidecar=CollectSidecar();
            foreach(var peer in pendingWorldPeers)
            {
                if(!peerStates.ContainsKey(peer.Id))
                {
                    log($"Joueur {peer.Id} parti avant de recevoir l'état ; envoi abandonné.");
                    continue;
                }
                peer.RecoveredAtFrame=atFrame;
                peer.NextFrame=atFrame+1;
                Link.SendSave(path,epoch,peer.Id,atFrame,sidecar);
                log($"État complet envoyé au joueur {peer.Id} à la trame {atFrame} (pas {game.Step}) "
                    +$"— {pendingWorldWhy} ; écrit en {ms} ms.");
            }
            pendingWorldPeers.Clear();
            // Loading a save leaves the simulation held still, and the order to resume was given on
            // frame one, long gone. Somebody arriving now would sit paused for ever: their very first
            // frame cannot advance a single step, so they report being one step behind, are recovered,
            // load again, and sit paused again. That loop is exactly what the last three sessions
            // showed. Saying it again here puts the order in the next frame — the first frame they
            // must play — and it travels to everyone, so it stays one command on every machine at one
            // frame. For those already playing it changes nothing; it has to be the same nothing.
            if(!HoldingForLoad){HoldingForLoad=true;resumeAfterHold=!game.Paused;}
            game.QueuePause(true);
            log($"Partie mise en pause à la trame {atFrame+1} pendant le chargement du joueur ; "
                +(resumeAfterHold?"elle reprendra quand tout le monde sera prêt.":"elle était déjà en pause et le restera."));
        }

        void Handle(int peerId,Kind kind,byte[] data)
        {
            using(var r=Wire.Reader(data))
            {
                switch(kind)
                {
                    case Kind.Sidecar:
                        Require(!Host,Text.T("Réglages de mods inattendus.","Unexpected mod settings."));
                        incomingSidecar=data;return;
                    case Kind.SaveBegin:
                        Require(!Host&&!receiver.Active,Text.T("Offre de sauvegarde inattendue.","Unexpected save offer."));
                        if(Running)log("Reprise individuelle : l'hôte envoie un nouvel état pendant que la partie continue.");
                        // Anything from this epoch onwards is current; anything older is a save
                        // offer overtaken by events. It used to insist on this epoch or the next,
                        // which is right for a player who has been here all along and wrong for one
                        // arriving at a game that has already been put right a few times: their
                        // count starts at one and the host's does not, so they were turned away at
                        // the door for a mismatch that was only ever their own newness.
                        long incoming=r.ReadInt64();
                        Require(incoming>=epoch,Text.T("Époque de sauvegarde dépassée.","Stale save epoch."));
                        if(incoming>epoch+1)log($"Arrivée dans une partie déjà à l'époque {incoming} "
                            +$"(la nôtre était {epoch}) ; l'état de l'hôte fait référence.");
                        epoch=incoming;
                        Resyncs=checked((int)(epoch-1));
                        // Everything about the old world goes, including where its frames had got
                        // to: the save that is arriving decides what frame comes next.
                        Running=false;Loading=true;ownReady=false;incomingFrames.Clear();playing=false;hostStepsLeft=0;pending.Clear();
                        LastQueuedFrame=0;catchingUpAnnounced=false;resyncRequested=false;
                        pendingLoadFrame=r.ReadInt64();
                        receiver.Begin(r.ReadInt64(),Wire.Exact(r.BaseStream,32));phaseSince=DateTime.UtcNow;
                        receiveStartedAt=DateTime.UtcNow;
                        Status=Text.T("Réception de la sauvegarde de l'hôte…","Receiving the host's save…");break;
                    case Kind.SaveChunk:
                        Require(!Host&&receiver.Active,Text.T("Bloc de sauvegarde inattendu.","Unexpected save block."));receiver.Chunk(data);phaseSince=DateTime.UtcNow;
                        Status=Text.T($"Réception : {receiver.Received/1048576.0:F1} / {receiver.Expected/1048576.0:F1} Mio",$"Receiving: {receiver.Received/1048576.0:F1} / {receiver.Expected/1048576.0:F1} MiB");return;
                    case Kind.SaveEnd:
                        Require(!Host&&receiver.Active,Text.T("Fin de sauvegarde inattendue.","Unexpected end of save."));Wire.End(r);
                        var receivedMs=(long)(DateTime.UtcNow-receiveStartedAt).TotalMilliseconds;
                        var receivedMib=receiver.Received/1048576.0;
                        log($"Sauvegarde reçue : {receivedMib:F1} Mio en {receivedMs/1000.0:F1} s"
                            +(receivedMs>50?$" ({receivedMib/(receivedMs/1000.0):F1} Mio/s)":"")+".");
                        reloadStartedAt=DateTime.UtcNow;
                        ApplySidecar();
                        Load(receiver.Finish());return;
                    case Kind.Ready:
                        Require(Host,Text.T("Le client ne valide pas le chargement de l'hôte.","The joining player does not confirm the host's load."));
                        long readyEpoch=r.ReadInt64();
                        if(readyEpoch<epoch)return;
                        var readyPeer=StateOf(peerId);
                        Require(readyEpoch==epoch&&!readyPeer.Ready,Text.T("Confirmation de chargement inattendue.","Unexpected load confirmation."));
                        readyPeer.Step=r.ReadInt32();readyPeer.Hash=Wire.Exact(r.BaseStream,32);readyPeer.Ready=true;
                        if(Running)
                        {
                            // Someone who has just been put right on their own. Their island came
                            // from this very host, so there is nothing to compare it against except
                            // the moment it was taken; they are simply started again and handed
                            // everything that happened while they were away.
                            log($"Joueur {peerId} rechargé : pas {readyPeer.Step}, "
                                +$"empreinte {ShortHash(readyPeer.Hash)} ; reprise à la trame {readyPeer.RecoveredAtFrame+1}, "
                                +$"{Frame-readyPeer.RecoveredAtFrame} trame(s) à rattraper.");
                            Link.SendTo(peerId,Kind.Start,Wire.Pack(w=>{w.Write(epoch);w.Write(readyPeer.Owner);w.Write((byte)Math.Max(0,Math.Min(255,PlayerSpeedLimit)));}));
                            readyPeer.Started=true;readyPeer.WaitReported=false;
                            readyPeer.NextFrame=readyPeer.RecoveredAtFrame+1;readyPeer.InStep=false;
                            DeliverFrames();
                        }
                        else log($"État du joueur {peerId} prêt : époque {epoch}, pas {readyPeer.Step}, "
                            +$"empreinte {ShortHash(readyPeer.Hash)} ; "
                            +$"{Count(ActivePeers,x=>x.Ready)} prêt(s) sur {peerStates.Count}.");
                        break;
                    case Kind.Start:
                        Require(!Host&&ownReady&&!Running,Text.T("Démarrage inattendu.","Unexpected start message."));Require(r.ReadInt64()==epoch,Text.T("Ancien démarrage.","Stale start message."));
                        myOwner=r.ReadByte();
                        Require(myOwner>0,Text.T("Propriétaire de commande invalide.","Invalid command owner."));
                        HostSpeedLimit=r.ReadByte();
                        log($"Démarrage reçu ; ce joueur est le propriétaire de commande {myOwner}"
                            +(HostSpeedLimit>0?$" ; l'hôte accepte les changements de vitesse des joueurs jusqu'à ×{HostSpeedLimit}.":"."));
                        Running=true;Status=Text.T("Partie coopérative — synchronisée avec l'hôte","Co-op game — in step with the host");break;
                    case Kind.Commands:
                        Require(Host,Text.T("Le client ne peut pas imposer une simulation.","The joining player cannot dictate the simulation."));
                        long commandEpoch=r.ReadInt64();var cmds=Command.Read(r);Wire.End(r);
                        if(commandEpoch<epoch)return;
                        Require(commandEpoch==epoch&&Running,Text.T("Commandes hors partie.","Commands received outside a game."));
                        if(cmds.Count>0&&pendingDigestMismatch)
                        {
                            Resynchronize(pendingDigestReason+" Une commande du client est arrivée avant le contrôle de confirmation.",true);
                            return;
                        }
                        var sender=StateOf(peerId);
                        foreach(var cmd in cmds)
                        {
                            Require(cmd.Owner==sender.Owner&&cmd.Id>sender.CommandId,
                                Text.T("Commande répétée ou propriétaire incorrect.","Repeated command, or wrong owner."));
                            sender.CommandId=cmd.Id;pending.Add(cmd);
                        }
                        // Bounded so that a peer cannot make the host hold an unbounded queue, but
                        // generously: a recovery takes the better part of a minute and the other
                        // player keeps playing through it, so a hundred and twenty-eight actions is
                        // something an ordinary session reaches. It used to end the session.
                        if(pending.Count>MaxPendingCommands)
                        {
                            var dropped=pending.Count;pending.Clear();
                            Resynchronize($"Le client a accumulé {dropped} actions en attente, plus que la limite de "
                                +$"{MaxPendingCommands}. Ses actions en attente sont annulées et son état est repris "
                                +"de l'hôte, plutôt que d'arrêter la session.",true);
                        }
                        return;
                    case Kind.Frame:
                        Require(!Host,Text.T("L'hôte n'exécute pas les pas qu'il impose.","The host does not run the steps it dictates."));
                        long frameEpoch=r.ReadInt64();
                        // Mirror of the acknowledgement case: the host may have already sent this
                        // frame when it decided to recover, and the client learns of the recovery
                        // only when the new save arrives.
                        if(frameEpoch<epoch)return;
                        if(!Running&&!Loading&&resyncRequested)
                        {
                            // Sent before the host had heard that this machine asked to be put right.
                            // Nothing can be done with it and it is nobody's mistake.
                            framesDroppedAfterResync++;
                            if(framesDroppedAfterResync==1||framesDroppedAfterResync%100==0)
                                log($"Trame reçue après la demande de reprise, ignorée "
                                    +$"({framesDroppedAfterResync} au total).");
                            return;
                        }
                        Require(frameEpoch==epoch&&Running,Text.T("Pas de simulation inattendu.","Unexpected simulation step."));
                        Require(incomingFrames.Count<=Wire.MaxBufferedFrames,
                            Text.T("Trop de pas de simulation en attente.","Too many simulation steps waiting."));
                        long frame=r.ReadInt64();int step=r.ReadInt32();
                        int steps=r.ReadByte();Require(steps>=1&&steps<=MaxStepsPerFrame,Text.T("Taille de lot de simulation invalide.","Invalid simulation batch size."));
                        int hostPathFinderId=r.ReadInt32();
                        bool saveNow=r.ReadBoolean();
                        // Checked against the last frame taken in, not the last one played, so
                        // that a run of them can arrive together and still be known to be in order.
                        // A frame covers several steps and is numbered by its first one, so the next
                        // frame follows the LAST step of the previous one - of the newest frame taken
                        // in, whether it is still queued or being played. 0.7.8 counted one per frame
                        // here: harmless while frames arrived one at a time, but a player catching up
                        // receives several at once and was refused on the second one, every time.
                        var expected=(incomingFrames.Count>0||playing)?LastQueuedFrame+1:Frame+1;
                        Require(frame==expected,Text.T($"Pas de simulation perdu ou répété (trame {frame} reçue, {expected} attendue).",
                            $"A simulation step was lost or repeated (frame {frame} received, {expected} expected)."));
                        incomingFrames.Enqueue(new IncomingFrame{Frame=frame,Step=step,Steps=steps,
                            PathFinderId=hostPathFinderId,SaveNow=saveNow,Commands=Command.Read(r)});
                        LastQueuedFrame=frame+steps-1;
                        break;
                    case Kind.Ack:
                        Require(Host,Text.T("Le client ne peut pas arbitrer la simulation.","The joining player cannot arbitrate the simulation."));
                        long ackEpoch=r.ReadInt64();long ackFrame=r.ReadInt64();
                        // A recovery clears Running and awaitingAck, but the client has usually
                        // already sent its acknowledgement for the frame that was in flight. That
                        // message describes a world which no longer exists: it is dropped, not
                        // treated as a protocol violation, which used to kill the session outright
                        // every time a recovery happened to coincide with one.
                        if(ackEpoch<epoch)return;
                        FinishHostSteps();
                        var acking=StateOf(peerId);
                        Require(ackEpoch==epoch&&Running,Text.T("Accusé de réception inattendu.","Unexpected acknowledgement."));
                        Require(ackFrame<=Frame,Text.T("Accusé d'une trame à venir.","Acknowledgement for a frame yet to come."));
                        // Somebody catching up answers for the frames they are working through, one
                        // by one, not for the frame the host has just produced. Those answers cannot
                        // be weighed against anything: by the time the host is at frame 725 it no
                        // longer holds what frame 337 produced. They are counted and let go, and
                        // verification resumes of its own accord the moment they are in step. This
                        // used to end the session outright — a player being put right, or arriving
                        // late, killed the game for everyone as soon as they played their first
                        // recovered frame.
                        // Their own report that they have reached the present. Only after this does
                        // the host start waiting on them again.
                        if(!acking.InStep&&ackFrame>=Frame)
                        {
                            acking.InStep=true;
                            log($"Joueur {peerId} est revenu au présent (trame {ackFrame}) ; "
                                +"il participe de nouveau au contrôle.");
                        }
                        if(!acking.AwaitingAck||ackFrame!=Frame)
                        {
                            acking.CatchUpAcks++;
                            if(acking.CatchUpAcks==1||acking.CatchUpAcks%100==0)
                                log($"Joueur {peerId} : accusé de la trame {ackFrame} pendant son rattrapage "
                                    +$"(l'hôte est à la trame {Frame}) ; non vérifié. "
                                    +$"Total {acking.CatchUpAcks} pour ce joueur.");
                            return;
                        }
                        if(acking.CatchUpAcks>0)
                        {
                            log($"Joueur {peerId} : rattrapage terminé, vérification reprise à la trame "
                                +$"{Frame} après {acking.CatchUpAcks} accusé(s) non vérifié(s).");
                            acking.CatchUpAcks=0;
                        }
                        // The results are kept until everyone has been weighed against them; the
                        // last answer of the frame is the one that lets them go.
                        acking.AwaitingAck=false;
                        bool lastAnswer=!awaitingAck;
                        var commandMismatch=game.CompareLastResults(r,lastAnswer);
                        if(lastAnswer)game.ForgetComparedResults();
                        int ackStep=r.ReadInt32();int ackEntities=r.ReadInt32();long ackVehicles=r.ReadInt64();long ackPathFinding=r.ReadInt64();
                        long ackMotion=r.ReadInt64();long ackIntent=r.ReadInt64();
                        int ackQueue=r.ReadInt32();int ackBudget=r.ReadInt32();int ackChunks=r.ReadInt32();bool hashed=r.ReadBoolean();byte[] digest=hashed?Wire.Exact(r.BaseStream,32):null;
                        int peerEntityCount=hashed?r.ReadInt32():0;
                        long peerTerrain=hashed?r.ReadInt64():0;
                        Require(hashed==(frameHash!=null),Text.T("Contrôle d'intégrité manquant.","Missing integrity check."));
                        if(commandMismatch!=null)RecoverPeer(peerId,$"Joueur {peerId} : "+commandMismatch);
                        else if(ackStep!=game.Step)RecoverPeer(peerId,$"Pas différents : hôte {game.Step}, joueur {peerId} {ackStep}.");
                        // A command can report the same result on both peers and still create a
                        // different number of entities — a conveyor that joins an existing transport
                        // on one side and starts a new one on the other returns the same id either
                        // way. Counting entities every frame names the frame it happened on.
                        else if(ackEntities!=frameEntityCount)
                        {
                            var reason=$"Nombre d'entités différent à la trame {Frame} (pas {game.Step}) : hôte {frameEntityCount}, client {ackEntities}. "
                                +DescribeBudgets(ackQueue,ackBudget,ackChunks);
                            LastDesyncReason=reason;
                            CaptureDiagnostics();
                            RecoverPeer(peerId,reason);
                        }
                        else if(ackVehicles!=frameVehicleFingerprint)
                        {
                            var reason=$"Véhicules différents à la trame {Frame} (pas {game.Step}) : "
                                +$"hôte {unchecked((ulong)frameVehicleFingerprint):X16}, client {unchecked((ulong)ackVehicles):X16}. "
                                +DescribeBudgets(ackQueue,ackBudget,ackChunks);
                            LastDesyncReason=reason;
                            // Recorded on the first frame it appears, before anything is given a
                            // chance to settle, so the snapshots still describe the divergence
                            // itself rather than whatever it turned into a hundred frames later.
                            CaptureDiagnostics();
                            if(!pendingVehicleMismatch)
                            {
                                pendingVehicleMismatch=true;pendingVehicleReason=reason;pendingVehicleSinceFrame=Frame;
                                log("Écart de véhicule détecté ; "+VehicleGraceFrames+" trames accordées avant reprise : "+reason);
                            }
                            else if(Frame-pendingVehicleSinceFrame>=VehicleGraceFrames&&!awaitingVehicleTable)
                            {
                                // The hash says the two differ. Before replacing a player's world,
                                // ask by how much: that answer is what decides whether this is a
                                // simulation that has parted company or two peers a fraction of a
                                // step apart, and the hash cannot tell them apart.
                                awaitingVehicleTable=true;vehicleTablesRequested++;vehicleTableRequestedAtFrame=Frame;
                                pendingVehicleReason+=$" Toujours présent {Frame-pendingVehicleSinceFrame} trames plus tard : "+reason;
                                Link.Send(Kind.VehicleTableRequest,Wire.Pack(w=>{w.Write(epoch);w.Write(Frame);}));
                            }
                        }
                        else if(ackIntent!=frameVehicleIntentFingerprint&&!pendingVehicleMismatch)
                        {
                            // The one measurement that can still settle where this starts. Intent is
                            // unsmoothed, so a difference here is a real difference of decision and
                            // must precede any difference of motion. If these lines show up on their
                            // own, the two peers are picking different destinations and the steering
                            // difference is only its shadow; if they only ever appear alongside a
                            // motion report, the drivers are drifting while both peers still agree
                            // on where every vehicle is going, and the cause is inside the driver.
                            if(++intentReports<=10||intentReports%100==0)
                                log($"Intentions de conduite différentes à la trame {Frame} (pas {game.Step}) : "
                                    +$"hôte {unchecked((ulong)frameVehicleIntentFingerprint):X16}, client {unchecked((ulong)ackIntent):X16} ; "
                                    +$"mouvement {(ackMotion!=frameVehicleMotionFingerprint?"différent aussi":"identique")}, "
                                    +$"positions identiques. Aucune reprise. Occurrences {intentReports}. "
                                    +DescribeBudgets(ackQueue,ackBudget,ackChunks)
                                    +$" Hôte : {game.DescribePathFinding()}");
                            CaptureDiagnostics();
                        }
                        else if(ackMotion!=frameVehicleMotionFingerprint&&!pendingVehicleMismatch)
                        {
                            // Speed and steering only, with every position, heading and load in
                            // agreement. Both are ramped towards their requested value a step at a
                            // time, so one differing request leaves a difference that takes many
                            // steps to ramp out even once the peers agree again. Watched, not acted
                            // upon: a difference that matters moves a vehicle, and that is caught by
                            // the fingerprint above.
                            if(++motionPhaseReports<=10||motionPhaseReports%200==0)
                                log($"Conduite déphasée à la trame {Frame} (pas {game.Step}) : "
                                    +$"hôte {unchecked((ulong)frameVehicleMotionFingerprint):X16}, client {unchecked((ulong)ackMotion):X16} ; "
                                    +$"positions, caps et intentions identiques. Aucune reprise. Occurrences {motionPhaseReports}.");
                            if(motionPhaseReports==1)CaptureDiagnostics();
                        }
                        else if(ackPathFinding!=framePathFindingFingerprint&&!pendingVehicleMismatch)
                        {
                            // Reported, never acted upon: the pathfinder is simply one cycle behind
                            // on one side and catches up by itself. Logged sparsely so that a
                            // session that starts diverging for real can still be told apart.
                            if(++pathFindingPhaseReports<=5||pathFindingPhaseReports%200==0)
                                log($"Pathfinder déphasé à la trame {Frame} (pas {game.Step}), véhicules identiques ; "
                                    +$"aucune reprise. Occurrences {pathFindingPhaseReports}. "
                                    +DescribeBudgets(ackQueue,ackBudget,ackChunks)
                                    +$" Hôte : {game.DescribePathFinding()}");
                        }
                        else if(awaitingVehicleTable&&Frame-vehicleTableRequestedAtFrame>=VehicleTableTimeoutFrames)
                        {
                            softDivergencesConfirmed++;
                            var unanswered=pendingVehicleReason;
                            awaitingVehicleTable=false;vehicleTableRequestedAtFrame=-1;
                            ClearPendingVehicleMismatch();
                            Resynchronize(unanswered+$" Relevé de véhicules sans réponse après "
                                +$"{VehicleTableTimeoutFrames} trames ; rechargement.",true);
                        }
                        else if(pendingVehicleMismatch&&!awaitingVehicleTable)
                        {
                            softDivergencesHealed++;
                            log($"L'écart de véhicule s'est résorbé seul après {Frame-pendingVehicleSinceFrame} trame(s) ; "
                                +$"aucune reprise. Total résorbés {softDivergencesHealed}, confirmés {softDivergencesConfirmed}.");
                            ClearPendingVehicleMismatch();
                        }
                        else if(hashed&&!Wire.Equal(digest,frameHash))
                        {
                            var reason=DescribeDigestDifference(digest);
                            LastDesyncReason=reason;
                            CaptureDiagnostics();
                            bool structuralMismatch=peerEntityCount!=game.LastDigestEntityCount||peerTerrain!=unchecked((long)game.LastTerrainFingerprint.Combined);
                            if(structuralMismatch)
                            {
                                reason+=$" Client : {peerEntityCount} entités, terrain {unchecked((ulong)peerTerrain):X16}.";
                                pendingDigestMismatch=false;pendingDigestReason="";Resynchronize(reason,true);
                            }
                            else if(pendingDigestMismatch)
                            {
                                var confirmed=pendingDigestReason+" Confirmation au contrôle suivant : "+reason;
                                pendingDigestMismatch=false;pendingDigestReason="";Resynchronize(confirmed,true);
                            }
                            else
                            {
                                pendingDigestMismatch=true;pendingDigestReason=reason;
                                log("Écart d'état isolé détecté ; confirmation attendue au prochain contrôle avant reprise : "+reason);
                            }
                        }
                        else if(hashed)
                        {
                            if(pendingDigestMismatch)log("L'écart d'état précédent était transitoire ; reprise évitée après un contrôle concordant.");
                            pendingDigestMismatch=false;pendingDigestReason="";
                            if(++matchingDigestStreak>=5&&automaticResyncs>0)
                            {
                                automaticResyncs=0;matchingDigestStreak=0;
                                log("La fenêtre de stabilité est rétablie ; le compteur de reprises automatiques est remis à zéro.");
                            }
                            log($"Contrôle concordant : époque {epoch}, trame {Frame}, pas {game.Step}, empreinte {ShortHash(frameHash)}.");
                        }
                        break;
                    case Kind.Resync:
                        Require(Host,Text.T("Seul l'hôte arbitre une resynchronisation.","Only the host arbitrates a recovery."));
                        long resyncEpoch=r.ReadInt64();
                        if(resyncEpoch<epoch)return;
                        Require(resyncEpoch==epoch&&Running,Text.T("Demande de resynchronisation inattendue.","Unexpected recovery request."));
                        var reportedFrame=r.ReadInt64();var expectedStep=r.ReadInt32();var actualStep=r.ReadInt32();
                        RecoverPeer(peerId,$"Le joueur {peerId} signale un pas inattendu à la trame {reportedFrame} : "
                            +$"attendu {expectedStep}, obtenu {actualStep}.");break;
                    case Kind.VehicleTableRequest:
                        Require(!Host&&game!=null,Text.T("Relevé de véhicules demandé à l'hôte.","Vehicle report requested from the host."));
                        long tableEpoch=r.ReadInt64();long tableFrame=r.ReadInt64();
                        if(tableEpoch<epoch)return;
                        Require(tableEpoch==epoch,Text.T("Relevé de véhicules d'une époque inconnue.","Vehicle report from an unknown epoch."));
                        Link.Send(Kind.VehicleTable,Wire.Pack(w=>{w.Write(epoch);w.Write(tableFrame);game.WriteVehicleTable(w);}));
                        break;
                    case Kind.VehicleTable:
                        Require(Host&&game!=null,Text.T("Relevé de véhicules inattendu.","Unexpected vehicle report."));
                        long answerEpoch=r.ReadInt64();long answerFrame=r.ReadInt64();
                        if(answerEpoch<epoch)return;
                        Require(answerEpoch==epoch,Text.T("Relevé de véhicules d'une époque inconnue.","Vehicle report from an unknown epoch."));
                        HandleVehicleTable(peerId,answerFrame,GameBridge.ReadVehicleTable(r));
                        break;
                    case Kind.Marker:
                        // Never allowed to matter. A ping is a courtesy; losing one costs a glance,
                        // and it must never cost a session — so it is sent with TrySend, dropped
                        // without complaint when a queue is busy, and touches no simulation state.
                        {
                            byte from=r.ReadByte();int mx=r.ReadInt32();int my=r.ReadInt32();Wire.End(r);
                            if(Host)
                            {
                                // Passed on to everyone else, so that two players who cannot see
                                // each other still both hear it.
                                foreach(var other in ActivePeers)
                                    if(other.Id!=peerId)
                                        Link.TrySend(other.Id,Kind.Marker,
                                            Wire.Pack(w=>{w.Write(from);w.Write(mx);w.Write(my);}));
                            }
                            ShowMarker(from,mx,my);
                        }
                        break;
                    case Kind.Goodbye:Fail("Le joueur a quitté la session.");break;
                    case Kind.Chat:
                        Require(data.Length<=1024,Text.T("Message de discussion trop long.","Chat message too long."));
                        var chat=r.ReadString();Require(chat.Length>0&&chat.Length<=300,Text.T("Message de discussion invalide.","Invalid chat message."));
                        AddChat((Host?"Client : ":"Hôte : ")+chat);
#if !COOP_SERVER
                        AnswerPlayerRequest(chat);
#endif
                        break;
                    case Kind.DiagnosticRequest:
                        Require(!Host,Text.T("Demande de diagnostic inattendue.","Unexpected diagnostic request."));
                        if(game==null||Loading)
                        {
                            // Asked for while this machine was loading a fresh state. There is nothing
                            // to take a reading of, and the state it described has been replaced
                            // anyway. Killing the session over it lost a player who was otherwise fine.
                            log("Demande de diagnostic reçue pendant un chargement ; ignorée.");
                            return;
                        }
                        Require(r.ReadInt64()==epoch,Text.T("Ancienne demande de diagnostic.","Stale diagnostic request."));var diagnosticFrame=r.ReadInt64();
                        var diagnosticPath=game.SaveLastDigest(cache,"client",epoch,diagnosticFrame);log("Diagnostic client écrit : "+diagnosticPath);break;
                    default:throw new InvalidDataException("Message interdit dans cet état.");
                }
                Wire.End(r);
            }
        }
        static void Require(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
        public void SendChat(string text)
        {
            if(!Active||Link.Closed||!Link.Connected)throw new InvalidOperationException("Aucun joueur connecté.");
            text=(text??"").Replace('\r',' ').Replace('\n',' ').Trim();
            if(text.Length==0||text.Length>300)throw new ArgumentException("Le message doit contenir entre 1 et 300 caractères.");
            Link.Send(Kind.Chat,Wire.Pack(w=>w.Write(text)));AddChat((Host?"Hôte : ":"Client : ")+text);
        }
        void AddChat(string line){Chat.Add(line);if(Chat.Count>20)Chat.RemoveAt(0);}

        /// <summary>
        /// A player pressed one of the game's speed buttons. GameBridge kept the command off the wire;
        /// if the host accepts such changes it is asked for one, in the chat, as "/speed n" - the form
        /// the dedicated server already understands and that a player-hosted game answers below.
        /// </summary>
        void ForwardSpeedRequest()
        {
            int wanted=game.TakeSpeedRequest();
            if(Host||wanted<=0)return;
            if(HostSpeedLimit<=0){log($"Vitesse ×{wanted} demandée ici : l'hôte ne laisse pas les joueurs la changer.");return;}
            if(DateTime.UtcNow-lastSpeedRequest<TimeSpan.FromMilliseconds(400))return;
            lastSpeedRequest=DateTime.UtcNow;
            try{SendChat("/speed "+Math.Min(wanted,HostSpeedLimit));}
            catch(Exception e){log("Demande de vitesse non envoyée : "+e.Message);}
        }

        /// <summary>
        /// A player pressed play while the shared game is paused. Like speed, pause belongs to the
        /// host; if it lets players change the speed it is asked to resume, as "/resume".
        /// </summary>
        void ForwardResumeRequest()
        {
            if(!game.TakeResumeRequest()||Host||!game.Paused)return;
            if(HostSpeedLimit<=0){log("Reprise demandée ici : l'hôte ne laisse pas les joueurs la décider.");return;}
            if(DateTime.UtcNow-lastSpeedRequest<TimeSpan.FromMilliseconds(400))return;
            lastSpeedRequest=DateTime.UtcNow;
            try{SendChat("/resume");log("Reprise de la partie demandée à l'hôte.");}
            catch(Exception e){log("Demande de reprise non envoyée : "+e.Message);}
        }

#if !COOP_SERVER
        /// <summary>
        /// Host side of a player's speed request, for a game hosted from the game itself. The
        /// dedicated server has its own chat commands (ServerMain) and does not come through here.
        /// </summary>
        void AnswerPlayerRequest(string chat)
        {
            if(!Host||game==null||!Running||PlayerSpeedLimit<=0||!chat.StartsWith("/",StringComparison.Ordinal))return;
            var parts=chat.Substring(1).Trim().Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==1&&(parts[0].Equals("resume",StringComparison.OrdinalIgnoreCase)||parts[0].Equals("play",StringComparison.OrdinalIgnoreCase)))
            {
                if(HoldingForLoad){resumeAfterHold=true;log("Reprise demandée pendant un chargement : elle aura lieu quand tout le monde sera prêt.");}
                else if(game.Paused){game.QueuePause(false);log("Reprise demandée par un joueur, appliquée pour tous.");}
                return;
            }
            if(parts.Length!=2||!parts[0].Equals("speed",StringComparison.OrdinalIgnoreCase))return;
            if(!int.TryParse(parts[1],out int speed)||speed<1)return;
            speed=Math.Min(speed,PlayerSpeedLimit);
            game.QueueSpeed(speed);
            log($"Vitesse ×{speed} demandée par un joueur, appliquée pour tous.");
        }
#endif


        // ---- State other mods keep outside the save (see ExternalState) ----
        byte[] incomingSidecar;
        string SidecarBackup=>Path.Combine(Path.GetDirectoryName(cache.TrimEnd(Path.DirectorySeparatorChar)),"sidecar-backup");

        /// <summary>The host's copy of that state, ready to travel with a save. Null when there is nothing to send or it cannot be read.</summary>
        byte[] CollectSidecar()
        {
            try
            {
                var root=ExternalState.ProfileRoot();
                int skipped;var entries=ExternalState.Collect(root,out skipped);
                log("Réglages externes des mods (hôte) : "+ExternalState.Describe(entries)
                    +(skipped>0?$" ; {skipped} fichier(s) trop gros ou en trop, ignorés":"")+".");
                return ExternalState.Pack(entries);
            }
            catch(Exception e){log("Réglages externes des mods illisibles côté hôte : "+e.Message);return null;}
        }

        /// <summary>Puts the host's files in place on this machine, before the island that reads them is loaded.</summary>
        void ApplySidecar()
        {
            var pack=incomingSidecar;incomingSidecar=null;
            if(pack==null)return;
            if(Plugin.IsSecondaryInstance){log("Réglages externes des mods : instance secondaire sur la même machine, rien à copier.");return;}
            try
            {
                var entries=ExternalState.Unpack(pack);
                var result=ExternalState.Apply(ExternalState.ProfileRoot(),entries,SidecarBackup);
                log("Réglages externes des mods (reçus de l'hôte) : "+ExternalState.Describe(entries)+" ; "+result
                    +". Vos fichiers sont conservés et seront rétablis à la fin de la session.");
            }
            catch(Exception e){log("Réglages externes des mods non appliqués : "+e.Message);}
        }

        /// <summary>Gives the player's own files back. Called whenever a session ends, and at startup if one ended badly.</summary>
        public void RestoreSidecar()
        {
            try
            {
                var result=ExternalState.Restore(ExternalState.ProfileRoot(),SidecarBackup);
                if(result!=null)log("Réglages externes des mods : vos fichiers sont rétablis ("+result+").");
            }
            catch(Exception e){log("Réglages externes des mods non rétablis : "+e.Message);}
        }

        DateTime reloadStartedAt,receiveStartedAt;
        bool transferReported;

        void SendSave(string path)
        {
            // Link serializes all outgoing writes; epoch is part of the signed save offer.
            _=Link.SendSave(path,epoch,0,0,CollectSidecar());
        }
        void Load(string path)
        {
            // A save taken mid-game carries the frame it was taken at, so that whoever loads it
            // takes up the count where the host left it rather than starting again from one.
            Running=false;Loading=true;ownReady=false;game=null;Frame=pendingLoadFrame;rawMismatchReported=false;frameHash=null;
            foreach(var peer in ActivePeers){peer.Ready=false;peer.AwaitingAck=false;peer.CommandId=0;peer.Started=false;peer.InStep=false;peer.NextFrame=0;}
            frameHistory.Clear();LastQueuedFrame=0;catchingUpAnnounced=false;
            pending.Clear();incomingFrames.Clear();playing=false;hostStepsLeft=0;phaseSince=DateTime.UtcNow;
            resyncRequested=false;framesDroppedAfterResync=0;
            Status=Text.T("Chargement du même état sur les deux machines…","Loading the same state on both machines…");
            // Absolute local path is selected locally, never supplied by the remote peer.
            var absolute=Path.GetFullPath(path);
#if COOP_SERVER
            Main.LoadGame(absolute);
#else
            Main.LoadGame(new SaveFileInfo(Path.Combine(Path.GetDirectoryName(absolute),Path.GetFileNameWithoutExtension(absolute)),""),null);
#endif
        }
        public void SceneUpdate(object scene)
        {
            if(!Active)return;
            try
            {
                if(game==null)
                {
                    var resolver=(DependencyResolver)AccessTools.Field(scene.GetType(),"m_resolver").GetValue(scene);
                    var runner=AccessTools.Field(scene.GetType(),"m_gameRunner").GetValue(scene);
                    game=new GameBridge(resolver,runner,log);Loading=false;
                    ownHash=game.Digest();ownReady=true;
                    log($"État local prêt ({(Host?"hôte":"client")}) : époque {epoch}, pas {game.Step}, empreinte {ShortHash(ownHash)}."
                        +(reloadStartedAt==default(DateTime)?"":
                            // The dominant cost of a recovery, and not the network: deserializing the
                            // island. Measured here so that a session says where its time actually
                            // goes instead of it being guessed at.
                            $" Chargement et contrôle en {(DateTime.UtcNow-reloadStartedAt).TotalSeconds:F1} s."));
                    reloadStartedAt=default(DateTime);
                    if(!Host)Link.Send(Kind.Ready,Wire.Pack(w=>{w.Write(epoch);w.Write(game.Step);w.Write(ownHash);}));
                    Status=Text.T("Île chargée ; vérification de l'autre joueur…","Island loaded; checking the other player…");
                }
                if(failed||!Running){game.IdleUi();return;}
                // There is deliberately no gate here on a pending save, and there must not be one.
                // The game dispatches a requested save from its sync phase, and that phase only runs
                // as part of a simulation step: holding steps back until the save had been written
                // meant the save could never be written, and the game froze for good.
                // No gate is needed either. That same sync phase is part of the step machinery, so
                // once both machines request the save after the same batch of steps, both dispatch
                // it on the same following steps and the change it makes to the pathfinding state
                // lands in the same place on both.
                CollectLocal();
                if(!Running)return;
                if(Host)
                {
                    // Those who are behind are fed first and every time, not only when a new
                    // frame is born — otherwise a player catching up would advance one frame per
                    // frame of everyone else's and never actually close the gap.
                    DeliverFrames();
                    if(hostStepsLeft>0)
                    {
                        int ran=0;
                        while(hostStepsLeft>0&&DateTime.UtcNow>=hostNextStepAt&&ran<3)
                        {
                            RunHostStep();ran++;
                            hostNextStepAt=hostNextStepAt.AddMilliseconds(StepIntervalMs);
                        }
                        if(hostStepsLeft>0){if(ran==0)game.IdleUi();return;}
                        CompleteHostFrame();
                    }
                    // A shared simulation moves at the speed of whoever answers last.
                    if(peerStates.Count>0&&!awaitingAck&&readyAt==default(DateTime))readyAt=DateTime.UtcNow;
                    if(peerStates.Count==0||awaitingAck
                        ||DateTime.UtcNow-lastFrame<TimeSpan.FromMilliseconds(lastPacingMs)){game.IdleUi();return;}
                    // Taken from the front, up to what one frame can carry. The remainder stays
                    // for the next frame rather than being packed into a message too large to send.
                    MeasureFramePeriod();
                    var batch=TakeFrameBatch();Frame++;
                    long firstFrame=Frame;
                    // Each game.Run is exactly one simulation step, so the host's chosen speed is
                    // expressed as steps per frame rather than by letting the engine run faster.
                    // The count travels in the Frame packet, so the client obeys it whatever its
                    // own speed setting says and the two can never disagree on how far to advance.
                    // Speed shortens the interval between frames rather than piling more steps into
                    // one. GameRunner interpolates a single simulation update at a time, so steps
                    // taken back to back are drawn at once and only the last one is smoothed: that
                    // is why vehicles stuttered as soon as the game was accelerated. Steps per frame
                    // stay driven by latency alone, which keeps the picture as smooth at speed three
                    // as at speed one. A slow link now limits the speed actually reached instead of
                    // degrading the rendering.
                    // Saving changes the simulation — the pathfinding manager restarts whatever
                    // search is in flight and forgets which vehicles had failed to navigate — and the
                    // game decides when to save from the wall clock, so two machines used to do it at
                    // two different simulation steps and their vehicles diverged from there. The host
                    // decides instead, and both machines save between the same two steps.
                    // The game decides when, using whatever interval this player configured and
                    // honouring their having switched autosaving off entirely. The mod only decides
                    // that both machines do it on the same frame.
                    if(Plugin.Instance!=null&&Plugin.Instance.AutosaveRequested)
                    {
                        Plugin.Instance.AutosaveRequested=false;autosaveOnNextFrame=true;
                    }
                    bool saveNow=autosaveOnNextFrame||snapshotOnNextFrame;
                    int speed=Math.Max(1,game.Sim.SimSpeedMult);
                    // Smooth pace plays one step per round trip. At normal speed that is exactly
                    // 0.7.1, which players prefer. But a round trip over the internet (a Steam relay
                    // is around a hundred milliseconds) already takes as long as one step at speed
                    // one, so x2 and x3 changed nothing: the speed buttons looked broken. Once the
                    // host accelerates, a frame now carries enough steps to reach the speed asked
                    // for. They are still played one at a time, spaced out, on every machine.
                    int paceSteps=SmoothPace&&speed<=1?1:ThroughputBatchSize(speed);
                    lastBatchSteps=Math.Min(MaxStepsPerFrame,paceSteps);
                    lastPacingMs=Math.Max(1,lastBatchSteps*SimStepMs/speed);
                    game.Inject(batch,true,myOwner);
                    int pathFinderId=game.CurrentPathFinderId();
                    var payload=Wire.Pack(w=>{w.Write(epoch);w.Write(firstFrame);w.Write(game.Step);w.Write((byte)lastBatchSteps);w.Write(pathFinderId);w.Write(saveNow);Command.Write(w,batch);});
                    frameHistory.Add(new SentFrame{Frame=firstFrame,Steps=lastBatchSteps,Payload=payload});
                    DeliverFrames();
                    lastFrame=DateTime.UtcNow;
                    // Only those already playing this frame are waited for. Someone still working
                    // through a backlog answers for the frames they play as they reach them.
                    foreach(var peer in ActivePeers)
                        if(peer.InStep){peer.AwaitingAck=true;peer.FrameSentAt=lastFrame;}
                    hostFirstFrame=firstFrame;hostSaveNow=saveNow;hostFrameSteps=lastBatchSteps;hostStepsLeft=lastBatchSteps;
                    RunHostStep();
                    hostNextStepAt=DateTime.UtcNow.AddMilliseconds(StepIntervalMs);
#if COOP_SERVER
                    // Nobody watches the server: its steps are played at once.
                    while(hostStepsLeft>0)RunHostStep();
#endif
                    if(hostStepsLeft==0)CompleteHostFrame();
                }
                else if(playing&&incomingFrames.Count==0)
                {
                    // The rest of the frame, one step at a time; never more than a few in one
                    // update, so that a slow update does not turn back into a jump.
                    int ran=0;
                    while(playingStepsLeft>0&&DateTime.UtcNow>=playingNextStepAt&&ran<3)
                    {
                        RunPlayingStep();ran++;
                        playingNextStepAt=playingNextStepAt.AddMilliseconds(StepIntervalMs);
                    }
                    if(playingStepsLeft==0)FinishFrame();
                    else if(ran==0)game.IdleUi();
                }
                else if(incomingFrames.Count==1&&!playing&&!NoSpread)
                {
                    if(!BeginFrame())return;
                    RunPlayingStep();
                    playingNextStepAt=DateTime.UtcNow.AddMilliseconds(StepIntervalMs);
                    if(playingStepsLeft==0)FinishFrame();
                    Status=Text.T("Partie coopérative — synchronisée avec l'hôte","Co-op game — in step with the host");
                }
                else if(incomingFrames.Count>0)
                {
                    // Behind: whatever was being spread out is finished at once first.
                    if(playing){while(playingStepsLeft>0)RunPlayingStep();FinishFrame();}
                    // A backlog is played through as fast as this machine will allow, within a
                    // budget so the game keeps drawing and stays answerable. It is how someone who
                    // has just joined, or who has just been put right, returns to everyone else's
                    // present instead of the others waiting for them.
                    var started=DateTime.UtcNow;
                    bool behind=incomingFrames.Count>1;
                    if(behind&&!catchingUpAnnounced)
                    {
                        catchingUpAnnounced=true;catchUpTraced=0;
                        CatchUpTotal=incomingFrames.Count;catchUpStartedAt=DateTime.UtcNow;
                        log($"Rattrapage : {incomingFrames.Count} trame(s) de retard à la trame {Frame} "
                            +$"(pas {game.Step}).");
                    }
                    while(incomingFrames.Count>0)
                    {
                        if(!PlayOneFrame())return;
                        if((DateTime.UtcNow-started).TotalMilliseconds>=CatchUpBudgetMs)break;
                    }
                    if(catchingUpAnnounced&&incomingFrames.Count==0)
                    {
                        catchingUpAnnounced=false;
                        log($"Rattrapage terminé à la trame {Frame} (pas {game.Step}) en "
                            +$"{(DateTime.UtcNow-catchUpStartedAt).TotalSeconds:F1} s "
                            +$"pour {CatchUpTotal} trame(s) annoncée(s).");
                        CatchUpTotal=0;
                    }
                    Status=incomingFrames.Count>1
                        ?Text.T($"Rattrapage — {incomingFrames.Count} trame(s) de retard",
                                $"Catching up — {incomingFrames.Count} frame(s) behind")
                        :Text.T("Partie coopérative — synchronisée avec l'hôte","Co-op game — in step with the host");
                }
                else game.IdleUi();
            }
            catch(Exception e){FailFrom(e);}
        }

        /// <summary>
        /// Plays the next frame the host sent. Returns false when the session must stop, so that the
        /// caller abandons the rest of the backlog rather than playing on into a world that no
        /// longer agrees with the host's.
        /// </summary>
        // ---- The host's own steps, spread out like the players' (see "A frame being played") ----
        int hostStepsLeft,hostFrameSteps;
        long hostFirstFrame;
        bool hostSaveNow;
        DateTime hostNextStepAt;

        void RunHostStep()
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            game.Run();hostStepsLeft--;
            simMsPerStep=simMsPerStep*0.8+timer.Elapsed.TotalMilliseconds*0.2;
        }

        /// <summary>Plays at once whatever is left of the host's frame: an answer is about to be weighed against it.</summary>
        void FinishHostSteps()
        {
            if(hostStepsLeft<=0)return;
            while(hostStepsLeft>0)RunHostStep();
            CompleteHostFrame();
        }

        /// <summary>What the host records once the frame's last step has been played.</summary>
        void CompleteHostFrame()
        {
                    if(hostSaveNow)
                    {
                        if(snapshotOnNextFrame)
                        {
                            // This host's single save of this frame IS the copy the waiting players
                            // get. Every other machine writes exactly one save of its own here, so
                            // the change that saving makes happens identically on all of them.
                            snapshotOnNextFrame=false;
                            TakeWorldSnapshot(hostFirstFrame+hostFrameSteps-1);
                            if(autosaveOnNextFrame)
                                log("Sauvegarde automatique reportée d'une trame : l'état envoyé "
                                    +"compte pour la sauvegarde de celle-ci.");
                        }
                        else{autosaveOnNextFrame=false;StartSynchronisedSave();}
                    }
                    Frame=hostFirstFrame+hostFrameSteps-1;
                    frameEntityCount=game.EntityCount;frameVehicleFingerprint=game.VehicleFingerprint();
                    framePathFindingFingerprint=game.PathFindingFingerprint();
                    frameVehicleMotionFingerprint=game.VehicleMotionFingerprint();
                    frameVehicleIntentFingerprint=game.VehicleIntentFingerprint();
                    frameHash=CrossesDigestBoundary(hostFirstFrame,hostFrameSteps)?game.Digest():null;
                    // Nobody in step for this frame: nobody will answer for its commands.
                    if(!awaitingAck)game.ForgetUnverifiedResults();
        }

        bool PlayOneFrame()
        {
            if(!BeginFrame())return false;
            while(playingStepsLeft>0)RunPlayingStep();
            FinishFrame();
            return true;
        }

        // ---- A frame being played one step at a time ----
        //
        // A frame can carry several steps, and they used to be played back to back in one update of
        // the game: the picture jumped several steps at once and then stood still until the next
        // frame - smooth at speed one, choppy at speed three, worse the faster the game went. The
        // steps of a frame are now played one by one, a step every 100 ms divided by the speed,
        // exactly the rhythm of a single-player game. Only a player catching up plays them at once.
        bool playing;
        /// <summary>Diagnostics only (COOP_NO_SPREAD=1): play every frame at once, as before 0.7.8.</summary>
        static readonly bool NoSpread=Environment.GetEnvironmentVariable("COOP_NO_SPREAD")=="1";
        IncomingFrame playingFrame;
        int playingStepsLeft,playingStepBefore;
        DateTime playingNextStepAt;
        double StepIntervalMs=>(double)SimStepMs/Math.Max(1,game?.Sim.SimSpeedMult??1);

        bool BeginFrame()
        {
                    var batch=incomingFrames.Dequeue();
                    if(batch.Step!=game.Step)
                    {
                        int actual=game.Step;
                        // This used to happen in silence: the session stopped, and the reason given
                        // was whatever refused the NEXT frame to arrive. Say it here, where it is
                        // known, and throw away the frames still queued — they describe a world this
                        // machine has just admitted it no longer shares.
                        log($"Pas différent de celui de l'hôte à la trame {batch.Frame} : "
                            +$"l'hôte annonce {batch.Step}, cette machine est à {actual} "
                            +$"(écart {actual-batch.Step}). Reprise demandée ; "
                            +$"{incomingFrames.Count} trame(s) en attente abandonnée(s).");
                        incomingFrames.Clear();playing=false;hostStepsLeft=0;LastQueuedFrame=0;catchingUpAnnounced=false;
                        Link.Send(Kind.Resync,Wire.Pack(w=>{w.Write(epoch);w.Write(batch.Frame);w.Write(batch.Step);w.Write(actual);}));
                        Running=false;resyncRequested=true;framesDroppedAfterResync=0;
                        Status=Text.T("Désynchronisation détectée — l'hôte va renvoyer son état.",
                            "Out of step — the host will send its state again.");
                        return false;
                    }
                    // The counter seeds goal selection, and the generator it seeds is created by
                    // the game as Unrestricted — explicitly outside what the engine's own
                    // determinism validator checks. Nothing therefore keeps the two peers agreeing
                    // on it, and once they disagree each vehicle can be sent to a different one of
                    // several equally good destinations, which is how the same vehicle came to be
                    // steered by the same amount in opposite directions on the two machines.
                    if(batch.PathFinderId>=0&&game.TrySetPathFinderId(batch.PathFinderId))
                    {
                        pathFinderIdCorrections++;
                        if(pathFinderIdCorrections<=5||pathFinderIdCorrections%500==0)
                            log($"Compteur de recherche aligné sur l'hôte ({batch.PathFinderId}) à la trame {batch.Frame} ; "
                                +$"corrections {pathFinderIdCorrections}.");
                    }
                    playingStepBefore=game.Step;
                    game.Inject(batch.Commands,false,myOwner);
                    playingFrame=batch;playingStepsLeft=batch.Steps;playing=true;
                    return true;
        }

        void RunPlayingStep(){game.Run();playingStepsLeft--;}

        void FinishFrame()
        {
                    var batch=playingFrame;playing=false;
                    var stepBefore=playingStepBefore;
                    var stepAfter=game.Step;
                    if(stepAfter-stepBefore!=batch.Steps)
                        log($"ANOMALIE : {batch.Steps} pas demandé(s) à la trame {batch.Frame}, "
                            +$"{stepAfter-stepBefore} effectué(s) (de {stepBefore} à {stepAfter}). "
                            +(game.Paused?"La simulation est EN PAUSE : elle ne peut pas avancer."
                                         :"La simulation n'avance pas d'un pas par pas demandé."));
                    else if(incomingFrames.Count>0&&catchUpTraced<5)
                    {
                        catchUpTraced++;
                        log($"Rattrapage, trame {batch.Frame} : {batch.Steps} pas, "
                            +$"{stepBefore} -> {stepAfter} (hôte annonçait {batch.Step}) ; "
                            +$"{incomingFrames.Count} encore en attente.");
                    }
                    Frame=batch.Frame+batch.Steps-1;
                    if(batch.SaveNow)StartSynchronisedSave();
                    var hash=CrossesDigestBoundary(batch.Frame,batch.Steps)?game.Digest():null;
                    Link.Send(Kind.Ack,Wire.Pack(w=>
                    {
                        w.Write(epoch);w.Write(Frame);game.WriteLastResults(w);w.Write(game.Step);w.Write(game.EntityCount);w.Write(game.VehicleFingerprint());w.Write(game.PathFindingFingerprint());w.Write(game.VehicleMotionFingerprint());w.Write(game.VehicleIntentFingerprint());w.Write(game.PathFindingQueueLength());w.Write(game.PathFindingStepsRemaining());w.Write(game.RecomputedChunks());w.Write(hash!=null);
                        if(hash!=null)
                        {
                            w.Write(hash);w.Write(game.LastDigestEntityCount);
                            w.Write(unchecked((long)game.LastTerrainFingerprint.Combined));
                        }
                    }));
        }

        /// <summary>
        /// Gives every player the frames they have not had yet, oldest first, and drops from the
        /// history what everybody has already received.
        /// </summary>
        void DeliverFrames()
        {
            if(!Host||frameHistory.Count==0)return;
            var newest=frameHistory[frameHistory.Count-1].Frame;
            var oldest=frameHistory[0].Frame;
            foreach(var peer in ActivePeers)
            {
                // Nothing may be sent to somebody who is still loading the world. They were handed a
                // copy of it a moment ago and will say when they have it; until then a frame is a
                // statement about an island they do not yet possess, which they can only refuse.
                if(!peer.Started||!peer.Ready)
                {
                    if(!peer.WaitReported)
                    {
                        peer.WaitReported=true;
                        log($"Joueur {peer.Id} charge encore l'état reçu ; les trames à partir de "
                            +$"{peer.NextFrame} sont mises de côté pour lui.");
                    }
                    continue;
                }
                if(peer.NextFrame<=0)peer.NextFrame=newest;
                if(peer.NextFrame<oldest)
                {
                    // Their backlog fell off the end of what is kept. Only a fresh copy of the world
                    // can put them right, and that is what a recovery is for.
                    log($"Joueur {peer.Id} trop en retard (trame {peer.NextFrame}, la plus ancienne conservée "
                        +$"est {oldest}) ; reprise de son état.");
                    peer.NextFrame=newest;peer.InStep=false;
                    continue;
                }
                int sent=0;
                // Found by its number rather than by subtracting the oldest, because one frame can
                // cover several simulation steps: the numbers in this list are ascending but not
                // consecutive, and treating them as consecutive picked the wrong frame and eventually
                // read past the end of the list.
                while(peer.NextFrame<=newest&&sent<CatchUpFramesPerUpdate)
                {
                    var at=IndexOfFrame(peer.NextFrame);
                    if(at<0)
                    {
                        log($"Joueur {peer.Id} : trame {peer.NextFrame} absente de l'historique "
                            +$"({oldest} à {newest}, {frameHistory.Count} conservée(s)) ; reprise de son état.");
                        RecoverPeer(peer.Id,$"Trame {peer.NextFrame} introuvable pour le joueur {peer.Id}.");
                        break;
                    }
                    Link.SendTo(peer.Id,Kind.Frame,frameHistory[at].Payload);
                    peer.NextFrame=frameHistory[at].Frame+frameHistory[at].Steps;
                    sent++;framesResent++;
                }
                // Having SENT a player everything is not the same as their having PLAYED it, and
                // this used to conclude the one from the other. The host declared a player back in
                // step the moment the last frame left the wire, thirteen seconds before they had
                // actually replayed it, and then began waiting for their acknowledgements — which
                // were still answering old frames and so were being thrown away. Nothing confirmed
                // the frames the host was waiting on, and a long enough backlog would have reached
                // the thirty-second silence limit and stopped the session for everyone. Being back in
                // the present is something only the player can report, so it is decided on their
                // acknowledgements instead.
                if(peer.NextFrame<=newest&&peer.InStep)
                {
                    peer.InStep=false;
                    log($"Joueur {peer.Id} a pris du retard ({newest-peer.NextFrame+1} trame(s)).");
                }
                else if(peer.NextFrame>newest&&!peer.InStep&&sent>0)
                    log($"Joueur {peer.Id} : toutes les trames jusqu'à {newest} lui ont été envoyées ; "
                        +"il les rejoue encore.");
            }
            TrimFrameHistory();
        }

        /// <summary>Where the frame with this number sits, or -1.</summary>
        int IndexOfFrame(long frame)
        {
            int low=0,high=frameHistory.Count-1;
            while(low<=high)
            {
                int middle=low+(high-low)/2;
                var key=frameHistory[middle].Frame;
                if(key==frame)return middle;
                if(key<frame)low=middle+1;else high=middle-1;
            }
            return -1;
        }

        void TrimFrameHistory()
        {
            if(frameHistory.Count==0)return;
            long lowest=long.MaxValue;
            foreach(var peer in ActivePeers)if(peer.NextFrame<lowest)lowest=peer.NextFrame;
            if(lowest==long.MaxValue)lowest=frameHistory[frameHistory.Count-1].Frame+1;
            int drop=0;
            while(drop<frameHistory.Count&&frameHistory[drop].Frame<lowest)drop++;
            // Bounded even when somebody stops taking them, so a silent player cannot make the host
            // hold the whole session in memory.
            int excess=frameHistory.Count-drop-Wire.MaxBufferedFrames;
            if(excess>0)drop+=excess;
            if(drop>0)frameHistory.RemoveRange(0,drop);
        }

        /// <summary>The last place somebody pointed at, and who pointed.</summary>
        public bool HasMarker{get;private set;}
        public string MarkerText{get;private set;}="";
        int markerX,markerY;
        DateTime markerAt;

        /// <summary>A ping is worth looking at for a while, then it stops being news.</summary>
        internal static readonly TimeSpan MarkerLifetime=TimeSpan.FromMinutes(2);
        public bool MarkerIsFresh=>HasMarker&&DateTime.UtcNow-markerAt<MarkerLifetime;

        /// <summary>
        /// How long a ping stays on screen for someone who is not looking at the mod's menu.
        ///
        /// Shorter than the two minutes the menu keeps it for. "Over here" is worth interrupting
        /// somebody's view for a few seconds; a band sitting across their screen for two minutes is
        /// not a message, it is furniture.
        /// </summary>
        internal static readonly TimeSpan MarkerBannerLifetime=TimeSpan.FromSeconds(12);
        public bool MarkerIsNew=>HasMarker&&DateTime.UtcNow-markerAt<MarkerBannerLifetime;

        /// <summary>Seconds left before the ping leaves the screen, for a countdown.</summary>
        public int MarkerSecondsLeft
            =>Math.Max(0,(int)Math.Ceiling((MarkerBannerLifetime-(DateTime.UtcNow-markerAt)).TotalSeconds));

        void ShowMarker(byte from,int x,int y)
        {
            HasMarker=true;markerX=x;markerY=y;markerAt=DateTime.UtcNow;
            var tile=$"({Fix32.FromRaw(x):F0}, {Fix32.FromRaw(y):F0})";
            MarkerText=from==myOwner
                ?Text.T($"Vous signalez {tile}",$"You are pointing at {tile}")
                :from==0
                    ?Text.T($"L'hôte signale {tile}",$"The host is pointing at {tile}")
                    :Text.T($"Le joueur {from} signale {tile}",$"Player {from} is pointing at {tile}");
            AddChat(MarkerText);
            log($"[ping] {MarkerText}");
        }

        /// <summary>Points at whatever this player is looking at, for everyone else.</summary>
        public bool Ping()
        {
            int x,y;
            if(game==null||!Running)
            {
                log("Signalement demandé hors partie ; ignoré.");
                return false;
            }
            if(!game.TryGetLookedAtTile(out x,out y))
            {
                log("Signalement impossible : la position de la caméra n'a pas pu être lue. "
                    +"La ligne [ping] juste au-dessus dit pourquoi.");
                return false;
            }
            log($"Signalement envoyé : tuile ({x}, {y}) par le propriétaire {myOwner}.");
            var payload=Wire.Pack(w=>{w.Write(myOwner);w.Write(x);w.Write(y);});
            if(Host)
            {
                foreach(var peer in ActivePeers)Link.TrySend(peer.Id,Kind.Marker,payload);
            }
            else Link.TrySend(Kind.Marker,payload);
            ShowMarker(myOwner,x,y);
            return true;
        }

        /// <summary>Moves this player's view to the last thing someone pointed at.</summary>
        public bool GoToMarker()
        {
            if(!HasMarker||game==null)return false;
            return game.LookAtTile(markerX,markerY);
        }

        void CollectLocal()
        {
            var cmds=game.Capture(Host,myOwner);
            ForwardSpeedRequest();ForwardResumeRequest();
            if(cmds.Count==0)return;
            if(Host&&pendingDigestMismatch)
            {
                Resynchronize(pendingDigestReason+" Une commande de l'hôte a été demandée avant le contrôle de confirmation.",true);
                return;
            }
            // The host's own actions wait here for the next frame, which takes as many of them as
            // a frame can carry and leaves the rest. Nothing is refused for being numerous; the
            // bound is only there so that a queue that never drains cannot grow without end.
            if(Host){pending.AddRange(cmds);Require(pending.Count<=MaxPendingCommands,Text.T("Trop de commandes locales.","Too many local commands."));}
            else Link.Send(Kind.Commands,Wire.Pack(w=>{w.Write(epoch);Command.Write(w,cmds);}));
        }
        /// <summary>Wall-clock duration of one simulation step at speed 1, per GameRunner.</summary>
        internal const int SimStepMs=100;
        /// <summary>Upper bound on steps carried by one Frame packet. Part of the protocol.</summary>
        internal const int MaxStepsPerFrame=16;
        // ---- How fast the shared game can actually go ----
        DateTime previousFrameStart,readyAt;
        double framePeriodMs=SimStepMs,frameOverheadMs,simMsPerStep;
        int lastReportedBatch=1;
        DateTime nextPaceReport;

        /// <summary>
        /// Time between two frames, smoothed. One frame is a full round trip: this game's update,
        /// the network, the other player's update and simulation, and back. Measured rather than
        /// estimated, because it is mostly the two machines' frame rates, which nothing else knows.
        /// </summary>
        void MeasureFramePeriod()
        {
            var now=DateTime.UtcNow;
            // Up to the moment everyone had answered - not up to now. The wait after that is this
            // mod holding the chosen speed, and counting it would keep the batch from ever shrinking.
            var ready=readyAt==default(DateTime)?now:readyAt;readyAt=default(DateTime);
            if(previousFrameStart!=default(DateTime))
            {
                var sample=(ready-previousFrameStart).TotalMilliseconds;
                // A pause, a save or a load is not the pace of play.
                if(sample>0&&sample<4000)
                {
                    framePeriodMs=framePeriodMs*0.8+sample*0.2;
                    // The part of this frame that was not its own steps being played one by one:
                    // the network and the machines' updates. Smoothed on its own, because frames of
                    // different sizes in one average made the size swing between 1 and 16.
                    var interval=(double)SimStepMs/Math.Max(1,game?.Sim.SimSpeedMult??1);
                    var overheadSample=Math.Max(0,sample-(Math.Max(1,lastBatchSteps)-1)*interval);
                    frameOverheadMs=frameOverheadMs*0.8+overheadSample*0.2;
                }
            }
            previousFrameStart=now;
        }

        /// <summary>
        /// Steps one frame must carry for the game to run at the speed the host chose.
        ///
        /// A frame's steps are played one at a time at the game's own rhythm (see "A frame being
        /// played"), so a frame of N steps lasts (N-1) step intervals plus the fixed cost of a round
        /// trip - the network and the two machines' updates. One step per frame is the smoothest
        /// there is, and it is kept whenever the round trip lets the game reach nine tenths of the
        /// chosen speed. Only a slower link is given more steps per frame, as few as reach that.
        /// (0.7.2 to 0.7.7 sized frames to the whole round trip and played them back to back, which
        /// reached the speed but made the picture jump: the faster the game, the bigger the jumps.)
        /// </summary>
        int ThroughputBatchSize(int speed)
        {
            double interval=(double)SimStepMs/Math.Max(1,speed);
            // What a round trip costs beyond the steps themselves, out of the measured frame period.
            double overhead=frameOverheadMs;
            // N steps in (overhead + (N-1) intervals) reach 90 % of the speed when N >= 9 (overhead/interval - 1).
            int batch=Math.Max(1,Math.Min(MaxStepsPerFrame,(int)Math.Ceiling(9*(overhead/interval-1)-0.01)));
            if(batch!=lastReportedBatch&&DateTime.UtcNow>=nextPaceReport)
            {
                log($"Rythme : un aller-retour coûte {overhead:F0} ms hors simulation, {simMsPerStep:F1} ms par pas ici ; "
                    +$"{batch} pas par trame, joués un par un, pour la vitesse ×{speed}.");
                lastReportedBatch=batch;nextPaceReport=DateTime.UtcNow.AddSeconds(30);
            }
            return batch;
        }
        /// <summary>
        /// Writes the host snapshot and asks the client for its own, once per epoch. Every detection
        /// path goes through this: an entity-count difference used to recover without leaving any
        /// trace, which is precisely the case where knowing which entity differs is the whole point.
        /// </summary>
        /// <summary>
        /// The three inputs to the pathfinding step budget on both peers. The budget is
        /// <c>MaxStepsPerUpdate + waiting * 25</c>, reduced by 25 for every clearance chunk the
        /// search had to recompute, and it decides where a step-limited search stops — so it decides
        /// which destination that search comes back with. Any of the three differing is enough to
        /// send the same vehicle to two different tiles, which is what every divergence measured so
        /// far turned out to be. The chunk count should now read zero on both peers; anything else
        /// means the charge is still being applied and the budget is still cache-dependent.
        /// </summary>
        string DescribeBudgets(int peerQueue,int peerBudget,int peerChunks)
        {
            var queue=game.PathFindingQueueLength();
            var budget=game.PathFindingStepsRemaining();
            var chunks=game.RecomputedChunks();
            return $"Budget de recherche — enAttente hôte {queue} / client {peerQueue}"
                +(queue!=peerQueue?" DIFFÉRENT":"")
                +$", budget hôte {budget} / client {peerBudget}"
                +(budget!=peerBudget?" DIFFÉRENT":"")
                +$", chunks hôte {chunks} / client {peerChunks}"
                +(chunks!=peerChunks?" DIFFÉRENT":"")+".";
        }

        /// <summary>
        /// Decides what a confirmed hash difference actually is. A difference that no amount of
        /// waiting reconciles — a vehicle one side does not have, a different load — is a divergence
        /// and the world is replaced. A difference that is nothing but a fraction of a step of
        /// position, with the same destination and the same load, is the two peers momentarily out
        /// of phase; it is logged, watched, and allowed to close by itself. It is escalated the
        /// moment it grows past tolerance or outlives <see cref="PhaseGapPatience"/>, so tolerating
        /// it can delay a recovery but never replace one.
        /// </summary>
        void HandleVehicleTable(int peerId,long frame,List<GameBridge.VehicleRow> rows)
        {
            awaitingVehicleTable=false;vehicleTableRequestedAtFrame=-1;
            bool structural;int gap,turn,differing;
            var detail=game.CompareVehicleTable(rows,out structural,out gap,out turn,out differing);
            var reason=pendingVehicleReason+$" Relevé à la trame {frame} : {differing} véhicule(s), "
                +$"écart maximal de position {gap} unités, de cap {turn} unités. {detail}";
            if(structural||gap>PhaseGapTolerance)
            {
                softDivergencesConfirmed++;
                phaseToleratedSinceFrame=-1;phaseWorstGap=0;
                ClearPendingVehicleMismatch();
                RecoverPeer(peerId,reason+(structural?" Écart irréconciliable ; rechargement."
                    :$" Écart au-delà de la tolérance de {PhaseGapTolerance} ; rechargement."));
                return;
            }
            if(phaseToleratedSinceFrame<0)phaseToleratedSinceFrame=Frame;
            if(gap>phaseWorstGap)phaseWorstGap=gap;
            if(Frame-phaseToleratedSinceFrame>=PhaseGapPatience)
            {
                phasesEscalated++;softDivergencesConfirmed++;
                phaseToleratedSinceFrame=-1;phaseWorstGap=0;
                ClearPendingVehicleMismatch();
                RecoverPeer(peerId,reason+$" Écart sous tolérance mais présent depuis {PhaseGapPatience} trames ; "
                    +"ce n'est donc pas un simple déphasage. Rechargement.");
                return;
            }
            phasesTolerated++;
            ClearPendingVehicleMismatch();
            log($"Déphasage toléré, aucun rechargement : {reason} Tolérés {phasesTolerated}, "
                +$"escaladés {phasesEscalated}, rechargements {softDivergencesConfirmed}.");
        }

        /// <summary>
        /// Asks the game to save, and stops the clock until it has. No simulation step runs between
        /// the request and the moment the game acts on it, on either machine, so the change that
        /// saving makes to the pathfinding state lands between the same two steps on both.
        /// </summary>
        void StartSynchronisedSave()
        {
            autosavesRequested++;
            if(game.RequestAutosave())
            {
                if(autosavesRequested<=3||autosavesRequested%20==0)
                    log($"Sauvegarde automatique synchronisée sur les deux machines à la trame {Frame} "
                        +$"(pas {game.Step}) ; total {autosavesRequested}.");
                return;
            }
            // The mod cannot save, so it must stop preventing the game from doing it. Autosaving at
            // the wrong moment costs a recovery; not autosaving at all costs the session if
            // something crashes, and that is the worse of the two.
            if(Plugin.Instance!=null&&Plugin.Instance.GameAutosaveSuppressed)
            {
                Plugin.Instance.GameAutosaveSuppressed=false;
                log("Sauvegarde synchronisée impossible : gestionnaire de sauvegarde introuvable. "
                    +"La sauvegarde automatique du jeu est rendue au jeu — des désynchronisations "
                    +"régulières sont à nouveau possibles, mais la partie reste protégée.");
            }
        }

        /// <summary>
        /// As many queued commands as one frame may carry, in order, leaving the rest for the next.
        /// </summary>
        Command[] TakeFrameBatch()
        {
            if(pending.Count==0)return Array.Empty<Command>();
            int count=0,bytes=0;
            while(count<pending.Count&&count<Wire.MaxCommandsPerFrame)
            {
                var size=pending[count].Data.Length+16;
                if(count>0&&bytes+size>Wire.MaxCommandBytesPerFrame)break;
                bytes+=size;count++;
            }
            var batch=new Command[count];
            pending.CopyTo(0,batch,0,count);
            pending.RemoveRange(0,count);
            if(pending.Count>0)
                log($"{count} action(s) envoyée(s) à la trame {Frame+1}, {pending.Count} reportée(s) à la suivante.");
            return batch;
        }

        void ClearPendingVehicleMismatch()
        {pendingVehicleMismatch=false;pendingVehicleReason="";pendingVehicleSinceFrame=0;}

        void CaptureDiagnostics()
        {
            if(rawMismatchReported)return;
            rawMismatchReported=true;
            try
            {
                var localPath=game.SaveLastDigest(cache,"host",epoch,Frame);
                log("Diagnostic hôte écrit : "+localPath);
                Link.Send(Kind.DiagnosticRequest,Wire.Pack(w=>{w.Write(epoch);w.Write(Frame);}));
            }
            catch(Exception e){log("Diagnostic hôte indisponible : "+Failures.Technical(e));}
        }

        /// <summary>
        /// Interval between full deterministic checks. Each one walks the whole terrain and freezes
        /// both games for several hundred milliseconds, which is what players feel as a periodic
        /// hitch. Entity counts and vehicle fingerprints are verified on every frame and catch drift
        /// long before this does, so it runs four times less often than it used to.
        /// </summary>
        internal const int DigestInterval=2000;
        static bool CrossesDigestBoundary(long firstFrame,int steps)
        {return (firstFrame-1)/DigestInterval!=(firstFrame+steps-1)/DigestInterval;}
        string DescribeDigestDifference(byte[] remoteDigest)
        {
            string hostShort=BitConverter.ToString(frameHash,0,6).Replace("-","");
            string clientShort=BitConverter.ToString(remoteDigest,0,6).Replace("-","");
            return $"État de simulation différent à la trame {Frame} : hôte {hostShort}, client {clientShort}, {game.LastDigestEntityCount} entités, terrain {game.LastTerrainFingerprint.Combined:X16}.";
        }
        static string ShortHash(byte[] hash)=>BitConverter.ToString(hash,0,6).Replace("-","");
        public void ForceCheckpoint()
        {
            if(!Host||!Running||game==null)throw new InvalidOperationException("Seul l'hôte peut créer un point de reprise pendant la partie.");
            Resynchronize("Point de reprise demandé manuellement par l'hôte.",false);
        }
        /// <summary>
        /// Puts one player back on the host's state while everyone else carries on.
        ///
        /// A difference belongs to whoever reported it: their world has drifted from the host's, and
        /// nobody else's has. Replacing everyone's island for one player's sake was what made a
        /// desync cost the whole table half a minute. The host writes a save, sends it to that
        /// player alone, and keeps playing; they load it, then play back everything that happened
        /// while they were away until they are in the present again.
        ///
        /// Falls back to replacing everybody when there is nobody in particular to blame, or when
        /// the host itself is the one that cannot be trusted.
        /// </summary>
        void RecoverPeer(int peerId,string reason)
        {
            PeerState peer;
            if(!Host||!peerStates.TryGetValue(peerId,out peer)||peerStates.Count<=1)
            {Resynchronize(reason,true);return;}

            individualRecoveries++;
            LastDesyncReason=reason;
            var now=DateTime.UtcNow;
            if(now-peer.LastRecoveredAt<RapidResyncWindow&&++peer.RapidRecoveries>3)
            {
                log($"Joueur {peerId} repris quatre fois en moins de {RapidResyncWindow.TotalMinutes:F0} minutes ; "
                    +"reprise complète pour tout le monde.");
                Resynchronize(reason,true);return;
            }
            if(now-peer.LastRecoveredAt>=RapidResyncWindow)peer.RapidRecoveries=1;
            peer.LastRecoveredAt=now;

            log($"Reprise du seul joueur {peerId} (reprises individuelles {individualRecoveries}) : {reason}");
            AddChat(Text.T($"Un joueur est remis à niveau ; la partie continue.",
                "A player is being put back in step; the game carries on."));

            // Taken now, at a frame boundary, so that what is replayed afterwards starts exactly
            // where this save stops.
            SendWorldTo(peer,"reprise individuelle");
        }

        int individualRecoveries;

        void Resynchronize(string reason,bool countFailure)
        {
            Require(Host,Text.T("Seul l'hôte peut remplacer l'état de référence.","Only the host can replace the reference state."));
            matchingDigestStreak=0;
            pendingDigestMismatch=false;pendingDigestReason="";
            // A recovery replaces the client's whole state, so any difference still under its
            // grace window is settled by definition and must not survive into the new epoch.
            ClearPendingVehicleMismatch();
            awaitingVehicleTable=false;vehicleTableRequestedAtFrame=-1;
            phaseToleratedSinceFrame=-1;phaseWorstGap=0;
            if(countFailure)
            {
                var now=DateTime.UtcNow;
                if(now-lastResyncAt>RapidResyncWindow&&automaticResyncs>0)
                {
                    log($"Reprise isolée : la précédente remonte à {(now-lastResyncAt).TotalMinutes:F1} minutes. Compteur remis à zéro.");
                    automaticResyncs=0;
                }
                lastResyncAt=now;
                if(++automaticResyncs>3)
                    throw new InvalidDataException($"Trois reprises en moins de {RapidResyncWindow.TotalMinutes:F0} minutes. "
                        +"Simulation arrêtée pour diagnostic ; l'hôte peut rouvrir un salon pour repartir de son état.");
            }
            Resyncs++;
            LastDesyncReason=reason;
            log("Reprise autoritaire : "+reason
                +$" (déphasages conduite {motionPhaseReports}, intentions {intentReports}, "
                +$"pathfinder {pathFindingPhaseReports}, déphasages tolérés {phasesTolerated}, "
                +$"escaladés {phasesEscalated}, relevés demandés {vehicleTablesRequested})");
            resumeAfterLoad=HoldingForLoad?resumeAfterHold:!game.Sim.IsSimPaused;
            HoldingForLoad=false;
            transferReported=false;
            Running=false;snapshotOnNextFrame=false;pendingWorldPeers.Clear();
            foreach(var peer in ActivePeers){peer.AwaitingAck=false;peer.InStep=false;peer.NextFrame=0;peer.CatchUpAcks=0;}
            frameHistory.Clear();
            epoch++;pending.Clear();game.ClearLocalCommands();
            // Drop UI actions still queued at the divergence boundary before taking the reference save.
            game.Capture(true,myOwner);game.ClearLocalCommands();
            var path=Path.Combine(cache,"host-"+Guid.NewGuid().ToString("N")+".save");
            // Timed separately because the three costs are very different in size and only one of
            // them is the network: writing the reference save, putting it on the wire, and the host
            // reloading it so that both peers start from bit-identical deserialized state.
            var savingStarted=DateTime.UtcNow;
            game.Save(path);
            var savedMs=(long)(DateTime.UtcNow-savingStarted).TotalMilliseconds;
            var bytes=new FileInfo(path).Length;
            log($"Sauvegarde de référence écrite en {savedMs} ms, {bytes/1048576.0:F1} Mio "
                +$"en blocs de {Link.SaveChunkBytes/1024} Kio.");
            reloadStartedAt=DateTime.UtcNow;
            hostPath=path;SendSave(path);Load(path);
            Status=Text.T((countFailure?"Désynchronisation":"Point de reprise")+" : rechargement de la référence hôte. Actions en attente annulées.",(countFailure?"Out of sync":"Checkpoint")+": reloading the host's reference. Queued actions have been cancelled.");
            log(Status);
        }
        void FailFrom(Exception e){log("Détail technique : "+Failures.Detailed(e));Fail(Failures.ForUser(e));}
        public void Fail(string message)
        {if(failed)return;failed=true;Running=false;Status=Text.T("Session arrêtée : ","Session stopped: ")+message;log(Status);Link?.Dispose();receiver?.Dispose();RestoreSidecar();}
        public void Dispose()
        {Link?.Dispose();Link=null;receiver?.Dispose();receiver=null;game=null;Running=Loading=false;pending.Clear();Status=Text.T("Hors ligne","Offline");RestoreSidecar();}
    }
}
