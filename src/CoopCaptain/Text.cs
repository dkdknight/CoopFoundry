using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace CoopCaptain
{
    /// <summary>
    /// The mod's own two languages. The game is played in many, and the mod spoke only French.
    ///
    /// Each piece of text is written with both versions side by side at the point it is used rather
    /// than behind a key in a table. For a surface this size that is the safer arrangement: a
    /// translation cannot drift away from the sentence it belongs to, nothing can be left pointing
    /// at a key that no longer exists, and a reader sees both versions at once.
    ///
    /// Log files stay in French. They are a diagnostic artefact read by whoever is fixing the mod,
    /// not something a player is asked to understand, and keeping them in one language keeps them
    /// comparable between sessions.
    /// </summary>
    public static class Text
    {
        static bool? forced;
        static bool? detected;
        static string settingsPath;

        /// <summary>Where the manual choice is remembered, if anywhere.</summary>
        public static void UseSettingsFolder(string folder)
        {
            try
            {
                settingsPath=Path.Combine(folder,"language.txt");
                if(File.Exists(settingsPath))
                {
                    var saved=File.ReadAllText(settingsPath).Trim().ToLowerInvariant();
                    if(saved=="fr")forced=true;else if(saved=="en")forced=false;
                }
            }
            catch{settingsPath=null;}
        }

        public static bool French=>forced??(detected??(detected=DetectFrench())).Value;

        public static void Toggle()
        {
            forced=!French;
            try{if(settingsPath!=null)File.WriteAllText(settingsPath,forced.Value?"fr":"en");}catch{}
        }

        /// <summary>The French text when the mod is speaking French, the English one otherwise.</summary>
        public static string T(string fr,string en)=>French?fr:en;

        /// <summary>
        /// Reads the language the game is running in. Nothing about this is guaranteed — the field
        /// holding it is not part of any contract and may be renamed or removed by an update — so it
        /// is probed rather than depended upon, and every failure simply means English, which the
        /// player can change in the mod's own panel.
        /// </summary>
        static bool DetectFrench()
        {
            try
            {
                // Found by name across whatever is loaded rather than by referencing the game, so
                // that this file carries no dependency on it and can be compiled on its own.
                const BindingFlags all=BindingFlags.Public|BindingFlags.NonPublic
                    |BindingFlags.Static|BindingFlags.Instance|BindingFlags.FlattenHierarchy;
                Type manager=null;
                foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try{manager=assembly.GetType("Mafi.Localization.LocalizationManager",false);}catch{}
                    if(manager!=null)break;
                }
                if(manager==null)return false;
                foreach(var member in manager.GetFields(all).Cast<MemberInfo>()
                    .Concat(manager.GetProperties(all)))
                {
                    var name=member.Name;
                    if(name.IndexOf("lang",StringComparison.OrdinalIgnoreCase)<0
                        &&name.IndexOf("locale",StringComparison.OrdinalIgnoreCase)<0
                        &&name.IndexOf("culture",StringComparison.OrdinalIgnoreCase)<0)continue;
                    object value=null;
                    try
                    {
                        var field=member as FieldInfo;
                        if(field!=null&&field.IsStatic)value=field.GetValue(null);
                        var property=member as PropertyInfo;
                        if(property!=null&&property.CanRead&&property.GetGetMethod(true).IsStatic)
                            value=property.GetValue(null,null);
                    }
                    catch{continue;}
                    if(value==null)continue;
                    var written=value.ToString();
                    if(written.StartsWith("fr",StringComparison.OrdinalIgnoreCase)
                        ||written.IndexOf("french",StringComparison.OrdinalIgnoreCase)>=0
                        ||written.IndexOf("français",StringComparison.OrdinalIgnoreCase)>=0)return true;
                    if(written.Length>=2&&char.IsLetter(written[0]))return false;
                }
            }
            catch{}
            return false;
        }

        /// <summary>What the detection saw, for the session log.</summary>
        public static string Describe()
            =>forced.HasValue
                ?(French?"français (choisi dans le mod)":"anglais (choisi dans le mod)")
                :(French?"français (détecté)":"anglais (par défaut ou détecté)");
    }
}
