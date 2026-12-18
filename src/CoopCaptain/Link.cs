using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;

namespace CoopCaptain
{
    /// <summary>
    /// The connection, or connections. A host holds one of these per player who joined; everyone
    /// else holds exactly one, to the host.
    ///
    /// It used to hold a single connection and nothing else, because the mod was for two people.
    /// Everything above it still works that way for now, and with one peer this behaves exactly as
    /// it did — but a third player, a fourth, joining a game already running, and recovering one
    /// player without stopping the others all need the transport to speak to several peers at once
    /// and to survive losing one of them. That is what this is.
    /// </summary>
    public sealed class Link : IDisposable
    {
        const int SteamVirtualPort=432;

        /// <summary>One connected player, from the point of view of whoever holds this link.</summary>
        public sealed class Peer
        {
            public readonly int Id;
            /// <summary>Where they connected from, for the session log. Never shown to players.</summary>
            public readonly string Origin;
            public volatile bool Closed;
            internal Wire Wire;
            internal TcpClient Socket;
            internal SteamRelayStream Relay;
            internal readonly BlockingCollection<(Kind kind,byte[] data)> Outbox
                =new BlockingCollection<(Kind,byte[])>(512);
            internal volatile bool Dispatching;
            internal long Latency=-1;
            internal long SaveBytes,SaveMs;
            public long LatencyMs=>Interlocked.Read(ref Latency);
            public long BytesSent=>Wire?.BytesSent??0;
            public long BytesReceived=>Wire?.BytesReceived??0;
            public int QueueDepth=>Outbox.Count;
            public bool Sending=>Outbox.Count>0||Dispatching;
            internal Peer(int id,string origin){Id=id;Origin=origin;}
        }

        public readonly bool Host;
        public readonly ConcurrentQueue<string> Notices=new ConcurrentQueue<string>();

        /// <summary>
        /// Everything received, from every peer, with the peer it came from. The identifier is what
        /// lets the host tell one player's actions from another's, and recover one of them alone.
        /// </summary>
        public readonly BlockingCollection<(int peer,Kind kind,byte[] data)> Inbox
            =new BlockingCollection<(int,Kind,byte[])>(512);

        readonly CancellationTokenSource stop=new CancellationTokenSource();
        readonly object peersLock=new object();
        readonly List<Peer> peers=new List<Peer>();
        int nextPeerId;
        TcpListener listener;
        LanDiscoveryHost discovery;
        volatile bool accepting;
        string acceptToken;
        byte[] acceptFingerprint;
        string bindAddress;
        int bindPort;

        /// <summary>Written to the session log. Set by the owner so the transport can explain itself.</summary>
        public Action<string> Trace;

        /// <summary>
        /// How many players the host will take, not counting itself. Set from the host's choice in
        /// the panel; the transport itself has no limit beyond a command's owner being one byte.
        /// </summary>
        public int MaxPeers=1;

        public volatile bool Connected;
        public volatile bool Closed;
        public string Failure{get;private set;}
        /// <summary>Original exception text, for the session log. Never shown in the panel.</summary>
        public string FailureDetail{get;private set;}

        public Link(bool host){Host=host;}

        void Log(string message){try{Trace?.Invoke("[lien] "+message);}catch{}}

        public IReadOnlyList<Peer> Peers{get{lock(peersLock)return peers.ToArray();}}
        public int PeerCount{get{lock(peersLock)return peers.Count;}}

        Peer First{get{lock(peersLock)return peers.Count>0?peers[0]:null;}}

        /// <summary>Latency to the slowest peer, which is what actually paces a shared simulation.</summary>
        public long LatencyMs
        {
            get
            {
                long worst=-1;
                foreach(var p in Peers){var l=p.LatencyMs;if(l>worst)worst=l;}
                return worst;
            }
        }

        public long BytesSent{get{long n=0;foreach(var p in Peers)n+=p.BytesSent;return n;}}
        public long BytesReceived{get{long n=0;foreach(var p in Peers)n+=p.BytesReceived;return n;}}
        public int QueueDepth{get{int n=0;foreach(var p in Peers)n=Math.Max(n,p.QueueDepth);return n;}}
        public int QueueCapacity=>512;
        public bool Sending{get{foreach(var p in Peers)if(p.Sending)return true;return false;}}

        /// <summary>Bytes and milliseconds of the last save transfer, summed over the peers it went to.</summary>
        public long LastSaveBytes{get{long n=0;foreach(var p in Peers)n+=p.SaveBytes;return n;}}
        public long LastSaveMs{get{long n=0;foreach(var p in Peers)n=Math.Max(n,p.SaveMs);return n;}}

        // ------------------------------------------------------------------ opening

        public void Open(string address,int port,string token,byte[] fingerprint)
        {
            if(!string.IsNullOrWhiteSpace(token))Wire.Token(token);
            if(Closed)throw new ObjectDisposedException(nameof(Link));
            acceptToken=token;acceptFingerprint=fingerprint;bindAddress=address;bindPort=port;
            if(Host)
            {
                // A backlog, because several players may knock at once and refusing one because
                // another was mid-handshake would look like a broken host.
                listener=new TcpListener(IPAddress.Parse(address),port);listener.Start(8);
                discovery=new LanDiscoveryHost(port,Notices);
                accepting=true;
                Log($"écoute sur {address}:{port}, en attente de joueurs");
                Task.Run(AcceptLoop);
            }
            else
            {
                Task.Run(()=>
                {
                    var socket=new TcpClient();
                    try
                    {
                        Log($"connexion vers {address}:{port}");
                        var pending=socket.ConnectAsync(address,port);
                        if(!pending.Wait(TimeSpan.FromSeconds(15)))
                            throw new TimeoutException(Text.T("Connexion expirée.","Connection timed out."));
                        if(Closed){socket.Dispose();return;}
                        socket.NoDelay=true;socket.ReceiveTimeout=15000;socket.SendTimeout=15000;
                        var wire=Wire.Authenticate(socket.GetStream(),false,token,fingerprint);
                        socket.ReceiveTimeout=120000;
                        var peer=Attach(wire,socket,null,address+":"+port);
                        Notices.Enqueue(Text.T("Connexion IP chiffrée. Deux joueurs présents.",
                            "Encrypted IP connection. Both players present."));
                        RunPeer(peer);
                    }
                    catch(Exception e){try{socket.Dispose();}catch{} if(!Closed)Fail(e);}
                });
            }
        }

        /// <summary>
        /// Accepts players for as long as the host will have them. Kept running after the first so
        /// that a host can wait for a third and a fourth before starting, and later so that someone
        /// can join a game already under way. A handshake that fails costs that one caller, never
        /// the session.
        /// </summary>
        void AcceptLoop()
        {
            while(!Closed&&accepting)
            {
                TcpClient socket=null;
                try
                {
                    if(!listener.Pending()){Thread.Sleep(50);continue;}
                    socket=listener.AcceptTcpClient();
                    var origin=socket.Client.RemoteEndPoint?.ToString()??"inconnu";
                    Log($"connexion entrante de {origin}, authentification…");
                    socket.NoDelay=true;socket.ReceiveTimeout=15000;socket.SendTimeout=15000;
                    var wire=Wire.Authenticate(socket.GetStream(),true,acceptToken,acceptFingerprint);
                    socket.ReceiveTimeout=120000;
                    var peer=Attach(wire,socket,null,origin);
                    Notices.Enqueue(Text.T($"Connexion IP chiffrée ; {PeerCount+1} joueur(s) présent(s).",
                        $"Encrypted IP connection; {PeerCount+1} player(s) present."));
                    var started=peer;
                    Task.Run(()=>RunPeer(started));
                    // The transport can hold several players; what sits above it still keeps one
                    // acknowledgement, one ready flag and one command owner, so a second caller
                    // would be let in and then quietly mishandled. The door closes behind the first
                    // until that is no longer true.
                    if(MaxPeers>0&&PeerCount>=MaxPeers){Log($"limite de {MaxPeers} joueur(s) atteinte");StopAccepting();}
                }
                catch(Exception e)
                {
                    try{socket?.Dispose();}catch{}
                    if(Closed)return;
                    // One caller failing to authenticate is their problem, not everyone's.
                    Log("connexion entrante rejetée : "+Failures.Technical(e));
                    if(PeerCount==0&&!accepting)Fail(e);
                }
            }
        }

        /// <summary>
        /// The Steam door and the joining player's own Steam connection. Both are held here, and both
        /// are pumped from the moment they exist.
        ///
        /// This is the field that went missing. The relay used to live only on the Peer built after
        /// authentication, and PumpTransport only pumped peers — so nothing collected Steam's messages
        /// while the handshake was trying to read them, and no Steam session could start at all. The
        /// last successful Steam handshake in the session logs is from before that change.
        /// </summary>
        SteamRelayListener steamDoor;
        SteamRelayStream steamClient;
        string steamToken;
        byte[] steamFingerprint;

        public void OpenSteam(SteamId remoteHost,string token,byte[] fingerprint)
        {
            Wire.Token(token);
            if(Closed)throw new ObjectDisposedException(nameof(Link));
            steamToken=token;steamFingerprint=fingerprint;
            if(Host)
            {
                steamDoor=SteamRelayListener.Listen(SteamVirtualPort,Math.Max(1,MaxPeers));
                steamDoor.Trace=m=>Log(m);
                accepting=true;
                Notices.Enqueue(Text.T("Salon Steam prêt ; attente des joueurs invités…",
                    "Steam lobby ready; waiting for your guests…"));
                Log($"salon Steam ouvert, en attente (jusqu'à {steamDoor.MaxConnections} joueur(s))");
                Task.Run(SteamAcceptLoop);
                return;
            }
            var relay=SteamRelayStream.Connect(remoteHost,SteamVirtualPort);
            steamClient=relay;
            Task.Run(()=>
            {
                try
                {
                    Notices.Enqueue(Text.T("Connexion au relais Steam…","Connecting to the Steam relay…"));
                    Log("connexion au relais Steam");
                    relay.WaitConnected(TimeSpan.FromSeconds(45));
                    var wire=Wire.Authenticate(relay,false,token,fingerprint);
                    var peer=Attach(wire,null,relay,"Steam");
                    Notices.Enqueue(Text.T("Connexion Steam authentifiée.","Steam connection authenticated."));
                    RunPeer(peer);
                }
                catch(Exception e){if(!Closed)Fail(e);}
            });
        }

        /// <summary>
        /// Lets Steam players in, one after another, for as long as the door is open. Each gets its
        /// own thread once authenticated, exactly as a direct connection does.
        /// </summary>
        void SteamAcceptLoop()
        {
            while(!Closed&&steamDoor!=null)
            {
                SteamRelayStream relay=null;
                try
                {
                    steamDoor.MaxConnections=Math.Max(1,MaxPeers);
                    steamDoor.Accepting=accepting&&(MaxPeers<=0||PeerCount<MaxPeers);
                    relay=steamDoor.WaitForPeer(TimeSpan.FromMilliseconds(500));
                    if(relay==null)continue;
                    Log("joueur Steam arrivé, authentification…");
                    var wire=Wire.Authenticate(relay,true,steamToken,steamFingerprint);
                    var peer=Attach(wire,null,relay,"Steam");
                    Notices.Enqueue(Text.T($"Joueur Steam authentifié ; {PeerCount} connecté(s).",
                        $"Steam player authenticated; {PeerCount} connected."));
                    if(MaxPeers>0&&PeerCount>=MaxPeers){Log($"limite de {MaxPeers} joueur(s) atteinte");StopAccepting();}
                    var running=peer;
                    Task.Run(()=>RunPeer(running));
                }
                catch(Exception e)
                {
                    // One Steam player failing to authenticate is that player's problem, not the
                    // session's. A host with others already playing keeps playing.
                    try{relay?.Dispose();}catch{}
                    if(Closed)return;
                    Log("joueur Steam rejeté : "+Failures.Technical(e));
                    Notices.Enqueue(Text.T("Un joueur Steam n'a pas pu être authentifié ; la partie continue.",
                        "A Steam player could not be authenticated; the game carries on."));
                }
            }
        }

        /// <summary>Stops taking new players, without disturbing those already here.</summary>
        public void StopAccepting()
        {
            if(!accepting)return;
            accepting=false;
            if(steamDoor!=null)
            {
                // The Steam socket stays open and simply turns callers away. There is no port to give
                // back and none to fight for on the way in again, so a place freeing up costs nothing
                // to reopen — which is why coming back after a disconnection works over Steam now.
                steamDoor.Accepting=false;
                Log("fermeture aux nouveaux joueurs (salon Steam maintenu ouvert)");
                return;
            }
            try{listener?.Stop();}catch{}
            discovery?.Dispose();discovery=null;
            Log("fermeture aux nouveaux joueurs");
        }

        /// <summary>
        /// Opens the door again after it was closed because the room was full. A player who leaves
        /// frees their place, and the place is worth nothing if nobody can take it — which is what
        /// happened the first time someone tried to rejoin a game they had just left.
        /// </summary>
        public bool ResumeAccepting()
        {
            if(Closed||!Host)return false;
            if(accepting){AlreadyAccepting=true;return false;}
            AlreadyAccepting=false;
            if(MaxPeers>0&&PeerCount>=MaxPeers)return false;
            if(steamDoor!=null)
            {
                steamDoor.MaxConnections=Math.Max(1,MaxPeers);
                steamDoor.Accepting=true;accepting=true;
                Log($"réouverture aux nouveaux joueurs sur le salon Steam "
                    +$"({PeerCount} connecté(s) sur {MaxPeers})");
                return true;
            }
            if(bindAddress==null)return false;
            // A port that has just been let go is sometimes still held for a moment. Giving up on
            // the first refusal left the door shut for the rest of the session, which was far worse
            // than waiting a second for it.
            for(int attempt=1;attempt<=5;attempt++)
            {
                try
                {
                    listener=new TcpListener(IPAddress.Parse(bindAddress),bindPort);
                    listener.Start(8);
                    if(discovery==null)discovery=new LanDiscoveryHost(bindPort,Notices);
                    accepting=true;
                    Log($"réouverture aux nouveaux joueurs sur {bindAddress}:{bindPort} "
                        +$"({PeerCount} connecté(s) sur {MaxPeers})"
                        +(attempt>1?$" après {attempt} tentative(s)":""));
                    Task.Run(AcceptLoop);
                    return true;
                }
                catch(Exception e)
                {
                    try{listener?.Stop();}catch{}
                    listener=null;
                    if(attempt==5)
                    {
                        // Not fatal: the game carries on with whoever is already here.
                        Log($"réouverture impossible après {attempt} tentatives : "+Failures.Technical(e));
                        accepting=false;
                        return false;
                    }
                    Log($"réouverture refusée (tentative {attempt}) : {Failures.Technical(e)} ; nouvelle tentative");
                    Thread.Sleep(200);
                }
            }
            return false;
        }

        /// <summary>Whether the host is currently taking new players.</summary>
        public bool Accepting=>accepting;
        /// <summary>
        /// Whether the last refusal to reopen was simply that the door already stood open. Told
        /// apart from a real failure because the two need opposite reactions, and the log used to
        /// report the harmless one as though the door were stuck.
        /// </summary>
        public bool AlreadyAccepting { get; private set; }

        Peer Attach(Wire wire,TcpClient socket,SteamRelayStream relay,string origin)
        {
            Peer peer;
            lock(peersLock)
            {
                peer=new Peer(++nextPeerId,origin){Wire=wire,Socket=socket,Relay=relay};
                peers.Add(peer);
            }
            Connected=true;
            JoinedPeers.Enqueue(peer.Id);
            Log($"joueur {peer.Id} authentifié depuis {origin} ; {PeerCount} connecté(s)");
            Task.Run(()=>SendLoop(peer));
            return peer;
        }

        /// <summary>
        /// Gives Steam a chance to deliver. The door is pumped whether or not anybody is through it
        /// yet, because the handshake itself needs the messages this collects.
        /// </summary>
        public void PumpTransport()
        {
            steamDoor?.Pump();
            steamClient?.Pump();
            foreach(var p in Peers)p.Relay?.Pump();
        }

        // ------------------------------------------------------------------ running

        void RunPeer(Peer peer)
        {
            try
            {
                while(!Closed&&!peer.Closed)
                {
                    var message=peer.Wire.Receive();
                    if(message.kind==Kind.Ping){TrySend(peer,Kind.Pong,message.data);continue;}
                    if(message.kind==Kind.Pong)
                    {
                        if(message.data.Length==8)
                        {
                            var sentAt=BitConverter.ToInt64(message.data,0);
                            var elapsed=(DateTime.UtcNow.Ticks-sentAt)/TimeSpan.TicksPerMillisecond;
                            if(elapsed>=0&&elapsed<=120000)Interlocked.Exchange(ref peer.Latency,elapsed);
                        }
                        continue;
                    }
                    if(!Inbox.TryAdd((peer.Id,message.kind,message.data),5000,stop.Token))
                        throw new IOException(Text.T("Trop de messages en attente.","Too many messages waiting."));
                }
            }
            catch(Exception e){Drop(peer,e);}
        }

        void SendLoop(Peer peer)
        {
            try
            {
                var nextPing=DateTime.UtcNow;
                while(!Closed&&!peer.Closed)
                {
                    if(peer.Outbox.TryTake(out var m,250,stop.Token))
                    {
                        // Taken out of the queue but not yet on the wire. Anyone waiting for the
                        // queue to empty would otherwise believe a transfer finished the moment its
                        // last block was dequeued, while that block was still being handed to the
                        // transport — which on a real relay is where nearly all of the time goes.
                        peer.Dispatching=true;
                        try{peer.Wire.Send(m.kind,m.data);}finally{peer.Dispatching=false;}
                    }
                    if(DateTime.UtcNow>=nextPing)
                    {
                        peer.Wire.Send(Kind.Ping,BitConverter.GetBytes(DateTime.UtcNow.Ticks));
                        nextPing=DateTime.UtcNow.AddSeconds(2);
                    }
                }
            }
            catch(Exception e){Drop(peer,e);}
        }

        /// <summary>
        /// Loses one player. For someone connected to a host that is the end of their session; for a
        /// host with others still connected it is one player leaving, and the game goes on.
        /// </summary>
        void Drop(Peer peer,Exception e)
        {
            if(peer.Closed||Closed)return;
            peer.Closed=true;
            // Announced before it disappears from the list. The other way round, anyone watching the
            // count would see the player gone and look for the notice before it had been written.
            LostPeers.Enqueue(peer.Id);
            lock(peersLock)peers.Remove(peer);
            try{peer.Wire?.Dispose();}catch{}
            try{peer.Socket?.Close();}catch{}
            try{peer.Relay?.Dispose();}catch{}
            Log($"joueur {peer.Id} perdu ({peer.Origin}) : {Failures.Technical(e)} ; reste {PeerCount}");
            // Losing the host is the end for whoever was connected to it. Losing a player never ends
            // anything for a host — not even the last one, which used to close the session outright.
            // That was the two-player assumption talking: with a room and a door, a host with nobody
            // in it is simply a host waiting again, which is also exactly what a dedicated server
            // spends most of its time doing.
            if(!Host){Fail(e);return;}
            Notices.Enqueue(PeerCount==0
                ?Text.T("Le dernier joueur a quitté la session ; en attente.",
                        "The last player left the session; waiting.")
                :Text.T($"Un joueur a quitté la session ; {PeerCount} encore connecté(s).",
                        $"A player left the session; {PeerCount} still connected."));
        }

        /// <summary>Players lost since the owner last looked, so it can tidy up after each of them.</summary>
        public readonly ConcurrentQueue<int> LostPeers=new ConcurrentQueue<int>();

        /// <summary>
        /// Players who have arrived since the owner last looked. Someone arriving while a game is
        /// already under way needs a copy of the world and everything that has happened in it, which
        /// is the layer above's business, not the transport's.
        /// </summary>
        public readonly ConcurrentQueue<int> JoinedPeers=new ConcurrentQueue<int>();

        // ------------------------------------------------------------------ sending

        /// <summary>Sends to every connected player.</summary>
        public void Send(Kind kind,byte[] data)
        {
            if(Closed)throw new IOException(Text.T("Connexion fermée.","Connection closed."));
            var all=Peers;
            // A host with nobody in the room is waiting, not broken. Only someone who has lost the
            // host has lost anything.
            if(all.Count==0)
            {
                if(Host)return;
                throw new IOException(Text.T("Connexion fermée.","Connection closed."));
            }
            foreach(var peer in all)SendTo(peer,kind,data);
        }

        /// <summary>
        /// Sends to one player, and does nothing at all if that player has already gone.
        ///
        /// Somebody leaving is noticed by the transport before the layer above has finished tidying
        /// up after them, so for an update or two the game still has them on its list and still
        /// addresses them. That is an ordinary race, not a fault — and treating it as one ended the
        /// session with "player not found" every single time anybody disconnected.
        /// </summary>
        public void SendTo(int peerId,Kind kind,byte[] data)
        {
            var peer=Peers.FirstOrDefault(p=>p.Id==peerId);
            if(peer==null){Log($"message pour le joueur {peerId}, déjà parti : ignoré");return;}
            SendTo(peer,kind,data);
        }

        /// <summary>
        /// Waits for room rather than giving up the instant the queue is full. A full queue means
        /// the sending loop has not caught up yet, which is back-pressure and entirely normal while
        /// a save is being transferred; it is only a failure if it does not clear at all.
        /// </summary>
        void SendTo(Peer peer,Kind kind,byte[] data)
        {
            if(Closed||peer.Closed)throw new IOException(Text.T("Connexion fermée.","Connection closed."));
            if(!peer.Outbox.TryAdd((kind,data),15000,stop.Token))
                throw new IOException(Text.T("File réseau saturée : le deuxième joueur ne consomme plus les messages.",
                    "Network queue full: the other player has stopped consuming messages."));
        }

        /// <summary>
        /// Sends if there is room and says so if there is not, for traffic whose loss costs nothing.
        /// A latency reply is worth a number on a screen and must never be worth a session.
        /// </summary>
        public bool TrySend(Kind kind,byte[] data)
        {
            bool any=false;
            foreach(var peer in Peers)any|=TrySend(peer,kind,data);
            return any;
        }

        /// <summary>Sends to one player if there is room, and says so if there is not.</summary>
        public bool TrySend(int peerId,Kind kind,byte[] data)
        {
            foreach(var peer in Peers)if(peer.Id==peerId)return TrySend(peer,kind,data);
            return false;
        }

        bool TrySend(Peer peer,Kind kind,byte[] data)
        {
            if(Closed||peer.Closed)return false;
            try{return peer.Outbox.TryAdd((kind,data),250,stop.Token);}
            catch{return false;}
        }

        /// <summary>
        /// Size of the blocks a save is sent in. Each block costs one authenticated frame — an HMAC
        /// over its bytes, one network message, one queue slot.
        /// </summary>
        public const int SaveChunkBytes=Wire.MaxSaveChunk;

        /// <summary>Sends a save to every player, or to one of them.</summary>
        /// <summary>
        /// Sends a save to every player, or to one of them. <paramref name="atFrame"/> is the frame
        /// the save was taken at, so that a player who receives it mid-game knows which frame comes
        /// next instead of starting again from the first.
        /// </summary>
        public Task SendSave(string path,long epoch=1,int onlyPeer=0,long atFrame=0,byte[] sidecar=null)
        {
            return Task.Run(()=>
            {
                var targets=Peers.Where(p=>onlyPeer==0||p.Id==onlyPeer).ToArray();
                if(targets.Length==0)return;
                try
                {
                    var started=DateTime.UtcNow;
                    var length=StreamSave(path,epoch,atFrame,sidecar,
                        (kind,bytes)=>{foreach(var peer in targets)Queue(peer,kind,bytes);},
                        text=>Log(text+$" à {targets.Length} joueur(s)"));
                    // Queued, not yet gone. The sending loop is what puts them on the wire, so wait
                    // for it to drain before calling the transfer timed — with the file closed.
                    while(!Closed&&targets.Any(p=>!p.Closed&&p.Sending))Thread.Sleep(5);
                    var ms=(long)(DateTime.UtcNow-started).TotalMilliseconds;
                    foreach(var peer in targets){peer.SaveBytes=length;peer.SaveMs=ms;}
                    Log($"sauvegarde transmise en {ms/1000.0:F1} s");
                }
                catch(Exception e){if(!Closed)Fail(e);}
            });
        }

        /// <summary>
        /// Reads a save from disk and hands it over in pieces: the offer, then the blocks, then the
        /// end. Returns how many bytes it was.
        ///
        /// Separate from the sending so that the self-check can put a real save through this exact
        /// code rather than an imitation of it. An imitation would be the one thing guaranteed not to
        /// catch a mistake in the original, and the hashing, the block size and the way the file is
        /// shared are all things worth checking rather than re-typing.
        /// </summary>
        internal static long StreamSave(string path,long epoch,long atFrame,byte[] sidecar,Action<Kind,byte[]> hand,Action<string> log)
        {
            // The handle is given up the moment the bytes have been read. A save being sent is very
            // often one the game itself wants to open — the file is shared for writing and deleting
            // so that the mod can never be the reason a save refuses to load, and any wait for the
            // transfer to drain happens after the file is closed.
            using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete))
            {
                var length=f.Length;
                if(length<33||length>Wire.MaxSave)
                    throw new IOException(Text.T("Sauvegarde hors limite (512 Mio maximum).",
                        "Save outside the allowed size (512 MiB maximum)."));
                byte[] hash;using(var sha=SHA256.Create())hash=sha.ComputeHash(f);f.Position=0;
                log?.Invoke($"envoi de la sauvegarde ({length/1048576.0:F1} Mio, époque {epoch})");
                if(sidecar!=null)hand(Kind.Sidecar,sidecar);
                hand(Kind.SaveBegin,Wire.Pack(w=>{w.Write(epoch);w.Write(atFrame);w.Write(length);w.Write(hash);}));
                var buffer=new byte[SaveChunkBytes];int n;
                while((n=f.Read(buffer,0,buffer.Length))>0)
                {
                    var block=new byte[n];Buffer.BlockCopy(buffer,0,block,0,n);
                    hand(Kind.SaveChunk,block);
                }
                hand(Kind.SaveEnd,Array.Empty<byte>());
                return length;
            }
        }

        void Queue(Peer peer,Kind k,byte[] b)
        {
            if(peer.Closed)return;
            if(!peer.Outbox.TryAdd((k,b),15000,stop.Token))
                throw new IOException(Text.T("Transfert trop lent.","Transfer too slow."));
        }

        void Fail(Exception e)
        {
            if(Closed)return;
            Failure=Failures.ForUser(e);FailureDetail=Failures.Technical(e);
            Log("session interrompue : "+FailureDetail);
            Notices.Enqueue(Text.T("Connexion interrompue : ","Connection lost: ")+Failure);
            Dispose();
        }

        public void Dispose()
        {
            if(Closed)return;
            Closed=true;Connected=false;accepting=false;stop.Cancel();
            discovery?.Dispose();
            try{steamDoor?.Dispose();}catch{}
            try{steamClient?.Dispose();}catch{}
            try{listener?.Stop();}catch{}
            foreach(var peer in Peers)
            {
                peer.Closed=true;
                try{peer.Wire?.Dispose();}catch{}
                try{peer.Socket?.Close();}catch{}
                try{peer.Relay?.Dispose();}catch{}
            }
            lock(peersLock)peers.Clear();
        }
    }
}
