using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CoopFoundry.Setup
{
    /// <summary>
    /// Installs and removes CoopFoundry, so that a player can switch between a co-op island and a
    /// modded solo island without copying files by hand.
    ///
    /// Why this exists at all: CoopFoundry is not an ordinary Captain of Industry mod. It needs a
    /// preloader - BepInEx, reached through winhttp.dll next to the game executable - because the
    /// multiplayer screen has to exist before any save is loaded. Asking players to copy an archive
    /// over their game folder was how earlier versions shipped, and it went wrong in the one way that
    /// hurts most: some of those files have the same names as the game's own. A player who wanted to
    /// go back to solo play had nothing to undo with.
    ///
    /// So this program never writes a file without first setting aside whatever was there, and it
    /// records every path it touched. Removing the mod then means undoing exactly that list, and
    /// nothing else: a file that has changed since we wrote it is left alone and reported, because a
    /// file we no longer recognise is not ours to delete.
    /// </summary>
    internal static class Program
    {
        internal const string Version = "0.7.17";
        internal const string GameExe = "Captain of Industry.exe";
        internal const string SteamAppId = "1594320";
        internal const string InventoryName = "CoopFoundry-install.txt";
        internal const string BackupDir = "CoopFoundry-backup";

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    /// <summary>English and French, chosen by the system language, as the mod itself does.</summary>
    internal static class Say
    {
        static readonly bool fr = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";

        public static string Pick(string english, string french) { return fr ? french : english; }

        public static string Title { get { return "CoopFoundry " + Program.Version; } }
        public static string FolderLabel { get { return Pick("Captain of Industry folder", "Dossier de Captain of Industry"); } }
        public static string Browse { get { return Pick("Browse...", "Parcourir..."); } }
        public static string Install { get { return Pick("Install", "Installer"); } }
        public static string Uninstall { get { return Pick("Uninstall", "Désinstaller"); } }
        public static string Close { get { return Pick("Close", "Fermer"); } }
        public static string Verify { get { return Pick("Repair game files", "Réparer les fichiers du jeu"); } }
    }

    /// <summary>
    /// What one installation wrote. Kept as plain text next to the game so that a player can read it,
    /// and so that removing the mod never has to guess.
    /// </summary>
    internal sealed class Inventory
    {
        public string Version = "";
        public readonly List<KeyValuePair<string, string>> Written = new List<KeyValuePair<string, string>>();
        public readonly List<string> BackedUp = new List<string>();

        public static string PathIn(string gameFolder) { return Path.Combine(gameFolder, Program.InventoryName); }

        public void Save(string gameFolder)
        {
            var text = new StringBuilder();
            text.AppendLine("coopfoundry-install 1");
            text.AppendLine("version\t" + Version);
            text.AppendLine("installed\t" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            foreach (var entry in Written) text.AppendLine("file\t" + entry.Key + "\t" + entry.Value);
            foreach (var path in BackedUp) text.AppendLine("backup\t" + path);
            File.WriteAllText(PathIn(gameFolder), text.ToString(), Encoding.UTF8);
        }

        public static Inventory Load(string gameFolder)
        {
            var path = PathIn(gameFolder);
            if (!File.Exists(path)) return null;
            var inventory = new Inventory();
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && parts[0] == "version") inventory.Version = parts[1];
                else if (parts.Length >= 3 && parts[0] == "file")
                    inventory.Written.Add(new KeyValuePair<string, string>(parts[1], parts[2]));
                else if (parts.Length >= 2 && parts[0] == "backup") inventory.BackedUp.Add(parts[1]);
            }
            return inventory;
        }
    }

    internal static class Files
    {
        public static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }

        /// <summary>
        /// Finds the game without asking, when it can. Steam may keep its libraries on other drives,
        /// so the list of libraries is read rather than assumed.
        /// </summary>
        public static string FindGame()
        {
            foreach (var steam in SteamRoots())
            {
                foreach (var library in Libraries(steam))
                {
                    var candidate = Path.Combine(library, "steamapps", "common", "Captain of Industry");
                    if (File.Exists(Path.Combine(candidate, Program.GameExe))) return candidate;
                }
            }
            return null;
        }

        static IEnumerable<string> SteamRoots()
        {
            var seen = new List<string>();
            var fromUser = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            var fromMachine = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            foreach (var value in new[] { fromUser, fromMachine, @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
            {
                if (string.IsNullOrEmpty(value)) continue;
                string full;
                try { full = Path.GetFullPath(value); } catch { continue; }
                if (Directory.Exists(full) && !seen.Contains(full)) { seen.Add(full); yield return full; }
            }
        }

        /// <summary>
        /// Reads the library list out of libraryfolders.vdf. Valve's format has changed shape twice;
        /// rather than parse it, every quoted value that happens to be an existing directory is taken
        /// as a candidate, which survives both shapes and any future one.
        /// </summary>
        static IEnumerable<string> Libraries(string steam)
        {
            yield return steam;
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) yield break;
            string text;
            try { text = File.ReadAllText(vdf); } catch { yield break; }
            foreach (var value in text.Split('"'))
            {
                if (value.Length < 3 || value.IndexOf(Path.DirectorySeparatorChar) < 0) continue;
                string full;
                try { full = Path.GetFullPath(value.Replace(@"\\", @"\")); } catch { continue; }
                if (Directory.Exists(full)) yield return full;
            }
        }

        public static bool GameIsRunning()
        {
            foreach (var process in Process.GetProcesses())
            {
                string name;
                try { name = process.ProcessName; } catch { continue; }
                if (name.IndexOf("Captain of Industry", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }

    internal sealed class MainForm : Form
    {
        readonly TextBox folderBox = new TextBox();
        readonly TextBox logBox = new TextBox();
        readonly Button installButton = new Button();
        readonly Button uninstallButton = new Button();
        readonly Label status = new Label();

        public MainForm()
        {
            Text = Say.Title;
            Font = new System.Drawing.Font("Segoe UI", 9f);
            ClientSize = new System.Drawing.Size(650, 430);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            var folderLabel = new Label { Text = Say.FolderLabel, Left = 12, Top = 14, AutoSize = true };
            folderBox.SetBounds(12, 34, 520, 23);
            var browse = new Button { Text = Say.Browse, Left = 540, Top = 33, Width = 96 };
            browse.Click += delegate { Pick(); };

            status.SetBounds(12, 66, 624, 40);

            installButton.Text = Say.Install;
            installButton.SetBounds(12, 112, 150, 32);
            installButton.Click += delegate { Guarded(DoInstall); };

            uninstallButton.Text = Say.Uninstall;
            uninstallButton.SetBounds(172, 112, 150, 32);
            uninstallButton.Click += delegate { Guarded(DoUninstall); };

            var verify = new Button { Text = Say.Verify, Left = 332, Top = 112, Width = 190, Height = 32 };
            verify.Click += delegate { OpenSteamVerify(); };

            var close = new Button { Text = Say.Close, Left = 536, Top = 112, Width = 100, Height = 32 };
            close.Click += delegate { Close(); };

            logBox.SetBounds(12, 156, 624, 260);
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.BackColor = System.Drawing.Color.White;

            Controls.AddRange(new Control[] { folderLabel, folderBox, browse, status, installButton, uninstallButton, verify, close, logBox });

            var found = Files.FindGame();
            if (found != null) folderBox.Text = found;
            else Log(Say.Pick("Captain of Industry was not found automatically. Choose its folder - the one holding " + Program.GameExe + ".",
                              "Captain of Industry n'a pas été trouvé automatiquement. Choisissez son dossier, celui qui contient " + Program.GameExe + "."));
            ShowState();
        }

        void Pick()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = Say.FolderLabel;
                if (folderBox.Text.Length > 0 && Directory.Exists(folderBox.Text)) dialog.SelectedPath = folderBox.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK) { folderBox.Text = dialog.SelectedPath; ShowState(); }
            }
        }

        void Log(string line) { logBox.AppendText(line + Environment.NewLine); }

        string Folder { get { return folderBox.Text.Trim(); } }

        bool FolderLooksRight { get { return Folder.Length > 0 && File.Exists(Path.Combine(Folder, Program.GameExe)); } }

        /// <summary>
        /// Says what state the game folder is in, including the one case a player cannot see for
        /// themselves: an install from a version that left files behind without recording them.
        /// </summary>
        void ShowState()
        {
            if (!FolderLooksRight)
            {
                status.Text = Say.Pick("Not the game folder: " + Program.GameExe + " is not in it.",
                                       "Ce n'est pas le dossier du jeu : " + Program.GameExe + " n'y est pas.");
                installButton.Enabled = uninstallButton.Enabled = false;
                return;
            }
            var inventory = Inventory.Load(Folder);
            var legacy = Legacy.Found(Folder);
            if (inventory != null)
            {
                status.Text = Say.Pick("CoopFoundry " + inventory.Version + " is installed here.",
                                       "CoopFoundry " + inventory.Version + " est installé ici.");
                installButton.Text = Say.Pick("Reinstall", "Réinstaller");
            }
            else if (legacy.Count > 0)
            {
                status.Text = Say.Pick(
                    "An older CoopFoundry was copied here by hand (" + legacy.Count + " file(s)). Uninstall cleans it up.",
                    "Une ancienne version de CoopFoundry a été copiée ici à la main (" + legacy.Count + " fichier(s)). La désinstallation la nettoie.");
                installButton.Text = Say.Install;
            }
            else
            {
                status.Text = Say.Pick("CoopFoundry is not installed here.", "CoopFoundry n'est pas installé ici.");
                installButton.Text = Say.Install;
            }
            installButton.Enabled = true;
            uninstallButton.Enabled = inventory != null || legacy.Count > 0;
        }

        void Guarded(Action action)
        {
            if (Files.GameIsRunning())
            {
                MessageBox.Show(this,
                    Say.Pick("Close Captain of Industry first. Windows will not let a running game's files be replaced, and a half-written install is worse than none.",
                             "Fermez d'abord Captain of Industry. Windows refuse de remplacer les fichiers d'un jeu en cours, et une installation à moitié écrite est pire que pas d'installation."),
                    Say.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            installButton.Enabled = uninstallButton.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try { action(); }
            catch (Exception e) { Log(""); Log(Say.Pick("Stopped: ", "Interrompu : ") + e.Message); }
            finally { Cursor = Cursors.Default; ShowState(); }
        }

        void DoInstall()
        {
            Log("");
            Log(Say.Pick("Installing CoopFoundry " + Program.Version + "...", "Installation de CoopFoundry " + Program.Version + "..."));
            var existing = Inventory.Load(Folder);
            if (existing != null) Payload.Remove(Folder, existing, Log, false);
            var written = Payload.Write(Folder, Log);
            written.Version = Program.Version;
            written.Save(Folder);
            WarnAboutOtherCopies();
            Log("");
            Log(Say.Pick("Done. Start the game and open \"Multiplayer - CoopFoundry\" from the main menu.",
                         "Terminé. Lancez le jeu puis ouvrez Multijoueur - CoopFoundry depuis le menu principal."));
        }

        void DoUninstall()
        {
            Log("");
            var inventory = Inventory.Load(Folder);
            if (inventory != null) Payload.Remove(Folder, inventory, Log, true);
            var legacy = Legacy.Found(Folder);
            var gameFilesLost = Legacy.GameFilesWereOverwritten(legacy);
            if (legacy.Count > 0) Legacy.Remove(Folder, legacy, Log);
            if (gameFilesLost)
            {
                Log("");
                Log(Say.Pick(
                    "IMPORTANT: an older CoopFoundry replaced the game's own changelog.txt - the file it reads its version from - keeping no copy. It has been removed. Click \"" + Say.Verify + "\" so Steam puts the original back.",
                    "IMPORTANT : une ancienne version de CoopFoundry avait remplacé le changelog.txt du jeu, le fichier dont il lit sa version, sans en garder de copie. Il a été retiré. Cliquez sur " + Say.Verify + " pour que Steam remette l'original."));
            }
            Log("");
            Log(Say.Pick("CoopFoundry removed. Your saves and the game's own mods are untouched.",
                         "CoopFoundry retiré. Vos sauvegardes et les mods du jeu ne sont pas touchés."));
        }

        /// <summary>
        /// Warns when the game's own Mods folder holds a different version of CoopFoundry.
        ///
        /// This program installs the half that lives next to the game. The other half, the one the
        /// mod site installs, sits in the player's profile and is updated by the site or by hand -
        /// and the game will run whichever it loads first. Updating only one leaves a working-looking
        /// install whose only symptom is being refused by other players, which is not something
        /// anybody could reasonably diagnose. It is not written to from here, because that folder
        /// belongs to the mod site; it is reported, with the path, so the player can finish the job.
        /// </summary>
        void WarnAboutOtherCopies()
        {
            try
            {
                var mods = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Captain of Industry", "Mods");
                if (!Directory.Exists(mods)) return;
                foreach (var path in Directory.GetFiles(mods, "CoopCaptain.dll", SearchOption.AllDirectories))
                {
                    // The Manual-install folder inside the mod folder is a payload to be copied, not
                    // an installation. The game never loads it, so a version there means nothing.
                    if (path.IndexOf("Manual-install", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    Version other;
                    try { other = AssemblyName.GetAssemblyName(path).Version; }
                    catch { continue; }
                    if (other != null && other.ToString().StartsWith(Program.Version + ".", StringComparison.Ordinal)) continue;
                    Log("");
                    Log(Say.Pick(
                        "WARNING: another copy of CoopFoundry, version " + other + ", is installed at " + path
                        + ". The game may run that one instead of the " + Program.Version
                        + " just installed, and other players will then refuse your connection. Update it through the mod site, or delete that folder.",
                        "ATTENTION : une autre copie de CoopFoundry, version " + other + ", est installée dans " + path
                        + ". Le jeu peut lancer celle-là plutôt que la " + Program.Version
                        + " qui vient d'être installée, et les autres joueurs refuseront alors votre connexion. Mettez-la à jour depuis le site du mod, ou supprimez ce dossier."));
                    return;
                }
            }
            catch (Exception e)
            {
                Log(Say.Pick("  could not check for other copies: ", "  impossible de verifier les autres copies : ") + e.Message);
            }
        }

        void OpenSteamVerify()
        {
            try { Process.Start("steam://validate/" + Program.SteamAppId); }
            catch
            {
                MessageBox.Show(this,
                    Say.Pick("Open Steam, right-click Captain of Industry, Properties, Installed Files, Verify integrity of game files.",
                             "Ouvrez Steam, clic droit sur Captain of Industry, Propriétés, Fichiers installés, Vérifier l'intégrité des fichiers."),
                    Say.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }

    /// <summary>
    /// The files CoopFoundry needs next to the game, carried inside this program as a zip.
    ///
    /// Only the preloader goes here: winhttp.dll, its configuration, and the BepInEx folder. Earlier
    /// versions also dropped the mod's own documentation and a copy of Harmony at the top of the game
    /// folder, where two of those names collide with the game's. Nothing in this payload shares a name
    /// with a file the game ships.
    /// </summary>
    internal static class Payload
    {
        const string ResourceName = "payload.zip";

        public static Inventory Write(string gameFolder, Action<string> log)
        {
            var inventory = new Inventory();
            var backupRoot = Path.Combine(gameFolder, Program.BackupDir);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
            {
                if (stream == null) throw new InvalidOperationException("This installer was built without its payload.");
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                        var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                        var target = Path.Combine(gameFolder, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target));

                        // Anything already here is set aside before it is replaced. This is the step
                        // whose absence made earlier versions impossible to undo.
                        if (File.Exists(target))
                        {
                            var kept = Path.Combine(backupRoot, relative);
                            if (!File.Exists(kept))
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(kept));
                                File.Copy(target, kept, false);
                                inventory.BackedUp.Add(relative);
                                log(Say.Pick("  kept aside: ", "  mis de côté : ") + relative);
                            }
                        }

                        entry.ExtractToFile(target, true);
                        inventory.Written.Add(new KeyValuePair<string, string>(relative, Files.Hash(target)));
                    }
                }
            }
            log(Say.Pick("  " + inventory.Written.Count + " file(s) written.", "  " + inventory.Written.Count + " fichier(s) écrit(s)."));
            return inventory;
        }

        /// <summary>
        /// Undoes one recorded installation. A file whose contents no longer match what was written is
        /// left where it is: somebody or something else has changed it since, and it is not ours to
        /// throw away.
        /// </summary>
        public static void Remove(string gameFolder, Inventory inventory, Action<string> log, bool restoreBackups)
        {
            var kept = 0;
            foreach (var entry in inventory.Written)
            {
                var path = Path.Combine(gameFolder, entry.Key);
                if (!File.Exists(path)) continue;
                if (!string.Equals(Files.Hash(path), entry.Value, StringComparison.OrdinalIgnoreCase))
                {
                    kept++;
                    log(Say.Pick("  changed since install, left alone: ", "  modifié depuis l'installation, laissé en place : ") + entry.Key);
                    continue;
                }
                Delete(path);
            }
            if (kept > 0) log(Say.Pick("  " + kept + " file(s) left in place.", "  " + kept + " fichier(s) laissé(s) en place."));

            if (restoreBackups)
            {
                var backupRoot = Path.Combine(gameFolder, Program.BackupDir);
                foreach (var relative in inventory.BackedUp)
                {
                    var source = Path.Combine(backupRoot, relative);
                    if (!File.Exists(source)) continue;
                    var target = Path.Combine(gameFolder, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(source, target, true);
                    log(Say.Pick("  put back: ", "  remis en place : ") + relative);
                }
                TryDeleteTree(backupRoot);
                Delete(Inventory.PathIn(gameFolder));
            }
            PruneEmpty(Path.Combine(gameFolder, "BepInEx"));
        }

        static void Delete(string path)
        {
            try { if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); } }
            catch (IOException) { Thread.Sleep(120); try { File.Delete(path); } catch { } }
            catch { }
        }

        static void TryDeleteTree(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        /// <summary>
        /// Removes directories the mod created once they are empty, and only then: BepInEx keeps the
        /// player's own logs and any other plugin they installed, and those must survive.
        /// </summary>
        static void PruneEmpty(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var child in Directory.GetDirectories(root)) PruneEmpty(child);
            try
            {
                if (Directory.GetFiles(root).Length == 0 && Directory.GetDirectories(root).Length == 0)
                    Directory.Delete(root);
            }
            catch { }
        }
    }

    /// <summary>
    /// Cleans up after the versions that were installed by copying an archive over the game folder.
    ///
    /// Those left files at the top of the game folder with no record of having done so. Two of them -
    /// 0Harmony.dll and changelog.txt - have the same names as files the game ships, so they were not
    /// added but substituted, and the originals are gone. That substitution is what stopped other mods
    /// from loading: the game asks Harmony for a method the copy we supplied does not have, and the
    /// loader then gives up on every mod at once.
    ///
    /// They are removed rather than kept, because leaving the wrong Harmony behind would keep breaking
    /// other mods after CoopFoundry itself is gone. Steam restores both in seconds.
    /// </summary>
    internal static class Legacy
    {
        static readonly string[] OursAlone = { "0Harmony.dll", "CoopCaptain.dll", "manifest.json", "readme.txt", "THIRD-PARTY-NOTICES.txt", "thumbnail.png", "READ-ME-FIRST.txt", ".doorstop_version", "doorstop_config.ini", "winhttp.dll" };
        // Only changelog.txt. Verified rather than assumed: after an uninstall removed both, Steam's
        // file verification restored changelog.txt and did not restore 0Harmony.dll, which means the
        // game ships no Harmony beside its executable. Ours was added there, not substituted - so
        // removing it costs the player nothing, while a missing changelog.txt is the file the game
        // reads its own version from and has to come back.
        static readonly string[] TheGames = { "changelog.txt" };

        public static List<string> Found(string gameFolder)
        {
            var found = new List<string>();
            // Only when the preloader itself is there: those names on their own prove nothing, but
            // winhttp.dll next to the game executable is not something the game ever puts there.
            if (!File.Exists(Path.Combine(gameFolder, "winhttp.dll"))) return found;
            foreach (var name in OursAlone) if (File.Exists(Path.Combine(gameFolder, name))) found.Add(name);
            foreach (var name in TheGames) if (File.Exists(Path.Combine(gameFolder, name))) found.Add(name);
            return found;
        }

        public static bool GameFilesWereOverwritten(List<string> found)
        {
            foreach (var name in TheGames) if (found.Contains(name)) return true;
            return false;
        }

        public static void Remove(string gameFolder, List<string> found, Action<string> log)
        {
            foreach (var name in found)
            {
                var path = Path.Combine(gameFolder, name);
                try
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    log(Say.Pick("  removed: ", "  retiré : ") + name);
                }
                catch (Exception e)
                {
                    log(Say.Pick("  could not remove ", "  impossible de retirer ") + name + " (" + e.Message + ")");
                }
            }
        }
    }
}
