using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CoopCaptain
{
    /// <summary>
    /// The dedicated server's stand-in for the BepInEx plugin (src/CoopCaptain/Plugin.cs, which is
    /// NOT compiled into the server: it is all Unity menus and Harmony hooks on Unity scenes).
    ///
    /// Session.cs and GameBridge.cs reach the plugin through exactly these members, so the server
    /// provides them with the same names and meanings. If those files start using another Plugin
    /// member, the server build fails to compile - which is the intended alarm.
    /// </summary>
    internal sealed class Plugin
    {
        public static Plugin Instance { get; private set; }
        /// <summary>A second game instance on the same PC; never the case for the server.</summary>
        internal static bool IsSecondaryInstance=>false;
        internal static string GameRoot { get; private set; }

        internal Session Session;
        /// <summary>Set to ask for a synchronised autosave on the next frame (see Session.SceneUpdate).</summary>
        internal bool AutosaveRequested{get;set;}
        internal bool PerformingSynchronisedSave{get;set;}
        internal bool GameAutosaveSuppressed{get;set;}

        readonly string modsDirectory;

        public Plugin(string gameRoot,string modsDirectory)
        {
            GameRoot=gameRoot;this.modsDirectory=modsDirectory;Instance=this;
        }

        /// <summary>
        /// What every player must have in common, as one hash.
        ///
        /// KEEP IDENTICAL TO Plugin.ComputeFingerprint in src/CoopCaptain/Plugin.cs. The handshake
        /// refuses any player whose hash differs, so a change made there and not here locks every
        /// player out of every dedicated server - loudly, at least ("refused: different equipment").
        ///
        /// typeof(Plugin).Assembly is this server's assembly here; it is compiled with the mod's own
        /// AssemblyInfo.cs, so it carries the same version as CoopCaptain.dll, which is all the hash
        /// takes from it.
        /// </summary>
        internal byte[] ComputeFingerprint()
        {
            using(var data=new MemoryStream())using(var writer=new BinaryWriter(data,Encoding.UTF8,true))
            using(var sha=SHA256.Create())
            {
                writer.Write("CoopFoundry/9/content-not-location");
                writer.Write("coopfoundry");
                writer.Write(typeof(Plugin).Assembly.GetName().Version.ToString());
                HashTree(writer,sha,Path.Combine(GameRoot,"BepInEx","plugins"),"bepinex-plugins",
                    name=>name=="CoopCaptain.dll"||name=="CoopCaptain.Bootstrap.dll");
                if(modsDirectory==null||!Directory.Exists(modsDirectory))writer.Write("game-mods/unreadable");
                else HashTree(writer,sha,modsDirectory,"game-mods",null,"CoopFoundry");
                HashTree(writer,sha,Path.Combine(GameRoot,"DLCs"),"dlcs",null);
                writer.Flush();return Wire.Hash(data.ToArray());
            }
        }

        /// <summary>Same as Plugin.HashTree in src/CoopCaptain/Plugin.cs.</summary>
        static void HashTree(BinaryWriter writer,SHA256 sha,string folder,string label,
            Func<string,bool> skipFile,string skipFolder=null)
        {
            writer.Write(label);
            if(!Directory.Exists(folder)){writer.Write(0);return;}
            var root=Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            var files=new List<string>();
            foreach(var path in Directory.GetFiles(folder,"*.dll",SearchOption.AllDirectories))
            {
                var relative=Path.GetFullPath(path).Substring(root.Length).Replace(Path.DirectorySeparatorChar,'/');
                if(skipFolder!=null&&relative.StartsWith(skipFolder+"/",StringComparison.OrdinalIgnoreCase))continue;
                if(skipFile!=null&&skipFile(Path.GetFileName(relative)))continue;
                files.Add(relative);
            }
            files.Sort(StringComparer.Ordinal);
            writer.Write(files.Count);
            foreach(var relative in files)
            {
                writer.Write(relative);
                using(var f=File.OpenRead(Path.Combine(folder,relative.Replace('/',Path.DirectorySeparatorChar))))
                    writer.Write(sha.ComputeHash(f));
            }
        }

        /// <summary>What the fingerprint covers, in words, for the server log.</summary>
        internal string DescribeEquipment()
        {
            var parts=new List<string>{"CoopFoundry "+typeof(Plugin).Assembly.GetName().Version};
            parts.Add("greffons BepInEx : "+Names(Path.Combine(GameRoot,"BepInEx","plugins"),n=>n=="CoopCaptain.dll"||n=="CoopCaptain.Bootstrap.dll",null));
            parts.Add("mods : "+(modsDirectory==null?"dossier illisible":Names(modsDirectory,null,"CoopFoundry")));
            parts.Add("DLC : "+Names(Path.Combine(GameRoot,"DLCs"),null,null));
            return string.Join(" | ",parts.ToArray());
        }

        static string Names(string folder,Func<string,bool> skipFile,string skipFolder)
        {
            if(!Directory.Exists(folder))return "aucun";
            var names=new List<string>();
            var root=Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            foreach(var path in Directory.GetFiles(folder,"*.dll",SearchOption.AllDirectories))
            {
                var relative=Path.GetFullPath(path).Substring(root.Length).Replace(Path.DirectorySeparatorChar,'/');
                if(skipFolder!=null&&relative.StartsWith(skipFolder+"/",StringComparison.OrdinalIgnoreCase))continue;
                var name=Path.GetFileName(relative);
                if(skipFile!=null&&skipFile(name))continue;
                if(!names.Contains(name))names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            return names.Count==0?"aucun":string.Join(", ",names.ToArray());
        }
    }

    /// <summary>What Session needs from "the game's main menu" on the server: a way to open an island.</summary>
    internal interface IServerGameLoader
    {
        void LoadGame(string absoluteSavePath);
    }
}
