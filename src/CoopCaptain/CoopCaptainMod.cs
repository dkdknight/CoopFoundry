using System;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Game;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;

namespace CoopCaptain
{
    /// <summary>Official Captain of Industry mod-loader entry point.</summary>
    public sealed class CoopCaptainMod : IMod
    {
        public ModManifest Manifest { get; }
        public bool IsUiOnly=>true;
        [Obsolete("Use JsonConfig instead.")]
        public Option<IConfig> ModConfig=>Option<IConfig>.None;
        public ModJsonConfig JsonConfig { get; }

        public CoopCaptainMod(ModManifest manifest)
        {
            Manifest=manifest;
            JsonConfig=new ModJsonConfig(this);
            Plugin.StartFromOfficialLoader(manifest);
        }

        public void RegisterPrototypes(ProtoRegistrator registrator){}
        public void RegisterDependencies(DependencyResolverBuilder depBuilder,ProtosDb protosDb,bool gameWasLoaded){}
        public void EarlyInit(DependencyResolver resolver){}
        public void Initialize(DependencyResolver resolver,bool gameWasLoaded){}
        public void MigrateJsonConfig(VersionSlim savedVersion,Dict<string,object> savedValues){}
        public void Dispose()=>Plugin.StopFromOfficialLoader();
    }
}
