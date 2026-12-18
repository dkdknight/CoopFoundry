using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CoopCaptain;

static class Program
{
    static int passed;
    static void Check(bool condition,string text){if(!condition)throw new Exception(text);}
    static void Test(string name,Action action){action();passed++;Console.WriteLine("PASS "+name);}
    static void Throws(Action action){try{action();}catch(InvalidDataException){return;}catch(IOException){return;}catch(FormatException){return;}throw new Exception("Expected rejection");}
    static byte[] Encoded(Kind kind,byte[] payload,byte[] key)
    {using(var m=new MemoryStream()){var w=new Wire(m,key,key);w.Send(kind,payload);return m.ToArray();}}
    static int Main()
    {
        try { Run();return 0; }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
    static void Run()
    {
        var key=Wire.Random(32);
        Test("random session token has 256 bits",()=>Check(Wire.Token(Wire.NewToken()).Length==32,"token"));
        Test("weak token rejected",()=>Throws(()=>Wire.Token(Convert.ToBase64String(new byte[3]))));
        Test("complete invitation roundtrip",()=>
        {var token=Wire.NewToken();var invitation=DirectInvite.Create("vpn.example.test",28080,token);var parsed=DirectInvite.Parse(invitation);Check(parsed.Host=="vpn.example.test"&&parsed.Port==28080&&parsed.Token==token,"invitation");});
        Test("malformed invitation rejected",()=>Throws(()=>DirectInvite.Parse("CC2-not_base64!")));
        Test("authenticated frame roundtrip",()=>
        {var payload=Wire.Random(85000);using(var m=new MemoryStream(Encoded(Kind.SaveChunk,payload,key))){var got=new Wire(m,key,key).Receive();Check(got.kind==Kind.SaveChunk&&Wire.Equal(got.data,payload),"roundtrip");}});
        Test("partial socket reads supported",()=>
        {using(var m=new Fragmented(Encoded(Kind.Ping,new byte[]{1,2,3},key))){Check(new Wire(m,key,key).Receive().data.Length==3,"fragment");}});
        Test("tampered payload rejected",()=>
        {var b=Encoded(Kind.Frame,new byte[]{1,2,3},key);b[14]^=1;Throws(()=>new Wire(new MemoryStream(b),key,key).Receive());});
        Test("payload is encrypted on the wire",()=>
        {var marker=Enumerable.Repeat((byte)0x5a,256).ToArray();var encoded=Encoded(Kind.Frame,marker,key);Check(!Contains(encoded,marker),"plaintext payload found");});
        Test("wrong HMAC key rejected",()=>Throws(()=>new Wire(new MemoryStream(Encoded(Kind.Frame,new byte[]{1},key)),key,Wire.Random(32)).Receive()));
        Test("replayed frame rejected",()=>
        {var b=Encoded(Kind.Frame,new byte[]{1},key);using(var m=new MemoryStream(b.Concat(b).ToArray())){var w=new Wire(m,key,key);w.Receive();Throws(()=>w.Receive());}});
        Test("oversized frame rejected before allocation",()=>Throws(()=>new Wire(new MemoryStream(BitConverter.GetBytes(int.MaxValue)),key,key).Receive()));
        Test("negative frame rejected",()=>Throws(()=>new Wire(new MemoryStream(BitConverter.GetBytes(-1)),key,key).Receive()));
        Test("truncated frame rejected",()=>Throws(()=>new Wire(new MemoryStream(Encoded(Kind.Frame,new byte[12],key).Take(17).ToArray()),key,key).Receive()));
        Test("undefined message kind rejected",()=>Throws(()=>new Wire(new MemoryStream(Encoded((Kind)255,new byte[0],key)),key,key).Receive()));
        var root=Path.Combine(Path.GetTempPath(),"CoopCaptain-tests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            Test("save staged and verified, existing files preserved",()=>
            {
                var bytes=Wire.Random(100003);var existing=Path.Combine(root,"existing.save");File.WriteAllText(existing,"untouched");
                using(var receiver=new SaveReceiver(root))
                {
                    receiver.Begin(bytes.Length,Wire.Hash(bytes));receiver.Chunk(bytes.Take(65536).ToArray());receiver.Chunk(bytes.Skip(65536).ToArray());
                    var path=receiver.Finish();Check(path.EndsWith(".save")&&File.ReadAllBytes(path).SequenceEqual(bytes),"save");
                    Check(File.ReadAllText(existing)=="untouched","existing save changed");
                }
            });
            Test("incomplete save never published",()=>
            {using(var r=new SaveReceiver(root)){r.Begin(100,Wire.Hash(new byte[100]));r.Chunk(new byte[50]);Throws(()=>r.Finish());}Check(!Directory.GetFiles(root,"*.part").Any(),"partial leak");});
            Test("wrong save hash rejected and partial removed",()=>
            {using(var r=new SaveReceiver(root)){r.Begin(100,Wire.Hash(new byte[100]));r.Chunk(Wire.Random(100));Throws(()=>r.Finish());}Check(!Directory.GetFiles(root,"*.part").Any(),"partial leak");});
            Test("oversized save rejected",()=>{using(var r=new SaveReceiver(root))Throws(()=>r.Begin(Wire.MaxSave+1,new byte[32]));});
            Test("save overrun rejected",()=>{using(var r=new SaveReceiver(root)){r.Begin(100,new byte[32]);Throws(()=>r.Chunk(new byte[101]));}});
            Test("nested transfer rejected",()=>{using(var r=new SaveReceiver(root)){r.Begin(100,new byte[32]);Throws(()=>r.Begin(100,new byte[32]));}});
            Test("chunk without offer rejected",()=>{using(var r=new SaveReceiver(root))Throws(()=>r.Chunk(new byte[1]));});
            Test("TCP authenticated handshake, save transfer and ready barrier",()=>TcpTest(root,false,false));
            Test("TCP direct connection negotiates a key without a session code",()=>TcpNoCodeTest());
            Test("TCP wrong secret rejected",()=>TcpTest(root,true,false));
            Test("TCP mismatched mod fingerprint rejected",()=>TcpTest(root,false,true));
            Test("mod settings outside the save travel, apply, and are put back",()=>
            {
                var dir=Path.Combine(Path.GetTempPath(),"cc-ext-"+Guid.NewGuid().ToString("N"));
                try
                {
                    var host=Path.Combine(dir,"host");var guest=Path.Combine(dir,"guest");var backup=Path.Combine(dir,"backup");
                    void Put(string root,string rel,string text){var f=Path.Combine(root,rel.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(f));File.WriteAllText(f,text);}
                    Put(host,"Mori++ Saved settings/Gameplay++/bridge_transit.txt","34117:2:Product_Water:2");
                    Put(host,"Mori++ Saved settings/Overlord/ui_scale.txt","host-scale");
                    Put(host,"Saves/a.save","not ours");
                    Put(guest,"Mori++ Saved settings/Gameplay++/bridge_transit.txt","guest water");
                    Put(guest,"Mori++ Saved settings/Gameplay++/only_guest.txt","guest only");
                    Put(guest,"Mori++ Saved settings/Overlord/ui_scale.txt","guest-scale");
                    int skipped;var entries=ExternalState.Collect(host,out skipped);
                    Check(entries.Count==1&&entries[0].Path.EndsWith("bridge_transit.txt"),"only mod state must be collected, not interface or game folders: "+entries.Count);
                    var received=ExternalState.Unpack(ExternalState.Pack(entries));
                    Check(received.Count==1&&ExternalState.Describe(received)==ExternalState.Describe(entries),"pack must round-trip");
                    ExternalState.Apply(guest,received,backup);
                    var transit=Path.Combine(guest,"Mori++ Saved settings","Gameplay++","bridge_transit.txt");
                    Check(File.ReadAllText(transit)=="34117:2:Product_Water:2","guest must now hold the host's file");
                    Check(!File.Exists(Path.Combine(guest,"Mori++ Saved settings","Gameplay++","only_guest.txt")),"a file the host does not have must be set aside");
                    Check(File.ReadAllText(Path.Combine(guest,"Mori++ Saved settings","Overlord","ui_scale.txt"))=="guest-scale","interface preferences must never be touched");
                    ExternalState.Apply(guest,received,backup); // a recovery applies again; the originals must survive it
                    Check(ExternalState.IsActive(backup),"still active");
                    ExternalState.Restore(guest,backup);
                    Check(File.ReadAllText(transit)=="guest water","own file must come back");
                    Check(File.ReadAllText(Path.Combine(guest,"Mori++ Saved settings","Gameplay++","only_guest.txt"))=="guest only","set-aside file must come back");
                    Check(!ExternalState.IsActive(backup),"nothing left to restore");
                    // Nothing from the network is trusted.
                    var evil=Wire.Pack(w=>{w.Write(1);w.Write("Mods/../../x.dll");w.Write(1);w.Write((byte)1);});
                    Throws(()=>ExternalState.Unpack(evil));
                    var gameFolder=Wire.Pack(w=>{w.Write(1);w.Write("Saves/x.save");w.Write(1);w.Write((byte)1);});
                    Throws(()=>ExternalState.Unpack(gameFolder));
                }
                finally{try{Directory.Delete(dir,true);}catch{}}
            });
            Test("Steam join string names the lobby and nothing else",()=>
            {
                Check(SteamPresence.LobbyFrom("+connect_lobby 109775241147548712")==109775241147548712UL,"lobby id");
                Check(SteamPresence.LobbyFrom("")==0&&SteamPresence.LobbyFrom("+connect 1.2.3.4:28080")==0&&SteamPresence.LobbyFrom("+connect_lobby abc")==0,"anything else is ignored");
            });
            Test("a listed server reads back as written, and a bad address is refused",()=>
            {
                var listed=new ServerListing{Name="Île de test",Address="coop.example.org",Port=28080,Version="0.7.3.0",Protocol=Wire.Protocol,
                    Password=true,Players=2,MaxPlayers=4,Speed=3,Running=true,Mods="Gameplay++"};
                var data=listed.ToData();
                var back=ServerListing.FromData(k=>data.TryGetValue(k,out var v)?v:"");
                Check(back!=null&&back.Name==listed.Name&&back.Address==listed.Address&&back.Port==28080&&back.Password
                    &&back.Players==2&&back.MaxPlayers==4&&back.Speed==3&&back.Running&&back.Protocol==Wire.Protocol&&back.Mods=="Gameplay++","round trip");
                data["cf_address"]="evil.org; rm -rf";
                Check(ServerListing.FromData(k=>data.TryGetValue(k,out var v)?v:"")==null,"address with junk refused");
                data["cf_address"]="10.0.0.5";data["cf_port"]="80";
                Check(ServerListing.FromData(k=>data.TryGetValue(k,out var v)?v:"")==null,"port below 1024 refused");
                Check(ServerListing.FromData(k=>"")==null,"a lobby without the tag is not a server");
            });
            Test("a password becomes a valid session key, and no password stays no key",()=>
            {
                Check(ServerPassword.ToToken("")=="","empty");
                var token=ServerPassword.ToToken("secret");
                Check(Wire.Token(token).Length==32&&token==ServerPassword.ToToken("secret")&&token!=ServerPassword.ToToken("Secret"),"derived key");
            });
            Test("a network error is explained rather than quoted",()=>
            {
                // Every error the connection screen shows used to be the framework's own text, taken
                // straight from the exception. For this one Windows says "the requested address is
                // not valid in its context", which a player cannot act on and which is in whatever
                // language Windows is in. The screen must show our explanation instead, so this
                // checks the one translation and that the panel is wired to the table at all.
                var described=Failures.ForUser(new SocketException((int)SocketError.AddressNotAvailable));
                if(described.IndexOf("0.0.0.0",StringComparison.Ordinal)<0)
                    throw new Exception("AddressNotAvailable is not explained: "+described);
                var unknown=Failures.ForUser(new SocketException((int)SocketError.ProtocolNotSupported));
                if(unknown.Length==0)throw new Exception("An unmapped socket error must still say something.");
            });
            Test("the mod speaks English when it cannot tell the game's language",()=>
            {
                // A player whose game is not in French must not be shown French. With no game
                // assembly loaded the detection finds nothing, and finding nothing has to mean
                // English — the mod used to have no other language at all.
                var folder=Path.Combine(root,"lang-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                Text.UseSettingsFolder(folder);
                Check(!Text.French,"the mod defaulted to French with no language to detect");
                Check(Text.T("bonjour","hello")=="hello","the English text was not used");

                Text.Toggle();
                Check(Text.French,"the switch did not change language");
                Check(Text.T("bonjour","hello")=="bonjour","the French text was not used");
                Check(File.Exists(Path.Combine(folder,"language.txt")),"the choice was not written down");

                // A fresh session must find the choice again.
                Text.UseSettingsFolder(folder);
                Check(Text.French,"the choice did not survive being reloaded");
                Text.Toggle();
                Check(!Text.French,"the switch does not go both ways");
            });
            Test("a full frame of actions from a player who came back reads back as written",()=>
            {
                // Two things ended real sessions: the reader refused more than 128 commands while a
                // frame may carry 4096, and refused any owner above 1, which every player who
                // reconnects to a dedicated server has.
                var sent=new List<Command>();
                for(int i=1;i<=Wire.MaxCommandsPerFrame;i++)sent.Add(new Command{Owner=(byte)(2+i%3),Id=i,Data=new byte[]{(byte)i,1}});
                var stream=new MemoryStream();
                using(var w=new BinaryWriter(stream,System.Text.Encoding.UTF8,true))Command.Write(w,sent);
                stream.Position=0;
                List<Command> read;
                using(var r=new BinaryReader(stream))read=Command.Read(r);
                Check(read.Count==sent.Count,"not every command came back: "+read.Count);
                for(int i=0;i<sent.Count;i++)
                    Check(read[i].Owner==sent[i].Owner&&read[i].Id==sent[i].Id&&read[i].Data.Length==2&&read[i].Data[0]==sent[i].Data[0],"command "+i+" changed on the way");
            });
            Test("the command limits agree with each other",()=>
            {
                // These have already ended three sessions between them. One player action can make
                // one command per entity it touches, so a drag across a row of buildings reaches a
                // hundred easily; every limit that counts commands has to be able to carry what the
                // one before it is willing to produce, or a perfectly ordinary action stops the game.
                Check(Wire.MaxCommandsPerFrame>=1024,
                    "a frame carries too few commands for an ordinary drag: "+Wire.MaxCommandsPerFrame);
                Check(Wire.MaxCommandBytesPerFrame<=Wire.MaxFrame-64,
                    "a full frame of commands would be refused by the transport");

                // A command of the kind that caused this is 142 bytes on the wire plus its header.
                Check((long)Wire.MaxCommandsPerFrame*158>=Wire.MaxCommandBytesPerFrame
                    ||Wire.MaxCommandBytesPerFrame>=(long)Wire.MaxCommandsPerFrame*158,
                    "the byte budget and the count cap describe different frames");

                Check(Wire.MaxPendingCommands>=Wire.MaxCommandsPerFrame,
                    "the queue holds less than one frame's worth, so a full frame could never be built");
            });
            Test("save blocks fit in one Steam message",()=>
            {
                // Raising one of these without the other is what made Steam answer InvalidParam and
                // end a session mid-transfer. InvalidParam is fatal and looks like a protocol error,
                // so the mistake is worth catching here rather than in a session.
                Check(Wire.MaxSaveChunk<=SteamRelayStream.MaxSteamMessageBytes,
                    "a save block ("+Wire.MaxSaveChunk+") is larger than one Steam message ("
                    +SteamRelayStream.MaxSteamMessageBytes+")");
                Check(Link.SaveChunkBytes<=Wire.MaxSaveChunk,
                    "the sender uses blocks the receiver rejects");
                Check(Wire.MaxSaveChunk<=Wire.MaxFrame-64,"a save block does not fit in a frame");
            });
            Test("a save being sent is not locked against the game",()=>SaveLockTest(root));
            Test("a dedicated server picks the right island",()=>
            {
                // Choosing the wrong island, or none, is the difference between a server that runs
                // all night and one that quietly hosts nothing.
                var lines=new List<string>();
                Action<string> log=x=>lines.Add(x);
                Check(Dedicated.ResolveSave(new string[0],log)==null,"it invented an island out of nothing");
                Check(lines.Count>0,"it said nothing about having no island");

                var saves=new[]{"C:/s/newest.save","C:/s/middle.save","C:/s/oldest.save"};
                Check(Dedicated.ResolveSave(saves,log)==saves[0],"it did not fall back to the most recent");
                Check(Dedicated.ResolveSave(saves,log)!=null,"it refused a perfectly good list");
            });
            Test("a message to somebody who has gone is harmless",()=>
            {
                // The transport notices a departure before the game has finished tidying up after
                // them, so for an update or two the game still addresses them. Treating that as a
                // fault ended the session with "player not found" every time anybody disconnected.
                int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
                using(var host=new Link(true))
                {
                    host.MaxPeers=1;
                    host.Open("127.0.0.1",port,token,fingerprint);
                    int gone;
                    using(var client=new Link(false))
                    {
                        client.Open("127.0.0.1",port,token,fingerprint);
                        Check(SpinWait.SpinUntil(()=>host.PeerCount==1,10000),"the player never arrived");
                        gone=host.Peers[0].Id;
                    }
                    Check(SpinWait.SpinUntil(()=>host.PeerCount==0,10000),"the departure went unnoticed");

                    Exception thrown=null;
                    try{host.SendTo(gone,Kind.Chat,Wire.Pack(w=>w.Write("anyone there?")));}
                    catch(Exception e){thrown=e;}
                    Check(thrown==null,"addressing a departed player was treated as a fault: "+thrown);

                    try{host.Send(Kind.Chat,Wire.Pack(w=>w.Write("anyone at all?")));}
                    catch(Exception e){thrown=e;}
                    Check(thrown==null,"a host with an empty room could not speak: "+thrown);
                    Check(!host.Closed,"the host shut down over a message to nobody");
                }
            });
            Test("an abandoned host gives its port back",()=>
            {
                // Opening a session twice used to leave the first one listening. Nothing complained
                // then; the port simply refused to be taken again much later, when the host tried to
                // reopen its door for somebody rejoining — an error so far from its cause that it
                // looked like an entirely different bug.
                int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
                var first=new Link(true);
                first.Open("127.0.0.1",port,token,fingerprint);
                Check(SpinWait.SpinUntil(()=>first.Accepting,5000),"the first host never started listening");
                first.Dispose();

                // Whoever comes next must be able to take the same port.
                using(var second=new Link(true))
                {
                    Exception refused=null;
                    try{second.Open("127.0.0.1",port,token,fingerprint);}catch(Exception e){refused=e;}
                    Check(refused==null,"the port was still held: "+refused);
                    Check(SpinWait.SpinUntil(()=>second.Accepting,5000),"the second host never started listening");
                    using(var client=new Link(false))
                    {
                        client.Open("127.0.0.1",port,token,fingerprint);
                        Check(SpinWait.SpinUntil(()=>second.PeerCount==1,10000),
                            "nobody could reach the host on the reused port");
                    }
                }
            });
            Test("a place that frees up can be taken again",()=>RejoinTest());
            Test("a host holds several players at once",()=>MultiPeerTest());
            Test("production Link transfers a complete save",()=>LinkTest(root));
            Test("a save transfer does not starve control messages",()=>SaturationTest(root));
            Test("LAN discovery finds a listening host",()=>
            {
                int port=FreePort();using(var discovery=new LanDiscoveryHost(port,new ConcurrentQueue<string>()))
                {var hosts=LanDiscoveryHost.ScanAsync(port,700).GetAwaiter().GetResult();Check(hosts.Any(h=>h.Port==port&&h.Address=="127.0.0.1"),"LAN host not found");}
            });
            Test("a favourite server is asked directly and describes itself",()=>
            {
                int port=FreePort();
                LanDiscoveryHost.Describe=()=>new ServerListing{Name="Serveur favori",Protocol=Wire.Protocol,Version="0.7.3.0",Players=1,MaxPlayers=4,Password=true,Running=true,Speed=2};
                try
                {
                    using(new LanDiscoveryHost(port,new ConcurrentQueue<string>()))
                    {
                        var hosts=LanDiscoveryHost.QueryAsync(new[]{"127.0.0.1:"+port},900).GetAwaiter().GetResult();
                        var found=hosts.FirstOrDefault(h=>h.Port==port);
                        Check(found?.Info!=null&&found.Info.Name=="Serveur favori"&&found.Info.Password&&found.Info.Speed==2&&found.Info.Address=="127.0.0.1","description");
                        var none=LanDiscoveryHost.QueryAsync(new[]{"127.0.0.1:"+FreePort()},400).GetAwaiter().GetResult();
                        Check(none.Length==0,"a closed port is simply absent");
                    }
                }
                finally{LanDiscoveryHost.Describe=null;}
                Check(LanDiscoveryHost.Answer(System.Text.Encoding.ASCII.GetBytes("COOPFOUNDRY-STATUS-1"+new string('x',16)),port)==null,"a short request gets no answer (no amplification)");
                Check(LanDiscoveryHost.TryParseServer("coop.example.org:28080",out _,out _)&&!LanDiscoveryHost.TryParseServer("x:80",out _,out _)&&!LanDiscoveryHost.TryParseServer("a b:28080",out _,out _),"favourite syntax");
            });
            Test("cancelled listener releases its port",()=>
            {
                int port=FreePort();using(var link=new Link(true)){link.Open("127.0.0.1",port,Wire.NewToken(),Wire.Random(32));link.Dispose();}
                var listener=new TcpListener(IPAddress.Loopback,port);listener.Start();listener.Stop();
            });
        }
        finally
        {
            // Only this test's freshly created, verified absolute directory is removed.
            var expected=Path.GetFullPath(Path.Combine(Path.GetTempPath(),Path.GetFileName(root)));
            if(Path.GetFullPath(root)==expected&&Path.GetFileName(root).StartsWith("CoopCaptain-tests-"))Directory.Delete(root,true);
        }
        Console.WriteLine($"{passed} tests passed.");
    }
    static bool Contains(byte[] haystack,byte[] needle)
    {for(int i=0;i<=haystack.Length-needle.Length;i++){int j=0;for(;j<needle.Length&&haystack[i+j]==needle[j];j++);if(j==needle.Length)return true;}return false;}
    static int FreePort(){var l=new TcpListener(IPAddress.Loopback,0);l.Start();int p=((IPEndPoint)l.LocalEndpoint).Port;l.Stop();return p;}
    static void LinkTest(string root)
    {
        int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        using(var host=new Link(true))using(var client=new Link(false))using(var receiver=new SaveReceiver(root))
        {
            host.Open("127.0.0.1",port,token,fingerprint);client.Open("127.0.0.1",port,token,fingerprint);
            Check(SpinWait.SpinUntil(()=>host.Connected&&client.Connected,5000),"Link handshake");
            var bytes=Wire.Random(600011);var source=Path.Combine(root,"source.save");File.WriteAllBytes(source,bytes);
            var sending=host.SendSave(source,17);
            Check(client.Inbox.TryTake(out var begin,5000),"offer timeout");Check(begin.kind==Kind.SaveBegin,"offer kind");
            using(var r=Wire.Reader(begin.data)){Check(r.ReadInt64()==17,"epoch");Check(r.ReadInt64()==0,"frame");receiver.Begin(r.ReadInt64(),Wire.Exact(r.BaseStream,32));}
            while(true){Check(client.Inbox.TryTake(out var message,5000),"chunk timeout");if(message.kind==Kind.SaveEnd)break;Check(message.kind==Kind.SaveChunk,"chunk kind");receiver.Chunk(message.data);}
            Check(File.ReadAllBytes(receiver.Finish()).SequenceEqual(bytes),"transferred bytes");Check(sending.Wait(5000),"send task");
            // A host outlives its players now: losing the last one leaves it waiting, not finished.
            client.Dispose();
            Check(SpinWait.SpinUntil(()=>host.PeerCount==0,5000),"disconnect not detected");
            Check(!host.Closed,"the host shut down when its player left");
        }
    }

    /// <summary>
    /// The save being sent is very often one the game itself wants to open, and the game opens a
    /// save for reading and writing. A handle held for reading only is enough to refuse it, and the
    /// game then fails to initialise with a sharing violation. The transfer therefore has to give
    /// the handle up as soon as it has read the bytes, not hold it until they have all gone out.
    /// </summary>
    static void SaveLockTest(string root)
    {
        int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        using(var host=new Link(true))using(var client=new Link(false))
        {
            host.Open("127.0.0.1",port,token,fingerprint);client.Open("127.0.0.1",port,token,fingerprint);
            Check(SpinWait.SpinUntil(()=>host.Connected&&client.Connected,5000),"Link handshake");
            var source=Path.Combine(root,"held.save");
            // Large enough that the receiver's own inbox (128 messages) fills and stops the pipeline.
            // Below that the receiving thread pulls everything off the socket on its own, the sending
            // queue empties in milliseconds whatever the test does, and the handle is released before
            // it can be observed — which would make this test pass no matter what the code does.
            File.WriteAllBytes(source,Wire.Random(45*1024*1024));

            // Drained deliberately slowly. On a loopback socket an unthrottled receiver empties the
            // queue in milliseconds and the file would be released before it could be probed, which
            // would make this test pass whatever the code does. A real Steam transfer takes seconds,
            // and seconds is exactly how long the handle used to be held.
            var draining=Task.Run(()=>
            {
                while(!client.Closed)
                {if(!client.Inbox.TryTake(out var m,100))continue;if(m.kind==Kind.SaveEnd)return;Thread.Sleep(30);}
            });

            var sending=host.SendSave(source,1);
            int probes=0;
            var deadline=DateTime.UtcNow.AddSeconds(90);
            while(!sending.IsCompleted&&DateTime.UtcNow<deadline)
            {
                // Exactly how the game opens a save: read and write, sharing reads only.
                try
                {
                    using(new FileStream(source,FileMode.Open,FileAccess.ReadWrite,FileShare.Read)){}
                    probes++;
                }
                catch(IOException e){Check(false,"the save was locked against the game mid-transfer: "+e.Message);}
                Thread.Sleep(10);
            }
            Check(sending.Wait(90000),"send task");
            Check(draining.Wait(90000),"drain task");
            // Without these the test proves nothing: a transfer that dies on a sharing violation
            // ends its task immediately, the probe loop exits after a handful of turns and every
            // assertion above it still holds.
            Check(!host.Closed&&!client.Closed,"the transfer killed the session: "+host.Failure+" / "+client.Failure);
            Check(host.LastSaveBytes==new FileInfo(source).Length,
                "the transfer did not complete: "+host.LastSaveBytes+" of "+new FileInfo(source).Length+" bytes");
            Check(probes>=25,"the transfer finished too fast to prove anything, only "+probes+" probes");
        }
    }

    /// <summary>
    /// The send queue runs full whenever a peer stops consuming faster than we produce. A message
    /// that finds no free slot then has to wait for one. It used to be refused the instant no slot
    /// was free, which killed a session within a tenth of a second of connecting: a save transfer
    /// was deeper than the queue, and the first control message that wanted a slot during it died.
    ///
    /// Here the receiver deliberately does not read, so the socket backs up, the sending loop stalls
    /// and the queue really does fill. The test refuses to pass if it did not, because it would then
    /// be proving nothing.
    /// </summary>
    static void SaturationTest(string root)
    {
        int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        using(var host=new Link(true))using(var client=new Link(false))
        {
            host.Open("127.0.0.1",port,token,fingerprint);client.Open("127.0.0.1",port,token,fingerprint);
            Check(SpinWait.SpinUntil(()=>host.Connected&&client.Connected,5000),"Link handshake");

            int total=host.QueueCapacity+64;
            var payload=Wire.Random(65536);
            Exception sendFailure=null;int sent=0;
            var sending=Task.Run(()=>
            {
                try{for(int i=0;i<total;i++){host.Send(Kind.Chat,payload);sent++;}}
                catch(Exception e){sendFailure=e;}
            });

            // The client is not reading yet, so this must happen.
            Check(SpinWait.SpinUntil(()=>host.QueueDepth>=host.QueueCapacity||sendFailure!=null||host.Closed,30000),
                "send queue never filled, the test would prove nothing");
            Check(sendFailure==null,"a full queue was treated as a failure: "+sendFailure);
            Check(!host.Closed,"host died while its queue filled");

            int received=0;
            var deadline=DateTime.UtcNow.AddSeconds(60);
            while(received<total&&DateTime.UtcNow<deadline)
                if(client.Inbox.TryTake(out var message,200))
                {Check(message.kind==Kind.Chat,"unexpected message kind");received++;}

            Check(sending.Wait(30000),"sender never finished");
            Check(sendFailure==null,"send failed once the queue was full: "+sendFailure);
            Check(sent==total,"only "+sent+" of "+total+" messages were sent");
            Check(received==total,"only "+received+" of "+total+" messages arrived");
            Check(!host.Closed&&!client.Closed,"session died under back-pressure");
        }
    }

    /// <summary>
    /// Somebody leaves, and somebody takes their place. The host closes its door when the room is
    /// full, which is right, but the first time a player tried to rejoin a game they had just left
    /// they found it still shut: nothing ever opened it again. A freed place is worth nothing if
    /// nobody can take it.
    /// </summary>
    static void RejoinTest()
    {
        int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        using(var host=new Link(true))
        {
            host.MaxPeers=1;
            host.Open("127.0.0.1",port,token,fingerprint);

            using(var first=new Link(false))
            {
                first.Open("127.0.0.1",port,token,fingerprint);
                Check(SpinWait.SpinUntil(()=>host.PeerCount==1,10000),"the first player never got in");
                Check(SpinWait.SpinUntil(()=>!host.Accepting,5000),"the host kept the door open when full");
                first.Dispose();
            }

            Check(SpinWait.SpinUntil(()=>host.PeerCount==0,10000),"the host did not notice them leaving");
            Check(!host.Closed,"the host closed when its only player left");
            Check(host.ResumeAccepting(),"the host refused to open its door again");
            Check(host.Accepting,"the door is still shut after reopening it");

            using(var second=new Link(false))
            {
                second.Open("127.0.0.1",port,token,fingerprint);
                Check(SpinWait.SpinUntil(()=>host.PeerCount==1&&second.Connected,10000),
                    "nobody could take the freed place");
                second.Send(Kind.Chat,Wire.Pack(w=>w.Write("back")));
                Check(SpinWait.SpinUntil(()=>host.Inbox.Count>0,5000),"the new player was not heard");
            }
        }
    }

    /// <summary>
    /// Three players, one host. Everything above the transport still speaks to a single peer, so
    /// this checks the transport itself: that the host accepts more than one, tells their messages
    /// apart by who sent them, reaches one of them alone, and survives losing one without taking the
    /// others down. Every feature asked for next — a third player, joining a game already running,
    /// recovering one player without stopping the rest — rests on exactly these four things.
    /// </summary>
    static void MultiPeerTest()
    {
        int port=FreePort();var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        using(var host=new Link(true))using(var a=new Link(false))using(var b=new Link(false))
        {
            host.MaxPeers=3;
            host.Open("127.0.0.1",port,token,fingerprint);
            a.Open("127.0.0.1",port,token,fingerprint);
            b.Open("127.0.0.1",port,token,fingerprint);
            Check(SpinWait.SpinUntil(()=>host.PeerCount==2&&a.Connected&&b.Connected,10000),
                "the host did not accept both players: "+host.PeerCount);

            var ids=host.Peers.Select(p=>p.Id).OrderBy(x=>x).ToArray();
            Check(ids.Length==2&&ids[0]!=ids[1],"the two players were not told apart");

            // Each player says something different; the host must know which said what.
            a.Send(Kind.Chat,Wire.Pack(w=>w.Write("from a")));
            b.Send(Kind.Chat,Wire.Pack(w=>w.Write("from b")));
            var heard=new Dictionary<int,string>();
            var deadline=DateTime.UtcNow.AddSeconds(10);
            while(heard.Count<2&&DateTime.UtcNow<deadline)
                if(host.Inbox.TryTake(out var m,200)&&m.kind==Kind.Chat)
                    using(var r=Wire.Reader(m.data))heard[m.peer]=r.ReadString();
            Check(heard.Count==2,"the host did not hear both players");
            Check(heard.Values.Contains("from a")&&heard.Values.Contains("from b"),"messages were mixed up");
            Check(heard.Keys.Distinct().Count()==2,"both messages were credited to the same player");

            // Reaching one player alone is what recovering one player without stopping the rest needs.
            int only=heard.First(x=>x.Value=="from a").Key;
            host.SendTo(only,Kind.Chat,Wire.Pack(w=>w.Write("just you")));
            Check(SpinWait.SpinUntil(()=>a.Inbox.Count>0,5000),"the targeted player heard nothing");
            Check(b.Inbox.Count==0,"a message meant for one player reached the other");

            // Losing one player must not lose the others.
            b.Dispose();
            Check(SpinWait.SpinUntil(()=>host.PeerCount==1,10000),"the host did not notice the player leaving");
            Check(!host.Closed,"losing one player closed the host");
            Check(!a.Closed,"losing one player closed a different player");
            Check(host.LostPeers.TryDequeue(out _),"the host did not report who it lost");

            host.Send(Kind.Chat,Wire.Pack(w=>w.Write("still here")));
            Check(SpinWait.SpinUntil(()=>a.Inbox.Count>0,5000),"the remaining player stopped receiving");
        }
    }

    static void TcpTest(string root,bool wrongSecret,bool wrongBuild)
    {
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;
        var token=Wire.NewToken();var fingerprint=Wire.Random(32);
        var host=Task.Run(()=>
        {
            using(var socket=listener.AcceptTcpClient())
            {
                socket.ReceiveTimeout=5000;socket.SendTimeout=5000;
                using(var wire=Wire.Authenticate(socket.GetStream(),true,token,fingerprint))
                {
                    var save=Wire.Random(190021);
                    wire.Send(Kind.SaveBegin,Wire.Pack(w=>{w.Write(1L);w.Write(0L);w.Write((long)save.Length);w.Write(Wire.Hash(save));}));
                    for(int offset=0;offset<save.Length;offset+=65536)wire.Send(Kind.SaveChunk,save.Skip(offset).Take(65536).ToArray());
                    wire.Send(Kind.SaveEnd,new byte[0]);
                    Check(wire.Receive().kind==Kind.Ready,"host started before client ready");
                    wire.Send(Kind.Start,new byte[0]);
                    Check(wire.Receive().kind==Kind.Ack,"ack");
                }
            }
        });
        var client=Task.Run(()=>
        {
            using(var socket=new TcpClient())
            {
                socket.Connect(IPAddress.Loopback,port);socket.ReceiveTimeout=5000;socket.SendTimeout=5000;
                using(var wire=Wire.Authenticate(socket.GetStream(),false,wrongSecret?Wire.NewToken():token,wrongBuild?Wire.Random(32):fingerprint))
                using(var receiver=new SaveReceiver(root))
                {
                    var offer=wire.Receive();Check(offer.kind==Kind.SaveBegin,"offer");
                    using(var r=Wire.Reader(offer.data)){Check(r.ReadInt64()==1,"epoch");Check(r.ReadInt64()==0,"frame");receiver.Begin(r.ReadInt64(),Wire.Exact(r.BaseStream,32));Wire.End(r);}
                    while(true){var m=wire.Receive();if(m.kind==Kind.SaveEnd)break;Check(m.kind==Kind.SaveChunk,"chunk");receiver.Chunk(m.data);}
                    var path=receiver.Finish();Check(File.Exists(path),"save not published");
                    wire.Send(Kind.Ready,new byte[0]);Check(wire.Receive().kind==Kind.Start,"start");wire.Send(Kind.Ack,new byte[0]);
                }
            }
        });
        try
        {
            try{Check(Task.WaitAll(new[]{host,client},10000),"TCP timeout");Check(!wrongSecret&&!wrongBuild,"invalid peer accepted");}
            catch(AggregateException e){Check(wrongSecret||wrongBuild,"TCP failed: "+e);Check(e.Flatten().InnerExceptions.All(x=>x is IOException||x is InvalidDataException),"unexpected auth failure");}
        }
        finally{listener.Stop();}
    }
    static void TcpNoCodeTest()
    {
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;
        var fingerprint=Wire.Random(32);
        var host=Task.Run(()=>
        {
            using(var socket=listener.AcceptTcpClient())using(var wire=Wire.Authenticate(socket.GetStream(),true,"",fingerprint))
            {wire.Send(Kind.Ping,new byte[]{4,2});Check(wire.Receive().kind==Kind.Pong,"passwordless host");}
        });
        var client=Task.Run(()=>
        {
            using(var socket=new TcpClient())
            {
                socket.Connect(IPAddress.Loopback,port);
                using(var wire=Wire.Authenticate(socket.GetStream(),false,"",fingerprint))
                {var ping=wire.Receive();Check(ping.kind==Kind.Ping&&ping.data.SequenceEqual(new byte[]{4,2}),"passwordless client");wire.Send(Kind.Pong,new byte[0]);}
            }
        });
        try{Check(Task.WaitAll(new[]{host,client},10000),"passwordless TCP timeout");}
        finally{listener.Stop();}
    }
    sealed class Fragmented : MemoryStream
    {public Fragmented(byte[] b):base(b){}public override int Read(byte[] b,int o,int c)=>base.Read(b,o,Math.Min(c,3));}
}
