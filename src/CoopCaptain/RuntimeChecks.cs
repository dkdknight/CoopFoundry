using System;
using System.IO;
using System.Reflection;
using Mafi;
using Mafi.Core.Input;
using Mafi.Core.Simulation;
using Mafi.Serialization;

namespace CoopCaptain
{
    internal static class RuntimeChecks
    {
        /// <summary>
        /// Reads <c>Mafi.SaveVersion.CURRENT_SAVE_VERSION</c> at runtime via reflection so the same
        /// compiled DLL works across game updates (e.g. 0.8.8 save v331 and 0.8.9 save v363) without
        /// baking a stale constant into <see cref="BlobReader"/>.
        /// </summary>
        internal static readonly int CurrentSaveVersion=ResolveSaveVersion();

        static int ResolveSaveVersion()
        {
            try
            {
                var field=typeof(SaveVersion).GetField("CURRENT_SAVE_VERSION",BindingFlags.Public|BindingFlags.Static);
                if(field!=null)return Convert.ToInt32(field.GetRawConstantValue());
            }
            catch{}
            return SaveVersion.CURRENT_SAVE_VERSION;
        }

        public static void Run(Action<string> log)
        {
            var pause=(SetSimPauseStateCmd)Roundtrip(new SetSimPauseStateCmd(true));
            if(!pause.IsPaused||pause.IsProcessed)throw new Exception("Pause codec mismatch");
            log("RUNTIME PASS: native pause command roundtrip");
            var speed=(GameSpeedChangeCmd)Roundtrip(new GameSpeedChangeCmd(2));
            if(speed.NewSpeedMultiplier!=2||speed.IsProcessed)throw new Exception("Speed codec mismatch");
            log("RUNTIME PASS: native speed command roundtrip");
        }
        static IInputCommand Roundtrip(IInputCommand command)
        {
            using(var bytes=new MemoryStream())
            {
                using(var writer=new BlobWriter(bytes))
                {writer.WriteGeneric(command.ShallowCloneWithoutResult());writer.FinalizeSerialization();}
                bytes.Position=0;var reader=new BlobReader(bytes,CurrentSaveVersion);
                var result=reader.ReadGenericAs<IInputCommand>();reader.FinalizeLoading(Option<DependencyResolver>.None);reader.Destroy();return result;
            }
        }
    }
}
