using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Input;
using Mafi.Core.Mods;
using Mafi.Localization;
using Mafi.Unity;
using Mafi.Unity.MainMenu;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;
using Steamworks;
using UnityEngine;

namespace CoopCaptain
{
    public sealed class Plugin : MonoBehaviour
    {
        internal static Plugin Instance;
        internal static string GameRoot=>Path.GetDirectoryName(Application.dataPath);
        internal static string ModRoot {get;private set;}
        static GameObject bootstrapObject;
        static bool startedFromBootstrap;
        internal Session Session;
        // Every patch this mod installs carries this id, and removing them asks for that same id.
        // UnpatchSelf() would read better but exists only in HarmonyX, the fork BepInEx bundles;
        // UnpatchAll(id) does exactly the same thing and exists in both. That matters because the
        // other Captain of Industry mods all ship Harmony 2.4.2, and whichever copy the game happens
        // to load first is the one this assembly will run against.
        internal const string HarmonyId="fr.coopcaptain.multiplayer";
        Harmony harmony;

        /// <summary>
        /// Removes every patch this mod installed, and only those.
        ///
        /// Written once, here, because the call is awkward: the two Harmony builds this assembly may
        /// run against disagree about how to spell it. HarmonyX, which BepInEx bundles, deprecates
        /// the instance UnpatchAll(id) in favour of UnpatchSelf(); Harmony 2.4.2, which every other
        /// Captain of Industry mod ships, has no UnpatchSelf at all. The deprecated spelling is the
        /// one that exists in both and behaves identically in both, so it is what is used - the
        /// warning is suppressed on purpose rather than worked around.
        /// </summary>
        void RemoveOurPatches()
        {
#pragma warning disable 618
            harmony?.UnpatchAll(HarmonyId);
#pragma warning restore 618
        }

        bool visible, supported, pendingPatches;
        string address="127.0.0.1",bind="0.0.0.0",port="28080",token="",save="",error="",compatibilityWarning="";
        string chatText="";
        Rect window=new Rect(60,60,520,610);
        Vector2 scroll;
        string[] saves=Array.Empty<string>();
        bool showSaves;
        GUIStyle serverButtonStyle,smallStyle,tabStyle,openButtonStyle;
        GUIStyle windowStyle,titleStyle,sectionStyle,labelStyle,mutedStyle,statusStyle,warningStyle,errorStyle,buttonStyle,fieldStyle,infoStyle,separatorStyle,noticeStyle,noticeBoxStyle,countStyle,toggleStyle,okStyle,cursorNameStyle;
        Texture2D cursorArrowTexture;
        readonly List<Texture2D> uiTextures=new List<Texture2D>();

        /// <summary>
        /// Checks the Steam transport against itself, since checking it against somebody else needs a
        /// second copy of the game. Only ever created when the button is pressed.
        /// </summary>
        SteamSelfTest steamSelfTest;
        byte[] fingerprint;
        Task<LanHost[]> lanScan;
        LanHost[] lanHosts=Array.Empty<LanHost>();
        /// <summary>Server password as typed. Never saved: only its hash travels, as the session key.</summary>
        string password="";
        bool playersChangeSpeed;
        Task<List<ServerListing>> serverScan;
        List<ServerListing> listedServers=new List<ServerListing>();
        /// <summary>Servers the player has kept, as "host:port", asked directly for their state.</summary>
        List<string> favorites=new List<string>();
        Task<LanHost[]> favoriteScan;
        Dictionary<string,LanHost> favoriteState=new Dictionary<string,LanHost>(StringComparer.OrdinalIgnoreCase);
        bool favoritesAsked;
        /// <summary>Refreshed on the main thread; the discovery thread only reads it.</summary>
        volatile ServerListing ownDescription;
        LiveTest liveTest;
        SteamLobbyBridge steam;
        SteamId pendingSteamHost;
        string pendingSteamToken;
        Mutex dataRootMutex;
        bool ownsDataRootMutex;
        static string redirectedDataRoot;
        /// <summary>True for a second copy of the game on the same machine, which shares the profile folder with the first.</summary>
        internal static bool IsSecondaryInstance=>redirectedDataRoot!=null;
        string sessionLogPath;
        internal string SessionLogPath=>sessionLogPath;
        internal static void StartFromOfficialLoader(ModManifest manifest)
        {
            ModRoot=manifest.RootDirectoryPath;
            Start();
        }
        public static void StartFromBootstrap(string modRoot)
        {
            startedFromBootstrap=true;
            ModRoot=modRoot;
            Start();
        }
        static void Start()
        {
            if(bootstrapObject!=null)return;
            bootstrapObject=new GameObject("CoopCaptain");
            DontDestroyOnLoad(bootstrapObject);
            bootstrapObject.AddComponent<Plugin>();
        }
        public static void StopFromOfficialLoader()
        {
            // When launched via BepInEx bootstrap, scene unloads (including resync reloads) dispose
            // CoopCaptainMod from AppData\...\Mods\CoopFoundry. Destroying bootstrapObject there
            // killed the active multiplayer session right in the middle of a resync.
            if(startedFromBootstrap)return;
            if(bootstrapObject!=null)Destroy(bootstrapObject);
            bootstrapObject=null;
        }
        public static void StopFromBootstrap()
        {
            startedFromBootstrap=false;
            if(bootstrapObject!=null)Destroy(bootstrapObject);
            bootstrapObject=null;
        }
        void Awake()
        {
            Instance=this;
            // Sampled before anything else so the session log can say whether the localization
            // dictionary was already populated when the mod was handed control.
            var translationsAtEntry=TranslationsRequested();
            address=PlayerPrefs.GetString("CoopCaptain.Address","127.0.0.1");
            bind=PlayerPrefs.GetString("CoopCaptain.Bind","0.0.0.0");
            port=PlayerPrefs.GetString("CoopCaptain.Port","28080");
            save=PlayerPrefs.GetString("CoopCaptain.Save","");
            favorites=PlayerPrefs.GetString("CoopCaptain.Favorites","").Split(new[]{'|'},StringSplitOptions.RemoveEmptyEntries)
                .Where(x=>LanDiscoveryHost.TryParseServer(x,out _,out _)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
            LanDiscoveryHost.Describe=()=>ownDescription;
            var logs=Path.Combine(GameRoot,"CoopCaptain","logs");Directory.CreateDirectory(logs);
            Text.UseSettingsFolder(Path.Combine(GameRoot,"CoopCaptain"));
            sessionLogPath=Path.Combine(logs,$"session-{System.Diagnostics.Process.GetCurrentProcess().Id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
            Session=new Session(Path.Combine(GameRoot,"CoopCaptain","sessions"),LogSession)
            {
                SmoothPace=PlayerPrefs.GetInt("CoopCaptain.SmoothPace",1)!=0,
                ShowCursors=PlayerPrefs.GetInt("CoopCaptain.ShowCursors",1)!=0,
            };
            steam=new SteamLobbyBridge();steam.JoinRequested+=JoinSteam;steam.Failed+=SteamFailed;
            try
            {
                var version=DetectGameVersion();
                // The suffix letter only exists in the game's changelog. When that file has been
                // overwritten the assembly version is used, which stops at 0.8.7, so the comparison
                // deliberately ignores the letter rather than warning on every launch.
                if(!version.StartsWith("v0.8.8",StringComparison.Ordinal)&&!version.StartsWith("v0.8.9",StringComparison.Ordinal))
                {
                    var detected=version.Split('|')[0].Trim();
                    compatibilityWarning=Text.T(
                        "Version du jeu non validée ("+detected+"). Version testée : 0.8.8 / 0.8.9. La connexion reste autorisée, mais des erreurs ou désynchronisations sont possibles.",
                        "This game version has not been validated ("+detected+"). Tested against 0.8.8 / 0.8.9. You can still connect, but errors or desyncs are possible.");
                    Log.Warning("CoopFoundry: "+compatibilityWarning);
                }
                harmony=new Harmony(HarmonyId);
                if(LiveTest.Enabled)
                {
                    redirectedDataRoot=LiveTest.Root;Directory.CreateDirectory(redirectedDataRoot);
                    liveTest=new LiveTest(this);
                    Application.runInBackground=true;
                }
                else ConfigureDataRootIsolation();
                if(redirectedDataRoot!=null)
                {
                    Patch(AccessTools.Constructor(typeof(FileSystemHelper),new[]{typeof(string),typeof(string)}),nameof(TestFileSystem),null);
                    Log.Info("CoopCaptain: données de cette instance isolées dans : "+redirectedDataRoot);
                }
                // The remaining patches touch Mafi UI and game-loop types. Preparing them makes the
                // runtime run their class constructors, which call Loc.Str and fill
                // LocalizationManager.s_enUsData. The game refuses to load its translation file once
                // that dictionary is non-empty, so doing this from BepInEx's Awake — before the game
                // has started — left every language stuck on English. They are installed from the
                // first Update instead, which still runs seconds before the main menu is built.
                pendingPatches=true;
                supported=true;
                LogSession("Journal de session démarré. Version 0.7.17, protocole "+Wire.Protocol+".");
                LogSession($"Traductions déjà demandées à l'entrée du mod : {translationsAtEntry}, à la fin d'Awake : {TranslationsRequested()}.");
                LogSession("Langue de l'interface du mod : "+Text.Describe()+".");
                // A session that ended badly may have left the host's settings files in place of the player's own.
                if(!IsSecondaryInstance)Session.RestoreSidecar();
                if(Environment.GetCommandLineArgs().Any(x=>x.StartsWith("--coop-live-",StringComparison.Ordinal)))
                    LogSession($"Banc de test : rôle={LiveTest.Role}, stabilité={LiveTest.Soak}, sauvegarde={LiveTest.SourceSave??"par défaut"}.");
                if(Environment.GetCommandLineArgs().Contains("--coop-self-test"))
                {
                    var report=new List<string>();
                    RuntimeChecks.Run(s=>{Log.Info(s);report.Add(s);});
                    report.Add("RUNTIME SELF-TEST COMPLETE");
                    var destination=Path.Combine(GameRoot,"CoopCaptain","artifacts");Directory.CreateDirectory(destination);
                    File.WriteAllLines(Path.Combine(destination,"runtime-checks.txt"),report);
                    Log.Info("RUNTIME SELF-TEST COMPLETE");Application.Quit();
                }
            }
            catch(Exception e){error=Failures.ForUser(e);Log.Error("CoopCaptain: "+e);RemoveOurPatches();}
        }
        /// <summary>
        /// First line of the game's own changelog.txt, of the form "v0.8.7c | ...".
        /// The published package installs the mod's changelog.txt next to the game executable,
        /// which overwrites the game's own file, so a line that is not in the game's format is
        /// ignored and the Mafi.Core assembly version is used instead. Without this the panel
        /// reported the mod version as the game version.
        /// </summary>
        static string DetectGameVersion()
        {
            try
            {
                var line=File.ReadLines(Path.Combine(GameRoot,"changelog.txt")).First().Trim();
                if(line.StartsWith("v",StringComparison.Ordinal)&&line.Length>1&&char.IsDigit(line[1]))return line;
            }
            catch(Exception e){Log.Warning("CoopCaptain: changelog du jeu illisible : "+e.Message);}
            try{return "v"+typeof(InputScheduler).Assembly.GetName().Version.ToString(3);}
            catch{return "inconnue";}
        }
        void LogSession(string message)
        {
            Log.Info("CoopCaptain: "+message);
            try{File.AppendAllText(sessionLogPath,$"{DateTime.UtcNow:O} [PID {System.Diagnostics.Process.GetCurrentProcess().Id}] {message}{Environment.NewLine}");}
            catch(Exception e){Log.Warning("Impossible d'écrire le journal CoopCaptain : "+e.Message);}
        }
        void Patch(MethodBase target,string prefix,string postfix)
        {
            if(target==null)throw new MissingMethodException("API du jeu incompatible.");
            harmony.Patch(target,prefix==null?null:new HarmonyMethod(typeof(Plugin),prefix),postfix==null?null:new HarmonyMethod(typeof(Plugin),postfix));
        }
        static void MenuCreated(MainMenuScreen __instance,IMain main)
        {
            var p=Instance;if(p==null)return;
            p.Session.Main=main;
            if(p.Session.Active&&!p.Session.Loading)p.Session.Dispose();
            var primary=Descendants(__instance).FirstOrDefault(c=>c.AllChildren.Any(x=>x is ButtonColumn));
            (primary??__instance).Add(new ButtonText(new LocStrFormatted(Text.T("Multijoueur · CoopFoundry","Multiplayer · CoopFoundry")),()=>{p.visible=true;p.RefreshSaves();}));
            p.TryPendingSteamJoin();
            Log.Info("CoopCaptain: bouton Multijoueur ajouté au menu principal.");
        }
        static IEnumerable<UiComponent> Descendants(UiComponent root)
        {yield return root;foreach(var c in root.AllChildren)foreach(var child in Descendants(c))yield return child;}
        static bool SceneUpdate(object __instance)
        {
            if(Instance?.Session.Active!=true)return true;
            if(Instance.Session.Main?.IsInitializingScene!=true)Instance.Session.SceneUpdate(__instance);
            return false;
        }
        static PropertyInfo backgroundThreadProperty,simUpdateDurationProperty;
        static void RunnerUpdate(object __instance,ref Fix32 deltaTimeMs)
        {
            if(Instance?.Session.Active!=true)return;
            if(backgroundThreadProperty==null)
            {
                backgroundThreadProperty=AccessTools.Property(GameBridge.RunnerType,"RunSimulationInBackgroundThread");
                simUpdateDurationProperty=AccessTools.Property(GameBridge.RunnerType,"SimUpdateDurationMs");
            }
            backgroundThreadProperty.SetValue(__instance,false,null);
            // GameBridge decides the delta per call: one full sim update when it wants an
            // authoritative step, a fraction of one when it only wants the renderer to interpolate
            // while waiting for the other player.
            var bridge=Instance.Session.TestBridge;
            var chosen=bridge==null?default(Fix32):bridge.NextUpdateDeltaMs;
            // GameRunner asserts a positive delta, so a call the bridge did not initiate falls back
            // to one whole sim update rather than tripping the assertion.
            deltaTimeMs=chosen.IsPositive?chosen:(Fix32)simUpdateDurationProperty.GetValue(__instance,null);
        }
        /// <summary>
        /// Runs immediately before the game hands the frame to the UI input layer, and therefore
        /// marks the boundary between commands the simulation derived during this step and commands
        /// the player is about to schedule. Without it, a build committed while a simulation step is
        /// in flight is replayed locally and never sent to the other peer.
        /// </summary>
        static void InputUpdate()
        {
            var session=Instance?.Session;
            if(session?.Active!=true)return;
            session.TestBridge?.ClaimSimDerivedCommands();
        }
        // ---- Clicks on the mod stay on the mod ----
        //
        // The mod draws with Unity's immediate GUI, which the game's own interface knows nothing
        // about: a click on the panel also reached whatever lay under it - a building got selected,
        // a game button got pressed. The game asks one question before acting on the mouse,
        // "is the pointer over the interface?", and now gets yes while it is over something the mod
        // drew. The game's own interface is not handed the pointer at those moments either.
        static readonly List<Rect> modAreas=new List<Rect>(),drawnAreas=new List<Rect>();
        /// <summary>Remembers, while drawing, a part of the screen the mod covers.</summary>
        static void Covers(Rect area){if(UnityEngine.Event.current?.type==EventType.Repaint)drawnAreas.Add(area);}
        internal static bool MouseOverMod()
        {
            if(modAreas.Count==0)return false;
            var mouse=Input.mousePosition;
            var at=new Vector2(mouse.x,Screen.height-mouse.y);
            foreach(var area in modAreas)if(area.Contains(at))return true;
            return false;
        }
        static void PointerOverInterface(ref bool __result){if(!__result&&MouseOverMod())__result=true;}
        static bool InterfaceUpdate()=>!MouseOverMod();
        /// <summary>Around the game's sync handlers: see GameBridge.SyncUpdateStarting.</summary>
        static void SyncUpdateStarting()
        {
            var session=Instance?.Session;
            if(session?.Active!=true)return;
            session.TestBridge?.SyncUpdateStarting();
        }
        static void SyncUpdateEnded()
        {
            var session=Instance?.Session;
            if(session?.Active!=true)return;
            session.TestBridge?.SyncUpdateEnded();
        }
        /// <summary>
        /// GameRunner runs opportunistic simulation work on frames where it does not step. The mod
        /// now calls Update between authoritative steps to keep the renderer interpolating, and
        /// that opportunistic work has no business running there: only Run may touch the
        /// simulation. It is a UI-side optimisation, so skipping it costs nothing.
        /// </summary>
        static bool SkipSimIdleWork()=>Instance?.Session.Active!=true;
        static bool MaxSteps(ref int __result)
        {if(Instance?.Session.Active!=true)return true;__result=1;return false;}

        /// <summary>
        /// Reports no recomputed clearance chunks while a session is running.
        ///
        /// The pathfinder charges its own step budget for every clearance chunk it had to recompute,
        /// in four places, all of the form <c>stepsLeft -= (RecomputedChunksCount - before) * 25</c>.
        /// Chunk recomputation is a lazy cache, so what it costs depends on what happens to be
        /// cached, and that is not the same on two machines: the client rebuilds its world from the
        /// host's save at every recovery, and the two players look at, hover over and preview
        /// different parts of the map. The budget therefore decides where a step-limited A* search
        /// stops, and the search picks its destination from the candidates it reached — so a
        /// difference of cache warmth, caused by nothing more than where the other player's mouse
        /// is, ends with the two peers sending the same vehicle to two tiles one apart.
        ///
        /// Returning a constant makes every one of those four deltas zero on both peers, which is
        /// the only value both can agree on without sharing a cache. The cost is that a search may
        /// use its full budget in a cache-cold moment instead of being cut short — more work in a
        /// frame, never a different answer.
        /// </summary>
        static MethodInfo updateTasks;
        static PropertyInfo maxStepsPerUpdate;
        static bool pathFindingBudgetPinned;

        /// <summary>
        /// Gives every frame the same pathfinding step budget on both machines.
        ///
        /// The game computes it as <c>MaxStepsPerUpdate + waitingTasks * 25</c> and then drains the
        /// queue while more than five hundred steps are left. That makes the budget depend on how
        /// many searches happen to be waiting, and on a real session those queue lengths were
        /// measured differing between the two peers — three against zero, with budgets of 203850
        /// against 69000. A step-limited search stops where its budget runs out and picks its
        /// destination from the candidates it reached, so different budgets send the same vehicle to
        /// different tiles. Whether the queues first differed for some other reason or not, this term
        /// turns any difference into a larger one, and that is worth removing on its own.
        ///
        /// What it costs: when many vehicles ask for a path at once, the queue no longer buys extra
        /// steps, so paths take a little longer to come back under load. The drain loop is kept, so
        /// the queue is still worked through within a frame — each pass simply shares one fixed
        /// budget instead of an inflated one.
        ///
        /// Everything is resolved once, before anything is replaced. If any of it is missing the
        /// patch is never installed, and if a call ever throws the original method runs instead:
        /// pathfinding failing to run at all would be far worse than an amplified divergence.
        /// </summary>
        static bool PinPathFindingBudget(object __instance)
        {
            if(Instance?.Session.Active!=true||!pathFindingBudgetPinned)return true;
            try
            {
                int steps=(int)maxStepsPerUpdate.GetValue(__instance,null);
                var args=new object[]{steps};
                updateTasks.Invoke(__instance,args);
                steps=(int)args[0];
                for(int pass=0;pass<20&&steps>=500;pass++)
                {
                    args[0]=steps;
                    updateTasks.Invoke(__instance,args);
                    steps=(int)args[0];
                }
                return false;
            }
            catch(Exception e)
            {
                pathFindingBudgetPinned=false;
                Log.Error("CoopFoundry: budget de pathfinding non figé, retour au comportement du jeu. "+e);
                return true;
            }
        }

        /// <summary>
        /// Stops the game deciding on its own when to save, for as long as a session is running.
        ///
        /// Saving is not a read-only act: the pathfinding manager listens for it, throws away
        /// whatever search is in flight, pushes that task back to the front of its queue to start
        /// again, and clears its record of which vehicles had failed to navigate. The game decides
        /// when to do this from the wall clock, so the two machines did it at two different
        /// simulation steps and their vehicles searched for different things from then on. It is the
        /// mechanism behind desyncs that arrive just after a save, roughly five minutes apart — the
        /// game's own autosave interval.
        ///
        /// The host decides instead, and both machines save between the same two simulation steps.
        /// Autosaving is not lost, only moved.
        /// </summary>
        static bool SuppressGameAutosave()
        {
            var plugin=Instance;
            if(plugin?.Session.Active!=true||!plugin.GameAutosaveSuppressed)return true;
            // The mod reaches the game's autosave through this same method when it performs the
            // synchronised one. Without this the prefix would suppress the mod's own save and the
            // session would quietly stop saving altogether.
            if(plugin.PerformingSynchronisedSave)return true;
            // The game has decided it is time. On the host that decision is kept and acted on a
            // frame later, so that both machines save between the same two simulation steps; on the
            // other machine it is dropped, because only one clock may decide.
            if(plugin.Session.Host)plugin.AutosaveRequested=true;
            return false;
        }

        /// <summary>Set when the game asked to autosave and the host deferred it by a frame.</summary>
        internal bool AutosaveRequested{get;set;}

        /// <summary>True only while the mod is deliberately driving the game's autosave itself.</summary>
        internal bool PerformingSynchronisedSave{get;set;}

        /// <summary>
        /// Whether the mod is taking responsibility for autosaving. It gives that responsibility
        /// back the moment it finds it cannot honour it, because a session with no automatic save at
        /// all is worse than one that recovers every so often.
        /// </summary>
        internal bool GameAutosaveSuppressed{get;set;}

        static bool NoChunkRecomputeCharge(ref int __result)
        {if(Instance?.Session.Active!=true)return true;__result=0;return false;}
        void ConfigureDataRootIsolation()
        {
            var explicitRoot=Environment.GetCommandLineArgs().FirstOrDefault(x=>x.StartsWith("--coop-data-root=",StringComparison.OrdinalIgnoreCase));
            if(explicitRoot!=null)redirectedDataRoot=Path.GetFullPath(explicitRoot.Substring(explicitRoot.IndexOf('=')+1).Trim('"'));
            else
            {
                bool created;dataRootMutex=new Mutex(true,"Local\\CoopCaptain-Primary-DataRoot",out created);ownsDataRootMutex=created;
                if(!created)redirectedDataRoot=Path.Combine(GameRoot,"CoopCaptain","local-secondary-data");
            }
            if(redirectedDataRoot!=null)Directory.CreateDirectory(redirectedDataRoot);
        }
        static void TestFileSystem(ref string rootPath){if(redirectedDataRoot!=null)rootPath=redirectedDataRoot;}

        /// <summary>
        /// Number of English strings the game has already materialised. It must still be zero when
        /// the game loads its translation file, otherwise LocalizationManager.TryLoadTranslationsFrom
        /// logs "Some translation was already requested" and the selected language is dropped.
        /// Returns -1 when the field cannot be read, so a game update never turns this into a crash.
        /// </summary>
        internal static int TranslationsRequested()
        {
            try
            {
                var manager=typeof(LocStrFormatted).Assembly.GetType("Mafi.Localization.LocalizationManager",false);
                var field=manager==null?null:AccessTools.Field(manager,"s_enUsData");
                var value=field?.GetValue(null);
                if(value==null)return -1;
                var count=AccessTools.Property(value.GetType(),"Count");
                return count==null?-1:(int)count.GetValue(value,null);
            }
            catch{return -1;}
        }

        void InstallDeferredPatches()
        {
            try
            {
                var before=TranslationsRequested();
                Patch(typeof(MainMenuScreen).GetConstructors().Single(),null,nameof(MenuCreated));
                var scene=typeof(MainMenuScreen).Assembly.GetType("Mafi.Unity.GamePlayScene",true);
                Patch(AccessTools.Method(scene,"Update"),nameof(SceneUpdate),null);
                Patch(AccessTools.Method(GameBridge.RunnerType,"Update"),nameof(RunnerUpdate),null);
                Patch(AccessTools.Method(GameBridge.RunnerType,"performInputUpdate"),nameof(InputUpdate),null);
                Patch(AccessTools.Method(GameBridge.RunnerType,"performSyncUpdate"),nameof(SyncUpdateStarting),nameof(SyncUpdateEnded));
                try
                {
                    var events=typeof(UnityEngine.EventSystems.EventSystem);
                    foreach(var over in events.GetMethods(BindingFlags.Instance|BindingFlags.Public).Where(m=>m.Name=="IsPointerOverGameObject"))
                        Patch(over,null,nameof(PointerOverInterface));
                    Patch(AccessTools.Method(events,"Update"),nameof(InterfaceUpdate),null);
                }
                catch(Exception e){Log.Warning("CoopCaptain: les clics sur le panneau peuvent atteindre le jeu : "+e.Message);}
                Patch(AccessTools.Method(GameBridge.RunnerType,"performSimIdleWorkForUi"),nameof(SkipSimIdleWork),null);
                var adaptive=typeof(InputScheduler).Assembly.GetType("Mafi.Core.Simulation.AdaptiveSimSpeedController",true);
                Patch(AccessTools.Method(adaptive,"ComputeMaxSteps"),nameof(MaxSteps),null);
                var clearance=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.ClearancePathabilityProvider",true);
                Patch(AccessTools.PropertyGetter(clearance,"RecomputedChunksCount"),nameof(NoChunkRecomputeCharge),null);
                // Patched at the moment the game acts, not at the moment it decides. Everything
                // the player configured — their own interval, whether they turned autosaving off at
                // all, and every other condition the game applies — is therefore honoured, instead
                // of being replaced by a number written into the mod.
                var saveManager=typeof(InputScheduler).Assembly.GetType("Mafi.Core.SaveGame.SaveManager",false);
                var autoSaveTrigger=saveManager==null?null:AccessTools.Method(saveManager,"triggerAutoSave");
                if(autoSaveTrigger!=null){Patch(autoSaveTrigger,nameof(SuppressGameAutosave),null);GameAutosaveSuppressed=true;}
                LogSession($"Sauvegarde automatique reprise par le mod : {autoSaveTrigger!=null}. "
                    +"Le réglage de l'hôte (intervalle, ou désactivation) est respecté et s'applique aux deux joueurs. "
                    +"Si false, le jeu garde la sienne et les désynchronisations régulières reviendront.");
                var pathFinding=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",false);
                var simUpdate=pathFinding==null?null:AccessTools.Method(pathFinding,"SimUpdateInternal");
                updateTasks=pathFinding==null?null:AccessTools.Method(pathFinding,"updatePathFindingTasks");
                maxStepsPerUpdate=pathFinding==null?null:AccessTools.Property(pathFinding,"MaxStepsPerUpdate");
                if(simUpdate!=null&&updateTasks!=null&&maxStepsPerUpdate!=null)
                {
                    pathFindingBudgetPinned=true;
                    Patch(simUpdate,nameof(PinPathFindingBudget),null);
                }
                else LogSession("Budget de pathfinding laissé au jeu : "
                    +$"SimUpdateInternal={simUpdate!=null}, updatePathFindingTasks={updateTasks!=null}, "
                    +$"MaxStepsPerUpdate={maxStepsPerUpdate!=null}.");
                Log.Info($"CoopCaptain chargé. Adaptateur 0.8.8 / 0.8.9 ; {(pathFindingBudgetPinned?8:7)} points d'intégration installés.");
                LogSession($"Budget de pathfinding figé : {pathFindingBudgetPinned}.");
                LogSession($"Points d'intégration installés. Traductions demandées avant {before}, après {TranslationsRequested()}.");
                // Written once per session, so that comparing two players' logs answers the question
                // the refusal cannot: not that they differ, but where.
                LogSession("Équipement pris en compte dans le contrôle de compatibilité : "+DescribeEquipment());
            }
            catch(Exception e)
            {
                supported=false;error=Failures.ForUser(e);
                Log.Error("CoopCaptain: "+e);RemoveOurPatches();
            }
        }


        DateTime nextPresence;
        /// <summary>Keeps what Steam friends see in step with the session, every couple of seconds.</summary>
        void UpdatePresence()
        {
            if(DateTime.UtcNow<nextPresence)return;
            nextPresence=DateTime.UtcNow.AddSeconds(2);
            try{ownDescription=DescribeOwnGame();}catch{ownDescription=null;}
            try
            {
                if(Session==null||!Session.Active||Dedicated.Enabled){SteamPresence.Clear();return;}
                int players=Session.PlayerCount;
                string status;
                if(Session.Host)
                    status=Session.Running
                        ?Text.T($"CoopFoundry — héberge une partie coop ({players}/{Session.MaxPlayers} joueurs)",
                                $"CoopFoundry — hosting a co-op game ({players}/{Session.MaxPlayers} players)")
                        :Text.T($"CoopFoundry — salon coop ouvert ({players}/{Session.MaxPlayers} joueurs)",
                                $"CoopFoundry — co-op lobby open ({players}/{Session.MaxPlayers} players)");
                else status=Text.T("CoopFoundry — joue en coopération","CoopFoundry — playing co-op");
                ulong lobby=Session.UsesSteam&&steam!=null?steam.LobbyId:0;
                string group=lobby!=0?lobby.ToString():null;
                // Only the host advertises a way in, only through its Steam lobby, and only while there is room.
                bool room=players<Session.MaxPlayers&&(!Session.Running||Session.AllowJoinInProgress);
                string connect=Session.Host&&lobby!=0&&room?"+connect_lobby "+lobby:null;
                SteamPresence.Show(status,connect,group,group==null?0:players);
            }
            catch{}
        }

        void Update()
        {
            if(pendingPatches){pendingPatches=false;InstallDeferredPatches();}
            if(UnityEngine.Input.GetKeyDown(KeyCode.F10))visible=!visible;
            // Points at whatever you are looking at, for everyone else. Deliberately a key rather
            // than a menu: the moment you want to say "over here" is not a moment for menus.
            if(UnityEngine.Input.GetKeyDown(KeyCode.F9)&&Session?.Running==true)
            {
                if(Session.Ping())error="";
                else error=Text.T("Signalement impossible : la caméra n'a pas pu être lue. "
                    +"Le journal de session en donne la raison exacte.",
                    "Could not point: the camera could not be read. "
                    +"The session log gives the exact reason.");
            }
            if(Dedicated.Enabled)RunDedicated();
            steam?.Pump();
            steamSelfTest?.Pump();
            Session?.Pump();
            Session?.PumpCursor(LocalPlayerName());
            UpdatePresence();
            if(lanScan!=null&&lanScan.IsCompleted)
            {
                try{lanHosts=lanScan.GetAwaiter().GetResult();error=lanHosts.Length==0?Text.T("Aucune partie trouvée sur ce port.","No game found on this port."):"";}
                catch(Exception e){error=Text.T("Recherche LAN : ","LAN search: ")+Failures.ForUser(e);}
                lanScan=null;
            }
            if(favoriteScan!=null&&favoriteScan.IsCompleted)
            {
                try
                {
                    var answers=favoriteScan.GetAwaiter().GetResult();
                    var fresh=new Dictionary<string,LanHost>(StringComparer.OrdinalIgnoreCase);
                    foreach(var favorite in favorites)
                    {
                        if(!LanDiscoveryHost.TryParseServer(favorite,out var host,out var number))continue;
                        // Answers come back from an IP; a favourite may be a host name, so match on the port
                        // and, for a literal IP, on the address too.
                        var hit=answers.FirstOrDefault(a=>a.Port==number&&(a.Address==host||!System.Net.IPAddress.TryParse(host,out _)));
                        if(hit!=null)fresh[favorite]=hit;
                    }
                    favoriteState=fresh;
                }
                catch{}
                favoriteScan=null;
            }
            if(serverScan!=null&&serverScan.IsCompleted)
            {
                try
                {
                    listedServers=serverScan.GetAwaiter().GetResult();
                    error=listedServers.Count==0&&lanHosts.Length==0?Text.T("Aucun serveur trouvé.","No server found."):"";
                }
                catch(Exception e){error=Text.T("Liste des serveurs : ","Server list: ")+Failures.ForUser(e);}
                serverScan=null;
            }
            liveTest?.Update();
        }
        void OnGUI()
        {
            bool repaint=UnityEngine.Event.current.type==EventType.Repaint;
            if(repaint)drawnAreas.Clear();
            try
            {
                EnsureStyles();
                if(repaint)DrawRemoteCursors();
                DrawNotice();
                if(!visible)
                {
                    DrawOpenButton();
                    Covers(openButton);
                    return;
                }
                window.width=Math.Min(PanelWidth,Screen.width-20);window.height=Math.Min(PanelHeight,Screen.height-40);
                // Fixed size: a long line inside must wrap, never stretch the window across the screen.
                window=GUILayout.Window(1594321,window,Draw,"",windowStyle,GUILayout.Width(window.width),GUILayout.Height(window.height));
                window.width=Math.Min(window.width,Math.Min(PanelWidth,Screen.width-20));
                Covers(window);
            }
            finally
            {
                if(repaint){modAreas.Clear();modAreas.AddRange(drawnAreas);}
            }
        }
        /// <summary>Which page of the panel is shown when no session is open.</summary>
        int tab;
        static readonly string[] TabsFr={"Rejoindre","Héberger","Serveurs dédiés","Infos"};
        static readonly string[] TabsEn={"Join","Host","Dedicated servers","About"};
        /// <summary>During a session: the About page instead of the session itself.</summary>
        bool sessionInfo;
        const float PanelWidth=820,PanelHeight=920;

        // ---- The button that opens the panel ----
        //
        // Bottom right by default, out of the way of the game's own bottom-left controls, and moved
        // by dragging it: a press that travels more than a few pixels is a move, not a click.
        Rect openButton;
        bool openButtonLoaded,openButtonDragging;
        Vector2 openButtonGrab,openButtonPressedAt;
        const float OpenButtonWidth=230,OpenButtonHeight=32;
        const int OpenButtonControl=1594322;
        static Rect DefaultOpenButton()=>new Rect(Screen.width-OpenButtonWidth-16,Screen.height-OpenButtonHeight-16,OpenButtonWidth,OpenButtonHeight);
        void SaveOpenButton()
        {
            PlayerPrefs.SetFloat("CoopCaptain.ButtonX",openButton.x/Math.Max(1,Screen.width));
            PlayerPrefs.SetFloat("CoopCaptain.ButtonY",openButton.y/Math.Max(1,Screen.height));
            PlayerPrefs.Save();
        }
        void DrawOpenButton()
        {
            if(!openButtonLoaded)
            {
                openButtonLoaded=true;
                openButton=DefaultOpenButton();
                if(PlayerPrefs.HasKey("CoopCaptain.ButtonX"))
                {
                    openButton.x=PlayerPrefs.GetFloat("CoopCaptain.ButtonX")*Screen.width;
                    openButton.y=PlayerPrefs.GetFloat("CoopCaptain.ButtonY")*Screen.height;
                }
            }
            // Kept on screen whatever the resolution it was placed at.
            openButton.x=Mathf.Clamp(openButton.x,0,Math.Max(0,Screen.width-OpenButtonWidth));
            openButton.y=Mathf.Clamp(openButton.y,0,Math.Max(0,Screen.height-OpenButtonHeight));
            var e=UnityEngine.Event.current;
            switch(e.type)
            {
                case EventType.MouseDown:
                    if(e.button==0&&openButton.Contains(e.mousePosition))
                    {
                        openButtonDragging=false;openButtonGrab=e.mousePosition-openButton.position;
                        openButtonPressedAt=e.mousePosition;GUIUtility.hotControl=OpenButtonControl;e.Use();
                    }
                    break;
                case EventType.MouseDrag:
                    if(GUIUtility.hotControl==OpenButtonControl)
                    {
                        if((e.mousePosition-openButtonPressedAt).sqrMagnitude>36)openButtonDragging=true;
                        if(openButtonDragging)openButton.position=e.mousePosition-openButtonGrab;
                        e.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if(GUIUtility.hotControl==OpenButtonControl)
                    {
                        GUIUtility.hotControl=0;
                        if(openButtonDragging)SaveOpenButton();else visible=true;
                        openButtonDragging=false;e.Use();
                    }
                    break;
            }
            GUI.Box(openButton,Session?.Active==true?"CoopFoundry · session  [F10]":"CoopFoundry  [F10]",openButtonStyle);
        }

        void Draw(int id)
        {
            GUILayout.Label("COOPFOUNDRY MULTIPLAYER",titleStyle);
            GUILayout.Label(Text.T("F10 ouvre ou ferme ce menu.  F9 signale l'endroit que vous regardez.",
                "F10 opens and closes this menu.  F9 points at what you are looking at."),mutedStyle);
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.Label("●",Session.Failed?errorStyle:Session.Running?okStyle:warningStyle,GUILayout.Width(16));
            GUILayout.Label(Session.Status,statusStyle,GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();
            if(Session.Active)
                GUILayout.Label(Text.T($"{(Session.Host?"Vous hébergez":"Vous avez rejoint")} — "
                        +$"{(Session.UsesSteam?"par Steam":"par IP directe")}",
                        $"{(Session.Host?"You are hosting":"You joined")} — "
                        +$"{(Session.UsesSteam?"through Steam":"over direct IP")}"),mutedStyle);
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if(Session.Active)
            {
                if(GUILayout.Toggle(!sessionInfo,"Session",tabStyle)&&sessionInfo){sessionInfo=false;scroll=Vector2.zero;}
                if(GUILayout.Toggle(sessionInfo,Text.T("Infos","About"),tabStyle)&&!sessionInfo){sessionInfo=true;scroll=Vector2.zero;}
            }
            else
            {
                var names=Text.T("fr","en")=="fr"?TabsFr:TabsEn;
                for(int i=0;i<names.Length;i++)
                    if(GUILayout.Toggle(tab==i,names[i],tabStyle)&&tab!=i){tab=i;scroll=Vector2.zero;}
            }
            GUILayout.EndHorizontal();
            Separator();
            scroll=GUILayout.BeginScrollView(scroll);
            if(!string.IsNullOrEmpty(compatibilityWarning))GUILayout.Label(Text.T("AVERTISSEMENT — ","WARNING — ")+compatibilityWarning,warningStyle);
            var stale=StaleCopyWarning();
            if(!string.IsNullOrEmpty(stale))GUILayout.Label(Text.T("AVERTISSEMENT — ","WARNING — ")+stale,warningStyle);
            if(ModsFolderUnreadable)
                GUILayout.Label(Text.T("AVERTISSEMENT — ","WARNING — ")
                    +Text.T("CoopFoundry n'a pas pu lire le dossier des mods du jeu. La liste des mods fait partie du contrôle "
                        +"de compatibilité : tant que ce dossier est illisible, les autres joueurs refuseront votre connexion.",
                        "CoopFoundry could not read the game's Mods folder. The mod list is part of the compatibility check, "
                        +"so while that folder cannot be read, other players will refuse your connection."),warningStyle);
            if(!string.IsNullOrEmpty(error))GUILayout.Label(Text.T("ERREUR — ","ERROR — ")+error,errorStyle);
            if(Session.Active){if(sessionInfo)DrawInfoTab();else DrawSessionTab();}
            else switch(tab)
            {
                case 0:DrawJoinTab();break;
                case 1:DrawHostTab();break;
                case 2:DrawServersTab();break;
                default:DrawInfoTab();break;
            }
            GUILayout.EndScrollView();
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if(GUILayout.Button(Text.T("Language: French  →  English","Langue : anglais  →  français"),buttonStyle))Text.Toggle();
            if(GUILayout.Button(Text.T("Fermer  [F10]","Close  [F10]"),buttonStyle))visible=false;
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0,0,window.width,34));
        }

        void DrawSessionTab()
        {
                if(Session.CanStart)
                {
                    GUILayout.Label(Text.T("SALON","LOBBY"),sectionStyle);
                    GUILayout.Label(Text.T($"{Session.PlayerCount} joueur(s) sur {Session.MaxPlayers} :",
                        $"{Session.PlayerCount} of {Session.MaxPlayers} players:"),labelStyle);
                    GUILayout.Label(Text.T("Vous (hôte)","You (host)"),mutedStyle);
                    foreach(var peer in Session.Link.Peers)
                        GUILayout.Label(Text.T($"Joueur {peer.Id} — {peer.LatencyMs} ms",
                            $"Player {peer.Id} — {peer.LatencyMs} ms"),mutedStyle);
                    if(GUILayout.Button(Text.T("Lancer la partie maintenant","Start the game now"),buttonStyle))
                    {
                        try{Session.StartWithCurrentPlayers();error="";}
                        catch(Exception e){error=Failures.ForUser(e);}
                    }
                    Separator();
                }
                GUILayout.Label("SESSION",sectionStyle);
                GUILayout.Label(Text.T($"Trame réseau : {Session.Frame}    Reprises : {Session.Resyncs}    Joueurs : {Session.PlayerCount}",$"Network frame: {Session.Frame}    Recoveries: {Session.Resyncs}    Players: {Session.PlayerCount}"),labelStyle);
                if(Session.Link!=null&&Session.Link.PeerCount>1)
                    foreach(var peer in Session.Link.Peers)
                        GUILayout.Label(Text.T($"Joueur {peer.Id} — {peer.LatencyMs} ms",
                            $"Player {peer.Id} — {peer.LatencyMs} ms"),mutedStyle);
                if(Session.CatchingUp)
                    GUILayout.Label(Text.T($"Rattrapage en cours — {Session.Backlog} trame(s) de retard",
                        $"Catching up — {Session.Backlog} frame(s) behind"),warningStyle);
                if(Session.Link?.LatencyMs>=0)GUILayout.Label(Text.T($"Latence {Session.Link.LatencyMs} ms   ↑ {Session.Link.BytesSent/1048576.0:F1} Mio   ↓ {Session.Link.BytesReceived/1048576.0:F1} Mio",$"Latency {Session.Link.LatencyMs} ms   ↑ {Session.Link.BytesSent/1048576.0:F1} MiB   ↓ {Session.Link.BytesReceived/1048576.0:F1} MiB"),mutedStyle);
                bool showCursors=GUILayout.Toggle(Session.ShowCursors,Text.T("Afficher les curseurs des joueurs","Show player cursors"),toggleStyle);
                if(showCursors!=Session.ShowCursors)
                {
                    Session.ShowCursors=showCursors;
                    PlayerPrefs.SetInt("CoopCaptain.ShowCursors",showCursors?1:0);
                    PlayerPrefs.Save();
                }
                if(!Session.Host&&Session.Running)
                    GUILayout.Label(Session.HostSpeedLimit>0
                        ?Text.T($"Vitesse et pause : les boutons du jeu marchent (jusqu'à ×{Session.HostSpeedLimit}), l'hôte l'applique pour tous.",
                                $"Speed & pause: the game's buttons work (up to ×{Session.HostSpeedLimit}); the host applies them for everyone.")
                        :Text.T("Vitesse et pause : seul l'hôte les règle.","Speed and pause: only the host sets them."),mutedStyle);
                if(!string.IsNullOrEmpty(Session.LastDesyncSummary))GUILayout.Label(Session.LastDesyncSummary,warningStyle);
                if(Session.MarkerIsFresh)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(Session.MarkerText,warningStyle,GUILayout.ExpandWidth(true));
                    if(GUILayout.Button(Text.T("Aller voir","Go there"),buttonStyle,GUILayout.Width(110)))
                    {
                        if(!Session.GoToMarker())
                            error=Text.T("Impossible de déplacer la vue.","Could not move the view.");
                    }
                    GUILayout.EndHorizontal();
                }
                Separator();GUILayout.Label(Text.T("DISCUSSION","CHAT"),sectionStyle);
                foreach(var line in Session.Chat.Skip(Math.Max(0,Session.Chat.Count-6)))GUILayout.Label(line,labelStyle);
                GUILayout.BeginHorizontal();chatText=GUILayout.TextField(chatText,fieldStyle,GUILayout.ExpandWidth(true));
                if(GUILayout.Button(Text.T("Envoyer","Send"),buttonStyle,GUILayout.Width(100)))
                {
                    try{Session.SendChat(chatText);chatText="";error="";}catch(Exception e){error=Failures.ForUser(e);}
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(6);
                if(Session.CanReconnect&&!Session.UsesSteam&&GUILayout.Button(Session.Host?Text.T("Rouvrir le salon IP","Reopen the IP lobby"):Text.T("Se reconnecter par IP","Reconnect over IP"),buttonStyle))Reconnect();
                if(Session.CanReconnect&&Session.UsesSteam&&GUILayout.Button(Text.T("Rouvrir le salon Steam","Reopen the Steam lobby"),buttonStyle))ReconnectSteam();
                if(Session.Failed&&Session.UsesSteam&&!Session.Host)
                    GUILayout.Label(Text.T("Pour revenir, acceptez de nouveau l'invitation Steam de l'hôte. Sa porte reste ouverte "
                        +"tant qu'une place est libre et que « rejoindre en cours » est autorisé.",
                        "To come back, accept the host's Steam invitation again. Their door stays open as long as a place "
                        +"is free and joining in progress is allowed."),mutedStyle);
                if(Session.UsesSteam&&Session.Host&&steam.HasLobby&&GUILayout.Button(Text.T("Inviter un ami via Steam","Invite a friend through Steam"),buttonStyle))
                {try{steam.OpenInviteOverlay();}catch(Exception e){error=Failures.ForUser(e);}}
                if(Session.Host&&Session.Running&&GUILayout.Button(Text.T("Créer un point de reprise","Create a checkpoint"),buttonStyle))
                {
                    try{Session.ForceCheckpoint();error="";}catch(Exception e){error=Failures.ForUser(e);}
                }
                if(GUILayout.Button(Text.T("Quitter la session","Leave the session"),buttonStyle))
                {var main=Session.Main;steam.Leave();Session.Dispose();main.GoToMainMenu(new MainMenuArgs());}
        }

        void DrawJoinTab()
        {
            GUILayout.Label(Text.T("REJOINDRE PAR STEAM","JOIN THROUGH STEAM"),sectionStyle);
            GUILayout.Label(Text.T("Acceptez l'invitation de l'hôte dans Steam, ou cliquez « Rejoindre la partie » sur son nom "
                +"dans votre liste d'amis. Rien à régler ici.",
                "Accept the host's invitation in Steam, or click \"Join game\" on their name in your friends list. "
                +"Nothing to set here."),mutedStyle);
            Separator();
            GUILayout.Label(Text.T("REJOINDRE PAR IP DIRECTE","JOIN OVER DIRECT IP"),sectionStyle);
            GUILayout.Label(Text.T("Bien plus rapide que Steam, mais demande une adresse joignable : "
                +"même réseau, VPN, ou port ouvert chez l'hôte.",
                "Much faster than Steam, but needs a reachable address: same network, VPN, or an open port at the host."),mutedStyle);
            AddressFields();
            GUILayout.BeginHorizontal();
            GUI.enabled=supported;
            if(GUILayout.Button(Text.T("Rejoindre cette adresse","Join this address"),buttonStyle))Open(false);
            GUI.enabled=true;
            if(GUILayout.Button(Text.T("Ajouter aux favoris","Add to favourites"),buttonStyle))AddFavorite();
            GUILayout.EndHorizontal();
            Separator();
            GUILayout.Label(Text.T("RÉSEAU LOCAL","LOCAL NETWORK"),sectionStyle);
            GUI.enabled=lanScan==null;
            if(GUILayout.Button(lanScan==null?Text.T("Chercher une partie sur le réseau local","Look for a game on the local network"):Text.T("Recherche en cours…","Searching…"),buttonStyle))
            {
                if(int.TryParse(port,out int discoveryPort)&&discoveryPort>=1024&&discoveryPort<=65535)lanScan=LanDiscoveryHost.ScanAsync(discoveryPort);
                else error=Text.T("Port attendu : 1024 à 65535.","Port must be between 1024 and 65535.");
            }
            GUI.enabled=true;
            foreach(var host in lanHosts)
            {
                bool chosen=GUILayout.Button(Text.T("Rejoindre ","Join ")+(host.Info!=null?host.Info.Title():host.ToString()),serverButtonStyle,GUILayout.Width(window.width-60));
                if(host.Info!=null)GUILayout.Label(host+(host.Info.Details().Length>0?" — "+host.Info.Details():""),smallStyle);
                if(chosen){address=host.Address;port=host.Port.ToString();Open(false);}
            }
        }

        void AddressFields()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(Text.T("Adresse","Address"),labelStyle,GUILayout.Width(80));address=GUILayout.TextField(address,253,fieldStyle,GUILayout.ExpandWidth(true));
            GUILayout.Label(Text.T("Port","Port"),labelStyle,GUILayout.Width(40));port=GUILayout.TextField(port,5,fieldStyle,GUILayout.Width(80));
            GUILayout.EndHorizontal();
            PasswordField();
        }

        void PasswordField()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(Text.T("Mot de passe","Password"),labelStyle,GUILayout.Width(120));
            password=GUILayout.PasswordField(password,'•',64,fieldStyle,GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();
            GUILayout.Label(Text.T("Facultatif : seulement si la partie est protégée. Tous les joueurs tapent le même.",
                "Optional: only for a protected game. Every player types the same one."),smallStyle);
        }

        void AddFavorite()
        {
            var entry=address.Trim()+":"+port.Trim();
            if(!LanDiscoveryHost.TryParseServer(entry,out _,out _))
                error=Text.T("Adresse ou port invalide (port 1024 à 65535).","Invalid address or port (port 1024 to 65535).");
            else if(!favorites.Contains(entry,StringComparer.OrdinalIgnoreCase))
            {
                favorites.Add(entry);if(favorites.Count>20)favorites.RemoveAt(0);
                SaveFavorites();RefreshFavorites();error="";
            }
        }

        void DrawHostTab()
        {
                GUILayout.Label(Text.T("SAUVEGARDE DE L'HÔTE","HOST'S SAVE"),sectionStyle);
                GUILayout.Label(string.IsNullOrWhiteSpace(save)?Text.T("Aucune sauvegarde sélectionnée","No save selected"):Path.GetFileName(save),mutedStyle);
                GUILayout.BeginHorizontal();
                if(GUILayout.Button(showSaves?Text.T("Masquer les sauvegardes","Hide saves"):Text.T("Choisir une sauvegarde","Choose a save"),buttonStyle)){showSaves=!showSaves;if(showSaves)RefreshSaves();}
                GUILayout.EndHorizontal();
                if(showSaves)
                {
                    save=GUILayout.TextField(save,1024,fieldStyle);
                    foreach(var path in saves.Take(6))if(GUILayout.Button(Path.GetFileName(path),buttonStyle)){save=path;showSaves=false;}
                    if(saves.Length==0)GUILayout.Label(Text.T("Créez une partie solo et sauvegardez-la d'abord.","Start a single-player game and save it first."),mutedStyle);
                }
                Separator();
                // The number of players and whether latecomers are allowed are settings for the
                // session itself, not for the save above them nor for either way of connecting below.
                // They used to sit unlabelled between the two, where they read as part of the save.
                GUILayout.Label(Text.T("RÉGLAGES DE LA PARTIE","GAME SETTINGS"),sectionStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Text.T("Nombre de joueurs","Number of players"),labelStyle,GUILayout.ExpandWidth(true));
                if(GUILayout.Button("−",buttonStyle,GUILayout.Width(32))&&Session.MaxPlayers>2)Session.MaxPlayers--;
                GUILayout.Label(Session.MaxPlayers.ToString(),countStyle,GUILayout.Width(34));
                if(GUILayout.Button("+",buttonStyle,GUILayout.Width(32))&&Session.MaxPlayers<8)Session.MaxPlayers++;
                GUILayout.EndHorizontal();
                GUILayout.Label(Session.MaxPlayers>2
                    ?Text.T($"Vous compris. La partie démarre quand vous appuyez sur « Lancer », ou dès que les {Session.MaxPlayers} joueurs sont là.",
                            $"You included. The game starts when you press Start, or as soon as all {Session.MaxPlayers} are here.")
                    :Text.T("Vous compris. La partie démarre dès que votre ami a rejoint.",
                            "You included. The game starts as soon as your friend joins."),mutedStyle);
                GUILayout.Space(4);
                Session.AllowJoinInProgress=GUILayout.Toggle(Session.AllowJoinInProgress,
                    Text.T("  Autoriser à rejoindre une partie déjà commencée",
                        "  Allow joining a game already in progress"),toggleStyle);
                GUILayout.Label(Session.AllowJoinInProgress
                    ?Text.T("Un joueur déconnecté peut revenir, et une place libérée peut être reprise.",
                            "A disconnected player can come back, and a freed place can be taken.")
                    :Text.T("Salle scellée au lancement : personne ne pourra rejoindre ni revenir.",
                            "Room sealed at launch: nobody can join or come back."),mutedStyle);
                GUILayout.Space(4);
                playersChangeSpeed=GUILayout.Toggle(playersChangeSpeed,
                    Text.T("  Laisser les autres joueurs gérer la vitesse et la pause","  Let the other players control speed and pause"),toggleStyle);
                Session.PlayerSpeedLimit=playersChangeSpeed?3:0;
                GUILayout.Label(playersChangeSpeed
                    ?Text.T("Leurs boutons de vitesse (×1 à ×3) et la pause s'appliquent pour tous (le menu Échap reste local).",
                            "Their speed buttons (×1 to ×3) and pause apply for everyone (the Escape menu stays local).")
                    :Text.T("Vous seul réglez la vitesse et la pause.","Only you set the speed and pause."),mutedStyle);
                GUILayout.Space(4);
                bool smooth=GUILayout.Toggle(Session.SmoothPace,
                    Text.T("  Simulation fluide (recommandé)","  Smooth simulation (recommended)"),toggleStyle);
                if(smooth!=Session.SmoothPace){Session.SmoothPace=smooth;PlayerPrefs.SetInt("CoopCaptain.SmoothPace",smooth?1:0);}
                GUILayout.Label(Session.SmoothPace
                    ?Text.T("À vitesse normale, un pas de simulation à la fois, comme la 0.7.1 : image nette, constructions réactives. "
                        +"En ×2 et ×3, plusieurs pas par échange pour atteindre la vitesse demandée.",
                        "At normal speed, one simulation step at a time, as in 0.7.1: clean picture, responsive building. "
                        +"At ×2 and ×3, several steps per exchange so the chosen speed is reached.")
                    :Text.T("Mode rapide : plusieurs pas à la fois pour vraiment atteindre ×2 et ×3. "
                        +"En contrepartie : petits sauts d'image, clignotements et un peu de latence en construisant.",
                        "Fast mode: several steps at once to really reach ×2 and ×3. "
                        +"In exchange: small jumps, flicker and some lag when building."),mutedStyle);

                Separator();GUILayout.Label(Text.T("INVITER PAR STEAM","INVITE THROUGH STEAM"),sectionStyle);
                GUILayout.Label(steam.Available
                    ?(string.IsNullOrEmpty(steam.Status)
                        ?Text.T("Crée un salon privé et ouvre votre liste d'amis. Invitez-en autant que la partie en accepte.",
                                "Creates a private lobby and opens your friends list. Invite as many as the game allows.")
                        :steam.Status)
                    :Text.T("Steam hors ligne — utilisez la connexion IP directe.","Steam offline — use a direct IP connection."),mutedStyle);
                GUI.enabled=supported&&steam.Available&&!steam.Busy;
                if(GUILayout.Button(steam.Busy?Text.T("Préparation du salon Steam…","Preparing the Steam lobby…"):Text.T("Inviter des amis Steam…","Invite Steam friends…"),buttonStyle))OpenSteamHost();
                GUI.enabled=steam.Available&&steamSelfTest?.Running!=true;
                if(GUILayout.Button(steamSelfTest?.Running==true
                    ?Text.T("Test en cours…","Test running…")
                    :Text.T("Vérifier Steam, sauvegarde comprise (test local)",
                            "Check Steam, save included (local test)"),buttonStyle))
                {
                    steamSelfTest=steamSelfTest??new SteamSelfTest();
                    // The save chosen above is put through the transport too, because that is the
                    // slowest and heaviest part of a real Steam session and the one nothing had ever
                    // exercised. The copy it makes is staged and deleted like any other.
                    steamSelfTest.Start(LogSession,save,Path.Combine(GameRoot,"CoopCaptain","sessions","selftest"));
                }
                GUI.enabled=true;
                if(steamSelfTest!=null&&!string.IsNullOrEmpty(steamSelfTest.Status))
                    GUILayout.Label(steamSelfTest.Status,
                        steamSelfTest.Finished?(steamSelfTest.Passed?okStyle:errorStyle):mutedStyle);
                GUILayout.BeginVertical(infoStyle);
                GUILayout.Label(Text.T("Steam transmet la sauvegarde bien plus lentement qu'une connexion IP directe : "
                    +"quelques minutes au lieu de quelques secondes sur une grande île. C'est le relais de Steam "
                    +"qui impose ce rythme, pas le mod. L'avancement s'affiche à l'écran ; le jeu n'est pas bloqué.",
                    "Steam sends the save far more slowly than a direct IP connection: minutes instead of seconds on "
                    +"a large island. That pace is Steam's relay, not the mod. Progress is shown on screen; the game "
                    +"is not stuck."),mutedStyle);
                GUILayout.EndVertical();

                Separator();GUILayout.Label(Text.T("HÉBERGER PAR IP DIRECTE","HOST OVER DIRECT IP"),sectionStyle);
                GUILayout.Label(Text.T("Les autres joueurs doivent pouvoir joindre votre adresse : même réseau, VPN, ou port ouvert "
                    +"(TCP et UDP) sur votre box.",
                    "The other players must be able to reach your address: same network, VPN, or an open port "
                    +"(TCP and UDP) on your router."),mutedStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Text.T("Écouter sur","Listen on"),labelStyle,GUILayout.Width(100));bind=GUILayout.TextField(bind,64,fieldStyle,GUILayout.ExpandWidth(true));
                GUILayout.Label(Text.T("Port","Port"),labelStyle,GUILayout.Width(40));port=GUILayout.TextField(port,5,fieldStyle,GUILayout.Width(80));
                GUILayout.EndHorizontal();
                PasswordField();
                GUI.enabled=supported;
                if(GUILayout.Button(Text.T("Héberger ici","Host here"),buttonStyle))Open(true);
                GUI.enabled=true;
                GUILayout.Space(8);
                GUILayout.BeginVertical(infoStyle);
                GUILayout.Label(Text.T("L'hôte partage automatiquement sa sauvegarde et reste la référence si les parties divergent. Sans mot de passe, la clé est négociée toute seule.","The host shares their save automatically and stays the reference if the games drift apart. Without a password, the key is negotiated on its own."),mutedStyle);
                GUILayout.EndVertical();
        }

        void DrawServersTab()
        {
                GUILayout.Label(Text.T("SERVEURS DÉDIÉS","DEDICATED SERVERS"),sectionStyle);
                GUILayout.Label(Text.T("Serveurs annoncés sur Steam, et parties du réseau local sur le port ci-dessous.",
                    "Servers listed on Steam, and games on the local network on the port below."),mutedStyle);
                GUI.enabled=supported&&serverScan==null&&lanScan==null;
                if(GUILayout.Button(serverScan!=null||lanScan!=null?Text.T("Recherche en cours…","Searching…"):Text.T("Chercher des serveurs","Look for servers"),buttonStyle))
                    SearchServers();
                if(visible&&!favoritesAsked&&!Session.Active){favoritesAsked=true;RefreshFavorites();}
                if(!visible)favoritesAsked=false;
                if(favorites.Count>0)
                {
                    GUILayout.Label(Text.T("Favoris :","Favourites:"),labelStyle);
                    foreach(var favorite in favorites.ToArray())
                    {
                        GUILayout.BeginHorizontal();
                        favoriteState.TryGetValue(favorite,out var state);
                        var text=state?.Info!=null?state.Info.Title()
                            :state!=null?favorite+Text.T(" — en ligne"," — online")
                            :favoriteScan!=null?favorite+Text.T(" — interrogation…"," — asking…")
                            :favorite+Text.T(" — ne répond pas"," — not answering");
                        GUI.enabled=supported&&(state?.Info==null||state.Info.Protocol==Wire.Protocol);
                        if(GUILayout.Button(text,serverButtonStyle,GUILayout.Width(window.width-80)))
                        {
                            LanDiscoveryHost.TryParseServer(favorite,out var host,out var number);
                            address=host;port=number.ToString();
                            if(state?.Info?.Password==true&&string.IsNullOrEmpty(password))
                                error=Text.T("Ce serveur demande un mot de passe : tapez-le ci-dessous, puis « Rejoindre cette adresse ».",
                                    "This server needs a password: type it below, then press Join this address.");
                            else Open(false);
                        }
                        GUI.enabled=true;
                        if(GUILayout.Button("✕",buttonStyle,GUILayout.Width(32))){favorites.Remove(favorite);SaveFavorites();}
                        GUILayout.EndHorizontal();
                        if(state?.Info!=null&&state.Info.Details().Length>0)GUILayout.Label(state.Info.Details(),smallStyle);
                    }
                }
                foreach(var listed in listedServers.Take(12))
                {
                    GUI.enabled=supported&&listed.Protocol==Wire.Protocol;
                    bool chosen=GUILayout.Button(listed.Title(),serverButtonStyle,GUILayout.Width(window.width-40));
                    if(listed.Details().Length>0)GUILayout.Label(listed.Details(),smallStyle);
                    if(chosen)
                    {
                        address=listed.Address;port=listed.Port.ToString();
                        if(listed.Password&&string.IsNullOrEmpty(password))
                            error=Text.T("Ce serveur demande un mot de passe : tapez-le ci-dessous, puis « Rejoindre cette adresse ».",
                                "This server needs a password: type it below, then press Join this address.");
                        else Open(false);
                    }
                }
                GUI.enabled=true;
                Separator();
                GUILayout.Label(Text.T("AJOUTER UN SERVEUR","ADD A SERVER"),sectionStyle);
                AddressFields();
                GUILayout.BeginHorizontal();
                if(GUILayout.Button(Text.T("Ajouter aux favoris","Add to favourites"),buttonStyle))AddFavorite();
                GUI.enabled=supported;
                if(GUILayout.Button(Text.T("Rejoindre","Join"),buttonStyle))Open(false);
                GUI.enabled=true;
                GUILayout.EndHorizontal();
                GUILayout.Space(6);
                GUILayout.BeginVertical(infoStyle);
                GUILayout.Label(Text.T("Un serveur dédié fait tourner l'île en permanence, sans PC d'hôte. Il se met en pause quand "
                    +"personne n'est connecté et pendant qu'un joueur charge l'île.",
                    "A dedicated server runs the island all the time, without a host PC. It pauses when nobody is "
                    +"connected and while a player is loading the island."),mutedStyle);
                GUILayout.EndVertical();
        }

        void DrawInfoTab()
        {
            GUILayout.Label("COOPFOUNDRY MULTIPLAYER",sectionStyle);
            InfoLine(Text.T("Version","Version"),ModVersion);
            InfoLine(Text.T("Auteur","Author"),"Knight-HD");
            InfoLine(Text.T("Testeur","Tester"),"Atomic");
            InfoLine(Text.T("Jeu testé","Tested game"),"Captain of Industry 0.8.8 / 0.8.9");
            InfoLine(Text.T("Protocole réseau","Network protocol"),Wire.Protocol.ToString());
            Separator();
            GUILayout.Label(Text.T("VOTRE ÉQUIPEMENT","YOUR EQUIPMENT"),sectionStyle);
            GUILayout.Label(DescribeEquipment(),labelStyle);
            GUILayout.Label(Text.T("Tous les joueurs doivent avoir exactement la même ligne, sinon la connexion est refusée.",
                "Every player must have exactly the same line, otherwise the connection is refused."),warningStyle);
            Separator();
            GUILayout.Label(Text.T("RACCOURCIS","SHORTCUTS"),sectionStyle);
            InfoLine("F10",Text.T("ouvre ou ferme ce menu","opens or closes this menu"));
            InfoLine("F9",Text.T("signale aux autres l'endroit que vous regardez","points out to the others what you are looking at"));
            InfoLine(Text.T("Bouton CoopFoundry","CoopFoundry button"),Text.T("ouvre ce menu ; faites-le glisser pour le déplacer",
                "opens this menu; drag it to move it"));
            if(GUILayout.Button(Text.T("Remettre le bouton en bas à droite","Put the button back at the bottom right"),buttonStyle))
            {openButton=DefaultOpenButton();SaveOpenButton();}
            Separator();
            GUILayout.Label(Text.T("JOURNAUX","LOGS"),sectionStyle);
            GUILayout.Label(Text.T("En cas de problème, envoyez le journal de session :","If something goes wrong, send the session log:"),mutedStyle);
            GUILayout.Label(sessionLogPath??"",smallStyle);
        }

        void InfoLine(string name,string value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(name,labelStyle,GUILayout.Width(190));
            GUILayout.Label(value,statusStyle,GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();
        }

        static string ModVersion=>typeof(Plugin).Assembly.GetName().Version.ToString(3);
        Texture2D UiTexture(Color32 color)
        {
            var texture=new Texture2D(1,1,TextureFormat.RGBA32,false);
            // Without this, Unity destroys the texture when a scene is loaded — which this mod does
            // on every save transfer — while the style object holding it survives. The styles then
            // point at destroyed textures and everything loses its background for good.
            texture.hideFlags=HideFlags.HideAndDontSave;
            texture.SetPixel(0,0,color);texture.Apply();uiTextures.Add(texture);return texture;
        }

        /// <summary>
        /// Paints every state of a style with the same background.
        ///
        /// A GUIStyle has eight of them, and IMGUI picks between them: a window that has been clicked
        /// is drawn "on", a control under the pointer "hover", the one with keyboard focus "focused".
        /// Setting only `normal` leaves the other seven as whatever the game's own skin uses — which
        /// is why this menu had a proper dark panel until the moment it was touched, and then turned
        /// into the default transparent window with a white outline until it was closed and reopened.
        /// </summary>
        static void PaintAllStates(GUIStyle style,Texture2D background)
        {
            style.normal.background=background;style.onNormal.background=background;
            style.hover.background=background;style.onHover.background=background;
            style.active.background=background;style.onActive.background=background;
            style.focused.background=background;style.onFocused.background=background;
        }

        /// <summary>The same for text, so a focused or pressed control does not change colour.</summary>
        static void PaintAllText(GUIStyle style,Color32 color)
        {
            style.normal.textColor=color;style.onNormal.textColor=color;
            style.hover.textColor=color;style.onHover.textColor=color;
            style.active.textColor=color;style.onActive.textColor=color;
            style.focused.textColor=color;style.onFocused.textColor=color;
        }

        Texture2D panelTexture;

        void EnsureStyles()
        {
            // Not just "have styles been built", but "are the textures they point at still alive".
            // A destroyed texture reads as null through Unity's overloaded operator, and the styles
            // outlive it, so testing the style alone left the menu permanently flat after a load.
            if(windowStyle!=null&&panelTexture!=null)return;
            if(windowStyle!=null)
            {
                foreach(var texture in uiTextures)if(texture!=null)Destroy(texture);
                uiTextures.Clear();
            }
            var panel=UiTexture(new Color32(52,58,70,252));panelTexture=panel;
            var input=UiTexture(new Color32(31,37,48,255));
            var button=UiTexture(new Color32(101,117,143,255));var hover=UiTexture(new Color32(120,139,168,255));var active=UiTexture(new Color32(78,91,113,255));
            var info=UiTexture(new Color32(45,51,63,255));var line=UiTexture(new Color32(70,79,94,255));
            var cyan=new Color32(0,235,255,255);var white=new Color32(244,247,252,255);var muted=new Color32(174,187,207,255);
            windowStyle=new GUIStyle(GUI.skin.window);windowStyle.padding=new RectOffset(14,14,12,14);
            windowStyle.border=new RectOffset(0,0,0,0);
            PaintAllStates(windowStyle,panel);
            titleStyle=new GUIStyle(GUI.skin.label){fontSize=22,fontStyle=UnityEngine.FontStyle.Bold,alignment=TextAnchor.MiddleCenter};titleStyle.normal.textColor=cyan;
            sectionStyle=new GUIStyle(GUI.skin.label){fontSize=16,fontStyle=UnityEngine.FontStyle.Bold};sectionStyle.normal.textColor=cyan;sectionStyle.margin=new RectOffset(0,0,8,2);
            labelStyle=new GUIStyle(GUI.skin.label){fontSize=15,wordWrap=true};labelStyle.normal.textColor=white;
            mutedStyle=new GUIStyle(labelStyle);mutedStyle.normal.textColor=muted;
            statusStyle=new GUIStyle(labelStyle){fontStyle=UnityEngine.FontStyle.Bold};statusStyle.normal.textColor=white;
            warningStyle=new GUIStyle(labelStyle){fontStyle=UnityEngine.FontStyle.Bold};warningStyle.normal.textColor=new Color32(255,196,92,255);
            errorStyle=new GUIStyle(labelStyle){fontStyle=UnityEngine.FontStyle.Bold};errorStyle.normal.textColor=new Color32(255,112,112,255);
            buttonStyle=new GUIStyle(GUI.skin.button){fontSize=15,fixedHeight=32};
            PaintAllStates(buttonStyle,button);PaintAllText(buttonStyle,white);
            buttonStyle.hover.background=hover;buttonStyle.onHover.background=hover;buttonStyle.focused.background=hover;buttonStyle.onFocused.background=hover;
            buttonStyle.active.background=active;buttonStyle.onActive.background=active;
            fieldStyle=new GUIStyle(GUI.skin.textField){fontSize=15,fixedHeight=32};fieldStyle.padding=new RectOffset(8,8,5,4);
            PaintAllStates(fieldStyle,input);PaintAllText(fieldStyle,white);
            infoStyle=new GUIStyle(GUI.skin.box);infoStyle.padding=new RectOffset(9,9,7,7);
            infoStyle.border=new RectOffset(0,0,0,0);PaintAllStates(infoStyle,info);
            separatorStyle=new GUIStyle(GUI.skin.box);separatorStyle.margin=new RectOffset(0,0,7,4);
            separatorStyle.border=new RectOffset(0,0,0,0);PaintAllStates(separatorStyle,line);
            noticeBoxStyle=new GUIStyle(GUI.skin.box);noticeBoxStyle.padding=new RectOffset(16,16,11,11);
            noticeBoxStyle.border=new RectOffset(0,0,0,0);
            PaintAllStates(noticeBoxStyle,UiTexture(new Color32(38,44,56,244)));
            noticeStyle=new GUIStyle(GUI.skin.label){fontSize=15,wordWrap=true,alignment=TextAnchor.MiddleCenter};
            noticeStyle.normal.textColor=new Color32(255,208,116,255);
            countStyle=new GUIStyle(labelStyle){fontSize=17,fontStyle=UnityEngine.FontStyle.Bold,alignment=TextAnchor.MiddleCenter};
            toggleStyle=new GUIStyle(GUI.skin.toggle){fontSize=15,wordWrap=true};
            PaintAllText(toggleStyle,white);
            toggleStyle.hover.textColor=cyan;toggleStyle.onHover.textColor=cyan;
            okStyle=new GUIStyle(labelStyle){fontStyle=UnityEngine.FontStyle.Bold};
            okStyle.normal.textColor=new Color32(126,224,150,255);
            tabStyle=new GUIStyle(buttonStyle){fontSize=15,fixedHeight=34,fontStyle=UnityEngine.FontStyle.Bold};
            tabStyle.onNormal.background=active;tabStyle.onHover.background=active;tabStyle.onActive.background=active;tabStyle.onFocused.background=active;
            tabStyle.onNormal.textColor=cyan;tabStyle.onHover.textColor=cyan;tabStyle.onActive.textColor=cyan;tabStyle.onFocused.textColor=cyan;
            openButtonStyle=new GUIStyle(buttonStyle){fontSize=14,alignment=TextAnchor.MiddleCenter,fixedHeight=OpenButtonHeight};
            serverButtonStyle=new GUIStyle(buttonStyle){fixedHeight=34,wordWrap=false,clipping=TextClipping.Clip,alignment=TextAnchor.MiddleLeft};
            serverButtonStyle.padding=new RectOffset(10,10,4,4);
            smallStyle=new GUIStyle(mutedStyle){fontSize=13,wordWrap=true};
            smallStyle.margin=new RectOffset(12,4,0,6);
            cursorNameStyle=new GUIStyle(GUI.skin.label)
            {
                fontSize=12,
                fontStyle=UnityEngine.FontStyle.Bold,
                wordWrap=false,
                alignment=TextAnchor.MiddleLeft,
                padding=new RectOffset(7,6,2,2),
            };
            cursorNameStyle.normal.textColor=Color.white;
            cursorNameStyle.normal.background=UiTexture(new Color32(20,25,33,220));
            cursorArrowTexture=BuildCursorArrowTexture();
        }

        static readonly Color[] CursorPalette=new[]
        {
            new Color(0.24f,0.82f,1.00f,1f), // 0: Host — sky cyan
            new Color(1.00f,0.62f,0.18f,1f), // 1: Player 1 — warm orange
            new Color(0.32f,0.92f,0.52f,1f), // 2: Player 2 — emerald
            new Color(0.76f,0.52f,1.00f,1f), // 3: Player 3 — violet
            new Color(1.00f,0.42f,0.54f,1f), // 4: Player 4 — coral
            new Color(1.00f,0.90f,0.28f,1f), // 5: Player 5 — gold
            new Color(0.98f,0.50f,0.86f,1f), // 6: Player 6 — pink
            new Color(0.64f,0.96f,0.28f,1f), // 7: Player 7 — lime
        };

        string cachedPlayerName;
        string LocalPlayerName()
        {
            if(!string.IsNullOrEmpty(cachedPlayerName))return cachedPlayerName;
            try
            {
                if(SteamClient.IsValid&&!string.IsNullOrWhiteSpace(SteamClient.Name))
                    return cachedPlayerName=SteamClient.Name.Trim();
            }
            catch{}
            return Session!=null&&Session.Host?Text.T("Hôte","Host"):Text.T("Joueur","Player");
        }

        Texture2D BuildCursorArrowTexture()
        {
            // 20x20 classic pointer arrow with tip at top-left (0,0), dark outline and white fill
            // so GUI.color tints the arrow cleanly per player.
            const int w=20,h=20;
            // Rows from top (y=0) to bottom (y=19): 'B'=black outline, 'W'=white fill, '.'=transparent
            string[] rows=
            {
                "BB..................",
                "BWB.................",
                "BWWB................",
                "BWWWB...............",
                "BWWWWB..............",
                "BWWWWWB.............",
                "BWWWWWWB............",
                "BWWWWWWWB...........",
                "BWWWWWWWWB..........",
                "BWWWWWWWWWB.........",
                "BWWWWWWWWWWB........",
                "BWWWWWWBBBBBB.......",
                "BWWWBWWB............",
                "BWWB.BWWB...........",
                "BWB..BWWB...........",
                "BB....BWWB..........",
                "......BWWB..........",
                ".......BB...........",
                "....................",
                "....................",
            };
            var tex=new Texture2D(w,h,TextureFormat.RGBA32,false){hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point};
            for(int row=0;row<h;row++)
            {
                int ty=h-1-row; // Texture2D y=0 is bottom
                for(int col=0;col<w;col++)
                {
                    char c=rows[row][col];
                    Color px=c=='W'?Color.white:(c=='B'?new Color(0.05f,0.07f,0.09f,0.95f):Color.clear);
                    tex.SetPixel(col,ty,px);
                }
            }
            tex.Apply();
            uiTextures.Add(tex);
            return tex;
        }

        void DrawRemoteCursors()
        {
            if(Session==null||!Session.ShowCursors||!Session.Running||cursorArrowTexture==null)return;
            var cursors=Session.RemoteCursors;
            if(cursors.Count==0)return;
            var now=DateTime.UtcNow;
            var prevColor=GUI.color;
            foreach(var cursor in cursors)
            {
                if(!Session.TryProjectCursorToScreen(cursor,out float sx,out float sy))continue;
                if(sx<-40||sy<-40||sx>Screen.width+40||sy>Screen.height+40)continue;
                double age=(now-cursor.UpdatedAt).TotalSeconds;
                double maxAge=Session.CursorLifetime.TotalSeconds;
                float fade=age>maxAge-1.0?(float)Math.Max(0.0,maxAge-age):1f;
                if(fade<=0.02f)continue;

                var accent=CursorPalette[cursor.Owner%CursorPalette.Length];
                accent.a=fade;
                GUI.color=accent;
                GUI.DrawTexture(new Rect(sx,sy,20f,20f),cursorArrowTexture);

                var content=new GUIContent(cursor.Name);
                var size=cursorNameStyle.CalcSize(content);
                float lx=sx+16f,ly=sy+14f;
                if(lx+size.x+6f>Screen.width)lx=sx-size.x-6f;
                if(ly+size.y+4f>Screen.height)ly=sy-size.y-4f;

                GUI.color=new Color(1f,1f,1f,fade);
                GUI.Label(new Rect(lx,ly,size.x+4f,size.y),content,cursorNameStyle);
                // Small colored accent bar on the left of the name badge
                GUI.color=accent;
                GUI.DrawTexture(new Rect(lx,ly,3f,size.y),Texture2D.whiteTexture);
            }
            GUI.color=prevColor;
        }

        /// <summary>
        /// A band across the top of the screen while the mod is making somebody wait.
        ///
        /// It is drawn whether or not the mod's menu is open, because a player whose game has just
        /// stopped answering for ten seconds concludes it has crashed — and does not go looking
        /// through menus to find out otherwise. Ten seconds is what a catch-up measured, twice, in
        /// the session logs, on top of about thirty for the load.
        /// </summary>
        void DrawNotice()
        {
            // Below the game's top bar (resources, power, population), which it used to cover.
            var top=Math.Max(120f,Screen.height*0.105f);
            var width=Math.Min(760,Screen.width-40);
            var left=(Screen.width-width)/2;
            var notice=Session?.Notice;
            if(!string.IsNullOrEmpty(notice))
            {
                var height=noticeStyle.CalcHeight(new GUIContent(notice),width-32)+22;
                var where=new Rect(left,top,width,height);
                GUI.Box(where,GUIContent.none,noticeBoxStyle);
                GUI.Label(where,notice,noticeStyle);
                Covers(where);
                top+=height+8;
            }
            DrawMarkerBand(left,top,width);
        }

        /// <summary>
        /// Somebody pointing at a place, across the top of the screen, with the button to go and look.
        ///
        /// This lived only inside the mod's menu, so a player with the menu closed — which is how a
        /// player plays — never saw that anyone had pointed at anything. The whole point of the key
        /// is to say "over here" in the moment, and the moment does not survive somebody being asked
        /// to open a menu to hear it.
        /// </summary>
        void DrawMarkerBand(float left,float top,float width)
        {
            if(Session?.MarkerIsNew!=true)return;
            var text=Session.MarkerText+$"   ({Session.MarkerSecondsLeft} s)";
            var buttonWidth=124f;
            var height=Math.Max(34f,noticeStyle.CalcHeight(new GUIContent(text),width-buttonWidth-48)+20);
            var band=new Rect(left,top,width,height);
            GUI.Box(band,GUIContent.none,noticeBoxStyle);
            Covers(band);
            GUI.Label(new Rect(left+16,top,width-buttonWidth-40,height),text,noticeStyle);
            var button=new Rect(left+width-buttonWidth-14,top+(height-28)/2,buttonWidth,28);
            if(GUI.Button(button,Text.T("Aller voir","Go there"),buttonStyle))
            {
                if(!Session.GoToMarker())
                    error=Text.T("Impossible de déplacer la vue.","Could not move the view.");
            }
        }
        void Separator()=>GUILayout.Box(GUIContent.none,separatorStyle,GUILayout.Height(1),GUILayout.ExpandWidth(true));
        bool dedicatedStarted;
        DateTime dedicatedNextTry=DateTime.MinValue;

        /// <summary>
        /// Opens the island and the lobby by itself, and reopens them if the session ever ends. A
        /// machine running this has nobody sitting at it, so it has to be the thing that never gives
        /// up rather than the thing that waits to be told.
        /// </summary>
        void RunDedicated()
        {
            if(!supported||Session==null)return;
            if(Session.Active&&!Session.Failed)return;
            if(DateTime.UtcNow<dedicatedNextTry)return;
            dedicatedNextTry=DateTime.UtcNow.AddSeconds(15);

            if(!dedicatedStarted)
            {
                dedicatedStarted=true;
                LogSession("Serveur dédié demandé : "+Dedicated.Describe());
            }
            else LogSession("Serveur dédié : la session précédente s'est terminée, réouverture.");

            try
            {
                if(Session.Main==null||Session.Main.CurrentScene.HasValue
                    &&Session.Main.CurrentScene.Value.GetType().Name!="MainMenuScene")
                {
                    LogSession("Serveur dédié : en attente du menu principal avant d'ouvrir le salon.");
                    return;
                }
                RefreshSaves();
                var chosen=Dedicated.ResolveSave(saves,LogSession);
                if(chosen==null)return;
                save=chosen;bind=Dedicated.Bind;port=Dedicated.Port.ToString();
                Session.MaxPlayers=Dedicated.Players;
                Session.AllowJoinInProgress=Dedicated.JoinInProgress;
                fingerprint=ComputeFingerprint();token="";
                Session.Open(true,bind,Dedicated.Port,token,save,fingerprint);
                LogSession($"Serveur dédié ouvert sur {bind}:{Dedicated.Port} — "
                    +$"{Dedicated.Players} joueur(s) maximum, rejoindre en cours : {Dedicated.JoinInProgress}"
                    +(Dedicated.JoinInProgress?"":" (--coop-closed)")+".");
            }
            catch(Exception e)
            {
                error=Failures.ForUser(e);
                LogSession("Serveur dédié : ouverture impossible — "+Failures.Technical(e));
            }
        }

        void Open(bool host)
        {
            try
            {
                error="";
                if(!int.TryParse(port,out int number)||number<1024||number>65535)throw new ArgumentException("Port attendu : 1024 à 65535.");
                if(Session.Main==null)throw new InvalidOperationException(Text.T("Revenez au menu principal avant d'ouvrir une session.","Return to the main menu before opening a session."));
                if(Session.Main.CurrentScene.HasValue&&Session.Main.CurrentScene.Value.GetType().Name!="MainMenuScene")
                    throw new InvalidOperationException("Ouvrez une session depuis le menu principal.");
                fingerprint=ComputeFingerprint();token=ServerPassword.ToToken(password);
                Session.Open(host,host?bind:address,number,token,save,fingerprint);
                PlayerPrefs.SetString("CoopCaptain.Address",address);PlayerPrefs.SetString("CoopCaptain.Bind",bind);
                PlayerPrefs.SetString("CoopCaptain.Port",port);
                if(host)PlayerPrefs.SetString("CoopCaptain.Save",save);PlayerPrefs.Save();
            }
            catch(Exception e){error=Failures.ForUser(e);Log.Error("CoopCaptain: "+e);}
        }
        void SaveFavorites()
        {
            PlayerPrefs.SetString("CoopCaptain.Favorites",string.Join("|",favorites.ToArray()));PlayerPrefs.Save();
        }
        void RefreshFavorites()
        {
            if(favoriteScan!=null||favorites.Count==0)return;
            favoriteScan=LanDiscoveryHost.QueryAsync(favorites);
        }

        /// <summary>What this game, when it hosts, tells a player who asks (favourites, LAN search).</summary>
        ServerListing DescribeOwnGame()
        {
            var session=Session;
            if(session==null||!session.Active||!session.Host)return null;
            string name;
            try{name=SteamClient.IsValid?Text.T("Partie de ","Game of ")+SteamClient.Name:"CoopFoundry";}catch{name="CoopFoundry";}
            var bridge=session.TestBridge;
            return new ServerListing
            {
                Name=name,Version=typeof(Plugin).Assembly.GetName().Version.ToString(),Protocol=Wire.Protocol,
                Password=!string.IsNullOrEmpty(token)&&!session.UsesSteam,
                Players=session.PlayerCount,MaxPlayers=session.MaxPlayers,Running=session.Running,
                Paused=bridge!=null&&bridge.Paused,Speed=bridge==null?0:bridge.Sim.SimSpeedMult,
            };
        }

        /// <summary>Steam's server list, the local network and the favourites, together.</summary>
        void SearchServers()
        {
            error="";
            RefreshFavorites();
            if(steam.Available)
            {
                try{serverScan=ServerListing.QueryAsync();}
                catch(Exception e){error=Text.T("Liste des serveurs : ","Server list: ")+Failures.ForUser(e);}
            }
            else listedServers=new List<ServerListing>();
            if(int.TryParse(port,out int discoveryPort)&&discoveryPort>=1024&&discoveryPort<=65535)lanScan=LanDiscoveryHost.ScanAsync(discoveryPort);
        }
        void OpenSteamHost()
        {
            try
            {
                error="";
                if(Session.Main==null)throw new InvalidOperationException(Text.T("Revenez au menu principal avant d'ouvrir une session.","Return to the main menu before opening a session."));
                if(Session.Main.CurrentScene.HasValue&&Session.Main.CurrentScene.Value.GetType().Name!="MainMenuScene")throw new InvalidOperationException("Ouvrez une session depuis le menu principal.");
                fingerprint=ComputeFingerprint();token=Wire.NewToken();Session.OpenSteam(true,default(SteamId),token,save,fingerprint);
                try{steam.CreateAndInvite(token,Session.MaxPlayers);}catch{Session.Dispose();throw;}
                PlayerPrefs.SetString("CoopCaptain.Save",save);PlayerPrefs.Save();
            }
            catch(Exception e){error=Failures.ForUser(e);Log.Error("CoopCaptain Steam: "+e);}
        }
        void JoinSteam(SteamId host,string secret)
        {pendingSteamHost=host;pendingSteamToken=secret;TryPendingSteamJoin();}
        void SteamFailed(string message)
        {
            error=message;
            if(Session.Active&&Session.UsesSteam&&!Session.Running)Session.Dispose();
        }
        void TryPendingSteamJoin()
        {
            if(!pendingSteamHost.IsValid||Session?.Main==null)return;
            try
            {
                if(Session.Active)
                {
                    if(!Session.Failed)throw new InvalidOperationException("Quittez la session actuelle avant d'accepter une autre invitation Steam.");
                    Session.Dispose();
                }
                if(Session.Main.CurrentScene.HasValue&&Session.Main.CurrentScene.Value.GetType().Name!="MainMenuScene")throw new InvalidOperationException("Revenez au menu principal pour rejoindre l'invitation Steam.");
                fingerprint=ComputeFingerprint();token=pendingSteamToken;var host=pendingSteamHost;pendingSteamHost=default(SteamId);pendingSteamToken=null;
                Session.OpenSteam(false,host,token,"",fingerprint);visible=true;error="";
            }
            catch(Exception e){error=Failures.ForUser(e);visible=true;Log.Error("CoopCaptain Steam: "+e);}
        }
        void ReconnectSteam()
        {
            try
            {
                error="";
                fingerprint=ComputeFingerprint();token=Wire.NewToken();
                Session.ReconnectSteam(token,fingerprint);
            }
            catch(Exception e){error=Failures.ForUser(e);Log.Error("CoopCaptain: "+e);}
        }
        void Reconnect()
        {
            try
            {
                error="";
                if(!int.TryParse(port,out int number)||number<1024||number>65535)throw new ArgumentException("Port attendu : 1024 à 65535.");
                fingerprint=ComputeFingerprint();Session.Reconnect(Session.Host?bind:address,number,token,fingerprint);
            }
            catch(Exception e){error=Failures.ForUser(e);Log.Error("CoopCaptain: "+e);}
        }
        void RefreshSaves()
        {
            try
            {
                var path=Session.Main?.FileSystemHelper.GetDirPath(FileType.GameSave,false);
                saves=path!=null&&Directory.Exists(path)?Directory.GetFiles(path,"*.save",SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).ToArray():Array.Empty<string>();
            }
            catch(Exception e){error=Failures.ForUser(e);}
        }
        /// <summary>
        /// Where the game keeps its own mods, for this instance.
        ///
        /// Asked of the game rather than assumed, because a second instance started for local testing
        /// is redirected to its own data folder and has its own mods beside its own saves. The saves
        /// folder is the one path the game will name for us, so the mods folder is taken from beside
        /// it rather than from the user profile.
        /// </summary>
        string GameModsDirectory()
        {
            // Three ways of finding the same folder, because failing to find it is not harmless: the
            // mods are part of the compatibility fingerprint, so a machine where this returns nothing
            // computes a different fingerprint from one where it works, and is refused by every
            // player for a reason nobody can see. Asking the game is the accurate way - it accounts
            // for a second instance redirected to its own data folder - but it only answers once the
            // game has built its file system, so the other two cover the moments it has not.
            foreach(var root in CandidateDataRoots())
            {
                if(string.IsNullOrEmpty(root))continue;
                try
                {
                    var mods=Path.Combine(root,"Mods");
                    if(Directory.Exists(mods))return mods;
                }
                catch{}
            }
            Log.Warning("CoopCaptain: dossier des mods du jeu introuvable. Les autres joueurs refuseront la connexion, "
                +"car la liste des mods fait partie du contrôle de compatibilité.");
            return null;
        }

        IEnumerable<string> CandidateDataRoots()
        {
            string fromGame=null;
            try
            {
                var saves=Session.Main?.FileSystemHelper.GetDirPath(FileType.GameSave,false);
                if(!string.IsNullOrEmpty(saves))
                    fromGame=Path.GetDirectoryName(Path.GetFullPath(saves).TrimEnd(Path.DirectorySeparatorChar));
            }
            catch(Exception e){Log.Warning("CoopCaptain: le jeu n'a pas donné son dossier de données : "+e.Message);}
            if(fromGame!=null)yield return fromGame;
            if(redirectedDataRoot!=null)yield return redirectedDataRoot;
            string profile=null;
            try{profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Captain of Industry");}
            catch{}
            if(profile!=null)yield return profile;
        }

        /// <summary>
        /// What every player must have in common, as one hash.
        ///
        /// It describes CONTENT, never location. CoopFoundry can be installed in the game's Mods
        /// folder, in BepInEx/plugins, or in both, and which one starts it depends on load order -
        /// so hashing "the folder I was loaded from" made two players with the identical version
        /// disagree, and told them they had different versions. The mod now contributes exactly one
        /// thing: the bytes of the assembly that is actually running.
        ///
        /// Everything else that can change the simulation is covered where it lives: other BepInEx
        /// plugins, the game's own mods, and the DLCs. The game's assemblies and version are
        /// deliberately left out - a different game version warns but is allowed to try.
        /// </summary>
        internal byte[] ComputeFingerprint()
        {
            using(var data=new MemoryStream())using(var writer=new BinaryWriter(data,Encoding.UTF8,true))
            using(var sha=SHA256.Create())
            {
                writer.Write("CoopFoundry/9/content-not-location");

                // Us, once, as the version of the assembly that is actually running. Not its file:
                // Assembly.Location is empty when a loader hands the runtime bytes rather than a
                // path, and a check that depends on how we were loaded is the mistake this whole
                // hash was rewritten to stop making. The version is what the refusal message
                // promises players will be compared, and it cannot vary by install location.
                writer.Write("coopfoundry");
                writer.Write(typeof(Plugin).Assembly.GetName().Version.ToString());

                // Other BepInEx plugins. CoopAddons lives here and changes what vehicles may do, so
                // it has to match; our own two files are excluded, having been counted above.
                HashTree(writer,sha,Path.Combine(GameRoot,"BepInEx","plugins"),"bepinex-plugins",
                    name=>name=="CoopCaptain.dll"||name=="CoopCaptain.Bootstrap.dll");

                // The game's own mods. Without these a player missing one received the whole save,
                // waited through the transfer, and was then thrown out by the game itself.
                // CoopFoundry's own mod folder is skipped for the same reason as above.
                var mods=GameModsDirectory();
                if(mods==null)writer.Write("game-mods/unreadable");
                else HashTree(writer,sha,mods,"game-mods",null,"CoopFoundry");

                HashTree(writer,sha,Path.Combine(GameRoot,"DLCs"),"dlcs",null);

                writer.Flush();return Wire.Hash(data.ToArray());
            }
        }

        /// <summary>
        /// Hashes every DLL under a folder, by path relative to it so that the result does not depend
        /// on where the game is installed, in an order fixed by that path so that two machines walk
        /// the same list in the same sequence.
        /// </summary>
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

        /// <summary>
        /// The game mods this instance has, for telling a player what to match. Names only - the
        /// fingerprint is what decides, and it compares contents, not names.
        /// </summary>
        string staleCopyWarning;

        /// <summary>
        /// Looks for another copy of this mod, of a different version, installed elsewhere.
        ///
        /// CoopFoundry is installed in two places at once: BepInEx/plugins, so that the connection
        /// screen exists before any save is loaded, and the game's own Mods folder, which is what the
        /// mod site installs. They are the same assembly and must be the same version - but they are
        /// updated by different means, so one can be left behind, and the game will happily run the
        /// older of the two. That is a silent half-update: the mod starts, the menu appears, and the
        /// only symptom is a connection refused by a host whose compatibility fingerprint differs.
        ///
        /// A player cannot be expected to work that out, so it is said here, with both paths.
        /// </summary>
        string equipment;

        /// <summary>
        /// Everything that enters the compatibility fingerprint, written out so two players can read
        /// their own screens and see which of them has what.
        ///
        /// The refusal can only say "you are not equipped identically": the fingerprint is one hash,
        /// and by the time it is compared the other machine's contents are not ours to know. So each
        /// side is told its own list instead, in the same order and the same words, which makes the
        /// difference findable by reading rather than by sending logs back and forth. It is also
        /// written to the session log at startup, for when somebody asks for help anyway.
        /// </summary>
        internal string DescribeEquipment()
        {
            if(equipment!=null)return equipment;
            var parts=new List<string>();
            parts.Add("CoopFoundry "+typeof(Plugin).Assembly.GetName().Version);
            parts.Add(Text.T("greffons : ","plugins: ")+Join(ListNames(Path.Combine(GameRoot,"BepInEx","plugins"),"*.dll",
                name=>name=="CoopCaptain.dll"||name=="CoopCaptain.Bootstrap.dll")));
            var mods=GameModsDirectory();
            parts.Add(Text.T("mods : ","mods: ")+(mods==null
                ? Text.T("dossier illisible","folder unreadable")
                : Join(ListNames(mods,"*.dll",null,"CoopFoundry"))));
            parts.Add(Text.T("DLC : ","DLCs: ")+ListNames(Path.Combine(GameRoot,"DLCs"),"*.dll",null).Count);
            return equipment=string.Join(" | ",parts.ToArray());
        }

        static string Join(List<string> names)
        {
            return names.Count==0?Text.T("aucun","none"):string.Join(", ",names.ToArray());
        }

        /// <summary>The distinct file names under a folder, by the same rules the fingerprint uses.</summary>
        static List<string> ListNames(string folder,string pattern,Func<string,bool> skipFile,string skipFolder=null)
        {
            var names=new List<string>();
            if(!Directory.Exists(folder))return names;
            try
            {
                var root=Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
                foreach(var path in Directory.GetFiles(folder,pattern,SearchOption.AllDirectories))
                {
                    var relative=Path.GetFullPath(path).Substring(root.Length).Replace(Path.DirectorySeparatorChar,'/');
                    if(skipFolder!=null&&relative.StartsWith(skipFolder+"/",StringComparison.OrdinalIgnoreCase))continue;
                    var name=Path.GetFileName(relative);
                    if(skipFile!=null&&skipFile(name))continue;
                    if(!names.Contains(name))names.Add(name);
                }
            }
            catch(Exception e){Log.Warning("CoopCaptain: "+folder+" illisible : "+e.Message);}
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        string StaleCopyWarning()
        {
            if(staleCopyWarning!=null)return staleCopyWarning;
            staleCopyWarning="";
            try
            {
                var running=typeof(Plugin).Assembly.GetName().Version;
                var places=new List<string>();
                var plugins=Path.Combine(GameRoot,"BepInEx","plugins");
                if(Directory.Exists(plugins))places.AddRange(Directory.GetFiles(plugins,"CoopCaptain.dll",SearchOption.AllDirectories));
                var mods=GameModsDirectory();
                if(mods!=null)places.AddRange(Directory.GetFiles(mods,"CoopCaptain.dll",SearchOption.AllDirectories));
                foreach(var path in places)
                {
                    // The archive carries a Manual-install folder - the same files, meant to be
                    // copied by hand - and the mod site unpacks it into the mod folder along with
                    // everything else. Those are a payload, not an installation: the game never
                    // loads them, and counting them would warn about a copy nobody is running.
                    if(path.IndexOf("Manual-install",StringComparison.OrdinalIgnoreCase)>=0)continue;
                    Version other;
                    try{other=AssemblyName.GetAssemblyName(path).Version;}catch{continue;}
                    if(other==running)continue;
                    staleCopyWarning=Text.T(
                        "Deux versions de CoopFoundry sont installées : "+running+" et "+other+" dans "+path
                        +". Le jeu peut démarrer la mauvaise, et vous serez refusé par les autres joueurs. Mettez les deux emplacements à jour.",
                        "Two versions of CoopFoundry are installed: "+running+" and "+other+" in "+path
                        +". The game may start the wrong one, and other players will refuse you. Update both locations.");
                    Log.Warning("CoopCaptain: "+staleCopyWarning);
                    break;
                }
            }
            catch(Exception e){Log.Warning("CoopCaptain: copies installées illisibles : "+e.Message);}
            return staleCopyWarning;
        }

        string gameModsDescription;

        /// <summary>
        /// The game mods this instance has, for telling a player what the other one must match.
        /// Empty when there are none, so that nothing is said when there is nothing to say.
        ///
        /// Computed once: this is read while drawing, and walking a directory on every frame to
        /// produce a string that cannot change during a session would be a waste the player pays for.
        /// Names only - the fingerprint is what decides, and it compares contents, not names.
        /// </summary>
        internal bool ModsFolderUnreadable { get; private set; }

        internal string DescribeGameMods()
        {
            if(gameModsDescription!=null)return gameModsDescription;
            var mods=GameModsDirectory();
            // Said rather than left blank. An empty list reads as "no mods", which is a perfectly
            // ordinary state; not being able to look is a different thing entirely, and it is the
            // thing that gets you refused by everyone with no explanation.
            if(mods==null){ModsFolderUnreadable=true;return gameModsDescription="";}
            try
            {
                var names=Directory.GetDirectories(mods).Select(Path.GetFileName)
                    .Where(n=>!string.Equals(n,"CoopFoundry",StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n=>n,StringComparer.Ordinal).ToArray();
                return gameModsDescription=names.Length==0?"":string.Join(", ",names);
            }
            catch(Exception e){Log.Warning("CoopCaptain: liste des mods illisible : "+e.Message);return gameModsDescription="";}
        }
        void OnDestroy()
        {
            SteamPresence.Clear();steam?.Dispose();Session?.Dispose();RemoveOurPatches();
            foreach(var texture in uiTextures)if(texture!=null)Destroy(texture);uiTextures.Clear();panelTexture=null;
            if(ownsDataRootMutex)try{dataRootMutex?.ReleaseMutex();}catch(ApplicationException){}
            dataRootMutex?.Dispose();if(Instance==this)Instance=null;
            if(bootstrapObject==gameObject)bootstrapObject=null;
        }
    }
}
