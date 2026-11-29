using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D43C-SCOPED-RETENTION-POLICY-20261129
    // Read-only policy preview. Local project evidence is evaluated separately
    // from unrelated legacy records in the same source checkout. The GLOBAL
    // audit remains fail-closed and NO archival/deletion API is exposed here.
    internal static class JavaPlainOrphanJarRetentionPolicy
    {
        internal const string Version = "JPM-S2D.4.3-C";

        internal sealed class Review
        {
            internal bool LocalComplete;
            internal bool GlobalComplete;
            internal int LocalJournals;
            internal int LocalProblems;
            internal int GlobalProblems;
            internal int KeepForHistory;
            internal int ArchivePreCandidates;
            internal int PinnedUnreferenced;
            internal long PinnedUnreferencedBytes;
            internal string Details;
        }

        // The global reference set is built from ALL .javaproj and .classpath
        // files discovered by the existing A/B audit. A local journal is not
        // called archive-ready if its JARs have uncertain historical needs.
        internal static Review Inspect(string checkout, string selectedProject,
            JavaPlainOrphanJarRetention.Report global,
            IEnumerable<string> globallyReferencedJars)
        {
            if (global == null || globallyReferencedJars == null ||
                string.IsNullOrWhiteSpace(checkout) || string.IsNullOrWhiteSpace(selectedProject))
                throw new InvalidDataException("Policy retention: input incompleto.");
            string root = Path.GetFullPath(checkout);
            string project = Path.GetFullPath(selectedProject);
            string folder = Path.GetDirectoryName(project);
            if (!IsWithin(root, project) ||
                !string.Equals(Path.GetExtension(project), ".javaproj",
                    StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(project))
                throw new InvalidDataException("Progetto policy fuori dal checkout o assente.");
            var referenced = new HashSet<string>(globallyReferencedJars
                .Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

            // An independent project-scoped reinspection prevents malformed
            // S2D.3.3 journals from sibling projects from masking a valid local
            // history. It does NOT override global fail-closed authorization.
            var local = JavaPlainOrphanJarRetention.Inspect(root, new[] { project });
            bool safeLocal = local.Complete && local.Pending == 0;
            var lines = new StringBuilder();
            lines.AppendLine(Version + " | POLICY DI CONSERVAZIONE (SOLA LETTURA)");
            lines.AppendLine("Ambito locale: " + project);
            lines.AppendLine("Retention globale checkout: " +
                (global.Complete ? "COMPLETA" : "INCOMPLETA") +
                "; problemi globali: " + global.Problems.Count + ".");
            lines.AppendLine("Verifica journal del progetto: " +
                (safeLocal ? "COMPLETA" : "INCOMPLETA") +
                "; journal locali: " + local.Journals +
                "; problemi locali: " + local.Problems.Count +
                "; transazioni pendenti: " + local.Pending + ".");
            if (!global.Complete && safeLocal)
                lines.AppendLine("I problemi storici di altri progetti NON invalidano " +
                    "la diagnosi locale; il blocco globale delle eliminazioni resta ATTIVO.");

            int keep = 0, preCandidates = 0, unreferenced = 0;
            long unreferencedBytes = 0;
            var groups = local.Pinned.Values.SelectMany(x => x)
                .GroupBy(x => x.Journal, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var pins = group.ToList();
                // The B2 parser permits missing JARs in some rolled-back
                // transactions. A missing binary can NEVER become archive-ready.
                bool allPresent = true;
                int unreferencedHere = 0;
                long unreferencedHereBytes = 0;
                foreach (var pin in pins)
                {
                    if (!IsWithin(folder, pin.Jar) ||
                        !IsWithin(folder, pin.Journal) ||
                        !string.Equals(Path.GetExtension(pin.Jar), ".jar",
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Pin fuori dal progetto selezionato.");
                    if (!File.Exists(pin.Jar))
                    {
                        allPresent = false;
                        continue;
                    }
                    if (!referenced.Contains(Path.GetFullPath(pin.Jar)))
                    {
                        unreferencedHere++;
                        unreferencedHereBytes += new FileInfo(pin.Jar).Length;
                    }
                }
                unreferenced += unreferencedHere;
                unreferencedBytes += unreferencedHereBytes;
                // A verified, closed journal with all binaries still referenced
                // is a PRE-candidate for future lossless archival only. Never
                // archive here. A safe archive must preserve pin visibility.
                // JPM-S2D43E-ATOMIC-RETIREMENT-20261129: retired journals still pin JARs.
                bool retired = pins.Any(x => IsWithin(
                    Path.Combine(folder, ".java-vs", "plain-resolution-retired"), x.Journal));
                bool historicalKeep = retired || !safeLocal || !allPresent ||
                    unreferencedHere != 0 ||
                    pins.Any(x => x.State != "DONE" && x.State != "ROLLED_BACK");
                string decision;
                if (historicalKeep)
                {
                    keep++;
                    decision = retired ? "ARCHIVIATO_PROTETTO" : "CONSERVARE_JOURNAL";
                }
                else
                {
                    preCandidates++;
                    decision = "PRE_CANDIDATO_ARCHIVIO";
                }
                lines.AppendLine("  [" + decision + "] " + group.Key +
                    " | riferimenti storici: " + pins.Count +
                    "; JAR non referenziati: " + unreferencedHere +
                    "; JAR presenti: " + (allPresent ? "SI" : "NO") + ".");
            }
            // Some broken/pending journals cannot be enumerated as Pin groups:
            // local.Complete stays false, and no pre-candidate is advertised.
            if (!safeLocal)
            {
                preCandidates = 0;
                lines.AppendLine("BLOCCO: journal locali incompleti o pendenti; " +
                    "nessun pre-candidato ad archiviazione utilizzabile.");
                foreach (string problem in local.Problems.Take(8))
                    lines.AppendLine("  ! " + problem);
            }
            lines.AppendLine("Journal da conservare per retention: " + keep + ".");
            lines.AppendLine("Pre-candidati ad ARCHIVIO (solo proposta): " + preCandidates + ".");
            lines.AppendLine("Pin fisici senza riferimento trovato nel checkout: " +
                unreferenced + " (" + unreferencedBytes + " byte).");
            lines.AppendLine("Policy: nessuna scadenza automatica; i JAR di rollback " +
                "restano protetti. Un eventuale archivio futuro dovra conservare " +
                "journal, backup, proposta, pin SHA-256 e consentire nuova ispezione.");
            lines.AppendLine("NESSUNA ARCHIVIAZIONE O ELIMINAZIONE ESEGUITA O AUTORIZZATA.");
            return new Review {
                LocalComplete = safeLocal, GlobalComplete = global.Complete,
                LocalJournals = local.Journals,
                LocalProblems = local.Problems.Count,
                GlobalProblems = global.Problems.Count,
                KeepForHistory = keep, ArchivePreCandidates = preCandidates,
                PinnedUnreferenced = unreferenced,
                PinnedUnreferencedBytes = unreferencedBytes,
                Details = lines.ToString().TrimEnd()
            };
        }

        private static bool IsWithin(string root, string path)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
            string full = Path.GetFullPath(path);
            return string.Equals(fullRoot, full, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(fullRoot + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
        }
    }
}
