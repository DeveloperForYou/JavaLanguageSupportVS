using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using JavaLanguageSupport.ProjectSystem.Dependencies;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D422B-MULTI-REMOVAL-TRANSACTION-20261129
    // Only multi-identity pure removals approved by S2D.4.2.2-A preview.
    // One atomic .javaproj replacement, separately recoverable multi-JAR journal.
    // Physical JARs, external/manual JARs, .project/.classpath are not deleted.
    internal static class JavaPlainResolutionMultiRemovalCommit
    {
        internal const string Version = "JPM-S2D.4.2.2-B";
        private const string JournalRoot = "plain-resolution-transactions";
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private const string TestFileName = "HelloJavaPlainRemoveS2D422B_Crash.javaproj";
        private const string TestFolderName = "JavaProjectSystemPlainJars_RemoveS2D422B_Crash_Test";
        private const string TestMarker = ".jpm-s2d422b-crash-test.marker";
        private const string TestMarkerContent = "JPM-S2D.4.2.2-B TEST ONLY - INTERRUPT AFTER PROJECT_COMMITTED";

        internal sealed class Candidate
        {
            internal string Project;
            internal IList<JavaPlainResolutionMultiRemovalPreview.Entry> Entries;
            internal int Coordinates;
            internal string Details;
        }
        internal sealed class Result
        {
            internal string TransactionDirectory;
            internal string Details;
        }
        internal sealed class RecoveryCheck
        {
            internal bool CanRecover;
            internal string Details;
        }
        private sealed class Snapshot
        {
            internal string Project, Directory, Journal, OriginalHash, ProposedHash, State;
            internal IList<JarEntry> Removed;
        }
        private sealed class JarEntry
        {
            internal string Path, Sha;
        }
        // A test-only controlled interruption must leave a pending journal.
        // Unlike an unexpected exception this must NOT trigger automatic rollback.
        private sealed class SimulatedCrashException : IOException
        {
            internal SimulatedCrashException(string message) : base(message) { }
        }

        internal static Candidate Inspect(string input,
            JavaPlainMavenResolutionPlanner.Plan plan,
            JavaPlainResolutionTransactionPreflight.Validation prior,
            JavaPlainResolutionJarStaging.StageResult stage)
        {
            var preview = JavaPlainResolutionMultiRemovalPreview.Inspect(input, plan, prior, stage);
            string project = ValidateProject(input);
            if (preview.Entries == null || preview.Entries.Count < 2 ||
                preview.Entries.Count > 128 || preview.CoordinateCount < 2)
                throw new NotSupportedException("Numero riferimenti multipli non autorizzato.");
            // Single-identity removals continue using S2D.4.2.1, never this engine.
            if (preview.Entries.Select(x => x.Coordinate)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != preview.CoordinateCount)
                throw new InvalidDataException("Identita di rimozione non complete.");
            var names = preview.Entries.Select(x => Path.GetFullPath(x.Jar)).ToArray();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new InvalidDataException("Rimozione con riferimenti fisici duplicati.");
            foreach (var e in preview.Entries)
                if (!IsSha(e.Sha256) || !string.Equals(Sha(e.Jar), e.Sha256,
                        StringComparison.Ordinal))
                    throw new IOException("SHA-256 del candidato non valido: " + e.Jar);
            return new Candidate { Project = project, Entries = preview.Entries,
                Coordinates = preview.CoordinateCount,
                Details = preview.Details.Replace(
                    "COMMIT MULTIPLO NON ABILITATO IN FASE A: richiede journal multi-JAR e recovery atomico.",
                    "COMMIT S2D.4.2.2-B ABILITABILE: backup SHA-256, journal multi-JAR e conferma esplicita; binari conservati.") };
        }

        internal static async Task<Result> ApplyAsync(string project,
            JavaPlainMavenResolutionPlanner.Plan plan,
            JavaPlainResolutionTransactionPreflight.Validation prior,
            JavaPlainResolutionJarStaging.StageResult stage)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => ApplyLocked(project, plan, prior, stage))
                    .ConfigureAwait(false);
            }
            finally { Gate.Release(); }
        }

        private static Result ApplyLocked(string file,
            JavaPlainMavenResolutionPlanner.Plan plan,
            JavaPlainResolutionTransactionPreflight.Validation prior,
            JavaPlainResolutionJarStaging.StageResult stage)
        {
            string project = ValidateProject(file);
            using (var mutex = new Mutex(false, MutexName(project)))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.Zero); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("Un altro processo modifica il progetto.");
                try { return ApplyInsideMutex(project, plan, prior, stage); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static Result ApplyInsideMutex(string project,
            JavaPlainMavenResolutionPlanner.Plan plan,
            JavaPlainResolutionTransactionPreflight.Validation prior,
            JavaPlainResolutionJarStaging.StageResult stage)
        {
            if (JavaPlainResolutionCrashRecovery.Inspect(project).PendingCount != 0)
                throw new IOException("Esiste un journal pendente: usare Recupera interrotto.");
            Candidate first = Inspect(project, plan, prior, stage);
            var fresh = JavaPlainResolutionTransactionPreflight.PrepareAsync(
                project, plan, CancellationToken.None).GetAwaiter().GetResult();
            if (fresh.BlockingIssueCount != 1 || fresh.ChangedCount != first.Coordinates ||
                fresh.ManifestFingerprint != prior.ManifestFingerprint ||
                fresh.ManifestFingerprint != stage.SourceFingerprint)
                throw new IOException("Preflight finale mutato: annullamento senza modifiche.");
            Candidate second = Inspect(project, plan, fresh, stage);
            var firstManifest = SortedManifest(first.Entries);
            var secondManifest = SortedManifest(second.Entries);
            if (firstManifest.Count != secondManifest.Count ||
                firstManifest.Where((x, i) =>
                    !string.Equals(x.Path, secondManifest[i].Path, StringComparison.OrdinalIgnoreCase) ||
                    x.Sha != secondManifest[i].Sha).Any())
                throw new IOException("Candidati alla rimozione modificati prima del commit.");
            if (JavaPlainResolutionCrashRecovery.Inspect(project).PendingCount != 0)
                throw new IOException("Journal pendente comparso durante la validazione.");
            string root = Path.GetDirectoryName(project);
            string txRoot = Path.Combine(root, ".java-vs", JournalRoot);
            EnsureSafe(root, Path.Combine(root, ".java-vs"));
            Directory.CreateDirectory(Io(txRoot));
            EnsureSafe(root, txRoot);
            string dir = Path.Combine(txRoot, "tx-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Io(dir));
            string backup = Path.Combine(dir, "project-original.javaproj");
            string proposed = Path.Combine(dir, "project-proposed.javaproj");
            string journal = Path.Combine(dir, "transaction-state.txt");
            string originalHash = Sha(project);
            CopyDurably(project, backup);
            if (Sha(backup) != originalHash)
                throw new IOException("Copia di backup non verificata: " + dir);
            XmlDocument xml = ReadXml(backup);
            RemoveReferences(xml, root, firstManifest);
            WriteXml(xml, proposed, HasBom(project));
            string proposedHash = Sha(proposed);
            if (proposedHash == originalHash)
                throw new IOException("Il file di progetto proposto non contiene modifiche.");
            bool started = false;
            try
            {
                WriteJournal(journal, "PREPARED", project, originalHash, proposedHash,
                    firstManifest);
                started = true;
                if (Sha(project) != originalHash || !AllHashesValid(firstManifest) ||
                    JavaPlainResolutionTransactionPreflight.CaptureFingerprint(
                        project, CancellationToken.None) != stage.SourceFingerprint)
                    throw new IOException("Progetto o JAR cambiati immediatamente prima del commit.");
                string temp = Path.Combine(root, ".jpm-multiremove-" +
                    Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    CopyDurably(proposed, temp);
                    if (Sha(temp) != proposedHash)
                        throw new IOException("Proposta alterata durante la copia.");
                    File.Replace(Io(temp), Io(project), null, true);
                }
                finally { if (File.Exists(Io(temp))) File.Delete(Io(temp)); }
                WriteJournal(journal, "PROJECT_COMMITTED", project, originalHash,
                    proposedHash, firstManifest);
                if (Sha(project) != proposedHash || !AllHashesValid(firstManifest))
                    throw new IOException("Verifica post-commit non riuscita.");
                if (TestCrashArmed(project))
                    throw new SimulatedCrashException("TEST S2D.4.2.2-B: interruzione simulata DOPO " +
                        "PROJECT_COMMITTED. Journal aperto: " + dir +
                        ". Disarmare il test e usare Recupera interrotto.");
            }
            catch (SimulatedCrashException) { throw; }
            catch (Exception ex)
            {
                if (!started)
                    throw new IOException("Impossibile inizializzare il journal; controllo manuale: " + dir, ex);
                try { RecoverVerified(project, dir); }
                catch (Exception rollback)
                {
                    try { WriteJournal(journal, "RECOVERY_REQUIRED", project,
                        originalHash, proposedHash, firstManifest); }
                    catch (Exception) { }
                    throw new IOException("ROLLBACK INCOMPLETO: conservare backup/journal " + dir,
                        new AggregateException(ex, rollback));
                }
                throw new IOException("Commit multiplo fallito: rollback completato.", ex);
            }
            string sync = "Sincronizzazione JDT LS richiesta (non ancora confermata nel modello).";
            try
            {
                JavaDependencyLanguageSync.RefreshPlainProjectNow(project);
                JavaDependencyLanguageSync.RefreshAll();
            }
            catch (Exception ex)
            {
                sync = "AVVISO JDT LS: " + ex.Message;
                JavaJpmProjectLogger.Warning(project, Version, sync);
            }
            try { WriteJournal(journal, "DONE", project, originalHash, proposedHash, firstManifest); }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Warning(project, Version,
                    "Commit effettuato, chiusura del journal fallita: " + ex.Message);
            }
            return new Result { TransactionDirectory = dir,
                Details = Version + " | RIMOZIONE MULTIPLA COMPLETATA\n" +
                    "Coordinate rimosse: " + first.Coordinates + "\n" +
                    "Riferimenti scollegati: " + firstManifest.Count + "\n" +
                    "JAR fisici conservati: " + firstManifest.Count + "\n" +
                    "Backup: " + backup + "\nJournal: " + journal + "\n" + sync +
                    "\nAnalizza con Maven: attese 0 differenze." };
        }

        internal static RecoveryCheck InspectInterrupted(string project, string directory)
        {
            try
            {
                Snapshot s = LoadAndVerify(project, directory);
                return new RecoveryCheck { CanRecover = true,
                    Details = Version + " | TRANSAZIONE MULTIPLA INTERROTTA: " + s.State +
                        "\nRiferimenti da ripristinare: " + s.Removed.Count +
                        "\nBackup SHA-256 verificato. JAR fisici preservati.\n" +
                        "Ripristino .javaproj atomico dopo conferma.\nBackup: " +
                        Path.Combine(s.Directory, "project-original.javaproj") };
            }
            catch (Exception ex) when (IsExpected(ex))
            { return new RecoveryCheck { CanRecover = false,
                Details = "RECUPERO MULTIPLO BLOCCATO: " + ex.Message }; }
        }

        internal static string RecoverInterruptedUnderLock(string project, string directory)
        {
            RecoverVerified(project, directory);
            return Version + " | RECUPERO MULTIPLO COMPLETATO: ROLLED_BACK. " +
                "Riferimenti ripristinati; nessun JAR fisico eliminato.";
        }

        private static void RecoverVerified(string project, string dir)
        {
            Snapshot s = LoadAndVerify(project, dir);
            string root = Path.GetDirectoryName(s.Project);
            string backup = Path.Combine(s.Directory, "project-original.javaproj");
            if (Sha(project) == s.ProposedHash && s.ProposedHash != s.OriginalHash)
            {
                string temp = Path.Combine(root, ".jpm-multiremove-recovery-" +
                    Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    CopyDurably(backup, temp);
                    if (Sha(temp) != s.OriginalHash)
                        throw new IOException("Backup alterato durante la preparazione del ripristino.");
                    File.Replace(Io(temp), Io(project), null, true);
                }
                finally { if (File.Exists(Io(temp))) File.Delete(Io(temp)); }
            }
            if (Sha(project) != s.OriginalHash || !AllHashesValid(s.Removed))
                throw new IOException("Rollback non verificato: progetto o JAR alterati.");
            WriteJournal(s.Journal, "ROLLED_BACK", s.Project, s.OriginalHash,
                s.ProposedHash, s.Removed);
        }

        private static Snapshot LoadAndVerify(string input, string transaction)
        {
            string project = ValidateProject(input);
            string root = Path.GetDirectoryName(project);
            string expectedRoot = Path.GetFullPath(Path.Combine(root, ".java-vs", JournalRoot));
            string dir = Path.GetFullPath(transaction);
            string name = Path.GetFileName(dir);
            if (!string.Equals(Path.GetDirectoryName(dir), expectedRoot,
                    StringComparison.OrdinalIgnoreCase) || name.Length != 35 ||
                !name.StartsWith("tx-", StringComparison.Ordinal) ||
                !name.Skip(3).All(Uri.IsHexDigit))
                throw new InvalidDataException("Percorso della transazione multipla non valido.");
            EnsureSafe(root, dir);
            string journal = Path.Combine(dir, "transaction-state.txt");
            string backup = Path.Combine(dir, "project-original.javaproj");
            string proposed = Path.Combine(dir, "project-proposed.javaproj");
            foreach (string file in new[] { journal, backup, proposed })
            {
                if (!File.Exists(Io(file)))
                    throw new FileNotFoundException("File recovery mancante", file);
                EnsureSafe(root, file);
            }
            if (new FileInfo(Io(journal)).Length > 262144)
                throw new InvalidDataException("Journal troppo grande.");
            string[] lines = File.ReadAllLines(Io(journal), Encoding.UTF8);
            if (lines.Length < 7 ||
                !lines[0].StartsWith(Version + " | ", StringComparison.Ordinal) ||
                lines[1] != "Progetto: " + project ||
                !lines[2].StartsWith("SHA256 originale: ", StringComparison.Ordinal) ||
                !lines[3].StartsWith("SHA256 proposto: ", StringComparison.Ordinal) ||
                !lines[4].StartsWith("Riferimenti: ", StringComparison.Ordinal))
                throw new InvalidDataException("Journal multiplo non riconosciuto.");
            string state = lines[0].Substring((Version + " | ").Length);
            if (state != "PREPARED" && state != "PROJECT_COMMITTED" && state != "RECOVERY_REQUIRED")
                throw new InvalidDataException("Journal non recuperabile: " + state);
            int count;
            if (!int.TryParse(lines[4].Substring("Riferimenti: ".Length), out count) ||
                count < 2 || count > 128 || lines.Length != count + 5)
                throw new InvalidDataException("Numero riferimenti del journal non valido.");
            string oldHash = lines[2].Substring("SHA256 originale: ".Length);
            string newHash = lines[3].Substring("SHA256 proposto: ".Length);
            if (!IsSha(oldHash) || !IsSha(newHash) || oldHash == newHash ||
                Sha(backup) != oldHash || Sha(proposed) != newHash)
                throw new IOException("Backup o proposta non corrispondono al journal.");
            var removed = new List<JarEntry>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 5; i < lines.Length; i++)
            {
                string line = lines[i];
                int sep = line.LastIndexOf(" SHA256 ", StringComparison.Ordinal);
                if (!line.StartsWith("- ", StringComparison.Ordinal) || sep < 3)
                    throw new InvalidDataException("Voce JAR nel journal non valida.");
                string jar = line.Substring(2, sep - 2);
                string sha = line.Substring(sep + " SHA256 ".Length);
                if (!Path.IsPathRooted(jar) || Path.GetFullPath(jar) != jar ||
                    !IsSha(sha) || !jar.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    !IsBelow(Path.Combine(root, "lib", "java-packages"), jar) ||
                    !unique.Add(jar))
                    throw new InvalidDataException("Identita/path del JAR di recovery non sicura.");
                EnsureSafe(root, jar);
                removed.Add(new JarEntry { Path = jar, Sha = sha });
            }
            if (!AllHashesValid(removed))
                throw new IOException("I JAR da preservare sono cambiati dopo la transazione.");
            XmlDocument oldXml = ReadXml(backup);
            RemoveReferences(oldXml, root, removed);
            XmlDocument newXml = ReadXml(proposed);
            if (!string.Equals(oldXml.DocumentElement.OuterXml,
                newXml.DocumentElement.OuterXml, StringComparison.Ordinal))
                throw new IOException("La proposta contiene modifiche aggiuntive rispetto alle rimozioni.");
            string live = Sha(project);
            if (live != oldHash && live != newHash)
                throw new IOException("Progetto modificato dopo il crash: recovery bloccato.");
            return new Snapshot { Project = project, Directory = dir, Journal = journal,
                OriginalHash = oldHash, ProposedHash = newHash, State = state,
                Removed = removed.AsReadOnly() };
        }

        // Same exact algorithm for commit and recovery: only the pinned managed
        // references are removed, and every other XML node stays unchanged.
        private static void RemoveReferences(XmlDocument xml, string root, IList<JarEntry> removed)
        {
            var refs = xml.DocumentElement.ChildNodes.OfType<XmlElement>()
                .Where(x => x.LocalName == "ItemGroup")
                .SelectMany(x => x.ChildNodes.OfType<XmlElement>())
                .Where(x => x.LocalName == "JavaJarReference").ToArray();
            var chosen = new List<XmlElement>();
            foreach (var jar in removed)
            {
                var matched = refs.Where(x =>
                    string.Equals(TryResolve(root, x.GetAttribute("Include")), jar.Path,
                        StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matched.Length != 1 ||
                    string.IsNullOrWhiteSpace(Child(matched[0], JavaPlainPackageManager.ManagedId)) ||
                    string.IsNullOrWhiteSpace(Child(matched[0], JavaPlainPackageManager.ManagedVersion)))
                    throw new InvalidDataException("Riferimento multiplo assente, manuale o duplicato: " + jar.Path);
                chosen.Add(matched[0]);
            }
            if (chosen.Distinct().Count() != removed.Count)
                throw new InvalidDataException("Lo stesso riferimento e' presente piu volte nella rimozione.");
            foreach (XmlElement node in chosen) node.ParentNode.RemoveChild(node);
        }

        private static string Child(XmlElement x, string name)
        {
            XmlElement el = x.ChildNodes.OfType<XmlElement>()
                .FirstOrDefault(n => n.LocalName == name);
            return el == null ? null : el.InnerText.Trim();
        }
        private static string TryResolve(string root, string include)
        {
            if (string.IsNullOrWhiteSpace(include) || include.IndexOfAny(
                    new[] { '*', '?', '$', '%', '@', '{', '}' }) >= 0 ||
                !include.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                string full = Path.GetFullPath(Path.IsPathRooted(include) ? include :
                    Path.Combine(root, include));
                return full;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                ex is PathTooLongException) { return null; }
        }
        private static IList<JarEntry> SortedManifest(
            IList<JavaPlainResolutionMultiRemovalPreview.Entry> entries)
        {
            return entries.Select(e => new JarEntry { Path = Path.GetFullPath(e.Jar), Sha = e.Sha256 })
                .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
        }
        private static bool AllHashesValid(IList<JarEntry> entries)
        {
            return entries.All(e => File.Exists(Io(e.Path)) && Sha(e.Path) == e.Sha);
        }
        private static string ValidateProject(string file)
        {
            if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("Progetto non selezionato.");
            string project = Path.GetFullPath(file);
            if (!string.Equals(Path.GetExtension(project), ".javaproj", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Io(project))) throw new FileNotFoundException("Progetto assente.", project);
            EnsureSafe(Path.GetDirectoryName(project), project);
            return project;
        }
        private static bool IsBelow(string root, string path)
        {
            return Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') +
                Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        private static void EnsureSafe(string root, string path)
        {
            string baseRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
            string full = Path.GetFullPath(path);
            if (!string.Equals(full, baseRoot, StringComparison.OrdinalIgnoreCase) &&
                !IsBelow(baseRoot, full)) throw new InvalidDataException("Percorso fuori dal progetto.");
            if ((File.GetAttributes(Io(baseRoot)) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Root con symlink o junction.");
            string current = baseRoot;
            foreach (string part in full.Substring(baseRoot.Length).Split(
                new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(Io(current)) || Directory.Exists(Io(current))) &&
                    (File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Symlink/junction non consentito: " + current);
            }
        }
        private static string Io(string path)
        {
            string full = Path.GetFullPath(path);
            if (Path.DirectorySeparatorChar != '\\' || full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return full;
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + full.Substring(2);
            return @"\\?\" + full;
        }
        private static string Sha(string file)
        {
            using (var fs = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }
        private static bool IsSha(string hash)
        {
            return hash != null && hash.Length == 64 && hash.All(c =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }
        private static XmlDocument ReadXml(string file)
        {
            var settings = new XmlReaderSettings { XmlResolver = null,
                DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 8 * 1024 * 1024 };
            var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
            using (var f = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var r = XmlReader.Create(f, settings)) doc.Load(r);
            if (doc.DocumentElement == null || doc.DocumentElement.LocalName != "Project")
                throw new InvalidDataException("Documento .javaproj XML non valido.");
            return doc;
        }
        private static bool HasBom(string file)
        {
            using (var f = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
                return f.ReadByte() == 0xef && f.ReadByte() == 0xbb && f.ReadByte() == 0xbf;
        }
        private static void WriteXml(XmlDocument xml, string file, bool bom)
        {
            var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(bom),
                Indent = false, NewLineHandling = NewLineHandling.None, CloseOutput = false };
            using (var fs = new FileStream(Io(file), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = XmlWriter.Create(fs, settings))
                { xml.Save(writer); writer.Flush(); }
                fs.Flush(true);
            }
        }
        private static void CopyDurably(string from, string to)
        {
            using (var src = new FileStream(Io(from), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(Io(to), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { src.CopyTo(dst); dst.Flush(true); }
        }
        private static void WriteJournal(string path, string state, string project,
            string oldHash, string newHash, IList<JarEntry> jars)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Version + " | " + state);
            sb.AppendLine("Progetto: " + project);
            sb.AppendLine("SHA256 originale: " + oldHash);
            sb.AppendLine("SHA256 proposto: " + newHash);
            sb.AppendLine("Riferimenti: " + jars.Count);
            foreach (var item in jars)
                sb.AppendLine("- " + item.Path + " SHA256 " + item.Sha);
            string temporary = Path.Combine(Path.GetDirectoryName(path),
                ".jpm-journal-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
                using (var fs = new FileStream(Io(temporary), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                { fs.Write(bytes, 0, bytes.Length); fs.Flush(true); }
                if (File.Exists(Io(path))) File.Replace(Io(temporary), Io(path), null, true);
                else File.Move(Io(temporary), Io(path));
            }
            finally { if (File.Exists(Io(temporary))) File.Delete(Io(temporary)); }
        }
        private static string MutexName(string project)
        {
            using (var hash = SHA256.Create())
                return @"Local\JavaLanguageSupportVS-JPM-S2D33-" +
                    BitConverter.ToString(hash.ComputeHash(
                        Encoding.UTF8.GetBytes(project.ToUpperInvariant()))).Replace("-", "");
        }
        private static bool IsExpected(Exception ex)
        {
            return ex is IOException || ex is InvalidDataException ||
                ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is XmlException || ex is NotSupportedException;
        }
        private static bool TestCrashArmed(string project)
        {
            string folder = Path.GetDirectoryName(project);
            if (Path.GetFileName(project) != TestFileName ||
                Path.GetFileName(folder) != TestFolderName ||
                !string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "Examples",
                    StringComparison.OrdinalIgnoreCase)) return false;
            string marker = Path.Combine(folder, TestMarker);
            EnsureSafe(folder, marker);
            return File.Exists(Io(marker)) &&
                File.ReadAllText(Io(marker), Encoding.UTF8).Trim() == TestMarkerContent;
        }
    }
}
