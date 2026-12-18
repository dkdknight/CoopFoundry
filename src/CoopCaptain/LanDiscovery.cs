using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace CoopCaptain
{
    public sealed class LanHost
    {
        public string Address { get; internal set; }
        public int Port { get; internal set; }
        /// <summary>What the host says about itself; null for a host too old to say.</summary>
        internal ServerListing Info { get; set; }
        public override string ToString()=>Address+":"+Port;
    }

    /// <summary>
    /// Answers "who is there?" on the host's port, over UDP: by broadcast on the local network, and
    /// directly from anywhere for a player who knows the address (a favourite server). The answer
    /// carries the host's description - name, players, speed, password, mods - so a player sees
    /// what a server is before joining it, without Steam and without any web site.
    ///
    /// A request is padded to at least the size of any answer, so that this port cannot be used to
    /// bounce a larger flood of traffic at somebody else.
    /// </summary>
    public sealed class LanDiscoveryHost : IDisposable
    {
        static readonly byte[] Request=Encoding.ASCII.GetBytes("COOPCAPTAIN-DISCOVER-2");
        static readonly byte[] Response=Encoding.ASCII.GetBytes("COOPCAPTAIN-HOST-2");
        static readonly byte[] StatusRequest=Encoding.ASCII.GetBytes("COOPFOUNDRY-STATUS-1");
        static readonly byte[] StatusResponse=Encoding.ASCII.GetBytes("COOPFOUNDRY-INFO-1");
        internal const int StatusPacket=1200;

        /// <summary>The host's description, set by whoever hosts (the game panel or the dedicated server).</summary>
        internal static Func<ServerListing> Describe;

        readonly UdpClient udp;
        volatile bool stopped;
        public LanDiscoveryHost(int port,ConcurrentQueue<string> notices)
        {
            try
            {
                udp=new UdpClient(new IPEndPoint(IPAddress.Any,port));
                udp.EnableBroadcast=true;
                Task.Run(()=>Run(port));
            }
            catch(Exception e){notices.Enqueue("Découverte LAN indisponible : "+e.GetBaseException().Message);}
        }
        async Task Run(int tcpPort)
        {
            if(udp==null)return;
            while(!stopped)
            {
                try
                {
                    var message=await udp.ReceiveAsync();
                    var reply=Answer(message.Buffer,tcpPort);
                    if(reply!=null)await udp.SendAsync(reply,reply.Length,message.RemoteEndPoint);
                }
                catch(ObjectDisposedException){return;}
                catch(SocketException){if(stopped)return;}
                catch(Exception){}
            }
        }

        internal static byte[] Answer(byte[] buffer,int tcpPort)
        {
            if(buffer.Length==Request.Length+16&&buffer.Take(Request.Length).SequenceEqual(Request))
            {
                var reply=new byte[Response.Length+16+4];Buffer.BlockCopy(Response,0,reply,0,Response.Length);
                Buffer.BlockCopy(buffer,Request.Length,reply,Response.Length,16);
                Buffer.BlockCopy(BitConverter.GetBytes(tcpPort),0,reply,Response.Length+16,4);
                return reply;
            }
            if(buffer.Length==StatusPacket&&buffer.Take(StatusRequest.Length).SequenceEqual(StatusRequest))
            {
                ServerListing info=null;
                try{info=Describe?.Invoke();}catch{}
                var text=Encoding.UTF8.GetBytes(Encode(info,tcpPort));
                var reply=new byte[StatusResponse.Length+16+text.Length];
                if(reply.Length>StatusPacket)return null;
                Buffer.BlockCopy(StatusResponse,0,reply,0,StatusResponse.Length);
                Buffer.BlockCopy(buffer,StatusRequest.Length,reply,StatusResponse.Length,16);
                Buffer.BlockCopy(text,0,reply,StatusResponse.Length+16,text.Length);
                return reply;
            }
            return null;
        }

        /// <summary>key=value lines; the address is left out, the player takes it from where the answer came.</summary>
        static string Encode(ServerListing info,int tcpPort)
        {
            info=info??new ServerListing{Name="",Protocol=Wire.Protocol};
            var data=info.ToData();
            data["cf_port"]=tcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            data.Remove("cf_address");
            return string.Join("\n",data.Select(p=>p.Key+"="+p.Value.Replace("\n"," ")).ToArray());
        }

        internal static ServerListing Decode(byte[] reply,int offset,string address)
        {
            var data=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var line in Encoding.UTF8.GetString(reply,offset,reply.Length-offset).Split('\n'))
            {
                var equal=line.IndexOf('=');
                if(equal>0)data[line.Substring(0,equal)]=line.Substring(equal+1);
            }
            data["cf_address"]=address;
            return ServerListing.FromData(k=>data.TryGetValue(k,out var v)?v:"");
        }

        public void Dispose(){stopped=true;udp?.Close();}

        /// <summary>The local network, by broadcast, on one port.</summary>
        public static Task<LanHost[]> ScanAsync(int port,int timeoutMs=1300)
        {
            if(port<1024||port>65535)throw new ArgumentOutOfRangeException(nameof(port));
            return Task.Run(()=>Ask(new[]{new IPEndPoint(IPAddress.Broadcast,port),new IPEndPoint(IPAddress.Loopback,port)},timeoutMs));
        }

        /// <summary>Known servers, asked directly by address - over the Internet as well as at home.</summary>
        public static Task<LanHost[]> QueryAsync(IEnumerable<string> servers,int timeoutMs=1500)
        {
            var list=servers.ToArray();
            return Task.Run(()=>
            {
                var targets=new List<IPEndPoint>();
                foreach(var server in list)
                {
                    if(!TryParseServer(server,out var host,out var port))continue;
                    try
                    {
                        var address=Dns.GetHostAddresses(host).FirstOrDefault(a=>a.AddressFamily==AddressFamily.InterNetwork);
                        if(address!=null)targets.Add(new IPEndPoint(address,port));
                    }
                    catch{}
                }
                return targets.Count==0?Array.Empty<LanHost>():Ask(targets,timeoutMs);
            });
        }

        /// <summary>"host:port", where host is an IPv4 address or a host name.</summary>
        public static bool TryParseServer(string text,out string host,out int port)
        {
            host=null;port=0;
            if(string.IsNullOrWhiteSpace(text))return false;
            var colon=text.LastIndexOf(':');
            if(colon<=0||!int.TryParse(text.Substring(colon+1),out port)||port<1024||port>65535)return false;
            host=text.Substring(0,colon).Trim();
            return ServerListing.ValidAddress(host);
        }

        static LanHost[] Ask(IList<IPEndPoint> targets,int timeoutMs)
        {
            var nonce=Wire.Random(16);
            var request=new byte[Request.Length+nonce.Length];
            Buffer.BlockCopy(Request,0,request,0,Request.Length);Buffer.BlockCopy(nonce,0,request,Request.Length,nonce.Length);
            var status=new byte[StatusPacket];
            Buffer.BlockCopy(StatusRequest,0,status,0,StatusRequest.Length);Buffer.BlockCopy(nonce,0,status,StatusRequest.Length,nonce.Length);
            using(var client=new UdpClient(0))
            {
                client.EnableBroadcast=true;client.Client.ReceiveTimeout=150;
                foreach(var target in targets)
                {
                    try{client.Send(status,status.Length,target);}catch(SocketException){}
                    try{client.Send(request,request.Length,target);}catch(SocketException){}
                }
                var result=new Dictionary<string,LanHost>(StringComparer.OrdinalIgnoreCase);
                var until=DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while(DateTime.UtcNow<until)
                {
                    try
                    {
                        IPEndPoint sender=null;var reply=client.Receive(ref sender);
                        var address=sender.Address.ToString();
                        if(reply.Length>StatusResponse.Length+16&&reply.Take(StatusResponse.Length).SequenceEqual(StatusResponse)
                            &&reply.Skip(StatusResponse.Length).Take(16).SequenceEqual(nonce))
                        {
                            var info=Decode(reply,StatusResponse.Length+16,address);
                            if(info==null)continue;
                            var host=new LanHost{Address=address,Port=info.Port,Info=info};result[host.ToString()]=host;
                            continue;
                        }
                        if(reply.Length!=Response.Length+20||!reply.Take(Response.Length).SequenceEqual(Response))continue;
                        if(!reply.Skip(Response.Length).Take(16).SequenceEqual(nonce))continue;
                        int tcpPort=BitConverter.ToInt32(reply,Response.Length+16);if(tcpPort<1024||tcpPort>65535)continue;
                        var plain=new LanHost{Address=address,Port=tcpPort};
                        if(!result.ContainsKey(plain.ToString()))result[plain.ToString()]=plain;
                    }
                    catch(SocketException e)when(e.SocketErrorCode==SocketError.TimedOut){}
                    catch(SocketException){} // ICMP "port unreachable" from a server that is off
                }
                return result.Values.OrderBy(x=>x.Address,StringComparer.Ordinal).ToArray();
            }
        }
    }
}
