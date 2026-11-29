using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using JavaLanguageSupport.Editor.Navigation;
using Microsoft.VisualStudio.PlatformUI;

namespace JavaLanguageSupport.ProjectSystem.PackageManager
{
    // JPM-S2C-20261124: view and annotate conflict-resolution proposals only.
    // No Maven execution, no mutation of .javaproj/JARs or JDT LS state.
    // All ownership/versions come from S2A's verified archive metadata.
    internal sealed class JavaPlainConflictExplorerControl : UserControl
    {
        private sealed class Choice
        {
            internal JavaPlainVersionConflictGuard.Conflict Value;
            public string Display { get { return Value.Identity + "  (" +
                string.Join(" / ", Value.Versions) + ")"; } }
        }

        private readonly TreeView ownerTree = new TreeView();
        private readonly ListBox conflictList = new ListBox { DisplayMemberPath = "Display" };
        private readonly ComboBox strategyPicker = new ComboBox { MinWidth = 180, Width = 380 };
        private readonly ComboBox targetVersionPicker = new ComboBox { MinWidth = 160, Width = 215 };
        // JPM-S2C2-PREVIEW-TREE-THEME-20261124: TextBlock with bounded width
        // inside a vertical ScrollViewer; the preview must wrap, never crop.
        private readonly TextBlock preview = CreateLabel(
            "Seleziona un conflitto per visualizzare un piano di intervento.");
        // JPM-S2C3-BORDERED-PREVIEW-20261124: keep the independent frame.
        // JPM-S2C4-CONSTRAINED-PREVIEW-20261124: a 135px minimum on a 1* Grid
        // row forced the Border under the footer. Let the row limit the viewport;
        // long text stays inside the frame and is vertically scrollable.
        private readonly ScrollViewer previewScroller = new ScrollViewer {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0)
        };
        private readonly Border previewFrame = new Border {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(105, 105, 105)),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 4, 0, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        private readonly TextBlock summary = CreateLabel("Seleziona un progetto Plain.");
        private readonly TextBlock note = CreateLabel("Solo anteprima. Nessuna modifica automatica.");
        // JPM-S2D1-MAVEN-READONLY-20261124: explicit, non-mutating Maven graph simulation.
        private readonly Button mavenPlanButton = CreateButton("Analizza con Maven");
        // JPM-S2D2-CLASSPATH-DIFF-20261124: compare actual Plain jars with the Maven simulation.
        private readonly Button previewModeButton = CreateButton("Anteprima testuale");
        private readonly Button diffModeButton = CreateButton("Confronto classpath");
        private readonly Button recordComparisonButton = CreateButton("Registra confronto");
        // JPM-S2D31-TRANSACTION-PREFLIGHT-20261125: opt-in validation only; never applies a Maven plan.
        private readonly Button prepareTransactionButton = CreateButton("Valida transazione");
        private CancellationTokenSource prepareCts;
        private bool prepareRunning;
        private JavaPlainResolutionTransactionPreflight.Validation preparedValidation;
        // JPM-S2D32-ISOLATED-JAR-STAGING-20261125: isolated TEMP staging, never a project/classpath commit.
        private readonly Button stageJarsButton = CreateButton("Prepara JAR");
        private CancellationTokenSource stageCts;
        private bool stageRunning;
        private JavaPlainResolutionJarStaging.StageResult stagedJars;
        // JPM-S2D33-ADDITIVE-TRANSACTION-20261125: explicit, opt-in, additive-only disk commit.
        private readonly Button commitButton = CreateButton("Applica aggiunte");
        // JPM-S2D411-UPDATE-READONLY-20261125: update safety preflight; NO mutation is authorized.
        private readonly Button updatePreviewButton = CreateButton("Verifica aggiornamento");
        private bool updatePreviewRunning;
        // JPM-S2D412-UPDATE-TRANSACTION-20261125: update only after verified preview.
        private readonly Button updateCommitButton = CreateButton("Applica aggiornamento");
        private JavaPlainMavenResolutionPlanner.Plan updateVerifiedPlan;
        private JavaPlainResolutionTransactionPreflight.Validation updateVerifiedValidation;
        private JavaPlainResolutionJarStaging.StageResult updateVerifiedStage;
        private string updateVerifiedProject;
        private bool commitRunning;
        // JPM-S2D421-REMOVAL-TRANSACTION-20261126: unlink-only; JAR remains on disk.
        private readonly Button removalPreviewButton = CreateButton("Verifica rimozione");
        private readonly Button removalCommitButton = CreateButton("Applica rimozione");
        private bool removalPreviewRunning;
        private JavaPlainMavenResolutionPlanner.Plan removalVerifiedPlan;
        private JavaPlainResolutionTransactionPreflight.Validation removalVerifiedValidation;
        private JavaPlainResolutionJarStaging.StageResult removalVerifiedStage;
        private string removalVerifiedProject;
        // JPM-S2D35-CRASH-RECOVERY-20261125: automatic read-only detection, opt-in verified recovery.
        private readonly Button crashRecoveryButton = CreateButton("Recupera interrotto");
        // JPM-S2D43A-ORPHAN-UI-20261129
        private readonly Button orphanAuditButton = CreateButton("Analizza JAR orfani");
        private bool orphanAuditRunning;
        // JPM-S2D43D-ARCHIVE-UI-20261129: separate copy-only archive lifecycle.
        private readonly Button archiveJournalButton = CreateButton("Archivia journal");
        private readonly Button archiveVerifyButton = CreateButton("Verifica archivio");
        private bool archiveRunning;
        // JPM-S2D43E-UI-ATOMIC-RETIREMENT-20261129
        private readonly Button retireJournalButton = CreateButton("Sposta journal");
        private readonly Button reactivateJournalButton = CreateButton("Riattiva journal");
        private readonly Button crashScanButton = CreateButton("Verifica recovery");
        private int crashScanRevision;
        private JavaPlainResolutionCrashRecovery.Report crashReport;
        private bool crashRecoveryRunning;
        private readonly ListView classpathDiffList = new ListView();
        private readonly TextBlock classpathDiffSummary = CreateLabel(
            "Esegui Analizza con Maven per generare il confronto.");
        private readonly Border classpathDiffFrame = new Border {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(105, 105, 105)),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 4, 0, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        private JavaPlainMavenResolutionPlanner.Plan lastMavenPlan;
        private CancellationTokenSource mavenPlanCts;
        private bool mavenPlanRunning;
        private readonly Button refreshButton = CreateButton("Aggiorna analisi");
        private readonly Button recordButton = CreateButton("Registra scelta in Output JPM");
        private readonly SemaphoreSlim scanGate = new SemaphoreSlim(1, 1);
        private JavaPlainVersionConflictGuard.Report report;
        private string projectFile;
        private long projectStamp;
        private long projectSize;
        private int generation;
        private string previewText;
        private bool validPlain;
        private bool rejectedCandidate;
        private string candidateOperation;

        private const string Align = "Valuta allineamento delle versioni (manuale)";
        private const string Keep = "Mantieni il classpath attuale";

        internal JavaPlainConflictExplorerControl()
        {
            var root = new Grid { Margin = new Thickness(9, 10, 9, 9) };
            root.SetResourceReference(Panel.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // JPM-S2C4: both variable-height panes receive space and can scroll.
            // Keep the input selectors and footer in Auto rows; neither may overlap.
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 0 });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 0 });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = CreateLabel("Conflitti Plain · dipendenze dirette e transitive");
            heading.FontSize = 15;
            heading.FontWeight = FontWeights.SemiBold;
            root.Children.Add(heading);
            var toolbar = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            refreshButton.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(refreshButton, Dock.Left);
            toolbar.Children.Add(refreshButton);
            mavenPlanButton.Margin = new Thickness(0, 0, 12, 0);
            mavenPlanButton.ToolTip = "Risolvi il grafo completo con Maven in una cartella temporanea. " +
                "Nessun file del progetto viene modificato; eventuali download Maven usano la cache utente.";
            DockPanel.SetDock(mavenPlanButton, Dock.Left);
            toolbar.Children.Add(mavenPlanButton);
            summary.VerticalAlignment = VerticalAlignment.Center;
            toolbar.Children.Add(summary);
            Grid.SetRow(toolbar, 1);
            root.Children.Add(toolbar);

            var lists = new Grid();
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            var left = new DockPanel { Margin = new Thickness(0, 0, 7, 0) };
            var leftTitle = CreateLabel("Albero per dipendenza diretta (proprietario)");
            DockPanel.SetDock(leftTitle, Dock.Top);
            left.Children.Add(leftTitle);
            Theme(ownerTree);
            left.Children.Add(ownerTree);
            lists.Children.Add(left);
            var right = new DockPanel { Margin = new Thickness(7, 0, 0, 0) };
            var rightTitle = CreateLabel("Identita con versioni in conflitto");
            DockPanel.SetDock(rightTitle, Dock.Top);
            right.Children.Add(rightTitle);
            Theme(conflictList);
            right.Children.Add(conflictList);
            Grid.SetColumn(right, 1);
            lists.Children.Add(right);
            Grid.SetRow(lists, 2);
            root.Children.Add(lists);

            // JPM-S2C1-RESPONSIVE-COMBO-20261124: both selectors reuse the
            // established VS dark/light ComboBox style, including popup and
            // selected text. Put labels ABOVE controls to avoid clipping.
            var choices = new WrapPanel { Margin = new Thickness(0, 9, 0, 7) };
            var strategyGroup = new StackPanel { Margin = new Thickness(0, 0, 18, 8) };
            var actionTitle = CreateLabel("Strategia:");
            actionTitle.FontWeight = FontWeights.SemiBold;
            actionTitle.Margin = new Thickness(0, 0, 0, 5);
            strategyGroup.Children.Add(actionTitle);
            strategyPicker.Items.Add(Align);
            strategyPicker.Items.Add(Keep);
            strategyPicker.SelectedIndex = 0;
            JavaPackageManagerControl.ThemeProjectSelector(strategyPicker);
            // Strategies and versions are strings, not objects with DisplayName.
            strategyPicker.ItemTemplate = JavaPackageManagerControl.ListItemTemplate(null);
            strategyPicker.VerticalContentAlignment = VerticalAlignment.Center;
            strategyPicker.ToolTip = "Strategia consultiva: nessuna modifica automatica al progetto.";
            strategyGroup.Children.Add(strategyPicker);
            choices.Children.Add(strategyGroup);

            var versionGroup = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var versionTitle = CreateLabel("Versione da valutare:");
            versionTitle.FontWeight = FontWeights.SemiBold;
            versionTitle.Margin = new Thickness(0, 0, 0, 5);
            versionGroup.Children.Add(versionTitle);
            JavaPackageManagerControl.ThemeProjectSelector(targetVersionPicker);
            targetVersionPicker.ItemTemplate = JavaPackageManagerControl.ListItemTemplate(null);
            targetVersionPicker.VerticalContentAlignment = VerticalAlignment.Center;
            targetVersionPicker.ToolTip = "Versione proposta, non applicata al classpath.";
            versionGroup.Children.Add(targetVersionPicker);
            choices.Children.Add(versionGroup);

            // Each control fits the tool window. At narrow widths the WrapPanel
            // moves the version group below the strategy group instead of
            // shrinking both selectors until their contents are unreadable.
            choices.SizeChanged += (sender, args) =>
            {
                double available = Math.Max(180.0, args.NewSize.Width - 18.0);
                double strategyWidth = Math.Min(380.0, available);
                double versionWidth = Math.Min(215.0, available);
                if (Math.Abs(strategyPicker.Width - strategyWidth) > 0.5)
                    strategyPicker.Width = strategyWidth;
                if (Math.Abs(targetVersionPicker.Width - versionWidth) > 0.5)
                    targetVersionPicker.Width = versionWidth;
            };
            Grid.SetRow(choices, 3);
            root.Children.Add(choices);

            // A ScrollViewer measures TextBlock against the available viewport
            // width, enabling multi-line wrapping and scrolling in short panes.
            preview.TextWrapping = TextWrapping.Wrap;
            preview.TextTrimming = TextTrimming.None;
            preview.SetResourceReference(TextBlock.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            previewScroller.Content = preview;
            previewScroller.Background = Brushes.Transparent;
            previewFrame.Child = previewScroller;
            previewFrame.SetResourceReference(Border.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            // S2D.2 uses two views of the SAME bounded content row. Neither may
            // demand a fixed minimum height or cover the existing footer.
            var resultArea = new Grid();
            resultArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            resultArea.RowDefinitions.Add(new RowDefinition {
                Height = new GridLength(1, GridUnitType.Star), MinHeight = 0 });
            var resultButtons = new WrapPanel { Margin = new Thickness(0, 1, 0, 1) };
            previewModeButton.Margin = new Thickness(0, 0, 8, 0);
            diffModeButton.Margin = new Thickness(0, 0, 8, 0);
            resultButtons.Children.Add(previewModeButton);
            resultButtons.Children.Add(diffModeButton);
            resultButtons.Children.Add(recordComparisonButton);
            prepareTransactionButton.Margin = new Thickness(8, 0, 0, 0);
            prepareTransactionButton.ToolTip =
                "Riesegui Maven, confronta il piano e valida SHA-256 dei JAR. " +
                "Solo preflight: nessuna copia, rimozione, modifica o commit.";
            resultButtons.Children.Add(prepareTransactionButton);
            stageJarsButton.Margin = new Thickness(8, 0, 0, 0);
            stageJarsButton.ToolTip = "Copia i JAR del piano Maven in TEMP e ne verifica SHA-256; " +
                "preserva i JAR manuali. Non modifica il progetto.";
            resultButtons.Children.Add(stageJarsButton);
            commitButton.Margin = new Thickness(8, 0, 0, 0);
            commitButton.ToolTip = "Conferma e applica SOLO le aggiunte da staging verificato. " +
                "Backup .javaproj, rollback e sincronizzazione JDT LS. " +
                "Aggiornamenti e rimozioni NON sono autorizzati.";
            resultButtons.Children.Add(commitButton);
            updatePreviewButton.Margin = new Thickness(8, 0, 0, 0);
            updatePreviewButton.ToolTip = "Anteprima SOLO LETTURA di un aggiornamento " +
                "transitivo: controlla proprietario, scope, JAR precedente e staging SHA-256.";
            resultButtons.Children.Add(updatePreviewButton);
            updateCommitButton.Margin = new Thickness(8, 0, 0, 0);
            updateCommitButton.ToolTip = "Conferma un solo aggiornamento transitivo verificato. " +
                "Commit con backup, journal SHA-256, rollback e crash recovery. " +
                "La vecchia versione del JAR resta intatta.";
            resultButtons.Children.Add(updateCommitButton);
            removalPreviewButton.Margin = new Thickness(8, 0, 0, 0);
            removalPreviewButton.ToolTip = "Verifica rimozione con SHA-256: 1 riferimento con S2D421 oppure 2+ coordinate con transazione S2D422B.";
            resultButtons.Children.Add(removalPreviewButton);
            removalCommitButton.Margin = new Thickness(8, 0, 0, 0);
            removalCommitButton.ToolTip = "Conferma e rimuove SOLO i riferimenti dal .javaproj; " +
                "il JAR rimane sul disco e il Crash Recovery puo ripristinare il riferimento.";
            resultButtons.Children.Add(removalCommitButton);
            crashRecoveryButton.Margin = new Thickness(8, 0, 0, 0);
            crashRecoveryButton.ToolTip = "Rileva automaticamente commit interrotti. " +
                "Ripristino solo dopo conferma e verifiche SHA-256; nessun overwrite di modifiche esterne.";
            crashScanButton.Margin = new Thickness(8, 0, 0, 0);
            crashScanButton.ToolTip = "Rileggi il journal JPM del progetto Plain, anche se " +
                "il .javaproj non e cambiato. Nessuna modifica su disco.";
            resultButtons.Children.Add(crashScanButton);
            resultButtons.Children.Add(crashRecoveryButton);
            orphanAuditButton.Margin = new Thickness(8, 0, 0, 0);
            orphanAuditButton.ToolTip = "Inventario SOLA LETTURA: file JAR fisici in lib/java-packages, " +
                "riferimenti .javaproj e .classpath nel checkout. Non cancella nulla.";
            resultButtons.Children.Add(orphanAuditButton);
            archiveJournalButton.Margin = new Thickness(8, 0, 0, 0);
            archiveJournalButton.ToolTip = "Copia verificata (SHA-256) di un journal chiuso: " +
                "manifest e backup in archivio isolato. Non sposta originali o JAR.";
            archiveVerifyButton.Margin = new Thickness(8, 0, 0, 0);
            archiveVerifyButton.ToolTip = "Verifica gli archivi. Riprende uno staging o " +
                "ripristina un journal mancante SOLO dopo conferma esplicita.";
            resultButtons.Children.Add(archiveJournalButton);
            resultButtons.Children.Add(archiveVerifyButton);
            retireJournalButton.Margin = new Thickness(8, 0, 0, 0);
            retireJournalButton.ToolTip = "Solo journal gia archiviati con D: sposta la directory " +
                "chiusa nell'area di retention con rename atomico. Nessun JAR eliminato.";
            reactivateJournalButton.Margin = new Thickness(8, 0, 0, 0);
            reactivateJournalButton.ToolTip = "Riporta un journal ritirato nell'area attiva con " +
                "verifiche SHA-256 e nessuna sovrascrittura.";
            resultButtons.Children.Add(retireJournalButton);
            resultButtons.Children.Add(reactivateJournalButton);
            resultArea.Children.Add(resultButtons);
            Grid.SetRow(previewFrame, 1);
            resultArea.Children.Add(previewFrame);

            classpathDiffFrame.SetResourceReference(Border.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            var diffGrid = new Grid();
            diffGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            diffGrid.RowDefinitions.Add(new RowDefinition {
                Height = new GridLength(1, GridUnitType.Star), MinHeight = 0 });
            classpathDiffSummary.Margin = new Thickness(0, 0, 0, 5);
            diffGrid.Children.Add(classpathDiffSummary);
            Theme(classpathDiffList);
            // JPM-S2D21-CLASSPATH-THEME-20261125: never use the native pale selection background
            // together with VS dark-theme white text. Render rows ourselves.
            var rowStyle = DiffRowStyle();
            classpathDiffList.ItemContainerStyle = rowStyle;
            ScrollViewer.SetHorizontalScrollBarVisibility(classpathDiffList,
                ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(classpathDiffList,
                ScrollBarVisibility.Auto);
            VirtualizingPanel.SetIsVirtualizing(classpathDiffList, true);
            VirtualizingPanel.SetVirtualizationMode(classpathDiffList, VirtualizationMode.Recycling);
            var columns = new GridView();
            // Style the trailing/padding header too: otherwise the OS draws a
            // WHITE rectangle after the last column in Visual Studio dark mode.
            columns.ColumnHeaderContainerStyle = DiffHeaderStyle();
            classpathDiffList.Resources[typeof(GridViewColumnHeader)] = DiffHeaderStyle();
            columns.Columns.Add(DiffColumn("Stato", "StatusLabel", 110));
            columns.Columns.Add(DiffColumn("Dipendenza", "Coordinate", 215));
            columns.Columns.Add(DiffColumn("Versione Plain", "InstalledVersion", 155));
            columns.Columns.Add(DiffColumn("Proposta Maven", "ProposedVersion", 155));
            columns.Columns.Add(DiffColumn("Scope Plain", "Scope", 105));
            columns.Columns.Add(DiffColumn("Richiesta da (Plain / Maven)", "RequiredBy", 385));
            classpathDiffList.View = columns;
            classpathDiffList.ToolTip = "Confronto in sola lettura. Scorrere in orizzontale per le colonne aggiuntive.";
            Grid.SetRow(classpathDiffList, 1);
            diffGrid.Children.Add(classpathDiffList);
            classpathDiffFrame.Child = diffGrid;
            Grid.SetRow(classpathDiffFrame, 1);
            resultArea.Children.Add(classpathDiffFrame);
            Grid.SetRow(resultArea, 4);
            root.Children.Add(resultArea);

            var bottom = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(recordButton, Dock.Right);
            bottom.Children.Add(recordButton);
            note.VerticalAlignment = VerticalAlignment.Center;
            bottom.Children.Add(note);
            Grid.SetRow(bottom, 5);
            root.Children.Add(bottom);
            Content = root;

            refreshButton.Click += (s, e) => Reload();
            mavenPlanButton.Click += (s, e) => { _ = RunMavenPlanAsync(); };
            previewModeButton.Click += (s, e) => ShowClasspathComparison(false);
            diffModeButton.Click += (s, e) => ShowClasspathComparison(true);
            recordComparisonButton.Click += (s, e) => RecordClasspathComparison();
            prepareTransactionButton.Click += (s, e) => { _ = PrepareTransactionAsync(); };
            stageJarsButton.Click += (s, e) => { _ = StageJarsAsync(); };
            commitButton.Click += (s, e) => { _ = CommitAdditionsAsync(); };
            updatePreviewButton.Click += (s, e) => { _ = VerifyUpdatePreviewAsync(); };
            updateCommitButton.Click += (s, e) => { _ = CommitUpdateAsync(); };
            removalPreviewButton.Click += (s, e) => { _ = VerifyRemovalPreviewAsync(); };
            removalCommitButton.Click += (s, e) => { _ = CommitRemovalAsync(); };
            orphanAuditButton.Click += (s, e) => { _ = RunOrphanAuditAsync(); };
            archiveJournalButton.Click += (s, e) => { _ = RunArchiveJournalAsync(); };
            archiveVerifyButton.Click += (s, e) => { _ = RunArchiveVerifyAsync(); };
            retireJournalButton.Click += (s, e) => { _ = RunJournalRetirementAsync(false); };
            reactivateJournalButton.Click += (s, e) => { _ = RunJournalRetirementAsync(true); };
            crashRecoveryButton.Click += (s, e) => { _ = RecoverCrashAsync(); };
            crashScanButton.Click += (s, e) => {
                if (validPlain && !string.IsNullOrWhiteSpace(projectFile))
                    _ = ScanCrashRecoveryAsync(projectFile, Volatile.Read(ref generation), true);
            };
            ShowClasspathComparison(false);
            // JPM-S2D22-TAB-PERSISTENCE-20261125: Maven state survives TabControl Unloaded.
            // Switching tabs is not a project change; the WPF content presenter
            // can unload this control while it remains part of the tool window.
            // SetProject/Reload/ConflictChanged still invalidate stale plans.
            conflictList.SelectionChanged += (s, e) => ConflictChanged();
            strategyPicker.SelectionChanged += (s, e) => UpdatePreview();
            targetVersionPicker.SelectionChanged += (s, e) => UpdatePreview();
            recordButton.Click += (s, e) => RecordChoice();
            RefreshActions();
        }

        private static TextBlock CreateLabel(string value)
        {
            var label = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
            label.SetResourceReference(TextBlock.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            return label;
        }

        private static Button CreateButton(string caption)
        {
            var button = new Button { Content = caption, Padding = new Thickness(10, 5, 10, 5),
                MinHeight = 27, Margin = new Thickness(0, 0, 0, 0) };
            JavaNavigationWindowStyle.ThemeNavigationActionButton(button);
            return button;
        }

        private static void Theme(Control item)
        {
            item.SetResourceReference(Control.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            item.SetResourceReference(Control.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            item.SetResourceReference(Control.BorderBrushProperty,
                EnvironmentColors.ToolWindowBorderBrushKey);
        }

        // JPM-S2C2: use an explicit header template because the default
        // TreeViewItem template may use black OS foreground in the VS dark theme.
        // Default text inherits the Visual Studio theme brush; a selected header
        // uses blue + white to remain legible in BOTH light and dark themes.
        private static readonly DataTemplate ThemedTreeHeader = MakeTreeHeaderTemplate();

        private static DataTemplate MakeTreeHeaderTemplate()
        {
            var chrome = new FrameworkElementFactory(typeof(Border));
            chrome.Name = "JpmS2C2TreeHeaderChrome";
            chrome.SetValue(Border.PaddingProperty, new Thickness(3, 1, 3, 1));
            var caption = new FrameworkElementFactory(typeof(TextBlock));
            caption.Name = "JpmS2C2TreeHeaderText";
            caption.SetBinding(TextBlock.TextProperty,
                new System.Windows.Data.Binding());
            caption.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            chrome.AppendChild(caption);
            var template = new DataTemplate { VisualTree = chrome };
            var selected = new DataTrigger {
                Binding = new System.Windows.Data.Binding("IsSelected") {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor,
                        typeof(TreeViewItem), 1)
                },
                Value = true
            };
            selected.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromRgb(0, 122, 204)),
                "JpmS2C2TreeHeaderChrome"));
            selected.Setters.Add(new Setter(TextBlock.ForegroundProperty,
                Brushes.White, "JpmS2C2TreeHeaderText"));
            template.Triggers.Add(selected);
            return template;
        }

        private static TreeViewItem ThemedTreeItem(string caption)
        {
            var item = new TreeViewItem { Header = caption,
                HeaderTemplate = ThemedTreeHeader };
            item.SetResourceReference(Control.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            item.SetResourceReference(Control.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            return item;
        }

        internal void SetProject(string selected, bool isPlain)
        {
            // JPM-S2D22-TAB-PERSISTENCE-20261125: reselecting the same project must not
            // discard a completed diff or cancel a still-running Maven resolution.
            // A changed .javaproj, different backend or a rejected candidate DO
            // require a new audit. Explicit Reload/changes remain authoritative.
            bool requestedPlain = isPlain && !string.IsNullOrWhiteSpace(selected);
            bool sameProject = string.Equals(projectFile, selected,
                StringComparison.OrdinalIgnoreCase);
            if (!rejectedCandidate && sameProject && validPlain == requestedPlain)
            {
                if (!requestedPlain) return;
                var current = new FileInfo(selected);
                if (current.Exists && (report == null ||
                    (current.LastWriteTimeUtc.Ticks == projectStamp &&
                     current.Length == projectSize)))
                {
                    // reload cache non aggiornato: JARS_COPIED changes only journal/JAR.
                    _ = ScanCrashRecoveryAsync(selected, Volatile.Read(ref generation));
                    return;
                }
            }
            CancelMavenPlan();
            Interlocked.Increment(ref generation);
            projectFile = selected;
            Interlocked.Increment(ref crashScanRevision);
            crashReport = null; // Never display a previous project's recovery state.
            validPlain = isPlain && !string.IsNullOrWhiteSpace(selected);
            rejectedCandidate = false;
            candidateOperation = null;
            report = null;
            ownerTree.Items.Clear();
            conflictList.ItemsSource = null;
            targetVersionPicker.ItemsSource = null;
            previewText = null;
            preview.Text = "Seleziona un conflitto per visualizzare un piano di intervento.";
            summary.Text = validPlain ? "Conflitti Plain: analisi non ancora eseguita." :
                "Seleziona un progetto Plain.";
            note.Text = "Solo anteprima. Nessuna modifica automatica.";
            RefreshActions();
            if (validPlain) Reload();
        }

        // A candidate rejected by S2A is NOT in the installed classpath.
        // Present its structured snapshot separately until a new audit/commit.
        internal void ShowRejectedCandidate(string selected,
            JavaPlainVersionConflictGuard.Report candidate, string operation)
        {
            CancelMavenPlan();
            if (!validPlain || candidate == null ||
                !string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase)) return;
            Interlocked.Increment(ref generation);
            rejectedCandidate = true;
            candidateOperation = operation;
            report = candidate;
            var info = new FileInfo(selected);
            projectStamp = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
            projectSize = info.Exists ? info.Length : 0;
            ownerTree.Items.Clear();
            conflictList.ItemsSource = null;
            targetVersionPicker.ItemsSource = null;
            previewText = null;
            Populate();
        }

        internal void Reload()
        {
            CancelMavenPlan();
            int stamp = Interlocked.Increment(ref generation);
            Interlocked.Increment(ref crashScanRevision);
            crashReport = null;
            rejectedCandidate = false;
            candidateOperation = null;
            if (!validPlain || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            crashReport = null;
            _ = ScanCrashRecoveryAsync(selected, stamp);
            report = null;
            conflictList.ItemsSource = null;
            ownerTree.Items.Clear();
            previewText = null;
            preview.Text = "Analisi in corso...";
            summary.Text = "Analisi conflitti e proprietari Plain in corso...";
            RefreshActions();
            _ = ReloadAsync(selected, stamp);
        }

        private async Task ReloadAsync(string selected, int stamp)
        {
            await scanGate.WaitAsync();
            try
            {
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                var fresh = await Task.Run(() => JavaPlainVersionConflictGuard.Audit(selected));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                var info = new FileInfo(selected);
                projectStamp = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
                projectSize = info.Exists ? info.Length : 0;
                report = fresh;
                Populate();
            }
            catch (Exception ex)
            {
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    report = null;
                    summary.Text = "Analisi non riuscita. Dettagli in Output JPM.";
                    preview.Text = "Impossibile leggere le dipendenze del progetto.";
                    try { JavaJpmProjectLogger.Error(selected, "JPM S2C", ex); }
                    catch (Exception) { /* Logging opzionale. */ }
                }
            }
            finally
            {
                RefreshActions();
                scanGate.Release();
            }
        }

        private void Populate()
        {
            if (report == null) return;
            var conflicts = report.Conflicts ?? new List<JavaPlainVersionConflictGuard.Conflict>();
            var libraries = report.Libraries ?? new List<JavaPlainVersionConflictGuard.Library>();
            var conflicting = new HashSet<string>(conflicts.Select(c => c.Identity),
                StringComparer.OrdinalIgnoreCase);
            foreach (var owner in libraries.GroupBy(x => x.Owner,
                StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Key,
                    StringComparer.OrdinalIgnoreCase))
            {
                var root = ThemedTreeItem(owner.Key + " · " + owner.Count() + " JAR");
                var own = owner.Where(x => IsDirectJar(owner.Key, x)).OrderBy(x => x.Name,
                    StringComparer.OrdinalIgnoreCase).ToArray();
                var transitive = owner.Where(x => !IsDirectJar(owner.Key, x)).OrderBy(x => x.Name,
                    StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var library in own) root.Items.Add(JarNode(library, conflicting, "diretta"));
                if (transitive.Length != 0)
                {
                    var subgroup = ThemedTreeItem("Dipendenze transitive (" +
                        transitive.Length + ")");
                    foreach (var library in transitive)
                        subgroup.Items.Add(JarNode(library, conflicting, "transitiva"));
                    root.Items.Add(subgroup);
                }
                ownerTree.Items.Add(root);
            }
            conflictList.ItemsSource = conflicts.OrderBy(x => x.Identity,
                StringComparer.OrdinalIgnoreCase).Select(x => new Choice { Value = x }).ToList();
            summary.Text = (rejectedCandidate ? "⚠ Candidato rifiutato (" + candidateOperation + "): " : "") +
                "Conflitti: " + report.ConflictCount + "; JAR non verificabili: " +
                report.UnverifiedCount + "; riferimenti gestiti: " + libraries.Count + ".";
            note.Text = rejectedCandidate ?
                "Albero della risoluzione PROPOSTA, NON installata; classpath invariato." :
                "I JAR non verificabili o esterni non sono rappresentati nell'albero.";
            preview.Text = conflicts.Count == 0 ?
                "Nessun conflitto rilevato. Albero derivato dai JAR Plain gestiti; " +
                "non ricostruisce il grafo Maven interno dei pacchetti." :
                "Seleziona un conflitto a destra e la versione da valutare.";
            previewScroller.ScrollToTop();
            RefreshActions();
        }

        private static bool IsDirectJar(string owner, JavaPlainVersionConflictGuard.Library library)
        {
            string directOwner = owner ?? "";
            const string candidateTag = " (nuova risoluzione)";
            if (directOwner.EndsWith(candidateTag, StringComparison.Ordinal))
                directOwner = directOwner.Substring(0, directOwner.Length - candidateTag.Length);
            string[] parts = directOwner.Split(':');
            return parts.Length == 2 && string.Equals(library.Identity,
                parts[0] + "." + parts[1], StringComparison.OrdinalIgnoreCase);
        }

        private static TreeViewItem JarNode(JavaPlainVersionConflictGuard.Library value,
            HashSet<string> conflicting, string classification)
        {
            string prefix = conflicting.Contains(value.Identity) ? "⚠ " : "";
            var node = ThemedTreeItem(prefix + value.Identity + ":" + value.Version +
                " [" + value.Scope + "] · " + classification);
            node.ToolTip = value.Name;
            return node;
        }

        private void ConflictChanged()
        {
            var choice = conflictList.SelectedItem as Choice;
            targetVersionPicker.ItemsSource = choice == null ? null : choice.Value.Versions;
            targetVersionPicker.SelectedIndex = -1;
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            CancelMavenPlan();
            var choice = conflictList.SelectedItem as Choice;
            bool keep = string.Equals(strategyPicker.SelectedItem as string, Keep, StringComparison.Ordinal);
            targetVersionPicker.IsEnabled = choice != null && !keep;
            if (choice == null)
            {
                previewText = null;
                if (report != null && report.ConflictCount != 0)
                    preview.Text = "Seleziona un conflitto.";
                RefreshActions();
                return;
            }
            string target = targetVersionPicker.SelectedItem as string;
            var conflict = choice.Value;
            var output = new StringBuilder();
            output.AppendLine("ANTEPRIMA S2C — SOLO SIMULAZIONE, NESSUNA MODIFICA");
            output.AppendLine(rejectedCandidate ?
                "Fonte: candidato RIFIUTATO da S2A (non installato)." :
                "Fonte: classpath Plain installato al momento dell'analisi.");
            output.AppendLine("Identita: " + conflict.Identity);
            output.AppendLine("Versioni riscontrate: " + string.Join(", ", conflict.Versions));
            output.AppendLine("Radici dirette che includono la libreria:");
            foreach (var group in conflict.Libraries.GroupBy(x => x.Owner,
                StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Key,
                    StringComparer.OrdinalIgnoreCase))
                output.AppendLine("  " + group.Key + ": " + string.Join(", ", group.Select(x =>
                    x.Version + " [" + x.Scope + "]").Distinct(StringComparer.OrdinalIgnoreCase)));
            output.AppendLine();
            if (keep)
            {
                output.AppendLine("Scelta: non intervenire sul classpath.");
                output.AppendLine("Nessun file sara modificato.");
                previewText = output.ToString().TrimEnd();
            }
            else if (string.IsNullOrWhiteSpace(target))
            {
                output.AppendLine("Seleziona una versione di destinazione per valutare l'allineamento.");
                previewText = null;
            }
            else
            {
                output.AppendLine("Ipotesi: valutare l'allineamento a " + target + ".");
                foreach (var group in conflict.Libraries.Where(x =>
                    !string.Equals(x.Version, target, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(x => x.Owner, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                {
                    output.AppendLine("  DA RIVALUTARE " + group.Key + ": " +
                        string.Join(", ", group.Select(x => x.Version).Distinct(
                            StringComparer.OrdinalIgnoreCase)) + " -> " + target);
                }
                output.AppendLine();
                output.AppendLine("La compatibilita non e verificata; occorre scegliere versioni " +
                    "compatibili delle dipendenze dirette e rieseguire la risoluzione Maven.");
                output.AppendLine("NON cancellare JAR manualmente e NON modificare .classpath.");
                output.AppendLine("Nessun file sara modificato da questa anteprima.");
                previewText = output.ToString().TrimEnd();
            }
            preview.Text = output.ToString().TrimEnd();
            previewScroller.ScrollToTop();
            RefreshActions();
        }

        private void RefreshActions()
        {
            refreshButton.IsEnabled = validPlain && !commitRunning;
            mavenPlanButton.IsEnabled = validPlain && report != null &&
                !commitRunning &&
                !rejectedCandidate && !mavenPlanRunning && !prepareRunning && !stageRunning;
            recordButton.IsEnabled = validPlain && !commitRunning && report != null &&
                conflictList.SelectedItem is Choice && !string.IsNullOrEmpty(previewText);
            recordComparisonButton.IsEnabled = validPlain && !rejectedCandidate &&
                !mavenPlanRunning && !prepareRunning && !stageRunning && !commitRunning && lastMavenPlan != null;
            prepareTransactionButton.IsEnabled = validPlain && !rejectedCandidate &&
                !mavenPlanRunning && !prepareRunning && !stageRunning && !commitRunning && lastMavenPlan != null;
            stageJarsButton.IsEnabled = validPlain && !rejectedCandidate &&
                !mavenPlanRunning && !prepareRunning && !stageRunning && !commitRunning &&
                lastMavenPlan != null && preparedValidation != null;
            commitButton.IsEnabled = validPlain && !rejectedCandidate && !commitRunning &&
                !mavenPlanRunning && !prepareRunning && !stageRunning &&
                lastMavenPlan != null && preparedValidation != null && stagedJars != null &&
                !stagedJars.NothingToStage && lastMavenPlan.Added > 0 &&
                lastMavenPlan.Updated == 0 && lastMavenPlan.Removed == 0 &&
                !lastMavenPlan.HasOverride;

            updatePreviewButton.IsEnabled = validPlain && !rejectedCandidate &&
                !updatePreviewRunning && !commitRunning && !mavenPlanRunning &&
                !prepareRunning && !stageRunning &&
                lastMavenPlan != null && preparedValidation != null && stagedJars != null &&
                !stagedJars.NothingToStage && lastMavenPlan.Updated == 1 &&
                lastMavenPlan.Added == 0 && lastMavenPlan.Removed == 0 &&
                lastMavenPlan.Unverified == 0 && !lastMavenPlan.HasOverride &&
                (crashReport == null || crashReport.PendingCount == 0);
            // JPM-S2D412-UPDATE-TRANSACTION-20261125: require a successful
            // preview of the SAME plan, preflight and stage, not a stale UI state.
            updateCommitButton.IsEnabled = updatePreviewButton.IsEnabled &&
                ReferenceEquals(updateVerifiedPlan, lastMavenPlan) &&
                ReferenceEquals(updateVerifiedValidation, preparedValidation) &&
                ReferenceEquals(updateVerifiedStage, stagedJars) &&
                string.Equals(updateVerifiedProject, projectFile,
                    StringComparison.OrdinalIgnoreCase) &&
                updateVerifiedPlan != null &&
                (crashReport == null || crashReport.PendingCount == 0) &&
                !crashRecoveryRunning;
            // JPM-S2D421-REMOVAL-TRANSACTION-20261126: plan and staging must be identical.
            removalPreviewButton.IsEnabled = validPlain && !rejectedCandidate &&
                !removalPreviewRunning && !commitRunning && !mavenPlanRunning &&
                !prepareRunning && !stageRunning &&
                lastMavenPlan != null && preparedValidation != null && stagedJars != null &&
                !stagedJars.NothingToStage && lastMavenPlan.Removed >= 1 &&
                lastMavenPlan.Added == 0 && lastMavenPlan.Updated == 0 &&
                lastMavenPlan.Unverified == 0 && !lastMavenPlan.HasOverride &&
                !crashRecoveryRunning && (crashReport == null || crashReport.PendingCount == 0);
            // JPM-S2D422A-MULTI-REMOVAL-COMMIT-OFF-20261126:
            // Never enable the S2D.4.2.1 single-JAR journal for 2+ removals.
            // JPM-S2D422B-MULTI-REMOVAL-COMMIT-GATE-20261129
            // Single removal keeps S2D421, >=2 uses the separate B engine.
            removalCommitButton.IsEnabled = removalPreviewButton.IsEnabled &&
                lastMavenPlan.Removed >= 1 &&
                ReferenceEquals(removalVerifiedPlan, lastMavenPlan) &&
                ReferenceEquals(removalVerifiedValidation, preparedValidation) &&
                ReferenceEquals(removalVerifiedStage, stagedJars) &&
                string.Equals(removalVerifiedProject, projectFile,
                    StringComparison.OrdinalIgnoreCase) && removalVerifiedPlan != null;
            bool requiresRecovery = crashReport != null && crashReport.PendingCount != 0;
            if (requiresRecovery || crashRecoveryRunning)
            {
                mavenPlanButton.IsEnabled = false;
                recordComparisonButton.IsEnabled = false;
                prepareTransactionButton.IsEnabled = false;
                stageJarsButton.IsEnabled = false;
                commitButton.IsEnabled = false;
            }
            crashRecoveryButton.IsEnabled = validPlain && requiresRecovery &&
                !crashRecoveryRunning && !commitRunning &&
                !mavenPlanRunning && !prepareRunning && !stageRunning;
            orphanAuditButton.IsEnabled = validPlain && !orphanAuditRunning &&
                !commitRunning && !mavenPlanRunning && !prepareRunning && !stageRunning &&
                !crashRecoveryRunning;
            archiveJournalButton.IsEnabled = validPlain && !archiveRunning &&
                !orphanAuditRunning && !commitRunning && !mavenPlanRunning &&
                !prepareRunning && !stageRunning && !crashRecoveryRunning &&
                (crashReport == null || crashReport.PendingCount == 0);
            archiveVerifyButton.IsEnabled = validPlain && !archiveRunning &&
                !orphanAuditRunning && !commitRunning && !mavenPlanRunning &&
                !prepareRunning && !stageRunning && !crashRecoveryRunning;
            retireJournalButton.IsEnabled = archiveVerifyButton.IsEnabled &&
                (crashReport == null || crashReport.PendingCount == 0);
            reactivateJournalButton.IsEnabled = archiveVerifyButton.IsEnabled &&
                (crashReport == null || crashReport.PendingCount == 0);
            crashScanButton.IsEnabled = validPlain && !crashRecoveryRunning &&
                !commitRunning && !mavenPlanRunning && !prepareRunning && !stageRunning;
            if (archiveRunning)
            {
                // Archive has the same project mutex as JPM transaction writers.
                // Disable competing actions in this WPF window while it runs.
                foreach (Button control in new[] { refreshButton, mavenPlanButton,
                    recordButton, recordComparisonButton, prepareTransactionButton,
                    stageJarsButton, commitButton, updatePreviewButton,
                    updateCommitButton, removalPreviewButton, removalCommitButton,
                    crashRecoveryButton, crashScanButton, orphanAuditButton,
                    archiveJournalButton, archiveVerifyButton,
                    retireJournalButton, reactivateJournalButton })
                    control.IsEnabled = false;
            }
        }

        // JPM-S2D43A-ORPHAN-READONLY-20261129: no filesystem mutation in audit.
        private async Task RunOrphanAuditAsync()
        {
            if (!orphanAuditButton.IsEnabled || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            orphanAuditRunning = true;
            note.Text = "Analisi JAR orfani: controllo riferimenti nel checkout (sola lettura)...";
            RefreshActions();
            try
            {
                var result = await Task.Run(() => JavaPlainOrphanJarAudit.Inspect(selected));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                ShowClasspathComparison(false);
                preview.Text = result.Details;
                previewScroller.ScrollToTop();
                note.Text = result.Complete ?
                    "Inventario completato: " + result.PotentialOrphans +
                    " JAR potenzialmente orfani. Nessuna eliminazione consentita." :
                    "Inventario incompleto: presenza di riferimenti incerti; nessuna eliminazione consentita.";
                if (result.Complete)
                    JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarAudit.Version, result.Details);
                else
                    JavaJpmProjectLogger.Warning(selected, JavaPlainOrphanJarAudit.Version, result.Details);
            }
            catch (Exception ex)
            {
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    note.Text = "Inventario non riuscito; nessuna modifica. Vedere Output JPM.";
                    JavaJpmProjectLogger.Error(selected, JavaPlainOrphanJarAudit.Version, ex);
                }
            }
            finally { orphanAuditRunning = false; RefreshActions(); }
        }

        // JPM-S2D43D-ARCHIVE-UI-20261129: two-step confirmation, no implicit writes.
        private async Task RunArchiveJournalAsync()
        {
            if (!archiveJournalButton.IsEnabled || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            archiveRunning = true;
            note.Text = "Controllo journal archiviabili (SHA-256)...";
            RefreshActions();
            try
            {
                var proposal = await Task.Run(() => JavaPlainOrphanJarArchive.InspectCandidate(selected));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                preview.Text = proposal.Details;
                ShowClasspathComparison(false);
                previewScroller.ScrollToTop();
                if (!proposal.Candidate)
                {
                    JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, proposal.Details);
                    note.Text = "Nessuna nuova archiviazione necessaria; originali invariati.";
                    return;
                }
                if (MessageBox.Show(proposal.Details +
                    "\n\nConfermi la creazione della COPIA archivio verificata? " +
                    "Originali e JAR rimarranno intatti.",
                    "JPM - Archiviazione non distruttiva", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                var result = await JavaPlainOrphanJarArchive.ArchiveAsync(
                    selected, proposal.TxName, proposal.ManifestSha);
                JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, result.Details);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    preview.Text = result.Details;
                    note.Text = "Archivio SHA-256 completato. Journal attivo e JAR preservati.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, JavaPlainOrphanJarArchive.Version, ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                    note.Text = "Archiviazione non completata: verificare staging in Output JPM.";
            }
            finally { archiveRunning = false; RefreshActions(); }
        }

        private async Task RunArchiveVerifyAsync()
        {
            if (!archiveVerifyButton.IsEnabled || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            archiveRunning = true;
            RefreshActions();
            try
            {
                var state = await Task.Run(() => JavaPlainOrphanJarArchive.InspectArchives(selected));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                ShowClasspathComparison(false);
                preview.Text = state.Details;
                previewScroller.ScrollToTop();
                if (state.Complete)
                    JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, state.Details);
                else
                    JavaJpmProjectLogger.Warning(selected, JavaPlainOrphanJarArchive.Version, state.Details);
                if (state.RestorePending == 1 && state.RestorePendingDirectory != null)
                {
                    if (MessageBox.Show("Ripristino interrotto: " + state.RestorePendingDirectory +
                        "Riprendere solo dopo la verifica delle copie SHA-256?",
                        "JPM - Recupero del ripristino", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    {
                        if (stamp != Volatile.Read(ref generation) ||
                            !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                        var recovered = await JavaPlainOrphanJarArchive.ResumeRestoreAsync(selected);
                        JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, recovered.Details);
                        preview.Text = recovered.Details;
                        note.Text = "Ripristino completato senza sovrascritture.";
                    }
                }
                else if (state.Pending == 1 && state.PendingDirectory != null)
                {
                    if (MessageBox.Show("Archiviazione interrotta: " + state.PendingDirectory +
                        "\n\nRiprendere solo dopo nuova verifica SHA-256 della sorgente?",
                        "JPM - Recupero archivio", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    {
                        if (stamp != Volatile.Read(ref generation) ||
                            !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                        var done = await JavaPlainOrphanJarArchive.ResumeAsync(selected);
                        JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, done.Details);
                        preview.Text = done.Details;
                        note.Text = "Recupero archivio completato; file originali invariati.";
                    }
                }
                else if (state.Complete && state.Restorable == 1 &&
                    state.RestorableDirectory != null)
                {
                    if (MessageBox.Show("Journal originale ASSENTE. Copia archivio verificata:\n" +
                        state.RestorableDirectory + "\n\nRipristinare la directory journal " +
                        "SOLTANTO se ancora assente? Nessun file esistente verra sovrascritto.",
                        "JPM - Ripristino journal mancante", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    {
                        if (stamp != Volatile.Read(ref generation) ||
                            !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                        var restored = await JavaPlainOrphanJarArchive.RestoreMissingAsync(selected);
                        JavaJpmProjectLogger.Info(selected, JavaPlainOrphanJarArchive.Version, restored.Details);
                        preview.Text = restored.Details;
                        note.Text = "Journal ripristinato dalla copia; JAR e .javaproj invariati.";
                    }
                }
                else note.Text = state.Complete ?
                    "Archivi verificati: nessuna scrittura eseguita." :
                    "Archivio da esaminare: nessuna eliminazione o modifica automatica.";
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, JavaPlainOrphanJarArchive.Version, ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                    note.Text = "Verifica/ripristino archivio bloccato: consultare Output JPM.";
            }
            finally { archiveRunning = false; RefreshActions(); }
        }

        // JPM-S2D43E-UI-ATOMIC-RETIREMENT-20261129
        private async Task RunJournalRetirementAsync(bool reactivate)
        {
            Button action = reactivate ? reactivateJournalButton : retireJournalButton;
            if (!action.IsEnabled || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            archiveRunning = true;
            RefreshActions();
            try
            {
                var proposal = await Task.Run(() => reactivate ?
                    JavaPlainOrphanJarArchive.InspectReactivation(selected) :
                    JavaPlainOrphanJarArchive.InspectRetirement(selected));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                ShowClasspathComparison(false);
                preview.Text = proposal.Details;
                previewScroller.ScrollToTop();
                if (!proposal.Candidate)
                {
                    note.Text = "Nessuna transazione idonea; nessuna modifica.";
                    JavaJpmProjectLogger.Info(selected,
                        JavaPlainOrphanJarArchive.RetirementVersion, proposal.Details);
                    return;
                }
                if (MessageBox.Show(proposal.Details +
                    "\n\nConfermi lo SPOSTAMENTO ATOMICO della directory journal? " +
                    "Archivio SHA-256, .javaproj e JAR rimarranno intatti.",
                    reactivate ? "JPM - Riattiva journal" : "JPM - Ritira journal archiviato",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                var result = reactivate ?
                    await JavaPlainOrphanJarArchive.ReactivateAsync(selected,
                        proposal.TxName, proposal.ConfirmationSha) :
                    await JavaPlainOrphanJarArchive.RetireAsync(selected,
                        proposal.TxName, proposal.ConfirmationSha);
                JavaJpmProjectLogger.Info(selected,
                    JavaPlainOrphanJarArchive.RetirementVersion, result.Details);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    preview.Text = result.Details;
                    note.Text = reactivate ?
                        "Journal riattivato. Eseguire Verifica archivio." :
                        "Journal ritirato. Retention preservata: eseguire Verifica archivio.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected,
                    JavaPlainOrphanJarArchive.RetirementVersion, ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                    note.Text = "Spostamento journal bloccato. Consultare Output JPM.";
            }
            finally { archiveRunning = false; RefreshActions(); }
        }

        private void CancelMavenPlan()
        {
            CancelPreparation();
            var previous = mavenPlanCts;
            mavenPlanCts = null;
            mavenPlanRunning = false;
            lastMavenPlan = null;
            classpathDiffList.ItemsSource = null;
            classpathDiffSummary.Text = "Analisi Maven non disponibile o da aggiornare.";
            ShowClasspathComparison(false);
            if (previous != null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
                // The original task owns disposal after its process has exited.
            }
            RefreshActions();
        }

        private async Task RunMavenPlanAsync()
        {
            if (commitRunning || !validPlain || rejectedCandidate || report == null ||
                mavenPlanRunning || prepareRunning || stageRunning ||
                string.IsNullOrWhiteSpace(projectFile)) return;
            CancelPreparation();
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var selectedConflict = conflictList.SelectedItem as Choice;
            bool align = string.Equals(strategyPicker.SelectedItem as string, Align,
                StringComparison.Ordinal);
            string version = align ? targetVersionPicker.SelectedItem as string : null;
            string identity = selectedConflict != null && !string.IsNullOrWhiteSpace(version) ?
                selectedConflict.Value.Identity : null;
            // No conflict/target selected: still resolve the real Maven baseline,
            // allowing S2D.1 to be tested on projects without active conflicts.
            var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            mavenPlanCts = cancellation;
            mavenPlanRunning = true;
            lastMavenPlan = null;
            classpathDiffList.ItemsSource = null;
            classpathDiffSummary.Text = "Risoluzione Maven in corso...";
            ShowClasspathComparison(false);
            RefreshActions();
            preview.Text = "Risoluzione Maven in corso. Il piano non modifica il progetto...";
            note.Text = "Operazione consultiva: Maven puo utilizzare la rete e la propria cache utente.";
            try
            {
                var plan = await Task.Run(() =>
                    JavaPlainMavenResolutionPlanner.CreateAsync(selected,
                        identity, version, cancellation.Token));
                if (!ReferenceEquals(mavenPlanCts, cancellation) ||
                    stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                preview.Text = plan.Details;
                lastMavenPlan = plan;
                classpathDiffList.ItemsSource = plan.ClasspathDiffs;
                classpathDiffSummary.Text = "Plain installato → Maven proposto | " +
                    "Aggiunti: " + plan.Added + " · Aggiornati: " + plan.Updated +
                    " · Rimossi: " + plan.Removed + " · Invariati: " + plan.Unchanged +
                    (plan.Unverified != 0 ? " · NON verificabili: " + plan.Unverified : "") +
                    ". La compatibilita binaria non e verificata.";
                ShowClasspathComparison(true);
                note.Text = "Piano Maven generato: " + plan.CurrentJarCount +
                    " JAR; variazioni simulate: " + plan.Changes +
                    ". Nessuna modifica applicata.";
                previewScroller.ScrollToTop();
                JavaJpmProjectLogger.Info(selected, "JPM S2D.1", plan.Details);
                RefreshActions();
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(mavenPlanCts, cancellation))
                {
                    note.Text = "Pianificazione Maven annullata o scaduta. Progetto invariato.";
                    preview.Text = "Nessuna modifica applicata.";
                    JavaJpmProjectLogger.Warning(selected, "JPM S2D.1",
                        "Analisi annullata o scaduta. Progetto invariato.");
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(mavenPlanCts, cancellation))
                {
                    note.Text = "Risoluzione Maven non riuscita. Consultare Output JPM.";
                    preview.Text = "Il piano non e stato generato; nessun file modificato. " +
                        "Consultare Output JPM per la causa.";
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.1", ex);
                }
            }
            finally
            {
                if (ReferenceEquals(mavenPlanCts, cancellation))
                {
                    mavenPlanCts = null;
                    mavenPlanRunning = false;
                    RefreshActions();
                }
                cancellation.Dispose();
            }
        }

        // JPM-S2D31-TRANSACTION-PREFLIGHT-20261125: WPF tab Unloaded is deliberately NOT a cancellation.
        // Only a changed project/selection or explicit refresh invalidates this
        // preflight; the next phase must still revalidate before writing files.
        private void CancelPreparation()
        {
            CancelStaging();
            var previous = prepareCts;
            prepareCts = null;
            prepareRunning = false;
            preparedValidation = null;
            if (previous != null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task PrepareTransactionAsync()
        {
            if (commitRunning || !validPlain || rejectedCandidate || mavenPlanRunning ||
                prepareRunning || stageRunning || lastMavenPlan == null ||
                string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var original = lastMavenPlan;
            CancelStaging();
            var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            prepareCts = cancellation;
            prepareRunning = true;
            preparedValidation = null;
            note.Text = "Preflight: controllo SHA-256 e nuova risoluzione Maven in corso...";
            RefreshActions();
            try
            {
                var validation = await Task.Run(() =>
                    JavaPlainResolutionTransactionPreflight.PrepareAsync(
                        selected, original, cancellation.Token));
                if (!ReferenceEquals(prepareCts, cancellation) ||
                    stamp != Volatile.Read(ref generation) ||
                    !string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(lastMavenPlan, original)) return;
                preparedValidation = validation;
                // Keep the diff intact; the full validation report is available
                // through the existing scrollable text-preview mode and Output.
                preview.Text = validation.Details + "\n\n" + original.Details;
                note.Text = validation.HasBlockers ?
                    "Preflight con blocchi/revisioni: vedere Anteprima testuale e Output JPM." :
                    validation.ReadyForStaging ?
                    "Preflight superato: solo pronto per il futuro staging, NON applicato." :
                    "Preflight OK: classpath invariato; nessuna transazione necessaria.";
                if (validation.HasBlockers)
                    JavaJpmProjectLogger.Warning(selected, "JPM S2D.3.1", validation.Details);
                else
                    JavaJpmProjectLogger.Info(selected, "JPM S2D.3.1", validation.Details);
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(prepareCts, cancellation))
                {
                    note.Text = "Preflight annullato o scaduto. Piano non applicato.";
                    JavaJpmProjectLogger.Warning(selected, "JPM S2D.3.1",
                        "Validazione annullata/scaduta, progetto invariato.");
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(prepareCts, cancellation))
                {
                    note.Text = "Preflight non valido: nessuna operazione autorizzata. Vedere Output JPM.";
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.3.1", ex);
                }
            }
            finally
            {
                if (ReferenceEquals(prepareCts, cancellation))
                {
                    prepareCts = null;
                    prepareRunning = false;
                    RefreshActions();
                }
                cancellation.Dispose();
            }
        }

        // JPM-S2D32-ISOLATED-JAR-STAGING-20261125: preserve the resolved classpath diff across tab changes.
        // Invalidate only on project/plan/selection changes, NOT WPF Unloaded.
        private void CancelStaging()
        {
            var previous = stageCts;
            stageCts = null;
            stageRunning = false;
            var old = stagedJars;
            stagedJars = null;
            if (previous != null)
            {
                try { previous.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            if (old != null && !string.IsNullOrWhiteSpace(old.StageDirectory))
            {
                string directory = old.StageDirectory;
                _ = Task.Run(() => JavaPlainResolutionJarStaging.Discard(directory));
            }
        }

        private async Task StageJarsAsync()
        {
            if (commitRunning || !validPlain || rejectedCandidate || mavenPlanRunning ||
                prepareRunning || stageRunning || lastMavenPlan == null ||
                preparedValidation == null || string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var original = lastMavenPlan;
            var prior = preparedValidation;
            CancelStaging(); // Discard an older isolated stage before replacing it.
            var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(9));
            stageCts = cancellation;
            stageRunning = true;
            note.Text = "Staging: nuovo preflight, Maven e verifica SHA-256 in corso...";
            RefreshActions();
            try
            {
                var staged = await Task.Run(() => JavaPlainResolutionJarStaging.PrepareAsync(
                    selected, original, prior, cancellation.Token));
                if (!ReferenceEquals(stageCts, cancellation) ||
                    stamp != Volatile.Read(ref generation) ||
                    !string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(lastMavenPlan, original) ||
                    !ReferenceEquals(preparedValidation, prior))
                {
                    JavaPlainResolutionJarStaging.Discard(staged.StageDirectory);
                    return;
                }
                stagedJars = staged;
                preview.Text = staged.Details + "\n\n" + prior.Details;
                previewScroller.ScrollToTop();
                note.Text = staged.NothingToStage ?
                    "Staging non necessario: il classpath e gia allineato." :
                    "JAR pronti solo in TEMP (SHA-256 verificato). NESSUN commit eseguito.";
                JavaJpmProjectLogger.Info(selected, "JPM S2D.3.2", staged.Details);
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(stageCts, cancellation))
                {
                    note.Text = "Staging annullato o scaduto: nessun JAR installato.";
                    JavaJpmProjectLogger.Warning(selected, "JPM S2D.3.2",
                        "Preparazione interrotta/scaduta; nessuna modifica al progetto.");
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(stageCts, cancellation))
                {
                    note.Text = "Staging non valido; dettagli in Output JPM. Progetto invariato.";
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.3.2", ex);
                }
            }
            finally
            {
                if (ReferenceEquals(stageCts, cancellation))
                {
                    stageCts = null;
                    stageRunning = false;
                    RefreshActions();
                }
                cancellation.Dispose();
            }
        }

        // JPM-S2D411-UPDATE-READONLY-20261125: read-only, cannot authorize an update commit.
        // No journal, JAR, project file, or JDT LS calls from this UI action.
        private async Task VerifyUpdatePreviewAsync()
        {
            if (!updatePreviewButton.IsEnabled || updatePreviewRunning) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var validation = preparedValidation;
            var stage = stagedJars;
            updateVerifiedPlan = null;
            updateVerifiedValidation = null;
            updateVerifiedStage = null;
            updateVerifiedProject = null;
            updatePreviewRunning = true;
            note.Text = "Verifica aggiornamento: controllo SHA-256 senza modifiche...";
            RefreshActions();
            try
            {
                var report = await Task.Run(() =>
                    JavaPlainResolutionUpdatePreview.Inspect(selected, plan, validation, stage));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(plan, lastMavenPlan) ||
                    !ReferenceEquals(stage, stagedJars)) return;
                preview.Text = report.Details + "\n\n" + plan.ComparisonDetails;
                ShowClasspathComparison(false);
                previewScroller.ScrollToTop();
                updateVerifiedPlan = plan;
                updateVerifiedValidation = validation;
                updateVerifiedStage = stage;
                updateVerifiedProject = selected;
                note.Text = "Anteprima verificata: Applica aggiornamento disponibile " +
                    "dopo conferma. Dettagli in Anteprima/Output JPM.";
                JavaJpmProjectLogger.Info(selected, "JPM S2D.4.1.1", report.Details);
            }
            catch (Exception ex)
            {
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    note.Text = "Verifica aggiornamento non superata; nessun file modificato.";
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.4.1.1", ex);
                }
            }
            finally
            {
                updatePreviewRunning = false;
                RefreshActions();
            }
        }

        // JPM-S2D421-REMOVAL-TRANSACTION-20261126: no write during preview.
        private async Task VerifyRemovalPreviewAsync()
        {
            if (!removalPreviewButton.IsEnabled || removalPreviewRunning) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var prior = preparedValidation;
            var stage = stagedJars;
            removalVerifiedPlan = null;
            removalVerifiedValidation = null;
            removalVerifiedStage = null;
            removalVerifiedProject = null;
            removalPreviewRunning = true;
            RefreshActions();
            note.Text = "Verifica rimozione in sola lettura (SHA-256)...";
            try
            {
                // JPM-S2D422A-MULTI-REMOVAL-PREVIEW-20261126
                // Multi preview is read-only. DO NOT mark the old single-JAR
                // preview as verified or activate Applica rimozione.
                if (plan.Removed > 1)
                {
                    var multi = await Task.Run(() =>
                        JavaPlainResolutionMultiRemovalPreview.Inspect(selected, plan, prior, stage));
                    if (stamp != Volatile.Read(ref generation) ||
                        !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                        !ReferenceEquals(plan, lastMavenPlan) ||
                        !ReferenceEquals(prior, preparedValidation) ||
                        !ReferenceEquals(stage, stagedJars)) return;
                    preview.Text = multi.Details + "\n\n" + plan.ComparisonDetails;
                    ShowClasspathComparison(false);
                    previewScroller.ScrollToTop();
                    note.Text = "Anteprima multipla verificata. Confermare Applica rimozione per il commit atomico.";
                    JavaJpmProjectLogger.Info(selected,
                        JavaPlainResolutionMultiRemovalPreview.Version, multi.Details);
                    // B: the very same plan, preflight and staged hashes must be
                    // confirmed before enabling Apply in the UI.
                    removalVerifiedPlan = plan;
                    removalVerifiedValidation = prior;
                    removalVerifiedStage = stage;
                    removalVerifiedProject = selected;
                    return;
                }
                var report = await Task.Run(() =>
                    JavaPlainResolutionRemovalCommit.Inspect(selected, plan, prior, stage));
                if (stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(plan, lastMavenPlan) ||
                    !ReferenceEquals(prior, preparedValidation) ||
                    !ReferenceEquals(stage, stagedJars)) return;
                preview.Text = report.Details + "\n\n" + plan.ComparisonDetails;
                ShowClasspathComparison(false);
                previewScroller.ScrollToTop();
                removalVerifiedPlan = plan;
                removalVerifiedValidation = prior;
                removalVerifiedStage = stage;
                removalVerifiedProject = selected;
                note.Text = "Rimozione verificata: Applica rimozione dopo conferma esplicita.";
                JavaJpmProjectLogger.Info(selected, "JPM S2D.4.2.1", report.Details);
            }
            catch (Exception ex)
            {
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    note.Text = "Rimozione non autorizzata; file invariati. Vedi Output JPM.";
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.4.2.1", ex);
                }
            }
            finally { removalPreviewRunning = false; RefreshActions(); }
        }

        // JPM-S2D422B-MULTI-REMOVAL-UI-20261129: separate multi-JAR engine.
        // S2D4.2.1 is never called for >=2 removed Maven coordinates.
        private async Task CommitMultiRemovalAsync()
        {
            if (!removalCommitButton.IsEnabled || commitRunning ||
                lastMavenPlan == null || lastMavenPlan.Removed < 2) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var prior = preparedValidation;
            var stage = stagedJars;
            JavaPlainResolutionMultiRemovalCommit.Candidate candidate;
            try
            {
                candidate = JavaPlainResolutionMultiRemovalCommit.Inspect(selected, plan, prior, stage);
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, JavaPlainResolutionMultiRemovalCommit.Version, ex);
                note.Text = "Rimozione multipla non sicura: file invariati.";
                return;
            }
            var choice = MessageBox.Show(candidate.Details +
                "\n\nConfermi la rimozione ATOMICA di " + candidate.Entries.Count +
                " riferimenti da " + candidate.Coordinates + " coordinate Maven? " +
                "I JAR fisici e manuali rimarranno sul disco.",
                "Java Package Manager - Commit multiplo transazionale",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes) return;
            if (stamp != Volatile.Read(ref generation) ||
                !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(plan, lastMavenPlan) ||
                !ReferenceEquals(prior, preparedValidation) ||
                !ReferenceEquals(stage, stagedJars) ||
                !ReferenceEquals(removalVerifiedPlan, plan) ||
                !ReferenceEquals(removalVerifiedValidation, prior) ||
                !ReferenceEquals(removalVerifiedStage, stage) ||
                !string.Equals(removalVerifiedProject, selected,
                    StringComparison.OrdinalIgnoreCase)) return;
            commitRunning = true;
            stagedJars = null;
            removalVerifiedPlan = null;
            removalVerifiedValidation = null;
            removalVerifiedStage = null;
            removalVerifiedProject = null;
            note.Text = "Commit multiplo: ricontrollo SHA-256, backup e journal...";
            RefreshActions();
            try
            {
                var result = await JavaPlainResolutionMultiRemovalCommit.ApplyAsync(
                    selected, plan, prior, stage);
                JavaJpmProjectLogger.Info(selected,
                    JavaPlainResolutionMultiRemovalCommit.Version, result.Details);
                JavaPlainResolutionJarStaging.Discard(stage.StageDirectory);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload();
                    note.Text = "Commit multiplo completato. Analizza con Maven: attese 0 differenze.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected,
                    JavaPlainResolutionMultiRemovalCommit.Version, ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload(); // Re-scan pending B journal, including simulated crash.
                    note.Text = "Commit multiplo interrotto: controllare journal/rollback e Recupera interrotto.";
                }
            }
            finally { commitRunning = false; RefreshActions(); }
        }

        private async Task CommitRemovalAsync()
        {
            if (!removalCommitButton.IsEnabled || commitRunning) return;
            if (lastMavenPlan != null && lastMavenPlan.Removed > 1)
            {
                await CommitMultiRemovalAsync();
                return;
            }
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var prior = preparedValidation;
            var stage = stagedJars;
            JavaPlainResolutionRemovalCommit.Candidate candidate;
            try { candidate = JavaPlainResolutionRemovalCommit.Inspect(selected, plan, prior, stage); }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.4.2.1", ex);
                note.Text = "Rimozione non sicura: nessun file modificato.";
                return;
            }
            var confirmation = MessageBox.Show(candidate.Details +
                "\n\nConfermi la rimozione SOLO del riferimento dal .javaproj? " +
                "Il JAR non sara cancellato.",
                "Java Package Manager - Rimozione transazionale",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes) return;
            if (stamp != Volatile.Read(ref generation) ||
                !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(plan, lastMavenPlan) ||
                !ReferenceEquals(prior, preparedValidation) ||
                !ReferenceEquals(stage, stagedJars)) return;
            commitRunning = true;
            stagedJars = null;
            removalVerifiedPlan = null;
            removalVerifiedValidation = null;
            removalVerifiedStage = null;
            removalVerifiedProject = null;
            note.Text = "Rimozione: backup, journal e aggiornamento riferimenti...";
            RefreshActions();
            try
            {
                var result = await JavaPlainResolutionRemovalCommit.ApplyAsync(
                    selected, plan, prior, stage);
                JavaJpmProjectLogger.Info(selected, "JPM S2D.4.2.1", result.Details);
                JavaPlainResolutionJarStaging.Discard(stage.StageDirectory);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload();
                    note.Text = "Rimozione completata. JAR fisico conservato: nuova analisi Maven.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.4.2.1", ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload();
                    note.Text = "Rimozione fallita: verificare rollback/recovery in Output JPM.";
                }
            }
            finally { commitRunning = false; RefreshActions(); }
        }

        // JPM-S2D412-UPDATE-TRANSACTION-20261125: explicit opt-in commit.
        // The stage is detached from the WPF control while the transaction runs.
        private async Task CommitUpdateAsync()
        {
            if (!updateCommitButton.IsEnabled || commitRunning) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var prior = preparedValidation;
            var stage = stagedJars;
            string proposal;
            try { proposal = JavaPlainResolutionUpdateCommit.Preview(selected, plan, prior, stage); }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.4.1.2", ex);
                note.Text = "Aggiornamento non sicuro: nessun file modificato.";
                return;
            }
            var choice = MessageBox.Show(proposal +
                "\n\nConfermi l'aggiornamento della dipendenza Plain?",
                "Java Package Manager - Aggiornamento transazionale",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes) return;
            if (stamp != Volatile.Read(ref generation) ||
                !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(plan, lastMavenPlan) ||
                !ReferenceEquals(prior, preparedValidation) ||
                !ReferenceEquals(stage, stagedJars)) return;
            commitRunning = true;
            stagedJars = null; // The engine owns the stage until it terminates.
            updateVerifiedPlan = null;
            updateVerifiedValidation = null;
            updateVerifiedStage = null;
            updateVerifiedProject = null;
            note.Text = "Aggiornamento: verifica, backup, journal e swap in corso...";
            RefreshActions();
            try
            {
                var result = await JavaPlainResolutionUpdateCommit.ApplyAsync(
                    selected, plan, prior, stage);
                JavaJpmProjectLogger.Info(selected, "JPM S2D.4.1.2", result.Details);
                JavaPlainResolutionJarStaging.Discard(stage.StageDirectory);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload();
                    note.Text = "Aggiornamento completato. Analizza con Maven: attese 0 differenze.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.4.1.2", ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    Reload(); // Also rescan an unfinished journal after a failed rollback.
                    note.Text = "Aggiornamento fallito. Controllare rollback/recovery in Output JPM.";
                }
            }
            finally
            {
                commitRunning = false;
                RefreshActions();
            }
        }

        // JPM-S2D33-ADDITIVE-TRANSACTION-20261125: do not apply anything until the user explicitly confirms.
        // Once confirmed, the engine owns the stage; WPF tab Unloaded does not
        // cancel or roll back a transaction in progress.
        private async Task CommitAdditionsAsync()
        {
            if (commitRunning || !validPlain || rejectedCandidate ||
                mavenPlanRunning || prepareRunning || stageRunning ||
                lastMavenPlan == null || preparedValidation == null ||
                stagedJars == null || stagedJars.NothingToStage ||
                string.IsNullOrWhiteSpace(projectFile)) return;
            string selected = projectFile;
            int stamp = Volatile.Read(ref generation);
            var plan = lastMavenPlan;
            var prior = preparedValidation;
            var stage = stagedJars;
            string proposal;
            try { proposal = JavaPlainResolutionCommit.Preview(selected, plan, stage); }
            catch (Exception ex)
            {
                note.Text = "Piano non applicabile; consultare Output JPM.";
                JavaJpmProjectLogger.Error(selected, "JPM S2D.3.3", ex);
                return;
            }
            var choice = MessageBox.Show(
                proposal + "\n\nConfermi l'aggiunta di questi JAR al progetto Plain?",
                "Java Package Manager - Conferma commit",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes) return;
            commitRunning = true;
            // Detach the stage from the UI so SetProject/Reload cannot delete it
            // while the engine is reading its JARs. Revalidation is mandatory.
            stagedJars = null;
            note.Text = "Commit in corso: backup, copia JAR, aggiornamento .javaproj...";
            RefreshActions();
            try
            {
                var result = await JavaPlainResolutionCommit.ApplyAsync(
                    selected, plan, prior, stage);
                JavaJpmProjectLogger.Info(selected, "JPM S2D.3.3", result.Details);
                JavaPlainResolutionJarStaging.Discard(stage.StageDirectory);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase))
                {
                    // A new graph must be requested; the successful commit has
                    // invalidated the old preflight and Maven comparison.
                    Reload();
                    note.Text = "Commit completato: " + result.Added +
                        " JAR aggiunti. Rieseguire Analizza con Maven; dettagli in Output JPM.";
                }
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.3.3", ex);
                if (stamp == Volatile.Read(ref generation) &&
                    string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase))
                {
                    preview.Text = "Commit non concluso: " + ex.Message +
                        "\nControllare Output JPM e il backup prima di riprovare.";
                    ShowClasspathComparison(false);
                    note.Text = "Commit non riuscito. Verificare rollback in Output JPM.";
                }
                // On failure preserve stage for diagnostics; the old plan must
                // be re-analyzed before any further attempt.
            }
            finally
            {
                commitRunning = false;
                RefreshActions();
            }
        }

        // JPM-S2D35-CRASH-RECOVERY-20261125: the scan is read-only and runs whenever the Plain
        // project is selected/refreshed; a crash never triggers silent writes.
        // JPM-S2D351-EXTERNAL-JOURNAL-RESCAN-20261125:
        // S2D3.5 journals can be created without touching the .javaproj
        // (JARS_COPIED): the cached CPS project stamp cannot prove recovery state.
        // One read-only scan per user action/reselection, with stale async results ignored.
        private async Task ScanCrashRecoveryAsync(string selected, int stamp,
            bool explicitRequest = false)
        {
            int revision = Interlocked.Increment(ref crashScanRevision);
            if (!validPlain || string.IsNullOrWhiteSpace(selected)) return;
            if (explicitRequest)
            {
                // JPM-S2D352-SCAN-ROOT-DIAGNOSTICS-20261125: a .javaproj
                // opened in the solution is not necessarily the project selected
                // by the JPM project combo. Log the ACTUAL target being scanned.
                string absolute = Path.GetFullPath(selected);
                string journalRoot = Path.Combine(Path.GetDirectoryName(absolute),
                    ".java-vs", "plain-resolution-transactions");
                note.Text = "Verifica recovery: " + Path.GetFileName(absolute) + "...";
                JavaJpmProjectLogger.Info(selected, "JPM S2D.3.5",
                    "Progetto selezionato JPM: " + absolute +
                    "Cartella journal ricercata: " + journalRoot);
                RefreshActions();
            }
            try
            {
                var result = await Task.Run(() =>
                    JavaPlainResolutionCrashRecovery.Inspect(selected));
                if (revision != Volatile.Read(ref crashScanRevision) ||
                    stamp != Volatile.Read(ref generation) ||
                    !string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase)) return;
                crashReport = result;
                if (result.PendingCount != 0)
                {
                    note.Text = result.CanRecover ?
                        "Commit interrotto rilevato: usa Recupera interrotto." :
                        "RECUPERO BLOCCATO: controllare Output JPM.";
                    JavaJpmProjectLogger.Warning(selected, "JPM S2D.3.5",
                        "Scansione recovery: incomplete=" + result.PendingCount +
                        "; ripristinabile=" + result.CanRecover + ". " + result.Details);
                }
                else if (explicitRequest)
                {
                    note.Text = "Nessuna transazione Plain interrotta rilevata.";
                    JavaJpmProjectLogger.Info(selected, "JPM S2D.3.5",
                        "Scansione recovery: incomplete=0. " + result.Details);
                }
            }
            catch (Exception ex)
            {
                if (revision == Volatile.Read(ref crashScanRevision) &&
                    stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                {
                    crashReport = new JavaPlainResolutionCrashRecovery.Report {
                        PendingCount = 1, CanRecover = false,
                        Details = "Scansione recovery non riuscita: " + ex.Message };
                    JavaJpmProjectLogger.Error(selected, "JPM S2D.3.5", ex);
                    note.Text = "Recovery non verificabile. Consultare Output JPM.";
                }
            }
            finally
            {
                if (revision == Volatile.Read(ref crashScanRevision) &&
                    stamp == Volatile.Read(ref generation) &&
                    string.Equals(selected, projectFile, StringComparison.OrdinalIgnoreCase))
                    RefreshActions();
            }
        }

        private async Task RecoverCrashAsync()
        {
            if (!validPlain || crashRecoveryRunning || commitRunning ||
                mavenPlanRunning || prepareRunning || stageRunning ||
                crashReport == null || crashReport.PendingCount == 0) return;
            string selected = projectFile;
            if (!crashReport.CanRecover)
            {
                MessageBox.Show(crashReport.Details,
                    "Java Package Manager - Recupero bloccato",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string transaction = crashReport.TransactionDirectory;
            if (MessageBox.Show(crashReport.Details +
                    "\n\nConfermi il RIPRISTINO del progetto allo stato precedente al commit?",
                    "Java Package Manager - Conferma recupero crash",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
            crashRecoveryRunning = true;
            note.Text = "Recupero in corso: verifica e ripristino transazionale...";
            RefreshActions();
            try
            {
                string result = await JavaPlainResolutionCrashRecovery.RecoverAsync(
                    selected, transaction);
                JavaJpmProjectLogger.Info(selected, "JPM S2D.3.5", result);
                note.Text = "Recupero concluso: ROLLED_BACK. Rieseguire analisi Maven.";
            }
            catch (Exception ex)
            {
                JavaJpmProjectLogger.Error(selected, "JPM S2D.3.5", ex);
                note.Text = "Recupero non concluso: nessuna nuova transazione consentita.";
                MessageBox.Show("Impossibile completare il recupero.\n" + ex.Message +
                    "\nVerificare i file e il journal prima di altri commit.",
                    "Java Package Manager - Recupero non concluso",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                crashRecoveryRunning = false;
                if (string.Equals(projectFile, selected, StringComparison.OrdinalIgnoreCase))
                    Reload();
                else RefreshActions();
            }
        }

        // JPM-S2D2-CLASSPATH-DIFF-20261124: standard WPF GridView with Visual Studio themed text.
        // The ListView owns the scrollbars; no duplicate ScrollViewer is nested.
        private static GridViewColumn DiffColumn(string header, string property, double width)
        {
            return new GridViewColumn { Header = header, Width = width,
                CellTemplate = DiffCell(property),
                HeaderContainerStyle = DiffHeaderStyle() };
        }

        // JPM-S2D21-CLASSPATH-THEME-20261125: template only the comparison rows, not the rest of JPM.
        // A GridViewRowPresenter is required for GridView columns to keep working.
        // Solid saturated blue + white text is legible on dark AND light themes.
        private static Style DiffRowStyle()
        {
            var chrome = new FrameworkElementFactory(typeof(Border));
            chrome.Name = "JpmClasspathDiffRowChrome";
            chrome.SetResourceReference(Border.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            var presenter = new FrameworkElementFactory(typeof(GridViewRowPresenter));
            presenter.SetBinding(GridViewRowPresenter.ContentProperty,
                new System.Windows.Data.Binding("Content") {
                    RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            presenter.SetBinding(GridViewRowPresenter.ColumnsProperty,
                new System.Windows.Data.Binding("View.Columns") {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ListView), 1) });
            chrome.AppendChild(presenter);
            var template = new ControlTemplate(typeof(ListViewItem)) { VisualTree = chrome };
            var selected = new Trigger { Property = ListViewItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromRgb(0, 99, 177)), "JpmClasspathDiffRowChrome"));
            template.Triggers.Add(selected);
            var style = new Style(typeof(ListViewItem));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,
                HorizontalAlignment.Stretch));
            return style;
        }

        private static Style DiffHeaderStyle()
        {
            var chrome = new FrameworkElementFactory(typeof(Border));
            chrome.SetResourceReference(Border.BackgroundProperty,
                EnvironmentColors.ToolWindowBackgroundBrushKey);
            chrome.SetValue(Border.BorderBrushProperty,
                new SolidColorBrush(Color.FromRgb(105, 105, 105)));
            chrome.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 1, 1));
            chrome.SetValue(Border.PaddingProperty, new Thickness(6, 5, 6, 5));
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Content") {
                RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            text.SetResourceReference(TextBlock.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            chrome.AppendChild(text);
            var style = new Style(typeof(GridViewColumnHeader));
            style.Setters.Add(new Setter(Control.TemplateProperty,
                new ControlTemplate(typeof(GridViewColumnHeader)) { VisualTree = chrome }));
            return style;
        }

        private static DataTemplate DiffCell(string property)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.Name = "JpmDiffCellText";
            text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(property));
            text.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(property));
            // Normal rows track VS light/dark theme dynamically; selected rows
            // intentionally use white on the opaque blue selected-row chrome.
            text.SetResourceReference(TextBlock.ForegroundProperty,
                EnvironmentColors.ToolWindowTextBrushKey);
            text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.None);
            text.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3));
            var template = new DataTemplate { VisualTree = text };
            var selectedText = new DataTrigger {
                Binding = new System.Windows.Data.Binding("IsSelected") {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ListViewItem), 1) },
                Value = true };
            selectedText.Setters.Add(new Setter(TextBlock.ForegroundProperty, Brushes.White,
                "JpmDiffCellText"));
            template.Triggers.Add(selectedText);
            return template;
        }

        private void ShowClasspathComparison(bool visible)
        {
            previewFrame.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            classpathDiffFrame.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            previewModeButton.IsEnabled = visible;
            diffModeButton.IsEnabled = !visible;
        }

        private void RecordClasspathComparison()
        {
            if (!recordComparisonButton.IsEnabled || lastMavenPlan == null ||
                string.IsNullOrWhiteSpace(projectFile)) return;
            string path = projectFile;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.LastWriteTimeUtc.Ticks != lastMavenPlan.ProjectStampTicks ||
                    info.Length != lastMavenPlan.ProjectFileLength)
                {
                    note.Text = "Progetto modificato: rieseguire l'analisi Maven.";
                    Reload();
                    return;
                }
                JavaJpmProjectLogger.Info(path, "JPM S2D.2 - confronto non applicato",
                    lastMavenPlan.ComparisonDetails);
                note.Text = "Confronto registrato in Output JPM. Nessun file modificato.";
            }
            catch (Exception ex)
            {
                note.Text = "Registrazione confronto non riuscita: vedere Output JPM.";
                try { JavaJpmProjectLogger.Error(path, "JPM S2D.2", ex); }
                catch (Exception) { /* La diagnostica non deve bloccare la UI. */ }
            }
        }

        private void RecordChoice()
        {
            if (!recordButton.IsEnabled || report == null ||
                string.IsNullOrWhiteSpace(previewText) || string.IsNullOrWhiteSpace(projectFile)) return;
            try
            {
                var info = new FileInfo(projectFile);
                if (!info.Exists || info.LastWriteTimeUtc.Ticks != projectStamp ||
                    info.Length != projectSize)
                {
                    note.Text = "Il progetto e cambiato; analisi da aggiornare. Scelta non registrata.";
                    Reload();
                    return;
                }
                JavaJpmProjectLogger.Info(projectFile, "JPM S2C - scelta non applicata", previewText);
                note.Text = "Scelta registrata in Output JPM, senza modificare il progetto.";
            }
            catch (Exception ex)
            {
                note.Text = "Registrazione non riuscita. Dettagli in Output JPM.";
                try { JavaJpmProjectLogger.Error(projectFile, "JPM S2C", ex); }
                catch (Exception) { /* Best-effort. */ }
            }
        }
    }
}
