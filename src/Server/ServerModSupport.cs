using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Mafi;

namespace CoopCaptain
{
    /// <summary>
    /// What lets a mod that also has an interface load on a server that has none.
    ///
    /// Such mods ask the game, in their constructors, for pieces of its interface - Cheat++ wants the
    /// HUD (HudController), the UI root, the escape-menu manager and the notifications panel, only to
    /// keep them for its window. The server registers none of those, so the mod could not even be
    /// created. Two things fix that without touching any mod:
    ///
    /// 1. Placeholders. The game's dependency resolver accepts an extra resolver for whatever nothing
    ///    is registered under; for a type from the game's interface or Unity it hands out an empty
    ///    object of that type. Nothing on the server ever draws, so nothing calls into them - the
    ///    simulation does not know they exist.
    ///
    /// 2. A mod's Initialize may go on, after its simulation setup, to build its window or a Unity
    ///    GameObject. On the server that ends in a call to the missing engine. Such a failure - and
    ///    only such a failure - is logged and ignored, as if the mod had finished: what it was doing
    ///    was for the screen. Any other error still stops the island.
    /// </summary>
    internal static class ServerModSupport
    {
        static Action<string> log=s=>{};
        static readonly Dictionary<Type,object> placeholders=new Dictionary<Type,object>();
        static readonly HashSet<Type> patchedMods=new HashSet<Type>();
        static readonly Harmony harmony=new Harmony("CoopFoundry.Server/ModSupport");

        public static void Register(DependencyResolverBuilder builder,Action<string> logTo)
        {
            log=logTo;
            builder.RegisterExtraResolver(Placeholder);
            if(!instantiateGuarded)
            {
                instantiateGuarded=true;
                var instantiate=AccessTools.GetDeclaredMethods(typeof(DependencyResolver)).FirstOrDefault(m=>m.Name=="instantiate"&&m.ReturnType==typeof(object));
                if(instantiate!=null)
                    harmony.Patch(instantiate,finalizer:new HarmonyMethod(typeof(ServerModSupport).GetMethod(nameof(InstantiateFinalizer),BindingFlags.NonPublic|BindingFlags.Static)));
                else logTo("Constructeurs d'interface des mods non protégés (DependencyResolver.instantiate introuvable).");
            }
        }
        static bool instantiateGuarded;

        /// <summary>
        /// Mods keep part of their state in the player's profile, under %APPDATA%\Captain of Industry
        /// (Gameplay++'s bridges and parkings, Cheat++'s switches). When the server is given its own
        /// data folder, that state belongs there too, beside its saves and mods - so two servers on
        /// one machine, or a server and the game, never read and write each other's files. Asking
        /// Windows for the roaming application-data folder then answers with the parent of data_root
        /// (which ends in "Captain of Industry"), or with data_root\AppData otherwise.
        /// </summary>
        public static void RedirectProfileTo(string dataRoot,Action<string> logTo)
        {
            var full=Path.GetFullPath(dataRoot).TrimEnd('\\','/');
            redirectedAppData=string.Equals(Path.GetFileName(full),"Captain of Industry",StringComparison.OrdinalIgnoreCase)
                ?Path.GetDirectoryName(full):Path.Combine(full,"AppData");
            Directory.CreateDirectory(redirectedAppData);
            var postfix=new HarmonyMethod(typeof(ServerModSupport).GetMethod(nameof(AppDataPostfix),BindingFlags.NonPublic|BindingFlags.Static));
            int patched=0;
            foreach(var m in typeof(Environment).GetMethods(BindingFlags.Public|BindingFlags.Static).Where(x=>x.Name=="GetFolderPath"))
                try{harmony.Patch(m,postfix:postfix);patched++;}catch(Exception e){logTo("Profil des mods non redirigé ("+e.GetBaseException().Message+").");}
            var check=Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            logTo($"Réglages des mods (profil) lus et écrits dans : {Path.Combine(check,"Captain of Industry")}"
                +(string.Equals(check,redirectedAppData,StringComparison.OrdinalIgnoreCase)?"":" — REDIRECTION ÉCHOUÉE, profil Windows utilisé")+".");
        }
        static string redirectedAppData;
        static void AppDataPostfix(Environment.SpecialFolder folder,ref string __result)
        {
            if(redirectedAppData!=null&&folder==Environment.SpecialFolder.ApplicationData)__result=redirectedAppData;
        }

        /// <summary>
        /// Patches some mods apply from a Unity component once the scene is up - which never happens
        /// on the server. CargoHelicopter does exactly that (HeliBootstrapMb): its Harmony patches on
        /// the game's trucks (which job a truck takes, Truck.tryGetJob among them) were in force on
        /// every player's machine and absent on the server, and trucks took different jobs on each
        /// side about ten seconds after every load. The server applies the same patches, through the
        /// mod's own methods, as soon as the island is open.
        /// </summary>
        public static void ApplySceneBootstrapPatches(Action<string> logTo)
        {
            if(cargoHelicopterDone)return;
            Type boot=null;
            foreach(var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if(!UnityStubs.IsThirdParty(a))continue;
                try{boot=a.GetType("CargoHelicopter.HeliBootstrapMb",false);}catch{}
                if(boot!=null)break;
            }
            if(boot==null)return;
            cargoHelicopterDone=true;
            try
            {
                var h=new Harmony("CargoHelicopter");
                AccessTools.Method(boot,"PatchAllExceptHeliport")?.Invoke(null,new object[]{h});
                var unreachable=boot.Assembly.GetType("CargoHelicopter.UnreachableWarningPatch",false);
                try{AccessTools.Method(unreachable,"TryApply")?.Invoke(null,new object[]{h});}catch(Exception e){logTo("CargoHelicopter : avertissement d'inaccessibilité non appliqué ("+e.GetBaseException().Message+").");}
                // The mod's own EnsureEarlyCriticalPatches stops at the first patch that cannot be
                // made here; each one is applied on its own instead, as the game would have them.
                var heliport=new Harmony("CargoHelicopter.Heliport");
                foreach(var name in new[]{"CargoHelicopter.Heliport.HeliportDispatch","CargoHelicopter.Heliport.HeliportBuildGate",
                    "CargoHelicopter.Heliport.HeliportProductionTicketPatch","CargoHelicopter.Heliport.HeliportProductionSpawnPatch",
                    "CargoHelicopter.Heliport.HeliportProductionDirectSpawnPatch","CargoHelicopter.Heliport.HeliVehicleDestroyPatch",
                    "CargoHelicopter.Heliport.HeliRuntimeRepairSyncFallbackPatch","CargoHelicopter.HeliVehicleDestroyPatch",
                    "CargoHelicopter.HeliRuntimeRepairSyncFallbackPatch","CargoHelicopter.HeliportProductionTicketPatch"})
                {
                    var type=boot.Assembly.GetType(name,false);
                    if(type==null)continue;
                    try{new PatchClassProcessor(heliport,type).Patch();}
                    catch(Exception e){logTo("CargoHelicopter : "+type.Name+" non appliqué ("+e.GetBaseException().Message+").");}
                }
                AccessTools.Field(boot,"s_patched")?.SetValue(null,true);
                AccessTools.Field(boot,"s_flightExtensionsReady")?.SetValue(null,1);
                int count=Harmony.GetAllPatchedMethods().Count(m=>{var i=Harmony.GetPatchInfo(m);return i!=null&&i.Owners.Any(o=>o.StartsWith("CargoHelicopter",StringComparison.Ordinal));});
                logTo($"CargoHelicopter : ses patchs appliqués comme dans le jeu ({count} méthode(s) du jeu concernées).");
            }
            catch(Exception e){logTo("CargoHelicopter : patchs non appliqués comme dans le jeu ("+e.GetBaseException().Message+") ; désynchronisations possibles.");}
        }
        static bool cargoHelicopterDone;


        /// <summary>
        /// An empty stand-in must never be finalised: its class's finaliser (UI elements have one)
        /// would run engine code on the finaliser thread, and an exception there kills the process -
        /// which is what happened the first time the island was reloaded for an arriving player.
        /// They are also kept alive for the life of the server, so they are never collected at all.
        /// </summary>
        static readonly List<object> keptAlive=new List<object>();
        static void Quiet(object stub)
        {
            if(stub==null)return;
            GC.SuppressFinalize(stub);
            lock(keptAlive)keptAlive.Add(stub);
            // The game disposes everything it created when an island is closed - stand-ins included,
            // and their Dispose is interface code that reaches for the engine. For a stand-in it does
            // nothing: it was never set up, so there is nothing to undo.
            for(var type=stub.GetType();type!=null&&type!=typeof(object);type=type.BaseType)
            {
                if(!disposeSkipped.Add(type))continue;
                foreach(var name in new[]{"Dispose","Destroy","OnDestroy","Terminate"})
                {
                    var method=type.GetMethod(name,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.DeclaredOnly,null,Type.EmptyTypes,null);
                    if(method==null||method.IsAbstract)continue;
                    try{harmony.Patch(method,prefix:new HarmonyMethod(typeof(ServerModSupport).GetMethod(nameof(SkipForStandIn),BindingFlags.NonPublic|BindingFlags.Static)));}
                    catch(Exception e){log("Libération de "+type.Name+"."+name+" non neutralisée : "+e.GetBaseException().Message);}
                }
            }
        }
        static readonly HashSet<Type> disposeSkipped=new HashSet<Type>();
        static bool SkipForStandIn(object __instance)
        {
            lock(keptAlive){foreach(var stub in keptAlive)if(ReferenceEquals(stub,__instance))return false;}
            return true;
        }

        /// <summary>
        /// A mod's interface class (an inspector window, say) is created by the game like any other
        /// dependency, and its constructor reaches for the engine. If - and only if - it is a mod's
        /// class whose constructor asks for interface pieces, and it failed on the missing engine, an
        /// empty object of that class stands in for it: nothing on the server will ever open it.
        /// </summary>
        static Exception InstantiateFinalizer(Exception __exception,Type type,ref object __result)
        {
            if(__exception==null||type==null||!NeedsEngine(__exception)||!UnityStubs.IsThirdParty(type.Assembly))return __exception;
            bool interfaceClass=type.GetConstructors(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)
                .Any(c=>c.GetParameters().Any(p=>IsInterfaceSide(p.ParameterType)))||(type.BaseType!=null&&IsInterfaceSide(type.BaseType));
            if(!interfaceClass)return __exception;
            try{__result=FormatterServices.GetUninitializedObject(type);Quiet(__result);}catch{return __exception;}
            log($"Élément d'interface du mod {type.Assembly.GetName().Name} remplacé par un objet vide : {type.FullName}.");
            return null;
        }

        static bool IsInterfaceSide(Type type)
        {
            var name=type.Assembly.GetName().Name;
            return name.StartsWith("Mafi.Unity",StringComparison.Ordinal)||name.StartsWith("UnityEngine",StringComparison.Ordinal);
        }

        static Option<object> Placeholder(ParameterInfo parameter)
        {
            var type=parameter.ParameterType;
            if(!IsInterfaceSide(type))return Option<object>.None;
            lock(placeholders)
            {
                if(placeholders.TryGetValue(type,out var known))return known==null?Option<object>.None:Option<object>.Some(known);
                object made=null;
                try
                {
                    var concrete=type;
                    if(type.IsInterface||type.IsAbstract)
                        concrete=type.Assembly.GetTypes().FirstOrDefault(t=>!t.IsAbstract&&!t.IsInterface&&!t.ContainsGenericParameters&&type.IsAssignableFrom(t));
                    if(concrete!=null){made=FormatterServices.GetUninitializedObject(concrete);Quiet(made);}
                }
                catch(Exception e){log("Pas de remplaçant pour "+type.FullName+" : "+e.GetBaseException().Message);}
                placeholders[type]=made;
                log(made!=null
                    ?$"Interface du jeu remplacée par un objet vide pour un mod : {type.FullName} (demandé par {parameter.Member.DeclaringType?.FullName})."
                    :$"Interface du jeu {type.FullName} demandée par {parameter.Member.DeclaringType?.FullName} : aucun remplaçant possible.");
                return made==null?Option<object>.None:Option<object>.Some(made);
            }
        }

        /// <summary>Called once the save's mods are loaded: their Initialize may fail on the engine and carry on.</summary>
        public static void GuardModInitialize(IEnumerable<Assembly> assemblies,Action<string> logTo)
        {
            log=logTo;
            var finalizer=new HarmonyMethod(typeof(ServerModSupport).GetMethod(nameof(InitializeFinalizer),BindingFlags.NonPublic|BindingFlags.Static));
            foreach(var assembly in assemblies)
            {
                if(!UnityStubs.IsThirdParty(assembly))continue;
                Type[] types;
                try{types=assembly.GetTypes();}
                catch(ReflectionTypeLoadException e){types=e.Types.Where(t=>t!=null).ToArray();}
                catch{continue;}
                foreach(var type in types)
                {
                    try{
                    if(type.IsAbstract||type.IsInterface||!typeof(Mafi.Core.Mods.IMod).IsAssignableFrom(type)||!patchedMods.Add(type))continue;
                    var initialize=type.GetMethod("Initialize",BindingFlags.Public|BindingFlags.Instance,null,new[]{typeof(DependencyResolver),typeof(bool)},null);
                    if(initialize==null||initialize.DeclaringType!=type)continue;
                    try{harmony.Patch(initialize,postfix:new HarmonyMethod(typeof(ServerModSupport).GetMethod(nameof(AfterModInitialize),BindingFlags.NonPublic|BindingFlags.Static)),finalizer:finalizer);}
                    catch(Exception e){log("Initialisation de "+type.FullName+" non protégée : "+e.GetBaseException().Message);}
                    }catch{}
                }
            }
        }

        /// <summary>
        /// After a mod's Initialize. Gameplay++ switches its transport bridges on at the end of a
        /// block that also looks for a Unity object; on the server that block stopped early and the
        /// bridges stayed off - so goods crossed bridges on every player's island and not on the
        /// server's. Here the same steps are done again, minus the Unity object, and each one says
        /// if it fails.
        /// </summary>
        static void AfterModInitialize(object __instance,DependencyResolver resolver)
        {
            try
            {
                var field=AccessTools.Field(__instance.GetType(),"m_bridgeMgr");
                if(field==null||field.GetValue(__instance)!=null)return;
                var type=__instance.GetType().Assembly.GetType("GameplayPP.BridgeTransportManager",false);
                if(type==null)return;
                object manager=null;
                string failed=null;
                void Step(string name,Action action){if(failed!=null)return;try{action();}catch(Exception e){failed=name+" ("+e.GetBaseException().GetType().Name+" : "+e.GetBaseException().Message+")";}}
                var protos=resolver.Resolve<Mafi.Core.Prototypes.ProtosDb>();
                var saves=resolver.Resolve<Mafi.Core.SaveGame.ISaveManager>();
                Step("création",()=>manager=resolver.Resolve(type));
                try{AccessTools.Method(__instance.GetType().Assembly.GetType("GameplayPP.BridgeInspectorPatch",false),"SetManager")?.Invoke(null,new[]{manager});}catch{} // interface only
                Step("InitRateLimits",()=>AccessTools.Method(type,"InitRateLimits").Invoke(manager,new object[]{protos}));
                Step("SetSaveName",()=>AccessTools.Method(type,"SetSaveName").Invoke(manager,new object[]{saves.GameName,protos}));
                Step("OnSaveStart",()=>
                {
                    var save=AccessTools.Method(type,"SaveNow");
                    var evt=saves.GetType().GetEvent("OnSaveStart");
                    evt.AddEventHandler(saves,Delegate.CreateDelegate(evt.EventHandlerType,manager,save));
                });
                Step("StartEntityTracking",()=>AccessTools.Method(type,"StartEntityTracking").Invoke(manager,null));
                if(failed==null)field.SetValue(__instance,manager);
                log(failed==null
                    ?"Gameplay++ : ponts de transport activés sur le serveur (son initialisation s'arrêtait sur un objet Unity)."
                    :"Gameplay++ : ponts de transport NON activés sur le serveur, échec à l'étape "+failed+" - les ponts désynchroniseront la partie.");
            }
            catch(Exception e){log("Gameplay++ : vérification des ponts impossible ("+e.GetBaseException().Message+").");}
        }

        static Exception InitializeFinalizer(Exception __exception,MethodBase __originalMethod)
        {
            if(__exception==null)return null;
            if(!NeedsEngine(__exception))return __exception;
            log($"Le mod {__originalMethod.DeclaringType?.Assembly.GetName().Name} a voulu préparer son affichage "
                +$"(moteur Unity absent sur le serveur) ; sans objet ici, il continue sans : {__exception.GetBaseException().GetType().Name}.");
            return null;
        }

        /// <summary>An error that comes from reaching for the Unity engine, which the server does not have.</summary>
        static bool NeedsEngine(Exception e)
        {
            for(var x=e;x!=null;x=x.InnerException)
            {
                if(x is MissingMethodException||x is System.Security.SecurityException||x is TypeLoadException)
                {
                    var trace=x.StackTrace??"";
                    if(trace.IndexOf("UnityEngine.",StringComparison.Ordinal)>=0||trace.IndexOf("managed-to-native",StringComparison.Ordinal)>=0)return true;
                }
            }
            return false;
        }
    }
}
