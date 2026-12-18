using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Mafi;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Static;
using Mafi.Core.Entities.Static.Commands;
using Mafi.Core.Entities.Static.Layout;
using Mafi.Core.Terrain;
using Mafi.Core.Input;
using Mafi.Core.Prototypes;
using Mafi.Core.Simulation;
using UnityEngine;

namespace CoopCaptain
{
    // Explicit opt-in integration harness. Never active during a regular game launch.
    internal sealed class LiveTest
    {
        static readonly string RawRole=Environment.GetCommandLineArgs().FirstOrDefault(x=>x.StartsWith("--coop-live-test=",StringComparison.Ordinal))?.Split('=')[1];
        public static readonly string Role=RawRole!=null&&RawRole.StartsWith("host",StringComparison.Ordinal)?"host":RawRole!=null&&RawRole.StartsWith("client",StringComparison.Ordinal)?"client":RawRole;
        public static readonly bool Soak=Environment.GetEnvironmentVariable("COOPFOUNDRY_LIVE_SOAK")=="1"||(RawRole?.EndsWith("-soak",StringComparison.Ordinal)??false)||Environment.GetCommandLineArgs().Contains("--coop-live-soak");
        public static readonly string SourceSave=Environment.GetEnvironmentVariable("COOPFOUNDRY_LIVE_SAVE")??Environment.GetCommandLineArgs().FirstOrDefault(x=>x.StartsWith("--coop-live-save=",StringComparison.Ordinal))?.Substring("--coop-live-save=".Length);
        public static bool Enabled=>Role=="host"||Role=="client";
        public static string Root=>Path.Combine(Plugin.GameRoot,"CoopCaptain","artifacts","live-"+Role);
        readonly Plugin plugin;
        bool opened,injected,finished;
        readonly DateTime started=DateTime.UtcNow;
        DateTime? doneSince;
        long loggedFrame=-1,loggedEpoch=-1;
        readonly HashSet<int> actions=new HashSet<int>();
        readonly List<IInputCommand> checks=new List<IInputCommand>();
        CreateStaticEntityCmd construction;
        IInputCommand deconstruction;
        IInputCommand ignoredClientPause,ignoredClientSpeed;
        BatchCreateStaticEntitiesCmd charcoalConstruction;
        int buildAttempt;
        bool commandsVerified,buildVerified,primaryDeconstructionVerified;
        public LiveTest(Plugin plugin)
        {
            this.plugin=plugin;Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root,"progress.txt"),"");
            if(File.Exists(Path.Combine(Root,"result.txt")))File.Delete(Path.Combine(Root,"result.txt"));
        }
        public void Update()
        {
            if(finished)return;
            try
            {
                if(doneSince.HasValue){if(DateTime.UtcNow-doneSince.Value>TimeSpan.FromSeconds(3))Finish();return;}
                var s=plugin.Session;
                if(DateTime.UtcNow-started>TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("COOP_LIVE_MINUTES"),out var limit)?limit:12))throw new TimeoutException("Live test timed out: "+s.Status);
                if(!opened&&s.Main!=null&&!s.Main.IsInitializingScene)
                {
                    opened=true;
                    var artifacts=Path.Combine(Plugin.GameRoot,"CoopCaptain","artifacts");
                    var source=string.IsNullOrWhiteSpace(SourceSave)?Path.Combine(artifacts,"test-original-copy.save"):SourceSave;
                    s.Open(Role=="host","127.0.0.1",28081,File.ReadAllText(Path.Combine(artifacts,"live-token.txt")).Trim(),source,plugin.ComputeFingerprint());
                    Append("Opened "+Role);
                }
                if(s.Failed)throw new Exception(s.Status);
                if(s.Running&&(s.Frame/50!=loggedFrame||s.Epoch!=loggedEpoch))
                {loggedFrame=s.Frame/50;loggedEpoch=s.Epoch;Append($"Epoch {s.Epoch}, frame {s.Frame}, resyncs {s.Resyncs}");}
                if(!Soak&&s.Running&&s.Epoch==1)ExerciseCommands(s);
                if(!Soak&&Role=="client"&&s.Running&&s.Frame>=250&&!injected)
                {injected=true;s.InjectTestDivergence();Append("Injected client-only pause divergence");}
                // COOP_SOAK_SPEED / COOP_SOAK_FRAMES: the same diagnostics as the dedicated server's soak.
                if(Soak&&Role=="host"&&s.Running&&s.Epoch==1&&s.Frame>=5&&actions.Add(-5)&&int.TryParse(Environment.GetEnvironmentVariable("COOP_SOAK_SPEED"),out var soakSpeed)&&soakSpeed>1)
                {s.TestBridge.QueueTestCommand(new GameSpeedChangeCmd(soakSpeed));Append("Soak speed "+soakSpeed);}
                if(Soak&&Role=="host"&&s.Epoch>1)throw new Exception("Soak failed: a recovery happened ("+s.LastDesyncReason+")");
                if(Soak&&Role=="host"&&s.Running&&s.Epoch==1&&s.Frame>=(int.TryParse(Environment.GetEnvironmentVariable("COOP_SOAK_FRAMES"),out var soakFrames)&&soakFrames>2000?soakFrames:2000))
                {
                    if(!doneSince.HasValue){File.WriteAllText(Path.Combine(Root,"result.txt"),"PASS: old-save synchronization soak reached 2000 frames without resynchronization.");doneSince=DateTime.UtcNow;}
                }
                if(Role=="host"&&s.Running&&s.Epoch>=2&&s.Frame>=300&&!s.AwaitingAck)
                {
                    if(!doneSince.HasValue){File.WriteAllText(Path.Combine(Root,"result.txt"),"PASS: two game instances, snapshot transfer, 250+300 frames, bidirectional commands, forced divergence and host resynchronization.");doneSince=DateTime.UtcNow;}
                    if(DateTime.UtcNow-doneSince.Value>TimeSpan.FromSeconds(3))Finish();
                }
                if(Role=="client"&&s.Running&&(Soak||s.Epoch>=2)&&File.Exists(Path.Combine(Path.GetDirectoryName(Root),"live-host","result.txt")))
                {
                    if(!doneSince.HasValue){File.WriteAllText(Path.Combine(Root,"result.txt"),Soak?"PASS: client remained synchronized with the host for the 2000-frame old-save soak.":"PASS: client received the host checkpoint and resumed after injected divergence.");doneSince=DateTime.UtcNow;}
                    if(DateTime.UtcNow-doneSince.Value>TimeSpan.FromSeconds(4))Finish();
                }
            }
            catch(Exception e)
            {
                File.WriteAllText(Path.Combine(Root,"result.txt"),"FAIL: "+e);
                Append("FAIL: "+e.Message);Finish();
            }
        }
        void ExerciseCommands(Session session)
        {
            var bridge=session.TestBridge;
            void At(int frame,Func<IInputCommand> command)
            {if(session.Frame>=frame&&actions.Add(frame)){var cmd=bridge.QueueTestCommand(command());checks.Add(cmd);Append("Queued "+cmd.GetType().Name);}}
            var entities=bridge.Resolver.Resolve<EntitiesManager>();
            var named=entities.GetAllEntitiesOfType<Entity>().Where(e=>e is IObjectWithCustomTitle).OrderBy(e=>e.Id.ToString(),StringComparer.Ordinal).First();
            if(Role=="client")
            {
                At(10,()=>new SetEntityNameCmd(named,"CoopCaptain client"));
                if(session.Frame>=30&&actions.Add(30)){ignoredClientSpeed=bridge.QueueTestCommand(new GameSpeedChangeCmd(2));Append("Queued client speed command that must be ignored");}
                if(session.Frame>=35&&actions.Add(35)){ignoredClientPause=bridge.QueueTestCommand(new SetSimPauseStateCmd(true));Append("Queued client pause command that must be ignored");}
                if(session.Frame>=80&&!buildVerified)ExerciseConstruction(bridge,entities,session.Frame);
            }
            else
            {
                At(70,()=>new SetEntityNameCmd(named,"CoopCaptain host"));
                At(40,()=>new GameSpeedChangeCmd(2));
                At(50,()=>new SetSimPauseStateCmd(true));
                At(60,()=>new SetSimPauseStateCmd(false));
            }
            if(session.Frame>=110&&!commandsVerified)
            {
                foreach(var cmd in checks)if(!cmd.IsProcessedAndSynced||!cmd.ResultSet||cmd.HasError)throw new Exception($"Command failed: {cmd.GetType().Name} (processed={cmd.IsProcessed}, synced={cmd.IsProcessedAndSynced}, result={cmd.ResultSet}, error={cmd.HasError})");
                if(Role=="client"&&(ignoredClientPause==null||ignoredClientSpeed==null||ignoredClientPause.IsProcessed||ignoredClientSpeed.IsProcessed))throw new Exception("Client pause/speed authority filter failed");
                if(bridge.Sim.IsSimPaused)throw new Exception("Simulation stayed paused after the host resume command");
                if(((IObjectWithCustomTitle)named).CustomTitle.ValueOr("")!="CoopCaptain host")throw new Exception("Entity rename did not replicate");
                commandsVerified=true;Append("PASS bidirectional rename, host-authoritative speed/pause and original command callbacks");
            }
            if(Role=="client"&&session.Frame>=240&&!buildVerified)throw new Exception("Construction/deconstruction did not complete in the test window");
        }
        void ExerciseConstruction(GameBridge bridge,EntitiesManager entities,long frame)
        {
            if(primaryDeconstructionVerified)
            {
                ExerciseCharcoalConstruction(bridge,entities);return;
            }
            if(deconstruction!=null)
            {
                if(!deconstruction.IsProcessedAndSynced)return;
                if(!deconstruction.ResultSet||deconstruction.HasError)throw new Exception("Deconstruction failed: "+deconstruction.ErrorMessage);
                primaryDeconstructionVerified=true;Append("PASS client construction and deconstruction");return;
            }
            if(construction!=null)
            {
                if(!construction.IsProcessedAndSynced)return;
                if(construction.ResultSet&&!construction.HasError)
                {
                    if(frame<130)return;
                    Append("Construction succeeded, entity "+construction.Result);
                    Append("Entities: "+string.Join(", ",entities.GetAllEntitiesOfType<Entity>().Select(e=>e.Id+":"+e.Prototype.Id)));
                    deconstruction=bridge.QueueTestCommand(new StartDeconstructionOfStaticEntityCmd(construction.Result,EntityRemoveReason.Remove));return;
                }
                Append("Placement candidate rejected: "+construction.ErrorMessage);construction=null;
            }
            if(buildAttempt>=25)throw new Exception("No valid construction placement in 25 test candidates");
            var db=bridge.Resolver.Resolve<ProtosDb>();
            var proto=db.All<StaticEntityProto>().Where(p=>p.Id.ToString().IndexOf("ResearchLab",StringComparison.OrdinalIgnoreCase)>=0&&p.IsUnlockedAndAvailable).OrderBy(p=>p.Id.ToString(),StringComparer.Ordinal).First();
            var anchor=entities.GetAllEntitiesOfType<ILayoutEntity>().OrderByDescending(e=>e.Prototype.Id.ToString().IndexOf("Vehicle",StringComparison.OrdinalIgnoreCase)>=0).First();
            var terrain=bridge.Resolver.Resolve<TerrainManager>();
            var factory=bridge.Resolver.Resolve<LayoutEntityAddRequestFactory>();
            TileTransform? placement=null;
            // Use the game's read-only placement validators before issuing a real command.
            for(int radius=8;radius<=128&&!placement.HasValue;radius+=8)
            for(int dx=-radius;dx<=radius&&!placement.HasValue;dx+=8)
            for(int dy=-radius;dy<=radius&&!placement.HasValue;dy+=8)
            {
                var xy=anchor.Transform.Position.AddXy(new RelTile2i(dx,dy)).Xy;
                var transform=new TileTransform(new Tile3i(xy,terrain.GetHeight(xy).HeightI.Value));
                var request=factory.CreateRequestFor((ILayoutEntityProto)proto,new EntityAddRequestData(transform));
                try { if(!entities.CanAdd(request).IsError)placement=transform; }
                finally { request.ReturnToPool(); }
            }
            if(!placement.HasValue)throw new Exception("No valid placement found by native validators");
            buildAttempt++;
            construction=new CreateStaticEntityCmd(proto.Id,placement.Value);
            bridge.QueueTestCommand(construction);Append("Trying client construction: "+proto.Id+" "+construction.Transform);
        }

        void ExerciseCharcoalConstruction(GameBridge bridge,EntitiesManager entities)
        {
            if(charcoalConstruction!=null)
            {
                if(!charcoalConstruction.IsProcessedAndSynced)return;
                if(!charcoalConstruction.ResultSet||charcoalConstruction.HasError)
                    throw new Exception("CharcoalMaker batch construction failed: "+charcoalConstruction.ErrorMessage);
                buildVerified=true;Append("PASS client CharcoalMaker BatchCreateStaticEntitiesCmd");return;
            }
            var db=bridge.Resolver.Resolve<ProtosDb>();
            var proto=db.All<StaticEntityProto>().FirstOrDefault(p=>p.Id.ToString().IndexOf("CharcoalMaker",StringComparison.OrdinalIgnoreCase)>=0);
            if(proto==null)throw new Exception("CharcoalMaker prototype not found");
            var anchor=entities.GetAllEntitiesOfType<ILayoutEntity>().OrderByDescending(e=>e.Prototype.Id.ToString().IndexOf("Vehicle",StringComparison.OrdinalIgnoreCase)>=0).First();
            var terrain=bridge.Resolver.Resolve<TerrainManager>();
            var factory=bridge.Resolver.Resolve<LayoutEntityAddRequestFactory>();
            TileTransform? placement=null;
            for(int radius=16;radius<=160&&!placement.HasValue;radius+=8)
            for(int dx=-radius;dx<=radius&&!placement.HasValue;dx+=8)
            for(int dy=-radius;dy<=radius&&!placement.HasValue;dy+=8)
            {
                var xy=anchor.Transform.Position.AddXy(new RelTile2i(dx,dy)).Xy;
                var transform=new TileTransform(new Tile3i(xy,terrain.GetHeight(xy).HeightI.Value));
                var request=factory.CreateRequestFor((ILayoutEntityProto)proto,new EntityAddRequestData(transform));
                try { if(!entities.CanAdd(request).IsError)placement=transform; }
                finally { request.ReturnToPool(); }
            }
            if(!placement.HasValue)throw new Exception("No valid CharcoalMaker placement found");
            var config=new EntityConfigData(proto,bridge.Resolver.Resolve<ConfigSerializationContext>()){Transform=placement.Value};
            charcoalConstruction=new BatchCreateStaticEntitiesCmd(ImmutableArray.Create(config),BuildMiniZippersMode.DeferToProto,false,false,true);
            bridge.QueueTestCommand(charcoalConstruction);Append("Trying client CharcoalMaker batch construction: "+placement.Value);
        }
        void Append(string line)=>File.AppendAllText(Path.Combine(Root,"progress.txt"),DateTime.UtcNow.ToString("O")+" "+line+Environment.NewLine);
        void Finish(){finished=true;Application.Quit();}
    }
}
