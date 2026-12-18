using System;
using System.IO;
using System.Reflection;
using BepInEx;

namespace CoopCaptain
{
    [BepInPlugin("fr.knighthd.coopfoundry.bootstrap", "CoopFoundry Bootstrap", "0.7.17")]
    public sealed class CoopCaptainBootstrap : BaseUnityPlugin
    {
        void Awake()
        {
            WarnAboutStaleCopy();
            Plugin.StartFromBootstrap(Path.GetDirectoryName(Info.Location));
        }

        /// <summary>
        /// Says, at BepInEx startup, when the game's Mods folder holds a different version of
        /// CoopCaptain.dll than the one installed here.
        ///
        /// The mod itself already checks this and shows it on the connection screen, but that check
        /// can only run in the copy that actually starts - and the copy that actually starts is the
        /// stale one, because the game's mod loader wins the race. So the newer half never gets to
        /// speak, and the player sees an old version behaving like an old version with no hint why.
        ///
        /// This runs from the half that was updated, before any of that, and writes to the BepInEx
        /// log, which is the file people send when they ask for help. It only reports; the mod site
        /// owns that folder.
        /// </summary>
        void WarnAboutStaleCopy()
        {
            try
            {
                var here = Assembly.GetExecutingAssembly().GetName().Version;
                var mods = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Captain of Industry", "Mods");
                if (!Directory.Exists(mods)) return;
                foreach (var path in Directory.GetFiles(mods, "CoopCaptain.dll", SearchOption.AllDirectories))
                {
                    // Not an installation: the archive carries these to be copied by hand, and the
                    // game never loads them.
                    if (path.IndexOf("Manual-install", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    Version other;
                    try { other = AssemblyName.GetAssemblyName(path).Version; }
                    catch { continue; }
                    if (other == here) continue;
                    Logger.LogError("CoopFoundry is installed twice, in two different versions. This folder has "
                        + here + ", and " + path + " has " + other + ". The game loads the one in Mods, so "
                        + other + " is what will run - not the version you just installed. Other players will "
                        + "refuse your connection. Update that folder through the mod site, or delete it.");
                    return;
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("CoopFoundry could not check for a second installation: " + e.Message);
            }
        }

        void OnDestroy()
        {
            Plugin.StopFromOfficialLoader();
        }
    }
}
