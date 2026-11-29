using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D43D-VERIFIED-COPY-ARCHIVE-20261129
    // First archival boundary: durable, hash-verified COPY of closed transactions.
    // Active journals and ALL JARs remain untouched. No pruning, no unpinning.
    // The existing JDT LS and transaction crash-recovery engines are unchanged.
    internal static class JavaPlainOrphanJarArchive
    {
        internal const string Version = "JPM-S2D.4.3-D";
        private const string ActiveRoot = "plain-resolution-transactions";
        private const string ArchiveRoot = "plain-resolution-archives";
        private const string ManifestName = "archive-manifest.txt";
        private const string TestFile = ".jpm-s2d43d-crash-test.marker";
        private const string TestMarker = "JPM-S2D.4.3-D TEST ONLY - INTERRUPT AFTER ONE COPY";
        private const int MaxArchives = 128;
        private const int MaxPins = 128;
        private const int MaxManifestBytes = 262144;
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static readonly string[] Payload = {
            "transaction-state.txt", "project-original.javaproj", "project-proposed.javaproj"
        };

        internal sealed class Preview
        {
            internal bool Candidate;
            internal bool AlreadyArchived;
            internal string Project;
            internal string TxName;
            internal string ManifestSha;
            internal string Source;
            internal string Destination;
            internal string Details;
        }
        internal sealed class Result
        {
            internal string Directory;
            internal string Details;
        }
        internal sealed class ArchiveReview
        {
            internal bool Complete;
            internal int Archived;
            internal int Pending;
            internal int Restorable;
            internal int RestorePending;
            internal string PendingDirectory;
            internal string RestorableDirectory;
            internal string RestorePendingDirectory;
            internal string Details;
        }
        private sealed class Pin
        {
            internal string Jar;
            internal string Sha;
        }
        private sealed class Snapshot
        {
            internal string Project, TxName, Source, Destination, State, VersionTag, ProjectSha;
            internal Dictionary<string, string> Hashes;
            internal List<Pin> Pins;
        }

        internal static Preview InspectCandidate(string projectFile)
        {
            string project = ValidateProject(projectFile);
            string root = Path.GetDirectoryName(project);
            string archiveRoot = Path.Combine(root, ".java-vs", ArchiveRoot);
            if (Directory.Exists(Io(archiveRoot)))
            {
                EnsureSafe(root, archiveRoot);
                foreach (string dir in Directories(archiveRoot))
                    if (Path.GetFileName(dir).StartsWith(".pending-", StringComparison.Ordinal) ||
                        Path.GetFileName(dir).StartsWith(".restore-", StringComparison.Ordinal))
                        return new Preview { Project = project,
                            Details = "OPERAZIONE ARCHIVIO INTERROTTA: usare Verifica archivio. " + dir };
            }
            Snapshot chosen = FindCandidate(project);
            if (chosen == null)
                return new Preview { Project = project,
                    Details = Version + " | Nessun NUOVO PRE_CANDIDATO_ARCHIVIO idoneo. " +
                    "Journal con JAR non referenziati protetti; archivi esistenti invariati." };
            bool exists = Directory.Exists(Io(chosen.Destination));
            if (exists)
            {
                VerifyArchive(project, chosen.Destination, false);
                return new Preview { Project = project, TxName = chosen.TxName,
                    AlreadyArchived = true, Destination = chosen.Destination,
                    Details = Version + " | Journal gia archiviato e SHA-256 verificati: " +
                    chosen.Destination + ". Gli originali rimangono in sede." };
            }
            return new Preview { Candidate = true, Project = project, Source = chosen.Source,
                TxName = chosen.TxName, ManifestSha = ShaText(Manifest(chosen)),
                Destination = chosen.Destination,
                Details = Version + " | ARCHIVIAZIONE NON DISTRUTTIVA (richiede conferma)\n" +
                    "Progetto: " + project + "\nJournal: " + chosen.Source + "\n" +
                    "Stato: " + chosen.State + "; pin SHA-256: " + chosen.Pins.Count + "\n" +
                    "Destinazione: " + chosen.Destination + "\n" +
                    "Copie: journal, .javaproj originale, .javaproj proposto e manifest con pin.\n" +
                    "NON sposta o elimina l'originale e NON rende eliminabile alcun JAR.\n" +
                    "I journal legacy di altri progetti NON autorizzano la pulizia globale." };
        }

        internal static async Task<Result> ArchiveAsync(string projectFile,
            string confirmedTxName, string confirmedManifestSha)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => UnderMutex(projectFile, () =>
                    ArchiveLocked(projectFile, confirmedTxName, confirmedManifestSha)))
                    .ConfigureAwait(false); }
            finally { Gate.Release(); }
        }

        private static Result ArchiveLocked(string projectFile,
            string confirmedTxName, string confirmedManifestSha)
        {
            string project = ValidateProject(projectFile);
            string root = Path.GetDirectoryName(project);
            string archiveRoot = Path.Combine(root, ".java-vs", ArchiveRoot);
            // Fail closed on ANY interrupted archive, including unknown names.
            if (Directory.Exists(Io(archiveRoot)))
                foreach (string dir in Directories(archiveRoot))
                    if (Path.GetFileName(dir).StartsWith(".pending-", StringComparison.Ordinal) ||
                        Path.GetFileName(dir).StartsWith(".restore-", StringComparison.Ordinal))
                        throw new IOException("Esiste un'operazione archivio sospesa: " + dir);
            if (!ValidName(confirmedTxName) || !ValidHash(confirmedManifestSha))
                throw new InvalidDataException("Conferma archivio mancante/non valida.");
            Snapshot snapshot = FindCandidate(project, confirmedTxName);
            if (snapshot == null || ShaText(Manifest(snapshot)) != confirmedManifestSha)
                throw new IOException("Journal, manifest o JAR cambiati DOPO la conferma: " +
                    "nessuna copia avviata. Ripetere l'anteprima.");
            if (Directory.Exists(Io(snapshot.Destination)))
            {
                VerifyArchive(project, snapshot.Destination, false);
                return new Result { Directory = snapshot.Destination,
                    Details = Version + " | GIA ARCHIVIATO; integrita SHA-256 confermata. " +
                        "Nessuna nuova copia. " + snapshot.Destination };
            }
            EnsureSafe(root, Path.Combine(root, ".java-vs"));
            Directory.CreateDirectory(Io(archiveRoot));
            EnsureSafe(root, archiveRoot);
            string pending = Path.Combine(archiveRoot, ".pending-" + snapshot.TxName);
            if (Directory.Exists(Io(pending)) || File.Exists(Io(pending)))
                throw new IOException("Staging archivio gia esistente: " + pending);
            Directory.CreateDirectory(Io(pending));
            EnsureSafe(root, pending);
            // Write-ahead manifest is durable BEFORE the first payload copy.
            WriteNewFile(Path.Combine(pending, ManifestName), Manifest(snapshot));
            CopyAndVerify(snapshot, pending, false);
            CheckSourceUnchanged(snapshot);
            Directory.Move(Io(pending), Io(snapshot.Destination)); // atomic on same filesystem
            VerifyArchive(project, snapshot.Destination, false);
            return new Result { Directory = snapshot.Destination,
                Details = Version + " | ARCHIVIO COPIA COMPLETATO E VERIFICATO\n" +
                    "Snapshot: " + snapshot.Destination + "\nPayload: 3 file + manifest. " +
                    "Pin SHA-256: " + snapshot.Pins.Count + "\n" +
                    "Originali e JAR: INVARIATI. Un archivio non rimuove la retention." };
        }

        internal static ArchiveReview InspectArchives(string projectFile)
        {
            string project = ValidateProject(projectFile);
            string root = Path.GetDirectoryName(project);
            string folder = Path.Combine(root, ".java-vs", ArchiveRoot);
            var sb = new StringBuilder();
            sb.AppendLine(Version + " | CONTROLLO ARCHIVI (SOLA LETTURA)");
            sb.AppendLine("Progetto: " + project);
            if (!Directory.Exists(Io(folder)))
            {
                sb.AppendLine("Archivio non ancora creato. Nessun file modificato.");
                return new ArchiveReview { Complete = true, Details = sb.ToString().TrimEnd() };
            }
            EnsureSafe(root, folder);
            int archived = 0, pending = 0, restorable = 0, restorePending = 0;
            string pendingDir = null, restorableDir = null, restorePendingDir = null;
            var warnings = new List<string>();
            foreach (string dir in Directories(folder))
            {
                string name = Path.GetFileName(dir);
                try
                {
                    EnsureSafe(root, dir);
                    if (name.StartsWith(".pending-", StringComparison.Ordinal))
                    {
                        if (!ValidName(name.Substring(".pending-".Length)))
                            throw new InvalidDataException("Nome staging non valido.");
                        pending++;
                        pendingDir = dir;
                        sb.AppendLine("  [ARCHIVIO_INTERROTTO] " + dir);
                    }
                    else if (name.StartsWith(".restore-", StringComparison.Ordinal))
                    {
                        if (!ValidName(name.Substring(".restore-".Length)))
                            throw new InvalidDataException("Nome ripristino non valido.");
                        restorePending++;
                        restorePendingDir = dir;
                        sb.AppendLine("  [RIPRISTINO_INTERROTTO] " + dir);
                    }
                    else if (ValidName(name))
                    {
                        Snapshot entry = VerifyArchive(project, dir, true);
                        archived++;
                        string retired = RetiredDirectory(project, entry.TxName);
                        if (!Directory.Exists(Io(entry.Source)) &&
                            !Directory.Exists(Io(retired)))
                        {
                            restorable++;
                            restorableDir = dir;
                            sb.AppendLine("  [COPIA_RIPRISTINABILE] " + dir);
                        }
                        else if (Directory.Exists(Io(retired)))
                            sb.AppendLine("  [ARCHIVIO_RITIRATO] " + dir +
                                " | originali nell'area retention; " + entry.Pins.Count + " pin SHA-256");
                        else
                            sb.AppendLine("  [ARCHIVIO_VERIFICATO] " + dir +
                                " | " + entry.Pins.Count + " pin SHA-256");
                    }
                    else throw new InvalidDataException("Voce archivio sconosciuta: " + dir);
                }
                catch (Exception ex) when (Expected(ex))
                {
                    warnings.Add(dir + ": " + ex.Message);
                }
            }
            sb.AppendLine("Archivi verificati: " + archived +
                "; staging interrotti: " + pending +
                "; ripristini interrotti: " + restorePending +
                "; originali da ripristinare: " + restorable + ".");
            foreach (string warning in warnings) sb.AppendLine("  ! " + warning);
            bool complete = pending == 0 && restorePending == 0 && warnings.Count == 0;
            sb.AppendLine("Verifica: " + (complete ? "COMPLETA" : "INCOMPLETA") +
                ". Nessun JAR e nessun journal attivo modificato.");
            return new ArchiveReview { Complete = complete, Archived = archived,
                Pending = pending, PendingDirectory = pending == 1 ? pendingDir : null,
                Restorable = restorable, RestorableDirectory = restorable == 1 ? restorableDir : null,
                RestorePending = restorePending,
                RestorePendingDirectory = restorePending == 1 ? restorePendingDir : null,
                Details = sb.ToString().TrimEnd() };
        }

        internal static async Task<Result> ResumeAsync(string projectFile)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => UnderMutex(projectFile, () => ResumeLocked(projectFile)))
                    .ConfigureAwait(false); }
            finally { Gate.Release(); }
        }
        private static Result ResumeLocked(string projectFile)
        {
            string project = ValidateProject(projectFile);
            var review = InspectArchives(project);
            if (review.Pending != 1 || review.PendingDirectory == null)
                throw new InvalidOperationException("Richiesto un solo staging di archivio recuperabile.");
            string pendingName = Path.GetFileName(review.PendingDirectory);
            Snapshot snapshot = FindCandidate(project,
                pendingName.Substring(".pending-".Length));
            if (snapshot == null || !string.Equals(review.PendingDirectory,
                Path.Combine(Path.GetDirectoryName(snapshot.Destination),
                    ".pending-" + snapshot.TxName), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Piano locale mutato rispetto allo staging: nessun recupero automatico.");
            string pending = review.PendingDirectory;
            EnsureKnownFiles(pending, Payload.Concat(new[] { ManifestName }));
            string currentManifest = File.ReadAllText(Io(Path.Combine(pending, ManifestName)), Encoding.UTF8);
            if (!string.Equals(currentManifest, Manifest(snapshot), StringComparison.Ordinal))
                throw new IOException("Manifest staging diverso dalla sorgente verificata.");
            if (Directory.Exists(Io(snapshot.Destination)))
                throw new IOException("Archivio finale gia esistente; nessun overwrite.");
            CopyAndVerify(snapshot, pending, true);
            CheckSourceUnchanged(snapshot);
            Directory.Move(Io(pending), Io(snapshot.Destination));
            VerifyArchive(project, snapshot.Destination, false);
            return new Result { Directory = snapshot.Destination,
                Details = Version + " | RECUPERO ARCHIVIO COMPLETATO (COPY ONLY)\n" +
                    "Archivio: " + snapshot.Destination + "\nJournal originale e JAR intatti." };
        }

        // Restore is only allowed if the exact original transaction DIRECTORY is
        // missing. Never overwrite an existing journal or live .javaproj.
        internal static async Task<Result> RestoreMissingAsync(string projectFile)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => UnderMutex(projectFile, () => RestoreMissingLocked(projectFile)))
                    .ConfigureAwait(false); }
            finally { Gate.Release(); }
        }
        private static Result RestoreMissingLocked(string projectFile)
        {
            string project = ValidateProject(projectFile);
            ArchiveReview review = InspectArchives(project);
            if (review.Pending != 0 || review.Restorable != 1 || review.RestorableDirectory == null ||
                !review.Complete)
                throw new IOException("Archivio da ripristinare non univoco o non completamente verificato.");
            Snapshot snapshot = VerifyArchive(project, review.RestorableDirectory, true);
            if (Directory.Exists(Io(snapshot.Source)) || File.Exists(Io(snapshot.Source)))
                throw new IOException("Directory originale esistente: vietato sovrascrivere.");
            string root = Path.GetDirectoryName(project);
            string txRoot = Path.Combine(root, ".java-vs", ActiveRoot);
            EnsureSafe(root, txRoot);
            Directory.CreateDirectory(Io(txRoot));
            string pending = Path.Combine(Path.GetDirectoryName(snapshot.Destination),
                ".restore-" + snapshot.TxName);
            if (Directory.Exists(Io(pending)))
                throw new IOException("Ripristino gia interrotto: richiede verifica manuale " + pending);
            Directory.CreateDirectory(Io(pending));
            foreach (string filename in Payload)
                CopyFile(snapshot.Destination, pending, filename, snapshot.Hashes[filename]);
            Directory.Move(Io(pending), Io(snapshot.Source));
            // Closed journals are ignored by normal crash recovery and visible
            // to retention, without modifying the live project or binaries.
            return new Result { Directory = snapshot.Source,
                Details = Version + " | JOURNAL ORIGINALE RIPRISTINATO DA COPIA SHA-256\n" +
                    "Directory: " + snapshot.Source + "\nNessun file esistente sovrascritto; " +
                    "progetto e JAR non modificati. Rieseguire Analizza JAR orfani." };
        }

        // Safe resume of a partially copied restore. No overwrite of active tx.
        internal static async Task<Result> ResumeRestoreAsync(string projectFile)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => UnderMutex(projectFile, () => ResumeRestoreLocked(projectFile)))
                    .ConfigureAwait(false); }
            finally { Gate.Release(); }
        }
        private static Result ResumeRestoreLocked(string projectFile)
        {
            string project = ValidateProject(projectFile);
            ArchiveReview review = InspectArchives(project);
            if (review.RestorePending != 1 || review.RestorePendingDirectory == null ||
                review.Pending != 0)
                throw new IOException("Ripristino in attesa non univoco.");
            string pending = review.RestorePendingDirectory;
            string name = Path.GetFileName(pending).Substring(".restore-".Length);
            string archived = Path.Combine(Path.GetDirectoryName(pending), name);
            Snapshot snapshot = VerifyArchive(project, archived, true);
            if (Directory.Exists(Io(snapshot.Source)) || File.Exists(Io(snapshot.Source)))
                throw new IOException("Journal originale presente: nessun overwrite consentito.");
            EnsureKnownFiles(pending, Payload);
            foreach (string filename in Payload)
            {
                string target = Path.Combine(pending, filename);
                if (File.Exists(Io(target)))
                {
                    if (Sha(target) != snapshot.Hashes[filename])
                        throw new IOException("Ripristino parziale alterato: " + target);
                }
                else CopyFile(snapshot.Destination, pending, filename, snapshot.Hashes[filename]);
            }
            string root = Path.GetDirectoryName(project);
            string txRoot = Path.Combine(root, ".java-vs", ActiveRoot);
            EnsureSafe(root, txRoot);
            Directory.CreateDirectory(Io(txRoot));
            if (Directory.Exists(Io(snapshot.Source)))
                throw new IOException("Journal originale creato durante il ripristino.");
            Directory.Move(Io(pending), Io(snapshot.Source));
            return new Result { Directory = snapshot.Source,
                Details = Version + " | RIPRISTINO INTERROTTO RIPRESO; journal originale " +
                    "ricostruito senza sovrascritture: " + snapshot.Source };
        }

        // JPM-S2D43E-ATOMIC-RETIREMENT-20261129
        // The three original transaction files move TOGETHER with one same-volume
        // directory rename. The previously verified D copy remains immutable.
        // Retention B must scan the retired root before this feature is enabled.
        internal const string RetirementVersion = "JPM-S2D.4.3-E";
        private const string RetiredRoot = "plain-resolution-retired";

        internal sealed class RetirementReview
        {
            internal bool Candidate;
            internal string TxName;
            internal string ConfirmationSha;
            internal string Details;
        }

        private static string RetiredDirectory(string project, string txName)
        {
            return Path.Combine(Path.GetDirectoryName(project), ".java-vs", RetiredRoot, txName);
        }

        private static void RequireStableArchives(string project)
        {
            var status = InspectArchives(project);
            if (!status.Complete || status.Pending != 0 || status.RestorePending != 0 ||
                status.Restorable != 0)
                throw new IOException("Archivi incompleti / recupero pendente: usare Verifica archivio prima di spostare un journal.\n" +
                    status.Details);
            if (JavaPlainResolutionCrashRecovery.Inspect(project).PendingCount != 0)
                throw new IOException("Commit interrotto: utilizzare Recupera interrotto.");
            // The global checkout may contain unrelated 4-line legacy journals.
            // The local project MUST be fully verified; no global cleanup is authorized.
            string root = Path.GetDirectoryName(project);
            var retention = JavaPlainOrphanJarRetention.Inspect(root, new[] { project });
            if (!retention.Complete || retention.Pending != 0)
                throw new IOException("Retention del progetto incompleta; spostamento non autorizzato.");
        }

        private static Snapshot GetRetirementCandidate(string project, string txName)
        {
            if (!ValidName(txName)) throw new InvalidDataException("Identificativo transazione non valido.");
            Snapshot snapshot = FindCandidate(project, txName);
            if (snapshot == null || !Directory.Exists(Io(snapshot.Destination))) return null;
            // D verifies the archive manifest, BOTH originals, all SHA and all pins.
            Snapshot archived = VerifyArchive(project, snapshot.Destination, false);
            EnsureKnownFiles(snapshot.Source, Payload); // no hidden pending files moved.
            if (ShaText(Manifest(snapshot)) != Sha(Path.Combine(snapshot.Destination, ManifestName)) ||
                archived.Pins.Count != snapshot.Pins.Count)
                throw new IOException("Il manifest verificato non corrisponde al candidato corrente.");
            string retired = RetiredDirectory(project, txName);
            if (Directory.Exists(Io(retired)) || File.Exists(Io(retired)))
                throw new IOException("La transazione compare gia nell'area ritirata: " + retired);
            return snapshot;
        }

        internal static RetirementReview InspectRetirement(string projectFile)
        {
            string project = ValidateProject(projectFile);
            RequireStableArchives(project);
            string root = Path.GetDirectoryName(project);
            string activeRoot = Path.Combine(root, ".java-vs", ActiveRoot);
            if (!Directory.Exists(Io(activeRoot)))
                return new RetirementReview { Details = RetirementVersion +
                    " | Nessun journal attivo presente. Nessuno spostamento." };
            EnsureSafe(root, activeRoot);
            foreach (string dir in Directories(activeRoot))
            {
                string name = Path.GetFileName(dir);
                if (!ValidName(name))
                    throw new InvalidDataException("Transazione con nome inatteso: " + dir);
                if (!Directory.Exists(Io(Path.Combine(root, ".java-vs", ArchiveRoot, name))))
                    continue; // Only copies made and verified by D may be retired.
                Snapshot snapshot = GetRetirementCandidate(project, name);
                if (snapshot == null) continue;
                string marker = ShaText(Manifest(snapshot));
                return new RetirementReview { Candidate = true, TxName = name,
                    ConfirmationSha = marker,
                    Details = RetirementVersion + " | ANTEPRIMA SPOSTAMENTO ATOMICO\n" +
                        "Progetto: " + project + "\nJournal: " + snapshot.Source +
                        "\nDestinazione: " + RetiredDirectory(project, name) +
                        "\nArchivio verificato: " + snapshot.Destination +
                        "\nPin JAR invariati: " + snapshot.Pins.Count +
                        "; stato: " + snapshot.State + "\n" +
                        "Una sola Directory.Move sullo stesso volume: nessun JAR o .javaproj modificato.\n" +
                        "Il parser retention include l'area ritirata. Reverse disponibile con Riattiva journal.\n" +
                        "I journal legacy di altri progetti NON autorizzano la pulizia globale." };
            }
            return new RetirementReview { Details = RetirementVersion +
                " | Nessun journal archiviato da ritirare. Originali e archivi invariati." };
        }

        internal static async Task<Result> RetireAsync(string projectFile,
            string confirmedTxName, string confirmedSha)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => UnderMutex(projectFile,
                    () => RetireLocked(projectFile, confirmedTxName, confirmedSha)))
                    .ConfigureAwait(false);
            }
            finally { Gate.Release(); }
        }

        private static Result RetireLocked(string projectFile, string confirmedTxName,
            string confirmedSha)
        {
            string project = ValidateProject(projectFile);
            if (!ValidName(confirmedTxName) || !ValidHash(confirmedSha))
                throw new InvalidDataException("Conferma spostamento non valida.");
            RequireStableArchives(project);
            Snapshot snap = GetRetirementCandidate(project, confirmedTxName);
            if (snap == null || ShaText(Manifest(snap)) != confirmedSha)
                throw new IOException("Contenuto cambiato dopo l'anteprima: nessuno spostamento.");
            string root = Path.GetDirectoryName(project);
            string retiredRoot = Path.Combine(root, ".java-vs", RetiredRoot);
            EnsureSafe(root, Path.Combine(root, ".java-vs"));
            if (Directory.Exists(Io(retiredRoot))) EnsureSafe(root, retiredRoot);
            else Directory.CreateDirectory(Io(retiredRoot));
            EnsureSafe(root, retiredRoot);
            string destination = RetiredDirectory(project, confirmedTxName);
            if (Directory.Exists(Io(destination)) || File.Exists(Io(destination)))
                throw new IOException("Destinazione occupata; nessun overwrite: " + destination);
            // Revalidate after directory creation and just before atomic move.
            CheckSourceUnchanged(snap);
            VerifyArchive(project, snap.Destination, false);
            // Single metadata rename is the durability boundary. A crash either
            // leaves the source active OR the source under the retired root.
            Directory.Move(Io(snap.Source), Io(destination));
            return new Result { Directory = destination,
                Details = RetirementVersion + " | JOURNAL SPOSTATO ATOMICAMENTE\n" +
                    "Da: " + snap.Source + "\nA: " + destination +
                    "\nArchivio D SHA-256 conservato: " + snap.Destination +
                    "\nJAR e .javaproj: INVARIATI. Pin ancora visibili alla retention.\n" +
                    "Verifica archivio: atteso ARCHIVIO_RITIRATO. " +
                    "Riattiva journal permette il movimento inverso." };
        }

        internal static RetirementReview InspectReactivation(string projectFile)
        {
            string project = ValidateProject(projectFile);
            RequireStableArchives(project);
            string root = Path.GetDirectoryName(project);
            string retiredRoot = Path.Combine(root, ".java-vs", RetiredRoot);
            if (!Directory.Exists(Io(retiredRoot)))
                return new RetirementReview { Details = RetirementVersion +
                    " | Nessun journal ritirato da riattivare." };
            EnsureSafe(root, retiredRoot);
            foreach (string dir in Directories(retiredRoot))
            {
                string name = Path.GetFileName(dir);
                if (!ValidName(name))
                    throw new InvalidDataException("Directory ritirata sconosciuta: " + dir);
                string archive = Path.Combine(root, ".java-vs", ArchiveRoot, name);
                Snapshot snapshot = VerifyArchive(project, archive, true);
                if (Directory.Exists(Io(snapshot.Source)) || File.Exists(Io(snapshot.Source)))
                    throw new IOException("Journal attivo gia presente; impossibile riattivare " + name);
                if (!string.Equals(dir, RetiredDirectory(project, name),
                    StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Percorso ritirato non attendibile.");
                return new RetirementReview { Candidate = true, TxName = name,
                    ConfirmationSha = Sha(Path.Combine(archive, ManifestName)),
                    Details = RetirementVersion + " | ANTEPRIMA RIATTIVAZIONE\n" +
                        "Da: " + dir + "\nA: " + snapshot.Source +
                        "\nCopia SHA-256: " + archive +
                        "\nNessun file sovrascritto; nessun JAR o progetto modificato." };
            }
            return new RetirementReview { Details = RetirementVersion +
                " | Nessun journal ritirato presente." };
        }

        internal static async Task<Result> ReactivateAsync(string projectFile,
            string confirmedTxName, string confirmedSha)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => UnderMutex(projectFile,
                    () => ReactivateLocked(projectFile, confirmedTxName, confirmedSha)))
                    .ConfigureAwait(false);
            }
            finally { Gate.Release(); }
        }

        private static Result ReactivateLocked(string projectFile, string confirmedTxName,
            string confirmedSha)
        {
            string project = ValidateProject(projectFile);
            if (!ValidName(confirmedTxName) || !ValidHash(confirmedSha))
                throw new InvalidDataException("Conferma riattivazione non valida.");
            RequireStableArchives(project);
            string root = Path.GetDirectoryName(project);
            string archive = Path.Combine(root, ".java-vs", ArchiveRoot, confirmedTxName);
            string retired = RetiredDirectory(project, confirmedTxName);
            Snapshot snapshot = VerifyArchive(project, archive, true);
            if (!Directory.Exists(Io(retired)) ||
                Directory.Exists(Io(snapshot.Source)) || File.Exists(Io(snapshot.Source)) ||
                Sha(Path.Combine(archive, ManifestName)) != confirmedSha)
                throw new IOException("Stato/manifest cambiato dopo la conferma: nessuna modifica.");
            string activeRoot = Path.Combine(root, ".java-vs", ActiveRoot);
            if (Directory.Exists(Io(activeRoot))) EnsureSafe(root, activeRoot);
            else Directory.CreateDirectory(Io(activeRoot));
            EnsureSafe(root, activeRoot);
            VerifyArchive(project, archive, true);
            Directory.Move(Io(retired), Io(snapshot.Source));
            return new Result { Directory = snapshot.Source,
                Details = RetirementVersion + " | JOURNAL RIATTIVATO ATOMICAMENTE\n" +
                    "Directory originale: " + snapshot.Source +
                    "\nArchivio copia D preservato; JAR e .javaproj invariati.\n" +
                    "Verifica archivio: atteso ARCHIVIO_VERIFICATO." };
        }

        private static Snapshot FindCandidate(string project, string requestedTx = null)
        {
            string root = Path.GetDirectoryName(project);
            if (JavaPlainResolutionCrashRecovery.Inspect(project).PendingCount != 0)
                throw new IOException("Journal di commit sospeso: usare Recupera interrotto.");
            var local = JavaPlainOrphanJarRetention.Inspect(root, new[] { project });
            if (!local.Complete || local.Pending != 0)
                throw new IOException("Retention locale incompleta: impossibile archiviare.");
            var currentRefs = ReadProjectReferences(project, root);
            var groups = local.Pinned.Values.SelectMany(x => x)
                .GroupBy(x => x.Journal, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase);
            var archiveRoot = Path.Combine(root, ".java-vs", ArchiveRoot);
            foreach (var group in groups)
            {
                var pins = group.ToList();
                if (pins.Count == 0 || pins.Count > MaxPins ||
                    pins.Any(x => x.State != "DONE" && x.State != "ROLLED_BACK")) continue;
                string src = Path.GetDirectoryName(group.Key);
                string txName = Path.GetFileName(src);
                if (!ValidName(txName) ||
                    (requestedTx != null && !string.Equals(requestedTx, txName,
                        StringComparison.OrdinalIgnoreCase)) ||
                    !string.Equals(Path.GetDirectoryName(src),
                        Path.Combine(root, ".java-vs", ActiveRoot),
                        StringComparison.OrdinalIgnoreCase)) continue;
                if (!pins.All(x => File.Exists(Io(x.Jar)) &&
                    currentRefs.Contains(Path.GetFullPath(x.Jar)))) continue;
                var snap = new Snapshot {
                    Project = project, Source = src, TxName = txName,
                    Destination = Path.Combine(archiveRoot, txName),
                    VersionTag = pins[0].Version, State = pins[0].State,
                    ProjectSha = Sha(project),
                    Pins = pins.Select(x => new Pin { Jar = Path.GetFullPath(x.Jar), Sha = x.Sha256 })
                        .OrderBy(x => x.Jar, StringComparer.OrdinalIgnoreCase).ToList(),
                    Hashes = new Dictionary<string, string>(StringComparer.Ordinal)
                };
                if (snap.Pins.Select(x => x.Jar).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                    snap.Pins.Count) continue;
                EnsureSafe(root, src);
                foreach (var file in Payload)
                {
                    string path = Path.Combine(src, file);
                    if (!File.Exists(Io(path))) throw new IOException("Snapshot incompleto: " + path);
                    EnsureSafe(root, path);
                    snap.Hashes.Add(file, Sha(path));
                }
                // S2D.3.3 and subsequent complete formats have these exact hashes.
                VerifyJournalAgainstSnapshot(snap, src);
                foreach (var pin in snap.Pins)
                {
                    EnsureSafe(root, pin.Jar);
                    if (Sha(pin.Jar) != pin.Sha)
                        throw new IOException("Pin JAR modificato: " + pin.Jar);
                }
                if (requestedTx == null && Directory.Exists(Io(snap.Destination)))
                {
                    // Do not repeatedly select an already archived transaction;
                    // still validate it before considering subsequent candidates.
                    VerifyArchive(project, snap.Destination, false);
                    continue;
                }
                return snap;
            }
            return null;
        }

        private static HashSet<string> ReadProjectReferences(string project, string root)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var xml = new XmlDocument { XmlResolver = null };
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null };
            using (var stream = new FileStream(Io(project), FileMode.Open,
                FileAccess.Read, FileShare.Read))
            using (var rd = XmlReader.Create(stream, settings)) xml.Load(rd);
            foreach (XmlNode node in xml.GetElementsByTagName("*"))
            {
                if (node.LocalName != "JavaJarReference") continue;
                string include = node.Attributes == null || node.Attributes["Include"] == null
                    ? null : node.Attributes["Include"].Value;
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$") || include.Contains("*"))
                    throw new InvalidDataException("Riferimento .javaproj non risolvibile.");
                string normalized = include.Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                string full = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized :
                    Path.Combine(root, normalized));
                result.Add(full);
            }
            return result;
        }

        private static string Manifest(Snapshot snap)
        {
            var b = new StringBuilder();
            b.AppendLine(Version + " | COPY_ONLY_V1");
            b.AppendLine("Project: " + snap.Project);
            b.AppendLine("Transaction: " + snap.TxName);
            b.AppendLine("Version: " + snap.VersionTag);
            b.AppendLine("State: " + snap.State);
            b.AppendLine("ProjectSHA256: " + snap.ProjectSha);
            foreach (string name in Payload)
                b.AppendLine("File " + name + " SHA256 " + snap.Hashes[name]);
            b.AppendLine("Pins: " + snap.Pins.Count);
            foreach (var pin in snap.Pins)
                b.AppendLine("PIN " + pin.Jar + " SHA256 " + pin.Sha);
            return b.ToString();
        }

        private static Snapshot VerifyArchive(string project, string archive, bool allowMissingOriginal)
        {
            string root = Path.GetDirectoryName(project);
            string archiveRoot = Path.Combine(root, ".java-vs", ArchiveRoot);
            string name = Path.GetFileName(archive);
            if (!ValidName(name) || !string.Equals(Path.GetDirectoryName(archive),
                archiveRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Directory archivio non attendibile.");
            EnsureSafe(root, archive);
            EnsureKnownFiles(archive, Payload.Concat(new[] { ManifestName }));
            string manifest = Path.Combine(archive, ManifestName);
            if (!File.Exists(Io(manifest)) || new FileInfo(Io(manifest)).Length > MaxManifestBytes)
                throw new InvalidDataException("Manifest archivio mancante/troppo grande.");
            EnsureSafe(root, manifest);
            string[] lines = File.ReadAllLines(Io(manifest), Encoding.UTF8);
            if (lines.Length < 10 || lines.Length > 10 + MaxPins ||
                lines[0] != Version + " | COPY_ONLY_V1" ||
                lines[1] != "Project: " + project ||
                lines[2] != "Transaction: " + name ||
                !lines[3].StartsWith("Version: ", StringComparison.Ordinal) ||
                !lines[4].StartsWith("State: ", StringComparison.Ordinal) ||
                !lines[5].StartsWith("ProjectSHA256: ", StringComparison.Ordinal))
                throw new InvalidDataException("Manifest archivio sconosciuto o di altro progetto.");
            string state = lines[4].Substring("State: ".Length);
            if (state != "DONE" && state != "ROLLED_BACK")
                throw new InvalidDataException("Stato archivio non concluso.");
            var result = new Snapshot { Project = project, TxName = name,
                Source = Path.Combine(root, ".java-vs", ActiveRoot, name),
                Destination = archive, VersionTag = lines[3].Substring("Version: ".Length),
                State = state, ProjectSha = lines[5].Substring("ProjectSHA256: ".Length),
                Hashes = new Dictionary<string, string>(StringComparer.Ordinal), Pins = new List<Pin>() };
            if (!ValidHash(result.ProjectSha)) throw new InvalidDataException("SHA progetto non valido.");
            for (int i = 0; i < Payload.Length; i++)
            {
                const string separator = " SHA256 ";
                string prefix = "File " + Payload[i] + separator;
                if (!lines[6 + i].StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidDataException("File manifest non riconosciuto.");
                string digest = lines[6 + i].Substring(prefix.Length);
                if (!ValidHash(digest)) throw new InvalidDataException("SHA archivio non valido.");
                result.Hashes.Add(Payload[i], digest);
                string path = Path.Combine(archive, Payload[i]);
                EnsureSafe(root, path);
                if (!File.Exists(Io(path)) || Sha(path) != digest)
                    throw new IOException("Payload archivio SHA-256 non valido: " + path);
            }
            if (!lines[9].StartsWith("Pins: ", StringComparison.Ordinal) ||
                !int.TryParse(lines[9].Substring(6), out int count) ||
                count < 1 || count > MaxPins || lines.Length != 10 + count)
                throw new InvalidDataException("Numero pin non valido.");
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 10; i < lines.Length; i++)
            {
                string row = lines[i];
                int sep = row.LastIndexOf(" SHA256 ", StringComparison.Ordinal);
                if (!row.StartsWith("PIN ", StringComparison.Ordinal) || sep < 5)
                    throw new InvalidDataException("Pin archivio non valido.");
                string jar = row.Substring(4, sep - 4);
                string digest = row.Substring(sep + 8);
                if (!Path.IsPathRooted(jar) || Path.GetFullPath(jar) != jar ||
                    !IsWithin(Path.Combine(root, "lib", "java-packages"), jar) ||
                    !ValidHash(digest) || !unique.Add(jar))
                    throw new InvalidDataException("Percorso/hash pin non sicuro.");
                EnsureSafe(root, jar);
                if (!File.Exists(Io(jar)) || Sha(jar) != digest)
                    throw new IOException("Pin archiviato alterato/assente: " + jar);
                result.Pins.Add(new Pin { Jar = jar, Sha = digest });
            }
            VerifyJournalAgainstSnapshot(result, archive);
            string retired = RetiredDirectory(project, name);
            bool activePresent = Directory.Exists(Io(result.Source));
            bool retiredPresent = Directory.Exists(Io(retired));
            if (activePresent && retiredPresent)
                throw new InvalidDataException("Journal duplicato: presente sia attivo che ritirato.");
            if (!allowMissingOriginal && !activePresent && !retiredPresent)
                throw new IOException("Journal originale mancante: usare Ripristina da archivio.");
            string originalDir = activePresent ? result.Source : retiredPresent ? retired : null;
            if (originalDir != null)
            {
                EnsureSafe(root, originalDir);
                EnsureKnownFiles(originalDir, Payload);
                foreach (string file in Payload)
                    if (!File.Exists(Io(Path.Combine(originalDir, file))) ||
                        Sha(Path.Combine(originalDir, file)) != result.Hashes[file])
                        throw new IOException("Originale/ritirato diverso dall'archivio: " + file);
            }
            return result;
        }

        private static void VerifyJournalAgainstSnapshot(Snapshot snap, string baseDir)
        {
            string path = Path.Combine(baseDir, Payload[0]);
            if (!File.Exists(Io(path))) throw new FileNotFoundException("Journal mancante", path);
            string[] lines = File.ReadAllLines(Io(path), Encoding.UTF8);
            if (lines.Length < 5 || lines[0] != snap.VersionTag + " | " + snap.State ||
                lines[1] != "Progetto: " + snap.Project ||
                lines[2] != "SHA256 originale: " + snap.Hashes[Payload[1]] ||
                lines[3] != "SHA256 proposto: " + snap.Hashes[Payload[2]])
                throw new InvalidDataException("Journal storico non coerente con il manifest.");
            int start = 4;
            if (snap.VersionTag == JavaPlainResolutionMultiRemovalCommit.Version)
            {
                if (!lines[4].StartsWith("Riferimenti: ", StringComparison.Ordinal) ||
                    !int.TryParse(lines[4].Substring("Riferimenti: ".Length), out int c) ||
                    c != snap.Pins.Count) throw new InvalidDataException("Numero pin multipli differente.");
                start = 5;
            }
            var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = start; i < lines.Length; i++)
            {
                string row = lines[i];
                int sep = row.LastIndexOf(" SHA256 ", StringComparison.Ordinal);
                if (sep < 3 || !(row.StartsWith("+ ", StringComparison.Ordinal) ||
                    row.StartsWith("- ", StringComparison.Ordinal)))
                    throw new InvalidDataException("Voce pin journal non valida.");
                string jar = row.Substring(2, sep - 2);
                string sha = row.Substring(sep + 8);
                if (actual.ContainsKey(jar))
                    throw new InvalidDataException("Pin journal duplicato.");
                actual.Add(jar, sha);
            }
            if (actual.Count != snap.Pins.Count || snap.Pins.Any(x =>
                !actual.TryGetValue(x.Jar, out string hash) || hash != x.Sha))
                throw new InvalidDataException("Pin journal differenti dal manifest.");
        }

        private static void CopyAndVerify(Snapshot snap, string destination, bool resume)
        {
            string root = Path.GetDirectoryName(snap.Project);
            EnsureSafe(root, destination);
            foreach (string filename in Payload)
            {
                string target = Path.Combine(destination, filename);
                EnsureSafe(root, target);
                if (File.Exists(Io(target)))
                {
                    if (!resume || Sha(target) != snap.Hashes[filename])
                        throw new IOException("Payload staging gia presente/non valido: " + target);
                }
                else CopyFile(snap.Source, destination, filename, snap.Hashes[filename]);
                if (!resume && filename == Payload[0] && TestCrashArmed(snap.Project))
                    throw new IOException("TEST D: crash simulato DOPO copia journal. " +
                        "Staging intatto, usare Verifica archivio > Riprendi.");
            }
        }
        private static void CopyFile(string from, string to, string filename, string hash)
        {
            string destination = Path.Combine(to, filename);
            if (File.Exists(Io(destination)) || Directory.Exists(Io(destination)))
                throw new IOException("Destinazione archivio esistente: " + destination);
            using (var input = new FileStream(Io(Path.Combine(from, filename)), FileMode.Open,
                FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(Io(destination), FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
            { input.CopyTo(output); output.Flush(true); }
            if (Sha(destination) != hash)
                throw new IOException("SHA-256 dopo copia diverso: " + destination);
        }
        private static void CheckSourceUnchanged(Snapshot snapshot)
        {
            if (Sha(snapshot.Project) != snapshot.ProjectSha)
                throw new IOException(".javaproj modificato durante l'archiviazione.");
            foreach (string filename in Payload)
                if (Sha(Path.Combine(snapshot.Source, filename)) != snapshot.Hashes[filename])
                    throw new IOException("Journal o backup modificati durante l'archiviazione.");
            foreach (var pin in snapshot.Pins)
                if (Sha(pin.Jar) != pin.Sha)
                    throw new IOException("JAR modificato durante l'archiviazione.");
        }
        private static void WriteNewFile(string path, string data)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(data);
            using (var output = new FileStream(Io(path), FileMode.CreateNew,
                FileAccess.Write, FileShare.None))
            { output.Write(bytes, 0, bytes.Length); output.Flush(true); }
        }
        private static T UnderMutex<T>(string projectFile, Func<T> operation)
        {
            string project = ValidateProject(projectFile);
            using (var mutex = new Mutex(false, MutexName(project)))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.Zero); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("Un altro processo JPM modifica il progetto.");
                try { return operation(); }
                finally { mutex.ReleaseMutex(); }
            }
        }
        private static string MutexName(string project)
        {
            using (var sha = SHA256.Create())
                return @"Local\JavaLanguageSupportVS-JPM-S2D33-" +
                    BitConverter.ToString(sha.ComputeHash(
                        Encoding.UTF8.GetBytes(project.ToUpperInvariant()))).Replace("-", "");
        }
        private static bool TestCrashArmed(string project)
        {
            if (Path.GetFileName(project) != "HelloJavaPlainRemoveS2D422B_Crash.javaproj" ||
                Path.GetFileName(Path.GetDirectoryName(project)) !=
                    "JavaProjectSystemPlainJars_RemoveS2D422B_Crash_Test") return false;
            string marker = Path.Combine(Path.GetDirectoryName(project), TestFile);
            return File.Exists(Io(marker)) &&
                File.ReadAllText(Io(marker), Encoding.UTF8).Trim() == TestMarker;
        }
        private static string ValidateProject(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Progetto mancante.");
            string p = Path.GetFullPath(input);
            if (Path.GetExtension(p).ToLowerInvariant() != ".javaproj" || !File.Exists(Io(p)))
                throw new FileNotFoundException("Progetto Plain non disponibile.", p);
            string root = Path.GetDirectoryName(p);
            EnsureSafe(root, p);
            if (JavaPackageManagerInstalledReader.Read(p).Backend != "Plain")
                throw new InvalidOperationException("Archivio disponibile solo per progetti Plain.");
            return p;
        }
        private static string[] Directories(string folder)
        {
            var result = Directory.GetDirectories(Io(folder), "*", SearchOption.TopDirectoryOnly)
                .Select(StripExtended).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (result.Length > MaxArchives) throw new InvalidDataException("Troppi archivi/staging.");
            return result;
        }
        private static void EnsureKnownFiles(string folder, IEnumerable<string> allowed)
        {
            if (Directory.GetDirectories(Io(folder), "*", SearchOption.TopDirectoryOnly).Length != 0)
                throw new InvalidDataException("Sottodirectory non consentite nell'archivio: " + folder);
            var names = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.GetFiles(Io(folder), "*", SearchOption.TopDirectoryOnly))
                if (!names.Contains(Path.GetFileName(StripExtended(path))))
                    throw new InvalidDataException("File sconosciuto nello staging/archivio: " + path);
        }
        private static bool ValidName(string name)
        {
            return name != null && name.Length == 35 &&
                name.StartsWith("tx-", StringComparison.Ordinal) &&
                name.Skip(3).All(c => (c >= '0' && c <= '9') ||
                    (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
        }
        private static bool IsWithin(string root, string path)
        {
            string r = Path.GetFullPath(root).TrimEnd('\\', '/');
            string p = Path.GetFullPath(path);
            return string.Equals(r, p, StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        private static void EnsureSafe(string root, string path)
        {
            if (!IsWithin(root, path)) throw new InvalidDataException("Percorso fuori dalla root.");
            string current = Path.GetFullPath(root).TrimEnd('\\', '/');
            if ((File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Root con junction/symlink.");
            string relative = Path.GetFullPath(path).Substring(current.Length);
            foreach (string part in relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(Io(current)) || Directory.Exists(Io(current))) &&
                    (File.GetAttributes(Io(current)) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Junction/symlink nel percorso: " + current);
            }
        }
        private static string Sha(string file)
        {
            using (var stream = new FileStream(Io(file), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        private static string ShaText(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(
                    new UTF8Encoding(false).GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
        private static bool ValidHash(string hash)
        {
            return hash != null && hash.Length == 64 && hash.All(c =>
                c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
        }
        private static string Io(string input)
        {
            string p = Path.GetFullPath(input);
            if (Path.DirectorySeparatorChar != '\\' || p.StartsWith(@"\\?\", StringComparison.Ordinal))
                return p;
            return p.StartsWith(@"\\", StringComparison.Ordinal) ?
                @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }
        private static string StripExtended(string input)
        {
            if (input.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                return @"\\" + input.Substring(8);
            return input.StartsWith(@"\\?\", StringComparison.Ordinal) ? input.Substring(4) : input;
        }
        private static bool Expected(Exception e)
        {
            return e is InvalidDataException || e is IOException ||
                e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException ||
                e is InvalidOperationException || e is System.Security.SecurityException;
        }
    }
}
