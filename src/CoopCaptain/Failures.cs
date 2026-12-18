using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CoopCaptain
{
    /// <summary>
    /// Turns transport exceptions into something a player can act on. The framework text that used
    /// to reach the panel — "Attempted to read past the end of the stream." — says nothing about
    /// what happened or what to do, and is in the wrong language. The original type and message are
    /// kept for the session log through <see cref="Technical"/>.
    /// </summary>
    internal static class Failures
    {
        public static string ForUser(Exception error)
        {
            var e=error?.GetBaseException();
            switch(e)
            {
                case null:return Text.T("Erreur inconnue.","Unknown error.");
                case EndOfStreamException _:
                    return Text.T("La connexion a été coupée au milieu d'un message. L'autre joueur s'est déconnecté, "
                        +"son jeu s'est arrêté, ou le réseau a lâché pendant un transfert.",
                        "The connection was cut in the middle of a message. The other player disconnected, their game "
                        +"stopped, or the network dropped during a transfer.");
                case CryptographicException _:
                    return Text.T("Un message a été rejeté par le contrôle d'intégrité. Vérifiez que les deux joueurs "
                        +"utilisent exactement la même version du mod et les mêmes DLC.",
                        "A message failed its integrity check. Make sure both players are running exactly the same "
                        +"version of the mod and the same DLC.");
                case ObjectDisposedException _:
                    return Text.T("La connexion a été fermée.","The connection was closed.");
                case SocketException socket:return Socket(socket);
                case TimeoutException _:return e.Message;
                default:
                    if(e.Message.Length==0)return e.GetType().Name+".";
                    return e.Message;
            }
        }

        static string Socket(SocketException e)
        {
            switch(e.SocketErrorCode)
            {
                case SocketError.ConnectionRefused:
                    return Text.T("Connexion refusée. Vérifiez que l'hôte a bien ouvert le salon, que l'adresse et le "
                        +"port sont corrects, et que son pare-feu autorise le jeu.",
                        "Connection refused. Check that the host has opened their lobby, that the address and port are "
                        +"right, and that their firewall allows the game.");
                case SocketError.ConnectionReset:
                case SocketError.ConnectionAborted:
                    return Text.T("La connexion a été coupée par l'autre machine ou par le réseau.",
                        "The connection was cut by the other machine or by the network.");
                case SocketError.TimedOut:
                    return Text.T("Le délai de connexion a expiré. L'hôte est peut-être injoignable depuis Internet ; "
                        +"le relais Steam évite d'avoir à ouvrir un port.",
                        "The connection timed out. The host may not be reachable from the internet; the Steam relay "
                        +"avoids having to open a port.");
                case SocketError.HostNotFound:
                case SocketError.HostUnreachable:
                case SocketError.NetworkUnreachable:
                    return Text.T("Hôte introuvable. Vérifiez l'adresse saisie.","Host not found. Check the address you entered.");
                case SocketError.AddressNotAvailable:
                    // Windows says "the requested address is not valid in its context", which tells a
                    // player nothing. It means the listening address is not one this machine owns -
                    // almost always because the host's own address was typed into the listening box,
                    // which is the one field that must describe this machine and not the other one.
                    return Text.T("Cette machine ne possède pas l'adresse d'écoute indiquée. L'adresse d'écoute désigne "
                        +"VOTRE machine, pas celle que vous rejoignez : laissez 0.0.0.0, qui accepte toutes vos cartes réseau.",
                        "This machine does not own the listening address given. The listening address is YOUR machine, "
                        +"not the one you are joining: leave it at 0.0.0.0, which accepts all of your network adapters.");
                case SocketError.AddressAlreadyInUse:
                    return Text.T("Ce port est déjà utilisé sur cette machine. Choisissez-en un autre.",
                        "That port is already in use on this machine. Choose another one.");
                default:
                    return Text.T("Erreur réseau (","Network error (")+e.SocketErrorCode+").";
            }
        }

        /// <summary>Type and message of the original error, for the session log only.</summary>
        public static string Technical(Exception error)
        {
            var e=error?.GetBaseException();
            return e==null?"aucune exception":e.GetType().FullName+" : "+e.Message;
        }

        /// <summary>
        /// The same, followed by where it happened.
        ///
        /// A message alone names the kind of fault and not its place. "Index was out of range" can
        /// come from any of a dozen lines, and picking between them by reasoning costs a whole test
        /// session; the stack says which one in the first log.
        /// </summary>
        public static string Detailed(Exception error)
        {
            var e=error?.GetBaseException();
            if(e==null)return "aucune exception";
            var where=e.StackTrace;
            return Technical(error)+(string.IsNullOrEmpty(where)?" (pile indisponible)":Environment.NewLine+where);
        }
    }
}
