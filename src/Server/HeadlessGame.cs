using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mafi;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Game;
using Mafi.Core.GameLoop;
using Mafi.Core.Messages;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;
using Mafi.Core.SaveGame;
using Mafi.Core.Simulation;

namespace CoopCaptain
{
    /// <summary>
    /// Opens an island with the game's own simulation and nothing else: no Unity scene, no window,
    /// no renderer.
    ///
    /// How this was established (2026-10-15, see SERVER-HANDOFF.md): Mafi.dll, Mafi.Core.dll and
    /// Mafi.Base.dll have no Unity reference at all, and GameBuilder.BuildLoadedGameTimeSliced loads a
    /// save into a DependencyResolver + GameRunner exactly as the game does. What the Unity layer
    /// normally adds is three services, provided below, and the COI-CoreUnity mod, which is left out
    /// (it is the renderer). The obfuscated integrity check inside DependencyResolverBuilder only
    /// looks for "Captain of Industry.exe" in the CURRENT DIRECTORY, so the server must run with the
    /// game folder as its working directory - the launcher sees to that.
    ///
    /// Session reads the loaded game through <see cref="Scene"/>: it takes the private fields
    /// m_resolver and m_gameRunner by reflection, the same names the game's GamePlayScene uses.
    /// </summary>
    internal sealed class HeadlessGame:IServerGameLoader
    {
        /// <summary>Shaped like Mafi.Unity.GamePlayScene as far as Session.SceneUpdate can tell.</summary>
        internal sealed class Scene
        {
#pragma warning disable 0414,0649
            DependencyResolver m_resolver;
            object m_gameRunner;
#pragma warning restore 0414,0649
            public Scene(DependencyResolver resolver,object runner){m_resolver=resolver;m_gameRunner=runner;}
            public DependencyResolver Resolver=>m_resolver;
        }

        static readonly System.Reflection.MethodInfo Build=typeof(LoadGameArgs).Assembly
            .GetType("Mafi.Core.Game.GameBuilder",true)
            .GetMethod("BuildLoadedGameTimeSliced",System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Static);

        readonly string gameRoot,dataRoot;
        readonly ServerMods mods;
        readonly Action<string> log;

        public Scene Current { get; private set; }
        public string LastError { get; private set; }

        public HeadlessGame(string gameRoot,string dataRoot,ServerMods mods,Action<string> log)
        {
            this.gameRoot=gameRoot;this.dataRoot=dataRoot;this.mods=mods;this.log=log;ServerLog=log;
        }

        /// <summary>
        /// Called by Session.Load. Synchronous: the server has nothing to draw while it loads, and the
        /// transport keeps running on its own threads meanwhile.
        /// </summary>
        public void LoadGame(string absoluteSavePath)
        {
            var previous=Current;Current=null;
            if(previous!=null)
            {
                try{previous.Resolver.TerminateAndClear();}
                catch(Exception e){log("Ancienne partie mal libérée (sans conséquence) : "+e.Message);}
            }
            var watch=Stopwatch.StartNew();
            log("Chargement de "+absoluteSavePath+" …");
            DependencyResolver resolver=null;
            var gameName=Path.GetFileNameWithoutExtension(absoluteSavePath);
            using(var stream=File.OpenRead(absoluteSavePath))
            {
                var args=new LoadGameArgs(stream,new FileSystemHelper(dataRoot,gameRoot),null,true);
                // GameBuilder is internal to Mafi.Core, hence reflection; parameters are matched by
                // name so that an update adding an optional parameter does not break the call.
                var call=new object[Build.GetParameters().Length];
                foreach(var p in Build.GetParameters())
                {
                    object value=p.HasDefaultValue?p.DefaultValue:null;
                    switch(p.Name)
                    {
                        case "loadArgs":value=args;break;
                        case "enableThreadAndStateAsserts":value=false;break;
                        case "filterAndLoadMods":value=(Func<ImmutableArray<ModInfoRaw>,ImmutableArray<LoadedModData>>)mods.SelectFor;break;
                        case "setResolver":value=(Action<DependencyResolver>)(r=>resolver=r);break;
                        case "customResolverBuildFnAfterMods":
                            value=(Action<DependencyResolverBuilder,ProtosDb,ImmutableArray<IMod>>)((builder,protos,loaded)=>RegisterServerServices(builder,gameName));break;
                    }
                    call[p.Position]=value;
                }
                var steps=(IEnumerator<string>)Build.Invoke(null,call);
                string last=null;
                while(steps.MoveNext())
                    if(steps.Current!=null&&steps.Current!=last){last=steps.Current;if(last.Length>0)log("  "+last);}
            }
            if(resolver==null)throw new InvalidOperationException("Le jeu n'a pas fourni de résolveur après le chargement.");
            ServerModSupport.ApplySceneBootstrapPatches(log);
            var runner=resolver.Resolve(GameBridge.RunnerType);
            Current=new Scene(resolver,runner);
            log($"Île chargée en {watch.Elapsed.TotalSeconds:F1} s : pas {resolver.Resolve<SimLoopEvents>().CurrentStep}.");
        }

        internal static Action<string> ServerLog=s=>{};
        static void RegisterServerServices(DependencyResolverBuilder builder,string gameName)
        {
            // No name, exactly like a player's game opening the copy it was sent (SaveFileInfo with an
            // empty game name): mods that keep settings per game name (Gameplay++'s Parking HQ) must
            // read the same folder on the server as on every player's machine.
            builder.RegisterInstance(new GameNameConfig("")).AsSelf();
            ServerModSupport.Register(builder,ServerLog);
            builder.RegisterInstance(new ServerTutorials()).As<ITutorialProgressTracker>();
            builder.RegisterInstance(new ServerSaveConfig()).As<ISaveConfig>();
            builder.RegisterInstance(new ServerSaveInfo()).As<IGameSaveInfoProvider>();
        }

        /// <summary>Tutorials are a player's business; the server marks nothing and calls nothing new.</summary>
        sealed class ServerTutorials:ITutorialProgressTracker
        {
            public void MarkTutorialAsReadFromSim(MessageProto message){}
            public bool IsTutorialNew(MessageProto message)=>false;
        }

        /// <summary>
        /// No interval of its own: the server decides when to save (ServerMain, autosave_minutes) and
        /// does it through the session's synchronised save, like a host does.
        /// </summary>
        sealed class ServerSaveConfig:ISaveConfig
        {
            public SaveCompressionType SaveCompressionType=>SaveCompressionType.Gzip;
            public Duration? AutoSaveInterval=>null;
            public int? MaxAutoSavesCount=>10;
        }

        /// <summary>
        /// The save header. GameSaveInfo.Empty is accepted by the game's loader (checked: a save written
        /// this way loads back and resumes at its exact step). It means no thumbnail and no date in the
        /// game's load screen - cosmetic, and a TODO.
        /// </summary>
        sealed class ServerSaveInfo:IGameSaveInfoProvider
        {
            public void ScheduleScreenshotRendering(Action doneCallback=null){doneCallback?.Invoke();}
            public GameSaveInfo CreateGameSaveInfo()=>GameSaveInfo.Empty;
            public void NotifySaveDone(){}
        }
    }

    /// <summary>
    /// Which mods an island is opened with, chosen the way the game chooses them (GameMainMb + the
    /// load path): the core mods, the DLCs Steam says are installed, and the save's third-party mods
    /// from the Mods folder, loaded by the game's own ModsLoader.
    /// </summary>
    internal sealed class ServerMods
    {
        readonly Action<string> log;
        readonly Dictionary<string,AvailableModData> available=new Dictionary<string,AvailableModData>();
        readonly Dictionary<string,AvailableModData> dlcs=new Dictionary<string,AvailableModData>();
        readonly Dictionary<string,uint> dlcAppIds=new Dictionary<string,uint>();
        readonly Func<uint,bool> dlcInstalled;
        static ModManifest Manifest(string id)=>new ModManifest("",id,GameVersion.Version,id,ImmutableArray<string>.Empty);
        static readonly LoadedModData CoreMod=new LoadedModData(Manifest("COI-Core"),typeof(CoreMod),ImmutableArray.Create(typeof(CoreMod).Assembly));
        static readonly LoadedModData BaseMod=new LoadedModData(Manifest("COI-CoreData"),typeof(Mafi.Base.BaseMod),ImmutableArray.Create(typeof(Mafi.Base.BaseMod).Assembly));

        public ServerMods(string gameRoot,string modsDirectory,Func<uint,bool> dlcInstalled,Action<string> log)
        {
            this.log=log;this.dlcInstalled=dlcInstalled;
            var invalid=new Lyst<InvalidModData>();
            var dlcDir=Path.Combine(gameRoot,"DLCs");
            if(Directory.Exists(dlcDir))
                foreach(var dlc in ModsLoader.LoadAvailableAllModsFrom(dlcDir,invalid))
                {
                    var record=ModsLoader.PUBLISHED_DLCS.FirstOrDefault(x=>x.Id==dlc.Manifest.Id);
                    // The game keeps a DLC only if it is a DLC mod AND Steam reports it installed. The
                    // server applies the same rule, but only asks Steam when a save actually needs the
                    // DLC (SelectFor): asking means opening a Steam session, which shows the account as
                    // in game and stops it from playing on another machine.
                    if(dlc.Manifest.IsDlcMod&&record!=null){dlcs[dlc.Manifest.Id]=dlc;dlcAppIds[dlc.Manifest.Id]=record.SteamAppId;}
                }
            if(modsDirectory!=null&&Directory.Exists(modsDirectory))
                foreach(var mod in ModsLoader.LoadAvailableAllModsFrom(modsDirectory,invalid))
                    if(mod.Manifest.Id!="CoopFoundry"&&mod.Manifest.Id!="CoopCaptain")available[mod.Manifest.Id]=mod;
            foreach(var bad in invalid)log("Mod invalide ignoré : "+bad);
            log("Mods disponibles : "+(available.Count==0?"aucun":string.Join(", ",available.Keys.OrderBy(x=>x).ToArray())));
        }

        /// <summary>GameBuilder's filterAndLoadMods: from the save's mod list to loaded mods.</summary>
        /// <summary>--check-load --without=id,id : diagnostic only, to see what else would fail. Never used to host.</summary>
        public static readonly HashSet<string> LeftOutForCheck=new HashSet<string>();

        public ImmutableArray<LoadedModData> SelectFor(ImmutableArray<ModInfoRaw> fromSave)
        {
            var list=new List<LoadedModData>{CoreMod,BaseMod};
            var missing=new List<string>();
            foreach(var info in fromSave)
            {
                var id=info.Id;
                if(id=="COI-Core"||id=="COI-CoreData")continue;
                if(id=="COI-CoreUnity")continue; // the renderer; the simulation does not need it
                if(id=="CoopFoundry"||id=="CoopCaptain")continue; // the client mod; the server IS it
                if(LeftOutForCheck.Contains(id)){log("Mod écarté pour cette vérification seulement : "+id);continue;}
                AvailableModData data;
                if(dlcs.TryGetValue(id,out data))
                {
                    bool owned=dlcInstalled!=null&&dlcInstalled(dlcAppIds[id]);
                    log($"DLC {id} demandé par la sauvegarde : {(owned?"confirmé par Steam":"non confirmé par Steam")}.");
                    if(!owned){missing.Add(id+" (DLC non confirmé par Steam)");continue;}
                }
                else if(!available.TryGetValue(id,out data)){missing.Add(id);continue;}
                var loaded=ModsLoader.GetOrLoadMod(data);
                if(loaded.LoadError.HasValue){missing.Add(id+" ("+loaded.LoadError.Value+")");continue;}
                if(!list.Contains(loaded))list.Add(loaded);
                log("Mod de la sauvegarde chargé : "+id);
            }
            if(missing.Count>0)
                throw new InvalidOperationException("La sauvegarde demande des mods ou DLC indisponibles sur le serveur : "
                    +string.Join(", ",missing.ToArray())+". Installez-les dans le dossier Mods du serveur (data_root).");
            // The mods are loaded but have not run yet: their reads of Unity's clock are redirected now.
            UnityStubs.RewriteLoadedMods(log);
            ServerModSupport.GuardModInitialize(AppDomain.CurrentDomain.GetAssemblies(),log);
            return list.ToImmutableArray();
        }
    }
}
