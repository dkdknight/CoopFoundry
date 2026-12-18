using System;
using System.IO;
using System.Linq;

namespace CoopCaptain
{
    /// <summary>
    /// An unattended host: a copy of the game that opens an island, waits for players and arbitrates
    /// for them, with nobody sitting at it.
    ///
    /// This is the mod's half of a dedicated server, and it is the half that can be written with any
    /// confidence. The other half is whether the game itself will run without drawing anything —
    /// its simulation is started by a Unity scene that loads assets and shows a loading screen, so
    /// that is a question to be answered by launching it, not by reading it. If it will, these same
    /// options make it a true headless server; if it will not, they still give a machine that hosts
    /// without anyone playing on it, which is most of what a dedicated server is for.
    ///
    ///   --coop-dedicated                 open a lobby on startup and never stop
    ///   --coop-save=NAME                 which island to host (otherwise the most recent)
    ///   --coop-port=28080                which port to listen on
    ///   --coop-bind=0.0.0.0              which address to listen on
    ///   --coop-players=4                 how many may join, host included
    ///   --coop-closed                    refuse players once the game has started
    /// </summary>
    internal static class Dedicated
    {
        static string Arg(string name)
        {
            var prefix="--coop-"+name+"=";
            return Environment.GetCommandLineArgs()
                .FirstOrDefault(x=>x.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                ?.Substring(prefix.Length).Trim('"');
        }

        static bool Flag(string name)
            =>Environment.GetCommandLineArgs().Any(x=>string.Equals(x,"--coop-"+name,StringComparison.OrdinalIgnoreCase));

        public static bool Enabled=>Flag("dedicated");
        /// <summary>
        /// Whether players may arrive, and come back, once the game is under way. A dedicated server
        /// is left running for exactly that, so it is allowed unless the operator forbids it with
        /// --coop-closed.
        /// </summary>
        public static bool JoinInProgress=>!Flag("closed");
        public static string Save=>Arg("save");
        public static string Bind=>Arg("bind")??"0.0.0.0";

        public static int Port
        {
            get
            {
                int value;
                return int.TryParse(Arg("port"),out value)&&value>=1024&&value<=65535?value:28080;
            }
        }

        public static int Players
        {
            get
            {
                int value;
                return int.TryParse(Arg("players"),out value)&&value>=2&&value<=8?value:2;
            }
        }

        /// <summary>The island this server should open, or null when there is nothing to open.</summary>
        public static string ResolveSave(string[] available,Action<string> log)
        {
            if(available==null||available.Length==0)
            {
                log("Serveur dédié : aucune sauvegarde trouvée ; rien à héberger.");
                return null;
            }
            var wanted=Save;
            if(string.IsNullOrWhiteSpace(wanted))
            {
                // The list arrives newest first, which is almost always the one meant.
                log("Serveur dédié : aucune sauvegarde précisée, la plus récente est utilisée — "
                    +Path.GetFileName(available[0]));
                return available[0];
            }
            var match=available.FirstOrDefault(x=>
                string.Equals(Path.GetFileNameWithoutExtension(x),wanted,StringComparison.OrdinalIgnoreCase))
                ??available.FirstOrDefault(x=>
                    Path.GetFileNameWithoutExtension(x).IndexOf(wanted,StringComparison.OrdinalIgnoreCase)>=0);
            if(match==null)
            {
                log($"Serveur dédié : sauvegarde « {wanted} » introuvable parmi {available.Length} ; "
                    +"le serveur ne démarre pas. Sauvegardes disponibles : "
                    +string.Join(", ",available.Take(10).Select(Path.GetFileNameWithoutExtension).ToArray()));
                return null;
            }
            log("Serveur dédié : sauvegarde retenue — "+Path.GetFileName(match));
            return match;
        }

        public static string Describe()
            =>$"dédié={Enabled} adresse={Bind}:{Port} joueurs={Players} "
             +$"rejoindre-en-cours={JoinInProgress} sauvegarde={Save??"la plus récente"}";
    }
}
