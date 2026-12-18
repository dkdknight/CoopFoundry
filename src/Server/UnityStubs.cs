using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace CoopCaptain
{
    /// <summary>
    /// A clock in place of Unity's, for mods that read it outside of drawing.
    ///
    /// UnityEngine.Time is answered by the Unity engine itself (internal calls), and the server runs
    /// without it: the first mod to ask - Gameplay++, which caches a setting per frame with
    /// Time.frameCount while registering its prototypes - died with MissingMethodException and took
    /// the island down with it. Mods use these values for caches, throttles and animation, never as
    /// simulation state shared between players (each player's own frame count and clock differ
    /// anyway), so plausible values are enough: a frame count that advances with the server's loop,
    /// seconds since start, and a sixty-frames-a-second delta.
    ///
    /// Harmony cannot patch the getters themselves - they are internal calls into the engine and
    /// their patched copy is invalid IL on Mono (tried: "Invalid IL code ... get_frameCount"). So the
    /// CALLERS are patched instead: every method of a loaded mod or plugin that reads one of them is
    /// given a copy, in memory only, where the read goes to the values below. No file is touched.
    /// </summary>
    internal static class UnityStubs
    {
        static readonly Stopwatch clock=Stopwatch.StartNew();
        static int frame=1;

        /// <summary>One server loop is one "frame".</summary>
        public static void Tick(){unchecked{frame++;}}

        // The values handed out instead of Unity's. Public so that rewritten mod code may call them.
        public static int FrameCount()=>frame;
        public static float Seconds()=>(float)clock.Elapsed.TotalSeconds;
        public static double SecondsDouble()=>clock.Elapsed.TotalSeconds;
        public static float Delta()=>1f/60f;
        public static float FixedDelta()=>0.02f;
        public static float One()=>1f;
        public static bool True()=>true;
        // Unity's random numbers: the server cannot reproduce the players' draws, so these only keep a
        // mod from crashing (WindPower's starting wind, overwritten at once by ModShims).
        public static int RangeInt(int min,int max)=>min;
        public static float RangeFloat(float min,float max)=>min;
        // Scene objects: the server has no scene. A mod that looks one up finds none, and destroying
        // or keeping one does nothing - exactly what a fresh game would answer. This matters more
        // than it looks: Gameplay++ looks for its "BridgeTransportTicker" object just before
        // switching its bridges on, and the failing lookup left the bridges off on the server alone.
        public static UnityEngine.GameObject FindNothing(string name)=>null;
        public static void Ignore(UnityEngine.Object target){}
        public static void IgnoreTimed(UnityEngine.Object target,float delay){}
        public static void IgnoreAssets(UnityEngine.Object target,bool allowDestroyingAssets){}

        static Dictionary<MethodInfo,MethodInfo> replacements;
        static readonly HashSet<Assembly> seen=new HashSet<Assembly>();
        static readonly Harmony harmony=new Harmony("CoopFoundry.Server/UnityStubs");

        static Dictionary<MethodInfo,MethodInfo> Replacements()
        {
            if(replacements!=null)return replacements;
            replacements=new Dictionary<MethodInfo,MethodInfo>();
            var time=typeof(UnityEngine.Time);
            var plan=new (Type type,string property,string stub)[]
            {
                (time,"frameCount",nameof(FrameCount)),(time,"renderedFrameCount",nameof(FrameCount)),
                (time,"time",nameof(Seconds)),(time,"unscaledTime",nameof(Seconds)),(time,"realtimeSinceStartup",nameof(Seconds)),
                (time,"timeSinceLevelLoad",nameof(Seconds)),(time,"fixedTime",nameof(Seconds)),(time,"fixedUnscaledTime",nameof(Seconds)),
                (time,"timeAsDouble",nameof(SecondsDouble)),(time,"unscaledTimeAsDouble",nameof(SecondsDouble)),(time,"realtimeSinceStartupAsDouble",nameof(SecondsDouble)),
                (time,"deltaTime",nameof(Delta)),(time,"unscaledDeltaTime",nameof(Delta)),(time,"smoothDeltaTime",nameof(Delta)),
                (time,"fixedDeltaTime",nameof(FixedDelta)),(time,"fixedUnscaledDeltaTime",nameof(FixedDelta)),
                (time,"timeScale",nameof(One)),
                (typeof(UnityEngine.Application),"isPlaying",nameof(True)),
            };
            var random=typeof(UnityEngine.Random);
            var rInt=random.GetMethod("Range",new[]{typeof(int),typeof(int)});
            var rFloat=random.GetMethod("Range",new[]{typeof(float),typeof(float)});
            if(rInt!=null)replacements[rInt]=typeof(UnityStubs).GetMethod(nameof(RangeInt));
            if(rFloat!=null)replacements[rFloat]=typeof(UnityStubs).GetMethod(nameof(RangeFloat));
            void Map(Type type,string name,Type[] args,string stub)
            {
                var original=type.GetMethod(name,BindingFlags.Public|BindingFlags.Static,null,args,null);
                var target=typeof(UnityStubs).GetMethod(stub,BindingFlags.Public|BindingFlags.Static);
                if(original!=null&&target!=null)replacements[original]=target;
            }
            var obj=typeof(UnityEngine.Object);
            Map(typeof(UnityEngine.GameObject),"Find",new[]{typeof(string)},nameof(FindNothing));
            Map(obj,"Destroy",new[]{obj},nameof(Ignore));
            Map(obj,"Destroy",new[]{obj,typeof(float)},nameof(IgnoreTimed));
            Map(obj,"DestroyImmediate",new[]{obj},nameof(Ignore));
            Map(obj,"DestroyImmediate",new[]{obj,typeof(bool)},nameof(IgnoreAssets));
            Map(obj,"DontDestroyOnLoad",new[]{obj},nameof(Ignore));
            foreach(var (type,property,stub) in plan)
            {
                var getter=type.GetProperty(property,BindingFlags.Public|BindingFlags.Static)?.GetGetMethod();
                var target=typeof(UnityStubs).GetMethod(stub,BindingFlags.Public|BindingFlags.Static);
                if(getter!=null&&target.ReturnType==getter.ReturnType)replacements[getter]=target;
            }
            return replacements;
        }

        /// <summary>Called once the save's mods are loaded, before they register anything.</summary>
        public static void RewriteLoadedMods(Action<string> log)
        {
            var map=Replacements();
            var swap=new HarmonyMethod(typeof(UnityStubs).GetMethod(nameof(Swap),BindingFlags.NonPublic|BindingFlags.Static));
            const BindingFlags All=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly;
            foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if(!seen.Add(assembly)||!IsThirdParty(assembly))continue;
                Type[] types;
                try{types=assembly.GetTypes();}
                catch(ReflectionTypeLoadException e){types=e.Types.Where(t=>t!=null).ToArray();}
                catch{continue;}
                int patched=0;var failed=new List<string>();
                foreach(var type in types)
                {
                    if(type.ContainsGenericParameters)continue;
                    IEnumerable<MethodBase> methods;
                    try{methods=type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)).ToArray();}
                    catch{continue;}
                    foreach(var method in methods)
                    {
                        bool uses;
                        try
                        {
                            if(method.IsAbstract||method.ContainsGenericParameters||method.GetMethodBody()==null)continue;
                            uses=PatchProcessor.ReadMethodBody(method).Any(op=>op.Value is MethodInfo m&&map.ContainsKey(m));
                        }
                        catch{continue;}
                        if(!uses)continue;
                        try{harmony.Patch(method,transpiler:swap);patched++;}
                        catch(Exception e){failed.Add(type.Name+"."+method.Name+" ("+e.GetBaseException().Message+")");}
                    }
                }
                if(patched>0||failed.Count>0)
                    log($"Horloge Unity de remplacement pour {assembly.GetName().Name} : {patched} méthode(s) adaptée(s)"
                        +(failed.Count>0?" ; non adaptées : "+string.Join(", ",failed.Take(5).ToArray()):"")+".");
            }
        }

        static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> instructions)
        {
            var map=Replacements();
            foreach(var instruction in instructions)
            {
                if(instruction.operand is MethodInfo m&&map.TryGetValue(m,out var stub))
                {
                    instruction.opcode=System.Reflection.Emit.OpCodes.Call;
                    instruction.operand=stub;
                }
                yield return instruction;
            }
        }

        /// <summary>Mods and plugins only: not the engine, the game, the runtime, nor this server.</summary>
        internal static bool IsThirdParty(Assembly assembly)
        {
            if(assembly.IsDynamic||assembly==typeof(UnityStubs).Assembly)return false;
            var name=assembly.GetName().Name;
            foreach(var prefix in new[]{"UnityEngine","Unity.","Mafi","System","mscorlib","netstandard","Mono.","0Harmony","Facepunch","Microsoft","HarmonySharedState","MonoMod","BepInEx"})
                if(name.StartsWith(prefix,StringComparison.Ordinal))return false;
            // Where it was loaded from decides, not just its name: the game's own folder, BepInEx's core
            // and the runtime are off limits (inspecting BepInEx's loader crashed Mono outright).
            string location;
            try{location=(assembly.Location??"").Replace('/','\\');}catch{return false;}
            // Mods are loaded from memory by the game (no location); the name filter above covers those.
            foreach(var part in new[]{"\\Managed\\","\\BepInEx\\core\\","\\BepInEx\\patchers\\","MonoBleedingEdge","\\CoopFoundryServer\\"})
                if(location.IndexOf(part,StringComparison.OrdinalIgnoreCase)>=0)return false;
            try{return assembly.GetReferencedAssemblies().Any(r=>r.Name.StartsWith("UnityEngine",StringComparison.Ordinal));}
            catch{return false;}
        }
    }
}
