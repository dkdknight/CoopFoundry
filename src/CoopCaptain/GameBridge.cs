using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Game;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Dynamic;
using Mafi.Core.Entities.Static;
using Mafi.Core.Buildings.Settlements;
using Mafi.Core.Input;
using Mafi.Core.Population;
using Mafi.Core.Products;
using Mafi.Core.Research;
using Mafi.Core.SaveGame;
using Mafi.Core.Simulation;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Generation;
using Mafi.Core.Vehicles;
using Mafi.Core.Vehicles.Excavators;
using Mafi.Core.UiState;
using Mafi.Serialization;

namespace CoopCaptain
{
    internal sealed class GameBridge
    {
        internal static readonly Type RunnerType=typeof(InputScheduler).Assembly.GetType("Mafi.Core.GameLoop.GameRunner",true);
        static readonly FieldInfo QueueField=AccessTools.Field(typeof(InputScheduler),"m_mainCommands");
        static readonly MethodInfo Wait=AccessTools.Method(RunnerType,"BlockUntilSimStepDone");
        static readonly MethodInfo Input=AccessTools.Method(RunnerType,"performInputUpdate");
        static readonly MethodInfo Render=AccessTools.Method(RunnerType,"performRenderUpdate");
        static readonly MethodInfo Update=AccessTools.Method(RunnerType,"Update");
        static readonly PropertyInfo Background=AccessTools.Property(RunnerType,"RunSimulationInBackgroundThread");
        static readonly PropertyInfo SimUpdateDuration=AccessTools.Property(RunnerType,"SimUpdateDurationMs");
        static readonly FieldInfo TimeSinceSimUpdate=AccessTools.Field(RunnerType,"m_timeSinceLastSimUpdateMs");
        static readonly Type PathFindingManagerType=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",false);
        static readonly FieldInfo WaitingTasksField=PathFindingManagerType==null?null:AccessTools.Field(PathFindingManagerType,"m_waitingTasksQueue");
        static readonly FieldInfo CurrentTaskField=PathFindingManagerType==null?null:AccessTools.Field(PathFindingManagerType,"m_currentTask");
        static readonly FieldInfo StepsRemainingField=PathFindingManagerType==null?null:AccessTools.Field(PathFindingManagerType,"m_currentPfStepsRemaining");
        static readonly PropertyInfo TasksQueueProperty=PathFindingManagerType==null?null:AccessTools.Property(PathFindingManagerType,"TestOnly_TasksQueue");
        static readonly FieldInfo PathFinderField=PathFindingManagerType==null?null:AccessTools.Field(PathFindingManagerType,"PathFinder");
        static readonly FieldInfo TerrainDataField=AccessTools.Field(typeof(TerrainManager),"m_data");
        readonly DependencyResolver resolver;
        internal DependencyResolver Resolver=>resolver;
        readonly InputScheduler scheduler;
        readonly SaveManager saver;
        readonly SpecialSerializerFactories serializers;
        readonly Action<string> trace;
        readonly HashSet<string> observedLocalTypes=new HashSet<string>();
        readonly HashSet<string> observedRemoteTypes=new HashSet<string>();
        sealed class TrackedCommand { public byte Owner;public long Id;public IInputCommand Input;public IInputCommand Original; }
        readonly Dictionary<string,TrackedCommand> trackedCommands=new Dictionary<string,TrackedCommand>();
        readonly List<IInputCommand> localDerivedCommands=new List<IInputCommand>();
        // Commands Inject put in m_mainCommands that the game has not collected yet. They are the
        // authoritative batch and must never be mistaken for something the simulation derived.
        sealed class ByReference:IEqualityComparer<IInputCommand>
        {
            public static readonly ByReference Instance=new ByReference();
            public bool Equals(IInputCommand a,IInputCommand b)=>ReferenceEquals(a,b);
            public int GetHashCode(IInputCommand x)=>System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(x);
        }
        readonly HashSet<IInputCommand> injectedPending=new HashSet<IInputCommand>(ByReference.Instance);
        readonly Dictionary<long,IInputCommand> localSnapshots=new Dictionary<long,IInputCommand>();
        public readonly SimLoopEvents Sim;
        public readonly object Runner;
        public readonly Dictionary<long,IInputCommand> LocalCommands=new Dictionary<long,IInputCommand>();
        public int LastDigestLength { get; private set; }
        public byte[][] LastDigestBlocks { get; private set; }=Array.Empty<byte[]>();
        byte[] lastDigestRaw;
        // The projection the desync decision is actually taken on. Kept so that it can be written
        // next to the save-shaped diagnostic: comparing two peers' saves proves little, because a
        // save carries the serializer's own type tables, and those describe the process.
        byte[] lastProjection;
        public int LastDigestEntityCount { get; private set; }
        public TerrainFingerprint LastTerrainFingerprint { get; private set; }

        /// <summary>
        /// Mods other than this one and the game's own, by id. Shown to the player rather than acted
        /// on: whether everyone has the same ones is settled at the handshake, not here.
        /// </summary>
        public string[] ThirdPartyMods { get; private set; }
        long nextId;
        bool inSimStep,idleInterpolationBroken;
        /// <summary>Delta the Harmony prefix on GameRunner.Update must impose for the next call.</summary>
        internal Fix32 NextUpdateDeltaMs { get; private set; }
        float SimUpdateDurationMs=>((Fix32)SimUpdateDuration.GetValue(Runner,null)).ToFloat();
        float AccumulatedMs=>((Fix32)TimeSinceSimUpdate.GetValue(Runner)).ToFloat();
        public int Step=>Sim.CurrentStep.Value;
        EntitiesManager entities;
        /// <summary>
        /// Number of live entities, O(1). Carried by every acknowledgement so that a command which
        /// creates a different number of entities on the two peers is caught on the frame it
        /// happens rather than at the next deterministic check, up to five hundred frames later.
        /// </summary>
        public int EntityCount=>(entities??(entities=resolver.Resolve<EntitiesManager>())).EntitiesCount;

        /// <summary>
        /// Fingerprint of every moving entity: position, heading and load. Vehicles are the only
        /// part of the simulation observed to drift on its own, and the full deterministic check
        /// runs far too rarely to say when it started. There are only dozens of them, so this is
        /// cheap enough to send with every acknowledgement and pins a divergence to one frame and
        /// one vehicle instead of a five-hundred-frame window.
        /// </summary>
        readonly List<DynamicGroundEntity> vehicleScratch=new List<DynamicGroundEntity>(256);

        /// <summary>
        /// Computes all four per-frame vehicle/pathfinding fingerprints in a single zero-LINQ pass.
        /// Produces bit-identical hashes to the four individual methods while avoiding 4× OrderBy allocations.
        /// </summary>
        public void ComputeFrameFingerprints(out long vehicles,out long motion,out long intent,out long pathFinding)
        {
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            vehicleScratch.Clear();
            foreach(var v in manager.GetAllEntitiesOfType<DynamicGroundEntity>())vehicleScratch.Add(v);
            vehicleScratch.Sort((a,b)=>a.Id.Value.CompareTo(b.Id.Value));

            ulong hVehicles=14695981039346656037UL;
            ulong hMotion=14695981039346656037UL;
            ulong hIntent=14695981039346656037UL;
            ulong hPf=14695981039346656037UL;

            for(int i=0;i<vehicleScratch.Count;i++)
            {
                var vehicle=vehicleScratch[i];
                ulong id=(ulong)vehicle.Id.Value;

                Mix(ref hVehicles,id);
                Mix(ref hVehicles,(ulong)(uint)vehicle.Position2f.X.RawValue);
                Mix(ref hVehicles,(ulong)(uint)vehicle.Position2f.Y.RawValue);
                Mix(ref hVehicles,(ulong)(uint)vehicle.Direction.Degrees.RawValue);
                Mix(ref hVehicles,vehicle.IsSpawned?1UL:0UL);
                var carrier=vehicle as IVehicleForCargoJob;
                if(carrier!=null)
                {
                    var cargo=carrier.Cargo;
                    Mix(ref hVehicles,(ulong)(cargo.IsEmpty?0:1));
                    Mix(ref hVehicles,(ulong)cargo.Quantity.Value);
                    Mix(ref hVehicles,(ulong)cargo.Quantity.Value);
                    if(cargo.Product!=null)
                    {
                        var pid=cargo.Product.Id.Value;
                        for(int c=0;c<pid.Length;c++)Mix(ref hVehicles,pid[c]);
                    }
                }

                var driving=vehicle as DrivingEntity;
                var navigating=vehicle as PathFindingEntity;

                if(driving!=null)
                {
                    Mix(ref hMotion,id);
                    Mix(ref hMotion,(ulong)(uint)driving.Speed.Value.RawValue);
                    Mix(ref hMotion,(ulong)(uint)driving.SteeringAngle.Degrees.RawValue);

                    Mix(ref hIntent,id);
                    var target=driving.CurrentOrLastDrivingTarget;
                    Mix(ref hIntent,(ulong)(uint)target.X.RawValue);
                    Mix(ref hIntent,(ulong)(uint)target.Y.RawValue);
                    Mix(ref hIntent,driving.TargetIsTerminal?1UL:0UL);
                    Mix(ref hIntent,(ulong)(uint)TargetTolerance(driving));
                    Mix(ref hIntent,(ulong)(uint)RoadSegmentCount(driving));
                    Mix(ref hIntent,DrivesBackwards(driving)?1UL:0UL);
                    if(navigating!=null)Mix(ref hIntent,(ulong)(int)navigating.PfState);
                }

                if(navigating!=null)
                {
                    Mix(ref hPf,id);
                    Mix(ref hPf,(ulong)(int)navigating.PfState);
                    if(driving!=null)Mix(ref hPf,driving.IsDriving?1UL:0UL);
                }
            }
            MixPathFindingProgress(ref hPf);
            vehicles=unchecked((long)hVehicles);
            motion=unchecked((long)hMotion);
            intent=unchecked((long)hIntent);
            pathFinding=unchecked((long)hPf);
        }

        public long VehicleFingerprint()
        {
            ComputeFrameFingerprints(out long v,out _,out _,out _);
            return v;
        }

        static readonly FieldInfo TargetToleranceField=AccessTools.Field(typeof(DrivingEntity),"m_targetTolerance");
        static readonly FieldInfo RoadSegmentsField=AccessTools.Field(typeof(DrivingEntity),"m_roadSegments");
        static readonly FieldInfo DriveBackwardsField=AccessTools.Field(typeof(DrivingEntity),"m_driveBackwards");

        /// <summary>
        /// Speed and steering angle, kept out of the hard fingerprint on purpose. Both are the
        /// output of a <c>SmoothDriver</c>, which ramps towards a requested value a little each
        /// step instead of taking it at once, so a single step where the two peers asked for
        /// different things leaves a difference that then takes many steps to ramp back out. A
        /// truck was measured at full left lock on one machine and dead straight on the other while
        /// its position, heading, load and navigation state were identical to the raw value —
        /// reloading a whole island for that is out of all proportion, and if the difference ever
        /// mattered the position would part company within a few steps and the hard fingerprint
        /// would say so. Reported, never acted upon.
        /// </summary>
        public long VehicleMotionFingerprint()
        {
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            ulong hash=14695981039346656037UL;
            foreach(var vehicle in manager.GetAllEntitiesOfType<DynamicGroundEntity>().OrderBy(x=>x.Id.Value))
            {
                var driving=vehicle as DrivingEntity;
                if(driving==null)continue;
                Mix(ref hash,(ulong)vehicle.Id.Value);
                Mix(ref hash,(ulong)(uint)driving.Speed.Value.RawValue);
                Mix(ref hash,(ulong)(uint)driving.SteeringAngle.Degrees.RawValue);
            }
            return unchecked((long)hash);
        }

        /// <summary>
        /// What each vehicle is trying to do rather than what it is doing: its destination, how
        /// close it has to get, whether that destination is final, which way round it drives and how
        /// many road segments are left on its route. None of it is smoothed, so a difference here is
        /// a real difference of decision, and it necessarily comes before any difference of motion.
        /// This exists to answer the one question the measurements so far cannot: whether the two
        /// peers disagree about the destination first and the steering follows, or the steering
        /// drifts on its own while both still agree on where the vehicle is going. Reported only.
        /// </summary>
        public long VehicleIntentFingerprint()
        {
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            ulong hash=14695981039346656037UL;
            foreach(var vehicle in manager.GetAllEntitiesOfType<DynamicGroundEntity>().OrderBy(x=>x.Id.Value))
            {
                var driving=vehicle as DrivingEntity;
                if(driving==null)continue;
                Mix(ref hash,(ulong)vehicle.Id.Value);
                var target=driving.CurrentOrLastDrivingTarget;
                Mix(ref hash,(ulong)(uint)target.X.RawValue);
                Mix(ref hash,(ulong)(uint)target.Y.RawValue);
                Mix(ref hash,driving.TargetIsTerminal?1UL:0UL);
                Mix(ref hash,(ulong)(uint)TargetTolerance(driving));
                Mix(ref hash,(ulong)(uint)RoadSegmentCount(driving));
                Mix(ref hash,DrivesBackwards(driving)?1UL:0UL);
                var navigating=vehicle as PathFindingEntity;
                if(navigating!=null)Mix(ref hash,(ulong)(int)navigating.PfState);
            }
            return unchecked((long)hash);
        }

        static int TargetTolerance(DrivingEntity driving)
        {
            if(TargetToleranceField==null)return -1;
            try{return ((RelTile1f)TargetToleranceField.GetValue(driving)).Value.RawValue;}
            catch{return -1;}
        }

        static int RoadSegmentCount(DrivingEntity driving)
        {
            if(RoadSegmentsField==null)return -1;
            try
            {
                var segments=RoadSegmentsField.GetValue(driving);
                if(segments==null)return -1;
                var count=AccessTools.Property(segments.GetType(),"Length")
                    ??AccessTools.Property(segments.GetType(),"Count");
                return count==null?-1:(int)count.GetValue(segments,null);
            }
            catch{return -1;}
        }

        static bool DrivesBackwards(DrivingEntity driving)
        {
            if(DriveBackwardsField==null)return false;
            try{return (bool)DriveBackwardsField.GetValue(driving);}
            catch{return false;}
        }

        /// <summary>Per-vehicle intent, for the entity dumps.</summary>
        public static string DescribeIntent(DrivingEntity driving)
        {
            if(driving==null)return "";
            var target=driving.CurrentOrLastDrivingTarget;
            return $" cible={target} terminale={driving.TargetIsTerminal} "
                +$"tolerance={TargetTolerance(driving)} segments={RoadSegmentCount(driving)} "
                +$"marcheArriere={DrivesBackwards(driving)}";
        }

        /// <summary>
        /// The pathfinder's own phase, kept apart from the vehicles' physical state. Measurements
        /// showed the two peers running one search cycle out of step with each other while every
        /// visible vehicle field still agreed, and the difference resolving itself within a handful
        /// of frames. That is the pathfinder catching up, not a divergence, so it is reported and
        /// never used on its own to replace a player's world.
        /// </summary>
        public long PathFindingFingerprint()
        {
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            ulong hash=14695981039346656037UL;
            foreach(var vehicle in manager.GetAllEntitiesOfType<DynamicGroundEntity>().OrderBy(x=>x.Id.Value))
            {
                var navigating=vehicle as PathFindingEntity;
                if(navigating==null)continue;
                Mix(ref hash,(ulong)vehicle.Id.Value);
                Mix(ref hash,(ulong)(int)navigating.PfState);
                var driving=vehicle as DrivingEntity;
                if(driving!=null)Mix(ref hash,driving.IsDriving?1UL:0UL);
            }
            MixPathFindingProgress(ref hash);
            return unchecked((long)hash);
        }

        object pathFindingManager;
        bool pathFindingUnavailableLogged;

        /// <summary>
        /// How far the shared pathfinder has got: how many vehicles are queued, which one is being
        /// solved and how much of its budget is left. Two peers were observed with every vehicle
        /// field identical except one excavator whose PfState was Idle on one side and PathFinding
        /// on the other, so a search finished one step apart. That timing lives here, and nowhere
        /// in the entity state, which is why it has to be read directly.
        /// </summary>
        object PathFinderInstance()
        {
            if(PathFinderField==null)return null;
            if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
            return PathFinderField.GetValue(pathFindingManager);
        }

        /// <summary>
        /// The pathfinder's search counter. It seeds goal selection for every search, and goal
        /// selection decides which of several equally good destinations a vehicle aims at — which
        /// is why two peers were seen steering the same vehicle by the same amount in opposite
        /// directions. Returns -1 when it cannot be read.
        /// </summary>
        public int CurrentPathFinderId()
        {
            try
            {
                var finder=PathFinderInstance();
                var id=finder==null?null:AccessTools.Property(finder.GetType(),"CurrentPfId");
                return id==null?-1:(int)id.GetValue(finder,null);
            }
            catch{return -1;}
        }

        /// <summary>
        /// Forces the counter to the host's value. The generator it seeds is created by the game as
        /// Unrestricted, meaning the game's own determinism validator deliberately ignores it, so
        /// nothing in the engine guarantees the two peers agree on it. Applied only while no search
        /// is running, so an in-flight task is never reseeded underneath itself.
        /// </summary>
        public bool TrySetPathFinderId(int value)
        {
            try
            {
                if(CurrentTaskField==null)return false;
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                var task=CurrentTaskField.GetValue(pathFindingManager);
                var hasValue=task==null?null:AccessTools.Property(task.GetType(),"HasValue");
                if(hasValue!=null&&(bool)hasValue.GetValue(task,null))return false;
                var finder=PathFinderInstance();
                if(finder==null)return false;
                var field=AccessTools.Field(finder.GetType(),"<CurrentPfId>k__BackingField");
                if(field==null)return false;
                if((int)field.GetValue(finder)==value)return false;
                field.SetValue(finder,value);
                return true;
            }
            catch{return false;}
        }

        void MixPathFindingProgress(ref ulong hash)
        {
            if(PathFindingManagerType==null||WaitingTasksField==null)return;
            try
            {
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                Mix(ref hash,(ulong)(uint)CurrentPathFinderId());
                var queue=WaitingTasksField.GetValue(pathFindingManager);
                var count=queue==null?null:AccessTools.Property(queue.GetType(),"Count");
                Mix(ref hash,count==null?0UL:(ulong)(int)count.GetValue(queue,null));
                if(StepsRemainingField!=null)Mix(ref hash,(ulong)(uint)(int)StepsRemainingField.GetValue(pathFindingManager));
                if(CurrentTaskField!=null)
                {
                    // Never String.GetHashCode here: it is not guaranteed to agree between two
                    // processes, which would manufacture desynchronizations rather than detect them.
                    var task=CurrentTaskField.GetValue(pathFindingManager);
                    var text=task==null?"":task.ToString();
                    Mix(ref hash,(ulong)text.Length);
                    foreach(var c in text)Mix(ref hash,c);
                }
            }
            catch(Exception e)
            {
                if(!pathFindingUnavailableLogged)
                {
                    pathFindingUnavailableLogged=true;
                    trace?.Invoke("[pathfinding] état interne illisible, non inclus dans le contrôle : "+e.GetBaseException().Message);
                }
            }
        }

        /// <summary>
        /// Human-readable form of the pathfinding state the fingerprint hashes. The fingerprint can
        /// only say that two peers differ; this says how, which is what a fix will need.
        /// </summary>
        static Type clearanceType;
        object clearanceProvider;

        /// <summary>
        /// Number of waiting pathfinding tasks. It sets a quarter of the per-frame step budget
        /// (<c>MaxStepsPerUpdate + Count * 25</c>), so the two peers must agree on it or their
        /// searches stop at different points. Unlike the chunk recompute charge this is ordinary
        /// simulation state and should already match; reported so that the next session says whether
        /// it does.
        /// </summary>
        public int PathFindingQueueLength()
        {
            if(PathFindingManagerType==null||WaitingTasksField==null)return -1;
            try
            {
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                var queue=WaitingTasksField.GetValue(pathFindingManager);
                var count=queue==null?null:AccessTools.Property(queue.GetType(),"Count");
                return count==null?-1:(int)count.GetValue(queue,null);
            }
            catch{return -1;}
        }

        /// <summary>Steps left in the current frame's pathfinding budget.</summary>
        public int PathFindingStepsRemaining()
        {
            if(PathFindingManagerType==null||StepsRemainingField==null)return -1;
            try
            {
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                return (int)StepsRemainingField.GetValue(pathFindingManager);
            }
            catch{return -1;}
        }

        /// <summary>
        /// The recomputed clearance chunk count as the pathfinder now sees it. The mod reports a
        /// constant for it during a session, because the pathfinder charges its step budget for
        /// every chunk it had to recompute and chunk recomputation is a lazy cache whose warmth is
        /// not the same on two machines. A non-zero value here while a session is running means the
        /// patch is not taking effect — most likely the getter was inlined before it was patched —
        /// and the budget is still cache-dependent.
        /// </summary>
        public int RecomputedChunks()
        {
            try
            {
                if(clearanceType==null)
                    clearanceType=typeof(InputScheduler).Assembly.GetType("Mafi.Core.PathFinding.ClearancePathabilityProvider",false);
                if(clearanceType==null)return -1;
                if(clearanceProvider==null)clearanceProvider=resolver.Resolve(clearanceType);
                var property=AccessTools.Property(clearanceType,"RecomputedChunksCount");
                return property==null?-1:(int)property.GetValue(clearanceProvider,null);
            }
            catch{return -1;}
        }

        public string DescribePathFinding()
        {
            if(PathFindingManagerType==null||WaitingTasksField==null)return "gestionnaire de pathfinding introuvable";
            try
            {
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                var queue=WaitingTasksField.GetValue(pathFindingManager);
                var count=queue==null?null:AccessTools.Property(queue.GetType(),"Count");
                var waiting=count==null?-1:(int)count.GetValue(queue,null);
                var remaining=StepsRemainingField==null?-1:(int)StepsRemainingField.GetValue(pathFindingManager);
                var task=CurrentTaskField==null?null:CurrentTaskField.GetValue(pathFindingManager);
                return $"enAttente={waiting} budgetRestant={remaining} rechercheNo={CurrentPathFinderId()} "
                    +$"chunksRecalcules={RecomputedChunks()} "
                    +$"tacheCourante={(task==null?"aucune":task.ToString())}"
                    +"\nfileAttente="+DescribeTaskQueue();
            }
            catch(Exception e){return "illisible : "+e.GetBaseException().Message;}
        }

        /// <summary>
        /// Each queued route request with the priority it was inserted at and the vehicle it is for.
        /// The manager derives that priority from the current step plus the queue's own length, so
        /// one extra task reorders the whole queue: this is the list that should reveal the first
        /// insertion where the two peers part company.
        /// </summary>
        string DescribeTaskQueue()
        {
            if(TasksQueueProperty==null)return "indisponible";
            try
            {
                if(pathFindingManager==null)pathFindingManager=resolver.Resolve(PathFindingManagerType);
                var queue=TasksQueueProperty.GetValue(pathFindingManager,null) as System.Collections.IEnumerable;
                if(queue==null)return "vide";
                var parts=new List<string>();
                foreach(var entry in queue)
                {
                    if(entry==null){parts.Add("?");continue;}
                    var type=entry.GetType();
                    var key=AccessTools.Property(type,"Key");
                    var value=AccessTools.Property(type,"Value");
                    var task=value==null?null:value.GetValue(entry,null);
                    var vehicle=task==null?null:AccessTools.Property(task.GetType(),"Vehicle");
                    var target=vehicle==null?null:vehicle.GetValue(task,null);
                    var id=target==null?null:AccessTools.Property(target.GetType(),"Id");
                    parts.Add((key==null?"?":Convert.ToString(key.GetValue(entry,null)))
                        +":"+(id==null?"?":Convert.ToString(id.GetValue(target,null))));
                    if(parts.Count>=64){parts.Add("…");break;}
                }
                return parts.Count==0?"vide":string.Join(" ",parts.ToArray());
            }
            catch(Exception e){return "illisible : "+e.GetBaseException().Message;}
        }

        static readonly FieldInfo GroundPositionField=AccessTools.Field(typeof(DynamicGroundEntity),"m_groundPosition");
        static readonly FieldInfo DirectionField=AccessTools.Field(typeof(DynamicGroundEntity),"<Direction>k__BackingField");

        /// <summary>
        /// One row per moving entity: what the hard fingerprint hashes, spelled out. The hash says
        /// two peers differ; it cannot say by how much, and the difference turns out to matter
        /// enormously. A truck a third of a millimetre ahead of its twin, heading for the same tile
        /// with the same load, is not a diverged simulation — but it hashes exactly as differently
        /// as a truck on the other side of the island, and the mod used to reload a whole island for
        /// either. This lets the host see which it is looking at.
        /// </summary>
        public void WriteVehicleTable(BinaryWriter writer)
        {
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            var vehicles=manager.GetAllEntitiesOfType<DynamicGroundEntity>().OrderBy(x=>x.Id.Value).ToArray();
            if(vehicles.Length>8192)throw new InvalidDataException("Trop de véhicules pour un relevé.");
            writer.Write(vehicles.Length);
            foreach(var vehicle in vehicles)
            {
                writer.Write(vehicle.Id.Value);
                writer.Write(vehicle.Position2f.X.RawValue);
                writer.Write(vehicle.Position2f.Y.RawValue);
                writer.Write(vehicle.Direction.Degrees.RawValue);
                writer.Write(vehicle.IsSpawned);
                writer.Write(CargoSignature(vehicle));
                var navigating=vehicle as PathFindingEntity;
                writer.Write(navigating==null?-1:(int)navigating.PfState);
            }
        }

        static long CargoSignature(DynamicGroundEntity vehicle)
        {
            var carrier=vehicle as IVehicleForCargoJob;
            if(carrier==null)return 0;
            ulong hash=14695981039346656037UL;
            var cargo=carrier.Cargo;
            Mix(ref hash,(ulong)(cargo.IsEmpty?0:1));
            Mix(ref hash,(ulong)cargo.Quantity.Value);
            var first=cargo;
            Mix(ref hash,(ulong)first.Quantity.Value);
            if(first.Product!=null)foreach(var c in first.Product.Id.ToString())Mix(ref hash,c);
            return unchecked((long)hash);
        }

        public struct VehicleRow
        {
            public int Id;public int X,Y,Direction;public bool Spawned;public long Cargo;public int PfState;
        }

        public static List<VehicleRow> ReadVehicleTable(BinaryReader reader)
        {
            int count=reader.ReadInt32();
            if(count<0||count>8192)throw new InvalidDataException("Relevé de véhicules invalide.");
            var rows=new List<VehicleRow>(count);
            for(int i=0;i<count;i++)
                rows.Add(new VehicleRow{Id=reader.ReadInt32(),X=reader.ReadInt32(),Y=reader.ReadInt32(),
                    Direction=reader.ReadInt32(),Spawned=reader.ReadBoolean(),Cargo=reader.ReadInt64(),
                    PfState=reader.ReadInt32()});
            return rows;
        }

        /// <summary>
        /// Compares a peer's rows against this game's own and describes what differs. Sets
        /// <paramref name="structural"/> when something differs that no amount of waiting can
        /// reconcile — a vehicle only one side has, a different load, a different spawn state — and
        /// reports the largest positional gap in raw fixed-point units so the caller can tell a
        /// vehicle half a step ahead from a vehicle somewhere else entirely.
        /// </summary>
        public string CompareVehicleTable(List<VehicleRow> peer,out bool structural,out int worstPositionGap,
            out int worstDirectionGap,out int differing)
        {
            structural=false;worstPositionGap=0;worstDirectionGap=0;differing=0;
            string structuralCause=null;
            var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
            var mine=manager.GetAllEntitiesOfType<DynamicGroundEntity>().ToDictionary(x=>x.Id.Value);
            var seen=new HashSet<int>();
            // Collected with a severity, then reported worst first. Taking the first six as they
            // came meant taking the six lowest entity ids, since the rows arrive sorted by id: the
            // vehicle that actually forced the recovery — the one carrying a different load, or
            // facing ninety degrees the other way — was never among them. A report has to show what
            // caused the decision, not what happened to be numbered first.
            var notes=new List<KeyValuePair<long,string>>();
            foreach(var row in peer)
            {
                seen.Add(row.Id);
                DynamicGroundEntity vehicle;
                if(!mine.TryGetValue(row.Id,out vehicle))
                {
                    structural=true;differing++;
                    if(structuralCause==null)structuralCause=$"véhicule {row.Id} absent chez l'hôte";
                    notes.Add(new KeyValuePair<long,string>(long.MaxValue,$"{row.Id} absent chez l'hôte"));
                    continue;
                }
                var dx=Math.Abs(vehicle.Position2f.X.RawValue-row.X);
                var dy=Math.Abs(vehicle.Position2f.Y.RawValue-row.Y);
                var gap=Math.Max(dx,dy);
                var turn=HeadingGap(vehicle.Direction.Degrees.RawValue,row.Direction);
                var cargo=CargoSignature(vehicle);
                var navigating=vehicle as PathFindingEntity;
                var state=navigating==null?-1:(int)navigating.PfState;
                if(gap==0&&turn==0&&cargo==row.Cargo&&vehicle.IsSpawned==row.Spawned&&state==row.PfState)continue;
                differing++;
                if(cargo!=row.Cargo||vehicle.IsSpawned!=row.Spawned)
                {
                    structural=true;
                    if(structuralCause==null)
                        structuralCause=cargo!=row.Cargo
                            ?$"chargement du véhicule {row.Id} ({vehicle.Prototype.Id})"
                            :$"présence du véhicule {row.Id} ({vehicle.Prototype.Id})";
                }
                if(gap>worstPositionGap)worstPositionGap=gap;
                if(turn>worstDirectionGap)worstDirectionGap=turn;
                var what=new List<string>();
                if(gap!=0)what.Add($"position {Fix32.FromRaw(gap)}");
                if(turn!=0)what.Add($"cap {Fix32.FromRaw(turn)}°");
                if(cargo!=row.Cargo)what.Add("chargement");
                if(vehicle.IsSpawned!=row.Spawned)what.Add($"présence {vehicle.IsSpawned}/{row.Spawned}");
                if(state!=row.PfState)what.Add($"nav {DescribePfState(state)}/{DescribePfState(row.PfState)}");
                // A difference nothing can reconcile outranks any distance; among the rest, the
                // furthest apart comes first.
                long severity=(cargo!=row.Cargo||vehicle.IsSpawned!=row.Spawned)
                    ?long.MaxValue-1:(long)gap*4+turn;
                notes.Add(new KeyValuePair<long,string>(severity,
                    $"{row.Id} {vehicle.Prototype.Id} écart "+string.Join(", ",what.ToArray())));
            }
            foreach(var id in mine.Keys)
                if(!seen.Contains(id))
                {
                    structural=true;differing++;
                    if(structuralCause==null)structuralCause=$"véhicule {id} absent chez le client";
                    notes.Add(new KeyValuePair<long,string>(long.MaxValue,$"{id} absent chez le client"));
                }
            if(notes.Count==0)return "aucun écart dans le relevé";
            var worst=notes.OrderByDescending(x=>x.Key).Take(6).Select(x=>x.Value).ToList();
            if(notes.Count>worst.Count)worst.Add($"… et {notes.Count-worst.Count} autre(s)");
            if(structuralCause!=null)worst.Add("écart irréconciliable : "+structuralCause);
            return string.Join(" | ",worst.ToArray());
        }

        /// <summary>
        /// Distance between two headings, the short way round. Subtracting raw values makes a
        /// vehicle at 359.9° look 48 degrees away from one at 0.1° instead of a fifth of a degree,
        /// which reported worst-case gaps far larger than anything that had happened.
        /// </summary>
        static int HeadingGap(int a,int b)
        {
            const int FullTurn=360*4096;
            var gap=Math.Abs(a-b)%FullTurn;
            return gap>FullTurn/2?FullTurn-gap:gap;
        }

        static string DescribePfState(int value)
        {
            if(value<0)return "aucun";
            try{return Enum.GetName(typeof(PathFindingEntity).GetProperty("PfState").PropertyType,value)??value.ToString();}
            catch{return value.ToString();}
        }

        static Type saveManagerType;
        object saveManager;

        object SaveManager()
        {
            if(saveManagerType==null)
                saveManagerType=typeof(InputScheduler).Assembly.GetType("Mafi.Core.SaveGame.SaveManager",false);
            if(saveManagerType==null)return null;
            return saveManager??(saveManager=resolver.Resolve(saveManagerType));
        }

        /// <summary>
        /// Whether a save has been asked for and has not yet been written. Reported in the session
        /// log only — nothing waits on it. The game dispatches a pending save from its sync phase,
        /// and that phase runs only as part of a simulation step, so anything that held steps back
        /// until a save had completed would wait for something that could never happen.
        /// </summary>
        public bool SavePending
        {
            get
            {
                try
                {
                    var manager=SaveManager();
                    if(manager==null)return false;
                    var property=AccessTools.Property(manager.GetType(),"IsSavePending");
                    return property!=null&&(bool)property.GetValue(manager,null);
                }
                catch{return false;}
            }
        }

        /// <summary>
        /// Triggers an autosave — the game's own, not an imitation of one.
        ///
        /// It calls the same internal method the game's timer would have called, so the file is
        /// named and timestamped the way autosaves are and, more importantly, is marked as one. That
        /// marking is what puts it in the game's autosave rotation. Asking for a save through the
        /// public entry point instead produces a *manual* save: it would still be written, but the
        /// game would never clean it up, and a save every five minutes that is never deleted fills
        /// a disk over a long session.
        /// </summary>
        public bool RequestAutosave()
        {
            try
            {
                var manager=SaveManager();
                if(manager==null)return false;
                var trigger=AccessTools.Method(manager.GetType(),"triggerAutoSave");
                if(trigger!=null)
                {
                    // Announced, so that the prefix which normally holds this method back lets this
                    // one through: this is the save the mod asked for.
                    var plugin=Plugin.Instance;
                    if(plugin!=null)plugin.PerformingSynchronisedSave=true;
                    try{trigger.Invoke(manager,null);}
                    finally{if(plugin!=null)plugin.PerformingSynchronisedSave=false;}
                    ModShims.ResetVolatileState();
                    return true;
                }
                // Only if that method has been renamed by an update. Writes a real save, but one the
                // game will not rotate, so the session log says so.
                var fallback=AccessTools.Method(manager.GetType(),"RequestGameSave",new[]{typeof(string)});
                if(fallback==null)return false;
                fallback.Invoke(manager,new object[]{DateTime.Now.ToString("yyyy-MM-dd-HHmm")+"-coop-autosave"});
                trace?.Invoke("[save] Sauvegarde écrite comme sauvegarde manuelle : le jeu ne la supprimera pas "
                    +"automatiquement (triggerAutoSave introuvable).");
                return true;
            }
            catch{return false;}
        }

        static Type cameraStateType;
        object cameraState;

        bool cameraReported;

        /// <summary>
        /// The game's camera state, or null with the reason said out loud.
        ///
        /// It lives in Mafi.Core.UiState, and this looked for it in Mafi.Core — so it was never found,
        /// and a silent catch turned that into "nothing to point at". Both names are tried now, and
        /// failing those, any type called UiCameraState in any loaded assembly: a namespace moving
        /// again should cost a line in the log, not a feature.
        /// </summary>
        object CameraState()
        {
            if(cameraStateType==null)
            {
                var core=typeof(InputScheduler).Assembly;
                cameraStateType=core.GetType("Mafi.Core.UiState.UiCameraState",false)
                    ??core.GetType("Mafi.Core.UiCameraState",false)
                    ??AppDomain.CurrentDomain.GetAssemblies()
                        .SelectMany(a=>{try{return a.GetTypes();}catch{return new Type[0];}})
                        .FirstOrDefault(t=>t.Name=="UiCameraState");
                if(cameraStateType==null)
                {
                    if(!cameraReported){cameraReported=true;trace?.Invoke("[ping] Type UiCameraState introuvable dans les assemblages du jeu ; le signalement ne peut pas fonctionner.");}
                    return null;
                }
                trace?.Invoke("[ping] État de caméra trouvé : "+cameraStateType.FullName+".");
            }
            if(cameraState!=null)return cameraState;
            try{cameraState=resolver.Resolve(cameraStateType);}
            catch(Exception e)
            {
                if(!cameraReported){cameraReported=true;trace?.Invoke("[ping] État de caméra non résolu : "+e.GetBaseException().Message);}
                return null;
            }
            return cameraState;
        }

        /// <summary>
        /// The tile this player is looking at, or none if the camera cannot be read. Tile
        /// coordinates, not the engine's — the mod speaks tiles everywhere else and they need no
        /// guessing about scale.
        /// </summary>
        public bool TryGetLookedAtTile(out int x,out int y)
        {
            x=y=0;
            // Every way out says why. This returned false for four different reasons and named none
            // of them, so a wrong type name looked exactly like a camera pointing at nothing.
            var state=CameraState();
            if(state==null)return false;
            try
            {
                var poseField=AccessTools.Field(state.GetType(),"CameraPose");
                if(poseField==null)
                {
                    trace?.Invoke("[ping] Champ CameraPose absent de "+state.GetType().FullName+".");
                    return false;
                }
                var pose=poseField.GetValue(state);
                var pivot=AccessTools.Field(pose.GetType(),"PivotPosition");
                if(pivot==null)
                {
                    trace?.Invoke("[ping] Champ PivotPosition absent de "+pose.GetType().FullName+".");
                    return false;
                }
                var tile=(Tile2f)pivot.GetValue(pose);
                x=tile.X.RawValue;y=tile.Y.RawValue;
                return true;
            }
            catch(Exception e)
            {
                trace?.Invoke("[ping] Lecture de la caméra impossible : "+e.GetBaseException().Message);
                return false;
            }
        }

        /// <summary>Moves this player's view to a tile, keeping their own zoom and angle.</summary>
        public bool LookAtTile(int x,int y)
        {
            try
            {
                var state=CameraState();
                if(state==null)return false;
                var poseField=AccessTools.Field(state.GetType(),"CameraPose");
                if(poseField==null)return false;
                var pose=poseField.GetValue(state);
                var poseType=pose.GetType();
                var pivot=AccessTools.Field(poseType,"PivotPosition");
                var height=AccessTools.Field(poseType,"PivotHeight");
                var radius=AccessTools.Field(poseType,"OrbitRadius");
                var yaw=AccessTools.Field(poseType,"YawAngle");
                var pitch=AccessTools.Field(poseType,"PitchAngle");
                if(pivot==null||height==null||radius==null||yaw==null||pitch==null)return false;
                var target=new Tile2f(Fix32.FromRaw(x),Fix32.FromRaw(y));
                var built=Activator.CreateInstance(poseType,target,height.GetValue(pose),
                    radius.GetValue(pose),yaw.GetValue(pose),pitch.GetValue(pose));
                poseField.SetValue(state,built);
                return true;
            }
            catch(Exception e)
            {
                trace?.Invoke("[ping] Déplacement de la vue impossible : "+e.GetBaseException().Message);
                return false;
            }
        }

#if !COOP_SERVER
        static Type terrainCursorType,cameraControllerType,inputManagerType,inputManagerInterfaceType,globalGfxSettingsType,gameMenuControllerType;
        static MethodInfo tryComputeCurrentPositionMethod;
        static FieldInfo cameraControllerCameraField,controllerGroupField,controllerDisableCameraField,isInGameMenuField;
        static PropertyInfo cameraControllerEnabledProp,activeControllersProp,controllerConfigProp;
        object terrainCursorObj,cameraControllerObj,inputManagerObj;
        bool cursorLookupDone,escapeMenuWasOpen;
        readonly List<UnityEngine.EventSystems.RaycastResult> uiRaycastHits=new List<UnityEngine.EventSystems.RaycastResult>(16);

        void EnsureCursorBridge()
        {
            if(cursorLookupDone)return;
            cursorLookupDone=true;
            try
            {
                if(terrainCursorType==null)
                {
                    Type iControllerType=null,configType=null;
                    foreach(var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            if(terrainCursorType==null)terrainCursorType=asm.GetType("Mafi.Unity.InputControl.TerrainCursor",false);
                            if(cameraControllerType==null)cameraControllerType=asm.GetType("Mafi.Unity.Camera.CameraController",false);
                            if(inputManagerType==null)inputManagerType=asm.GetType("Mafi.Unity.InputControl.UnityInputManager",false);
                            if(inputManagerInterfaceType==null)inputManagerInterfaceType=asm.GetType("Mafi.Unity.IUnityInputMgr",false);
                            if(iControllerType==null)iControllerType=asm.GetType("Mafi.Unity.InputControl.IUnityInputController",false);
                            if(configType==null)configType=asm.GetType("Mafi.Unity.InputControl.ControllerConfig",false);
                            if(globalGfxSettingsType==null)globalGfxSettingsType=asm.GetType("Mafi.Unity.GlobalGfxSettings",false);
                            if(gameMenuControllerType==null)gameMenuControllerType=asm.GetType("Mafi.Unity.InputControl.IGameMenuController",false);
                        }
                        catch{}
                        if(terrainCursorType!=null&&cameraControllerType!=null&&inputManagerType!=null
                            &&inputManagerInterfaceType!=null&&iControllerType!=null&&configType!=null
                            &&globalGfxSettingsType!=null&&gameMenuControllerType!=null)break;
                    }
                    if(globalGfxSettingsType!=null)
                        isInGameMenuField=AccessTools.Field(globalGfxSettingsType,"s_isInGameMenu");
                    if(terrainCursorType!=null)
                        tryComputeCurrentPositionMethod=AccessTools.Method(terrainCursorType,"TryComputeCurrentPosition",new[]{typeof(Tile3f).MakeByRefType()});
                    if(cameraControllerType!=null)
                    {
                        cameraControllerCameraField=AccessTools.Field(cameraControllerType,"Camera");
                        cameraControllerEnabledProp=AccessTools.Property(cameraControllerType,"IsEnabled");
                    }
                    if(inputManagerType!=null)
                        activeControllersProp=AccessTools.Property(inputManagerType,"ActiveControllers");
                    if(iControllerType!=null)
                        controllerConfigProp=AccessTools.Property(iControllerType,"Config");
                    if(configType!=null)
                    {
                        controllerGroupField=AccessTools.Field(configType,"Group");
                        controllerDisableCameraField=AccessTools.Field(configType,"DisableCameraControl");
                    }
                }
                if(terrainCursorType!=null)try{terrainCursorObj=resolver.Resolve(terrainCursorType);}catch{}
                if(cameraControllerType!=null)try{cameraControllerObj=resolver.Resolve(cameraControllerType);}catch{}
                if(inputManagerInterfaceType!=null)try{inputManagerObj=resolver.Resolve(inputManagerInterfaceType);}catch{}
                if(inputManagerObj==null&&inputManagerType!=null)try{inputManagerObj=resolver.Resolve(inputManagerType);}catch{}
                if(inputManagerObj!=null&&activeControllersProp==null)
                    activeControllersProp=AccessTools.Property(inputManagerObj.GetType(),"ActiveControllers");
            }
            catch(Exception e){trace?.Invoke("[cursor] Pont curseur indisponible : "+e.GetBaseException().Message);}
        }

        bool IsGameMenuOpen()
        {
            EnsureCursorBridge();
            try
            {
                if(isInGameMenuField!=null&&(bool)isInGameMenuField.GetValue(null))return true;
                if(inputManagerObj!=null&&activeControllersProp!=null)
                {
                    var active=activeControllersProp.GetValue(inputManagerObj,null) as System.Collections.IEnumerable;
                    if(active!=null)
                        foreach(var controller in active)
                        {
                            if(controller==null)continue;
                            if(gameMenuControllerType!=null&&gameMenuControllerType.IsInstanceOfType(controller))
                                return true;
                            var name=controller.GetType().FullName;
                            if(name!=null&&name.IndexOf("EscapeMenu",StringComparison.Ordinal)>=0)
                                return true;
                        }
                }
            }
            catch{}
            return false;
        }

        bool IsFullscreenUiOpen()
        {
            EnsureCursorBridge();
            if(inputManagerObj==null||activeControllersProp==null||controllerConfigProp==null)return false;
            try
            {
                var active=activeControllersProp.GetValue(inputManagerObj,null) as System.Collections.IEnumerable;
                if(active==null)return false;
                foreach(var controller in active)
                {
                    if(controller==null)continue;
                    var config=controllerConfigProp.GetValue(controller,null);
                    if(config==null)continue;
                    if(controllerDisableCameraField!=null&&(bool)controllerDisableCameraField.GetValue(config))
                        return true;
                    if(controllerGroupField!=null)
                    {
                        var group=controllerGroupField.GetValue(config);
                        if(group!=null&&string.Equals(group.ToString(),"WindowFullscreen",StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            catch{}
            return false;
        }

        bool IsScreenPointOverUi(float unityScreenX,float unityScreenY)
        {
            try
            {
                var es=UnityEngine.EventSystems.EventSystem.current;
                if(es==null)return false;
                uiRaycastHits.Clear();
                var data=new UnityEngine.EventSystems.PointerEventData(es)
                {
                    position=new UnityEngine.Vector2(unityScreenX,unityScreenY),
                };
                es.RaycastAll(data,uiRaycastHits);
                return uiRaycastHits.Count>0;
            }
            catch{return false;}
        }

        bool IsGameCameraActive(out UnityEngine.Camera camera)
        {
            camera=null;
            EnsureCursorBridge();
            if(cameraControllerObj==null||cameraControllerCameraField==null)return false;
            try
            {
                if(cameraControllerEnabledProp!=null&&!(bool)cameraControllerEnabledProp.GetValue(cameraControllerObj,null))
                    return false;
                camera=cameraControllerCameraField.GetValue(cameraControllerObj) as UnityEngine.Camera;
                return camera!=null&&camera.isActiveAndEnabled;
            }
            catch{return false;}
        }

        public bool TryGetCursorTile(out float x,out float y,out float z)
        {
            x=y=z=0f;
            if(!UnityEngine.Application.isFocused)return false;
            if(IsFullscreenUiOpen())return false;
            if(!IsGameCameraActive(out _))return false;
            if(terrainCursorObj==null||tryComputeCurrentPositionMethod==null)return false;
            var mouse=UnityEngine.Input.mousePosition;
            if(mouse.x<0||mouse.y<0||mouse.x>UnityEngine.Screen.width||mouse.y>UnityEngine.Screen.height)return false;
            // Do not broadcast terrain position while the player is mousing over menus or UI windows.
            try
            {
                var es=UnityEngine.EventSystems.EventSystem.current;
                if(es!=null&&es.IsPointerOverGameObject())return false;
            }
            catch{}
            try
            {
                var args=new object[]{default(Tile3f)};
                if(!(bool)tryComputeCurrentPositionMethod.Invoke(terrainCursorObj,args))return false;
                var tile=(Tile3f)args[0];
                x=tile.X.ToFloat();y=tile.Y.ToFloat();z=tile.Z.ToFloat();
                return !float.IsNaN(x)&&!float.IsNaN(y)&&!float.IsNaN(z)
                    &&!float.IsInfinity(x)&&!float.IsInfinity(y)&&!float.IsInfinity(z);
            }
            catch{return false;}
        }

        public bool TryProjectTileToScreen(float tileX,float tileY,float tileZ,out float screenX,out float screenY)
        {
            screenX=screenY=0f;
            if(IsFullscreenUiOpen())return false;
            if(!IsGameCameraActive(out var camera))return false;
            try
            {
                // Mafi.Unity.UnityExtensions.ToVector3(Tile3f): new Vector3(X, Z, Y) * 2f.
                var world=new UnityEngine.Vector3(tileX*2f,tileZ*2f+0.35f,tileY*2f);
                var sp=camera.WorldToScreenPoint(world);
                if(sp.z<=0.1f)return false;
                if(sp.x<-40f||sp.y<-40f||sp.x>UnityEngine.Screen.width+40f||sp.y>UnityEngine.Screen.height+40f)return false;
                // Hide the remote cursor behind any open in-game UI window (ship/research/inspector/bars).
                if(IsScreenPointOverUi(sp.x,sp.y))return false;
                screenX=sp.x;
                screenY=UnityEngine.Screen.height-sp.y;
                return true;
            }
            catch{return false;}
        }
#endif

        static void Mix(ref ulong hash,ulong value)
        {
            unchecked{hash^=value;hash*=1099511628211UL;}
        }

        /// <summary>
        /// Called from the Harmony prefix on GameRunner.performInputUpdate.
        /// GameRunner.Update runs the whole UI input layer in the middle of a simulation step, so a
        /// player click lands in m_mainCommands between CollectCommands and the end of Run. Sweeping
        /// the queue afterwards made those clicks look like simulation-derived commands and replayed
        /// them on one peer only, which is how a Stacker or a transport could exist on a single side.
        /// At this exact point the queue still holds only what the simulation itself scheduled during
        /// this step, so that is what gets claimed as derived. Anything the UI adds afterwards stays
        /// in the queue for the next CollectLocal and travels over the network like any other action.
        /// </summary>
        internal void ClaimSimDerivedCommands()
        {
            if(!inSimStep)return;
            var queue=(Lyst<IInputCommand>)QueueField.GetValue(scheduler);
            if(queue.Count==0){injectedPending.Clear();return;}
            var keep=new List<IInputCommand>();
            foreach(var cmd in queue)
            {
                // GameRunner.Update only calls CollectCommands when it actually advances the
                // simulation. On the frames where it does not, the authoritative batch is still
                // sitting in this queue, and claiming it would delay it by a frame on this peer
                // alone. Leave it exactly where Inject put it.
                if(injectedPending.Contains(cmd)){keep.Add(cmd);continue;}
                if(localDerivedCommands.Count>=Wire.MaxCommandsPerFrame)throw new InvalidDataException("Trop de commandes dérivées en attente.");
                localDerivedCommands.Add(cmd);
                trace?.Invoke($"[cmd] DÉRIVÉE SIMULATION — NON TRANSMISE | pas={Step} | {CommandLog.Describe(cmd)}");
            }
            queue.Clear();queue.AddRange(keep);
            injectedPending.Clear();foreach(var cmd in keep)injectedPending.Add(cmd);
        }
        public GameBridge(DependencyResolver resolver,object runner,Action<string> trace=null)
        {
            this.resolver=resolver;Runner=runner;this.trace=trace;
            ModShims.Apply(trace);ModShims.ResetVolatileState();
            ModShims.WatchOffStepChanges(()=>!inSimStep,()=>Step,trace);
            ModShims.WatchVehicleSearches(()=>Step,trace);
            ModShims.RemoveHeliportDispatch(trace);
            try{ModShims.UnpatchModForDiagnostics(trace);}catch(Exception e){trace?.Invoke("[diagnostic] échec : "+e);}

            // Other mods are allowed to run alongside this one, and are only listed here.
            //
            // They used to be refused outright, because a mod changes what the simulation does and
            // two players running different ones drift apart silently - the worst failure this mod
            // can have. That reasoning was right; the remedy was too blunt. What actually has to hold
            // is that both players run the SAME mods, and that is now checked before a connection is
            // accepted: the compatibility fingerprint covers every assembly in the game's Mods folder,
            // so a difference is refused during the handshake, by name, before any save is sent.
            //
            // A mod the two players share is therefore no more dangerous than the game itself. One
            // they do not share can no longer reach this point.
            ThirdPartyMods=resolver.ResolveAll<Mafi.Core.Mods.IMod>().Implementations
                .Where(m=>m.Manifest.Id!="CoopCaptain"&&m.Manifest.Id!="CoopFoundry"
                    &&!m.GetType().Assembly.GetName().Name.StartsWith("Mafi.",StringComparison.Ordinal))
                .Select(m=>m.Manifest.Id).OrderBy(id=>id,StringComparer.Ordinal).ToArray();
            if(ThirdPartyMods.Length>0)
                trace?.Invoke("Mods tiers actifs ("+ThirdPartyMods.Length+") : "+string.Join(", ",ThirdPartyMods)
                    +". Tous les joueurs doivent avoir exactement les mêmes ; c'est vérifié à la connexion.");
            scheduler=resolver.Resolve<InputScheduler>();saver=resolver.Resolve<SaveManager>();
            serializers=resolver.Resolve<SpecialSerializerFactories>();Sim=resolver.Resolve<SimLoopEvents>();ModShims.TracePathRequests(()=>Sim.CurrentStep.Value,trace);
            Wait.Invoke(Runner,null);Background.SetValue(Runner,false,null);
        }
        /// <summary>
        /// Runs between authoritative steps. Advances GameRunner's interpolation clock at the true
        /// visual speed (<c>dt * speed</c>) in exact Fix32 arithmetic while staying strictly below
        /// <c>SimUpdateDurationMs</c> so no simulation step can ever fire here. Without the speed
        /// factor, x2/x3 only interpolated 33–50% of each step and jumped the rest on every tick.
        /// </summary>
        public void IdleUi(float visualSpeedMult=-1f)
        {
            if(!idleInterpolationBroken&&!Paused)
            {
                var durationFix=(Fix32)SimUpdateDuration.GetValue(Runner,null);
                var accumFix=(Fix32)TimeSinceSimUpdate.GetValue(Runner);
                var availableFix=durationFix-accumFix-0.5f.ToFix32();
                if(availableFix.RawValue>=256)
                {
#if COOP_SERVER
                    float dtMs=16f;
#else
                    float dtMs=Math.Min(100f,Math.Max(0.5f,UnityEngine.Time.unscaledDeltaTime*1000f));
#endif
                    float speed=visualSpeedMult>0f?visualSpeedMult:Math.Max(1,Sim.SimSpeedMult);
                    var wantedFix=(dtMs*speed).ToFix32();
                    var deltaFix=wantedFix<availableFix?wantedFix:availableFix;
                    if(deltaFix.RawValue>=256)
                    {
                        int before=Step;
                        NextUpdateDeltaMs=deltaFix;
                        Update.Invoke(Runner,new object[]{NextUpdateDeltaMs});
                        if(Step!=before)
                        {
                            // Must never happen: only Run may advance the simulation. If the engine ever
                            // steps here the peers would drift apart silently, so interpolation is given
                            // up rather than risked.
                            idleInterpolationBroken=true;
                            trace?.Invoke($"[rendu] Un pas de simulation a eu lieu hors du lot autoritaire ({before} → {Step}). "
                                +"Interpolation d'attente désactivée pour préserver la synchronisation.");
                        }
                        return;
                    }
                }
            }
            Input.Invoke(Runner,null);Render.Invoke(Runner,null);
        }
        /// <summary>
        /// Commands a single player action produced that did not fit in one network frame. They are
        /// sent on the next one, in order, ahead of anything newer.
        /// </summary>
        readonly List<IInputCommand> deferredCapture=new List<IInputCommand>();

        /// <summary>
        /// How many bytes of commands one frame may carry. A frame is capped at
        /// <see cref="Wire.MaxFrame"/>; this leaves a wide margin below it.
        /// </summary>
        const int CaptureByteBudget=Wire.MaxCommandBytesPerFrame;

        /// <summary>
        /// A ceiling on what may wait to be sent. Reaching it means commands are being produced
        /// faster than a frame can carry them for a very long time, which is not something a player
        /// can do by hand.
        /// </summary>
        const int MaxDeferredCommands=65536;

        /// <summary>
        /// Takes this player's actions off the game's queue. <paramref name="owner"/> is who they
        /// are in the shared ordering — nought for the host, and the number the host handed out for
        /// everyone else. It used to be a flag, because there were only ever two of them.
        /// </summary>
        public List<Command> Capture(bool host,byte owner=255)
        {
#if !COOP_SERVER
            bool escapeMenuOpen=!host&&IsGameMenuOpen();
            bool escapeMenuJustClosed=escapeMenuWasOpen&&!escapeMenuOpen;
            escapeMenuWasOpen=escapeMenuOpen;
#else
            bool escapeMenuOpen=false,escapeMenuJustClosed=false;
#endif
            var queue=(Lyst<IInputCommand>)QueueField.GetValue(scheduler);
            var result=new List<Command>();
            int budget=CaptureByteBudget;
            // A single drag across a row of buildings produces one command per building — toggling
            // construction priority on a few dozen of them at once is ordinary play, and it used to
            // end the session outright once it passed a hundred and twenty-eight. Whatever does not
            // fit now waits for the next frame instead, a tenth of a second later.
            var pending=new List<IInputCommand>(deferredCapture);
            deferredCapture.Clear();
            foreach(var cmd in queue)pending.Add(cmd);
            int taken=0;
            foreach(var cmd in pending)
            {
                if(budget<=0||taken>=Wire.MaxCommandsPerFrame)
                {
                    deferredCapture.Add(cmd);
                    continue;
                }
                // Pause and speed are authoritative host controls. Opening the Escape menu on a
                // client schedules a pause command in the base game; forwarding it used to freeze
                // both peers and persist that pause inside the next recovery save.
                if(!host&&(cmd is SetSimPauseStateCmd||cmd is GameSpeedChangeCmd))
                {
                    if(cmd is GameSpeedChangeCmd speedCmd)speedRequest=speedCmd.NewSpeedMultiplier;
                    if(cmd is SetSimPauseStateCmd pauseCmd)
                    {
                        // Forward deliberate pause/resume clicks (Space / HUD button) to the host,
                        // while still ignoring automatic pause/resume caused by opening/closing the
                        // local Escape menu so one player opening Settings does not freeze everyone.
                        if(pauseCmd.IsPaused)
                        {
                            if(!escapeMenuOpen)pauseRequest=1;
                        }
                        else
                        {
                            if(!escapeMenuJustClosed)pauseRequest=-1;
                        }
                    }
                    trace?.Invoke($"[cmd] ABANDONNÉE (pause/vitesse côté client, esc={escapeMenuOpen}/{escapeMenuJustClosed}) | pas={Step} | {CommandLog.Describe(cmd)}");
                    continue;
                }
                // Tutorial messages and UI message notifications (tutorials, ship exploration results,
                // research finished, refugees, etc.) belong to each player: MessagesManager adds
                // NewMessageNotification based on each player's local tutorial progress tracker, and
                // MarkMessageAsReadCmd removes notifications locally, so MessageNotificationId counters
                // and active notification lists diverge between host and client. Sending either command
                // over the network causes "Message with id N could not be found" mismatches and false
                // resyncs whenever any player dismisses an event or tutorial notification.
                if(cmd is Mafi.Core.Messages.MarkMessageAsReadCmd
                    || cmd is Mafi.Core.MessageNotifications.MessageNotificationDismissCmd)
                {
                    if(localDerivedCommands.Count>=Wire.MaxCommandsPerFrame)throw new InvalidDataException("Trop de commandes dérivées en attente.");
                    localDerivedCommands.Add(cmd);
                    trace?.Invoke($"[cmd] LOCALE (message/notification propre à ce joueur) | pas={Step} | {CommandLog.Describe(cmd)}");
                    continue;
                }
                TraceCommand(cmd,true);
                var id=++nextId;var bytes=Encode(cmd);
                budget-=bytes.Length+16;taken++;
                if(owner==255)owner=(byte)(host?0:1);
                trace?.Invoke($"[cmd] CAPTURÉE {owner}:{id} | rôle={(host?"hôte":"joueur "+owner)} pas={Step} octets={bytes.Length} sha={CommandLog.Fingerprint(bytes)} | {CommandLog.Describe(cmd)}");
                // Execute the exact serialized snapshot on both peers. Some construction tools
                // retain and mutate their BatchCreate command after it has been scheduled. Using
                // that live UI object locally made one peer build a different subset of entities.
                LocalCommands.Add(id,cmd);localSnapshots.Add(id,Decode(bytes));
                result.Add(new Command{Owner=owner,Id=id,Data=bytes});
            }
            queue.Clear();
            if(deferredCapture.Count>0)
            {
                if(deferredCapture.Count>MaxDeferredCommands)
                    throw new InvalidDataException("Trop de commandes en attente.");
                trace?.Invoke($"[cmd] {taken} commande(s) envoyée(s) à ce pas, "
                    +$"{deferredCapture.Count} reportée(s) au suivant | pas={Step}");
            }
            return result;
        }
        /// <summary>
        /// Plays the agreed batch into the game. <paramref name="owner"/> says which of the commands
        /// are this player's own, so that their own copy is executed rather than a decoded twin.
        /// </summary>
        public void Inject(IEnumerable<Command> commands,bool host,byte owner=255)
        {
            var queue=(Lyst<IInputCommand>)QueueField.GetValue(scheduler);
            if(queue.Count!=0)throw new InvalidOperationException("Commandes locales non collectées.");
            injectedPending.Clear();
            if(localDerivedCommands.Count!=0)
            {
                trace?.Invoke($"[cmd] RÉINJECTION LOCALE de {localDerivedCommands.Count} commande(s) dérivée(s) | rôle={(host?"hôte":"client")} pas={Step}");
                foreach(var cmd in localDerivedCommands){queue.Add(cmd);injectedPending.Add(cmd);}
                localDerivedCommands.Clear();
            }
            foreach(var cmd in commands)
            {
                IInputCommand input,original=null;
                if(cmd.Owner==(owner==255?(byte)(host?0:1):owner))
                {
                    if(!LocalCommands.TryGetValue(cmd.Id,out original)||!localSnapshots.TryGetValue(cmd.Id,out input))
                        throw new InvalidDataException("Commande locale inconnue.");
                    LocalCommands.Remove(cmd.Id);localSnapshots.Remove(cmd.Id);
                }
                else
                {
                    input=Decode(cmd.Data);TraceCommand(input,false);
                    trace?.Invoke($"[cmd] REÇUE {cmd.Owner}:{cmd.Id} | rôle={(host?"hôte":"client")} pas={Step} octets={cmd.Data.Length} sha={CommandLog.Fingerprint(cmd.Data)} | {CommandLog.Describe(input)}");
                }
                if(original!=null)
                    trace?.Invoke($"[cmd] PLANIFIÉE {cmd.Owner}:{cmd.Id} (copie locale) | rôle={(host?"hôte":"client")} pas={Step} sha={CommandLog.Fingerprint(cmd.Data)} | {CommandLog.Describe(input)}");
                var key=CommandKey(cmd.Owner,cmd.Id);
                // Every command of a frame is tracked until both peers have reported its result,
                // so this has to hold more than one frame's worth or a large drag would break it.
                if(trackedCommands.ContainsKey(key)||trackedCommands.Count>=Wire.MaxCommandsPerFrame*4)
                    throw new InvalidDataException("Suivi de commande invalide.");
                queue.Add(input);injectedPending.Add(input);
                trackedCommands.Add(key,new TrackedCommand{Owner=cmd.Owner,Id=cmd.Id,Input=input,Original=original});
            }
        }

        static string CommandKey(byte owner,long id)=>owner.ToString()+":"+id.ToString();

        public void WriteLastResults(BinaryWriter writer)
        {
            var ready=trackedCommands.Where(x=>x.Value.Input.IsProcessed).ToArray();
            writer.Write(ready.Length);
            foreach(var entry in ready)
            {
                var tracked=entry.Value;var input=tracked.Input;
                MirrorProcessedState(tracked);
                trace?.Invoke($"[cmd] RÉSULTAT CLIENT {tracked.Owner}:{tracked.Id} | pas={Step} | {input.GetType().FullName} | {CommandLog.Result(input)}");
                var bytes=EncodeProcessed(input);
                if(bytes.Length>262144)throw new InvalidDataException("Résultat de commande trop volumineux.");
                writer.Write(tracked.Owner);writer.Write(tracked.Id);writer.Write(bytes.Length);writer.Write(bytes);
            }
            foreach(var entry in ready)trackedCommands.Remove(entry.Key);
        }

        /// <summary>Snapshot of commands processed during one host frame, for pipelined Ack checks.</summary>
        internal sealed class FrameCommandResults
        {
            public readonly Dictionary<string,IInputCommand> Processed=new Dictionary<string,IInputCommand>();
        }

        /// <summary>
        /// Drains all commands finished up to this frame boundary into an immutable snapshot.
        /// Mirrors processed state onto the host's live UI commands immediately so cut/paste tools respond
        /// without waiting for remote peers, while letting multiple frames stay in flight concurrently.
        /// </summary>
        internal FrameCommandResults CaptureProcessedResults()
        {
            var snap=new FrameCommandResults();
            List<string> done=null;
            foreach(var entry in trackedCommands)
            {
                if(!entry.Value.Input.IsProcessed)continue;
                MirrorProcessedState(entry.Value);
                snap.Processed.Add(entry.Key,entry.Value.Input);
                if(done==null)done=new List<string>();
                done.Add(entry.Key);
            }
            if(done!=null)foreach(var key in done)trackedCommands.Remove(key);
            return snap;
        }

        /// <summary>
        /// Compares a peer's Ack command results against the exact snapshot captured when the host
        /// finished that frame. Does not mutate <paramref name="expected"/>, so multiple peers can be
        /// verified against the same frame snapshot independently.
        /// </summary>
        internal string CompareFrameResults(BinaryReader reader,FrameCommandResults expected)
        {
            int count=reader.ReadInt32();
            if(count<0||count>Wire.MaxCommandsPerFrame*4)throw new InvalidDataException("Nombre de résultats invalide.");
            int expectedCount=expected?.Processed.Count??0;
            string mismatch=count==expectedCount?null:$"Nombre de résultats disponibles différent : hôte {expectedCount}, client {count}.";
            for(int i=0;i<count;i++)
            {
                byte owner=reader.ReadByte();long id=reader.ReadInt64();var key=CommandKey(owner,id);
                int size=reader.ReadInt32();
                if(size<=0||size>262144)throw new InvalidDataException("Résultat de commande invalide.");
                var remoteBytes=Wire.Exact(reader.BaseStream,size);
                var remote=DecodeProcessed(remoteBytes);
                if(expected==null||!expected.Processed.TryGetValue(key,out var local))
                    mismatch=mismatch??$"Résultat client inconnu pour la commande {owner}:{id}.";
                else
                {
                    trace?.Invoke($"[cmd] RÉSULTAT HÔTE {owner}:{id} | pas={Step} | {local.GetType().FullName} | hôte : {CommandLog.Result(local)} | client : {CommandLog.Result(remote)}");
                    if(!local.IsProcessed)mismatch=mismatch??$"Commande {local.GetType().Name} traitée uniquement par le client.";
                    else if(remote.GetType()!=local.GetType())mismatch=mismatch??$"Type de résultat différent pour la commande {owner}:{id}.";
                    else if(remote.ProcessedAtStep.Value!=local.ProcessedAtStep.Value)
                        mismatch=mismatch??$"Pas de traitement différent pour {local.GetType().Name} : hôte {local.ProcessedAtStep.Value}, client {remote.ProcessedAtStep.Value}.";
                    else if(remote.ResultSet!=local.ResultSet)mismatch=mismatch??$"Résultat absent sur un joueur pour {local.GetType().Name}.";
                    else if(remote.ResultSet&&(!local.ResultEqualTo(remote)||local.HasError!=remote.HasError||local.ErrorMessage!=remote.ErrorMessage))
                    {
                        var localBytes=EncodeProcessed(local);
                        if(local is Mafi.Core.MessageNotifications.MessageNotificationDismissCmd)
                            trace?.Invoke($"[cmd] ÉCART IGNORÉ (notification UI locale) {owner}:{id} | "
                                +$"hôte '{ResultText(local)}', client '{ResultText(remote)}' ; aucune reprise.");
                        else if(Wire.Equal(localBytes,remoteBytes))
                            trace?.Invoke($"[cmd] RÉSULTATS IDENTIQUES OCTET À OCTET {owner}:{id} | "
                                +$"{local.GetType().Name} | l'égalité du jeu les dit différents (résultat "
                                +"sans égalité de valeur) ; aucune reprise.");
                        else
                            mismatch=mismatch??$"Résultat différent pour {local.GetType().Name} : "
                                +$"hôte '{ResultText(local)}', client '{ResultText(remote)}' "
                                +$"({localBytes.Length} octets contre {remoteBytes.Length}, "
                                +$"sha hôte {Describe(localBytes)}, sha client {Describe(remoteBytes)}).";
                    }
                }
            }
            return mismatch;
        }

        /// <summary>
        /// Checks one player's command results against the host's own.
        ///
        /// <paramref name="consume"/> says whether to forget the commands afterwards. With several
        /// players the host has to weigh the same results against each of them in turn, and
        /// forgetting them on the first would leave nothing to compare the others with — so they are
        /// only let go once everyone has answered.
        /// </summary>
        public string CompareLastResults(BinaryReader reader,bool consume=true)
        {
            int count=reader.ReadInt32();
            // One result per command of a frame, so this has to keep pace with how many commands a
            // frame may carry.
            if(count<0||count>Wire.MaxCommandsPerFrame*4)throw new InvalidDataException("Nombre de résultats invalide.");
            var hostReady=trackedCommands.Where(x=>x.Value.Input.IsProcessed).ToArray();
            string mismatch=count==hostReady.Length?null:$"Nombre de résultats disponibles différent : hôte {hostReady.Length}, client {count}.";
            for(int i=0;i<count;i++)
            {
                byte owner=reader.ReadByte();long id=reader.ReadInt64();var key=CommandKey(owner,id);
                int size=reader.ReadInt32();
                if(size<=0||size>262144)throw new InvalidDataException("Résultat de commande invalide.");
                var remoteBytes=Wire.Exact(reader.BaseStream,size);
                var remote=DecodeProcessed(remoteBytes);
                if(!trackedCommands.TryGetValue(key,out var tracked))mismatch=mismatch??$"Résultat client inconnu pour la commande {owner}:{id}.";
                else
                {
                    var local=tracked.Input;
                    MirrorProcessedState(tracked);
                    trace?.Invoke($"[cmd] RÉSULTAT HÔTE {owner}:{id} | pas={Step} | {local.GetType().FullName} | hôte : {CommandLog.Result(local)} | client : {CommandLog.Result(remote)}");
                    if(!local.IsProcessed)mismatch=mismatch??$"Commande {local.GetType().Name} traitée uniquement par le client.";
                    else if(remote.GetType()!=local.GetType())mismatch=mismatch??$"Type de résultat différent pour la commande {owner}:{id}.";
                    else if(remote.ProcessedAtStep.Value!=local.ProcessedAtStep.Value)
                        mismatch=mismatch??$"Pas de traitement différent pour {local.GetType().Name} : hôte {local.ProcessedAtStep.Value}, client {remote.ProcessedAtStep.Value}.";
                    else if(remote.ResultSet!=local.ResultSet)mismatch=mismatch??$"Résultat absent sur un joueur pour {local.GetType().Name}.";
                    else if(remote.ResultSet&&(!local.ResultEqualTo(remote)||local.HasError!=remote.HasError||local.ErrorMessage!=remote.ErrorMessage))
                    {
                        // ResultEqualTo compares results with Equals, which for a result that is a
                        // reference type without value equality — an ImmutableArray of tiles, say —
                        // is reference equality. The host's own result and the one just decoded from
                        // the wire are necessarily different objects, so such a command reports a
                        // difference every single time it is used, however identical the two
                        // results are. Measured: three recoveries in three minutes from a player
                        // removing surface designations, which then stopped the session.
                        //
                        // So a reported difference is confirmed against the serialized bytes before
                        // it is believed. Identical bytes mean identical results, whatever Equals
                        // says about the two objects holding them.
                        var localBytes=EncodeProcessed(local);
                        if(local is Mafi.Core.MessageNotifications.MessageNotificationDismissCmd)
                            trace?.Invoke($"[cmd] ÉCART IGNORÉ (notification UI locale) {owner}:{id} | "
                                +$"hôte '{ResultText(local)}', client '{ResultText(remote)}' ; aucune reprise.");
                        else if(Wire.Equal(localBytes,remoteBytes))
                            trace?.Invoke($"[cmd] RÉSULTATS IDENTIQUES OCTET À OCTET {owner}:{id} | "
                                +$"{local.GetType().Name} | l'égalité du jeu les dit différents (résultat "
                                +"sans égalité de valeur) ; aucune reprise.");
                        else
                            mismatch=mismatch??$"Résultat différent pour {local.GetType().Name} : "
                                +$"hôte '{ResultText(local)}', client '{ResultText(remote)}' "
                                +$"({localBytes.Length} octets contre {remoteBytes.Length}, "
                                +$"sha hôte {Describe(localBytes)}, sha client {Describe(remoteBytes)}).";
                    }
                    if(consume)trackedCommands.Remove(key);
                }
            }
            return mismatch;
        }

        /// <summary>
        /// Lets go of results nobody will ever be weighed against: those of a frame no player was in
        /// step for. A player catching up reports them in answers that are not checked, so the host
        /// used to keep them, and the first checked answer after the catch-up then found "host 1,
        /// client 0" and reloaded everyone for a difference that did not exist.
        /// </summary>
        public void ForgetUnverifiedResults()
        {
            var done=new List<string>();
            foreach(var entry in trackedCommands)if(entry.Value.Input.IsProcessed){MirrorProcessedState(entry.Value);done.Add(entry.Key);}
            foreach(var key in done)trackedCommands.Remove(key);
        }

        /// <summary>Forgets the commands every player has now reported on.</summary>
        public void ForgetComparedResults()
        {
            var done=new List<string>();
            foreach(var entry in trackedCommands)if(entry.Value.Input.IsProcessed)done.Add(entry.Key);
            foreach(var key in done)trackedCommands.Remove(key);
        }

        static void MirrorProcessedState(TrackedCommand tracked)
        {
            if(tracked.Original==null||tracked.Original.IsProcessedAndSynced)return;
            var source=tracked.Input;var target=tracked.Original;
            if(!source.IsProcessed||source.GetType()!=target.GetType())return;
            CopyCommandField(source,target,"m_result");
            CopyCommandField(source,target,"m_errorMessage");
            // Outputs some tools read back from their own command once it is processed, and which
            // never travel because the game does not save them: the cut tool waits for
            // CutConfigsOut to know what to put under the cursor. Without this copy the cut
            // went through on every island and the pasting never started.
            foreach(var field in OutputFields(source.GetType()))field.SetValue(target,field.GetValue(source));
            CopyCommandField(source,target,"<ProcessedAtStep>k__BackingField");
            SetCommandField(target,"<IsProcessedAndSynced>k__BackingField",true);
        }

        static readonly Dictionary<Type,FieldInfo[]> outputFields=new Dictionary<Type,FieldInfo[]>();
        static FieldInfo[] OutputFields(Type type)
        {
            if(outputFields.TryGetValue(type,out var fields))return fields;
            fields=type.GetFields(BindingFlags.Instance|BindingFlags.Public)
                .Where(f=>!f.IsInitOnly&&f.GetCustomAttributes(true).Any(a=>a.GetType().Name=="DoNotSaveAttribute"))
                .ToArray();
            outputFields[type]=fields;
            return fields;
        }

        int syncQueueStart=-1;
        /// <summary>
        /// GameRunner.performSyncUpdate runs inside an authoritative step, and the game collects its
        /// queue straight after it. Tools that act from their sync handler - the cut tool, the
        /// delete tool, quick rotate - put their command in the queue at that moment, so the game
        /// took it along with the agreed batch and ran it on this island alone: the cut entities
        /// vanished on one side only and the session had to be reloaded. What the sync handlers add
        /// is now taken back out before the game collects it, and sent like any other click.
        /// </summary>
        internal void SyncUpdateStarting()
        {
            syncQueueStart=inSimStep?((Lyst<IInputCommand>)QueueField.GetValue(scheduler)).Count:-1;
        }
        internal void SyncUpdateEnded()
        {
            int start=syncQueueStart;syncQueueStart=-1;
            if(start<0)return;
            var queue=(Lyst<IInputCommand>)QueueField.GetValue(scheduler);
            if(queue.Count<=start)return;
            var all=queue.ToArray();
            queue.Clear();
            for(int i=0;i<start;i++)queue.Add(all[i]);
            for(int i=start;i<all.Length;i++)
            {
                deferredCapture.Add(all[i]);
                trace?.Invoke($"[cmd] ACTION D'OUTIL RETENUE POUR ENVOI | pas={Step} | {CommandLog.Describe(all[i])}");
            }
        }

        static void CopyCommandField(IInputCommand source,IInputCommand target,string name)
        {
            var field=FindCommandField(source.GetType(),name);
            if(field==null)throw new MissingFieldException(source.GetType().FullName,name);
            field.SetValue(target,field.GetValue(source));
        }

        static void SetCommandField(IInputCommand target,string name,object value)
        {
            var field=FindCommandField(target.GetType(),name);
            if(field==null)throw new MissingFieldException(target.GetType().FullName,name);
            field.SetValue(target,value);
        }

        static FieldInfo FindCommandField(Type type,string name)
        {
            for(var current=type;current!=null;current=current.BaseType)
            {
                var field=current.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic);
                if(field!=null)return field;
            }
            return null;
        }

        /// <summary>
        /// Drops everything local that has not been agreed on yet. A recovery replaces the world, so
        /// commands still waiting to be sent belong to a state that no longer exists — including any
        /// held back for the next frame, which would otherwise arrive after the reload and act on
        /// entities that may no longer be there.
        /// </summary>
        public void ClearLocalCommands()
        {LocalCommands.Clear();localSnapshots.Clear();deferredCapture.Clear();}

        /// <summary>Short hash of a serialized result, so two of them can be told apart in a log.</summary>
        static string Describe(byte[] bytes)
        {
            using(var sha=SHA256.Create())
            {
                var hash=sha.ComputeHash(bytes);
                return BitConverter.ToString(hash,0,6).Replace("-",string.Empty);
            }
        }

        /// <summary>
        /// A result in words. Most are a number or a flag and print themselves; a collection prints
        /// only its type name, which in a report saying two results differ reads as two identical
        /// strings and says nothing at all. Collections are therefore described by what they hold.
        /// </summary>
        static string ResultText(IInputCommand input)
        {
            if(!input.ResultSet)return "échec sans résultat";
            if(input.HasError)return input.ErrorMessage;
            var result=input.GetResultObject();
            if(result==null)return "null";
            var items=result as System.Collections.IEnumerable;
            if(items!=null&&!(result is string))
            {
                var written=new List<string>();int count=0;
                foreach(var item in items)
                {
                    count++;
                    if(written.Count<8)written.Add(Convert.ToString(item));
                }
                return $"{result.GetType().Name} de {count} élément(s)"
                    +(count==0?"":" : "+string.Join(", ",written.ToArray())+(count>written.Count?", …":""));
            }
            return Convert.ToString(result);
        }

        byte[] EncodeProcessed(IInputCommand input)
        {
            using(var m=new MemoryStream())
            {
                using(var w=new BlobWriter(m,serializers.SpecialSerializersForGame))
                {w.WriteGeneric(input);w.FinalizeSerialization();}
                return m.ToArray();
            }
        }

        IInputCommand DecodeProcessed(byte[] bytes)
        {
            using(var m=new MemoryStream(bytes,false))
            {
                var r=new BlobReader(m,RuntimeChecks.CurrentSaveVersion,serializers.SpecialSerializersForGame);
                var input=r.ReadGenericAs<IInputCommand>();
                if(input==null||!Allowed(input.GetType()))throw new InvalidDataException("Type de résultat de commande interdit.");
                r.FinalizeLoading(resolver);
                // BlobReader fills generated command fields during FinalizeLoading.
                if(!input.IsProcessed)throw new InvalidDataException("Résultat de commande non finalisé.");
                if(r.GetRemainingBytes()!=0)throw new InvalidDataException("Données de résultat superflues.");
                r.Destroy();return input;
            }
        }
        void TraceCommand(IInputCommand input,bool local)
        {
            var name=input.GetType().FullName;
            var set=local?observedLocalTypes:observedRemoteTypes;
            if(set.Add(name))trace?.Invoke($"Premier type de commande {(local?"locale":"distante")} : {name}.");
        }
        byte[] Encode(IInputCommand input)
        {
            if(!Allowed(input.GetType()))throw new InvalidDataException("Commande non prise en charge : "+input.GetType().FullName);
            using(var m=new MemoryStream())
            {
                using(var w=new BlobWriter(m,serializers.SpecialSerializersForGame))
                {w.WriteGeneric(input.ShallowCloneWithoutResult());w.FinalizeSerialization();}
                var bytes=m.ToArray();if(bytes.Length>262144)throw new InvalidDataException("Commande trop volumineuse.");return bytes;
            }
        }
        static bool Allowed(Type t) => typeof(IInputCommand).IsAssignableFrom(t)&&!t.IsAbstract&&
            t.Namespace!="Mafi.Core.Console"&&t.Namespace!="Mafi.Core.SaveGame"&&
            (t.Assembly.GetName().Name=="Mafi.Core"||t.Assembly.GetName().Name=="Mafi.Base"||t.Assembly.GetName().Name=="Mafi.TrainsDlc");
        IInputCommand Decode(byte[] bytes)
        {
            // Authenticated trusted peers only: this is the game's own binary format.
            // It must not be exposed as an unauthenticated Internet deserialization endpoint.
            using(var m=new MemoryStream(bytes,false))
            {
                var r=new BlobReader(m,RuntimeChecks.CurrentSaveVersion,serializers.SpecialSerializersForGame);
                var input=r.ReadGenericAs<IInputCommand>();
                if(input==null||!Allowed(input.GetType()))throw new InvalidDataException("Type de commande interdit.");
                r.FinalizeLoading(resolver);
                if(r.GetRemainingBytes()!=0)throw new InvalidDataException("Données de commande superflues.");
                r.Destroy();
                if(input.IsProcessed)throw new InvalidDataException("Commande déjà exécutée.");
                return input;
            }
        }
        public byte[] Digest()
        {
            var timer=Stopwatch.StartNew();
            Wait.Invoke(Runner,null);
            var entities=resolver.Resolve<EntitiesManager>().GetAllEntitiesOfType<IEntity>().OrderBy(x=>x.Id.Value).ToArray();
            var terrain=resolver.Resolve<TerrainManager>();
            var terrainData=(TerrainManager.TerrainData)TerrainDataField.GetValue(terrain);
            var terrainFingerprint=TerrainFingerprint.Compute(ref terrainData);
            var products=resolver.Resolve<ProductsManager>().ProductStats.OrderBy(x=>x.Product.Id.ToString(),StringComparer.Ordinal).ToArray();
            var workers=resolver.Resolve<IWorkersManager>();
            var settlements=resolver.Resolve<SettlementsManager>();
            var research=resolver.Resolve<ResearchManager>();
            var upoints=resolver.Resolve<UpointsManager>();
            using(var raw=new MemoryStream())
            {
                // A plain writer, not the game's BlobWriter.
                //
                // BlobWriter does not only write the values handed to it: it also emits the
                // serializer's own type and reference tables, and those describe the process, not the
                // simulation. Two peers running the identical world produced digests differing by 317
                // bytes in a run of type names - Mafi.LazyResolve`1[[Mafi.Core.Trains.TrainLinesManager
                // - with the 28 million bytes before and the 16 million after byte-for-byte equal. The
                // mod declared a desynchronization and reloaded every player from the host, every few
                // minutes, over nothing. Worse, each of those reloads moves vehicles mid-journey, so
                // the false alarm went on to produce the real divergences it then reported.
                //
                // Installing other mods makes it far more likely, because every mod adds types to
                // those tables - which is why this surfaced the day sessions with mods began.
                //
                // So every value is now written by hand, as integers. Nothing reaches this stream
                // that is not simulation state.
                using(var writer=new BinaryWriter(raw,System.Text.Encoding.UTF8,true))
                {
                    // This projection deliberately contains simulation values only. The normal save graph
                    // also owns UI callbacks and object-reference ordering that differ between processes.
                    // Section markers, so that a byte-for-byte comparison of two peers' projections
                    // lands in a named part instead of an offset. Entities, terrain and pathfinding
                    // already had their own dumps; products, research and population did not, and a
                    // difference in those was indistinguishable from a difference anywhere else.
                    writer.Write("HEAD");
                    writer.Write(3);
                    writer.Write(Step);
                    writer.Write(Sim.IsSimPaused);
                    writer.Write(Sim.SimSpeedMult);
                    writer.Write("TERR");
                    writer.Write(terrainData.Width);writer.Write(terrainData.Height);
                    writer.Write(terrainFingerprint.FormatVersion);writer.Write(terrainFingerprint.Heights);
                    writer.Write(terrainFingerprint.Surfaces);writer.Write(terrainFingerprint.Flags);
                    writer.Write(terrainFingerprint.Materials);
                    writer.Write("PEOP");
                    writer.Write(workers.AmountOfFreeWorkersOrMissing);writer.Write(workers.NumberOfWorkersWithheld);
                    writer.Write(settlements.GetTotalPopulation());writer.Write(settlements.GetTotalPopulationWithoutHomeless());
                    writer.Write(settlements.NumberOfHomeless);writer.Write(settlements.TotalHousingCapacity);
                    writer.Write(upoints.Quantity.Value);writer.Write(upoints.TotalUnityCap.Value.RawValue);
                    writer.Write("PROD");
                    writer.Write(products.Length);
                    foreach(var stats in products)
                    {
                        writer.Write(stats.Product.Id.ToString());
                        writer.Write(stats.GlobalQuantity.Value);writer.Write(stats.StorageCapacity.Value);
                        writer.Write(stats.StoredAvailableQuantity.Value);writer.Write(stats.StoredUnavailableQuantity.Value);
                    }
                    var researchNodes=research.AllNodes.OrderBy(x=>x.Proto.Id.ToString(),StringComparer.Ordinal).ToArray();
                    writer.Write("RSCH");
                    writer.Write(researchNodes.Length);
                    foreach(var node in researchNodes)
                    {
                        writer.Write(node.Proto.Id.ToString());writer.Write((int)node.State);
                        writer.Write(node.StepsDone);writer.Write(node.TimesResearched);
                    }
                    writer.Write(research.ResearchQueue.Count);
                    foreach(var node in research.ResearchQueue)writer.Write(node.Proto.Id.ToString());
                    writer.Write("ENTS");
                    writer.Write(entities.Length);
                    foreach(var entity in entities)
                    {
                        writer.Write(entity.Id.Value);
                        writer.Write(entity.GetType().FullName);
                        writer.Write(entity.Prototype.Id.ToString());
                        writer.Write(entity.IsDestroyed);writer.Write(entity.IsEnabled);writer.Write(entity.IsPaused);
                        var positioned=entity as IEntityWithPosition;
                        writer.Write(positioned!=null);
                        if(positioned!=null){writer.Write(positioned.Position2f.X.RawValue);writer.Write(positioned.Position2f.Y.RawValue);}
                        var layout=entity as ILayoutEntity;
                        writer.Write(layout!=null);
                        if(layout!=null)
                        {
                            var transform=layout.Transform;
                            writer.Write(transform.Position.X);writer.Write(transform.Position.Y);writer.Write(transform.Position.Z);
                            writer.Write(transform.Rotation.AngleIndex);writer.Write(transform.IsReflected);
                        }
                        var dynamicEntity=entity as DynamicGroundEntity;
                        writer.Write(dynamicEntity!=null);
                        if(dynamicEntity!=null)
                        {
                            writer.Write(dynamicEntity.Direction.Degrees.RawValue);
                            writer.Write(dynamicEntity.IsSpawned);writer.Write(dynamicEntity.ForceFlatGround);
                        }
                        // What a vehicle is carrying is authoritative simulation state, and until now
                        // it was invisible to this check. Two peers whose trucks hold different loads
                        // dump different materials on the ground, which is how a terrain difference
                        // could appear with identical heights, surfaces and flags.
                        var carrier=entity as IVehicleForCargoJob;
                        writer.Write(carrier!=null);
                        if(carrier!=null)
                        {
                            var cargo=carrier.Cargo;
                            writer.Write((cargo.IsEmpty?0:1));
                            writer.Write(cargo.Quantity.Value);
                            var first=cargo;
                            writer.Write(first.Product==null?"":first.Product.Id.ToString());
                            writer.Write(first.Quantity.Value);
                        }
                    }
                    writer.Write("ENDD");
                    writer.Flush();
                }
                lastProjection=raw.ToArray();
                LastDigestEntityCount=entities.Length;LastTerrainFingerprint=terrainFingerprint;
                using(var sha=SHA256.Create())
                {
                    var digest=sha.ComputeHash(lastProjection);
                    timer.Stop();
                    trace?.Invoke($"Contrôle déterministe calculé en {timer.ElapsedMilliseconds} ms ({entities.Length} entités, terrain {terrainFingerprint.Combined:X16}).");
                    return digest;
                }
            }
        }

        void CaptureRawDiagnostic()
        {
            Wait.Invoke(Runner,null);
            // Preview/verification requests and completed UI callbacks are local, not simulation state.
            // Remove them only while hashing, with simulation stopped, then restore the exact objects.
            var fields=new[]{"m_verifCmds","m_newlyProcessedCommands"};
            var saved=new List<(Lyst<IInputCommand> queue,IInputCommand[] items)>();
            var camera=resolver.Resolve<UiCameraState>();
            var cameraPose=camera.CameraPose;
            var savedCameraPoses=camera.SavedPoses.ToArray();
            try
            {
                foreach(var field in fields)
                {
                    var q=(Lyst<IInputCommand>)AccessTools.Field(typeof(InputScheduler),field).GetValue(scheduler);
                    saved.Add((q,q.ToArray()));q.Clear();
                }
                // The game marks UiCameraState with SkipDuringDeterminismValidation.
                // Camera position and camera shortcuts are local UI preferences, so both
                // peers hash one canonical value without changing what either player sees.
                camera.CameraPose=default(UiCameraState.Pose);
                camera.SavedPoses.Clear();
                using(var raw=new MemoryStream())
                {
                    var header=Wire.Pack(w=>{w.Write(Sim.IsSimPaused);w.Write(Sim.SimSpeedMult);});
                    raw.Write(header,0,header.Length);saver.SaveGameRaw(raw);lastDigestRaw=raw.ToArray();LastDigestLength=lastDigestRaw.Length;
                    const int blockSize=1024*1024;var blocks=new List<byte[]>();
                    using(var sha=SHA256.Create())
                    {
                        for(int offset=0;offset<lastDigestRaw.Length;offset+=blockSize)
                            blocks.Add(sha.ComputeHash(lastDigestRaw,offset,Math.Min(blockSize,lastDigestRaw.Length-offset)));
                        LastDigestBlocks=blocks.ToArray();
                        sha.ComputeHash(lastDigestRaw);
                    }
                }
            }
            finally
            {
                camera.CameraPose=cameraPose;
                camera.SavedPoses.Clear();
                foreach(var entry in savedCameraPoses)camera.SavedPoses[entry.Key]=entry.Value;
                foreach(var entry in saved)entry.queue.AddRange(entry.items);
            }
        }
        public string SaveLastDigest(string root,string role,long epoch,long frame)
        {
            CaptureRawDiagnostic();
            var diagnostics=Path.Combine(root,"diagnostics");Directory.CreateDirectory(diagnostics);
            var stem=Path.Combine(diagnostics,$"state-{role}-e{epoch}-f{frame}");
            var path=stem+".raw";
            File.WriteAllBytes(path,lastDigestRaw);
            if(lastProjection!=null)File.WriteAllBytes(stem+"-digest.bin",lastProjection);
            WriteHistory(stem+"-history.tsv");
            File.WriteAllText(stem+".txt",$"role={role}\nepoch={epoch}\nframe={frame}\nstep={Step}\nentities={LastDigestEntityCount}\nterrain={LastTerrainFingerprint}\nrawBytes={lastDigestRaw.Length}\npathfinding={DescribePathFinding()}\n");
            var entities=resolver.Resolve<EntitiesManager>().GetAllEntitiesOfType<IEntity>().OrderBy(x=>x.Id.Value);
            var header="id\ttype\tprototype\tdestroyed\tenabled\tpaused\tposition\tdirection\tcargo\tconduite";
            File.WriteAllLines(stem+"-entities.tsv",new[]{header}.Concat(entities.Select(entity=>
            {
                var positioned=entity as IEntityWithPosition;
                var dynamicEntity=entity as DynamicGroundEntity;
                var carrier=entity as IVehicleForCargoJob;
                var driving=entity as DrivingEntity;
                var excavator=entity as Excavator;
                var navigating=entity as PathFindingEntity;
                var conduite=driving==null?"":$"vitesse={driving.Speed.Value} braquage={driving.SteeringAngle.Degrees} "
                    +$"roule={driving.IsDriving}"
                    +(navigating==null?"":$" nav={navigating.PfState} bloque={navigating.IsStuck}")
                    +(excavator==null?"":" excavateur="+excavator.State)
                    +DescribeIntent(driving);
                var cargo="";
                if(carrier!=null)
                {
                    var load=carrier.Cargo;var first=load;
                    cargo=load.IsEmpty?"vide":(load.IsEmpty?0:1)+" lot(s), "+load.Quantity.Value+" au total, "
                        +(first.Product==null?"aucun":first.Product.Id.ToString())+" x"+first.Quantity.Value;
                }
                return string.Join("\t",entity.Id.Value,entity.GetType().FullName,entity.Prototype.Id.ToString(),
                    entity.IsDestroyed,entity.IsEnabled,entity.IsPaused,
                    positioned==null?"":positioned.Position2f.ToString(),
                    dynamicEntity==null?"":dynamicEntity.Direction.ToString(),cargo,conduite);
            })));
            return path;
        }
        public void Save(string path)
        {
            Wait.Invoke(Runner,null);
            using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                saver.SaveGame(f,SaveCompressionType.Gzip);
            ModShims.ResetVolatileState();
        }

        // ---- The last stretch of every vehicle's life, kept in a zero-alloc ring buffer ----
        const int HistorySteps=64;
        struct VehicleHistoryEntry
        {
            public int Step,Id,PosX,PosY,Dir;
            public bool HasDriving;
            public int Speed,TargetX,TargetY;
            public bool IsDriving,TargetIsTerminal;
            public bool HasNav;
            public int PfState;
            public bool IsStuck;
            public bool HasExcavator;
            public int ExcavatorState;
            public bool HasCargo;
            public int CargoLots,CargoQty;
            public Mafi.Core.Prototypes.Proto.ID ProtoId;
        }
        sealed class HistorySlot
        {
            public readonly List<VehicleHistoryEntry> Rows=new List<VehicleHistoryEntry>(64);
        }
        readonly HistorySlot[] historyRing=new HistorySlot[HistorySteps];
        int historyWriteIndex,historyCount;

        void RecordHistory()
        {
            try
            {
                var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
                vehicleScratch.Clear();
                foreach(var v in manager.GetAllEntitiesOfType<DynamicGroundEntity>())vehicleScratch.Add(v);
                vehicleScratch.Sort((a,b)=>a.Id.Value.CompareTo(b.Id.Value));

                var slot=historyRing[historyWriteIndex];
                if(slot==null){slot=new HistorySlot();historyRing[historyWriteIndex]=slot;}
                slot.Rows.Clear();
                int step=Step;
                for(int i=0;i<vehicleScratch.Count;i++)
                {
                    var vehicle=vehicleScratch[i];
                    var driving=vehicle as DrivingEntity;
                    var nav=vehicle as PathFindingEntity;
                    var carrier=vehicle as IVehicleForCargoJob;
                    var excavator=vehicle as Excavator;
                    var row=new VehicleHistoryEntry
                    {
                        Step=step,
                        Id=vehicle.Id.Value,
                        ProtoId=vehicle.Prototype.Id,
                        PosX=vehicle.Position2f.X.RawValue,
                        PosY=vehicle.Position2f.Y.RawValue,
                        Dir=vehicle.Direction.Degrees.RawValue,
                    };
                    if(driving!=null)
                    {
                        var target=driving.CurrentOrLastDrivingTarget;
                        row.HasDriving=true;
                        row.Speed=driving.Speed.Value.RawValue;
                        row.IsDriving=driving.IsDriving;
                        row.TargetX=target.X.RawValue;
                        row.TargetY=target.Y.RawValue;
                        row.TargetIsTerminal=driving.TargetIsTerminal;
                    }
                    if(nav!=null)
                    {
                        row.HasNav=true;
                        row.PfState=(int)nav.PfState;
                        row.IsStuck=nav.IsStuck;
                    }
                    if(excavator!=null)
                    {
                        row.HasExcavator=true;
                        row.ExcavatorState=(int)excavator.State;
                    }
                    if(carrier!=null)
                    {
                        var cargo=carrier.Cargo;
                        row.HasCargo=true;
                        row.CargoLots=cargo.IsEmpty?0:1;
                        row.CargoQty=cargo.Quantity.Value;
                    }
                    slot.Rows.Add(row);
                }
                historyWriteIndex=(historyWriteIndex+1)%HistorySteps;
                if(historyCount<HistorySteps)historyCount++;
            }
            catch{}
        }

        void WriteHistory(string path)
        {
            try
            {
                var sb=new System.Text.StringBuilder(65536);
                sb.Append("step\tid\tprototype\tx\ty\tdir\tspeed\tdriving\ttargetX\ttargetY\tterminal\tnav\tstuck\texcavator\tlots\tcargo\tfirst\n");
                int start=(historyWriteIndex-historyCount+HistorySteps)%HistorySteps;
                for(int s=0;s<historyCount;s++)
                {
                    var slot=historyRing[(start+s)%HistorySteps];
                    if(slot==null)continue;
                    for(int i=0;i<slot.Rows.Count;i++)
                    {
                        var r=slot.Rows[i];
                        sb.Append(r.Step).Append('\t').Append(r.Id).Append('\t').Append(r.ProtoId.ToString()).Append('\t')
                          .Append(r.PosX).Append('\t').Append(r.PosY).Append('\t').Append(r.Dir).Append('\t');
                        if(r.HasDriving)
                            sb.Append(r.Speed).Append('\t').Append(r.IsDriving?1:0).Append('\t')
                              .Append(r.TargetX).Append('\t').Append(r.TargetY).Append('\t').Append(r.TargetIsTerminal?1:0).Append('\t');
                        else sb.Append("\t\t\t\t\t");
                        sb.Append(r.HasNav?DescribePfState(r.PfState):"").Append('\t').Append(r.HasNav&&r.IsStuck?1:0).Append('\t')
                          .Append(r.HasExcavator?r.ExcavatorState.ToString():"").Append('\t');
                        if(r.HasCargo)
                            sb.Append(r.CargoLots).Append('\t').Append(r.CargoQty).Append('\t').Append(r.CargoQty);
                        sb.Append('\n');
                    }
                }
                File.WriteAllText(path,sb.ToString());
            }
            catch{}
        }
        /// <summary>How many updates one step may take before giving up on it.</summary>
        internal const int MaxUpdatesPerStep=8;
        /// <summary>Steps that needed more than one update to happen.</summary>
        internal int StepsNeedingRetry { get; private set; }

        /// <summary>
        /// Advances the simulation by exactly one step using exact Fix32 delta arithmetic,
        /// optionally carrying sub-frame overshoot (<paramref name="carrySimMs"/>) into the new
        /// step's interpolation bank so vehicle motion stays free of frame-rate beat jitter.
        /// </summary>
        public void Run(float carrySimMs=0f)
        {
            inSimStep=true;
            try
            {
                var before=Step;
                // A held simulation is meant not to advance. Asking eight times and complaining
                // about it would be noise, and the retry exists for a bank that is merely cold.
                var attempts=Paused?1:MaxUpdatesPerStep;
                for(int attempt=1;attempt<=attempts;attempt++)
                {
                    var durationFix=(Fix32)SimUpdateDuration.GetValue(Runner,null);
                    var accumFix=(Fix32)TimeSinceSimUpdate.GetValue(Runner);
                    var neededFix=durationFix-accumFix;
                    if(neededFix.RawValue<=0)neededFix=Fix32.FromRaw(1);
                    if(attempt==1&&!Paused&&carrySimMs>0.25f)
                    {
                        var carryFix=Math.Min(carrySimMs,80f).ToFix32();
                        NextUpdateDeltaMs=neededFix+carryFix;
                    }
                    else NextUpdateDeltaMs=neededFix;
                    Update.Invoke(Runner,new object[]{NextUpdateDeltaMs});
                    Wait.Invoke(Runner,null);
                    if(Step==before)continue;
                    RecordHistory();
                    WatchArea();
                    if(++stepsSinceLoad==300&&Environment.GetEnvironmentVariable("COOP_DUMP_PATCHES")=="1")ModShims.DumpPatches(trace,"300 pas");
                    if(attempt>1)
                    {
                        StepsNeedingRetry++;
                        if(StepsNeedingRetry<=5||StepsNeedingRetry%500==0)
                            trace?.Invoke($"[sim] pas {before} -> {Step} obtenu à la {attempt}e mise à jour "
                                +$"(total {StepsNeedingRetry}).");
                    }
                    return;
                }
                if(!Paused)
                    trace?.Invoke($"[sim] ANOMALIE : le pas {before} n'a pas avancé après {attempts} "
                        +"mises à jour, et la simulation n'est pas en pause.");
            }
            finally{inSimStep=false;}
        }
        // ---- Diagnostics only: COOP_WATCH_AREA=x0,y0,x1,y1,fromStep,toStep ----
        // Logs, after every step in the window, the game's own description of how drivable each tile
        // of the area is, so that two machines' logs can be compared tile by tile. Reads only.
        static int[] watchArea;static bool watchParsed;
        int stepsSinceLoad;
        object watchProvider;MethodInfo watchDebug;
        void WatchArea()
        {
            if(!watchParsed)
            {
                watchParsed=true;
                var parts=(Environment.GetEnvironmentVariable("COOP_WATCH_AREA")??"").Split(',');
                if(parts.Length==6){var v=new int[6];bool ok=true;for(int i=0;i<6;i++)ok&=int.TryParse(parts[i],out v[i]);if(ok)watchArea=v;}
            }
            if(watchArea==null||Step<watchArea[4]||Step>watchArea[5])return;
            try
            {
                if(watchProvider==null)
                {
                    var type=typeof(Mafi.Core.Entities.IEntity).Assembly.GetType("Mafi.Core.PathFinding.ClearancePathabilityProvider",true);
                    watchProvider=resolver.Resolve(type);
                    watchDebug=AccessTools.Method(type,"GetPathabilityDebugInfoAt");
                }
                var sb=new System.Text.StringBuilder();
                for(int y=watchArea[1];y<=watchArea[3];y++)
                    for(int x=watchArea[0];x<=watchArea[2];x++)
                    {
                        var info=watchDebug.Invoke(watchProvider,new object[]{new Tile2i(x,y)}) as string;
                        sb.Append($"[grid] pas={Step} ({x},{y}) {(info??"").Replace("\n"," / ").Replace("\r","")}\n");
                    }
                trace?.Invoke(sb.ToString().TrimEnd());
                try
                {
                    var managerType=typeof(Mafi.Core.Entities.IEntity).Assembly.GetType("Mafi.Core.PathFinding.VehiclePathFindingManager",true);
                    var pfm=resolver.Resolve(managerType);
                    var finder=AccessTools.Field(managerType,"PathFinder").GetValue(pfm);
                    string G(object o,string n){try{var f=AccessTools.Field(o.GetType(),n);if(f!=null){var v=f.GetValue(o);return v is System.Collections.ICollection c?"#"+c.Count:(v?.ToString()??"null");}var pr=AccessTools.Property(o.GetType(),n);return pr?.GetValue(o,null)?.ToString()??"null";}catch(Exception e){return "!"+e.GetBaseException().GetType().Name;}}
                    var current=AccessTools.Field(managerType,"m_currentTask").GetValue(pfm);
                    string task="aucune";
                    try{var hv=(bool)current.GetType().GetProperty("HasValue").GetValue(current,null);if(hv){var t=current.GetType().GetProperty("ValueOrNull").GetValue(current,null);var veh=t.GetType().GetProperty("Vehicle")?.GetValue(t,null) as Mafi.Core.Entities.IEntity;task=veh==null?t.GetType().Name:veh.Id.Value.ToString();}}catch(Exception e){task="!"+e.GetBaseException().Message;}
                    trace?.Invoke($"[pfm] pas={Step} compteur={G(finder,"CurrentPfId")} tâche={task} restants={G(pfm,"m_currentPfStepsRemaining")} attente={G(pfm,"QueueLength")} faites={G(pfm,"CompletedPfTasks")} injoignables={G(pfm,"CompletedUnreachableGoalTasks")} échecs={G(pfm,"m_failedNavsVehicles")}");
                }
                catch(Exception e){trace?.Invoke("[pfm] "+e.GetBaseException().Message);}
                // COOP_WATCH_VEHICLE=id: that vehicle's whole terrain path, as stored.
                if(int.TryParse(Environment.GetEnvironmentVariable("COOP_WATCH_VEHICLE"),out var watchedId))
                {
                    var manager=entities??(entities=resolver.Resolve<EntitiesManager>());
                    var vehicle=manager.GetAllEntitiesOfType<DynamicGroundEntity>().FirstOrDefault(v=>v.Id.Value==watchedId);
                    var segField=vehicle==null?null:AccessTools.Field(vehicle.GetType(),"m_currentTerrainPathSegment");
                    var option=segField?.GetValue(vehicle);
                    var hasValue=option==null?false:(bool)option.GetType().GetProperty("HasValue").GetValue(option,null);
                    string path="aucun";
                    if(hasValue)
                    {
                        var segment=option.GetType().GetProperty("ValueOrNull").GetValue(option,null);
                        var raw=AccessTools.Field(segment.GetType(),"PathRawReversed").GetValue(segment);
                        int count=(int)raw.GetType().GetProperty("Count").GetValue(raw,null);
                        var item=raw.GetType().GetProperty("Item");
                        var tiles=new List<string>();
                        for(int i=0;i<count;i++)tiles.Add(item.GetValue(raw,new object[]{i}).ToString());
                        path=count+" : "+string.Join(" ",tiles);
                    }
                    string goal="?",job="?";
                    try{goal=AccessTools.Property(vehicle.GetType(),"NavigationGoal")?.GetValue(vehicle,null)?.ToString()??"-";}catch(Exception e){goal="!"+e.GetBaseException().Message;}
                    try{var j=AccessTools.Property(vehicle.GetType(),"CurrentJob")?.GetValue(vehicle,null);job=j==null?"-":j.ToString();}catch(Exception e){job="!"+e.GetBaseException().Message;}
                    string R(string n){try{return AccessTools.Property(vehicle.GetType(),n)?.GetValue(vehicle,null)?.ToString()??"null";}catch(Exception e){return "!"+e.GetBaseException().GetType().Name;}}
                    string task2="-";
                    try{var pt=AccessTools.Property(vehicle.GetType(),"PfTask")?.GetValue(vehicle,null);if(pt!=null){string T(string n){try{return AccessTools.Property(pt.GetType(),n)?.GetValue(pt,null)?.ToString()??AccessTools.Field(pt.GetType(),n)?.GetValue(pt)?.ToString()??"null";}catch(Exception e){return "!"+e.GetBaseException().GetType().Name;}}
                        task2=$"résultat={T("HasResult")}/{T("Result")} essais={T("RetryNumber")} closeby={T("ClosebyOverrideGoal")}";}}catch(Exception e){task2="!"+e.GetBaseException().Message;}
                    trace?.Invoke($"[chemin] pas={Step} véhicule={watchedId} état={R("PfState")} échec={R("NavigationFailed")}/{R("NavigationFailedStreak")} injoignable={R("UnreachableGoal")} tâche[{task2}] mission={job} but={goal} {path}");
                    var init=AccessTools.Property(watchProvider.GetType(),"m_initializedChunks")?.GetValue(watchProvider,null) as Array;
                    var chunks=AccessTools.Property(watchProvider.GetType(),"Chunks")?.GetValue(watchProvider,null);
                    int made=0;
                    if(chunks is System.Collections.IEnumerable all)foreach(var c in all)if(c!=null)made++;
                    var hash=0L;
                    if(chunks is System.Collections.IEnumerable all2){int i=0;foreach(var c in all2){if(c!=null)hash=hash*31+i;i++;}}
                    trace?.Invoke($"[blocs] pas={Step} initialisés={init?.Length} créés={made} empreinte={hash:X}");
                    var connType=typeof(Mafi.Core.Entities.IEntity).Assembly.GetType("Mafi.Core.PathFinding.VehiclesConnectivityManager",false);
                    if(connType!=null)
                    {
                        object conn=null;try{conn=resolver.Resolve(connType);}catch{}
                        string F(string n,bool stat=false){try{var f=AccessTools.Field(connType,n);var v=f?.GetValue(stat?null:conn);return v is System.Collections.ICollection c?("#"+c.Count):(v?.ToString()??"null");}catch(Exception e){return "!"+e.GetBaseException().GetType().Name;}}
                        trace?.Invoke($"[connexité] pas={Step} désactivé={F("s_disabled",true)} instance={(conn!=null)} sales={F("m_dirtyChunkCount")} phase={F("m_compactionPhase")} dfs={F("m_dfsGeneration")}/{F("m_dfsInProgress")}/{F("m_dfsSeedIndex")} reconstructions={F("m_rebuildCompletions")} budget={F("m_workBudgetPerStep")} actives={F("m_activeCapabilities")} différés={F("m_deferredDirtyEntries")} graines={F("m_activeSeeds")}");
                    }
                }
            }
            catch(Exception e){trace?.Invoke("[grid] relevé impossible : "+e.GetBaseException().Message);watchArea=null;}
        }

        /// <summary>Whether the simulation is currently held still.</summary>
        public bool Paused=>Sim.IsSimPaused;
        public void QueuePause(bool paused)=>scheduler.ScheduleInputCmd(new SetSimPauseStateCmd(paused));
        public void QueueSpeed(int speed)=>scheduler.ScheduleInputCmd(new GameSpeedChangeCmd(speed));
        int speedRequest;
        /// <summary>The last speed a joining player asked for with the game's own buttons since the previous call, or 0.</summary>
        public int TakeSpeedRequest(){var wanted=speedRequest;speedRequest=0;return wanted;}
        int pauseRequest;
        /// <summary>1 when a joining player requested pause, -1 when they requested resume, 0 otherwise.</summary>
        public int TakePauseRequest(){var wanted=pauseRequest;pauseRequest=0;return wanted;}
        internal IInputCommand QueueTestCommand(IInputCommand command)=>scheduler.ScheduleInputCmd(command);
    }
}
