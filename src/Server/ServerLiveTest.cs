using System;
using System.IO;
using System.Linq;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Commands;
using Mafi.Core.Simulation;

namespace CoopCaptain
{
    /// <summary>
    /// TEST ONLY (--live-test-host): the server plays the host half of the mod's LiveTest bench, so
    /// that an unmodified game started with --coop-live-test=client exercises the server end to end.
    ///
    /// It mirrors LiveTest.ExerciseCommands' host branch frame for frame - rename at 20, speed 2 at
    /// 40, pause at 50, resume at 60 - and writes CoopCaptain/artifacts/live-host/result.txt once the
    /// client's forced divergence has been repaired (epoch 2) and 300 more frames have passed, which
    /// is the file the client waits for before it declares PASS.
    ///
    /// How to run it: see SERVER-HANDOFF.md, "Test de bout en bout".
    /// </summary>
    internal sealed class ServerLiveTest
    {
        readonly string root;
        readonly Action<string> log;
        readonly System.Collections.Generic.HashSet<int> done=new System.Collections.Generic.HashSet<int>();
        bool passed;
        readonly bool soak;

        public ServerLiveTest(string gameRoot,bool soak,Action<string> log)
        {
            this.log=log;this.soak=soak;
            root=Path.Combine(gameRoot,"CoopCaptain","artifacts","live-host");
            Directory.CreateDirectory(root);
            var result=Path.Combine(root,"result.txt");
            if(File.Exists(result))File.Delete(result);
            log("BANC DE TEST : le serveur joue le rôle d'hôte LiveTest ("+root+").");
        }

        public void Update(Session session)
        {
            var bridge=session.TestBridge;
            if(bridge==null||!session.Running||passed)return;
            if(soak)
            {
                // Mirror of LiveTest's soak: no commands, no forced divergence, 2000 frames in one epoch
                // (four full deterministic checks) with a client started with --coop-live-test=client-soak.
                // COOP_SOAK_SPEED=n plays the soak at that speed (diagnostics of speed-only divergences).
                int soakSpeed;
                if(session.Epoch==1&&int.TryParse(Environment.GetEnvironmentVariable("COOP_SOAK_SPEED"),out soakSpeed)&&soakSpeed>1)
                    At(session,5,()=>{bridge.QueueTestCommand(new GameSpeedChangeCmd(soakSpeed));return "vitesse "+soakSpeed;});
                int soakFrames;
                if(!int.TryParse(Environment.GetEnvironmentVariable("COOP_SOAK_FRAMES"),out soakFrames)||soakFrames<2000)soakFrames=2000;
                if(session.Epoch==1&&session.Frame>=soakFrames)
                {
                    passed=true;
                    File.WriteAllText(Path.Combine(root,"result.txt"),"PASS: dedicated server soak reached 2000 frames without resynchronization.");
                    log("BANC DE TEST (endurance) : 2000 trames sans reprise.");
                }
                else if(session.Epoch>1)throw new InvalidOperationException("Endurance échouée : une reprise a eu lieu ("+session.LastDesyncReason+").");
                return;
            }
            if(session.Epoch==1)
            {
                At(session,70,()=>
                {
                    var entities=bridge.Resolver.Resolve<EntitiesManager>();
                    var named=entities.GetAllEntitiesOfType<Entity>().Where(e=>e is IObjectWithCustomTitle)
                        .OrderBy(e=>e.Id.ToString(),StringComparer.Ordinal).First();
                    bridge.QueueTestCommand(new SetEntityNameCmd(named,"CoopCaptain host"));
                    return "renommage";
                });
                At(session,40,()=>{bridge.QueueTestCommand(new GameSpeedChangeCmd(2));return "vitesse 2";});
                At(session,50,()=>{bridge.QueueTestCommand(new SetSimPauseStateCmd(true));return "pause";});
                At(session,60,()=>{bridge.QueueTestCommand(new SetSimPauseStateCmd(false));return "reprise";});
            }
            if(session.Epoch>=2&&session.Frame>=300)
            {
                passed=true;
                File.WriteAllText(Path.Combine(root,"result.txt"),
                    "PASS: dedicated server host, snapshot transfer, bidirectional commands, forced divergence and recovery.");
                log("BANC DE TEST : côté serveur réussi (époque "+session.Epoch+", trame "+session.Frame+").");
            }
        }

        void At(Session session,int frame,Func<string> action)
        {
            if(session.Frame<frame||!done.Add(frame))return;
            log("BANC DE TEST : trame "+session.Frame+" — "+action());
        }
    }
}
