using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Steamworks;
using Steamworks.Data;

namespace CoopCaptain
{
    /// <summary>
    /// Turns Steam Networking Sockets reliable relay messages into the byte stream used by Wire.
    ///
    /// One of these is one connection. A joining player owns its own connection manager; a host's
    /// connections are created and fed by <see cref="SteamRelayListener"/>, which is what lets a host
    /// hold several of them at once.
    /// </summary>
    internal sealed class SteamRelayStream : Stream,IConnectionManager
    {
        // Bounded by bytes rather than by message count. A 256-message cap sounds generous but is
        // reached by a few seconds of small packets while the peer is busy loading a save, and
        // overflowing used to kill the session outright. What actually needs bounding is memory:
        // 256 messages can be anything from 16 MiB to half a gigabyte depending on their size.
        const long ReceiveBudget=64L*1024*1024;
        readonly BlockingCollection<byte[]> received=new BlockingCollection<byte[]>();
        long receivedBytes;
        readonly ManualResetEventSlim connectedSignal=new ManualResetEventSlim(false);
        readonly object sendLock=new object();
        ConnectionManager client;
        SteamRelayListener owner;
        Connection connection;
        byte[] current;
        int currentOffset;
        volatile bool closed;
        string failure;

        public bool Connected=>connectedSignal.IsSet&&!closed;
        public string Failure=>failure;
        public string Origin { get; private set; }="Steam";

        /// <summary>
        /// Widens what Steam is willing to do for a bulk transfer. Measured on a real session, a
        /// save of 8.7 MiB took 34 seconds — around 0.3 MiB/s, which is neither the disk nor the
        /// link but Steam's own pacing. Its reliable send buffer defaults to 512 KiB, and this
        /// transport hands over blocks and then waits when that buffer is full, so a buffer that
        /// small keeps running dry and Steam's bandwidth estimate never climbs. A deeper buffer
        /// keeps it fed, and a higher ceiling lets the estimate rise if the link can take it.
        ///
        /// The floor is deliberately left alone. Forcing a minimum rate above what a connection can
        /// actually carry does not make it faster, it makes it lose packets; the estimate is allowed
        /// to find the real capacity by itself.
        /// </summary>
        internal static void WidenTransferLimits()
        {
            try
            {
                SteamNetworkingUtils.SendBufferSize=4*1024*1024;
                SteamNetworkingUtils.SendRateMax=16*1024*1024;
            }
            catch{/* Tuning only; a Steam build that refuses these still transfers, just slower. */}
        }

        SteamRelayStream(){}

        /// <summary>A connection a host has accepted. The listener drives it.</summary>
        internal SteamRelayStream(SteamRelayListener listener,Connection accepted,string origin)
        {
            owner=listener;connection=accepted;Origin=origin;
            connectedSignal.Set();
        }

        public static SteamRelayStream Connect(SteamId host,int virtualPort)
        {
            RequireSteam();
            if(!host.IsValid)throw new ArgumentException(Text.T("Identité Steam de l'hôte invalide.","The host's Steam identity is not valid."));
            var stream=new SteamRelayStream();
            SteamNetworkingUtils.InitRelayNetworkAccess();
            WidenTransferLimits();
            stream.client=SteamNetworkingSockets.ConnectRelay(host,virtualPort,(IConnectionManager)stream);
            return stream;
        }

        internal static void RequireSteam()
        {if(!SteamClient.IsValid||!SteamClient.IsLoggedOn)throw new InvalidOperationException(Text.T("Steam doit être connecté pour utiliser une invitation Steam.","Steam must be running to use a Steam invitation."));}

        /// <summary>
        /// Collects whatever Steam has for this connection. Only a joining player's own connection
        /// needs this; a host's connections are pumped by their listener, in one call for all of them.
        /// </summary>
        public void Pump()
        {
            if(closed)return;
            try{client?.Receive(64);}
            catch(Exception e){CloseWithError(e.GetBaseException().Message);}
        }

        public void WaitConnected(TimeSpan timeout)
        {
            if(!connectedSignal.Wait(timeout))throw new TimeoutException(Text.T("Connexion au relais Steam expirée.","Timed out connecting to the Steam relay."));
            if(closed)throw new IOException(failure??"Connexion Steam fermée.");
        }

        void IConnectionManager.OnConnecting(ConnectionInfo info){}
        void IConnectionManager.OnConnected(ConnectionInfo info){connection=client.Connection;connectedSignal.Set();}
        void IConnectionManager.OnDisconnected(ConnectionInfo info){CloseWithError(Text.T("Le partenaire Steam a fermé la connexion.","The Steam partner closed the connection."));}
        void IConnectionManager.OnMessage(IntPtr data,int size,long messageNum,long recvTime,int channel)=>CopyMessage(data,size);

        internal void Deliver(IntPtr data,int size)=>CopyMessage(data,size);
        internal void CloseBecause(string message)=>CloseWithError(message);

        void CopyMessage(IntPtr data,int size)
        {
            if(closed||size<=0||size>Wire.MaxFrame+64){CloseWithError("Message du relais Steam invalide.");return;}
            if(Interlocked.Read(ref receivedBytes)+size>ReceiveBudget)
            {
                CloseWithError($"Le tampon de réception Steam a dépassé {ReceiveBudget/(1024*1024)} Mio sans être consommé.");
                return;
            }
            var bytes=new byte[size];Marshal.Copy(data,bytes,0,size);
            Interlocked.Add(ref receivedBytes,size);
            if(!received.TryAdd(bytes)){Interlocked.Add(ref receivedBytes,-size);CloseWithError("File de réception Steam fermée.");}
        }

        void CloseWithError(string message)
        {
            if(closed)return;failure=message;Dispose();connectedSignal.Set();
        }

        public override int Read(byte[] buffer,int offset,int count)
        {
            if(buffer==null)throw new ArgumentNullException(nameof(buffer));
            if(offset<0||count<0||offset+count>buffer.Length)throw new ArgumentOutOfRangeException();
            if(count==0)return 0;
            while(current==null||currentOffset>=current.Length)
            {
                current=null;currentOffset=0;
                try{current=received.Take();Interlocked.Add(ref receivedBytes,-current.Length);}
                catch(InvalidOperationException){return 0;}
            }
            int n=Math.Min(count,current.Length-currentOffset);
            Buffer.BlockCopy(current,currentOffset,buffer,offset,n);currentOffset+=n;return n;
        }

        public override void Write(byte[] buffer,int offset,int count)
        {
            if(closed||!Connected)throw new IOException(failure??"Connexion Steam fermée.");
            if(buffer==null)throw new ArgumentNullException(nameof(buffer));
            if(offset<0||count<=0||offset+count>buffer.Length)throw new ArgumentOutOfRangeException();
            lock(sendLock)
            {
                // Steam refuses a single message beyond its own maximum — it answers InvalidParam,
                // which is fatal and indistinguishable from a real protocol error. This is a stream,
                // and the reader reassembles whatever it is given, so an oversized write is cut into
                // segments Steam will accept rather than being handed over whole and rejected.
                while(count>0)
                {
                    int segment=Math.Min(count,MaxSteamMessageBytes);
                    SendSegment(buffer,offset,segment);
                    offset+=segment;count-=segment;
                }
            }
        }

        /// <summary>
        /// Largest block handed to Steam in one message. Steam's own ceiling for a reliable message
        /// is 512 KiB; staying well under it leaves room for anything the transport adds and keeps a
        /// single message comfortably smaller than the send buffer it has to fit in.
        /// </summary>
        public const int MaxSteamMessageBytes=256*1024;

        /// <summary>
        /// How many times a send has had to wait for Steam's buffer to drain, across the whole run.
        ///
        /// Counted so that a test can say whether it actually reached this code rather than merely
        /// claiming to. On a loopback connection the buffer never fills and the waiting branch never
        /// runs, so a transfer that succeeds there proves nothing about the one place that has
        /// already broken a real session.
        /// </summary>
        internal static long SendStalls;

        void SendSegment(byte[] buffer,int offset,int count)
        {
            // Steam keeps a bounded reliable send buffer, 512 KiB by default. A save transfer
            // pushes blocks as fast as the sender thread can produce them, so the buffer fills
            // after a handful of messages and Steam answers LimitExceeded. Treating that as a
            // fatal error tore the session down and left the other peer reading a truncated
            // stream. It is back-pressure, not a failure: flush and wait for room.
            var deadline=DateTime.UtcNow+TimeSpan.FromSeconds(30);
            for(;;)
            {
                var result=connection.SendMessage(buffer,offset,count,SendType.Reliable);
                if(result==Result.OK)return;
                if(result!=Result.LimitExceeded)throw new IOException(Text.T("Envoi Steam refusé : ","Steam refused the send: ")+result);
                Interlocked.Increment(ref SendStalls);
                if(DateTime.UtcNow>=deadline)throw new IOException(Text.T("Le tampon d'envoi Steam est resté saturé pendant trente secondes.","Steam's send buffer stayed full for thirty seconds."));
                connection.Flush();
                System.Threading.Thread.Sleep(5);
                if(closed||!Connected)throw new IOException(failure??"Connexion Steam fermée.");
            }
        }

        public override void Flush(){if(connection.Id!=0)connection.Flush();}
        protected override void Dispose(bool disposing)
        {
            if(closed)return;closed=true;
            try{client?.Close();}catch{}
            if(owner!=null)
            {
                // One of a host's connections. Its own connection goes; the socket everyone else
                // arrived through stays open, which is what lets a freed place be taken again.
                owner.Forget(this,connection);
                try{if(connection.Id!=0)connection.Close(false,0,"CoopFoundry session ended");}catch{}
            }
            received.CompleteAdding();connectedSignal.Set();base.Dispose(disposing);
        }
        public override bool CanRead=>!closed;
        public override bool CanSeek=>false;
        public override bool CanWrite=>!closed;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
    }

    /// <summary>
    /// A host's Steam door. It owns the one relay socket, accepts connections on it, and gives each
    /// one its own stream.
    ///
    /// This used to be the stream itself, which could therefore hold exactly one connection — the
    /// code said so out loud, closing any second caller with "CoopCaptain accepts one client". So
    /// everything the mod gained for several players worked over a direct address and not over Steam.
    /// Separating the door from the connections is what lets a Steam host hold more than one, and
    /// lets it shut and reopen without dropping anybody who is already inside.
    /// </summary>
    internal sealed class SteamRelayListener : ISocketManager,IDisposable
    {
        SocketManager server;
        readonly ConcurrentDictionary<ulong,SteamRelayStream> streams=new ConcurrentDictionary<ulong,SteamRelayStream>();
        readonly BlockingCollection<SteamRelayStream> arrived=new BlockingCollection<SteamRelayStream>();
        volatile bool closed;

        /// <summary>Whether new players are being let in. Turned off when the room is full.</summary>
        public volatile bool Accepting=true;

        /// <summary>How many connections may be held at once.</summary>
        public volatile int MaxConnections=1;

        /// <summary>How many are held right now.</summary>
        public int Count=>streams.Count;

        /// <summary>Said out loud, because a refused Steam friend otherwise sees only silence.</summary>
        public Action<string> Trace;

        public static SteamRelayListener Listen(int virtualPort,int maxConnections)
        {
            SteamRelayStream.RequireSteam();
            var listener=new SteamRelayListener{MaxConnections=Math.Max(1,maxConnections)};
            SteamNetworkingUtils.InitRelayNetworkAccess();
            SteamRelayStream.WidenTransferLimits();
            listener.server=SteamNetworkingSockets.CreateRelaySocket(virtualPort,(ISocketManager)listener);
            return listener;
        }

        /// <summary>
        /// Collects whatever Steam has, for every connection on this socket at once — including those
        /// still being authenticated, which is the whole reason this has to be pumped from the moment
        /// the door opens rather than once somebody is through it.
        /// </summary>
        public void Pump()
        {
            if(closed)return;
            try{server?.Receive(64);}
            catch(Exception e){Trace?.Invoke("relais Steam : "+e.GetBaseException().Message);}
        }

        /// <summary>The next connection to arrive, or null if none did within the wait.</summary>
        public SteamRelayStream WaitForPeer(TimeSpan timeout)
        {
            if(closed)return null;
            SteamRelayStream stream;
            // Both of these mean the same thing here: the door has closed while we were waiting.
            try{return arrived.TryTake(out stream,(int)timeout.TotalMilliseconds)?stream:null;}
            catch(ObjectDisposedException){return null;}
            catch(InvalidOperationException){return null;}
        }

        internal void Forget(SteamRelayStream stream,Connection connection)
        {
            SteamRelayStream gone;
            streams.TryRemove(connection.Id,out gone);
        }

        void ISocketManager.OnConnecting(Connection candidate,ConnectionInfo info)
        {
            if(closed||!Accepting||streams.Count>=MaxConnections)
            {
                Trace?.Invoke($"connexion Steam refusée ({streams.Count} sur {MaxConnections}, "
                    +$"ouvert : {Accepting})");
                candidate.Close(false,4001,"CoopFoundry is not accepting players right now");
                return;
            }
            if(candidate.Accept()!=Result.OK)
            {
                Trace?.Invoke("connexion Steam non acceptée par Steam");
                candidate.Close(false,4002,"CoopFoundry could not accept");
            }
        }

        void ISocketManager.OnConnected(Connection value,ConnectionInfo info)
        {
            if(closed)return;
            var stream=new SteamRelayStream(this,value,"Steam");
            if(!streams.TryAdd(value.Id,stream))
            {
                Trace?.Invoke("connexion Steam déjà connue ; ignorée");
                return;
            }
            Trace?.Invoke($"connexion Steam établie ({streams.Count} sur {MaxConnections})");
            if(!arrived.TryAdd(stream))stream.CloseBecause("File d'arrivée Steam fermée.");
        }

        void ISocketManager.OnDisconnected(Connection value,ConnectionInfo info)
        {
            SteamRelayStream stream;
            if(streams.TryGetValue(value.Id,out stream))
                stream.CloseBecause(Text.T("Le partenaire Steam a fermé la connexion.","The Steam partner closed the connection."));
        }

        void ISocketManager.OnMessage(Connection value,NetIdentity identity,IntPtr data,int size,long messageNum,long recvTime,int channel)
        {
            SteamRelayStream stream;
            if(streams.TryGetValue(value.Id,out stream))stream.Deliver(data,size);
        }

        public void Dispose()
        {
            if(closed)return;closed=true;
            arrived.CompleteAdding();
            foreach(var stream in streams.Values)
            {
                try{stream.Dispose();}catch{}
            }
            streams.Clear();
            try{server?.Close();}catch{}
        }
    }
}
