using System.Collections.Generic;
using System.IO;

namespace CoopCaptain
{
    /// <summary>One player action on the wire: who made it, its number, and the game's serialized command.</summary>
    public sealed class Command
    {
        public byte Owner;public long Id;public byte[] Data;
        public static void Write(BinaryWriter w,IReadOnlyList<Command> commands)
        {
            if(commands.Count>Wire.MaxCommandsPerFrame)throw new InvalidDataException("Trop de commandes.");
            w.Write(commands.Count);foreach(var c in commands){w.Write(c.Owner);w.Write(c.Id);w.Write(c.Data.Length);w.Write(c.Data);}
        }
        public static List<Command> Read(BinaryReader r)
        {
            // As many as a frame may carry. It said 128 while a frame was allowed 4096, so a drag
            // over more than 128 buildings was sent, then refused on arrival, ending the session.
            int n=r.ReadInt32();if(n<0||n>Wire.MaxCommandsPerFrame)throw new InvalidDataException("Nombre de commandes invalide.");
            var list=new List<Command>();
            for(int i=0;i<n;i++)
            {
                byte owner=r.ReadByte();long id=r.ReadInt64();int size=r.ReadInt32();
                // Owners are the host (0) and one number per player who has come in, which on a
                // dedicated server keeps rising as people leave and come back. 0.7.9 and earlier
                // allowed only 0 and 1, so the first action of anyone who had reconnected stopped
                // the session.
                if(owner==255||id<=0||size<=0||size>262144)throw new InvalidDataException("Commande invalide.");
                list.Add(new Command{Owner=owner,Id=id,Data=Wire.Exact(r.BaseStream,size)});
            }
            return list;
        }
    }
}
