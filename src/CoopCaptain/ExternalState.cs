using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CoopCaptain
{
    /// <summary>
    /// State that other mods keep outside the save, in the player's profile folder.
    ///
    /// A save holds the world, but some mods hold part of it elsewhere: Gameplay++ writes the goods
    /// crossing its bridges to text files under <c>Mori++ Saved settings</c>, and Cheat++ keeps its
    /// cheat switches there. The simulation reads those files, so two players whose files differ
    /// are not playing the same island even when the saves, the mods and the versions are identical
    /// - which is exactly what was measured: the host's bridges carried water the other player's did
    /// not, and the water totals parted company two thousand frames in.
    ///
    /// Nothing here knows about any particular mod. Whatever lives in a folder the game does not
    /// own, directly under the profile folder, is treated as such state. The host's copy is the
    /// reference: it travels with every save, and the joining player's own files are put aside,
    /// replaced for the length of the session, and put back afterwards.
    /// </summary>
    internal static class ExternalState
    {
        public const int MaxFiles=2000;
        public const int MaxFileBytes=512*1024;
        public const int MaxTotalBytes=1500*1024; // one network message holds 2 MiB

        /// <summary>Folders the game itself keeps in the profile folder.</summary>
        static readonly string[] GameOwned={"Blueprints","Console","Logs","Maps","Mods","Saves","TerrainDataCache","Screenshots","Settings"};
        /// <summary>Folders that only hold interface preferences - window size, scale. Never shared.</summary>
        static readonly string[] InterfaceOnly={"Overlord"};

        public sealed class Entry{public string Path;public byte[] Data;}

        public static string ProfileRoot()
        {
            try{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Captain of Industry");}
            catch{return null;}
        }

        static bool InScope(string firstSegment)
        {
            if(string.IsNullOrEmpty(firstSegment)||firstSegment.StartsWith(".",StringComparison.Ordinal))return false;
            return !GameOwned.Contains(firstSegment,StringComparer.OrdinalIgnoreCase)
                &&!InterfaceOnly.Contains(firstSegment,StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Interface preferences sit one level down (Mori++ Saved settings/Overlord), so every segment is checked.</summary>
        static bool InterfaceFree(string relative)=>!relative.Split('/').Any(part=>InterfaceOnly.Contains(part,StringComparer.OrdinalIgnoreCase));

        static string Relative(string root,string full)
        {
            var prefix=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            return Path.GetFullPath(full).Substring(prefix.Length).Replace(Path.DirectorySeparatorChar,'/');
        }

        /// <summary>The paths of every in-scope file, sorted, without reading them.</summary>
        public static List<string> List(string root)
        {
            var result=new List<string>();
            if(string.IsNullOrEmpty(root)||!Directory.Exists(root))return result;
            foreach(var folder in Directory.GetDirectories(root))
            {
                if(!InScope(Path.GetFileName(folder)))continue;
                foreach(var file in Directory.GetFiles(folder,"*",SearchOption.AllDirectories))
                {
                    var relative=Relative(root,file);
                    if(!InterfaceFree(relative))continue;
                    result.Add(relative);
                }
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        /// <summary>Reads what is there. Files over the limits are left out and counted in <paramref name="skipped"/>.</summary>
        public static List<Entry> Collect(string root,out int skipped)
        {
            skipped=0;var entries=new List<Entry>();long total=0;
            foreach(var path in List(root))
            {
                try
                {
                    var full=Path.Combine(root,path.Replace('/',Path.DirectorySeparatorChar));
                    var length=new FileInfo(full).Length;
                    if(length>MaxFileBytes||entries.Count>=MaxFiles||total+length>MaxTotalBytes){skipped++;continue;}
                    byte[] data;
                    using(var f=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                    {
                        using(var m=new MemoryStream()){f.CopyTo(m);data=m.ToArray();}
                    }
                    total+=data.Length;entries.Add(new Entry{Path=path,Data=data});
                }
                catch{skipped++;}
            }
            return entries;
        }

        public static byte[] Pack(IList<Entry> entries)
        {
            return Wire.Pack(w=>
            {
                w.Write(entries.Count);
                foreach(var e in entries){w.Write(e.Path);w.Write(e.Data.Length);w.Write(e.Data);}
            });
        }

        /// <summary>Reads a pack from the other machine. Nothing in it is trusted: paths, counts and sizes are all checked.</summary>
        public static List<Entry> Unpack(byte[] data)
        {
            var entries=new List<Entry>();long total=0;
            using(var r=Wire.Reader(data))
            {
                int count=r.ReadInt32();
                if(count<0||count>MaxFiles)throw new InvalidDataException("Réglages de mods : nombre de fichiers invalide.");
                for(int i=0;i<count;i++)
                {
                    var path=r.ReadString();int size=r.ReadInt32();
                    if(size<0||size>MaxFileBytes||(total+=size)>MaxTotalBytes)throw new InvalidDataException("Réglages de mods : taille invalide.");
                    if(!SafePath(path))throw new InvalidDataException("Réglages de mods : chemin refusé.");
                    entries.Add(new Entry{Path=path,Data=Wire.Exact(r.BaseStream,size)});
                }
                Wire.End(r);
            }
            return entries;
        }

        static bool SafePath(string path)
        {
            if(string.IsNullOrEmpty(path)||path.Length>260||path.IndexOf('\\')>=0||path.IndexOf(':')>=0||path.StartsWith("/",StringComparison.Ordinal))return false;
            var parts=path.Split('/');
            if(parts.Length<2)return false;
            foreach(var p in parts)
                if(p.Length==0||p=="."||p==".."||p.IndexOfAny(Path.GetInvalidFileNameChars())>=0)return false;
            return InScope(parts[0])&&InterfaceFree(path);
        }

        /// <summary>Count and a short fingerprint, for the logs of both players to be compared by eye.</summary>
        public static string Describe(IList<Entry> entries)
        {
            using(var sha=SHA256.Create())
            {
                var all=new MemoryStream();
                foreach(var e in entries.OrderBy(x=>x.Path,StringComparer.Ordinal))
                {
                    var name=Encoding.UTF8.GetBytes(e.Path);all.Write(name,0,name.Length);
                    var h=sha.ComputeHash(e.Data);all.Write(h,0,h.Length);
                }
                var hash=sha.ComputeHash(all.ToArray());
                return entries.Count+" fichier(s), empreinte "+BitConverter.ToString(hash,0,6).Replace("-","");
            }
        }

        const string Marker="active.txt";

        public static bool IsActive(string backup)=>File.Exists(Path.Combine(backup,Marker));

        /// <summary>
        /// Makes the profile match the host's files. The first time it touches a path it records what
        /// was there - kept as a copy, or noted as absent - so that <see cref="Restore"/> can put the
        /// player's own state back exactly. Later calls in the same session only write.
        /// </summary>
        public static string Apply(string root,IList<Entry> entries,string backup)
        {
            var known=ReadManifest(backup);
            Directory.CreateDirectory(Path.Combine(backup,"files"));
            var wanted=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            foreach(var e in entries)wanted[e.Path]=e.Data;
            int written=0,removed=0;
            var touched=new List<string>(known.Keys);

            void Note(string path,string full)
            {
                if(known.ContainsKey(path))return;
                if(File.Exists(full))
                {
                    var copy=Path.Combine(backup,"files",path.Replace('/',Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy));
                    File.Copy(full,copy,true);known[path]="had";
                }
                else known[path]="created";
                WriteManifest(backup,known);
            }

            foreach(var local in List(root))
            {
                if(wanted.ContainsKey(local))continue;
                var full=Path.Combine(root,local.Replace('/',Path.DirectorySeparatorChar));
                Note(local,full);
                try{File.Delete(full);removed++;}catch{}
            }
            foreach(var pair in wanted)
            {
                var full=Path.Combine(root,pair.Key.Replace('/',Path.DirectorySeparatorChar));
                if(File.Exists(full))
                {
                    try{if(File.ReadAllBytes(full).SequenceEqual(pair.Value))continue;}catch{}
                }
                Note(pair.Key,full);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                File.WriteAllBytes(full,pair.Value);written++;
            }
            WriteManifest(backup,known);
            return written+" fichier(s) écrit(s), "+removed+" mis de côté";
        }

        /// <summary>Puts the player's own files back and forgets the session's. Safe to call when nothing is active.</summary>
        public static string Restore(string root,string backup)
        {
            if(!IsActive(backup))return null;
            int back=0,gone=0;
            foreach(var pair in ReadManifest(backup))
            {
                var full=Path.Combine(root,pair.Key.Replace('/',Path.DirectorySeparatorChar));
                try
                {
                    if(pair.Value=="had")
                    {
                        var copy=Path.Combine(backup,"files",pair.Key.Replace('/',Path.DirectorySeparatorChar));
                        if(File.Exists(copy)){Directory.CreateDirectory(Path.GetDirectoryName(full));File.Copy(copy,full,true);back++;}
                    }
                    else if(File.Exists(full)){File.Delete(full);gone++;}
                }
                catch{}
            }
            try{Directory.Delete(backup,true);}catch{}
            return back+" fichier(s) rétabli(s), "+gone+" retiré(s)";
        }

        static Dictionary<string,string> ReadManifest(string backup)
        {
            var map=new Dictionary<string,string>(StringComparer.Ordinal);
            var file=Path.Combine(backup,Marker);
            if(!File.Exists(file))return map;
            foreach(var line in File.ReadAllLines(file,Encoding.UTF8))
            {
                var tab=line.IndexOf('\t');
                if(tab>0)map[line.Substring(tab+1)]=line.Substring(0,tab);
            }
            return map;
        }

        static void WriteManifest(string backup,Dictionary<string,string> map)
        {
            Directory.CreateDirectory(backup);
            File.WriteAllLines(Path.Combine(backup,Marker),map.Select(p=>p.Value+"\t"+p.Key),new UTF8Encoding(false));
        }
    }
}
