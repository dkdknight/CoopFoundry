using System;
using System.Security.Cryptography;
using System.Text;

namespace CoopCaptain
{
    /// <summary>
    /// Turns a server password into the session key the handshake already uses.
    ///
    /// The transport authenticates both sides with a 32-byte pre-shared key (Wire.Token) and an
    /// empty key means "no code". A password is therefore just a human way of writing that key: both
    /// sides hash it the same way and the existing handshake does the rest, refusing anyone whose key
    /// differs before a single game message is exchanged.
    ///
    /// The client's panel (Plugin.Open) passes ToToken of its password field, for joining and for
    /// hosting alike; the server passes ToToken of server.cfg's password.
    /// </summary>
    internal static class ServerPassword
    {
        public static string ToToken(string password)
        {
            if(string.IsNullOrEmpty(password))return "";
            using(var sha=SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes("CoopFoundry/server-password/1:"+password)));
        }
    }
}
