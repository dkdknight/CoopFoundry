using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// CoopFoundryServer.exe - starts the dedicated server on the game's own Mono runtime.
//
// Why a launcher at all: the game's assemblies target netstandard 2.1, which .NET Framework cannot
// load, and the Harmony builds that ship with the game and its mods do not run on modern .NET. The
// game's runtime (MonoBleedingEdge\EmbedRuntime\mono-2.0-bdwgc.dll) runs all of it, exactly as in the
// game, but it is a native library with no executable of its own. This program hosts it: it loads
// that DLL, points it at Captain of Industry_Data\Managed, and runs CoopFoundryServer.Core.dll.
//
// It is written in C# (.NET Framework 4.8, present on every Windows 10/11) rather than C because the
// development machine had no Windows SDK. Two runtimes share the process, but this one only makes the
// handful of calls below on the main thread and then waits inside mono_jit_exec until the server exits.
static class Launcher
{
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32",CharSet=CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module,string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void TwoStrings(IntPtr a,IntPtr b);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void OneString(IntPtr a);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void OneInt(int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Init(IntPtr name,IntPtr version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ParseOptions(int argc,IntPtr argv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Open(IntPtr domain,IntPtr path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Exec(IntPtr domain,IntPtr assembly,int argc,IntPtr argv);

    static T Function<T>(IntPtr module,string name) where T:class
    {
        var address=GetProcAddress(module,name);
        if(address==IntPtr.Zero)throw new EntryPointNotFoundException(name+" absent de mono-2.0-bdwgc.dll");
        return (T)(object)Marshal.GetDelegateForFunctionPointer(address,typeof(T));
    }

    /// <summary>Mono's embedding API takes UTF-8 C strings; .NET Framework has no UTF-8 marshaller.</summary>
    static IntPtr Utf8(string s)
    {
        if(s==null)return IntPtr.Zero;
        var bytes=Encoding.UTF8.GetBytes(s+"\0");
        var p=Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes,0,p,bytes.Length);
        return p; // lives for the whole process, on purpose
    }

    static int Main(string[] args)
    {
        try{Console.OutputEncoding=Encoding.UTF8;}catch{}
        var serverDir=AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        var gameRoot=FindGameRoot(serverDir,args);
        if(gameRoot==null)
        {
            Console.WriteLine("Dossier du jeu introuvable. Placez le dossier CoopFoundryServer dans le dossier de Captain of Industry "
                +"(à côté de « Captain of Industry.exe »), ou indiquez game_root = <dossier> dans server.cfg.");
            return 2;
        }
        var managed=Path.Combine(gameRoot,"Captain of Industry_Data","Managed");
        var monoDll=Path.Combine(gameRoot,"MonoBleedingEdge","EmbedRuntime","mono-2.0-bdwgc.dll");
        var core=Path.Combine(serverDir,"CoopFoundryServer.Core.dll");
        foreach(var required in new[]{monoDll,Path.Combine(managed,"Mafi.Core.dll"),core})
            if(!File.Exists(required)){Console.WriteLine("Fichier manquant : "+required);return 3;}

        // The game's integrity check looks for its executable in the current directory.
        Directory.SetCurrentDirectory(gameRoot);
        // Native libraries Mono resolves by name: MonoPosixHelper.dll (zlib - every save is gzip)
        // sits beside the runtime, steam_api64.dll (DLC check) in the game's plugin folder.
        var embed=Path.GetDirectoryName(monoDll);
        var plugins=Path.Combine(gameRoot,"Captain of Industry_Data","Plugins","x86_64");
        Environment.SetEnvironmentVariable("PATH",embed+";"+plugins+";"+Environment.GetEnvironmentVariable("PATH"));

        var mono=LoadLibraryW(monoDll);
        if(mono==IntPtr.Zero){Console.WriteLine("Impossible de charger "+monoDll+" (erreur "+Marshal.GetLastWin32Error()+").");return 4;}
        Function<TwoStrings>(mono,"mono_set_dirs")(Utf8(managed),Utf8(Path.Combine(gameRoot,"MonoBleedingEdge","etc")));
        Function<OneString>(mono,"mono_set_assemblies_path")(Utf8(managed+";"+serverDir));
        Function<OneString>(mono,"mono_config_parse")(IntPtr.Zero);
        // The JIT options the game's own player gives Mono, so that the server computes exactly what
        // the players compute. Unity turns float32 off: single-precision arithmetic is carried out in
        // double precision and only rounded when stored. Mono's default rounds every operation, and
        // a mod doing float maths then got a slightly different answer on the server than on every
        // player - a truck sent one tile further, a desync after a few thousand steps, reproducible to
        // the step. (COOP_MONO_OPTIONS replaces the list, for diagnostics.)
        var jitOptions=(Environment.GetEnvironmentVariable("COOP_MONO_OPTIONS")??"-O=-float32").Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
        if(jitOptions.Length>0)
        {
            var optionPointers=new IntPtr[jitOptions.Length];
            for(int i=0;i<jitOptions.Length;i++)optionPointers[i]=Utf8(jitOptions[i]);
            var pinnedOptions=GCHandle.Alloc(optionPointers,GCHandleType.Pinned);
            Function<ParseOptions>(mono,"mono_jit_parse_options")(jitOptions.Length,pinnedOptions.AddrOfPinnedObject());
            Console.WriteLine("Options du compilateur Mono (comme le jeu) : "+string.Join(" ",jitOptions));
        }
        var domain=Function<Init>(mono,"mono_jit_init_version")(Utf8("CoopFoundryServer"),Utf8("v4.0.30319"));
        // As the game's own player does: an exception on a background thread (the finaliser thread,
        // for an interface object a mod half-built without the engine) is reported, not fatal.
        // MONO_UNHANDLED_POLICY_LEGACY = 0.
        Function<OneInt>(mono,"mono_runtime_unhandled_exception_policy_set")(0);
        var assembly=Function<Open>(mono,"mono_domain_assembly_open")(domain,Utf8(core));
        if(assembly==IntPtr.Zero){Console.WriteLine("Assemblage illisible : "+core);return 5;}

        var argv=new IntPtr[args.Length+1];
        argv[0]=Utf8(core);
        for(int i=0;i<args.Length;i++)argv[i+1]=Utf8(args[i]);
        var pinned=GCHandle.Alloc(argv,GCHandleType.Pinned);
        return Function<Exec>(mono,"mono_jit_exec")(domain,assembly,argv.Length,pinned.AddrOfPinnedObject());
    }

    static string FindGameRoot(string serverDir,string[] args)
    {
        var fromArgs=args.FirstOrDefault(a=>a.StartsWith("--game_root=",StringComparison.OrdinalIgnoreCase)||a.StartsWith("--game-root=",StringComparison.OrdinalIgnoreCase));
        if(fromArgs!=null)return Check(fromArgs.Substring(fromArgs.IndexOf('=')+1).Trim('"'));
        var cfg=Path.Combine(serverDir,"server.cfg");
        if(File.Exists(cfg))
            foreach(var raw in File.ReadAllLines(cfg))
            {
                var line=raw.Trim();
                if(line.StartsWith("#")||!line.Contains("="))continue;
                var key=line.Substring(0,line.IndexOf('=')).Trim().Replace('-','_').ToLowerInvariant();
                var value=line.Substring(line.IndexOf('=')+1).Trim().Trim('"');
                if(key=="game_root"&&value.Length>0)return Check(value);
            }
        for(var dir=new DirectoryInfo(serverDir);dir!=null;dir=dir.Parent)
            if(File.Exists(Path.Combine(dir.FullName,"Captain of Industry.exe")))return dir.FullName;
        return null;
    }

    static string Check(string dir)
        =>File.Exists(Path.Combine(dir,"Captain of Industry.exe"))?Path.GetFullPath(dir):null;
}
