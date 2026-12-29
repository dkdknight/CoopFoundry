using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CoopCaptain
{
    public enum Kind : byte { SaveBegin=1, SaveChunk, SaveEnd, Ready, Start, Commands, Frame, Ack, Resync, Ping, Pong, Goodbye, Chat, DiagnosticRequest, VehicleTableRequest, VehicleTable, Marker, Sidecar, Cursor }

    // No type names, object deserializers or filenames are accepted by this transport.
    public sealed class Wire : IDisposable
    {
        public const int MaxFrame = 2 * 1024 * 1024;

        /// <summary>
        /// The most commands one network frame may carry, and the most bytes of them.
        ///
        /// One player action can produce one command per entity it touches: dragging across a row
        /// of buildings to toggle construction priority produces one per building. A hundred and
        /// twenty-eight of those is an ordinary drag, so these bounds exist to keep a frame inside
        /// <see cref="MaxFrame"/>, not to limit what a player may do. Anything over them waits for
        /// the next frame, a tenth of a second later.
        ///
        /// Every other limit on commands in the mod is set from these two, because the sender and
        /// the reader must agree: a frame the sender is willing to build and the reader refuses is
        /// a session that ends for no reason.
        /// </summary>
        public const int MaxCommandsPerFrame = 4096;
        public const int MaxCommandBytesPerFrame = 768 * 1024;

        /// <summary>
        /// How many actions may wait to be sent. It must hold at least a full frame's worth, or a
        /// frame that large could never be assembled in the first place.
        /// </summary>
        public const int MaxPendingCommands = 16384;

        /// <summary>
        /// How many frames a player may have waiting to be played. Someone catching up is sent
        /// everything they missed at once, so this has to hold a good stretch of play — ten frames a
        /// second means this is several minutes of it — while still being a bound.
        /// </summary>
        public const int MaxBufferedFrames = 4096;
        /// <summary>
        /// Largest save block accepted. Must not exceed <see cref="MaxFrame"/>, and is deliberately
        /// kept at or below what the Steam transport will put in a single message, so that a block
        /// travels whole even if the transport were ever to stop splitting oversized writes.
        /// </summary>
        public const int MaxSaveChunk = 256 * 1024;
        public const long MaxSave = 512L * 1024 * 1024;
        public const int Protocol = 20;
        readonly Stream stream;
        readonly byte[] sendEncryptionKey, receiveEncryptionKey, sendAuthenticationKey, receiveAuthenticationKey;
        readonly object writeLock = new object();
        long sent, received;
        public long BytesSent { get; private set; }
        public long BytesReceived { get; private set; }
        public Wire(Stream stream, byte[] sendKey, byte[] receiveKey)
        {
            this.stream=stream;
            sendEncryptionKey=Mac(sendKey,Encoding.ASCII.GetBytes("encryption"));
            receiveEncryptionKey=Mac(receiveKey,Encoding.ASCII.GetBytes("encryption"));
            sendAuthenticationKey=Mac(sendKey,Encoding.ASCII.GetBytes("authentication"));
            receiveAuthenticationKey=Mac(receiveKey,Encoding.ASCII.GetBytes("authentication"));
        }

        public static byte[] Random(int size) { var b=new byte[size]; using(var r=RandomNumberGenerator.Create()) r.GetBytes(b); return b; }
        public static string NewToken() => Convert.ToBase64String(Random(32));
        public static byte[] Token(string text)
        {
            var b=Convert.FromBase64String(text.Trim());
            if(b.Length!=32) throw new InvalidDataException(Text.T("Le code de session doit contenir 32 octets.","A session key must be 32 bytes."));
            return b;
        }
        public static byte[] Hash(byte[] b) { using(var s=SHA256.Create()) return s.ComputeHash(b); }
        public static byte[] Mac(byte[] key, byte[] b) { using(var s=new HMACSHA256(key)) return s.ComputeHash(b); }
        public static bool Equal(byte[] a, byte[] b)
        { if(a.Length!=b.Length)return false; int x=0; for(int i=0;i<a.Length;i++)x|=a[i]^b[i]; return x==0; }
        public static byte[] Pack(Action<BinaryWriter> write)
        { using(var m=new MemoryStream()) { using(var w=new BinaryWriter(m,Encoding.UTF8,true))write(w); return m.ToArray(); } }
        public static BinaryReader Reader(byte[] b) => new BinaryReader(new MemoryStream(b,false),Encoding.UTF8);
        public static void End(BinaryReader r) { if(r.BaseStream.Position!=r.BaseStream.Length)throw new InvalidDataException(Text.T("Données superflues.","Unexpected extra data.")); }
        public static byte[] Exact(Stream s,int n)
        {
            if(n<0||n>MaxFrame)throw new InvalidDataException(Text.T("Taille de message invalide.","Invalid message size."));
            var b=new byte[n]; int p=0; while(p<n) { int k=s.Read(b,p,n-p); if(k==0)throw new EndOfStreamException($"Message incomplet : {p} octet(s) reçu(s) sur {n} attendu(s)."); p+=k; } return b;
        }
        static byte[] Join(params byte[][] items)
        { using(var m=new MemoryStream()) { foreach(var b in items)m.Write(b,0,b.Length); return m.ToArray(); } }

        public static Wire Authenticate(Stream s,bool host,string token,byte[] fingerprint)
        {
            if(fingerprint.Length!=32)throw new ArgumentException("Fingerprint");
            var secret=ExchangeSecret(s,host,token);
            var own=Random(32);
            byte[] challenge, client;
            if(host) { challenge=own; s.Write(challenge,0,32); client=Exact(s,32); }
            else { challenge=Exact(s,32); client=own; s.Write(client,0,32); }
            var transcript=Join(Encoding.ASCII.GetBytes("CoopCaptain/"+Protocol),challenge,client,fingerprint);
            var proof=Mac(secret,Join(transcript,new[]{(byte)(host?1:2)}));
            s.Write(fingerprint,0,32); s.Write(proof,0,32); s.Flush();
            var remoteFingerprint=Exact(s,32); var remoteProof=Exact(s,32);
            if(!Equal(fingerprint,remoteFingerprint)||!Equal(remoteProof,Mac(secret,Join(transcript,new[]{(byte)(host?2:1)}))))
                // Named precisely, because this is the one refusal a player can actually act on, and
                // the game mods are the part people forget: CoopFoundry can be identical on both
                // sides while the island still cannot be shared.
                throw new InvalidDataException(Text.T(
                    "Authentification échouée, ou les deux jeux ne sont pas équipés à l'identique. Vérifiez, dans cet ordre : "
                    +"la même version de CoopFoundry, les mêmes mods de jeu (dossier Mods), les mêmes DLC.",
                    "Authentication failed, or the two games are not equipped identically. Check, in this order: "
                    +"the same CoopFoundry version, the same game mods (the Mods folder), the same DLCs."));
            var h=Mac(secret,Join(transcript,Encoding.ASCII.GetBytes("host")));
            var c=Mac(secret,Join(transcript,Encoding.ASCII.GetBytes("client")));
            return new Wire(s,host?h:c,host?c:h);
        }
        static byte[] ExchangeSecret(Stream stream,bool host,string token)
        {
            bool supplied=!string.IsNullOrWhiteSpace(token);
            if(host)
            {
                if(supplied){stream.WriteByte(1);return Token(token);}
                stream.WriteByte(0);
                using(var rsa=new RSACryptoServiceProvider(2048))
                {
                    rsa.PersistKeyInCsp=false;
                    WriteBlob(stream,rsa.ExportCspBlob(false));stream.Flush();
                    var encrypted=ReadBlob(stream,512);
                    try{return rsa.Decrypt(encrypted,true);}
                    catch(CryptographicException){throw new InvalidDataException(Text.T("Échange de clé IP invalide.","Invalid IP key exchange."));}
                }
            }
            int mode=stream.ReadByte();if(mode<0)throw new EndOfStreamException();
            if(mode==1)
            {
                if(!supplied)throw new InvalidDataException(Text.T("Cette session nécessite une invitation Steam.","This session needs a Steam invitation."));
                return Token(token);
            }
            if(mode!=0)throw new InvalidDataException(Text.T("Mode d'authentification inconnu.","Unknown authentication mode."));
            var publicKey=ReadBlob(stream,4096);var secret=Random(32);
            using(var rsa=new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp=false;
                try{rsa.ImportCspBlob(publicKey);WriteBlob(stream,rsa.Encrypt(secret,true));stream.Flush();return secret;}
                catch(CryptographicException){throw new InvalidDataException(Text.T("Échange de clé IP invalide.","Invalid IP key exchange."));}
            }
        }
        static void WriteBlob(Stream stream,byte[] data)
        {
            var size=BitConverter.GetBytes(data.Length);stream.Write(size,0,size.Length);stream.Write(data,0,data.Length);
        }
        static byte[] ReadBlob(Stream stream,int max)
        {
            int size=BitConverter.ToInt32(Exact(stream,4),0);
            if(size<=0||size>max)throw new InvalidDataException(Text.T("Échange de clé hors limite.","Key exchange outside the allowed size."));
            return Exact(stream,size);
        }
        public void Send(Kind kind,byte[] payload)
        {
            if(payload.Length>MaxFrame-64)throw new InvalidDataException(Text.T("Message trop grand.","Message too large."));
            lock(writeLock)
            {
                var plain=Pack(w=>{w.Write(++sent);w.Write((byte)kind);w.Write(payload);});
                var iv=Random(16);var cipher=Crypt(plain,sendEncryptionKey,iv,true);var body=Join(iv,cipher);
                if(body.Length>MaxFrame)throw new InvalidDataException(Text.T("Message chiffré trop grand.","Encrypted message too large."));
                var length=BitConverter.GetBytes(body.Length);var mac=Mac(sendAuthenticationKey,body);
                var packet=new byte[4+body.Length+mac.Length];
                Buffer.BlockCopy(length,0,packet,0,4);
                Buffer.BlockCopy(body,0,packet,4,body.Length);
                Buffer.BlockCopy(mac,0,packet,4+body.Length,mac.Length);
                stream.Write(packet,0,packet.Length);stream.Flush();
                BytesSent+=packet.Length;
            }
        }
        public (Kind kind,byte[] data) Receive()
        {
            int n=BitConverter.ToInt32(Exact(stream,4),0);
            if(n<32||n>MaxFrame)throw new InvalidDataException(Text.T("Longueur invalide.","Invalid length."));
            var body=Exact(stream,n);var mac=Exact(stream,32);
            if(!Equal(mac,Mac(receiveAuthenticationKey,body)))throw new InvalidDataException(Text.T("Signature réseau invalide.","Invalid network signature."));
            byte[] plain;
            try { plain=Crypt(body.Skip(16).ToArray(),receiveEncryptionKey,body.Take(16).ToArray(),false); }
            catch(CryptographicException) { throw new InvalidDataException(Text.T("Message chiffré invalide.","Invalid encrypted message.")); }
            BytesReceived+=4+body.Length+mac.Length;
            using(var r=Reader(plain))
            {
                if(r.ReadInt64()!=++received)throw new InvalidDataException(Text.T("Séquence réseau invalide.","Invalid network sequence."));
                var k=(Kind)r.ReadByte();if(!Enum.IsDefined(typeof(Kind),k))throw new InvalidDataException(Text.T("Type de message invalide.","Invalid message type."));
                return(k,r.ReadBytes(checked((int)(r.BaseStream.Length-r.BaseStream.Position))));
            }
        }
        static byte[] Crypt(byte[] input,byte[] key,byte[] iv,bool encrypt)
        {
            using(var aes=Aes.Create())
            {
                aes.KeySize=256;aes.Mode=CipherMode.CBC;aes.Padding=PaddingMode.PKCS7;aes.Key=key;aes.IV=iv;
                using(var transform=encrypt?aes.CreateEncryptor():aes.CreateDecryptor())
                    return transform.TransformFinalBlock(input,0,input.Length);
            }
        }
        public void Dispose() => stream.Dispose();
    }

    public sealed class SaveReceiver : IDisposable
    {
        readonly string root;
        FileStream file;
        string temporary;
        byte[] hash;
        long expected, count;
        public bool Active => file!=null;
        public long Received => count;
        public long Expected => expected;
        public SaveReceiver(string root) { this.root=Path.GetFullPath(root);Directory.CreateDirectory(this.root); }
        public void Begin(long size,byte[] sha)
        {
            if(Active||size<33||size>Wire.MaxSave||sha.Length!=32)throw new InvalidDataException(Text.T("Sauvegarde invalide.","Invalid save."));
            expected=size;count=0;hash=sha;
            temporary=Path.Combine(root,"received-"+Guid.NewGuid().ToString("N")+".part");
            file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        }
        public void Chunk(byte[] b)
        {
            // Bounded so that a peer cannot make the receiver accept an arbitrarily large block, and
            // kept in step with the size the sender actually uses.
            if(!Active||b.Length==0||b.Length>Wire.MaxSaveChunk||count+b.Length>expected)throw new InvalidDataException(Text.T("Bloc de sauvegarde invalide.","Invalid save block."));
            file.Write(b,0,b.Length);count+=b.Length;
        }
        public string Finish()
        {
            if(!Active||count!=expected)throw new InvalidDataException(Text.T("Sauvegarde incomplète.","Incomplete save."));
            file.Flush(true);file.Dispose();file=null;
            byte[] actual;using(var s=File.OpenRead(temporary))using(var h=SHA256.Create())actual=h.ComputeHash(s);
            if(!Wire.Equal(actual,hash)) { Dispose();throw new InvalidDataException(Text.T("SHA-256 de sauvegarde incorrect.","The save's SHA-256 does not match.")); }
            var path=Path.ChangeExtension(temporary,"save");File.Move(temporary,path);temporary=null;return path;
        }
        public void Dispose()
        { file?.Dispose();file=null;if(temporary!=null&&File.Exists(temporary))File.Delete(temporary);temporary=null; }
    }
}
