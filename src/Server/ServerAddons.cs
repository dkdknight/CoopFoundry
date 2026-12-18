using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace CoopCaptain
{
    /// <summary>
    /// Two things the game process normally provides and the server must provide itself.
    ///
    /// 1. A Unity log. Mods call UnityEngine.Debug.Log; without the Unity engine that ends in an
    ///    internal call that does not exist ("ECall methods must be packaged into a system module"
    ///    on .NET, MissingMethodException on Mono) and the mod fails to load - Cheat++ did exactly
    ///    that. UnityEngine.Debug routes everything through a replaceable ILogHandler, so the server
    ///    installs one that writes to its own log. UnityEngine.Time gets a stand-in clock
    ///    (UnityStubs). Other Unity APIs (assets, scenes, input...) are NOT emulated: a mod that
    ///    needs them in its simulation code cannot run on the server.
    ///
    /// 2. The BepInEx plugins that change the simulation (CoopAddons). They are part of the
    ///    compatibility fingerprint, so every player has them, and they act through Harmony patches
    ///    applied with PatchAll on their own assembly. The server applies the same patches without
    ///    BepInEx: it never creates the plugin object (a Unity MonoBehaviour), it only runs
    ///    PatchAll, then gives each plugin what its Awake/Update would have set (see Configure).
    /// </summary>
    internal static class ServerAddons
    {
        sealed class LogHandler:UnityEngine.ILogHandler
        {
            readonly Action<string> log;
            public LogHandler(Action<string> log){this.log=log;}
            public void LogFormat(UnityEngine.LogType logType,UnityEngine.Object context,string format,params object[] args)
            {
                string text;
                try{text=args==null||args.Length==0?format:string.Format(format,args);}catch{text=format;}
                log("[unity "+logType+"] "+text);
            }
            public void LogException(Exception exception,UnityEngine.Object context)=>log("[unity exception] "+exception);
        }

        public static void InstallUnityLog(Action<string> log)
        {
            try{UnityEngine.Debug.unityLogger.logHandler=new LogHandler(log);log("Journal Unity redirigé vers le journal du serveur.");}
            catch(Exception e){log("Journal Unity non redirigé ("+e.GetType().Name+" : "+e.Message+") ; un mod qui écrit dans le journal Unity échouera.");}
        }

        /// <summary>Applies every BepInEx plugin's Harmony patches, except CoopFoundry's own files.</summary>
        public static List<string> ApplyBepInExPlugins(string gameRoot,Action<string> log)
        {
            var applied=new List<string>();
            var folder=Path.Combine(gameRoot,"BepInEx","plugins");
            if(!Directory.Exists(folder)){log("Aucun greffon BepInEx (dossier absent).");return applied;}
            var core=Path.Combine(gameRoot,"BepInEx","core");
            AppDomain.CurrentDomain.AssemblyResolve+=(s,e)=>
            {
                var name=new AssemblyName(e.Name).Name;
                if(name=="0Harmony")return typeof(Harmony).Assembly; // one Harmony for everyone, as in the game
                var candidate=Path.Combine(core,name+".dll");
                return File.Exists(candidate)?Assembly.LoadFrom(candidate):null;
            };
            foreach(var path in Directory.GetFiles(folder,"*.dll",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.Ordinal))
            {
                var file=Path.GetFileName(path);
                if(file=="CoopCaptain.dll"||file=="CoopCaptain.Bootstrap.dll"||file=="0Harmony.dll")continue;
                if(path.IndexOf("Manual-install",StringComparison.OrdinalIgnoreCase)>=0)continue;
                try
                {
                    var assembly=Assembly.LoadFrom(path);
                    Configure(assembly,Path.GetDirectoryName(path),log);
                    new Harmony("CoopFoundry.Server/"+file).PatchAll(assembly);
                    applied.Add(file);
                    log("Greffon BepInEx appliqué : "+file);
                }
                catch(Exception e)
                {
                    throw new InvalidOperationException("Le greffon BepInEx "+file+" ne peut pas être appliqué sur le serveur : "
                        +e.GetType().Name+" : "+e.Message+". Les joueurs l'ayant, le serveur divergerait : retirez-le "
                        +"des deux côtés ou corrigez sa prise en charge dans ServerAddons.cs.",e);
                }
            }
            return applied;
        }

        /// <summary>
        /// What a plugin's Awake/Update would have done besides PatchAll. Generic where possible:
        ///  - static Action&lt;string&gt; fields named Log get the server log (patches call Log(...));
        ///  - a static ReadMultiplier(string) next to a static Multiplier field (CoopAddons
        ///    VehicleCapacity) reads VehicleCapacity.txt from the plugin's folder, as the plugin does.
        /// A new add-on with another kind of setup must be added here.
        /// </summary>
        static void Configure(Assembly assembly,string folder,Action<string> log)
        {
            Type[] types;
            try{types=assembly.GetTypes();}
            catch(ReflectionTypeLoadException e){types=e.Types.Where(t=>t!=null).ToArray();}
            const BindingFlags Statics=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
            foreach(var type in types)
            {
                var logField=type.GetField("Log",Statics);
                if(logField!=null&&logField.FieldType==typeof(Action<string>))
                    logField.SetValue(null,(Action<string>)(m=>log("["+assembly.GetName().Name+"] "+m)));
                var read=type.GetMethod("ReadMultiplier",Statics,null,new[]{typeof(string)},null);
                var multiplier=type.GetField("Multiplier",Statics);
                if(read!=null&&multiplier!=null&&read.ReturnType==typeof(int))
                {
                    var value=(int)read.Invoke(null,new object[]{Path.Combine(folder,"VehicleCapacity.txt")});
                    multiplier.SetValue(null,value);
                    log($"  {type.Name}.Multiplier = {value} (VehicleCapacity.txt)");
                }
            }
        }
    }
}
