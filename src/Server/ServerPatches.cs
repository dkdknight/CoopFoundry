using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core.Input;

namespace CoopCaptain
{
    /// <summary>
    /// The Harmony prefixes the client installs on the SIMULATION, installed identically on the server.
    ///
    /// KEEP IN STEP WITH Plugin.InstallDeferredPatches and the prefix bodies in src/CoopCaptain/Plugin.cs.
    /// Each of these changes what the simulation computes (step size, pathfinding budget, chunk cost,
    /// when saves happen). A client that has one and a server that lacks it run two different games:
    /// the first deterministic check fails and every player is reloaded, again and again.
    ///
    /// Left out on purpose: the menu and GamePlayScene hooks (no Unity scene on the server) and the
    /// data-root redirection for a second instance (the server sets its folders directly).
    /// </summary>
    internal static class ServerPatches
    {
        static Harmony harmony;
        static MethodInfo updateTasks;
        static PropertyInfo maxStepsPerUpdate,backgroundThreadProperty,simUpdateDurationProperty;
        static bool pathFindingBudgetPinned;

        static bool Active=>Plugin.Instance?.Session?.Active==true;

        public static string Install(Action<string> log)
        {
            harmony=new Harmony("CoopFoundry.DedicatedServer");
            int count=0;
            Patch(AccessTools.Method(GameBridge.RunnerType,"Update"),nameof(RunnerUpdate));count++;
            Patch(AccessTools.Method(GameBridge.RunnerType,"performInputUpdate"),nameof(InputUpdate));count++;
            Patch(AccessTools.Method(GameBridge.RunnerType,"performSimIdleWorkForUi"),nameof(SkipSimIdleWork));count++;
            var adaptive=typeof(InputScheduler).Assembly.GetType("Mafi.Core.Simulation.AdaptiveSimSpeedController",true);
            Patch(AccessTools.Method(adaptive,"ComputeMaxSteps"),nameof(MaxSteps));count++;
            var clearance=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.ClearancePathabilityProvider",true);
            Patch(AccessTools.PropertyGetter(clearance,"RecomputedChunksCount"),nameof(NoChunkRecomputeCharge));count++;
            var saveManager=typeof(InputScheduler).Assembly.GetType("Mafi.Core.SaveGame.SaveManager",false);
            var autoSaveTrigger=saveManager==null?null:AccessTools.Method(saveManager,"triggerAutoSave");
            if(autoSaveTrigger!=null){Patch(autoSaveTrigger,nameof(SuppressGameAutosave));Plugin.Instance.GameAutosaveSuppressed=true;count++;}
            var pathFinding=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",false);
            var simUpdate=pathFinding==null?null:AccessTools.Method(pathFinding,"SimUpdateInternal");
            updateTasks=pathFinding==null?null:AccessTools.Method(pathFinding,"updatePathFindingTasks");
            maxStepsPerUpdate=pathFinding==null?null:AccessTools.Property(pathFinding,"MaxStepsPerUpdate");
            if(simUpdate!=null&&updateTasks!=null&&maxStepsPerUpdate!=null)
            {pathFindingBudgetPinned=true;Patch(simUpdate,nameof(PinPathFindingBudget));count++;}
            return $"{count} points d'intégration de simulation installés (sauvegarde reprise : {autoSaveTrigger!=null}, "
                +$"budget de pathfinding figé : {pathFindingBudgetPinned}).";
        }

        static void Patch(MethodBase original,string prefix)
        {
            if(original==null)throw new MissingMethodException("Point d'intégration introuvable pour "+prefix+" : version du jeu différente ?");
            harmony.Patch(original,new HarmonyMethod(typeof(ServerPatches).GetMethod(prefix,BindingFlags.Static|BindingFlags.NonPublic)));
        }

        static void RunnerUpdate(object __instance,ref Fix32 deltaTimeMs)
        {
            if(!Active)return;
            if(backgroundThreadProperty==null)
            {
                backgroundThreadProperty=AccessTools.Property(GameBridge.RunnerType,"RunSimulationInBackgroundThread");
                simUpdateDurationProperty=AccessTools.Property(GameBridge.RunnerType,"SimUpdateDurationMs");
            }
            backgroundThreadProperty.SetValue(__instance,false,null);
            var bridge=Plugin.Instance.Session.TestBridge;
            var chosen=bridge==null?default(Fix32):bridge.NextUpdateDeltaMs;
            deltaTimeMs=chosen.IsPositive?chosen:(Fix32)simUpdateDurationProperty.GetValue(__instance,null);
        }

        static void InputUpdate()
        {
            if(!Active)return;
            Plugin.Instance.Session.TestBridge?.ClaimSimDerivedCommands();
        }

        static bool SkipSimIdleWork()=>!Active;

        static bool MaxSteps(ref int __result){if(!Active)return true;__result=1;return false;}

        static bool NoChunkRecomputeCharge(ref int __result){if(!Active)return true;__result=0;return false;}

        static bool SuppressGameAutosave()
        {
            var plugin=Plugin.Instance;
            if(!Active||!plugin.GameAutosaveSuppressed)return true;
            if(plugin.PerformingSynchronisedSave)return true;
            if(plugin.Session.Host)plugin.AutosaveRequested=true;
            return false;
        }

        static bool PinPathFindingBudget(object __instance)
        {
            if(!Active||!pathFindingBudgetPinned)return true;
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
                Console.WriteLine("CoopFoundry: budget de pathfinding non figé, retour au comportement du jeu. "+e);
                return true;
            }
        }
    }
}
