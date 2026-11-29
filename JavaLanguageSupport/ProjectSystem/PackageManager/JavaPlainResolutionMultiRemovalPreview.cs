using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2D422A-MULTI-REMOVAL-PREVIEW-20261126
    // Preview only. A multi-removal commit must implement an independent,
    // atomic, recoverable journal; never reuse the S2D.4.2.1 single-JAR journal.
    internal static class JavaPlainResolutionMultiRemovalPreview
    {
        internal const string Version = "JPM-S2D.4.2.2-A";
        internal sealed class Entry
        {
            internal string Jar;
            internal string Coordinate;
            internal string Version;
            internal string Owner;
            internal string OwnerVersion;
            internal string Scope;
            internal string Sha256;
        }
        internal sealed class Report
        {
            internal IList<Entry> Entries;
            internal int CoordinateCount;
            internal int SharedCoordinateCount;
            internal string Details;
        }

        internal static Report Inspect(string projectFile,
            JavaPlainMavenResolutionPlanner.Plan plan,
            JavaPlainResolutionTransactionPreflight.Validation prior,
            JavaPlainResolutionJarStaging.StageResult stage)
        {
            if (plan == null || prior == null || stage == null ||
                plan.ClasspathDiffs == null || stage.Files == null || stage.NothingToStage)
                throw new InvalidOperationException("Eseguire Analizza con Maven, Valida transazione, Prepara JAR.");
            // Exactly one removal is handled by the already-tested S2D.4.2.1 engine.
            if (plan.HasOverride || plan.Unverified != 0 || plan.Added != 0 ||
                plan.Updated != 0 || plan.Removed < 2 ||
                plan.ClasspathDiffs.Count(x => x.Status == "Rimosso") != plan.Removed ||
                plan.ClasspathDiffs.Any(x => x.Status != "Rimosso" && x.Status != "Invariato"))
                throw new NotSupportedException("Anteprima multipla consentita solo per rimozioni pure (almeno 2), senza override o conflitti nel piano.");
            // S2D.3.1 raises one critical review for the whole removal plan,
            // even if several JARs are removed. A second critical issue blocks.
            if (prior.BlockingIssueCount != 1 || prior.ChangedCount != plan.Removed ||
                string.IsNullOrWhiteSpace(stage.SourceFingerprint) ||
                !string.Equals(prior.ManifestFingerprint, stage.SourceFingerprint,
                    StringComparison.Ordinal))
                throw new IOException("Preflight e staging multiplo non coerenti.");

            string project = Path.GetFullPath(projectFile);
            if (Path.GetExtension(project).ToLowerInvariant() != ".javaproj" || !File.Exists(project))
                throw new FileNotFoundException("Progetto .javaproj assente.", project);
            string root = Path.GetDirectoryName(project);
            EnsureNoReparse(root, project);
            if (!string.Equals(JavaPackageManagerInstalledReader.Read(project).Backend,
                    "Plain", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Solo progetti Plain.");
            if (!string.Equals(JavaPlainResolutionTransactionPreflight.CaptureFingerprint(
                    project, CancellationToken.None), stage.SourceFingerprint,
                    StringComparison.Ordinal))
                throw new IOException("Il progetto o i JAR sono cambiati dopo lo staging.");

            VerifyStaging(stage, plan);
            XmlDocument xml = ReadXml(project);
            XmlElement[] refs = xml.DocumentElement.ChildNodes.OfType<XmlElement>()
                .Where(x => x.LocalName == "ItemGroup")
                .SelectMany(x => x.ChildNodes.OfType<XmlElement>())
                .Where(x => x.LocalName == "JavaJarReference").ToArray();
            var recorded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<Entry>();
            int shared = 0;
            foreach (var diff in plan.ClasspathDiffs.Where(x => x.Status == "Rimosso"))
            {
                string[] ga = (diff.Coordinate ?? "").Split(':');
                if (ga.Length != 2 || ga.Any(x => !SafeToken(x)) ||
                    !SafeVersion(diff.InstalledVersion) || diff.ProposedVersion != "—")
                    throw new InvalidDataException("Coordinata Maven/versione di rimozione non univoca: " + diff.Coordinate);
                string[] origin = (diff.RequiredBy ?? "").Split(
                    new[] { " | Maven: " }, StringSplitOptions.None);
                if (origin.Length != 2 || origin[1] != "—" ||
                    !origin[0].StartsWith("Plain: ", StringComparison.Ordinal))
                    throw new InvalidDataException("La provenienza Maven della rimozione non e' vuota/univoca.");
                string rawOwners = origin[0].Substring("Plain: ".Length);
                string[] owners = rawOwners.Split(new[] { ", " }, StringSplitOptions.None);
                if (owners.Length == 0 || owners.Length > 12 ||
                    owners.Distinct(StringComparer.OrdinalIgnoreCase).Count() != owners.Length ||
                    owners.Any(x => x.Split(':').Length != 2 || x.Split(':').Any(t => !SafeToken(t)) ||
                        string.Equals(x, diff.Coordinate, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Proprietari Plain della dipendenza ambigui/troncati.");
                string expectedFile = ga[0] + "." + ga[1] + "-" + diff.InstalledVersion + ".jar";
                string[] scopeTokens = (diff.Scope ?? "").Split(
                    new[] { ", " }, StringSplitOptions.None);
                var expectedScopes = new HashSet<string>(scopeTokens,
                    StringComparer.OrdinalIgnoreCase);
                if (expectedScopes.Count == 0 || scopeTokens.Length != expectedScopes.Count ||
                    expectedScopes.Any(x => !JavaPackageScopes.IsSupported(x)))
                    throw new InvalidDataException("Scope aggregato non verificabile: " + diff.Scope);

                var selected = refs.Where(x =>
                    string.Equals(Path.GetFileName(x.GetAttribute("Include")), expectedFile,
                        StringComparison.OrdinalIgnoreCase) &&
                    owners.Contains(Child(x, JavaPlainPackageManager.ManagedId),
                        StringComparer.OrdinalIgnoreCase)).ToArray();
                // No owner truncation, duplicate references or unmodelled copies.
                if (selected.Length != owners.Length ||
                    refs.Count(x => string.Equals(
                        Path.GetFileName(x.GetAttribute("Include")), expectedFile,
                        StringComparison.OrdinalIgnoreCase)) != selected.Length ||
                    selected.Select(x => Child(x, JavaPlainPackageManager.ManagedId))
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count() != owners.Length)
                    throw new InvalidDataException("JAR transitivo condiviso non univoco fra i proprietari.");
                if (selected.Length > 1) shared++;
                var actualScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (XmlElement item in selected)
                {
                    string owner = Child(item, JavaPlainPackageManager.ManagedId);
                    string version = Child(item, JavaPlainPackageManager.ManagedVersion);
                    string scope = JavaPackageScopes.Normalize(Child(item, JavaPackageScopes.PlainMetadata));
                    string[] ownerId = owner.Split(':');
                    if (!SafeVersion(version) || !JavaPackageScopes.IsSupported(scope))
                        throw new InvalidDataException("Metadati proprietario/versione/scope invalidi.");
                    string jar = ResolveJar(root, item.GetAttribute("Include"));
                    string ownerFolder = Path.GetFullPath(Path.Combine(root,
                        "lib", "java-packages", ownerId[0], ownerId[1], version));
                    if (!string.Equals(Path.GetDirectoryName(jar), ownerFolder,
                            StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(Path.GetFileName(jar), expectedFile,
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("JAR non nella directory gestita del proprietario.");
                    EnsureNoReparse(root, jar);
                    if (!File.Exists(jar)) throw new FileNotFoundException("JAR di rimozione assente.", jar);
                    string rootJar = ownerId[0] + "." + ownerId[1] + "-" + version + ".jar";
                    if (refs.Count(x => !ReferenceEquals(x, item) &&
                        string.Equals(Child(x, JavaPlainPackageManager.ManagedId), owner,
                            StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Child(x, JavaPlainPackageManager.ManagedVersion), version,
                            StringComparison.Ordinal) &&
                        JavaPackageScopes.Normalize(Child(x, JavaPackageScopes.PlainMetadata)) == scope &&
                        string.Equals(Path.GetFileName(x.GetAttribute("Include")), rootJar,
                            StringComparison.OrdinalIgnoreCase)) != 1)
                        throw new InvalidDataException("Radice diretta del proprietario non verificata: " + owner);
                    // A shared binary may have several DISTINCT physical copies,
                    // never multiple references to the same physical path.
                    if (refs.Count(x => string.Equals(
                        ResolveJar(root, x.GetAttribute("Include")), jar,
                            StringComparison.OrdinalIgnoreCase)) != 1 || !recorded.Add(jar))
                        throw new InvalidDataException("Riferimento JAR condiviso/duplicato ambiguo.");
                    actualScopes.Add(scope);
                    results.Add(new Entry { Jar = jar, Coordinate = diff.Coordinate,
                        Version = diff.InstalledVersion, Owner = owner,
                        OwnerVersion = version, Scope = scope, Sha256 = Sha(jar) });
                }
                if (!actualScopes.SetEquals(expectedScopes))
                    throw new InvalidDataException("Scope installati diversi dal piano per " + diff.Coordinate);
                if (stage.Files.Any(x => string.Equals(x.Coordinate, diff.Coordinate,
                        StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("JAR dichiarato rimosso ma ancora presente nello staging Maven.");
            }
            // No writes: the current project, all JARs, manual refs and the
            // stage are read-only; the future atomic commit is not enabled yet.
            string final = JavaPlainResolutionTransactionPreflight.CaptureFingerprint(
                project, CancellationToken.None);
            if (!string.Equals(final, stage.SourceFingerprint, StringComparison.Ordinal))
                throw new IOException("Modifica concorrente rilevata durante l'anteprima.");
            var message = new StringBuilder();
            message.AppendLine(Version + " | ANTEPRIMA RIMOZIONE MULTIPLA (SOLO LETTURA)");
            message.AppendLine("Coordinate Maven da rimuovere: " + plan.Removed);
            message.AppendLine("Riferimenti fisici distinti da scollegare: " + results.Count);
            message.AppendLine("Coordinate possedute da piu radici dirette: " + shared);
            foreach (Entry entry in results.OrderBy(x => x.Coordinate, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Owner, StringComparer.OrdinalIgnoreCase))
                message.AppendLine("- " + entry.Coordinate + ":" + entry.Version +
                    " | proprietario=" + entry.Owner + ":" + entry.OwnerVersion +
                    " [" + entry.Scope + "] | " + Path.GetFileName(entry.Jar) +
                    " | SHA256=" + entry.Sha256);
            message.AppendLine("Ogni proprietario diretto e' stato verificato.");
            message.AppendLine("I JAR ancora richiesti dal grafo Maven non figurano nelle rimozioni.");
            message.AppendLine("NESSUNA MODIFICA: JAR fisici e manuali conservati; .javaproj invariato.");
            message.AppendLine("COMMIT MULTIPLO NON ABILITATO IN FASE A: richiede journal multi-JAR e recovery atomico.");
            return new Report { Entries = results.AsReadOnly(), CoordinateCount = plan.Removed,
                SharedCoordinateCount = shared, Details = message.ToString().TrimEnd() };
        }

        private static void VerifyStaging(JavaPlainResolutionJarStaging.StageResult stage,
            JavaPlainMavenResolutionPlanner.Plan plan)
        {
            if (stage.Files == null || stage.Files.Count != plan.SimulatedJarCount ||
                stage.StagedJarCount != plan.SimulatedJarCount ||
                string.IsNullOrWhiteSpace(stage.StageDirectory))
                throw new IOException("Staging incompleto rispetto al grafo Maven.");
            string root = Path.GetFullPath(stage.StageDirectory);
            string name = Path.GetFileName(root);
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/');
            const string prefix = "java-vsix-s2d32-";
            if (!string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != prefix.Length + 32 ||
                !name.Substring(prefix.Length).All(Uri.IsHexDigit))
                throw new InvalidDataException("Directory TEMP staging inattesa.");
            string jars = Path.Combine(root, "jars");
            EnsureNoReparse(root, jars);
            if (!Directory.Exists(jars) ||
                Directory.GetFiles(jars, "*", SearchOption.TopDirectoryOnly).Length != stage.Files.Count ||
                Directory.GetDirectories(jars, "*", SearchOption.TopDirectoryOnly).Length != 0 ||
                stage.Files.Select(x => x.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != stage.Files.Count)
                throw new InvalidDataException("Staging con JAR inattesi o duplicati.");
            var keep = plan.ClasspathDiffs.Where(x => x.Status == "Invariato")
                .ToDictionary(x => x.Coordinate, x => x.ProposedVersion,
                    StringComparer.OrdinalIgnoreCase);
            if (keep.Count != stage.Files.Count)
                throw new InvalidDataException("Numero dipendenze invariate diverso dallo staging.");
            foreach (var staged in stage.Files)
            {
                string version;
                if (staged == null || string.IsNullOrWhiteSpace(staged.FileName) ||
                    !string.Equals(Path.GetFileName(staged.FileName), staged.FileName,
                        StringComparison.Ordinal) || !staged.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    staged.Size < 1 || !IsSha(staged.Sha256) ||
                    !keep.TryGetValue(staged.Coordinate, out version) ||
                    !string.Equals(version, staged.Version, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Staged JAR estraneo al grafo Maven.");
                string file = Path.Combine(jars, staged.FileName);
                EnsureNoReparse(root, file);
                if (!File.Exists(file) || new FileInfo(file).Length != staged.Size ||
                    Sha(file) != staged.Sha256)
                    throw new IOException("SHA256 staging non valido: " + staged.FileName);
            }
        }

        private static XmlDocument ReadXml(string file)
        {
            var settings = new XmlReaderSettings { XmlResolver = null,
                DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 8 * 1024 * 1024 };
            var doc = new XmlDocument { XmlResolver = null };
            using (var r = XmlReader.Create(file, settings)) doc.Load(r);
            if (doc.DocumentElement == null || doc.DocumentElement.LocalName != "Project")
                throw new InvalidDataException(".javaproj XML inatteso.");
            return doc;
        }
        private static string Child(XmlElement x, string name)
        {
            var item = x.ChildNodes.OfType<XmlElement>().FirstOrDefault(n => n.LocalName == name);
            return item == null ? null : item.InnerText.Trim();
        }
        private static string ResolveJar(string root, string include)
        {
            if (string.IsNullOrWhiteSpace(include) || Path.IsPathRooted(include) ||
                include.IndexOfAny(new[] { '*', '?', '$', '%', '@', '{', '}' }) >= 0 ||
                !include.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("JavaJarReference non letterale.");
            string path = Path.GetFullPath(Path.Combine(root, include));
            if (!path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Percorso JAR esterno al progetto.");
            return path;
        }
        private static void EnsureNoReparse(string root, string full)
        {
            root = Path.GetFullPath(root).TrimEnd('\\', '/');
            full = Path.GetFullPath(full);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Percorso non consentito.");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Root con junction/symlink.");
            string current = root;
            foreach (string part in full.Substring(root.Length).Split(
                new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Junction/symlink non ammesso: " + current);
            }
        }
        private static string Sha(string file)
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }
        private static bool IsSha(string hash)
        {
            return hash != null && hash.Length == 64 && hash.All(c =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }
        private static bool SafeToken(string x)
        {
            return !string.IsNullOrWhiteSpace(x) && x.Length <= 200 &&
                !x.Contains("..") && x[0] != '.' && x[x.Length - 1] != '.' &&
                x.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-');
        }
        private static bool SafeVersion(string x)
        {
            return SafeToken(x) && x.Length <= 120 && x != "—" && !x.Contains("..");
        }
    }
}
