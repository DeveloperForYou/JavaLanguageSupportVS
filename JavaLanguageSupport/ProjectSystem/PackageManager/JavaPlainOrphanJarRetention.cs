using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D.4.3-B: read-only historical retention of JAR binaries pinned by
    // durable JPM transaction journals. No deletes, moves, journal pruning or
    // new permission to physically clean JARs. Fail closed on partial evidence.
    internal static class JavaPlainOrphanJarRetention
    {
        internal const string Version = "JPM-S2D.4.3-B";
        private const int MaxJournals = 4000;
        private const int MaxEntries = 100000;
        private const int MaxJournalBytes = 262144;
        private const string RootName = "plain-resolution-transactions";

        internal sealed class Pin
        {
            internal string Jar;
            internal string Sha256;
            internal string Version;
            internal string State;
            internal string Journal;
        }

        internal sealed class Report
        {
            internal bool Complete;
            internal int Journals;
            internal int Done;
            internal int RolledBack;
            internal int Pending;
            internal int Records;
            internal IList<string> Problems;
            internal IDictionary<string, IList<Pin>> Pinned;
            internal bool TryGet(string jar, out IList<Pin> entries)
            {
                return Pinned.TryGetValue(Path.GetFullPath(jar), out entries);
            }
        }

        private sealed class JournalEvidence
        {
            internal string Path;
            internal string Version;
            internal string State;
            internal string Project;
            internal IList<Pin> Pins;
            // Legacy evidence is only a conservative protection, never cleanup proof.
            internal string Warning;
        }

        // knownProjects is obtained from the repository-scoped .javaproj scan in A.
        // Scan EACH unique project directory; a directory can contain >1 .javaproj.
        internal static Report Inspect(string checkout, IEnumerable<string> knownProjects)
        {
            if (string.IsNullOrWhiteSpace(checkout) || knownProjects == null)
                throw new ArgumentException("Checkout o progetti per retention mancanti.");
            string root = Path.GetFullPath(checkout);
            var problems = new List<string>();
            var pins = new Dictionary<string, List<Pin>>(StringComparer.OrdinalIgnoreCase);
            int journals = 0, done = 0, rolledBack = 0, pending = 0, records = 0;
            var projects = knownProjects.Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var known = new HashSet<string>(projects, StringComparer.OrdinalIgnoreCase);
            foreach (string folder in projects.Select(Path.GetDirectoryName)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                // JPM-S2D43E-ATOMIC-RETIREMENT-20261129:
                // Completed journals may reside in either active OR retired area.
                // The same tx identity cannot exist in both places.
                var seenTx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string txRoot in new[] {
                    Path.Combine(folder, ".java-vs", RootName),
                    Path.Combine(folder, ".java-vs", "plain-resolution-retired") })
                {
                try
                {
                    if (!IsBelowOrEqual(root, txRoot))
                        throw new InvalidDataException("Journal fuori dal checkout.");
                    if (!Directory.Exists(Io(txRoot))) continue;
                    EnsureNoReparse(root, txRoot);
                    foreach (string rawDir in Directory.GetDirectories(Io(txRoot), "*", SearchOption.TopDirectoryOnly))
                    {
                        string dir = StripExtended(rawDir);
                        if (++journals > MaxJournals)
                            throw new InvalidDataException("Limite journal superato.");
                        // JPM-S2D43B1-JOURNAL-FAILCLOSED-20261129
                        // Un journal corrotto non deve interrompere l'inventario.
                        // Conservare le protezioni degli altri journal validi,
                        // ma marcare l'analisi globale come incompleta.
                        try
                        {
                            if (!ValidTxName(Path.GetFileName(dir)))
                                throw new InvalidDataException("Cartella journal inattesa: " + dir);
                                if (!seenTx.Add(Path.GetFileName(dir)))
                                throw new InvalidDataException("Journal duplicato tra area attiva e ritirata: " + dir);
                            EnsureNoReparse(root, dir);
                            var evidence = ReadJournal(dir, folder, known);
                            if (!string.IsNullOrEmpty(evidence.Warning))
                                problems.Add(evidence.Warning); // Report.Complete stays false.
                            if (evidence.State == "DONE") done++;
                            else if (evidence.State == "ROLLED_BACK") rolledBack++;
                            else
                            {
                                pending++;
                                problems.Add("Transazione non conclusa: " + evidence.Path +
                                    " (" + evidence.State + ").");
                            }
                            foreach (Pin entry in evidence.Pins)
                            {
                                if (++records > MaxEntries)
                                    throw new InvalidDataException("Limite riferimenti storici superato.");
                                if (!pins.TryGetValue(entry.Jar, out List<Pin> list))
                                {
                                    list = new List<Pin>();
                                    pins.Add(entry.Jar, list);
                                }
                                list.Add(entry);
                            }
                        }
                        catch (Exception ex) when (Expected(ex))
                        {
                            // Non scartare gli altri journal in questa directory.
                            // Report.Complete=false impedisce candidature alla pulizia.
                            problems.Add("Journal NON verificabile (nessuna pulizia): " +
                                Path.Combine(dir, "transaction-state.txt") + ": " + ex.Message);
                        }
                    }
                }
                catch (Exception ex) when (Expected(ex))
                {
                    problems.Add("Retention incompleta per " + txRoot + ": " + ex.Message);
                }
                }
            }
            // All recorded JARs present on disk must still match their journal
            // digest. Historical files may legitimately be absent (e.g. an additive
            // ROLLED_BACK that removed newly copied binaries): do not invent pins.
            foreach (var group in pins)
            {
                try
                {
                    if (!File.Exists(Io(group.Key))) continue;
                    EnsureNoReparse(root, group.Key);
                    string sha = Sha(group.Key);
                    if (group.Value.Any(x => !string.Equals(x.Sha256, sha, StringComparison.Ordinal)))
                        problems.Add("Hash storico differente: " + group.Key +
                            ". Vietato proporre pulizie finche' non viene risolto.");
                }
                catch (Exception ex) when (Expected(ex))
                {
                    problems.Add("SHA-256 storico non verificabile: " + group.Key + ": " + ex.Message);
                }
            }
            var indexed = pins.ToDictionary(x => x.Key,
                x => (IList<Pin>)x.Value.AsReadOnly(), StringComparer.OrdinalIgnoreCase);
            return new Report { Complete = problems.Count == 0, Journals = journals,
                Done = done, RolledBack = rolledBack, Pending = pending,
                Records = records, Problems = problems.AsReadOnly(), Pinned = indexed };
        }

        private static JournalEvidence ReadJournal(string dir, string folder,
            HashSet<string> known)
        {
            string path = Path.Combine(dir, "transaction-state.txt");
            string backup = Path.Combine(dir, "project-original.javaproj");
            string proposal = Path.Combine(dir, "project-proposed.javaproj");
            foreach (string file in new[] { path, backup, proposal })
            {
                if (!File.Exists(Io(file)))
                    throw new InvalidDataException("Journal o backup incompleto: " + file);
                EnsureNoReparse(folder, file);
            }
            var info = new FileInfo(Io(path));
            if (info.Length <= 0 || info.Length > MaxJournalBytes)
                throw new InvalidDataException("Dimensione journal non sicura: " + path);
            string[] lines = File.ReadAllLines(Io(path), Encoding.UTF8);
            if (lines.Length < 4 || lines.Length > MaxEntries + 5)
                throw new InvalidDataException("Intestazione/numero righe del journal non valido: " +
                    path + " (righe=" + lines.Length + ", byte=" + info.Length + "). " +
                    "Conservare il journal e verificare la transazione senza eliminarla.");
            string header = lines[0];
            int split = header.IndexOf(" | ", StringComparison.Ordinal);
            if (split < 1) throw new InvalidDataException("Versione journal assente.");
            string version = header.Substring(0, split);
            string state = header.Substring(split + 3);
            bool additive = version == "JPM-S2D.3.3";
            bool update = version == JavaPlainResolutionUpdateCommit.Version;
            bool single = version == JavaPlainResolutionRemovalCommit.Version;
            bool multiple = version == JavaPlainResolutionMultiRemovalCommit.Version;
            if (!additive && !update && !single && !multiple)
                throw new InvalidDataException("Versione journal non riconosciuta: " + version);
            if (state != "DONE" && state != "ROLLED_BACK" && state != "PREPARED" &&
                state != "PROJECT_COMMITTED" && state != "JARS_COPIED" &&
                state != "RECOVERY_REQUIRED")
                throw new InvalidDataException("Stato journal inatteso: " + state);
            if (!lines[1].StartsWith("Progetto: ", StringComparison.Ordinal))
                throw new InvalidDataException("Progetto journal non dichiarato.");
            string project = lines[1].Substring("Progetto: ".Length);
            if (!Path.IsPathRooted(project) || Path.GetFullPath(project) != project ||
                !known.Contains(project) ||
                !string.Equals(Path.GetDirectoryName(project), folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Journal non associato a un .javaproj noto.");
            string oldHash = ReadShaLine(lines[2], "SHA256 originale: ");
            // JPM-S2D43B2-LEGACY-4LINE-FAILCLOSED-20261129:
            // Two early acceptance fixtures wrote 4 lines without proposed SHA.
            // Recognise them ONLY for conservative retention. Their incomplete
            // journal cannot prove project state; audit remains INCOMPLETA.
            if (additive && lines.Length == 4 &&
                (state == "DONE" || state == "ROLLED_BACK"))
                return ReadLegacyAdditive(dir, folder, path, backup,
                    project, version, state, oldHash, lines[3], info);
            string newHash = ReadShaLine(lines[3], "SHA256 proposto: ");
            if (Sha(backup) != oldHash || Sha(proposal) != newHash)
                throw new InvalidDataException("Backup/proposta non corrispondenti allo SHA-256 journal.");
            int start = 4;
            if (multiple)
            {
                const string label = "Riferimenti: ";
                if (!lines[4].StartsWith(label, StringComparison.Ordinal) ||
                    !int.TryParse(lines[4].Substring(label.Length), out int count) ||
                    count < 2 || count > 128 || lines.Length != count + 5)
                    throw new InvalidDataException("Numero riferimenti journal multiplo invalido.");
                start = 5;
            }
            else if ((single && lines.Length != 5) || (update && lines.Length != 6) ||
                (additive && lines.Length < 5))
                throw new InvalidDataException("Numero righe journal non valido.");
            var entries = new List<Pin>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = start; i < lines.Length; i++)
            {
                string row = lines[i];
                int sep = row.LastIndexOf(" SHA256 ", StringComparison.Ordinal);
                if (sep < 4 || !(row.StartsWith("- ", StringComparison.Ordinal) ||
                    row.StartsWith("+ ", StringComparison.Ordinal)))
                    throw new InvalidDataException("Riferimento journal non interpretabile.");
                if (single && !row.StartsWith("- ", StringComparison.Ordinal) ||
                    multiple && !row.StartsWith("- ", StringComparison.Ordinal) ||
                    additive && !row.StartsWith("+ ", StringComparison.Ordinal) ||
                    update && row[0] != (i == 4 ? '-' : '+'))
                    throw new InvalidDataException("Operazione journal inattesa.");
                string jar = row.Substring(2, sep - 2);
                string digest = row.Substring(sep + " SHA256 ".Length);
                if (!ValidSha(digest) || !Path.IsPathRooted(jar) ||
                    Path.GetFullPath(jar) != jar ||
                    !jar.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    !IsBelowOrEqual(Path.Combine(folder, "lib", "java-packages"), jar) ||
                    !unique.Add(jar))
                    throw new InvalidDataException("Percorso/hash JAR storico non sicuro.");
                entries.Add(new Pin { Jar = jar, Sha256 = digest, Version = version,
                    State = state, Journal = path });
            }
            // Exact encoding/content shape is checked above; we never trust a
            // journal that races with the read.
            var after = new FileInfo(Io(path));
            if (info.Length != after.Length || info.LastWriteTimeUtc != after.LastWriteTimeUtc)
                throw new IOException("Journal modificato durante la scansione.");
            return new JournalEvidence { Path = path, Version = version, State = state,
                Project = project, Pins = entries.AsReadOnly() };
        }

        // A four-line legacy entry lacks "SHA256 proposto". It is not a
        // complete transaction proof even if the backup and listed JAR match.
        // Never reconstruct or rewrite the missing digest; never authorize cleanup.
        private static JournalEvidence ReadLegacyAdditive(string dir, string folder,
            string path, string backup, string project, string version, string state,
            string oldHash, string row, FileInfo before)
        {
            if (!string.Equals(Sha(backup), oldHash, StringComparison.Ordinal))
                throw new InvalidDataException("Backup legacy differente dallo SHA originale: " + path);
            int sep = row.LastIndexOf(" SHA256 ", StringComparison.Ordinal);
            if (!row.StartsWith("+ ", StringComparison.Ordinal) || sep < 4)
                throw new InvalidDataException("Riferimento legacy S2D.3.3 non interpretabile: " + path);
            string jar = row.Substring(2, sep - 2);
            string digest = row.Substring(sep + " SHA256 ".Length);
            if (!ValidSha(digest) || !Path.IsPathRooted(jar) ||
                !string.Equals(Path.GetFullPath(jar), jar, StringComparison.Ordinal) ||
                !jar.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                !IsBelowOrEqual(Path.Combine(folder, "lib", "java-packages"), jar))
                throw new InvalidDataException("JAR/percorso legacy non sicuro: " + path);
            // If the binary still exists, verify it before recording a pin.
            // A missing JAR after a ROLLED_BACK can be legitimate; no delete.
            if (File.Exists(Io(jar)))
            {
                EnsureNoReparse(folder, jar);
                if (!string.Equals(Sha(jar), digest, StringComparison.Ordinal))
                    throw new InvalidDataException("SHA JAR legacy non corrispondente: " + jar);
            }
            var after = new FileInfo(Io(path));
            if (before.Length != after.Length ||
                before.LastWriteTimeUtc != after.LastWriteTimeUtc)
                throw new IOException("Journal legacy modificato durante la scansione: " + path);
            return new JournalEvidence {
                Path = path, Project = project, Version = version, State = state,
                Pins = new List<Pin> { new Pin { Jar = jar, Sha256 = digest,
                    Version = version, State = state, Journal = path } }.AsReadOnly(),
                Warning = "SCHEMA LEGACY PARZIALE (4 righe) " + state + ": " + path +
                    ". Manca SHA256 proposto: backup e JAR controllati, " +
                    "ma transazione non certificabile; retention conservativa, " +
                    "scansione INCOMPLETA e nessuna pulizia consentita."
            };
        }

        private static string ReadShaLine(string text, string label)
        {
            if (!text.StartsWith(label, StringComparison.Ordinal))
                throw new InvalidDataException("Campo SHA-256 journal mancante.");
            string result = text.Substring(label.Length);
            if (!ValidSha(result)) throw new InvalidDataException("SHA-256 journal non valido.");
            return result;
        }
        private static bool ValidSha(string value)
        {
            return value != null && value.Length == 64 && value.All(c =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }
        private static bool ValidTxName(string name)
        {
            return name != null && name.Length == 35 &&
                name.StartsWith("tx-", StringComparison.Ordinal) &&
                name.Skip(3).All(c => (c >= '0' && c <= '9') ||
                    (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
        }
        private static bool IsBelowOrEqual(string root, string path)
        {
            string baseDir = Path.GetFullPath(root).TrimEnd('\\', '/');
            string full = Path.GetFullPath(path);
            return string.Equals(baseDir, full, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(baseDir + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
        }
        private static void EnsureNoReparse(string root, string path)
        {
            if (!IsBelowOrEqual(root, path))
                throw new InvalidDataException("Journal/JAR fuori dalla directory consentita.");
            string current = Path.GetFullPath(root).TrimEnd('\\', '/');
            if ((File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Root con junction/symlink.");
            string relative = Path.GetFullPath(path).Substring(current.Length);
            foreach (string part in relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(Io(current)) || Directory.Exists(Io(current))) &&
                    (File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Symlink/junction: " + current);
            }
        }
        private static string Sha(string file)
        {
            using (var fs = new FileStream(Io(file), FileMode.Open,
                FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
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
        private static string StripExtended(string file)
        {
            if (file.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                return @"\\" + file.Substring(8);
            return file.StartsWith(@"\\?\", StringComparison.Ordinal) ? file.Substring(4) : file;
        }
        private static bool Expected(Exception ex)
        {
            // InvalidDataException non e' un sottotipo di IOException nel .NET Framework.
            // Una registrazione storica malformata va segnalata, non propagata alla UI.
            return ex is InvalidDataException || ex is IOException || ex is ArgumentException ||
                ex is NotSupportedException || ex is UnauthorizedAccessException ||
                ex is InvalidOperationException || ex is System.Security.SecurityException;
        }
    }
}
