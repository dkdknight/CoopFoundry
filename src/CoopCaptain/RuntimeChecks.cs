using System;
using System.IO;
using Mafi;
using Mafi.Core.Input;
using Mafi.Core.Simulation;
using Mafi.Serialization;

namespace CoopCaptain
{
    internal static class RuntimeChecks
    {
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
                bytes.Position=0;var reader=new BlobReader(bytes,331);
                var result=reader.ReadGenericAs<IInputCommand>();reader.FinalizeLoading(Option<DependencyResolver>.None);reader.Destroy();return result;
            }
        }
    }
}
