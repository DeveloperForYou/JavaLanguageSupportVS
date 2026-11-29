using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D.4.3-A - inventory-only review of physically retained Plain JARs.
    // Never deletes/moves a JAR, changes a project, or authorizes cleanup.
    // The audit is repository-scoped: projects outside the checkout may still use
    // these binaries, and arbitrary code/build scripts are not analyzed.
    internal static class JavaPlainOrphanJarAudit
    {
        internal const string Version = "JPM-S2D.4.3-A";
        private const int MaxDirectories = 40000;
        private const int MaxProjects = 4000;
        private const int MaxJars = 30000;

        internal sealed class Report
        {
            internal int PotentialOrphans;
            // JPM-S2D43B-JOURNAL-RETENTION-20261129
            internal int HistoryProtected;
            internal int HistoryJournals;
            internal int Referenced;
            internal int ClasspathProtected;
            internal int Uncertain;
            internal int OtherProjectReferences;
            internal bool Complete;
            internal string Details;
        }

        private sealed class Reference
        {
            internal string Project;
            internal string Kind;
        }

        private sealed class ScanFile
        {
            internal string Path;
            internal long Length;
            internal DateTime WriteUtc;
        }

        internal static Report Inspect(string selectedProject)
        {
            if (string.IsNullOrWhiteSpace(selectedProject))
                throw new ArgumentException("Selezionare un progetto Plain.");
            string selected = Path.GetFullPath(selectedProject);
            if (!File.Exists(Io(selected)) || !selected.EndsWith(".javaproj",
                    StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("Progetto Plain non disponibile.", selected);
            string root = Path.GetDirectoryName(selected);
            CheckNoReparse(root, selected);
            var installed = JavaPackageManagerInstalledReader.Read(selected);
            if (!string.Equals(installed.Backend, "Plain", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("L'analisi dei JAR orfani e disponibile solo per Plain.");

            var problems = new List<string>();
            var references = new Dictionary<string, List<Reference>>(StringComparer.OrdinalIgnoreCase);
            var snapshots = new List<ScanFile>();
            string repo = FindCheckout(root);
            bool complete = repo != null;
            if (repo == null)
            {
                repo = root;
                problems.Add("Checkout non identificato: controllati solo i progetti nella cartella corrente.");
            }
            var projectFiles = new List<string>();
            var eclipseFiles = new List<string>();
            CollectFiles(repo, projectFiles, eclipseFiles, problems, ref complete);
            if (!projectFiles.Any(p => string.Equals(p, selected, StringComparison.OrdinalIgnoreCase)))
            {
                complete = false;
                problems.Add("Progetto selezionato non incluso nell'inventario del checkout.");
                projectFiles.Add(selected);
            }
            foreach (string project in projectFiles)
            {
                try
                {
                    ReadReferences(project, "JavaJarReference", "javaproj", references, snapshots);
                }
                catch (Exception ex) when (Expected(ex))
                {
                    complete = false;
                    problems.Add("Riferimenti non verificati in " + Relative(repo, project) +
                        ": " + ex.Message);
                }
            }
            foreach (string eclipse in eclipseFiles)
            {
                try
                {
                    ReadReferences(eclipse, "classpathentry", "classpath", references, snapshots);
                }
                catch (Exception ex) when (Expected(ex))
                {
                    complete = false;
                    problems.Add("Classpath non verificato in " + Relative(repo, eclipse) +
                        ": " + ex.Message);
                }
            }
            foreach (ScanFile source in snapshots)
            {
                try
                {
                    var info = new FileInfo(Io(source.Path));
                    if (!info.Exists || info.Length != source.Length ||
                        info.LastWriteTimeUtc != source.WriteUtc)
                    {
                        complete = false;
                        problems.Add("File modificato durante la scansione: " + Relative(repo, source.Path));
                    }
                }
                catch (Exception ex) when (Expected(ex))
                {
                    complete = false;
                    problems.Add("Stato file non verificabile: " + ex.Message);
                }
            }
            string journalStatus = "Nessuna transazione sospesa.";
            try
            {
                var pending = JavaPlainResolutionCrashRecovery.Inspect(selected);
                if (pending.PendingCount != 0)
                {
                    complete = false;
                    journalStatus = "ATTENZIONE: journal pendente o non recuperabile (" +
                        pending.PendingCount + "). Verificare/recuperare prima di qualsiasi pulizia.";
                    problems.Add(journalStatus);
                }
            }
            catch (Exception ex) when (Expected(ex))
            {
                complete = false;
                journalStatus = "Impossibile controllare i journal: " + ex.Message;
                problems.Add(journalStatus);
            }

            // S2D.4.3-B: historical DONE/ROLLED_BACK journals pin binaries
            // even after a commit removes their JavaJarReference.
            JavaPlainOrphanJarRetention.Report retention = null;
            try
            {
                retention = JavaPlainOrphanJarRetention.Inspect(repo, projectFiles);
                if (!retention.Complete)
                {
                    complete = false;
                    problems.AddRange(retention.Problems);
                }
            }
            catch (Exception ex) when (Expected(ex))
            {
                complete = false;
                problems.Add("Retention storica non verificabile: " + ex.Message);
            }

            // JPM-S2D43C-POLICY-PREVIEW-20261129
            // Separate local history from incomplete journals in sibling projects.
            // Do not weaken the global fail-closed audit or permit cleanup.
            JavaPlainOrphanJarRetentionPolicy.Review retentionPolicy = null;
            try
            {
                retentionPolicy = JavaPlainOrphanJarRetentionPolicy.Inspect(
                    repo, selected, retention, references.Keys);
                if (!retentionPolicy.LocalComplete)
                {
                    complete = false;
                    problems.Add("La policy locale di retention richiede revisione.");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || Expected(ex))
            {
                complete = false;
                problems.Add("Policy locale non verificabile: " + ex.Message);
            }

            string managed = Path.Combine(root, "lib", "java-packages");
            var jars = new List<string>();
            if (Directory.Exists(Io(managed)))
            {
                CheckNoReparse(root, managed);
                CollectJars(managed, jars, problems, ref complete);
            }
            else problems.Add("Directory lib/java-packages assente: nessun JAR gestito fisico da analizzare.");

            int potential = 0, referenced = 0, classpathProtected = 0, uncertain = 0, otherRefs = 0;
            int historyProtected = 0;
            long historyBytes = 0;
            long potentialBytes = 0;
            var entries = new List<string>();
            foreach (string jar in jars.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    CheckNoReparse(root, jar);
                    references.TryGetValue(jar, out List<Reference> users);
                    users = users ?? new List<Reference>();
                    bool selectedUsed = users.Any(x => x.Kind == "javaproj" &&
                        string.Equals(x.Project, selected, StringComparison.OrdinalIgnoreCase));
                    bool otherUsed = users.Any(x => x.Kind == "javaproj" &&
                        !string.Equals(x.Project, selected, StringComparison.OrdinalIgnoreCase));
                    bool classpathUsed = users.Any(x => x.Kind == "classpath");
                    IList<JavaPlainOrphanJarRetention.Pin> history = null;
                    bool historicallyPinned = retention != null && retention.TryGet(jar, out history) &&
                        history.Any(x => string.Equals(x.Sha256, Sha(jar), StringComparison.Ordinal));
                    string status;
                    if (selectedUsed) { status = "RIFERENZIATO"; referenced++; }
                    else if (otherUsed) { status = "ALTRO_PROGETTO"; otherRefs++; }
                    else if (classpathUsed) { status = "CLASSPATH_DA_VERIFICARE"; classpathProtected++; }
                    else if (historicallyPinned)
                    {
                        status = "PROTETTO_JOURNAL";
                        historyProtected++;
                        historyBytes += new FileInfo(Io(jar)).Length;
                    }
                    else if (!complete) { status = "INCERTO"; uncertain++; }
                    else { status = "ORFANO_POTENZIALE"; potential++; }
                    if (!selectedUsed)
                    {
                        var info = new FileInfo(Io(jar));
                        string sha = Sha(jar);
                        if (status == "ORFANO_POTENZIALE") potentialBytes += info.Length;
                        var desc = new StringBuilder();
                        desc.Append("  [").Append(status).Append("] ").Append(Relative(root, jar))
                            .Append(" | ").Append(info.Length).Append(" byte | SHA256 ").Append(sha);
                        foreach (Reference user in users.OrderBy(x => x.Project,
                            StringComparer.OrdinalIgnoreCase).Take(8))
                            desc.Append("\n      usato da ").Append(user.Kind).Append(": ")
                                .Append(Relative(repo, user.Project));
                        if (historicallyPinned && history != null)
                            foreach (var pin in history.Take(6))
                                desc.Append("\n      retention: ").Append(pin.Version).Append(" ")
                                    .Append(pin.State).Append(" -> ")
                                    .Append(Relative(repo, pin.Journal));
                        entries.Add(desc.ToString());
                    }
                }
                catch (Exception ex) when (Expected(ex))
                {
                    complete = false;
                    uncertain++;
                    entries.Add("  [INCERTO] " + Relative(root, jar) + " - " + ex.Message);
                }
            }
            // A late scan failure must never leave anything reported as cleanable.
            if (!complete && potential != 0)
            {
                uncertain += potential;
                potential = 0;
                potentialBytes = 0;
                for (int i = 0; i < entries.Count; i++)
                    entries[i] = entries[i].Replace("[ORFANO_POTENZIALE]", "[INCERTO]");
            }

            var output = new StringBuilder();
            output.AppendLine(JavaPlainOrphanJarRetention.Version +
                " | INVENTARIO JAR ORFANI E PROTEZIONI STORICHE (SOLA LETTURA)");
            output.AppendLine("Progetto: " + selected);
            output.AppendLine("Checkout controllato: " + repo);
            output.AppendLine("Limite: solo *.javaproj e .classpath nel checkout; " +
                "non si possono escludere consumatori esterni, processi e script runtime.");
            output.AppendLine("File progetto esaminati: " + projectFiles.Count +
                "; .classpath: " + eclipseFiles.Count + "; JAR locali: " + jars.Count + ".");
            output.AppendLine("JAR referenziati dal progetto selezionato: " + referenced + ".");
            output.AppendLine("JAR utilizzati da altri .javaproj: " + otherRefs + ".");
            output.AppendLine("JAR protetti da .classpath: " + classpathProtected + ".");
            output.AppendLine("Journal storici esaminati: " + (retention == null ? 0 : retention.Journals) +
                " (DONE: " + (retention == null ? 0 : retention.Done) +
                "; ROLLED_BACK: " + (retention == null ? 0 : retention.RolledBack) +
                "; PENDENTI: " + (retention == null ? 0 : retention.Pending) + ").");
            output.AppendLine("JAR protetti da retention storica: " + historyProtected +
                " (" + historyBytes + " byte).");
            output.AppendLine("Orfani POTENZIALI: " + potential + " (" + potentialBytes + " byte)." );
            output.AppendLine("JAR incerti: " + uncertain + ".");
            output.AppendLine("Scansione riferimenti: " + (complete ? "COMPLETA NELL'AMBITO DICHIARATO" :
                "INCOMPLETA: nessuna candidatura attendibile") + ".");
            output.AppendLine(journalStatus);
            if (retentionPolicy != null)
            {
                output.AppendLine();
                output.AppendLine(retentionPolicy.Details);
            }
            if (entries.Count > 0)
            {
                output.AppendLine();
                output.AppendLine("JAR NON REFERENZIATI DAL .javaproj SELEZIONATO:");
                foreach (string entry in entries) output.AppendLine(entry);
            }
            if (problems.Count != 0)
            {
                output.AppendLine();
                output.AppendLine("AVVISI / BLOCCHI:");
                foreach (string issue in problems.Take(30)) output.AppendLine("  - " + issue);
                if (problems.Count > 30) output.AppendLine("  - ... altri " + (problems.Count - 30));
            }
            output.AppendLine();
            output.AppendLine("NESSUNA ELIMINAZIONE AUTORIZZATA. Nessun .javaproj, JAR, " +
                ".classpath, progetto Maven/Gradle o workspace JDT LS modificato.");
            output.AppendLine("JPM-S2D.4.3-B: i JAR dei journal DONE e ROLLED_BACK sono " +
                "protetti storicamente. Nessuna scadenza automatica o eliminazione.");
            output.AppendLine("Una futura pulizia fisica richiedera nuova verifica integrita, " +
                "policy di retention esplicita, backup e conferma dell'utente.");
            return new Report { PotentialOrphans = potential,
                HistoryProtected = historyProtected,
                HistoryJournals = retention == null ? 0 : retention.Journals,
                Referenced = referenced,
                OtherProjectReferences = otherRefs, ClasspathProtected = classpathProtected,
                Uncertain = uncertain, Complete = complete, Details = output.ToString().TrimEnd() };
        }

        private static void CollectFiles(string repo, List<string> projects,
            List<string> classpaths, List<string> problems, ref bool complete)
        {
            var stack = new Stack<string>();
            stack.Push(repo);
            int dirs = 0;
            while (stack.Count != 0)
            {
                string folder = stack.Pop();
                if (++dirs > MaxDirectories)
                {
                    complete = false;
                    problems.Add("Limite directory superato (" + MaxDirectories + ").");
                    return;
                }
                try
                {
                    foreach (string file in Directory.GetFiles(Io(folder), "*", SearchOption.TopDirectoryOnly))
                    {
                        string path = StripExtended(file);
                        string name = Path.GetFileName(path);
                        if (!name.EndsWith(".javaproj", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(name, ".classpath", StringComparison.OrdinalIgnoreCase)) continue;
                        if ((File.GetAttributes(Io(path)) & FileAttributes.ReparsePoint) != 0)
                        { complete = false; problems.Add("File link non letto: " + Relative(repo, path)); continue; }
                        if (name.EndsWith(".javaproj", StringComparison.OrdinalIgnoreCase)) projects.Add(path);
                        else classpaths.Add(path);
                        if (projects.Count > MaxProjects)
                        { complete = false; problems.Add("Limite progetti superato."); return; }
                    }
                    foreach (string child in Directory.GetDirectories(Io(folder), "*", SearchOption.TopDirectoryOnly))
                    {
                        string path = StripExtended(child);
                        string name = Path.GetFileName(path);
                        // Build/cache folders cannot declare authoritative projects for this scan.
                        if (Ignored(name)) continue;
                        if ((File.GetAttributes(Io(path)) & FileAttributes.ReparsePoint) != 0)
                        { complete = false; problems.Add("Cartella link non esplorata: " + Relative(repo, path)); continue; }
                        stack.Push(path);
                    }
                }
                catch (Exception ex) when (Expected(ex))
                { complete = false; problems.Add("Directory non esplorabile: " + Relative(repo, folder) + ": " + ex.Message); }
            }
        }

        private static bool Ignored(string name)
        {
            switch (name.ToLowerInvariant())
            {
                case ".git": case ".vs": case ".java-vs": case ".gradle":
                case "bin": case "obj": case "target": case "build":
                case "node_modules": return true;
                default: return false;
            }
        }

        private static void CollectJars(string managed, List<string> jars,
            List<string> problems, ref bool complete)
        {
            var stack = new Stack<string>();
            stack.Push(managed);
            int directories = 0;
            while (stack.Count != 0)
            {
                string folder = stack.Pop();
                if (++directories > MaxDirectories)
                { complete = false; problems.Add("Limite sottocartelle JAR superato."); return; }
                try
                {
                    foreach (string file in Directory.GetFiles(Io(folder), "*", SearchOption.TopDirectoryOnly))
                    {
                        string path = StripExtended(file);
                        if (!path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                        jars.Add(path);
                        if (jars.Count > MaxJars)
                        { complete = false; problems.Add("Limite JAR superato."); return; }
                    }
                    foreach (string child in Directory.GetDirectories(Io(folder), "*", SearchOption.TopDirectoryOnly))
                    {
                        string path = StripExtended(child);
                        if ((File.GetAttributes(Io(path)) & FileAttributes.ReparsePoint) != 0)
                        { complete = false; problems.Add("Cartella JAR link non esplorata: " + path); continue; }
                        stack.Push(path);
                    }
                }
                catch (Exception ex) when (Expected(ex))
                { complete = false; problems.Add("Inventario JAR parziale: " + folder + ": " + ex.Message); }
            }
        }

        private static void ReadReferences(string file, string tag, string kind,
            Dictionary<string, List<Reference>> refs, List<ScanFile> sources)
        {
            var info = new FileInfo(Io(file));
            if (info.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("File XML troppo grande per la verifica.");
            var settings = new XmlReaderSettings { XmlResolver = null,
                DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 8 * 1024 * 1024 };
            var doc = new XmlDocument { XmlResolver = null };
            using (var stream = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = XmlReader.Create(stream, settings)) doc.Load(reader);
            if (doc.DocumentElement == null ||
                (kind == "javaproj" && doc.DocumentElement.LocalName != "Project") ||
                (kind == "classpath" && doc.DocumentElement.LocalName != "classpath"))
                throw new InvalidDataException("Formato XML inatteso.");
            foreach (XmlElement item in doc.GetElementsByTagName("*").OfType<XmlElement>()
                .Where(x => x.LocalName == tag))
            {
                string include = kind == "javaproj" ? item.GetAttribute("Include") : item.GetAttribute("path");
                if (kind == "classpath" && item.GetAttribute("kind") != "lib") continue;
                if (kind == "classpath" && include.StartsWith("/", StringComparison.Ordinal) &&
                    !include.StartsWith("//", StringComparison.Ordinal))
                    throw new InvalidDataException("Classpath workspace-relative non risolubile: " + include);
                string full = Resolve(Path.GetDirectoryName(file), include);
                if (full == null) continue; // Only .jar entries can protect a JAR.
                if (!refs.TryGetValue(full, out List<Reference> users))
                { users = new List<Reference>(); refs.Add(full, users); }
                users.Add(new Reference { Project = file, Kind = kind });
            }
            sources.Add(new ScanFile { Path = file, Length = info.Length, WriteUtc = info.LastWriteTimeUtc });
        }

        private static string Resolve(string projectDir, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException("Percorso JAR vuoto.");
            // JavaJarReference may be a literal relative path, or (rarely) absolute.
            // Fail closed on globbing, MSBuild expressions or path lists.
            if (value.IndexOfAny(new[] { '*', '?', '$', '%', '@', '{', '}', ';', '|' }) >= 0)
                throw new InvalidDataException("Percorso JAR dinamico/non letterale: " + value);
            if (!value.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                if (value.IndexOf(".jar", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new InvalidDataException("Percorso JAR non canonico: " + value);
                return null;
            }
            string path = value.Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectDir, path));
        }

        private static string FindCheckout(string projectDirectory)
        {
            for (var folder = new DirectoryInfo(projectDirectory); folder != null; folder = folder.Parent)
            {
                if (Directory.Exists(Path.Combine(folder.FullName, "Examples")) &&
                    File.Exists(Path.Combine(folder.FullName, "JavaLanguageSupport",
                        "ProjectSystem", "BuildSystem", "JavaProject.props")))
                    return folder.FullName;
            }
            return null;
        }

        private static void CheckNoReparse(string root, string path)
        {
            string baseRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
            string full = Path.GetFullPath(path);
            if (!string.Equals(baseRoot, full, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(baseRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Percorso fuori dalla cartella del progetto.");
            string current = baseRoot;
            if ((File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cartella progetto con junction/symlink.");
            foreach (string part in full.Substring(baseRoot.Length)
                .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(Io(current)) || Directory.Exists(Io(current))) &&
                    (File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Junction/symlink rilevato: " + current);
            }
        }

        private static string Sha(string file)
        {
            using (var fs = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        private static string Relative(string root, string file)
        {
            string r = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return file.StartsWith(r, StringComparison.OrdinalIgnoreCase) ?
                file.Substring(r.Length) : file;
        }

        private static string Io(string file)
        {
            string full = Path.GetFullPath(file);
            if (Path.DirectorySeparatorChar != '\\' || full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return full;
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + full.Substring(2);
            return @"\\?\" + full;
        }

        private static string StripExtended(string file)
        {
            if (file.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                return @"\\" + file.Substring(8);
            return file.StartsWith(@"\\?\", StringComparison.Ordinal) ? file.Substring(4) : file;
        }

        private static bool Expected(Exception ex)
        {
            return ex is IOException || ex is XmlException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException ||
                ex is InvalidOperationException || ex is System.Security.SecurityException;
        }
    }
}
