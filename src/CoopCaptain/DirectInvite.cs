using System;
using System.IO;
using System.Text;

namespace CoopCaptain
{
    public sealed class DirectInvite
    {
        public string Host { get; private set; }
        public int Port { get; private set; }
        public string Token { get; private set; }
        DirectInvite() { }

        public static string Create(string host,int port,string token)
        {
            Validate(host,port,token);
            var data=Wire.Pack(w=>{w.Write(host.Trim());w.Write(port);w.Write(token.Trim());});
            return "CC2-"+Convert.ToBase64String(data).TrimEnd('=').Replace('+','-').Replace('/','_');
        }
        public static DirectInvite Parse(string text)
        {
            if(text==null||!text.StartsWith("CC2-",StringComparison.Ordinal)||text.Length>600)
                throw new InvalidDataException(Text.T("Code d'invitation CoopCaptain invalide.","Invalid CoopFoundry invitation code."));
            var encoded=text.Substring(4).Replace('-','+').Replace('_','/');
            encoded=encoded.PadRight((encoded.Length+3)/4*4,'=');
            byte[] bytes;try{bytes=Convert.FromBase64String(encoded);}catch(FormatException){throw new InvalidDataException(Text.T("Code d'invitation CoopCaptain invalide.","Invalid CoopFoundry invitation code."));}
            using(var r=Wire.Reader(bytes))
            {
                var invite=new DirectInvite{Host=r.ReadString(),Port=r.ReadInt32(),Token=r.ReadString()};
                Wire.End(r);Validate(invite.Host,invite.Port,invite.Token);return invite;
            }
        }
        static void Validate(string host,int port,string token)
        {
            if(string.IsNullOrWhiteSpace(host)||host.Trim().Length>253||host.IndexOfAny(new[]{'\r','\n','\0'})>=0)
                throw new InvalidDataException(Text.T("Adresse d'hôte invalide.","Invalid host address."));
            if(port<1024||port>65535)throw new InvalidDataException(Text.T("Port invalide.","Invalid port."));
            Wire.Token(token);
        }
    }
}
