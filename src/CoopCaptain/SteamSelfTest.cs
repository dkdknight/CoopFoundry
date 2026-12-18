using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Steamworks;

namespace CoopCaptain
{
    /// <summary>
    /// Runs the whole Steam transport against itself, inside one game, with nobody else involved.
    ///
    /// Why this exists: the Steam path could not be exercised without a second Steam account that
    /// owns the game, which means buying it twice — family sharing forbids playing the same game at
    /// the same time. So it was never exercised, and a fault that made every Steam handshake
    /// impossible survived fifteen releases without anything noticing.
    ///
    /// One process avoids the problem that two would create. Two copies of the game on one PC share
    /// one Steam client and therefore one identity, so both would be listening as the same person on
    /// the same virtual port and nothing would say which of them a connection belongs to. Here the
    /// listening socket and the connections are in the same process, on a port of their own.
    ///
    /// Three phases, so a failure says which part failed:
    ///   1. one connection      — socket, accept, pump, encrypted handshake, a message back and forth
    ///   2. two at once         — that each connection gets its own stream and their messages do not
    ///                            cross, which is the whole of what was added for several players
    ///   3. eight megabytes     — that a payload larger than Steam's own message ceiling is cut up,
    ///                            handed over and reassembled, and that a full send buffer is waited
    ///                            out rather than treated as a failure
    ///
    /// What it cannot prove: anything about the lobby and the friend invitation, which need a second
    /// person, and anything about how a real link behaves. Loopback has no relay hop and no bandwidth
    /// limit, so the speed it reports is not the speed a friend will see.
    /// </summary>
    internal sealed class SteamSelfTest : IDisposable
    {
        /// <summary>Its own port, so a running lobby on the usual one is never disturbed.</summary>
        const int SelfTestVirtualPort=433;

        /// <summary>Well past Steam's 512 KiB ceiling for one message, so the cutting up is real.</summary>
        const int BulkMessageBytes=1024*1024;
        const int BulkMessageCount=8;

        SteamRelayListener listener;
        readonly List<SteamRelayStream> clients=new List<SteamRelayStream>();
        readonly List<SteamRelayStream> served=new List<SteamRelayStream>();
        Action<string> log;

        public string Status { get; private set; }="";

        /// <summary>
        /// Whether the failure was that Steam never delivered the connection to our own socket.
        ///
        /// That is the one failure which says nothing about the mod. Connecting to your own identity
        /// is allowed by Steam's documentation but is not what the relay is built for, and it may
        /// simply decline. Anything that fails AFTER the connection arrives is the mod's problem.
        /// </summary>
        public bool SelfRouteRefused=>selfRouteRefused;
        bool selfRouteRefused;

        public bool Running { get; private set; }
        public bool Finished { get; private set; }
        public bool Passed { get; private set; }

        string savePath;
        string cacheDir;

        public void Start(Action<string> trace,string save,string cache)
        {
            if(Running)return;
            log=trace;savePath=save;cacheDir=cache;
            Finished=false;Passed=false;selfRouteRefused=false;Running=true;
            Status=Text.T("Test Steam : ouverture de la socket…","Steam test: opening the socket…");
            Say("auto-test Steam démarré");
            Task.Run(RunAll);
            // A diagnostic that can hang is not a diagnostic. If a message never arrives — which is
            // exactly what a routing fault would look like — the read blocks for ever and the button
            // says "running" until the game is closed. Closing the streams makes every blocked read
            // give up, so the failure is reported instead of being waited on.
            Task.Run(()=>
            {
                var deadline=DateTime.UtcNow.AddSeconds(420);
                while(Running&&DateTime.UtcNow<deadline)Thread.Sleep(200);
                if(!Running)return;
                Say("le test dépasse 420 s : arrêt forcé, quelque chose n'arrive jamais");
                Cleanup();
            });
        }

        void Say(string line)
        {
            try{log?.Invoke("[steam-test] "+line);}catch{}
        }

        /// <summary>Opens one more connection to ourselves and returns both of its ends.</summary>
        void OpenPair(SteamId me,out SteamRelayStream outgoing,out SteamRelayStream incoming)
        {
            var stream=SteamRelayStream.Connect(me,SelfTestVirtualPort);
            lock(clients)clients.Add(stream);
            var arrival=listener.WaitForPeer(TimeSpan.FromSeconds(25));
            if(arrival==null){selfRouteRefused=true;throw new TimeoutException(Text.T(
                "Aucune connexion reçue : Steam n'a pas routé l'appel vers notre propre socket.",
                "No connection arrived: Steam did not route the call to our own socket."));}
            lock(served)served.Add(arrival);
            stream.WaitConnected(TimeSpan.FromSeconds(25));
            outgoing=stream;incoming=arrival;
        }

        /// <summary>Speaks both halves of the handshake at once, because each waits for the other.</summary>
        static void Handshake(SteamRelayStream hostSide,SteamRelayStream clientSide,string token,byte[] fingerprint,
            out Wire host,out Wire client)
        {
            Wire h=null,c=null;
            var a=Task.Run(()=>h=Wire.Authenticate(hostSide,true,token,fingerprint));
            var b=Task.Run(()=>c=Wire.Authenticate(clientSide,false,token,fingerprint));
            if(!Task.WaitAll(new[]{a,b},TimeSpan.FromSeconds(25)))
                throw new TimeoutException(Text.T("L'authentification n'a pas abouti.","The handshake did not finish."));
            host=h;client=c;
        }

        void RunAll()
        {
            var clock=Stopwatch.StartNew();
            var wires=new List<Wire>();
            try
            {
                if(!SteamClient.IsValid||!SteamClient.IsLoggedOn)
                    throw new InvalidOperationException(Text.T("Steam n'est pas connecté.","Steam is not signed in."));
                var me=SteamClient.SteamId;
                Say($"identité Steam {me.Value} ; port virtuel {SelfTestVirtualPort}");

                var token=Wire.NewToken();
                var fingerprint=Wire.Random(32);
                listener=SteamRelayListener.Listen(SelfTestVirtualPort,3);
                listener.Trace=m=>Say("porte : "+m);
                Say("socket relais ouverte, trois places");

                // ---------------------------------------------------------------- 1. one connection
                Status=Text.T("Test Steam 1/3 : une connexion…","Steam test 1/3: one connection…");
                SteamRelayStream out1,in1;
                OpenPair(me,out out1,out in1);
                Wire host1,client1;
                Handshake(in1,out1,token,fingerprint,out host1,out client1);
                wires.Add(host1);wires.Add(client1);
                Say("1/3 : connexion et authentification réussies");
                const string greeting="CoopFoundry Steam self test";
                client1.Send(Kind.Chat,System.Text.Encoding.UTF8.GetBytes(greeting));
                var first=host1.Receive();
                if(first.kind!=Kind.Chat||System.Text.Encoding.UTF8.GetString(first.data)!=greeting)
                    throw new InvalidOperationException(Text.T("Message altéré.","The message came back wrong."));
                Say("1/3 : message intact");

                // ---------------------------------------------------------------- 2. two at once
                Status=Text.T("Test Steam 2/3 : deux joueurs à la fois…","Steam test 2/3: two players at once…");
                SteamRelayStream out2,in2;
                OpenPair(me,out out2,out in2);
                Wire host2,client2;
                Handshake(in2,out2,token,fingerprint,out host2,out client2);
                wires.Add(host2);wires.Add(client2);
                Say("2/3 : seconde connexion authentifiée, deux tenues en même temps");

                // Each says something different at the same time. If the listener routed by anything
                // other than the connection a message came in on, they would arrive at the wrong ends.
                client1.Send(Kind.Chat,System.Text.Encoding.UTF8.GetBytes("premier"));
                client2.Send(Kind.Chat,System.Text.Encoding.UTF8.GetBytes("second"));
                var a1=System.Text.Encoding.UTF8.GetString(host1.Receive().data);
                var a2=System.Text.Encoding.UTF8.GetString(host2.Receive().data);
                if(a1!="premier"||a2!="second")
                    throw new InvalidOperationException(Text.T(
                        $"Les messages se sont croisés : « {a1} » et « {a2} ».",
                        $"The messages crossed over: \"{a1}\" and \"{a2}\"."));
                Say("2/3 : chaque message est arrivé sur sa propre connexion");

                // ---------------------------------------------------------------- 3. bulk
                Status=Text.T("Test Steam 3/3 : huit mégaoctets…","Steam test 3/3: eight megabytes…");
                var block=Wire.Random(BulkMessageBytes);
                var bulkClock=Stopwatch.StartNew();
                var sender=Task.Run(()=>
                {
                    for(int i=0;i<BulkMessageCount;i++)client1.Send(Kind.SaveChunk,block);
                });
                for(int i=0;i<BulkMessageCount;i++)
                {
                    var piece=host1.Receive();
                    if(piece.kind!=Kind.SaveChunk||piece.data.Length!=block.Length)
                        throw new InvalidOperationException(Text.T(
                            $"Bloc {i+1} reçu de la mauvaise taille ({piece.data.Length}).",
                            $"Block {i+1} arrived at the wrong size ({piece.data.Length})."));
                    if(!Wire.Equal(piece.data,block))
                        throw new InvalidOperationException(Text.T(
                            $"Bloc {i+1} altéré en route.",$"Block {i+1} was corrupted on the way."));
                }
                if(!sender.Wait(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException(Text.T("L'envoi en masse n'a pas abouti.","The bulk send did not finish."));
                bulkClock.Stop();
                var megabytes=BulkMessageCount*(double)BulkMessageBytes/1048576.0;
                var seconds=Math.Max(0.001,bulkClock.ElapsedMilliseconds/1000.0);
                Say($"3/3 : {megabytes:F0} Mio en {seconds:F1} s ({megabytes/seconds:F0} Mio/s en boucle locale), "
                    +$"découpés en blocs de {SteamRelayStream.MaxSteamMessageBytes/1024} Kio");

                // ---------------------------------------------------------------- 4. a real save
                var saveReport=SendRealSave(host1,client1,"4/5",Text.T("en boucle locale","over loopback"));

                // ---------------------------------------------------------------- 5. as if relayed
                var slowReport=SendSaveUnderRelayConditions(me,token,fingerprint);

                Passed=true;
                Status=Text.T($"Test Steam réussi en {clock.ElapsedMilliseconds/1000.0:F1} s — une connexion, puis "
                    +$"deux à la fois sans mélange, puis {megabytes:F0} Mio transmis intacts. {saveReport} "
                    +$"{slowReport} Le salon et l'invitation d'ami restent à vérifier avec quelqu'un.",
                    $"Steam test passed in {clock.ElapsedMilliseconds/1000.0:F1} s — one connection, then two at "
                    +$"once without crossing, then {megabytes:F0} MiB carried intact. {saveReport} {slowReport} "
                    +"The lobby and the friend invitation still need somebody else.");
                Say("RÉUSSI en "+clock.ElapsedMilliseconds+" ms");
            }
            catch(Exception e)
            {
                var reason=e is AggregateException aggregate
                    ?string.Join(" / ",aggregate.InnerExceptions.Select(x=>x.GetBaseException().Message).ToArray())
                    :e.GetBaseException().Message;
                Passed=false;
                Status=Text.T("Test Steam échoué : ","Steam test failed: ")+reason
                    +(selfRouteRefused
                        ?Text.T("  Steam refuse peut-être simplement de se connecter à sa propre identité ; "
                            +"dans ce cas ce test ne conclut rien sur le mod, et seule une partie avec "
                            +"quelqu'un d'autre le dira.",
                            "  Steam may simply decline to connect to your own identity; if so this test says "
                            +"nothing about the mod, and only a game with somebody else will.")
                        :Text.T("  La connexion est bien arrivée, donc la faute est dans le mod.",
                            "  The connection did arrive, so the fault is in the mod."));
                Say("ÉCHOUÉ après "+clock.ElapsedMilliseconds+" ms : "+reason);
                Say("détail : "+Failures.Detailed(e));
            }
            finally
            {
                foreach(var wire in wires){try{wire?.Dispose();}catch{}}
                Cleanup();
                Running=false;Finished=true;
            }
        }

        /// <summary>
        /// Puts a real save through the real sending code and the real receiver, over Steam.
        ///
        /// This is the part of a Steam session that takes the longest and matters most, and until now
        /// nothing had ever put a save through that transport at all. It deliberately calls the same
        /// Link.StreamSave the game uses and the same SaveReceiver that stages and verifies the file,
        /// rather than a copy of either: a copy is the one thing certain not to catch a mistake in the
        /// original.
        /// </summary>
        string SendRealSave(Wire host,Wire client,string phase,string how)
        {
            if(string.IsNullOrEmpty(savePath)||!File.Exists(savePath))
            {
                Say($"{phase} : aucune sauvegarde choisie dans le menu ; phase ignorée");
                return Text.T("Aucune sauvegarde n'a été essayée (aucune n'était choisie).",
                    "No save was tried (none was selected).");
            }
            Status=Text.T($"Test Steam {phase} : envoi d'une vraie sauvegarde ({how})…",
                $"Steam test {phase}: sending a real save ({how})…");
            var stallsBefore=System.Threading.Interlocked.Read(ref SteamRelayStream.SendStalls);
            var receiver=new SaveReceiver(cacheDir);
            string staged=null;
            var clock=Stopwatch.StartNew();
            try
            {
                long sent=0;
                var sender=Task.Run(()=>
                {
                    sent=Link.StreamSave(savePath,1,0,null,(kind,bytes)=>client.Send(kind,bytes),t=>Say($"{phase} : "+t));
                });

                var offer=host.Receive();
                if(offer.kind!=Kind.SaveBegin)
                    throw new InvalidDataException(Text.T($"Attendu une offre de sauvegarde, reçu {offer.kind}.",
                        $"Expected a save offer, got {offer.kind}."));
                long announced;byte[] announcedHash;
                using(var r=Wire.Reader(offer.data))
                {
                    r.ReadInt64();r.ReadInt64();              // epoch and frame, not used here
                    announced=r.ReadInt64();
                    announcedHash=Wire.Exact(r.BaseStream,32);
                }
                receiver.Begin(announced,announcedHash);
                Say($"{phase} : offre reçue, {announced/1048576.0:F1} Mio annoncés");

                int blocks=0;
                for(;;)
                {
                    var message=host.Receive();
                    if(message.kind==Kind.SaveEnd)break;
                    if(message.kind!=Kind.SaveChunk)
                        throw new InvalidDataException(Text.T($"Bloc inattendu : {message.kind}.",
                            $"Unexpected block: {message.kind}."));
                    receiver.Chunk(message.data);blocks++;
                }
                if(!sender.Wait(TimeSpan.FromSeconds(240)))
                    throw new TimeoutException(Text.T("L'envoi de la sauvegarde n'a pas abouti.",
                        "The save transfer did not finish."));

                // Finish is what verifies the hash, so reaching the next line means the file that
                // arrived is byte for byte the file that left.
                staged=receiver.Finish();
                clock.Stop();
                var arrived=new FileInfo(staged).Length;
                if(arrived!=sent)
                    throw new IOException(Text.T($"Taille différente : {sent} envoyés, {arrived} reçus.",
                        $"Different size: {sent} sent, {arrived} received."));
                var mib=sent/1048576.0;
                var seconds=Math.Max(0.001,clock.ElapsedMilliseconds/1000.0);
                var stalls=System.Threading.Interlocked.Read(ref SteamRelayStream.SendStalls)-stallsBefore;
                Say($"{phase} : {Path.GetFileName(savePath)} — {mib:F1} Mio en {blocks} blocs, {seconds:F1} s "
                    +$"({mib/seconds:F1} Mio/s, {how}), {stalls} attente(s) sur tampon plein, empreinte vérifiée");
                return Text.T($"Une vraie sauvegarde de {mib:F1} Mio est passée intacte {how} "
                    +$"({mib/seconds:F1} Mio/s, {stalls} attente(s) sur tampon plein).",
                    $"A real save of {mib:F1} MiB came through intact {how} "
                    +$"({mib/seconds:F1} MiB/s, {stalls} wait(s) on a full buffer).");
            }
            finally
            {
                try{receiver.Dispose();}catch{}
                try{if(staged!=null&&File.Exists(staged))File.Delete(staged);}catch{}
            }
        }

        /// <summary>
        /// Sends the save again, this time with Steam squeezed down to what a real relay does.
        ///
        /// A connection to your own identity does not travel through Steam's relay: it is short
        /// circuited locally, runs at memory speed, and the send buffer therefore never fills. So the
        /// one branch that has already broken a real session — the wait when Steam answers
        /// LimitExceeded — never runs, and a transfer that succeeds proves nothing about it.
        ///
        /// Steam's own throttles are turned down instead: the rate to what a real session was measured
        /// at, the buffer back to Steam's default rather than the widened one, and a relay's worth of
        /// latency and packet loss. That does not make this a relay, and it is not claimed to. It makes
        /// the sender meet the conditions a relay creates, which is what the code was written for.
        ///
        /// The count of waits is reported. If it comes back zero, this phase did not reach the code it
        /// exists to reach and says so rather than passing quietly.
        /// </summary>
        string SendSaveUnderRelayConditions(SteamId me,string token,byte[] fingerprint)
        {
            if(string.IsNullOrEmpty(savePath)||!File.Exists(savePath))
                return Text.T("Les conditions du relais n'ont pas été essayées (aucune sauvegarde choisie).",
                    "Relay conditions were not tried (no save was selected).");

            // Measured on a real Steam session before any tuning: 8.7 MiB in 34 seconds.
            const int RealSessionBytesPerSecond=300*1024;
            const int SteamDefaultSendBuffer=512*1024;

            var buffer=SteamNetworkingUtils.SendBufferSize;
            var rateMax=SteamNetworkingUtils.SendRateMax;
            var rateMin=SteamNetworkingUtils.SendRateMin;
            var lag=SteamNetworkingUtils.FakeSendPacketLag;
            var loss=SteamNetworkingUtils.FakeSendPacketLoss;
            try
            {
                SteamNetworkingUtils.SendBufferSize=SteamDefaultSendBuffer;
                SteamNetworkingUtils.SendRateMin=RealSessionBytesPerSecond;
                SteamNetworkingUtils.SendRateMax=RealSessionBytesPerSecond;
                SteamNetworkingUtils.FakeSendPacketLag=40f;
                SteamNetworkingUtils.FakeSendPacketLoss=0.02f;
                Say($"5/5 : Steam bridé à {RealSessionBytesPerSecond/1024} Kio/s, tampon {SteamDefaultSendBuffer/1024} Kio, "
                    +"40 ms de latence, 2 % de perte — comme une vraie session mesurée");

                // A new connection, because these are read when one is created.
                SteamRelayStream slowOut,slowIn;
                OpenPair(me,out slowOut,out slowIn);
                Wire slowHost,slowClient;
                Handshake(slowIn,slowOut,token,fingerprint,out slowHost,out slowClient);
                try
                {
                    var before=System.Threading.Interlocked.Read(ref SteamRelayStream.SendStalls);
                    var report=SendRealSave(slowHost,slowClient,"5/5",
                        Text.T("sous conditions de relais","under relay conditions"));
                    var stalls=System.Threading.Interlocked.Read(ref SteamRelayStream.SendStalls)-before;
                    if(stalls==0)
                    {
                        // The transfer worked, but not for the reason this phase exists. Saying it
                        // passed would be claiming coverage that was not obtained.
                        Say("5/5 : ATTENTION — le tampon d'envoi ne s'est jamais rempli, donc la gestion de "
                            +"la saturation n'a PAS été exercée malgré le bridage.");
                        return report+Text.T("  Attention : le tampon ne s'est jamais rempli, la gestion de "
                            +"saturation n'a pas été mise à l'épreuve.",
                            "  Note: the buffer never filled, so the back-pressure handling was not exercised.");
                    }
                    return report;
                }
                finally{try{slowHost.Dispose();}catch{}try{slowClient.Dispose();}catch{}}
            }
            finally
            {
                // These are global. Leaving them set would throttle every real session afterwards.
                SteamNetworkingUtils.FakeSendPacketLoss=loss;
                SteamNetworkingUtils.FakeSendPacketLag=lag;
                SteamNetworkingUtils.SendRateMin=rateMin;
                SteamNetworkingUtils.SendRateMax=rateMax;
                SteamNetworkingUtils.SendBufferSize=buffer;
                SteamRelayStream.WidenTransferLimits();
                Say("5/5 : réglages Steam rendus à leur état normal");
            }
        }

        /// <summary>
        /// Called from the game's own loop. The handshake is waiting on bytes that only this brings
        /// in — the very thing whose absence made every real Steam session impossible.
        /// </summary>
        public void Pump()
        {
            if(!Running)return;
            try
            {
                listener?.Pump();
                lock(clients)foreach(var stream in clients)stream?.Pump();
            }
            catch{}
        }

        void Cleanup()
        {
            lock(served){foreach(var s in served){try{s?.Dispose();}catch{}}served.Clear();}
            lock(clients){foreach(var s in clients){try{s?.Dispose();}catch{}}clients.Clear();}
            try{listener?.Dispose();}catch{}
            listener=null;
        }

        public void Dispose(){Cleanup();Running=false;}
    }
}
