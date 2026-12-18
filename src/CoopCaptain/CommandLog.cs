using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Mafi;
using Mafi.Core;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Static.Commands;
using Mafi.Core.Input;

namespace CoopCaptain
{
    /// <summary>
    /// Detailed, comparable description of every input command that crosses the bridge.
    /// Host and client emit the same lines for the same command, so two session logs can be
    /// diffed directly to tell a transport problem from an execution problem.
    /// </summary>
    internal static class CommandLog
    {
        internal const int MaxListedEntries=64;

        /// <summary>Short stable fingerprint of the serialized payload, identical on both peers.</summary>
        public static string Fingerprint(byte[] payload)
        {
            if(payload==null)return "-";
            using(var sha=System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(payload),0,6).Replace("-","");
        }

        public static string Describe(IInputCommand input)
        {
            if(input==null)return "commande nulle";
            var text=new StringBuilder(input.GetType().FullName);
            try
            {
                switch(input)
                {
                    case BatchCreateStaticEntitiesCmd batch:DescribeBatch(batch,text);break;
                    case CreateStaticEntityCmd create:
                        text.Append(" proto=").Append(create.ProtoId.ToString())
                            .Append(" ").Append(Transform(create.Transform))
                            .Append(" free=").Append(create.IsFree)
                            .Append(" suppression=").Append(create.AllowValidationSuppression);
                        break;
                    default:DescribeGeneric(input,text);break;
                }
            }
            catch(Exception e){text.Append(" [description partielle : ").Append(e.GetType().Name).Append(" ").Append(e.Message).Append("]");}
            return text.ToString();
        }

        static void DescribeBatch(BatchCreateStaticEntitiesCmd batch,StringBuilder text)
        {
            var configs=batch.ConfigData;
            text.Append(" entrées=").Append(configs.Length)
                .Append(" free=").Append(batch.IsFree)
                .Append(" config=").Append(batch.ApplyConfiguration)
                .Append(" minizippers=").Append(batch.BuildMiniZippers)
                .Append(" suppression=").Append(batch.AllowValidationSuppression);
            int listed=Math.Min(configs.Length,MaxListedEntries);
            for(int i=0;i<listed;i++)
            {
                text.Append("\n    [").Append(i).Append("] ");
                EntityConfigData config;
                try{config=configs[i];}
                catch(Exception e){text.Append("illisible : ").Append(e.Message);continue;}
                if(config==null){text.Append("config nulle");continue;}
                var proto=config.Prototype.ValueOrNull;
                text.Append("proto=").Append(proto==null?"AUCUN":proto.Id.ToString());
                if(proto!=null)text.Append(" protoType=").Append(proto.GetType().Name);
                var transform=config.Transform;
                text.Append(" ").Append(transform.HasValue?Transform(transform.Value):"transform=AUCUN");
                try{if(config.Trajectory.HasValue)text.Append(" trajectoire=oui");}catch{}
                try{var origin=config.OriginalEntityId;if(origin.HasValue)text.Append(" origine=").Append(origin.Value.Value);}catch{}
            }
            if(configs.Length>listed)text.Append("\n    … ").Append(configs.Length-listed).Append(" entrée(s) supplémentaire(s) non détaillée(s)");
        }

        /// <summary>
        /// Every other command type: dump its public readonly payload fields. Commands in this game
        /// are immutable data carriers, so this covers demolition, toggles, priorities, recipes, etc.
        /// without needing a hand-written case for each one.
        /// </summary>
        static void DescribeGeneric(IInputCommand input,StringBuilder text)
        {
            var type=input.GetType();
            if(!genericFields.TryGetValue(type,out var fields))
            {
                var found=new List<FieldInfo>();
                for(var current=type;current!=null&&current!=typeof(object);current=current.BaseType)
                    foreach(var field in current.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.DeclaredOnly))
                        if(!field.IsStatic)found.Add(field);
                fields=found.ToArray();genericFields[type]=fields;
            }
            foreach(var field in fields)
            {
                object value;
                try{value=field.GetValue(input);}
                catch(Exception e){value="<"+e.GetType().Name+">";}
                text.Append(' ').Append(field.Name).Append('=').Append(Short(value));
            }
        }

        static readonly Dictionary<Type,FieldInfo[]> genericFields=new Dictionary<Type,FieldInfo[]>();

        static string Short(object value)
        {
            if(value==null)return "null";
            string text;
            try{text=Convert.ToString(value,CultureInfo.InvariantCulture);}
            catch(Exception e){return "<"+e.GetType().Name+">";}
            if(text==null)return "null";
            text=text.Replace('\r',' ').Replace('\n',' ');
            return text.Length<=160?text:text.Substring(0,157)+"…";
        }

        public static string Transform(TileTransform transform)
        {
            return "tuile=("+transform.Position.X.ToString(CultureInfo.InvariantCulture)+","
                +transform.Position.Y.ToString(CultureInfo.InvariantCulture)+","
                +transform.Position.Z.ToString(CultureInfo.InvariantCulture)+")"
                +" rot="+transform.Rotation.ToString()
                +" miroir="+(transform.IsReflected?"1":"0");
        }

        public static string Result(IInputCommand input)
        {
            if(input==null)return "commande nulle";
            if(!input.IsProcessed)return "non traitée";
            if(!input.ResultSet)return "traitée au pas "+input.ProcessedAtStep.Value+" sans résultat (échec du processeur)";
            if(input.HasError)return "REFUSÉE au pas "+input.ProcessedAtStep.Value+" : "+input.ErrorMessage;
            object result;
            try{result=input.GetResultObject();}
            catch(Exception e){result="<"+e.GetType().Name+">";}
            return "acceptée au pas "+input.ProcessedAtStep.Value+" résultat="+Short(result);
        }
    }
}
