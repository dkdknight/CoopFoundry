using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mafi;

namespace CoopCaptain
{
    /// <summary>
    /// Makes other mods' simulation identical on every machine, where the mod itself does not.
    ///
    /// WindPower: the wind is random three times over. WindMap draws its starting direction with
    /// UnityEngine.Random when the island is opened; WindTurbineManager then lets it drift with a
    /// System.Random seeded from the clock, at intervals drawn from the same generator; and which
    /// eighth of the turbines is updated on a given step depends on a counter that starts at zero
    /// whenever the island is opened. Each machine therefore blew its own wind, and every turbine's
    /// output parted company between players within seconds - and differently again after every
    /// reload, so even a recovery could not hold.
    ///
    /// Here the wind becomes a function of the simulation step alone: the same gentle drift (ten
    /// degrees at most, every one to five seconds of game time), computed from the step number, and
    /// the turbines updated in eighths chosen by the step number too. Same island, same step, same
    /// wind - on every player's machine and on the server, whenever and however it was opened.
    /// Applied wherever the mod is present, so a game hosted with turbines plays the same as one
    /// joined; it does not change anything else about WindPower.
    /// </summary>
    internal static class ModShims
    {
        static readonly Harmony harmony=new Harmony("CoopFoundry/ModShims");
        static bool windPowerDone;
        static Action<string> log=s=>{};

        // Per WindTurbineManager: how to read the current step.
        static readonly ConditionalWeakTable<object,object> simOf=new ConditionalWeakTable<object,object>();
        static FieldInfo turbinesField,windMapField;
        static MethodInfo updateTurbine,setWindDirection;
        static PropertyInfo currentStepProperty;

        // ---- Diagnostic only (COOP_TRACE_PF=1): who asks for a vehicle's path, and when ----
        static bool pfTraceDone;
        static Func<long> pfStep;
        static Action<string> pfLog;
        public static void TracePathRequests(Func<long> step,Action<string> logTo)
        {
            pfStep=step;pfLog=logTo;
            if(pfTraceDone||Environment.GetEnvironmentVariable("COOP_TRACE_PF")!="1")return;
            pfTraceDone=true;
            var manager=typeof(Mafi.Core.Entities.IEntity).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",false);
            var enqueue=manager==null?null:AccessTools.Method(manager,"EnqueueTask");
            if(enqueue!=null)harmony.Patch(enqueue,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(PathRequested),BindingFlags.NonPublic|BindingFlags.Static)));
            var core=typeof(Mafi.Core.Entities.IEntity).Assembly;
            var sequence=core.GetType("Mafi.Core.Vehicles.Jobs.VehicleJobsSequence",false);
            foreach(var name in new[]{"EnqueueJob","AddFirst"})
            {
                var m=sequence==null?null:AccessTools.Method(sequence,name);
                if(m!=null)harmony.Patch(m,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(JobAdded),BindingFlags.NonPublic|BindingFlags.Static)));
            }
            var ore=core.GetType("Mafi.Core.Buildings.OreSorting.OreSortingPlantsManager",false);
            var mixed=ore==null?null:AccessTools.Method(ore,"TryGetMixedDeliveryJobFor");
            if(mixed!=null)harmony.Patch(mixed,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(MixedDecision),BindingFlags.NonPublic|BindingFlags.Static)));
            var buffer=core.GetType("Mafi.Core.Entities.Static.ProductBuffer",false);
            if(buffer!=null)
                foreach(var m in buffer.GetMethods(BindingFlags.Public|BindingFlags.Instance|BindingFlags.DeclaredOnly).Where(x=>x.Name.StartsWith("Remove",StringComparison.Ordinal)||x.Name.StartsWith("Store",StringComparison.Ordinal)))
                    try{harmony.Patch(m,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(BufferRemoved),BindingFlags.NonPublic|BindingFlags.Static)));}catch{}
            logTo?.Invoke("Trace des demandes d'itinéraire et des missions active : "+(enqueue!=null));
            // Who changes how vehicles drive, on this machine.
            foreach(var (typeName,method) in new[]{("Mafi.Core.Entities.Dynamic.PathFindingEntity","handleState"),("Mafi.Core.Entities.Dynamic.Vehicle","SimUpdateInternal"),("Mafi.Core.Vehicles.Trucks.Truck","SimUpdateInternal")})
            {
                var m=AccessTools.Method(core.GetType(typeName,false),method);
                var info=m==null?null:Harmony.GetPatchInfo(m);
                if(info!=null)logTo?.Invoke($"[pf] patchs sur {typeName}.{method} : {string.Join(", ",info.Owners.ToArray())}");
            }
        }
        // COOP_TRACE_STEPS=from-to limits the buffer trace (it is very verbose); COOP_TRACE_IDS=id,id
        // limits the ore-sorting trace to those trucks. Both read once.
        static long traceFrom=-1,traceTo=-1;static HashSet<int> traceIds;
        static bool InTraceWindow(long step)
        {
            if(traceFrom<0)
            {
                traceFrom=0;traceTo=long.MaxValue;
                var range=(Environment.GetEnvironmentVariable("COOP_TRACE_STEPS")??"").Split('-');
                if(range.Length==2&&long.TryParse(range[0],out var a)&&long.TryParse(range[1],out var b)){traceFrom=a;traceTo=b;}
                else traceTo=-1; // nothing unless asked: every buffer operation of every step is too much
            }
            return step>=traceFrom&&step<=traceTo;
        }
        static bool TracedVehicle(int id)
        {
            if(traceIds==null)
                traceIds=new HashSet<int>((Environment.GetEnvironmentVariable("COOP_TRACE_IDS")??"").Split(',').Select(x=>int.TryParse(x,out var v)?v:-1).Where(v=>v>0));
            return traceIds.Contains(id);
        }
        static bool patchesDumped;
        static void BufferRemoved(object __instance,MethodBase __originalMethod)
        {
            try
            {
                if(__instance==null)return;
                long step=pfStep?.Invoke()??0;
                if(!InTraceWindow(step))return;
                if(!patchesDumped)
                {
                    patchesDumped=true;
                    foreach(var m in Harmony.GetAllPatchedMethods().ToArray())
                    {
                        var info=Harmony.GetPatchInfo(m);
                        if(info==null)continue;
                        pfLog?.Invoke($"[patch] {m.DeclaringType?.FullName}.{m.Name} : {string.Join(",",info.Owners.OrderBy(o=>o).ToArray())}");
                    }
                }
                var owner=__instance.GetType().GetProperty("Entity")?.GetValue(__instance,null)
                    ??__instance.GetType().GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).Select(f=>f.GetValue(__instance)).FirstOrDefault(v=>v is Mafi.Core.Entities.IEntity);
                var frames=new System.Diagnostics.StackTrace(2,false).GetFrames()??new System.Diagnostics.StackFrame[0];
                var who=string.Join(" < ",frames.Take(8).Select(f=>{var m=f.GetMethod();return m==null?"?":(m.DeclaringType?.FullName+"."+m.Name);}).ToArray());
                var product=__instance.GetType().GetProperty("Product")?.GetValue(__instance,null);
                var qty=__instance.GetType().GetProperty("Quantity")?.GetValue(__instance,null);
                pfLog?.Invoke($"[buf] pas={step} {__instance.GetType().Name} {product} reste={qty} {__originalMethod.Name} | {who}");
            }
            catch{}
        }
        static void MixedDecision(object __instance,object truck,bool __result,bool hasMatchingPlant,bool isAssignedToPlant)
        {
            try
            {
                var id=(truck as Mafi.Core.Entities.IEntity)?.Id.Value;
                if(id==null||!TracedVehicle(id.Value))return;
                var unreach=AccessTools.Field(__instance.GetType(),"m_unreachablesManager")?.GetValue(__instance);
                var set=unreach?.GetType().GetMethod("GetUnreachableEntitiesFor")?.Invoke(unreach,new[]{truck});
                var count=set?.GetType().GetProperty("Count")?.GetValue(set,null);
                var items=set is System.Collections.IEnumerable e?string.Join(",",e.Cast<object>().Take(6).Select(x=>(x as Mafi.Core.Entities.IEntity)?.Id.Value.ToString()??"?").ToArray()):"";
                pfLog?.Invoke($"[ore] pas={pfStep?.Invoke()} camion={id} résultat={__result} usineCompatible={hasMatchingPlant} assignée={isAssignedToPlant} inaccessibles={count} [{items}]");
                if(AccessTools.Field(__instance.GetType(),"m_sortingPlants")?.GetValue(__instance) is System.Collections.IEnumerable plants)
                    foreach(var plant in plants)
                    {
                        string P(string n){try{return plant.GetType().GetProperty(n,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)?.GetValue(plant,null)?.ToString()??"-";}catch{return "!";}}
                        pfLog?.Invoke($"[ore]   usine={(plant as Mafi.Core.Entities.IEntity)?.Id.Value} libre={P("CapacityLeftForMixed")} réservé={P("ReservedTotal")} état={P("CurrentState")} actif={P("IsEnabled")} énergie={P("IsNotEnoughPower")}/{P("PowerRequired")} ouvriers={P("HasWorkersCached")}");
                    }
            }
            catch(Exception ex){pfLog?.Invoke("[ore] trace : "+ex.GetBaseException().Message);}
        }
        static void JobAdded(object __instance,object job)
        {
            try
            {
                var vehicle=AccessTools.Field(__instance.GetType(),"m_vehicle")?.GetValue(__instance)
                    ??__instance.GetType().GetFields(BindingFlags.NonPublic|BindingFlags.Instance).Select(f=>f.GetValue(__instance)).FirstOrDefault(v=>v is Mafi.Core.Entities.IEntity);
                var id=(vehicle as Mafi.Core.Entities.IEntity)?.Id;
                var frames=new System.Diagnostics.StackTrace(2,false).GetFrames()??new System.Diagnostics.StackFrame[0];
                var who=string.Join(" < ",frames.Take(10).Select(f=>{var m=f.GetMethod();return m==null?"?":(m.DeclaringType?.FullName+"."+m.Name);}).ToArray());
                pfLog?.Invoke($"[job] pas={pfStep?.Invoke()} véhicule={id} mission={job?.GetType().Name} | {who}");
            }
            catch{}
        }
        static void PathRequested(object task)
        {
            try
            {
                var vehicle=task?.GetType().GetProperty("Vehicle")?.GetValue(task,null);
                var id=vehicle?.GetType().GetProperty("Id")?.GetValue(vehicle,null);
                var frames=new System.Diagnostics.StackTrace(2,false).GetFrames()??new System.Diagnostics.StackFrame[0];
                var who=string.Join(" < ",frames.Take(9).Select(f=>{var m=f.GetMethod();return m==null?"?":(m.DeclaringType?.Name+"."+m.Name);}).ToArray());
                pfLog?.Invoke($"[pf] pas={pfStep?.Invoke()} véhicule={id} tâche={task?.GetType().Name} | {who}");
            }
            catch{}
        }

        // ---- Vehicle orders given outside a simulation step ----
        //
        // Only Run may change the simulation. Anything else that hands a vehicle a job or asks for its
        // path - a mod's Unity component, an inspector window - does it on this machine alone, as many
        // times as this machine happens to draw frames, and the server, which draws none, never does.
        // Long sessions diverged on a single truck given a job on one side only, and the divergence
        // went away when tracing slowed the game down: timing, not simulation. This names the culprit
        // when it happens. Cheap: one flag read per order, and a log line only for the offenders.
        static Func<bool> offStep;static Func<int> offStepStep;static Action<string> offStepLog;
        static bool offStepInstalled;static int offStepReports;
        public static void WatchOffStepChanges(Func<bool> outsideStep,Func<int> step,Action<string> logTo)
        {
            offStep=outsideStep;offStepStep=step;offStepLog=logTo;
            if(offStepInstalled)return;
            offStepInstalled=true;
            try
            {
                var core=typeof(Mafi.Core.Entities.IEntity).Assembly;
                var postfix=new HarmonyMethod(typeof(ModShims).GetMethod(nameof(OffStepChange),BindingFlags.NonPublic|BindingFlags.Static));
                var targets=new List<MethodBase>();
                var sequence=core.GetType("Mafi.Core.Vehicles.Jobs.VehicleJobsSequence",false);
                foreach(var name in new[]{"EnqueueJob","AddFirst"})
                {var m=sequence==null?null:AccessTools.Method(sequence,name);if(m!=null)targets.Add(m);}
                var manager=core.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",false);
                var enqueue=manager==null?null:AccessTools.Method(manager,"EnqueueTask");
                if(enqueue!=null)targets.Add(enqueue);
                foreach(var m in targets)harmony.Patch(m,postfix:postfix);
                logTo?.Invoke($"Surveillance des ordres donnés hors pas de simulation : {targets.Count} point(s).");
            }
            catch(Exception e){logTo?.Invoke("Surveillance hors pas non installée : "+e.GetBaseException().Message);}
        }
        static void OffStepChange(MethodBase __originalMethod)
        {
            try
            {
                if(offStep==null||!offStep())return;
                offStepReports++;
                if(offStepReports>30&&offStepReports%200!=0)return;
                var frames=new System.Diagnostics.StackTrace(2,false).GetFrames()??new System.Diagnostics.StackFrame[0];
                var who=string.Join(" < ",frames.Take(12).Select(f=>{var m=f.GetMethod();return m==null?"?":(m.DeclaringType?.FullName+"."+m.Name);}).ToArray());
                offStepLog?.Invoke($"[hors-pas] ANOMALIE n°{offStepReports} pas={offStepStep?.Invoke()} {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name} appelé hors d'un pas de simulation | {who}");
            }
            catch{}
        }

        // ---- Diagnostics only: COOP_WATCH_VEHICLE=id, the searches started for that vehicle ----
        static bool watchSearchInstalled;static int watchSearchId;static object watchCurrentTask;
        public static void WatchVehicleSearches(Func<int> step,Action<string> logTo)
        {
            offStepStep=offStepStep??step;
            if(watchSearchInstalled||!int.TryParse(Environment.GetEnvironmentVariable("COOP_WATCH_VEHICLE"),out watchSearchId))return;
            watchSearchInstalled=true;watchLog=logTo;watchStep=step;
            var finder=typeof(Mafi.Core.Entities.IEntity).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFinder",true);
            harmony.Patch(AccessTools.Method(finder,"initializeTask"),
                prefix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(SearchStarting),BindingFlags.NonPublic|BindingFlags.Static)),
                postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(SearchStarted),BindingFlags.NonPublic|BindingFlags.Static)));
            foreach(var m in finder.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly).Where(x=>x.Name=="TryReconstructFoundPath"))
                harmony.Patch(m,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(SearchReconstructed),BindingFlags.NonPublic|BindingFlags.Static)));
            logTo?.Invoke("[recherche] surveillance du véhicule "+watchSearchId);
        }
        static Action<string> watchLog;static Func<int> watchStep;
        static string Tiles(object indexable)
        {
            try
            {
                if(indexable==null)return "-";
                int n=(int)indexable.GetType().GetProperty("Count").GetValue(indexable,null);
                var item=indexable.GetType().GetProperty("Item");
                var list=new List<string>();
                for(int i=0;i<Math.Min(n,12);i++)list.Add(item.GetValue(indexable,new object[]{i}).ToString());
                return n+" ["+string.Join(" ",list)+(n>12?" …":"")+"]";
            }
            catch(Exception e){return "!"+e.GetBaseException().Message;}
        }
        static int? Watched(object task)
        {
            var vehicle=task?.GetType().GetProperty("Vehicle")?.GetValue(task,null) as Mafi.Core.Entities.IEntity;
            return vehicle!=null&&vehicle.Id.Value==watchSearchId?vehicle.Id.Value:(int?)null;
        }
        static void SearchStarting(object __instance,object task,int retryNumber)
        {
            try
            {
                if(Watched(task)==null){watchCurrentTask=null;return;}
                watchCurrentTask=task;
                var pfid=__instance.GetType().GetProperty("CurrentPfId").GetValue(__instance,null);
                string P(string n){try{return task.GetType().GetProperty(n)?.GetValue(task,null)?.ToString()??"-";}catch{return "!";}}
                watchLog?.Invoke($"[recherche] pas={watchStep?.Invoke()} véhicule={watchSearchId} essai={retryNumber} compteurAvant={pfid} départ={P("DistanceEstimationStartTile")} but={P("DistanceEstimationGoalTile")} "
                    +$"départs={Tiles(task.GetType().GetProperty("StartTiles")?.GetValue(task,null))} buts={Tiles(task.GetType().GetProperty("GoalTiles")?.GetValue(task,null))} prochesSuffit={P("NavigateClosebyIsSufficient")}");
            }
            catch(Exception e){watchLog?.Invoke("[recherche] "+e.GetBaseException().Message);}
        }
        static void SearchStarted(object __instance,object __result)
        {
            if(watchCurrentTask==null)return;
            try{watchLog?.Invoke($"[recherche] pas={watchStep?.Invoke()} initialisée : {__result} compteurAprès={__instance.GetType().GetProperty("CurrentPfId").GetValue(__instance,null)}");}catch{}
        }
        static void SearchReconstructed(object __instance,bool __result,object[] __args)
        {
            try
            {
                var task=AccessTools.Field(__instance.GetType(),"m_task")?.GetValue(__instance)??AccessTools.Property(__instance.GetType(),"CurrentTask")?.GetValue(__instance,null);
                if(task!=null&&Watched(task)==null)return;
                if(task==null&&watchCurrentTask==null)return;
                watchLog?.Invoke($"[recherche] pas={watchStep?.Invoke()} chemin reconstruit={__result} arg1={( __args.Length>1?__args[1]:null)}");
            }
            catch{}
        }

        // ---- Diagnostics only: COOP_NO_HELI_DISPATCH=1 removes CargoHelicopter's HeliportDispatch here ----
        static bool heliDispatchRemoved;
        public static void RemoveHeliportDispatch(Action<string> logTo)
        {
            if(heliDispatchRemoved||Environment.GetEnvironmentVariable("COOP_NO_HELI_DISPATCH")!="1")return;
            heliDispatchRemoved=true;
            try
            {
                var type=AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("CargoHelicopter.Heliport.HeliportDispatch",false)).FirstOrDefault(t=>t!=null);
                var prefix=type==null?null:AccessTools.Method(type,"Prefix");
                if(prefix==null){logTo?.Invoke("[héliport] HeliportDispatch introuvable.");return;}
                int removed=0;
                foreach(var original in Harmony.GetAllPatchedMethods().ToArray())
                {
                    var info=Harmony.GetPatchInfo(original);
                    if(info==null)continue;
                    foreach(var p in info.Prefixes.Concat(info.Postfixes).ToArray())
                        if(p.PatchMethod==prefix){new Harmony(p.owner).Unpatch(original,prefix);removed++;logTo?.Invoke($"[héliport] HeliportDispatch retiré de {original.DeclaringType?.FullName}.{original.Name}.");}
                }
                if(removed==0)logTo?.Invoke("[héliport] HeliportDispatch n'était appliqué nulle part.");
            }
            catch(Exception e){logTo?.Invoke("[héliport] retrait impossible : "+e.GetBaseException().Message);}
        }

        // ---- Diagnostics only: COOP_UNPATCH_MOD=AssemblyName removes every Harmony patch of that mod ----
        static bool modUnpatched,patchesListed;
        public static void DumpPatches(Action<string> logTo,string when)
        {
                try
                {
                    var lines=new List<string>();
                    foreach(var original in Harmony.GetAllPatchedMethods().ToArray())
                    {
                        Patches info=null;try{info=Harmony.GetPatchInfo(original);}catch{continue;}
                        if(info==null)continue;
                        foreach(var p in info.Prefixes.Select(x=>("pre",x)).Concat(info.Postfixes.Select(x=>("post",x))).Concat(info.Transpilers.Select(x=>("trans",x))).Concat(info.Finalizers.Select(x=>("fin",x))))
                            lines.Add($"[liste-patch] {when} | {p.Item2.PatchMethod.DeclaringType?.Assembly.GetName().Name} | {original.DeclaringType?.FullName}.{original.Name} | {p.Item1} {p.Item2.PatchMethod.DeclaringType?.FullName}.{p.Item2.PatchMethod.Name}");
                    }
                    lines.Sort(StringComparer.Ordinal);
                    foreach(var l in lines)logTo?.Invoke(l);
                }
                catch(Exception e){logTo?.Invoke("[liste-patch] "+e.GetBaseException().Message);}
        }

        public static void UnpatchModForDiagnostics(Action<string> logTo)
        {
            if(Environment.GetEnvironmentVariable("COOP_DUMP_PATCHES")=="1"&&!patchesListed)
            {
                patchesListed=true;
                DumpPatches(logTo,"chargement");
            }

            var name=Environment.GetEnvironmentVariable("COOP_UNPATCH_MOD");
            if(modUnpatched||string.IsNullOrEmpty(name))return;
            modUnpatched=true;
            int removed=0,failed=0;
            logTo?.Invoke("[diagnostic] retrait des patchs de "+name+"…");
            MethodBase[] all;
            try{all=Harmony.GetAllPatchedMethods().ToArray();}catch(Exception e){logTo?.Invoke("[diagnostic] liste impossible : "+e.GetBaseException().Message);return;}
            foreach(var original in all)
            {
                Patches info=null;
                try{info=Harmony.GetPatchInfo(original);}catch{failed++;continue;}
                if(info==null)continue;
                foreach(var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers).ToArray())
                    if(string.Equals(p.PatchMethod.DeclaringType?.Assembly.GetName().Name,name,StringComparison.OrdinalIgnoreCase))
                    {try{new Harmony(p.owner).Unpatch(original,p.PatchMethod);removed++;}catch{failed++;}}
            }
            logTo?.Invoke($"[diagnostic] {removed} patch(s) de {name} retiré(s) ({failed} méthode(s) illisible(s)).");
        }

        public static void Apply(Action<string> logTo)
        {
            log=logTo??log;
            if(!windPowerDone)TryWindPower();
            if(!gameplayDone)TryGameplayPP();
        }

        // ---- Gameplay++: Parking HQ, excavator parking, heliport ----
        //
        // These run a "tick" once a second of game time, counted from whenever the island was opened,
        // and remember per vehicle on which tick it went idle, got stuck loaded, was last sent home
        // and so on. None of that is in the save. So a player who reloads (every recovery) restarts
        // the count while the host carries on, and two of those memories are not even cleared on
        // load - a game that had opened the island before kept stale ticks from then. Measured:
        // loaded trucks idle beside a Parking HQ were sent home on the player's machine and not on
        // the server, 110 to 120 steps after every load.
        //
        // Made identical: the tick happens on every tenth step of the island's own clock and is
        // numbered by it, and those memories are emptied on every machine at the same moment - on
        // load, and right after every synchronised save, which is the moment a returning player's
        // copy is taken. Nothing else of Gameplay++ is touched.
        static bool gameplayDone;
        static FieldInfo gpSimLoop,gpLastTick,gpLastReconcile;
        static Type parkingHq,excavatorParking,heliportHq;
        static readonly string[] parkingVolatile={"s_idleSinceTick","s_busySinceTick","s_leftForWork","s_recentlyExited","s_exitingTrucks","s_stuckLoadedDwellSince","s_stuckLoadedLastSent","s_stuckLoadedSince"};
        static readonly string[] excavatorVolatile={"s_idleSince","s_recentlyExited","s_exitingExcavators"};
        static readonly string[] heliportVolatile={"s_strandedTicks","s_lastReleaseTick"};

        static void TryGameplayPP()
        {
            Type mod=null;
            foreach(var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try{mod=a.GetType("GameplayPP.GameplayPPMod",false);}catch{}
                if(mod!=null)break;
            }
            if(mod==null)return;
            gameplayDone=true;
            try
            {
                var asm=mod.Assembly;
                parkingHq=asm.GetType("GameplayPP.ParkingHQManager",false);
                excavatorParking=asm.GetType("GameplayPP.ExcavatorParkingManager",false);
                heliportHq=asm.GetType("GameplayPP.HeliportHQManager",false);
                gpSimLoop=AccessTools.Field(mod,"m_simLoopEvents");
                gpLastTick=AccessTools.Field(mod,"m_lastTickStep");
                gpLastReconcile=AccessTools.Field(mod,"m_lastReconcileStep");
                var update=AccessTools.Method(mod,"OnParkingSimUpdate");
                if(gpSimLoop==null||gpLastTick==null||gpLastReconcile==null||update==null)throw new MissingMemberException("Gameplay++ a changé de forme");
                harmony.Patch(update,prefix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(AlignGameplayTicks),BindingFlags.NonPublic|BindingFlags.Static)));
                log("Gameplay++ : parkings cadencés sur le pas de simulation, mémoires remises à zéro aux sauvegardes communes.");
            }
            catch(Exception e)
            {
                log("Gameplay++ présent mais ses parkings n'ont pas pu être rendus déterministes ("+e.GetBaseException().Message+") : "
                    +"le Parking HQ peut désynchroniser la partie.");
                parkingHq=excavatorParking=heliportHq=null;
            }
        }

        static object MakeStep(Type stepType,long value)
        {
            var ctor=stepType.GetConstructors().FirstOrDefault(c=>c.GetParameters().Length==1);
            if(ctor!=null)return ctor.Invoke(new object[]{Convert.ChangeType(value,ctor.GetParameters()[0].ParameterType)});
            object boxed=Activator.CreateInstance(stepType);
            var field=stepType.GetField("Value",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance);
            field.SetValue(boxed,Convert.ChangeType(value,field.FieldType));
            return boxed;
        }

        static long ValueOf(object step)
            =>Convert.ToInt64(step.GetType().GetProperty("Value")?.GetValue(step,null)??step.GetType().GetField("Value").GetValue(step));

        static void AlignGameplayTicks(object __instance)
        {
            try
            {
                var simLoop=gpSimLoop.GetValue(__instance);
                if(simLoop==null)return;
                long step=ValueOf(simLoop.GetType().GetProperty("CurrentStep").GetValue(simLoop,null));
                // The mod ticks when ten steps have passed since its last tick: "the last tick" is set
                // so that this is true exactly on steps divisible by ten (twenty for the reconcile).
                gpLastTick.SetValue(__instance,MakeStep(gpLastTick.FieldType,step%10==0?step-10:step-step%10));
                gpLastReconcile.SetValue(__instance,MakeStep(gpLastReconcile.FieldType,step%20==0?step-20:step-step%20));
                if(step%10!=0)return;
                long tick=step/10-1; // each manager adds one as it ticks
                SetTick(parkingHq,"s_tickCount",tick,"s_eligibleProtos");
                SetTick(excavatorParking,"s_tickCount",tick,"s_eligibleProtos");
                SetTick(heliportHq,"s_tickCounter",tick,null);
            }
            catch{}
        }

        static void SetTick(Type manager,string counter,long tick,string rotationSource)
        {
            if(manager==null)return;
            var field=AccessTools.Field(manager,counter);
            if(field==null)return;
            field.SetValue(null,field.FieldType==typeof(long)?(object)tick:(object)(int)(tick%int.MaxValue));
            if(rotationSource==null)return;
            var rotation=AccessTools.Field(manager,"s_rotation");
            var source=AccessTools.Field(manager,rotationSource)?.GetValue(null);
            if(rotation==null||source==null)return;
            int count=Math.Max(1,(int)(source.GetType().GetProperty("Count")?.GetValue(source,null)??1));
            rotation.SetValue(null,(int)(((tick%count)+count)%count));
        }

        /// <summary>
        /// Called on every machine at the same simulation moment: after loading, and right after
        /// each synchronised save. Empties the per-vehicle memories listed above.
        /// </summary>
        public static void ResetVolatileState()
        {
            Clear(parkingHq,parkingVolatile);Clear(excavatorParking,excavatorVolatile);Clear(heliportHq,heliportVolatile);
        }

        static void Clear(Type manager,string[] fields)
        {
            if(manager==null)return;
            foreach(var name in fields)
            {
                try
                {
                    var value=AccessTools.Field(manager,name)?.GetValue(null);
                    value?.GetType().GetMethod("Clear",Type.EmptyTypes)?.Invoke(value,null);
                }
                catch{}
            }
        }

        static void TryWindPower()
        {
            var manager=AppDomain.CurrentDomain.GetAssemblies().Select(a=>{try{return a.GetType("WindPower.Simulation.WindTurbineManager",false);}catch{return null;}}).FirstOrDefault(t=>t!=null);
            if(manager==null)return;
            windPowerDone=true;
            try
            {
                turbinesField=AccessTools.Field(manager,"m_turbines");
                windMapField=AccessTools.Field(manager,"m_windMap");
                updateTurbine=AccessTools.Method(manager,"updateTurbine");
                setWindDirection=AccessTools.Method(windMapField.FieldType,"SetWindDirection");
                var ctor=AccessTools.GetDeclaredConstructors(manager).First(c=>c.GetParameters().Length==2);
                var simUpdate=AccessTools.Method(manager,"simUpdate");
                if(turbinesField==null||windMapField==null||updateTurbine==null||setWindDirection==null||simUpdate==null)
                    throw new MissingMemberException("WindPower a changé de forme");
                harmony.Patch(ctor,postfix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(RememberSim),BindingFlags.NonPublic|BindingFlags.Static)));
                harmony.Patch(simUpdate,prefix:new HarmonyMethod(typeof(ModShims).GetMethod(nameof(DeterministicWind),BindingFlags.NonPublic|BindingFlags.Static)));
                log("WindPower : vent rendu identique sur toutes les machines (fonction du pas de simulation).");
            }
            catch(Exception e)
            {
                log("WindPower présent mais son vent n'a pas pu être rendu déterministe ("+e.GetBaseException().Message+") : "
                    +"les éoliennes désynchroniseront la partie.");
            }
        }

        static void RememberSim(object __instance,object[] __args)
        {
            var sim=__args.FirstOrDefault(a=>a!=null&&a.GetType().GetProperty("CurrentStep")!=null);
            if(sim!=null){simOf.Remove(__instance);simOf.Add(__instance,sim);}
        }

        static long StepOf(object manager)
        {
            if(!simOf.TryGetValue(manager,out var sim))return 0;
            if(currentStepProperty==null)currentStepProperty=sim.GetType().GetProperty("CurrentStep");
            var step=currentStepProperty.GetValue(sim,null);
            var value=step.GetType().GetProperty("Value")?.GetValue(step,null)??step.GetType().GetField("Value")?.GetValue(step);
            return Convert.ToInt64(value);
        }

        static readonly List<object> turbineBuffer=new List<object>();
        static bool DeterministicWind(object __instance)
        {
            long step=StepOf(__instance);
            var direction=Fix32.FromInt(WindDegrees(step));
            var map=windMapField.GetValue(__instance);
            setWindDirection.Invoke(map,new object[]{direction});
            // Game 0.8.8: the game's lists no longer present themselves as a plain IList, and the
            // cast that read them threw on every update. Walking them works with any list.
            if(turbinesField.GetValue(__instance) is IEnumerable turbines)
            {
                var args=new object[]{null,direction};
                int slot=(int)(step%8),index=0;
                // Copied first: a turbine update must never find the list moving under it.
                turbineBuffer.Clear();
                foreach(var turbine in turbines)if(index++%8==slot)turbineBuffer.Add(turbine);
                foreach(var turbine in turbineBuffer){args[0]=turbine;updateTurbine.Invoke(__instance,args);}
                turbineBuffer.Clear();
            }
            return false;
        }

        // ---- The wind as a function of the step ----
        const int GustSteps=30; // a change every three seconds of game time at speed one
        static long cachedSegment=-1;static int cachedDegrees;

        /// <summary>
        /// Degrees, 0 to 359: a walk of -10..+10 degrees per segment, each step of it drawn from a hash
        /// of the segment's number. Remembered so that the next segment costs one addition.
        /// </summary>
        internal static int WindDegrees(long step)
        {
            long segment=Math.Max(0,step)/GustSteps;
            lock(harmony)
            {
                if(cachedSegment<0||segment<cachedSegment){cachedSegment=0;cachedDegrees=(int)(Mix(0x57494E44)%360);}
                while(cachedSegment<segment)
                {
                    cachedSegment++;
                    cachedDegrees=(int)(((cachedDegrees+(long)(Mix((ulong)cachedSegment)%21)-10)%360+360)%360);
                }
                return cachedDegrees;
            }
        }

        static ulong Mix(ulong x)
        {
            unchecked
            {
                x+=0x9E3779B97F4A7C15UL;
                x=(x^(x>>30))*0xBF58476D1CE4E5B9UL;
                x=(x^(x>>27))*0x94D049BB133111EBUL;
                return x^(x>>31);
            }
        }
    }
}
