using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Mafi.Core.Input;
using Mafi.Core.Simulation;

namespace CoopCaptain
{
    /// <summary>
    /// CoopFoundry dedicated server: hosts an island with nobody sitting at it.
    ///
    /// It is the ordinary CoopFoundry host - the same Session, Link, Wire and GameBridge source files
    /// as the mod, compiled with COOP_SERVER - driven by a loop instead of by Unity's frames, on top
    /// of a game opened without Unity (HeadlessGame). Players join it exactly like a player-hosted
    /// game, by IP or through LAN discovery; to them the server is simply a host who never builds.
    ///
    /// Runs on the GAME'S OWN Mono runtime, started by CoopFoundryServer.exe (src/Server/Launcher).
    /// .NET Framework cannot load the game's netstandard 2.1 assemblies, and modern .NET can, but no
    /// Harmony build available offline runs on it, and Harmony is needed for the simulation patches
    /// and for mods. Mono also means the server executes the simulation with the same runtime as the
    /// players' games.
    ///
    /// The working directory must be the game folder (integrity check, see HeadlessGame).
    /// </summary>
    internal static class ServerMain
    {
        static StreamWriter logFile;
        static readonly object logLock=new object();
        static volatile bool stopRequested;
        static readonly Queue<string> consoleLines=new Queue<string>();

        static void Log(string line)
        {
            var text=DateTime.Now.ToString("HH:mm:ss",CultureInfo.InvariantCulture)+" "+line;
            lock(logLock)
            {
                Console.WriteLine(text);
                try{logFile?.WriteLine(text);logFile?.Flush();}catch{}
            }
        }

        static int Main(string[] args)
        {
            var serverDir=Path.GetDirectoryName(Path.GetFullPath(typeof(ServerMain).Assembly.Location));
            var gameRoot=Directory.GetCurrentDirectory();
            Directory.CreateDirectory(Path.Combine(serverDir,"logs"));
            logFile=new StreamWriter(Path.Combine(serverDir,"logs","server-"+DateTime.Now.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+".log"),false,new UTF8Encoding(false));
            AppDomain.CurrentDomain.UnhandledException+=(s,e)=>
                Log("ERREUR FATALE sur le fil « "+(Thread.CurrentThread.Name??Thread.CurrentThread.ManagedThreadId.ToString())+" » : "
                    +e.ExceptionObject+" ||| Pile du fil : "+new System.Diagnostics.StackTrace(true));
            if(Environment.GetEnvironmentVariable("COOP_TRACE_PF")=="1")
                AppDomain.CurrentDomain.FirstChanceException+=(s,e)=>
                {
                    var trace=(e.Exception.StackTrace??"")+new System.Diagnostics.StackTrace(1,false).ToString();
                    if(trace.Contains("GameplayPPMod")||trace.Contains("CheatPPMod")||trace.Contains("CargoHelicopterMod"))
                        Log("[exc] "+e.Exception.GetType().Name+" : "+e.Exception.Message+" | "+string.Join(" < ",trace.Split((char)10).Take(4).Select(x=>x.Trim()).ToArray()));
                };
            try{return Run(serverDir,gameRoot,args);}
            catch(Exception e)
            {
                Log("ARRÊT SUR ERREUR : "+e);
                return 1;
            }
            finally{lock(logLock){logFile?.Dispose();logFile=null;}}
        }

        static int Run(string serverDir,string gameRoot,string[] args)
        {
            var version=typeof(ServerMain).Assembly.GetName().Version;
            Log($"CoopFoundry serveur dédié {version} — jeu : {gameRoot}");
            if(!File.Exists(Path.Combine(gameRoot,"Captain of Industry.exe")))
                throw new InvalidOperationException("Le dossier courant n'est pas le dossier du jeu : lancez CoopFoundryServer.exe, "
                    +"qui s'y place tout seul, ou indiquez game_root dans server.cfg.");
            var config=ServerConfig.Load(Path.Combine(serverDir,"server.cfg"),args);
            foreach(var warning in config.Warnings)Log("ATTENTION : "+warning);
            Log("Réglages : "+config.Describe());
            Text.UseSettingsFolder(serverDir);

            ServerAddons.InstallUnityLog(Log);
            var dataRoot=config.ResolvedDataRoot;
            if(!string.IsNullOrWhiteSpace(config.DataRoot))ServerModSupport.RedirectProfileTo(dataRoot,Log);
            Directory.CreateDirectory(dataRoot);
            var modsDir=Path.Combine(dataRoot,"Mods");
            var plugin=new Plugin(gameRoot,Directory.Exists(modsDir)?modsDir:null);

            if(config.SteamList)StartSteamForList(Log);
            var dlcInstalled=SteamDlcCheck(config,Log);
            ServerAddons.ApplyBepInExPlugins(gameRoot,Log);
            var mods=new ServerMods(gameRoot,Directory.Exists(modsDir)?modsDir:null,dlcInstalled,Log);
            var loader=new HeadlessGame(gameRoot,dataRoot,mods,Log);

            var session=NewSession(serverDir,config,loader);
            // What a player asking this server directly (favourites, LAN search) is told about it.
            ServerListing description=null;
            LanDiscoveryHost.Describe=()=>description;
            plugin.Session=session;
            Log(ServerPatches.Install(Log));
            Log("Équipement pris en compte dans le contrôle de compatibilité : "+plugin.DescribeEquipment());

            var save=ResolveSave(config,dataRoot);
            if(args.Contains("--check-load"))
            {
                foreach(var arg in args.Where(a=>a.StartsWith("--without=",StringComparison.Ordinal)))
                    foreach(var id in arg.Substring(10).Split(new[]{','},StringSplitOptions.RemoveEmptyEntries))ServerMods.LeftOutForCheck.Add(id.Trim());
                return CheckLoad(loader,save);
            }
            // The island is opened once before anybody may come in. Otherwise a save the server cannot
            // run (a mod it cannot host) is only discovered after it has been sent to the first
            // player, who then sits paused on it until the connection drops.
            Log("Vérification de l'île avant d'ouvrir le serveur (une minute ou deux sur une grande île)…");
            try{if(Environment.GetEnvironmentVariable("COOP_SKIP_PRECHECK")!="1")loader.LoadGame(save);else Log("(diagnostic) vérification préalable sautée.");}
            catch(Exception e)
            {
                var reason=e.GetBaseException().Message;
                Log("L'ÎLE NE PEUT PAS TOURNER SUR CE SERVEUR : "+Path.GetFileName(save)+" — "+reason);
                if(reason.IndexOf("Mafi.Unity",StringComparison.Ordinal)>=0||reason.IndexOf("UnityEngine",StringComparison.Ordinal)>=0)
                    Log("Un mod de cette île a besoin du jeu lui-même (interface ou moteur Unity). Connus : Cheat++, WindPower. "
                        +"Hébergez cette île depuis le jeu, ou choisissez une autre île (save = ... dans server.cfg).");
                Log("Détail : "+e);
                Log("Serveur NON ouvert. Appuyez sur Entrée pour fermer.");
                try{Console.ReadLine();}catch{}
                return 3;
            }
            Log("Île vérifiée : elle tourne sur ce serveur.");
            var fingerprint=plugin.ComputeFingerprint();
            var token=Token(config,serverDir);
            session.Open(true,config.Bind,config.Port,token,save,fingerprint);
            Log($"Serveur « {config.Name} » ouvert sur {config.Bind}:{config.Port}, île {Path.GetFileName(save)}, "
                +$"{config.MaxPlayers} joueur(s) maximum{(token.Length>0?", protégé":"")}. Tapez « help » pour les commandes.");

            Console.CancelKeyPress+=(s,e)=>{e.Cancel=true;stopRequested=true;};
            var input=new Thread(ReadConsole){IsBackground=true,Name="console"};input.Start();

            var commands=new ChatCommands(config,Log);
            var liveTest=args.Contains("--live-test-host")||args.Contains("--live-test-soak")?new ServerLiveTest(gameRoot,args.Contains("--live-test-soak"),Log):null;
            var status=new StatusFile(Path.Combine(serverDir,"server-status.json"));
            var directory=config.SteamList?new ServerDirectory(Log):null;
            if(directory==null)Log("Liste des serveurs Steam désactivée (steam_list = false) : aucune session Steam, "
                +"le compte reste libre de jouer ailleurs. Les joueurs rejoignent par IP ou par la recherche réseau local.");
            DateTime nextAutosave=DateTime.UtcNow.AddMinutes(Math.Max(1,config.AutosaveMinutes));
            DateTime nextSoloStep=DateTime.UtcNow,nextStatus=DateTime.UtcNow,retryAt=DateTime.MinValue;
            string lastSave=save;

            while(!stopRequested)
            {
                UnityStubs.Tick();
                session.Pump();
                if(session.CanStart)
                {
                    // A player-hosted room waits for the host to press start or for the room to fill.
                    // Nobody presses anything here: the first player in starts the game.
                    Log("Premier joueur arrivé : lancement de la partie.");
                    session.StartWithCurrentPlayers();
                }
                if(session.Active&&loader.Current!=null)session.SceneUpdate(loader.Current);

                var bridge=session.TestBridge;
                lock(consoleLines)while(consoleLines.Count>0)commands.Run(consoleLines.Dequeue(),session,bridge,true);
                commands.ReadChat(session,bridge);
                liveTest?.Update(session);

                bool alone=session.Running&&session.PlayerCount<=1&&bridge!=null;
                if(alone&&!config.PauseWhenEmpty&&DateTime.UtcNow>=nextSoloStep)
                {
                    // Nobody to stay in step with, so the server simply advances the island at its
                    // own speed. Anyone arriving is handed the world as it then is.
                    bridge.Run();
                    nextSoloStep=DateTime.UtcNow.AddMilliseconds(Session.SimStepMs/Math.Max(1,bridge.Sim.SimSpeedMult));
                }

                if(config.AutosaveMinutes>0&&DateTime.UtcNow>=nextAutosave)
                {
                    nextAutosave=DateTime.UtcNow.AddMinutes(config.AutosaveMinutes);
                    if(session.Running&&bridge!=null)
                    {
                        if(session.PlayerCount>1){plugin.AutosaveRequested=true;Log("Sauvegarde automatique demandée pour la prochaine trame.");}
                        else if(!config.PauseWhenEmpty){bridge.RequestAutosave();Log("Sauvegarde automatique (serveur seul).");}
                    }
                }

                // A session that has failed (repeated desyncs, a protocol error) is reopened from the
                // server's current state when it has one, so the island's progress is never lost.
                if(session.Failed||!session.Active)
                {
                    if(retryAt==DateTime.MinValue){retryAt=DateTime.UtcNow.AddSeconds(10);Log("Session interrompue ("+session.Status+") ; réouverture dans 10 s.");}
                    else if(DateTime.UtcNow>=retryAt)
                    {
                        retryAt=DateTime.MinValue;
                        try
                        {
                            if(session.CanReconnect){session.Reconnect(config.Bind,config.Port,token,fingerprint);Log("Session rouverte depuis l'état courant du serveur.");}
                            else
                            {
                                session.Dispose();
                                session=NewSession(serverDir,config,loader);plugin.Session=session;
                                lastSave=LatestSave(dataRoot,save);
                                session.Open(true,config.Bind,config.Port,token,lastSave,fingerprint);
                                Log("Session rouverte depuis "+Path.GetFileName(lastSave)+".");
                            }
                        }
                        catch(Exception e){Log("Réouverture impossible : "+e.Message+" ; nouvel essai dans 10 s.");}
                    }
                }

                if(DateTime.UtcNow>=nextStatus)
                {
                    nextStatus=DateTime.UtcNow.AddSeconds(5);
                    status.Write(config,session,bridge,version.ToString());
                    description=Listing(config,session,bridge,version.ToString());
                    directory?.Update(Listing(config,session,bridge,version.ToString()));
                }
                Thread.Sleep(session.Running&&session.PlayerCount>1?1:10);
            }

            Log("Arrêt demandé.");
            var last=session.TestBridge;
            if(last!=null)
            {
                try
                {
                    var exitSave=Path.Combine(dataRoot,"Saves",Path.GetFileNameWithoutExtension(save)+"-serveur-"
                        +DateTime.Now.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+".save");
                    Directory.CreateDirectory(Path.GetDirectoryName(exitSave));
                    last.Save(exitSave);
                    Log("État final sauvegardé : "+exitSave);
                }
                catch(Exception e){Log("Sauvegarde finale impossible : "+e.Message);}
            }
            session.Dispose();
            directory?.Dispose();
            try{if(Steamworks.SteamClient.IsValid)Steamworks.SteamClient.Shutdown();}catch{}
            return 0;
        }

        /// <summary>
        /// --check-load: opens the island and runs it for a few hundred steps, without waiting for a
        /// player, then stops. Tells an operator straight away whether this island and its mods can
        /// run on the server, instead of when the first player arrives.
        /// </summary>
        static int CheckLoad(HeadlessGame loader,string save)
        {
            try
            {
                loader.LoadGame(save);
                if(Environment.GetEnvironmentVariable("COOP_CHECK_RELOAD")=="1"){Log("Deuxième chargement (diagnostic)…");loader.LoadGame(save);}
                var bridge=new GameBridge(loader.Current.Resolver,loader.Current.Resolver.Resolve(GameBridge.RunnerType),null);
                bridge.QueuePause(false);
                long first=bridge.Step;
                for(int i=0;i<300;i++){UnityStubs.Tick();bridge.Run();}
                Log($"VÉRIFICATION RÉUSSIE : île chargée et simulée du pas {first} au pas {bridge.Step}.");
                return 0;
            }
            catch(Exception e)
            {
                Log("VÉRIFICATION ÉCHOUÉE : "+e);
                return 2;
            }
        }

        static Session NewSession(string serverDir,ServerConfig config,HeadlessGame loader)
            =>new Session(Path.Combine(serverDir,"sessions"),Log)
            {
                Main=loader,
                // Session counts the host as a player; the server is the host and plays nobody.
                MaxPlayers=config.MaxPlayers+1,
                AllowJoinInProgress=config.JoinInProgress,
                // Players' own speed buttons arrive as "/speed n" in the chat (Session.ForwardSpeedRequest),
                // answered by ChatCommands below.
                PlayerSpeedLimit=config.PlayersCanChangeSpeed?config.MaxSpeed:0,
                SmoothPace=config.SmoothPace,
            };

        static void ReadConsole()
        {
            while(true)
            {
                string line;
                try{line=Console.ReadLine();}catch{return;}
                if(line==null)return; // no console attached (service, redirected input)
                lock(consoleLines)consoleLines.Enqueue(line);
                if(line.Trim().Equals("quit",StringComparison.OrdinalIgnoreCase)||line.Trim().Equals("stop",StringComparison.OrdinalIgnoreCase))stopRequested=true;
            }
        }

        static string Token(ServerConfig config,string serverDir)
        {
            if(!string.IsNullOrWhiteSpace(config.TokenFile))
            {
                var path=Path.IsPathRooted(config.TokenFile)?config.TokenFile:Path.Combine(serverDir,config.TokenFile);
                var token=File.ReadAllText(path).Trim();
                Wire.Token(token);
                return token;
            }
            return ServerPassword.ToToken(config.Password);
        }

        static string ResolveSave(ServerConfig config,string dataRoot)
        {
            var wanted=config.Save;
            if(!string.IsNullOrWhiteSpace(wanted))
            {
                var direct=Path.IsPathRooted(wanted)?wanted:Path.Combine(dataRoot,"Saves",wanted);
                if(File.Exists(direct))return Path.GetFullPath(direct);
                if(File.Exists(direct+".save"))return Path.GetFullPath(direct+".save");
            }
            var saves=Directory.Exists(Path.Combine(dataRoot,"Saves"))
                ?Directory.GetFiles(Path.Combine(dataRoot,"Saves"),"*.save",SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).ToArray()
                :new string[0];
            var chosen=Dedicated.ResolveSave(saves,Log);
            if(chosen==null)throw new InvalidOperationException("Aucune sauvegarde à héberger. Copiez une sauvegarde dans "
                +Path.Combine(dataRoot,"Saves")+" et indiquez son nom dans server.cfg (save = ...).");
            return Path.GetFullPath(chosen);
        }

        /// <summary>After a failure without a state in memory: the newest autosave of this island, or the original.</summary>
        static string LatestSave(string dataRoot,string original)
        {
            try
            {
                var folder=Path.Combine(dataRoot,"Saves",Path.GetFileNameWithoutExtension(original));
                if(Directory.Exists(folder))
                {
                    var newest=Directory.GetFiles(folder,"*.save").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    if(newest!=null&&File.GetLastWriteTimeUtc(newest)>File.GetLastWriteTimeUtc(original))return newest;
                }
            }
            catch{}
            return original;
        }

        /// <summary>
        /// The DLC question - the one the game asks before loading a DLC - answered by the local Steam
        /// client, but only when a save actually needs a DLC, and only once. A Steam session shows the
        /// account as in game, and Steam lets an account play on one machine at a time: holding one
        /// for the server's whole life kept its owner from playing anywhere else. So the session is
        /// opened, asked, and closed again straight away, unless the Steam server list (steam_list)
        /// keeps it open anyway. Without Steam no DLC is loaded and the save is refused with its name.
        /// </summary>
        static Func<uint,bool> SteamDlcCheck(ServerConfig config,Action<string> log)
        {
            if(!config.SteamDlcCheck){log("Vérification Steam des DLC désactivée : aucun DLC ne sera chargé.");return null;}
            Dictionary<uint,bool> installed=null;
            return id=>
            {
                if(installed==null)
                {
                    installed=new Dictionary<uint,bool>();
                    bool started=false;
                    try
                    {
                        if(!Steamworks.SteamClient.IsValid){Steamworks.SteamClient.Init(1594320u,true);started=true;}
                        foreach(var record in Mafi.Core.Mods.ModsLoader.PUBLISHED_DLCS)
                            installed[record.SteamAppId]=Steamworks.SteamApps.IsDlcInstalled(record.SteamAppId);
                        log("Steam : DLC installés vérifiés ("+installed.Count(x=>x.Value)+" sur "+installed.Count+")"
                            +(started?" ; session Steam refermée aussitôt.":"."));
                    }
                    catch(Exception e)
                    {
                        log("Steam indisponible ("+e.Message+") : aucun DLC ne sera chargé. Lancez Steam avec un compte possédant le jeu et ses DLC.");
                    }
                    finally{if(started&&!config.SteamList)try{Steamworks.SteamClient.Shutdown();}catch{}}
                }
                return installed.TryGetValue(id,out var yes)&&yes;
            };
        }

        /// <summary>Only for the opt-in Steam server list: a Steam session for the server's whole life.</summary>
        static void StartSteamForList(Action<string> log)
        {
            try
            {
                Steamworks.SteamClient.Init(1594320u,true);
                log("Liste des serveurs : session Steam ouverte (le compte apparaît en jeu tant que le serveur tourne).");
            }
            catch(Exception e){log("Liste des serveurs : Steam indisponible ("+e.Message+"), serveur non listé.");}
        }

        static ServerListing Listing(ServerConfig config,Session session,GameBridge bridge,string version)
            =>new ServerListing
            {
                Name=config.Name,Address=config.PublicAddress,Port=config.Port,Version=version,Protocol=Wire.Protocol,
                Password=config.Password.Length>0||config.TokenFile.Length>0,
                Players=Math.Max(0,session.PlayerCount-1),MaxPlayers=config.MaxPlayers,
                Running=session.Running,Paused=bridge!=null&&bridge.Paused,Speed=bridge==null?0:bridge.Sim.SimSpeedMult,
                Mods=string.Join(", ",bridge?.ThirdPartyMods??new string[0]),
            };

        /// <summary>
        /// Commands typed in the server console, or sent by players in the CoopFoundry chat.
        ///
        /// Chat is the only channel from a player to the server that exists without changing the
        /// protocol, and the client deliberately drops its own pause and speed commands (GameBridge,
        /// "pause and speed are authoritative host controls"). So players ask in the chat and the
        /// server - the host - issues the command itself; it then travels to everyone like any host
        /// action. Chat lines carry no sender id, so this cannot tell players apart: the switch is
        /// all or nothing (players_can_change_speed).
        /// </summary>
        sealed class ChatCommands
        {
            readonly ServerConfig config;
            readonly Action<string> log;
            object lastSeen;

            public ChatCommands(ServerConfig config,Action<string> log){this.config=config;this.log=log;}

            public void ReadChat(Session session,GameBridge bridge)
            {
                var chat=session.Chat;
                if(chat.Count==0)return;
                int start=0;
                if(lastSeen!=null)
                {
                    int index=-1;
                    for(int i=chat.Count-1;i>=0;i--)if(ReferenceEquals(chat[i],lastSeen)){index=i;break;}
                    start=index+1;
                }
                for(int i=start;i<chat.Count;i++)
                {
                    var line=chat[i];
                    const string prefix="Client : ";
                    if(line.StartsWith(prefix,StringComparison.Ordinal))
                    {
                        log("[chat] "+line.Substring(prefix.Length));
                        var text=line.Substring(prefix.Length).Trim();
                        if(text.StartsWith("/"))Run(text.Substring(1),session,bridge,false);
                    }
                }
                lastSeen=chat[chat.Count-1];
            }

            void Reply(Session session,bool fromConsole,string text)
            {
                log("[serveur] "+text);
                if(fromConsole)return;
                try{if(session.PlayerCount>1)session.SendChat(text.Length>300?text.Substring(0,300):text);}catch{}
            }

            public void Run(string line,Session session,GameBridge bridge,bool fromConsole)
            {
                var parts=line.Trim().Split(new[]{' '},2,StringSplitOptions.RemoveEmptyEntries);
                if(parts.Length==0)return;
                var verb=parts[0].ToLowerInvariant();
                var rest=parts.Length>1?parts[1].Trim():"";
                bool control=fromConsole||config.PlayersCanChangeSpeed;
                switch(verb)
                {
                    case "help":
                        Reply(session,fromConsole,fromConsole
                            ?"Commandes : status, players, speed <1-"+config.MaxSpeed+">, pause, resume, save, say <texte>, quit"
                            :Text.T("Commandes : /status, /speed <1-"+config.MaxSpeed+">, /pause, /resume, /save",
                                    "Commands: /status, /speed <1-"+config.MaxSpeed+">, /pause, /resume, /save"));
                        return;
                    case "status":case "players":
                        Reply(session,fromConsole,$"{config.Name} : {session.PlayerCount-1}/{config.MaxPlayers} joueur(s), "
                            +(bridge==null?"île pas encore chargée":$"pas {bridge.Step}, vitesse {bridge.Sim.SimSpeedMult}"
                            +(bridge.Paused?", en pause":""))+" — "+session.Status);
                        return;
                    case "say":
                        if(fromConsole&&rest.Length>0){try{session.SendChat("[serveur] "+rest);}catch(Exception e){log("Message non envoyé : "+e.Message);}}
                        return;
                    case "quit":case "stop":
                        if(fromConsole)stopRequested=true;
                        return;
                }
                if(bridge==null){Reply(session,fromConsole,Text.T("L'île n'est pas encore chargée.","The island is not loaded yet."));return;}
                if(!control){Reply(session,fromConsole,Text.T("Ce serveur ne laisse pas les joueurs changer la vitesse.","This server does not let players change the speed."));return;}
                var scheduler=Scheduler(bridge);
                switch(verb)
                {
                    case "speed":
                        int speed;
                        if(!int.TryParse(rest,out speed)||speed<1||speed>config.MaxSpeed)
                        {Reply(session,fromConsole,Text.T($"Vitesse de 1 à {config.MaxSpeed}.",$"Speed from 1 to {config.MaxSpeed}."));return;}
                        scheduler.ScheduleInputCmd(new GameSpeedChangeCmd(speed));
                        Reply(session,fromConsole,Text.T($"Vitesse {speed}.",$"Speed {speed}."));return;
                    case "pause":
                        if(session.HoldingForLoad){session.SetResumeAfterHold(false);Reply(session,fromConsole,Text.T("Un joueur charge ; la partie restera en pause ensuite.","A player is loading; the game will stay paused afterwards."));return;}
                        scheduler.ScheduleInputCmd(new SetSimPauseStateCmd(true));
                        Reply(session,fromConsole,Text.T("Pause.","Paused."));return;
                    case "resume":case "play":
                        if(session.HoldingForLoad){session.SetResumeAfterHold(true);Reply(session,fromConsole,Text.T("Un joueur charge ; la partie reprendra dès qu'il sera prêt.","A player is loading; the game resumes once they are ready."));return;}
                        scheduler.ScheduleInputCmd(new SetSimPauseStateCmd(false));
                        Reply(session,fromConsole,Text.T("Reprise.","Resumed."));return;
                    case "save":
                        if(Plugin.Instance!=null)Plugin.Instance.AutosaveRequested=true;
                        Reply(session,fromConsole,Text.T("Sauvegarde à la prochaine trame.","Saving on the next frame."));return;
                    default:
                        Reply(session,fromConsole,Text.T("Commande inconnue ; /help.","Unknown command; /help."));return;
                }
            }

            /// <summary>
            /// The game's input queue. A command scheduled here is picked up by Session.CollectLocal
            /// as a host action and travels to every player in the next frame.
            /// </summary>
            static InputScheduler Scheduler(GameBridge bridge)
                =>(InputScheduler)HarmonyLib.AccessTools.Field(typeof(GameBridge),"scheduler").GetValue(bridge);
        }

        /// <summary>
        /// A small JSON file describing the server, rewritten every five seconds. It is what a future
        /// server list (master server) or a hosting panel reads; nothing in CoopFoundry reads it yet.
        /// </summary>
        sealed class StatusFile
        {
            readonly string path;
            public StatusFile(string path){this.path=path;}
            static string J(string s)=>"\""+(s??"").Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n"," ").Replace("\r"," ")+"\"";
            public void Write(ServerConfig config,Session session,GameBridge bridge,string version)
            {
                try
                {
                    var json="{\n"
                        +"  \"name\": "+J(config.Name)+",\n"
                        +"  \"version\": "+J(version)+",\n"
                        +"  \"port\": "+config.Port+",\n"
                        +"  \"password\": "+(config.Password.Length>0?"true":"false")+",\n"
                        +"  \"players\": "+Math.Max(0,session.PlayerCount-1)+",\n"
                        +"  \"max_players\": "+config.MaxPlayers+",\n"
                        +"  \"running\": "+(session.Running?"true":"false")+",\n"
                        +"  \"step\": "+(bridge==null?0:bridge.Step)+",\n"
                        +"  \"speed\": "+(bridge==null?0:bridge.Sim.SimSpeedMult)+",\n"
                        +"  \"paused\": "+(bridge!=null&&bridge.Paused?"true":"false")+",\n"
                        +"  \"mods\": ["+string.Join(", ",(bridge?.ThirdPartyMods??new string[0]).Select(J).ToArray())+"],\n"
                        +"  \"status\": "+J(session.Status)+",\n"
                        +"  \"updated_utc\": "+J(DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture))+"\n}\n";
                    File.WriteAllText(path+".tmp",json,new UTF8Encoding(false));
                    if(File.Exists(path))File.Delete(path);
                    File.Move(path+".tmp",path);
                }
                catch{}
            }
        }
    }
}
