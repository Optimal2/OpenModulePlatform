using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Installation;
using static OpenModulePlatform.Installation.HostProfileDiscovery;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

internal static partial class Program
{
    internal static string? ComputeArtifactScope(string root, string project, ScopedHashCache? cache)
        => InstallerForm.ComputeScopedSourceStateStamp(root, project, cache: cache);

    private static int RunInstallerGui(CliOptions cli)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("The graphical installer requires Windows.");
            return 1;
        }

        try
        {
            var configProfiles = ResolveGuiConfigProfiles(cli);
            var selectedConfigPath = ResolveGuiSelectedConfigPath(cli, configProfiles);
            var config = ReadJsonAsync<BootstrapConfig>(selectedConfigPath).GetAwaiter().GetResult();
            var payloadRoot = ResolvePayloadRoot(cli, selectedConfigPath);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(defaultValue: false);
            using var form = new InstallerForm(configProfiles, config, selectedConfigPath, payloadRoot, cli);
            Application.Run(form);
            return form.ExitCode;
        }
        catch (JsonException ex)
        {
            // Top-level WinForms boundary: keep startup failures in the installer UI instead of crashing without context.
            MessageBox.Show(
                ex.Message,
                "OpenModulePlatform installer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
        catch (SystemException ex)
        {
            // Top-level WinForms boundary: keep startup failures in the installer UI instead of crashing without context.
            MessageBox.Show(
                ex.Message,
                "OpenModulePlatform installer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    private static IReadOnlyList<BootstrapConfigProfile> ResolveGuiConfigProfiles(CliOptions cli)
        => HostProfileDiscovery.ResolveProfiles(cli.ConfigPath, cli.ConfigDirectory);

    private static string ResolveGuiSelectedConfigPath(
        CliOptions cli,
        IReadOnlyList<BootstrapConfigProfile> profiles)
        => HostProfileMatcher.SelectConfigPath(profiles, HostProfileDiscovery.GetLocalMachineNames());

    private static async Task<int> RunSyncPackageObjectsAsync(CliOptions cli)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Package-object sync currently uses the Windows installer profile loader.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(cli.ConfigPath))
        {
            WriteUsage();
            return 1;
        }

        var configPath = Path.GetFullPath(cli.ConfigPath);
        var config = await ReadJsonAsync<BootstrapConfig>(configPath);
        var payloadRoot = ResolvePayloadRoot(cli, configPath);
        var result = await SyncPackageObjectsIntoConfigAsync(cli, config, configPath, payloadRoot);
        return result.HasWarnings ? 1 : 0;
    }

    /// <summary>
    /// CLI entry point for the complete update flow of an EXISTING installation:
    /// refresh the installer data folder from every configured source repository,
    /// build one global universal package, and stage it in this host's HostAgent
    /// import folder (optionally waiting for the HostAgent to consume it).
    /// </summary>
    /// <remarks>
    /// Runs the same InstallerForm core as the GUI's "Refresh + stage global package"
    /// button, so the CLI, the GUI and the AI Orchestrator cannot drift apart. The
    /// import folder comes from the host profile, so the flow always targets the
    /// installation whose config was passed in.
    /// </remarks>
    private static async Task<int> RunRefreshAndStagePackageAsync(CliOptions cli)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Refresh and stage currently uses the Windows installer profile loader.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(cli.ConfigPath))
        {
            WriteUsage();
            return 1;
        }

        var configPath = Path.GetFullPath(cli.ConfigPath);
        var config = await ReadJsonAsync<BootstrapConfig>(configPath);
        var payloadRoot = ResolvePayloadRoot(cli, configPath);

        var logPath = Path.Join(
            Path.GetTempPath(),
            $"omp-installer-refresh-stage-{DateTime.UtcNow:yyyyMMddHHmmss}.log");

        void WriteProgress(string message)
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}";
            File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
            Console.WriteLine(message);
        }

        WriteProgress($"Refresh and stage log: {logPath}");
        WriteProgress($"Config:  {configPath}");
        WriteProgress($"Payload: {payloadRoot}");

        var previousSynchronizationContext = SynchronizationContext.Current;
        using var form = new InstallerForm(
            [
                new BootstrapConfigProfile(
                    string.IsNullOrWhiteSpace(config.Profile.DisplayName)
                        ? Path.GetFileNameWithoutExtension(configPath)
                        : config.Profile.DisplayName,
                    configPath,
                    ResolveProfileMachineNames(config))
            ],
            config,
            configPath,
            payloadRoot,
            cli,
            initializeUi: false);

        try
        {
            // Same reason as the sync path: no message loop exists headlessly, so
            // async continuations must not be posted back to WinForms.
            SynchronizationContext.SetSynchronizationContext(null);

            var result = await form.RefreshAndStageGlobalPackageCoreAsync(
                WriteProgress,
                quickMode: !cli.FullContentCheck,
                skipRefresh: cli.SkipRefresh,
                waitForImportSeconds: cli.WaitForImportSeconds,
                releaseSigning: cli.ReleaseSigning);

            if (result.ExitCode == 0)
            {
                WriteProgress("Refresh and stage completed.");
            }

            return result.ExitCode;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSynchronizationContext);
        }
    }

    /// <summary>
    /// Read-only CLI entry point for the developer source status check: compares the
    /// developer source manifests against this installer package and the INSTALLED
    /// database (applied module definition versions and artifact versions), without
    /// opening the GUI and without writing anything to the database, the
    /// installation, or any package.
    /// </summary>
    /// <remarks>
    /// Layer distinction, do not merge: this verb answers whether definitions and
    /// artifacts are APPLIED in the database (installer level).
    /// scripts/diagnostics/Get-OmpDeploymentDrift.ps1 answers whether the APPS RUN
    /// the desired version on each host (drift level). Both are needed.
    /// Exit codes follow the diagnostics-script convention: 0 = everything current,
    /// 2 = updates pending, 1 = the question could not be answered.
    /// </remarks>
    private static async Task<int> RunCheckDeveloperSourceStatusAsync(CliOptions cli)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Developer source status check currently uses the Windows installer profile loader.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(cli.ConfigPath))
        {
            WriteUsage();
            return 1;
        }

        var configPath = Path.GetFullPath(cli.ConfigPath);
        var config = await ReadJsonAsync<BootstrapConfig>(configPath);
        var payloadRoot = ResolvePayloadRoot(cli, configPath);

        var previousSynchronizationContext = SynchronizationContext.Current;
        using var form = new InstallerForm(
            [
                new BootstrapConfigProfile(
                    string.IsNullOrWhiteSpace(config.Profile.DisplayName)
                        ? Path.GetFileNameWithoutExtension(configPath)
                        : config.Profile.DisplayName,
                    configPath,
                    ResolveProfileMachineNames(config))
            ],
            config,
            configPath,
            payloadRoot,
            cli,
            initializeUi: false);

        try
        {
            // Same reason as the sync path: no message loop exists headlessly, so
            // async continuations must not be posted back to WinForms.
            SynchronizationContext.SetSynchronizationContext(null);

            var result = await form.CheckDeveloperSourceStatusAsync();
            if (cli.Json)
            {
                WriteDeveloperSourceStatusJson(result);
            }
            else
            {
                foreach (var line in result.Lines)
                {
                    Console.WriteLine(line);
                }
            }

            // AppendDatabaseStatusAsync deliberately catches SqlException and emits a
            // SKIP line instead of throwing. Without this guard, "database
            // unreachable" would look like "no updates" and exit 0.
            if (!result.DatabaseChecked)
            {
                return 1;
            }

            return result.HasUpdates ? 2 : 0;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSynchronizationContext);
        }
    }

    private static void WriteDeveloperSourceStatusJson(DeveloperSourceCheckResult result)
    {
        var document = new
        {
            Verdict = !result.DatabaseChecked
                ? "unknown"
                : result.HasUpdates ? "updates-pending" : "up-to-date",
            result.DatabaseChecked,
            result.DatabaseFailure,
            result.HasUpdates,
            result.Modules,
            result.Components
        };
        Console.WriteLine(JsonSerializer.Serialize(document, JsonOptions));
    }

    private static async Task<int> RunPackageObjectSyncForActionAsync(
        CliOptions cli,
        BootstrapConfig config,
        string configPath,
        string payloadRoot)
    {
        var result = await SyncPackageObjectsIntoConfigAsync(cli, config, configPath, payloadRoot);
        if (result.HasWarnings)
        {
            Console.WriteLine("> Package object sync had warnings. The main installation action was not started.");
            return 1;
        }

        Console.WriteLine("> Package object sync completed.");
        return 0;
    }

    private static async Task<DeveloperPackageObjectSyncResult> SyncPackageObjectsIntoConfigAsync(
        CliOptions cli,
        BootstrapConfig config,
        string configPath,
        string payloadRoot)
    {
        var logPath = Path.Join(
            Path.GetTempPath(),
            $"omp-installer-sync-{DateTime.UtcNow:yyyyMMddHHmmss}.log");

        void WriteProgress(string message)
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}";
            File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
            Console.WriteLine(message);
        }

        WriteProgress($"Sync log: {logPath}");
        var previousSynchronizationContext = SynchronizationContext.Current;
        using var form = new InstallerForm(
            [
                new BootstrapConfigProfile(
                    string.IsNullOrWhiteSpace(config.Profile.DisplayName)
                        ? Path.GetFileNameWithoutExtension(configPath)
                        : config.Profile.DisplayName,
                    configPath,
                    ResolveProfileMachineNames(config))
            ],
            config,
            configPath,
            payloadRoot,
            cli,
            initializeUi: false);

        try
        {
            // Creating WinForms controls installs a WindowsFormsSynchronizationContext.
            // The headless sync path has no message loop, so async continuations must
            // run on the thread pool instead of being posted back to WinForms.
            SynchronizationContext.SetSynchronizationContext(null);

            WriteProgress("> Sync installer package objects from source");
            var result = await form.SyncDeveloperPackageObjectsCoreAsync(
                WriteProgress,
                quickMode: !cli.FullContentCheck,
                releaseSigning: cli.ReleaseSigning);
            foreach (var line in result.Lines)
            {
                WriteProgress(line);
            }

            if (result.ConfigUpdated)
            {
                WriteProgress("Configuration targets were updated in memory for this sync run. Tracked host config files are not rewritten by package-object sync.");
            }

            return result;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSynchronizationContext);
        }
    }

    private sealed class InstallerForm : Form
    {
        private const char SourceStateStampFieldSeparator = '\t';

        /// <summary>Derived or tooling directories that must not feed the scoped source stamp (R8-P6-3).</summary>
        private static readonly string[] ScopedStampExcludedDirectories =
            ["bin", "obj", ".git", ".vs", ".vscode", "node_modules", "TestResults", "artifacts"];

        /// <summary>MSBuild directory files that apply to a project from an ancestor directory.</summary>
        private static readonly string[] ScopedStampSharedBuildFiles =
            [
                "Directory.Build.props",
                "Directory.Build.targets",
                "Directory.Packages.props",
                "global.json",
                "nuget.config",
                "NuGet.config",
                "NuGet.Config"
            ];

        private readonly IReadOnlyList<BootstrapConfigProfile> _configProfiles;
        private BootstrapConfig _config;
        private readonly string _configPath;
        private string _payloadRoot;
        private readonly CliOptions _cli;
        private readonly string _payloadZipPath;
        private readonly Label _profileNameLabel = new()
        {
            AutoSize = true,
            Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold)
        };
        private readonly Label _configPathLabel = new()
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        private readonly Label _payloadRootLabel = new()
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        private readonly TextBox _logBox = new()
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = false,
            MinimumSize = new Size(0, 120)
        };
        private readonly Label _statusLabel = new()
        {
            AutoSize = true,
            Text = "Ready."
        };
        private readonly ProgressBar _progressBar = new()
        {
            Dock = DockStyle.Fill,
            Height = 18,
            Style = ProgressBarStyle.Continuous
        };
        private readonly Button _installButton = new() { Text = "Install or update", AutoSize = true };
        private readonly Button _upgradeCompleteButton = new() { Text = "Upgrade / complete", AutoSize = true };
        private readonly Button _checkSourceButton = new() { Text = "Check source objects", AutoSize = true };
        private readonly Button _syncPackageObjectsButton = new() { Text = "Sync package objects", AutoSize = true };
        private readonly Button _refreshObjectArchiveButton = new() { Text = "Refresh object archive", AutoSize = true };
        private readonly Button _refreshAndStageGlobalPackageButton = new() { Text = "Refresh + stage global package", AutoSize = true };
        private readonly Button _syncAllProfilePackageObjectsButton = new() { Text = "Prepare all host profiles", AutoSize = true };
        private readonly Button _importUniversalPackageButton = new() { Text = "Import universal package", AutoSize = true };
        private readonly Button _prunePackageArchiveButton = new() { Text = "Keep latest package objects", AutoSize = true };
        private readonly Button _createUniversalPackageButton = new() { Text = "Create universal package", AutoSize = true };
        private readonly Button _createUpdatedInstallerPackageButton = new() { Text = "Create updated installer package", AutoSize = true };
        private readonly Button _uninstallRuntimeButton = new() { Text = "Uninstall runtime", AutoSize = true };
        private readonly Button _cleanUninstallButton = new() { Text = "Clean uninstall", AutoSize = true };
        private readonly Button _fullUninstallButton = new() { Text = "Full uninstall", AutoSize = true, ForeColor = Color.DarkRed };
        private readonly Button _exitButton = new() { Text = "Exit", AutoSize = true };
        private readonly Button _reloadConfigButton = new() { Text = "Reload config", AutoSize = true };
        private readonly Label _installationStatusLabel = new()
        {
            AutoSize = true,
            Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold)
        };
        private readonly Label _primaryActionDescriptionLabel = new()
        {
            AutoSize = true,
            MaximumSize = new Size(850, 0)
        };
        private readonly Button _primaryActionButton = new()
        {
            AutoSize = true,
            MinimumSize = new Size(260, 36)
        };
        private readonly CheckBox _refreshPackageBeforePrimaryAction = new()
        {
            AutoSize = true,
            Checked = true,
            Text = "Refresh installer package from source first"
        };
        private readonly CheckBox _quickPackageObjectRefresh = new()
        {
            AutoSize = true,
            Checked = true,
            Text = "Fast mode (trust version numbers)"
        };
        private readonly CheckBox _releaseSigning = new()
        {
            AutoSize = true,
            Text = "Release signing"
        };
        private readonly Label _developerSourceStatusLabel = new()
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            MaximumSize = new Size(850, 0)
        };
        private readonly CheckBox _showAdvancedActions = new()
        {
            AutoSize = true,
            Text = "Show other functions"
        };
        private readonly Panel _advancedActionsHost = new()
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            Visible = false
        };
        private readonly CheckBox _runSql = new() { Text = "Run SQL bootstrap", Enabled = false };
        private readonly CheckBox _installHostAgent = new() { Text = "Install/update HostAgent", Enabled = false };
        private readonly CheckBox _deployWebApps = new() { Text = "Let HostAgent deploy web apps", Enabled = false };
        private readonly CheckBox _ensureIisSite = new() { Text = "Create/update IIS site and app pools", Enabled = false };
        private readonly CheckBox _includeExampleApps = new() { Text = "Install example apps and sample data", Enabled = false };
        private readonly Dictionary<string, TextBox> _fields = new(StringComparer.OrdinalIgnoreCase);
        // Multiple manifest components often share one repository root; cache source stamps so package
        // sync does not repeat the same Git and fallback source-state checks for every component.
        private readonly Dictionary<string, string> _sourceStateStampCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _scopedSourceStateStampCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> _scopedDirectoryFileCache = new(StringComparer.OrdinalIgnoreCase);
        private ScopedHashCache? _sourceHashes;
        private int _unbumpedVersionWarningCount;

        private TabControl? _advancedActionTabs;
        private TabPage? _packageToolsTab;
        private bool _hasExistingInstallation;
        private bool _hasDeveloperSource;

        // R11-B3. True from the moment an action starts until its finally block runs. Only
        // ever touched on the UI thread: set in RunGuiOperationAsync, read in OnFormClosing.
        private bool _operationInFlight;

        public InstallerForm(
            IReadOnlyList<BootstrapConfigProfile> configProfiles,
            BootstrapConfig config,
            string configPath,
            string payloadRoot,
            CliOptions cli,
            bool initializeUi = true)
        {
            _configProfiles = configProfiles;
            _config = config;
            _configPath = configPath;
            _payloadRoot = payloadRoot;
            _cli = cli;
            _payloadZipPath = cli.PayloadZipPath;
            ExitCode = 2;

            if (!initializeUi)
            {
                return;
            }

            Text = "OpenModulePlatform Installer";
            AutoScroll = true;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(960, 740);
            Size = new Size(1080, 820);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 7,
                Padding = new Padding(12)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            root.Controls.Add(CreateHeader(), 0, 0);
            root.Controls.Add(CreateSettingsTabs(), 0, 1);
            root.Controls.Add(CreateActionPanel(), 0, 2);
            root.Controls.Add(CreateStatusPanel(), 0, 3);

            _logBox.Font = new Font(FontFamily.GenericMonospace, 9);
            _logBox.Margin = new Padding(0, 10, 0, 6);
            root.Controls.Add(_logBox, 0, 4);

            var warning = new Label
            {
                AutoSize = true,
                ForeColor = IsWindowsAdministrator() ? SystemColors.ControlText : Color.DarkRed,
                Text = IsWindowsAdministrator()
                    ? "Review the settings and choose an action."
                    : "Run this installer as Administrator before installing Windows services or IIS settings."
            };
            root.Controls.Add(warning, 0, 5);

            var buttons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft,
                Dock = DockStyle.Fill,
                AutoSize = true
            };
            buttons.Controls.Add(_exitButton);
            root.Controls.Add(buttons, 0, 6);

            LoadConfigProfiles();
            LoadValues();
            _primaryActionButton.Click += HandlerFor(RunPrimaryActionAsync);
            _installButton.Click += HandlerFor(InstallAsync);
            _upgradeCompleteButton.Click += HandlerFor(UpgradeOrCompleteAsync);
            _checkSourceButton.Click += HandlerFor(CheckDeveloperSourceAsync);
            _syncPackageObjectsButton.Click += HandlerFor(SyncDeveloperPackageObjectsAsync);
            _refreshObjectArchiveButton.Click += HandlerFor(SyncDeveloperPackageObjectsAsync);
            _refreshAndStageGlobalPackageButton.Click += HandlerFor(RefreshAndStageGlobalUniversalPackageAsync);
            _syncAllProfilePackageObjectsButton.Click += HandlerFor(SyncAllProfilePackageObjectsAsync);
            _importUniversalPackageButton.Click += HandlerFor(ImportUniversalPackageIntoArchiveAsync);
            _prunePackageArchiveButton.Click += HandlerFor(PrunePackageArchiveAsync);
            _createUniversalPackageButton.Click += HandlerFor(CreateUniversalPackageAsync);
            _createUpdatedInstallerPackageButton.Click += HandlerFor(CreateUpdatedInstallerPackageAsync);
            _uninstallRuntimeButton.Click += HandlerFor(() => UninstallAsync(removeRuntimeFiles: false, removeDatabaseObjects: false));
            _cleanUninstallButton.Click += HandlerFor(() => UninstallAsync(removeRuntimeFiles: true, removeDatabaseObjects: false));
            _fullUninstallButton.Click += HandlerFor(() => UninstallAsync(removeRuntimeFiles: true, removeDatabaseObjects: true));
            _exitButton.Click += (_, _) => Close();
            _showAdvancedActions.CheckedChanged += (_, _) => _advancedActionsHost.Visible = _showAdvancedActions.Checked;
            _reloadConfigButton.Click += HandlerFor(() => ReloadSelectedConfigAsync("Reloaded installation profile."));
        }

        /// <summary>
        /// Wraps an asynchronous button action in the boundary every click handler needs:
        /// no exception may leave it.
        /// </summary>
        /// <remarks>
        /// R11-B1. Every one of these handlers used to be written as
        /// <c>Click += async (_, _) =&gt; await SomethingAsync()</c>. An async lambda on a void
        /// -returning event is an async void method, so an exception that escapes it is
        /// raised on the UI thread with nothing to catch it -- the installer disappears
        /// mid-install, and the operator is left with a half-upgraded machine and no
        /// message. Most of the work already ran inside RunGuiOperationAsync, which has its
        /// own boundary, but each handler also does setup before that call -- reading the
        /// form values, computing warnings, showing the confirmation -- and that setup was
        /// outside every try in the process.
        ///
        /// The guard is placed on the subscription rather than inside each method for the
        /// reason R6-D7 and R8-P2 keep rediscovering: a guard the caller has to remember is
        /// a guard half the callers will not have. Here there is no unguarded way left to
        /// attach an async click handler.
        /// </remarks>
        private EventHandler HandlerFor(Func<Task> action)
            => async (_, _) =>
            {
                // Async void boundary: the alternative to observing everything here is
                // terminating the installer process, which is strictly worse than
                // reporting the failure and leaving the window open. The task is awaited
                // through WhenSettledAsync, so its fault is read back without a catch.
                var run = action();
                await WhenSettledAsync(run);
                if (FailureOf(run) is { } failure)
                {
                    ReportUnhandledActionFailure(failure);
                }
            };

        private void ReportUnhandledActionFailure(Exception ex)
        {
            ExitCode = 1;
            SetReadyStatus("The action failed.");
            SetActionButtonsEnabled(true);
            _exitButton.Enabled = true;
            MessageBox.Show(
                this,
                ex.Message,
                "OpenModulePlatform installer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        public int ExitCode { get; private set; }

        private Control CreateHeader()
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                Padding = new Padding(0, 0, 0, 10)
            };
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font.FontFamily, 14, FontStyle.Bold),
                Text = "OpenModulePlatform installer"
            });
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                Text = "The installer uses the configuration profile that matches this computer. Review the detected profile and run the recommended action."
            });

            var profileRow = new TableLayoutPanel
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                Margin = new Padding(0, 8, 0, 0)
            };
            profileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            profileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            profileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            profileRow.Controls.Add(new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Text = "Matched profile"
            }, 0, 0);
            profileRow.Controls.Add(_profileNameLabel, 1, 0);
            profileRow.Controls.Add(_reloadConfigButton, 2, 0);
            panel.Controls.Add(profileRow);

            panel.Controls.Add(new Label
            {
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Text = $"Local computer: {Environment.MachineName}"
            });
            panel.Controls.Add(_configPathLabel);
            panel.Controls.Add(_payloadRootLabel);
            return panel;
        }

        private void LoadConfigProfiles()
        {
            UpdateProfileLabels();
        }

        private async Task ReloadSelectedConfigAsync(string statusText)
        {
            try
            {
                await ReloadSelectedConfigCoreAsync();
                _logBox.Clear();
                SetReadyStatus(statusText);
            }
            catch (JsonException ex)
            {
                // Reload is a user-triggered operation; surface the exact configuration error and leave the current profile active.
                MessageBox.Show(
                    ex.Message,
                    "OpenModulePlatform installer",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch (SystemException ex)
            {
                // Reload is a user-triggered operation; surface the exact configuration error and leave the current profile active.
                MessageBox.Show(
                    ex.Message,
                    "OpenModulePlatform installer",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private async Task ReloadSelectedConfigCoreAsync()
        {
            _config = await ReadJsonAsync<BootstrapConfig>(_configPath);
            _payloadRoot = ResolvePayloadRoot(_cli, _configPath);
            LoadValues();
            UpdateProfileLabels();
        }

        private void UpdateProfileLabels()
        {
            var profile = _configProfiles.FirstOrDefault(item =>
                item.ConfigPath.Equals(_configPath, StringComparison.OrdinalIgnoreCase));
            _profileNameLabel.Text = profile?.DisplayName ?? Path.GetFileNameWithoutExtension(_configPath);
            _configPathLabel.Text = $"Config: {_configPath}";
            _payloadRootLabel.Text = $"Payload: {_payloadRoot}";
        }

        private Control CreateActionPanel()
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                Padding = new Padding(0, 4, 0, 0)
            };

            panel.Controls.Add(_installationStatusLabel);
            panel.Controls.Add(CreatePrimaryActionPanel());

            _showAdvancedActions.Margin = new Padding(0, 8, 0, 4);
            panel.Controls.Add(_showAdvancedActions);
            _advancedActionsHost.Controls.Add(CreateAdvancedActionTabs());
            panel.Controls.Add(_advancedActionsHost);

            return panel;
        }

        private Control CreatePrimaryActionPanel()
        {
            var group = new GroupBox
            {
                Text = "Recommended action",
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(12),
                Margin = new Padding(0, 8, 0, 0)
            };
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2
            };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            _primaryActionButton.Width = 260;
            _primaryActionButton.Margin = new Padding(0, 6, 12, 6);
            panel.Controls.Add(_primaryActionButton, 0, 0);
            panel.Controls.Add(_primaryActionDescriptionLabel, 1, 0);

            _refreshPackageBeforePrimaryAction.Margin = new Padding(0, 4, 12, 4);
            panel.Controls.Add(_refreshPackageBeforePrimaryAction, 0, 1);
            panel.Controls.Add(_developerSourceStatusLabel, 1, 1);

            _quickPackageObjectRefresh.Margin = new Padding(0, 4, 12, 4);
            panel.Controls.Add(_quickPackageObjectRefresh, 0, 2);
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(850, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 7, 0, 4),
                Text = "Default: skip expensive content checks when the package/archive already has the same version. Clear this for a full same-version content verification."
            }, 1, 2);

            _refreshObjectArchiveButton.Width = 260;
            _refreshObjectArchiveButton.Margin = new Padding(0, 4, 12, 4);
            panel.Controls.Add(_refreshObjectArchiveButton, 0, 3);
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(850, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 7, 0, 4),
                Text = "Updates the local installer object archive from configured source repositories without starting an install."
            }, 1, 3);

            _refreshAndStageGlobalPackageButton.Width = 260;
            _refreshAndStageGlobalPackageButton.Margin = new Padding(0, 4, 12, 4);
            panel.Controls.Add(_refreshAndStageGlobalPackageButton, 0, 4);
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(850, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 7, 0, 4),
                Text = "One-click flow: refreshes the object archive, creates a global universal package (latest versions, no host configuration), saves it in the exports folder, and copies it to this installation's HostAgent import folder."
            }, 1, 4);

            _releaseSigning.Margin = new Padding(0, 4, 12, 4);
            panel.Controls.Add(_releaseSigning, 0, 5);

            group.Controls.Add(panel);
            return group;
        }

        private Control CreateAdvancedActionTabs()
        {
            var tabs = new TabControl
            {
                Dock = DockStyle.Top,
                Height = 230
            };
            _advancedActionTabs = tabs;

            tabs.TabPages.Add(CreateActionTab(
                "Install / update",
                "Advanced actions for full bootstrap passes or package catch-up runs.",
                [
                    (_installButton, "Runs the full bootstrap again with the matched profile. Use this for deliberate reconfiguration or repair; existing artifact folders and HostAgent service configuration may be updated."),
                    (_upgradeCompleteButton, "Adds newer or missing module definitions and missing artifacts from this package. Existing artifact folders and an existing HostAgent service are left unchanged.")
                ]));

            _packageToolsTab = CreateActionTab(
                "Package tools",
                "Package helpers for refreshing the installer object archive and creating universal package zips.",
                [
                    (_checkSourceButton, "Compares package objects and installed database state with the configured source repository manifests."),
                    (_syncPackageObjectsButton, "Copies newer or missing module definitions and already-built artifact packages into this installer package. Missing .NET artifacts can be built selectively."),
                    (_syncAllProfilePackageObjectsButton, "Materializes host-specific host configs, config overlays, widgets, and widget data for every discovered host profile. Optional repository hooks run when source roots are available, but profile source links are not required."),
                    (_importUniversalPackageButton, "Imports a universal module package zip into this installer's object archive without touching the installed OMP runtime."),
                    (_prunePackageArchiveButton, "Deletes older module definitions and artifact package zips from this installer package while keeping the latest version for each module/app slot. Files referenced by the current profile are kept."),
                    (_createUniversalPackageButton, "Creates a universal module package zip from this installer's object archive. You can choose global objects and host-specific overlays for any available host profile."),
                    (_createUpdatedInstallerPackageButton, "Starts a separate refresh process that creates a fresh installer package from source and restarts the updated installer.")
                ]);
            tabs.TabPages.Add(_packageToolsTab);

            tabs.TabPages.Add(CreateActionTab(
                "Uninstall",
                "Removal actions are intentionally separate. Read each description carefully before running them.",
                [
                    (_uninstallRuntimeButton, "Stops and removes HostAgent/runtime Windows services plus the configured IIS site and app pools. Runtime files and database objects are kept."),
                    (_cleanUninstallButton, "Does the runtime uninstall and also removes configured runtime folders, ArtifactStore, web-app folders, and service folders. The database is kept."),
                    (_fullUninstallButton, "Does the clean uninstall and removes all user objects from the configured database. The database itself is never dropped.")
                ]));

            return tabs;
        }

        private static TabPage CreateActionTab(
            string title,
            string description,
            IReadOnlyList<(Button Button, string Description)> actions)
        {
            var page = new TabPage(title)
            {
                AutoScroll = true,
                Padding = new Padding(12)
            };
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 1
            };
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(880, 0),
                ForeColor = SystemColors.GrayText,
                Text = description
            });

            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                Margin = new Padding(0, 8, 0, 0)
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            foreach (var (button, actionDescription) in actions)
            {
                AddActionRow(grid, button, actionDescription);
            }

            panel.Controls.Add(grid);
            page.Controls.Add(panel);
            return page;
        }

        private Control CreateStatusPanel()
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                Margin = new Padding(0, 10, 0, 0)
            };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));

            _statusLabel.Anchor = AnchorStyles.Left;
            _progressBar.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            panel.Controls.Add(_statusLabel, 0, 0);
            panel.Controls.Add(_progressBar, 1, 0);
            return panel;
        }

        private static void AddActionRow(TableLayoutPanel grid, Button button, string description)
        {
            var row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            button.Width = 240;
            button.Margin = new Padding(0, 4, 12, 4);
            grid.Controls.Add(button, 0, row);
            grid.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(780, 0),
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 7, 0, 4),
                Text = description
            }, 1, row);
        }

        private Control CreateSettingsTabs()
        {
            var tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(CreateTab("SQL", [
                ("sql.server", "SQL Server"),
                ("sql.database", "Database"),
                ("sql.bootstrapPortalAdminPrincipal", "Bootstrap admin principal")
            ]));
            tabs.TabPages.Add(CreateTab("Paths", [
                ("artifactStoreRoot", "ArtifactStore root"),
                ("hostAgent.installPath", "HostAgent install path"),
                ("hostAgent.localArtifactCacheRoot", "Local artifact cache"),
                ("hostAgent.webAppsRoot", "Web apps root"),
                ("hostAgent.portalPhysicalPath", "Portal physical path"),
                ("hostAgent.servicesRoot", "Services root")
            ]));
            tabs.TabPages.Add(CreateTab("HostAgent", [
                ("hostAgent.serviceName", "Service name"),
                ("hostAgent.serviceAccountName", "Service account"),
                ("hostAgent.serviceAccountPassword", "Service password"),
                ("hostAgent.serviceAppUserName", "Default service-app account"),
                ("hostAgent.serviceAppPassword", "Default service-app password"),
                ("hostAgent.hostKey", "Host key"),
                ("hostAgent.hostName", "Host name")
            ]));
            tabs.TabPages.Add(CreateTab("IIS", [
                ("hostAgent.iisSiteName", "IIS site name"),
                ("hostAgent.iisBindingProtocol", "Binding protocol"),
                ("hostAgent.iisBindingPort", "Binding port"),
                ("hostAgent.iisBindingHostHeader", "Binding host header"),
                ("hostAgent.iisAppPoolNamePrefix", "App pool name prefix"),
                ("hostAgent.iisAppPoolUserName", "App pool account"),
                ("hostAgent.iisAppPoolPassword", "App pool password")
            ]));
            tabs.TabPages.Add(CreateTab("Developer", [
                ("developerSource.sourceRoot", "Source repository roots (; separated)"),
                ("developerSource.packageConfigPath", "Package config path"),
                ("developerSource.packageOutputRoot", "Temporary package output root")
            ]));

            var optionsPage = new TabPage("Options")
            {
                AutoScroll = true,
                Padding = new Padding(12)
            };
            var options = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                AutoScroll = true,
                Padding = new Padding(0, 4, 0, 0)
            };
            options.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(820, 0),
                Text = "Choose what the bootstrapper should prepare now. HostAgent can deploy app updates later from artifacts."
            });
            options.Controls.Add(_runSql);
            options.Controls.Add(_installHostAgent);
            options.Controls.Add(_deployWebApps);
            options.Controls.Add(_ensureIisSite);
            options.Controls.Add(_includeExampleApps);
            optionsPage.Controls.Add(options);
            tabs.TabPages.Add(optionsPage);

            return tabs;
        }

        private TabPage CreateTab(string title, IReadOnlyList<(string Key, string Label)> fields)
        {
            var page = new TabPage(title)
            {
                AutoScroll = true,
                Padding = new Padding(12)
            };
            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            foreach (var (key, label) in fields)
            {
                var row = grid.RowCount++;
                grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                grid.Controls.Add(new Label
                {
                    Text = label,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Margin = new Padding(0, 8, 12, 4)
                }, 0, row);

                var box = new TextBox
                {
                    Anchor = AnchorStyles.Left | AnchorStyles.Right,
                    Width = 620,
                    ReadOnly = true,
                    Margin = new Padding(0, 4, 0, 4)
                };
                if (key.Contains("password", StringComparison.OrdinalIgnoreCase))
                {
                    box.UseSystemPasswordChar = true;
                }

                _fields[key] = box;
                grid.Controls.Add(box, 1, row);
            }

            page.Controls.Add(grid);
            return page;
        }

        private void LoadValues()
        {
            Set("sql.server", _config.Sql.Server);
            Set("sql.database", _config.Sql.Database);
            Set("sql.bootstrapPortalAdminPrincipal", _config.Sql.BootstrapPortalAdminPrincipal);
            Set("artifactStoreRoot", _config.ArtifactStoreRoot);
            Set("hostAgent.serviceName", _config.HostAgent.ServiceName);
            Set("hostAgent.serviceAccountName", _config.HostAgent.ServiceAccountName);
            Set("hostAgent.serviceAccountPassword", _config.HostAgent.ServiceAccountPassword);
            Set("hostAgent.serviceAppUserName", _config.HostAgent.ServiceAppUserName);
            Set("hostAgent.serviceAppPassword", _config.HostAgent.ServiceAppPassword);
            Set("hostAgent.installPath", _config.HostAgent.InstallPath);
            Set("hostAgent.localArtifactCacheRoot", _config.HostAgent.LocalArtifactCacheRoot);
            Set("hostAgent.hostKey", _config.HostAgent.HostKey);
            Set("hostAgent.hostName", _config.HostAgent.HostName);
            Set("hostAgent.iisSiteName", _config.HostAgent.IisSiteName);
            Set("hostAgent.iisBindingProtocol", _config.HostAgent.IisBindingProtocol);
            Set("hostAgent.iisBindingPort", _config.HostAgent.IisBindingPort.ToString());
            Set("hostAgent.iisBindingHostHeader", _config.HostAgent.IisBindingHostHeader);
            Set("hostAgent.webAppsRoot", _config.HostAgent.WebAppsRoot);
            Set("hostAgent.portalPhysicalPath", _config.HostAgent.PortalPhysicalPath);
            Set("hostAgent.iisAppPoolNamePrefix", _config.HostAgent.IisAppPoolNamePrefix);
            Set("hostAgent.iisAppPoolUserName", _config.HostAgent.IisAppPoolUserName);
            Set("hostAgent.iisAppPoolPassword", _config.HostAgent.IisAppPoolPassword);
            Set("hostAgent.servicesRoot", _config.HostAgent.ServicesRoot);
            Set(
                "developerSource.sourceRoot",
                string.IsNullOrWhiteSpace(_config.DeveloperSource.SourceRoot)
                    ? ResolveDeveloperSourceRoot(throwIfMissing: false) ?? string.Empty
                    : _config.DeveloperSource.SourceRoot);
            Set("developerSource.packageConfigPath", _config.DeveloperSource.PackageConfigPath);
            Set("developerSource.packageOutputRoot", _config.DeveloperSource.PackageOutputRoot);

            _runSql.Checked = _config.Sql.Enabled;
            _installHostAgent.Checked = _config.HostAgent.Enabled;
            _deployWebApps.Checked = _config.HostAgent.DeployWebApps;
            _ensureIisSite.Checked = _config.HostAgent.EnsureIisSite;
            _includeExampleApps.Checked = _config.IncludeExampleApps;

            RefreshInstallerState();
        }

        private void ApplyValues()
        {
            _config.Sql.Server = Get("sql.server");
            _config.Sql.Database = Get("sql.database");
            _config.Sql.BootstrapPortalAdminPrincipal = Get("sql.bootstrapPortalAdminPrincipal");
            _config.ArtifactStoreRoot = Get("artifactStoreRoot");
            _config.HostAgent.ServiceName = Get("hostAgent.serviceName");
            _config.HostAgent.ServiceAccountName = Get("hostAgent.serviceAccountName");
            _config.HostAgent.ServiceAccountPassword = Get("hostAgent.serviceAccountPassword");
            _config.HostAgent.ServiceAppUserName = Get("hostAgent.serviceAppUserName");
            _config.HostAgent.ServiceAppPassword = Get("hostAgent.serviceAppPassword");
            _config.HostAgent.InstallPath = Get("hostAgent.installPath");
            _config.HostAgent.LocalArtifactCacheRoot = Get("hostAgent.localArtifactCacheRoot");
            _config.HostAgent.HostKey = Get("hostAgent.hostKey");
            _config.HostAgent.HostName = Get("hostAgent.hostName");
            _config.HostAgent.IisSiteName = Get("hostAgent.iisSiteName");
            _config.HostAgent.IisBindingProtocol = Get("hostAgent.iisBindingProtocol");
            _config.HostAgent.IisBindingPort = int.TryParse(Get("hostAgent.iisBindingPort"), out var port) ? port : 80;
            _config.HostAgent.IisBindingHostHeader = Get("hostAgent.iisBindingHostHeader");
            _config.HostAgent.WebAppsRoot = Get("hostAgent.webAppsRoot");
            _config.HostAgent.PortalPhysicalPath = Get("hostAgent.portalPhysicalPath");
            _config.HostAgent.IisAppPoolNamePrefix = Get("hostAgent.iisAppPoolNamePrefix");
            _config.HostAgent.IisAppPoolUserName = Get("hostAgent.iisAppPoolUserName");
            _config.HostAgent.IisAppPoolPassword = Get("hostAgent.iisAppPoolPassword");
            _config.HostAgent.ServicesRoot = Get("hostAgent.servicesRoot");
            _config.DeveloperSource.SourceRoot = Get("developerSource.sourceRoot");
            _config.DeveloperSource.PackageConfigPath = Get("developerSource.packageConfigPath");
            _config.DeveloperSource.PackageOutputRoot = Get("developerSource.packageOutputRoot");

            _config.Sql.Enabled = _runSql.Checked;
            _config.HostAgent.Enabled = _installHostAgent.Checked;
            _config.HostAgent.DeployWebApps = _deployWebApps.Checked;
            _config.HostAgent.EnsureIisSite = _ensureIisSite.Checked;
            _config.IncludeExampleApps = _includeExampleApps.Checked;
        }

        private void RefreshInstallerState()
        {
            var hadDeveloperSource = _hasDeveloperSource;
            _hasExistingInstallation = DetectExistingInstallation(out var installationDetails);
            _hasDeveloperSource = HasDeveloperSourceAvailable(out var developerSourceDetails);

            if (_hasExistingInstallation)
            {
                _installationStatusLabel.ForeColor = Color.DarkGreen;
                _installationStatusLabel.Text = "Current status: an existing OpenModulePlatform installation was detected.";
                _primaryActionButton.Text = "Upgrade existing installation";
                _primaryActionDescriptionLabel.Text =
                    "Applies newer or missing module packages, artifact packages and host-role topology data from this installer package. HostAgent is installed only if the configured service is missing.";
            }
            else
            {
                _installationStatusLabel.ForeColor = Color.DarkOrange;
                _installationStatusLabel.Text = "Current status: no existing OpenModulePlatform installation was detected.";
                _primaryActionButton.Text = "Install OpenModulePlatform";
                _primaryActionDescriptionLabel.Text =
                    "Runs the initial SQL bootstrap, prepares ArtifactStore, standard host roles, package-library objects, and HostAgent for this computer.";
            }

            if (!string.IsNullOrWhiteSpace(installationDetails))
            {
                _primaryActionDescriptionLabel.Text += Environment.NewLine + installationDetails;
            }

            _developerSourceStatusLabel.Text = _hasDeveloperSource
                ? "Developer source repositories are available. The checked option refreshes the installer package before the main action."
                : "Developer source repositories are not available for this profile. Package refresh options are disabled.";
            _refreshPackageBeforePrimaryAction.Visible = _hasDeveloperSource;
            _refreshPackageBeforePrimaryAction.Enabled = _hasDeveloperSource;
            if (_hasDeveloperSource != hadDeveloperSource)
            {
                // The primary action calls this method before it reads the option, so the default
                // may only be applied when availability changes. Otherwise it replaces the
                // operator's choice.
                _refreshPackageBeforePrimaryAction.Checked = _hasDeveloperSource;
            }

            _refreshObjectArchiveButton.Visible = _hasDeveloperSource;
            _refreshObjectArchiveButton.Enabled = _hasDeveloperSource;
            _refreshAndStageGlobalPackageButton.Visible = _hasDeveloperSource;
            _refreshAndStageGlobalPackageButton.Enabled = _hasDeveloperSource;
            _quickPackageObjectRefresh.Visible = _hasDeveloperSource || _hasExistingInstallation;
            _quickPackageObjectRefresh.Enabled = _hasDeveloperSource || _hasExistingInstallation;
            _releaseSigning.Visible = _quickPackageObjectRefresh.Visible;
            _releaseSigning.Enabled = _quickPackageObjectRefresh.Enabled;
            _developerSourceStatusLabel.ForeColor = _hasDeveloperSource ? Color.DarkGreen : SystemColors.GrayText;
            _developerSourceStatusLabel.Text += string.IsNullOrWhiteSpace(developerSourceDetails)
                ? string.Empty
                : Environment.NewLine + developerSourceDetails;

            UpdatePackageToolsVisibility();
        }

        private void UpdatePackageToolsVisibility()
        {
            if (_advancedActionTabs is null || _packageToolsTab is null)
            {
                return;
            }

            var containsPackageTools = _advancedActionTabs.TabPages.Contains(_packageToolsTab);
            if (!containsPackageTools)
            {
                var insertIndex = Math.Min(1, _advancedActionTabs.TabPages.Count);
                _advancedActionTabs.TabPages.Insert(insertIndex, _packageToolsTab);
            }

            _checkSourceButton.Enabled = _hasDeveloperSource;
            _syncPackageObjectsButton.Enabled = _hasDeveloperSource;
            _syncAllProfilePackageObjectsButton.Enabled = _configProfiles.Count > 0;
            _importUniversalPackageButton.Enabled = true;
            _prunePackageArchiveButton.Enabled = HasPackageArchivePruneRoots();
            _createUpdatedInstallerPackageButton.Enabled = _hasDeveloperSource;
            _createUniversalPackageButton.Enabled = HasUniversalPackageCandidates();
        }

        private bool DetectExistingInstallation(out string details)
        {
            var findings = new List<string>();

            if (OperatingSystem.IsWindows()
                && !string.IsNullOrWhiteSpace(_config.HostAgent.ServiceName)
                && ServiceExists(_config.HostAgent.ServiceName))
            {
                findings.Add($"HostAgent service '{_config.HostAgent.ServiceName}' exists.");
            }

            if (!string.IsNullOrWhiteSpace(_config.HostAgent.PortalPhysicalPath))
            {
                var portalDll = Path.Join(
                    Path.GetFullPath(_config.HostAgent.PortalPhysicalPath),
                    "OpenModulePlatform.Portal.dll");
                if (File.Exists(portalDll))
                {
                    findings.Add($"Portal files exist at '{_config.HostAgent.PortalPhysicalPath}'.");
                }
            }

            if (OperatingSystem.IsWindows()
                && !string.IsNullOrWhiteSpace(_config.HostAgent.IisSiteName)
                && IisSiteExists(_config.HostAgent.IisSiteName))
            {
                findings.Add($"IIS site '{_config.HostAgent.IisSiteName}' exists.");
            }

            details = findings.Count == 0
                ? string.Empty
                : "Detected: " + string.Join(" ", findings);
            return findings.Count > 0;
        }

        private static bool IisSiteExists(string siteName)
        {
            var appCmdPath = TryGetAppCmdPath();
            return !string.IsNullOrWhiteSpace(appCmdPath)
                && RunProcess(appCmdPath, ["list", "site", $"/name:{siteName.Trim()}"], throwOnFailure: false).ExitCode == 0;
        }

        private bool HasDeveloperSourceAvailable(out string details)
        {
            try
            {
                var roots = ResolveDeveloperSourceRoots(throwIfMissing: false);
                details = roots.Count == 0
                    ? string.Empty
                    : "Source roots: " + string.Join("; ", roots);
                return roots.Count > 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                details = ex.Message;
                return false;
            }
        }

        private async Task RunPrimaryActionAsync()
        {
            ApplyValues();
            RefreshInstallerState();

            var actionName = _hasExistingInstallation
                ? "upgrade the existing OpenModulePlatform installation"
                : "install OpenModulePlatform";
            var refreshPackage = _hasDeveloperSource && _refreshPackageBeforePrimaryAction.Checked;
            var packageWarnings = refreshPackage
                ? []
                : GetPackageReadinessWarnings();
            if (!ConfirmPrimaryAction(actionName, refreshPackage, packageWarnings))
            {
                return;
            }

            await RunGuiOperationAsync(
                _hasExistingInstallation
                    ? "Upgrading existing OpenModulePlatform installation..."
                    : "Installing OpenModulePlatform...",
                _hasExistingInstallation ? "Upgrade completed." : "Installation completed.",
                _hasExistingInstallation ? "Upgrade did not complete." : "Installation did not complete.",
                _hasExistingInstallation ? "Upgrade failed." : "Installation failed.",
                async () =>
                {
                    if (refreshPackage)
                    {
                        var refreshExitCode = await RefreshInstallerPackageObjectsForPrimaryActionAsync();
                        if (refreshExitCode != 0)
                        {
                            return refreshExitCode;
                        }
                    }

                    return _hasExistingInstallation
                        ? await RunUpgradeOrCompleteAsync(
                            _config,
                            _configPath,
                            _payloadRoot,
                            _payloadZipPath,
                            trustVersionNumbers: _quickPackageObjectRefresh.Checked)
                        : await RunBootstrapAsync(
                            _config,
                            _configPath,
                            _payloadRoot,
                            _payloadZipPath,
                            yes: true);
                });

            RefreshInstallerState();
        }

        private async Task<int> RefreshInstallerPackageObjectsForPrimaryActionAsync()
        {
            Console.WriteLine("> Refresh installer package objects from source");
            var result = await SyncDeveloperPackageObjectsCoreAsync(
                quickMode: _quickPackageObjectRefresh.Checked);
            foreach (var line in result.Lines)
            {
                Console.WriteLine(line);
            }

            if (result.ConfigUpdated)
            {
                Console.WriteLine("> Configuration targets were updated in memory for this run. Package-object sync does not rewrite tracked host config files.");
            }

            if (result.HasWarnings)
            {
                Console.WriteLine("> Package object refresh had warnings. The main installation action was not started.");
                return 1;
            }

            Console.WriteLine("> Package object refresh completed.");
            return 0;
        }

        private bool ConfirmPrimaryAction(
            string actionName,
            bool refreshPackage,
            IReadOnlyList<string> packageWarnings)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"This will {actionName} using the matched profile.");
            builder.AppendLine();
            builder.AppendLine($"Profile: {(_configProfiles.FirstOrDefault(profile => profile.ConfigPath.Equals(_configPath, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? Path.GetFileName(_configPath))}");
            builder.AppendLine($"Computer: {Environment.MachineName}");
            builder.AppendLine($"Config: {_configPath}");
            builder.AppendLine($"SQL target: {_config.Sql.Server}/{_config.Sql.Database}");
            builder.AppendLine($"ArtifactStore: {ValueOrPlaceholder(_config.ArtifactStoreRoot)}");
            builder.AppendLine($"HostAgent service: {ValueOrPlaceholder(_config.HostAgent.ServiceName)}");
            builder.AppendLine($"HostAgent install path: {ValueOrPlaceholder(_config.HostAgent.InstallPath)}");
            builder.AppendLine($"IIS site: {ValueOrPlaceholder(_config.HostAgent.IisSiteName)}");
            builder.AppendLine($"Portal path: {ValueOrPlaceholder(_config.HostAgent.PortalPhysicalPath)}");
            builder.AppendLine();
            builder.AppendLine(refreshPackage
                ? "Before the main action, the installer package will be refreshed from the configured source repositories. Warnings stop the main action so package problems can be reviewed first."
                : "The installer package will be used as-is.");
            if (refreshPackage || _hasExistingInstallation)
            {
                builder.AppendLine(_quickPackageObjectRefresh.Checked
                    ? "Fast mode is enabled: same-version objects are trusted by version and expensive content checks are skipped."
                    : "Fast mode is disabled: same-version objects are verified by content where the installer supports it.");
            }
            if (packageWarnings.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("Package readiness warning:");
                foreach (var warning in packageWarnings.Take(12))
                {
                    builder.AppendLine("  - " + warning);
                }

                if (packageWarnings.Count > 12)
                {
                    builder.AppendLine($"  - ...and {packageWarnings.Count - 12} more missing package file(s).");
                }

                builder.AppendLine();
                builder.AppendLine("Enable package refresh from source on developer machines, or use a full package that already contains the generated files.");
            }
            builder.AppendLine();
            builder.Append("Continue?");

            return MessageBox.Show(
                builder.ToString(),
                "Confirm OpenModulePlatform action",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private IReadOnlyList<string> GetPackageReadinessWarnings()
        {
            var warnings = new List<string>();
            void AddMissingPackageFile(string label, string relativePath)
            {
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    return;
                }

                try
                {
                    var path = ResolvePackagePath(relativePath);
                    if (!File.Exists(path))
                    {
                        warnings.Add($"{label} is missing: {relativePath}");
                    }
                }
                catch (InvalidOperationException ex)
                {
                    warnings.Add($"{label} cannot be resolved: {ex.Message}");
                }
            }

            if (_config.Sql.Enabled)
            {
                foreach (var script in _config.Sql.Scripts.Where(static script => script.Enabled))
                {
                    AddMissingPackageFile("SQL script", script.Path);
                }
            }

            foreach (var artifact in _config.Artifacts)
            {
                AddMissingPackageFile("Artifact package", artifact.Source);
            }

            if (_config.HostAgent.Enabled)
            {
                AddMissingPackageFile("HostAgent package", _config.HostAgent.PackagePath);
            }

            return warnings;
        }

        private async Task InstallAsync()
        {
            ApplyValues();
            await RunGuiOperationAsync(
                "Installing or updating OpenModulePlatform...",
                "Installation completed.",
                "Installation did not complete.",
                "Installation failed.",
                () => RunBootstrapAsync(
                    _config,
                    _configPath,
                    _payloadRoot,
                    _payloadZipPath,
                    yes: true));
        }

        private async Task UpgradeOrCompleteAsync()
        {
            ApplyValues();
            var confirmation = MessageBox.Show(
                "This adds newer or missing module definitions and missing artifact folders from the selected package. It does not run the full SQL bootstrap and it does not reinstall artifact folders or HostAgent when they already exist."
                + Environment.NewLine
                + Environment.NewLine
                + (_quickPackageObjectRefresh.Checked
                    ? "Fast mode is enabled: same-version objects are trusted by version."
                    : "Fast mode is disabled: same-version objects are verified by content where possible.")
                + Environment.NewLine
                + Environment.NewLine
                + "Continue?",
                "Upgrade / complete",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            await RunGuiOperationAsync(
                "Upgrading or completing OpenModulePlatform package objects...",
                "Upgrade/complete completed.",
                "Upgrade/complete did not complete.",
                "Upgrade/complete failed.",
                () => RunUpgradeOrCompleteAsync(
                    _config,
                    _configPath,
                    _payloadRoot,
                    _payloadZipPath,
                    trustVersionNumbers: _quickPackageObjectRefresh.Checked));
        }

        private async Task CheckDeveloperSourceAsync()
        {
            ApplyValues();
            await RunGuiOperationAsync(
                "Checking developer source objects...",
                "Developer source check completed. Review the log for details.",
                "Developer source check did not complete.",
                "Developer source check failed.",
                async () =>
                {
                    var result = await CheckDeveloperSourceStatusAsync();
                    foreach (var line in result.Lines)
                    {
                        Console.WriteLine(line);
                    }

                    return 0;
                });
        }

        private async Task SyncDeveloperPackageObjectsAsync()
        {
            ApplyValues();
            var confirmation = MessageBox.Show(
                "This updates this installer package with newer or missing module definition JSON files and artifact package zips. Existing package zips are reused first. If a .NET artifact package is missing, only that component project is published and packaged. Non-.NET packages still need to exist in ArtifactArchive or the source artifacts folder."
                + Environment.NewLine
                + Environment.NewLine
                + (_quickPackageObjectRefresh.Checked
                    ? "Fast mode is enabled: same-version objects are trusted by version."
                    : "Fast mode is disabled: same-version objects are verified by content where possible.")
                + Environment.NewLine
                + Environment.NewLine
                + "Continue?",
                "Sync package objects",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            await RunGuiOperationAsync(
                "Syncing developer package objects...",
                "Package object sync completed.",
                "Package object sync completed with warnings. Review the log for details.",
                "Package object sync failed.",
                async () =>
                {
                    var result = await SyncDeveloperPackageObjectsCoreAsync(
                        quickMode: _quickPackageObjectRefresh.Checked,
                        releaseSigning: _releaseSigning.Checked);
                    foreach (var line in result.Lines)
                    {
                        Console.WriteLine(line);
                    }

                    if (result.ConfigUpdated)
                    {
                        Console.WriteLine("> Configuration targets were updated in memory for this run. Package-object sync does not rewrite tracked host config files.");
                    }

                    return result.HasWarnings ? 1 : 0;
                });
        }

        private async Task RefreshAndStageGlobalUniversalPackageAsync()
        {
            ApplyValues();
            var importRoot = ResolveHostAgentArtifactImportPath();
            var importSummary = string.IsNullOrWhiteSpace(importRoot)
                ? "No HostAgent artifact import path is configured for this profile, so the package zip is only written to the exports folder."
                : $"The package zip is written to the exports folder and copied to this installation's HostAgent import folder: {importRoot}";
            var confirmation = MessageBox.Show(
                "This refreshes the installer object archive from the configured source repositories and then creates a global universal package (latest versions, no host configuration)."
                + Environment.NewLine
                + Environment.NewLine
                + importSummary
                + Environment.NewLine
                + Environment.NewLine
                + (_quickPackageObjectRefresh.Checked
                    ? "Fast mode is enabled: same-version objects are trusted by version."
                    : "Fast mode is disabled: same-version objects are verified by content where possible.")
                + Environment.NewLine
                + Environment.NewLine
                + "Continue?",
                "Refresh and stage global package",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            await RunGuiOperationAsync(
                "Refreshing object archive and staging global universal package...",
                "Global universal package created and staged for import.",
                "Refresh and stage completed with warnings. Review the log for details.",
                "Refresh and stage failed.",
                async () => (await RefreshAndStageGlobalPackageCoreAsync(
                    progress: null,
                    quickMode: _quickPackageObjectRefresh.Checked,
                    releaseSigning: _releaseSigning.Checked)).ExitCode);
        }

        /// <summary>
        /// Outcome of one refresh-and-stage run.
        /// </summary>
        internal sealed record RefreshAndStagePackageResult(
            int ExitCode,
            string? PackagePath,
            int ItemCount,
            string? StagedPath,
            bool ImportEnabled,
            bool Imported);

        /// <summary>
        /// The one implementation of "refresh + stage global package".
        /// </summary>
        /// <remarks>
        /// "Refresh" here means updating the installer's data folder (data/global,
        /// data/hosts) from the configured source repositories — NOT rebuilding the
        /// installer binaries, which is the separate --refresh-installer-package
        /// operation. The GUI button, the CLI verb --refresh-and-stage-package and
        /// the AI Orchestrator all funnel through THIS method so a refresh behaves
        /// identically on every surface. The import folder is resolved from the host
        /// profile, so running it on a host always stages into that host's folder.
        /// </remarks>
        internal async Task<RefreshAndStagePackageResult> RefreshAndStageGlobalPackageCoreAsync(
            Action<string>? progress = null,
            bool quickMode = true,
            bool skipRefresh = false,
            int waitForImportSeconds = 0,
            bool releaseSigning = false)
        {
            void Report(string message)
            {
                if (progress is null)
                {
                    Console.WriteLine(message);
                }
                else
                {
                    progress(message);
                }
            }

            if (!GlobalPackageRetention.TryResolveKeepCount(
                    _config,
                    out var keepGlobalPackages,
                    out var retentionConfigError))
            {
                Report($"> Refusing to refresh and stage: {retentionConfigError}");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }

            // The release identity gate and component signing run inside the
            // refresh (SyncDeveloperPackageObjectsCoreAsync): skipping it in a
            // signed run would stage content the release never gated or signed.
            // The CLI refuses this combination during argument validation and
            // the GUI never passes skipRefresh with release signing; this guards
            // every other caller of this core method the same way.
            if (skipRefresh && releaseSigning)
            {
                throw new InvalidOperationException("--release-signing cannot be combined with --skip-refresh: the release identity gate and component signing run during the refresh, so skipping it would stage unverified content. Run --refresh-and-stage-package --release-signing without --skip-refresh.");
            }

            // A runner that is older than the installer sources measures and gates with old
            // rules; see RunnerSourceStamp. When the refresh runs, the OpenModulePlatform
            // source repository is fast-forwarded through the same locked update step the
            // refresh uses BEFORE the runner is compared: a clone that is behind origin
            // otherwise refuses a runner built from origin, and the refresh that would
            // update the clone never runs. Checked before anything is refreshed or built.
            using var total = new PackageTiming("refresh-and-stage", Report);
            var runnerFreshness = PackageTiming.Measure("runner-source-check", () => RunnerSourceStamp.RefreshSourcesAndEvaluate(
                Environment.ProcessPath,
                _payloadRoot,
                RunnerSourceStamp.FindRepositoryRoot(ResolveDeveloperSourceRoots(throwIfMissing: false)),
                skipRefresh,
                repositoryRoot => PullDeveloperSourceRepositories(
                    [repositoryRoot],
                    message => Report("> " + message),
                    message => Report("> " + message),
                    throwOnFailure: false),
                message => Report("> " + message)));
            Report("> " + runnerFreshness.Message);
            if (runnerFreshness.Refuse)
            {
                Report("> Refusing to refresh and stage with this runner. The universal package was not created.");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }

            var importRoot = ResolveHostAgentArtifactImportPath();
            var signing = BeginComponentSigning(releaseSigning, Report);
            var persistConfigTargets = false;

            // ---- Step 1: refresh the installer data folder from all source repos ----
            if (skipRefresh)
            {
                Report("> Step 1/3 refresh SKIPPED; building from the existing installer data folder.");
            }
            else
            {
                Report("> Step 1/3 refresh: updating the installer data folder from the configured source repositories.");
                var sync = await PackageTiming.MeasureAsync("refresh", () =>
                    SyncDeveloperPackageObjectsCoreAsync(progress, quickMode, signing));
                foreach (var line in sync.Lines)
                {
                    Report(line);
                }

                if (sync.ConfigUpdated)
                {
                    persistConfigTargets = true;
                    Report("> Configuration targets were updated in memory; they are written back to the host profile config after a successful stage.");
                }

                if (sync.HasWarnings)
                {
                    Report("> Package object refresh had warnings. The universal package was not created.");
                    return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
                }
            }

            // ---- Step 2: build the global universal package (latest versions only) ----
            Report("> Step 2/3 build: creating the global universal package from the installer data folder.");
            // Retired artifacts (no matching entry in the module definition that
            // ships in the same package) are left out here, inside the one
            // core every refresh-and-stage surface shares, so full and fast,
            // GUI and command line all build the same package.
            var candidates = await PackageTiming.MeasureAsync("candidate-collection", () =>
                CollectGlobalPackageCandidatesAsync(_payloadRoot, message => Report("> " + message)));
            if (candidates.Count == 0)
            {
                Report("> No global package objects were found in the object archive; nothing to package.");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }

            // ---- Pre-build gate: package library definitions vs configured source repositories ----
            // The sync step updates library definitions from the sources, but the
            // package build is where an outdated definition becomes shipping
            // content (--skip-refresh, or a library file the sync loop cannot
            // reach, such as one left behind by a renamed definition file). A
            // package that would carry a definition older than its source is
            // refused here rather than staged.
            PackageLibraryDefinitionGateReport? libraryGate;
            try
            {
                libraryGate = await PackageTiming.MeasureAsync("library-gate", TryEvaluatePackageLibraryGateAsync);
            }
            catch (Exception ex) when (ex is IOException or JsonException or SystemException)
            {
                // Absence of a measurement must never read as a passing measurement.
                Report($"> Refusing to build: the package-library definition gate could not read the configured sources ({ex.Message}).");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }

            if (libraryGate is not null)
            {
                foreach (var line in libraryGate.Describe())
                {
                    Report("> " + line.TrimStart());
                }

                if (libraryGate.BlockingCount > 0)
                {
                    Report(
                        "> Refusing to build the universal package: module definition file(s) in the package library are older "
                        + "than their source repositories, duplicated, unreadable, or declared by an incomplete source manifest entry. The package would ship outdated or unverified definitions.");
                    return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
                }
            }

            // UTC, like the other package versions: local time repeats an hour every autumn.
            // Packages written before the switch carry local-time versions up to two hours
            // ahead of UTC, so the version is raised past every existing one instead of
            // colliding with or sorting below a package already built today.
            var exportsRoot = Path.Join(_payloadRoot, "exports");
            Directory.CreateDirectory(exportsRoot);
            var knownPackageFolders = new List<string> { exportsRoot };
            if (!string.IsNullOrWhiteSpace(importRoot))
            {
                knownPackageFolders.Add(importRoot);
                knownPackageFolders.Add(ResolveHostAgentImportArchivePath(importRoot, "ProcessedPath", "processed"));
                knownPackageFolders.Add(ResolveHostAgentImportArchivePath(importRoot, "FailedPath", "failed"));
            }

            var version = NextAutomaticUniversalPackageVersion(DateTime.UtcNow, knownPackageFolders);
            var outputPath = Path.Join(exportsRoot, AutomaticUniversalPackageFileName(version));
            if (File.Exists(outputPath))
            {
                // The version is chosen past every existing package, so this only happens
                // on a race with another build. Never replace a package silently.
                Report($"> Refusing to build: {outputPath} already exists and would be overwritten.");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }
            var request = new UniversalPackageBuildRequest(
                "omp-universal",
                version,
                "OpenModulePlatform universal package",
                "Global package created by the refresh-and-stage action.",
                HostKey: null,
                "No target host (global package)",
                outputPath,
                candidates);
            UniversalPackageBuildResult result;
            try
            {
                using var write = new PackageTiming("package-write");
                result = CreateUniversalPackageZip(request, message => Report("> Warning: " + message), signing);
            }
            catch (OutputFileExistsException ex)
            {
                // Another build created the same name after the check above.
                Report($"> Refusing to build: {ex.Message}");
                return new RefreshAndStagePackageResult(1, null, 0, null, false, false);
            }

            Report($"> Universal module package: {result.PackagePath}");
            Report($"> Items: {result.ItemCount}");

            // ---- Pre-stage gate: the registered content must not contradict the package ----
            // The host agent import identifies an artifact by app, version, package
            // type and target, and rejects one whose content SHA-256 differs from
            // omp.Artifacts.Sha256 under that identity. The gate measures every
            // artifact package in the built universal package with the import's own
            // extractor and hash, so it refuses exactly what the import would refuse.
            //
            // It used to be fed the developer source status 'DIFF' as its content
            // signal. That status comes from CompareInstalledVersion and means "the
            // source version is OLDER than the installed one" - never "same version,
            // different content" - so same-version content changes passed the gate
            // and were only caught by the import.
            var preStageMeasurement = await PackageTiming.MeasureAsync("pre-stage-content-check", () =>
                MeasurePreStageArtifactContentAsync(result.PackagePath));
            var preStageVerdict = PackageTiming.Measure("pre-stage-version-gate", () =>
                PreStageVersionGate.Evaluate(
                    preStageMeasurement.Components,
                    preStageMeasurement.DatabaseChecked,
                    preStageMeasurement.DatabaseFailure));
            Report(
                $"> Pre-stage content check: {preStageMeasurement.Components.Count} artifact package(s), "
                + $"{preStageMeasurement.Components.Count(component => !string.IsNullOrWhiteSpace(component.PackageSha256))} "
                + "compared with the SHA-256 already registered under the same version.");

            if (!preStageVerdict.MayProceed)
            {
                foreach (var line in preStageVerdict.Message.Split(Environment.NewLine))
                {
                    Report("> " + line);
                }

                return new RefreshAndStagePackageResult(1, result.PackagePath, result.ItemCount, null, false, false);
            }

            // ---- Step 3: stage into THIS host's HostAgent import folder ----
            if (string.IsNullOrWhiteSpace(importRoot))
            {
                Report("> WARN: HostAgent:ArtifactZipImport:ImportPath is not configured for this profile; the package was not staged for import.");
                return new RefreshAndStagePackageResult(1, result.PackagePath, result.ItemCount, null, false, false);
            }

            var importTarget = StageGlobalPackage(outputPath, importRoot, keepGlobalPackages, Report);
            if (importTarget is null)
            {
                return new RefreshAndStagePackageResult(1, result.PackagePath, result.ItemCount, null, false, false);
            }

            var importEnabled = IsHostAgentArtifactImportEnabled();
            if (!importEnabled)
            {
                Report("> Note: HostAgent:ArtifactZipImport:IsEnabled is false in this profile, so the HostAgent will not pick the file up until import is enabled.");
            }

            // ---- Optional follow-up: watch the HostAgent consume the package ----
            var imported = false;
            if (waitForImportSeconds > 0)
            {
                using var wait = new PackageTiming("import-wait");
                imported = await WaitForHostAgentImportAsync(
                    importRoot,
                    importTarget,
                    waitForImportSeconds,
                    Report,
                    ResolveHostAgentImportArchivePath(importRoot, "ProcessedPath", "processed"),
                    ResolveHostAgentImportArchivePath(importRoot, "FailedPath", "failed"));
                if (!imported)
                {
                    return new RefreshAndStagePackageResult(1, result.PackagePath, result.ItemCount, importTarget, importEnabled, false);
                }
            }

            // ---- Persist the normalized artifact targets into the host profile config ----
            // Only after the whole chain succeeded (build + stage + import when awaited):
            // the tracked config should describe versions that actually shipped. A write
            // failure must be LOUD but must not turn a completed import into a failure —
            // the source-status view simply keeps reporting the rows until the next run.
            if (persistConfigTargets)
            {
                // Best-effort persistence: the write may fail for any reason and must only
                // warn, so its task is awaited settled and the failure read back without a catch.
                var persist = WriteSyncedArtifactTargetsIntoConfigAsync(_configPath, _config);
                await WhenSettledAsync(persist);
                if (FailureOf(persist) is not { } ex)
                {
                    Report($"> Updated host profile config with synced artifact targets: {_configPath}");
                }
                else
                {
                    Report($"> WARN: could not persist artifact targets to {_configPath} ({ex.Message}) — the developer source-status view will keep reporting these rows.");
                }
            }

            return new RefreshAndStagePackageResult(0, result.PackagePath, result.ItemCount, importTarget, importEnabled, imported);
        }

        /// <summary>
        /// Waits for the running HostAgent to consume a staged package, reporting
        /// whether it landed in processed/ or failed/.
        /// </summary>
        private static async Task<bool> WaitForHostAgentImportAsync(
            string importRoot,
            string importTarget,
            int waitSeconds,
            Action<string> report,
            string processedRoot,
            string failedRoot)
        {
            report($"> Waiting up to {waitSeconds}s for the HostAgent to import the package...");
            var fileName = Path.GetFileName(importTarget);
            var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (!File.Exists(importTarget))
                {
                    var failed = FindImportOutcomeFile(failedRoot, fileName);
                    if (failed is not null)
                    {
                        report($"> Import FAILED: the HostAgent moved the package to {failed}");
                        return false;
                    }

                    var processed = FindImportOutcomeFile(processedRoot, fileName);
                    if (processed is not null)
                    {
                        report($"> Import completed: the HostAgent moved the package to {processed}");
                        return true;
                    }

                    // The package left the import folder but turned up in neither archive.
                    // That is not evidence of a successful import, and reporting it as one
                    // let a rejected deploy exit 0 (R7-G6).
                    report($"> Import result UNKNOWN: the package left the import folder but was not found in {processedRoot} or {failedRoot}. Check the HostAgent log and its configured ProcessedPath/FailedPath.");
                    return false;
                }

                await Task.Delay(TimeSpan.FromSeconds(5));
            }

            report("> The package is still in the import folder after the wait. The HostAgent may be busy, stopped, or import may be disabled.");
            return false;
        }

        private static string? FindImportOutcomeFile(string directory, string stagedFileName)
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            try
            {
                // The HostAgent archives the file under a timestamp-prefixed name.
                return Directory
                    .EnumerateFiles(directory, "*" + stagedFileName, SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private string ResolveHostAgentArtifactImportPath()
        {
            var artifactZipImport = GetJsonObjectProperty(
                GetJsonObjectProperty(_config.HostAgent.AppSettings, "HostAgent"),
                "ArtifactZipImport");
            var importPath = GetJsonStringProperty(artifactZipImport, "ImportPath");
            // An unresolved {placeholder} means the profile never substituted a
            // real path; staging into it would create a literal brace folder.
            return importPath.Contains('{', StringComparison.Ordinal)
                ? string.Empty
                : importPath;
        }

        /// <summary>
        /// Resolves the configured processed/failed archive path, falling back to the
        /// default subfolder of the import root when the profile does not set one.
        /// </summary>
        /// <remarks>
        /// ProcessedPath and FailedPath are first-class HostAgent settings and are honoured
        /// everywhere else in the toolchain. Hardcoding importRoot\processed and
        /// importRoot\failed meant that on a profile pointing them elsewhere both lookups
        /// came back empty and the wait reported "Import completed: the package left the
        /// import folder" for a deploy the HostAgent had rejected (R7-G6).
        /// </remarks>
        private string ResolveHostAgentImportArchivePath(string importRoot, string settingName, string defaultFolderName)
        {
            var artifactZipImport = GetJsonObjectProperty(
                GetJsonObjectProperty(_config.HostAgent.AppSettings, "HostAgent"),
                "ArtifactZipImport");
            var configured = GetJsonStringProperty(artifactZipImport, settingName);
            if (!string.IsNullOrWhiteSpace(configured) && !configured.Contains('{', StringComparison.Ordinal))
            {
                return configured;
            }

            return string.IsNullOrWhiteSpace(importRoot)
                ? string.Empty
                : Path.Join(importRoot, defaultFolderName);
        }

        private bool IsHostAgentArtifactImportEnabled()
        {
            var artifactZipImport = GetJsonObjectProperty(
                GetJsonObjectProperty(_config.HostAgent.AppSettings, "HostAgent"),
                "ArtifactZipImport");
            return GetJsonObjectProperty(artifactZipImport, "IsEnabled") is JsonValue value
                && value.TryGetValue<bool>(out var enabled)
                && enabled;
        }

        private async Task SyncAllProfilePackageObjectsAsync()
        {
            ApplyValues();
            var confirmation = MessageBox.Show(
                "This prepares host-specific package objects for every discovered host profile in this installer package. Profiles do not need source repository links. If local source roots are available, only optional host-profile object hooks are run; shared package objects are not refreshed by this action. Continue?",
                "Prepare all host profiles",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            await RunGuiOperationAsync(
                "Preparing package objects for all host profiles...",
                "All host profiles prepared.",
                "Host profile preparation completed with warnings. Review the log for details.",
                "Host profile preparation failed.",
                async () =>
                {
                    var result = await SyncAllProfilePackageObjectsCoreAsync(Console.WriteLine);
                    foreach (var line in result.Lines)
                    {
                        Console.WriteLine(line);
                    }

                    return result.HasWarnings ? 1 : 0;
                });
        }

        private async Task ImportUniversalPackageIntoArchiveAsync()
        {
            ApplyValues();
            using var dialog = new OpenFileDialog
            {
                AddExtension = true,
                CheckFileExists = true,
                DefaultExt = "zip",
                Filter = "Universal package (*.zip)|*.zip|All files (*.*)|*.*",
                Title = "Import universal package into installer object archive"
            };

            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            var packagePath = dialog.FileName;
            await RunGuiOperationAsync(
                "Importing universal module package into installer object archive...",
                "Universal module package imported into installer object archive.",
                "Universal module package import completed with warnings. Review the log for details.",
                "Universal module package import failed.",
                () =>
                {
                    var result = ImportUniversalPackageIntoArchiveCore(packagePath);
                    foreach (var line in result.Lines)
                    {
                        Console.WriteLine(line);
                    }

                    return Task.FromResult(result.HasWarnings ? 1 : 0);
                });
        }

        private async Task PrunePackageArchiveAsync()
        {
            ApplyValues();

            var plan = await BuildPackageArchivePrunePlanAsync();
            if (plan.DeleteCandidates.Count == 0)
            {
                var message = plan.HasWarnings
                    ? "No old package object files can be removed. Review the log for skipped files."
                    : "No old package object files were found.";
                _logBox.Clear();
                foreach (var line in plan.Lines)
                {
                    _logBox.AppendText(line + Environment.NewLine);
                }

                MessageBox.Show(
                    message,
                    "Keep latest package objects",
                    MessageBoxButtons.OK,
                    plan.HasWarnings ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                return;
            }

            var confirmation = MessageBox.Show(
                BuildPackageArchivePruneConfirmation(plan),
                "Keep latest package objects",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            await RunGuiOperationAsync(
                "Removing older package objects...",
                "Old package objects removed.",
                "Old package object cleanup completed with warnings. Review the log for details.",
                "Old package object cleanup failed.",
                () =>
                {
                    var result = PrunePackageArchiveCore(plan);
                    foreach (var line in result.Lines)
                    {
                        Console.WriteLine(line);
                    }

                    return Task.FromResult(result.HasWarnings ? 1 : 0);
                });
        }

        private async Task CreateUpdatedInstallerPackageAsync()
        {
            ApplyValues();
            var confirmation = MessageBox.Show(
                "This will close the installer, build a fresh HostAgent-first package from the configured source repository, replace this installer package when the running EXE is no longer locked, and then start the updated installer. Continue?",
                "Create updated installer package",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (confirmation != DialogResult.Yes)
            {
                return;
            }

            try
            {
                await SaveCurrentConfigAsync();
                StartDetachedInstallerPackageRefresh();
                ExitCode = 0;
                Close();
            }
            catch (SystemException ex)
            {
                // This operation hands off to a detached process, so any launch/setup failure must be shown before the form closes.
                MessageBox.Show(
                    ex.Message,
                    "OpenModulePlatform installer",
                    MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            }
        }

        private async Task CreateUniversalPackageAsync()
        {
            ApplyValues();
            using var form = new UniversalPackageBuilderForm(_payloadRoot, _configProfiles, _configPath);
            if (form.ShowDialog(this) != DialogResult.OK || form.Request is null)
            {
                return;
            }

            var request = form.Request;
            await RunGuiOperationAsync(
                "Creating universal module package...",
                "Universal module package created.",
                "Universal module package was created with warnings. Review the log for details.",
                "Universal module package creation failed.",
                async () =>
                {
                    // The GUI build path uses the same package library as
                    // --refresh-and-stage-package, so the same pre-build gate
                    // applies: a definition older than its source, a duplicate
                    // module key, or an unreadable file must be refused here
                    // too, not only in the CLI flow.
                    PackageLibraryDefinitionGateReport? libraryGate;
                    try
                    {
                        libraryGate = await TryEvaluatePackageLibraryGateAsync();
                    }
                    catch (Exception ex) when (ex is IOException or JsonException or SystemException)
                    {
                        Console.WriteLine(
                            $"> Refusing to create the package: the package-library definition gate could not read the configured sources ({ex.Message}).");
                        return 1;
                    }

                    if (libraryGate is not null)
                    {
                        foreach (var line in libraryGate.Describe())
                        {
                            Console.WriteLine("> " + line.TrimStart());
                        }

                        if (libraryGate.BlockingCount > 0)
                        {
                            Console.WriteLine(
                                "> Refusing to create the universal package: module definition file(s) in the package library are older "
                                + "than their source repositories, duplicated, unreadable, or declared by an incomplete source manifest entry. The package would ship outdated or unverified definitions.");
                            return 1;
                        }
                    }

                    UniversalPackageBuildResult result;
                    try
                    {
                        result = CreateUniversalPackageZip(request, message => Console.WriteLine("> Warning: " + message));
                    }
                    catch (OutputFileExistsException ex)
                    {
                        // Same protection as refresh-and-stage: an existing package,
                        // including one another build wrote meanwhile, is never replaced.
                        Console.WriteLine($"> Refusing to create the package: {ex.Message}");
                        return 1;
                    }

                    Console.WriteLine($"> Universal module package: {result.PackagePath}");
                    Console.WriteLine($"> Package key: {request.PackageKey}");
                    Console.WriteLine($"> Package version: {request.PackageVersion}");
                    Console.WriteLine($"> Host profile: {request.HostDisplayName}");
                    Console.WriteLine($"> Items: {result.ItemCount}");
                    foreach (var item in result.Items)
                    {
                        Console.WriteLine($"  {item.Kind,-18} {item.PackagePath}");
                    }

                    return 0;
                });
        }

        private bool HasPackageArchivePruneRoots()
            => Directory.Exists(ResolvePackageModuleDefinitionsRoot(_payloadRoot))
                || Directory.Exists(ResolvePackageArtifactsRoot(_payloadRoot));

        private async Task<PackageArchivePrunePlan> BuildPackageArchivePrunePlanAsync()
        {
            var lines = new List<string>
            {
                "Package archive cleanup plan:",
                $"  Installer package: {_payloadRoot}"
            };
            var candidates = new List<PackageArchivePruneCandidate>();
            var warningCount = 0;

            warningCount += await AddModuleDefinitionPruneCandidatesAsync(candidates, lines);
            warningCount += AddArtifactPackagePruneCandidates(candidates, lines);

            var protectedPaths = GetConfiguredPackageObjectPaths();
            var olderCandidates = SelectOlderPackageArchiveCandidates(candidates);
            var protectedCandidates = olderCandidates
                .Where(candidate => protectedPaths.Contains(Path.GetFullPath(candidate.Path)))
                .OrderBy(static candidate => candidate.Kind, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var deleteCandidates = olderCandidates
                .Where(candidate => !protectedPaths.Contains(Path.GetFullPath(candidate.Path)))
                .OrderBy(static candidate => candidate.Kind, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static candidate => candidate.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var latestKeptCount = candidates.Count - olderCandidates.Count;

            lines.Add($"  Candidate files: {candidates.Count}");
            lines.Add($"  Latest-version files kept: {latestKeptCount}");
            lines.Add($"  Older files kept because the current profile references them: {protectedCandidates.Length}");
            lines.Add($"  Older files to delete: {deleteCandidates.Length}");
            if (warningCount > 0)
            {
                lines.Add($"  Warnings: {warningCount}");
            }

            if (protectedCandidates.Length > 0)
            {
                lines.Add(string.Empty);
                lines.Add("Configured older files kept:");
                foreach (var candidate in protectedCandidates.Take(20))
                {
                    lines.Add($"  KEEP   {candidate.DisplayName}: {GetDisplayPath(_payloadRoot, candidate.Path)}");
                }

                if (protectedCandidates.Length > 20)
                {
                    lines.Add($"  ...and {protectedCandidates.Length - 20} more configured older file(s).");
                }
            }

            return new PackageArchivePrunePlan(
                deleteCandidates,
                protectedCandidates,
                latestKeptCount,
                warningCount,
                lines);
        }

        private async Task<int> AddModuleDefinitionPruneCandidatesAsync(
            List<PackageArchivePruneCandidate> candidates,
            List<string> lines)
        {
            var root = ResolvePackageModuleDefinitionsRoot(_payloadRoot);
            if (!Directory.Exists(root))
            {
                return 0;
            }

            var warningCount = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
                         .OrderBy(static item => item, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var definition = await ReadModuleDefinitionAsync(path);
                    candidates.Add(new PackageArchivePruneCandidate(
                        "module definition",
                        definition.ModuleKey,
                        definition.DefinitionVersion,
                        path,
                        $"{definition.ModuleKey} {definition.DefinitionVersion}"));
                }
                catch (SystemException ex)
                {
                    warningCount++;
                    lines.Add($"  WARN   module-definition skipped {GetDisplayPath(_payloadRoot, path)}: {ex.Message}");
                }
                catch (JsonException ex)
                {
                    warningCount++;
                    lines.Add($"  WARN   module-definition skipped {GetDisplayPath(_payloadRoot, path)}: {ex.Message}");
                }
            }

            return warningCount;
        }

        private int AddArtifactPackagePruneCandidates(
            List<PackageArchivePruneCandidate> candidates,
            List<string> lines)
        {
            var root = ResolvePackageArtifactsRoot(_payloadRoot);
            if (!Directory.Exists(root))
            {
                return 0;
            }

            var warningCount = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*.zip", SearchOption.AllDirectories)
                         .OrderBy(static item => item, StringComparer.OrdinalIgnoreCase))
            {
                var identity = ParseArtifactPackageIdentity(path);
                if (identity is null)
                {
                    warningCount++;
                    lines.Add($"  WARN   artifact package skipped {GetDisplayPath(_payloadRoot, path)}: file name does not follow the OMP artifact package identity format.");
                    continue;
                }

                candidates.Add(new PackageArchivePruneCandidate(
                    "artifact package",
                    string.Join('\u001f', identity.ModuleKey, identity.AppKey, identity.PackageType, identity.TargetName),
                    identity.Version,
                    path,
                    $"{identity.ModuleKey}/{identity.AppKey}/{identity.PackageType}/{identity.TargetName} {identity.Version}"));
            }

            return warningCount;
        }

        private static IReadOnlyList<PackageArchivePruneCandidate> SelectOlderPackageArchiveCandidates(
            IReadOnlyList<PackageArchivePruneCandidate> candidates)
        {
            var latestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in candidates.GroupBy(static candidate => candidate.GroupKey, StringComparer.OrdinalIgnoreCase))
            {
                var latestVersion = group
                    .Select(static candidate => candidate.Version)
                    .Aggregate((current, next) => CompareVersionText(next, current) > 0 ? next : current);
                foreach (var candidate in group.Where(candidate => CompareVersionText(candidate.Version, latestVersion) == 0))
                {
                    latestPaths.Add(Path.GetFullPath(candidate.Path));
                }
            }

            return candidates
                .Where(candidate => !latestPaths.Contains(Path.GetFullPath(candidate.Path)))
                .ToArray();
        }

        private HashSet<string> GetConfiguredPackageObjectPaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPath(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                try
                {
                    var resolved = Path.IsPathRooted(path)
                        ? Path.GetFullPath(path)
                        : ResolvePackagePath(path);
                    paths.Add(Path.GetFullPath(resolved));
                }
                catch (SystemException)
                {
                    // Invalid configured paths are reported by the install readiness checks; pruning should not fail because of them.
                }
            }

            foreach (var artifact in _config.Artifacts)
            {
                AddPath(artifact.Source);
            }

            if (_config.HostAgent.Enabled)
            {
                AddPath(_config.HostAgent.PackagePath);
            }

            return paths;
        }

        private string BuildPackageArchivePruneConfirmation(PackageArchivePrunePlan plan)
        {
            var builder = new StringBuilder();
            builder.AppendLine("This will delete older package object files from this installer package.");
            builder.AppendLine();
            builder.AppendLine("The cleanup keeps:");
            builder.AppendLine("- the latest module definition version for each module");
            builder.AppendLine("- the latest artifact package version for each module/app/package slot");
            builder.AppendLine("- older files still referenced by the current host profile");
            builder.AppendLine();
            builder.AppendLine($"Files to delete: {plan.DeleteCandidates.Count}");
            builder.AppendLine($"Latest files kept: {plan.LatestKeptCount}");
            builder.AppendLine($"Configured older files kept: {plan.ProtectedCandidates.Count}");
            if (plan.WarningCount > 0)
            {
                builder.AppendLine($"Skipped/warning files: {plan.WarningCount}");
            }

            builder.AppendLine();
            builder.AppendLine("First files to delete:");
            foreach (var candidate in plan.DeleteCandidates.Take(12))
            {
                builder.AppendLine($"- {GetDisplayPath(_payloadRoot, candidate.Path)}");
            }

            if (plan.DeleteCandidates.Count > 12)
            {
                builder.AppendLine($"- ...and {plan.DeleteCandidates.Count - 12} more file(s).");
            }

            builder.AppendLine();
            builder.Append("Continue?");
            return builder.ToString();
        }

        private PackageArchivePruneResult PrunePackageArchiveCore(PackageArchivePrunePlan plan)
        {
            var lines = new List<string>(plan.Lines)
            {
                string.Empty,
                "Deleting older package object files:"
            };
            var warningCount = plan.WarningCount;
            var deletedCount = 0;

            foreach (var candidate in plan.DeleteCandidates)
            {
                try
                {
                    File.Delete(candidate.Path);
                    deletedCount++;
                    lines.Add($"  DELETE {candidate.DisplayName}: {GetDisplayPath(_payloadRoot, candidate.Path)}");
                }
                catch (SystemException ex)
                {
                    warningCount++;
                    lines.Add($"  WARN   could not delete {GetDisplayPath(_payloadRoot, candidate.Path)}: {ex.Message}");
                }
            }

            lines.Add(string.Empty);
            lines.Add($"Summary: {deletedCount} deleted, {plan.LatestKeptCount} latest kept, {plan.ProtectedCandidates.Count} configured older kept, {warningCount} warning(s).");
            return new PackageArchivePruneResult(warningCount > 0, lines);
        }

        private void StartDetachedInstallerPackageRefresh()
        {
            var currentExecutable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Could not resolve the running installer executable path.");
            var runnerRoot = Path.Join(
                Path.GetTempPath(),
                "omp-installer-refresh-runner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(runnerRoot);

            var runnerExecutable = Path.Join(runnerRoot, Path.GetFileName(currentExecutable));
            CopyInstallerRunnerFiles(currentExecutable, runnerRoot);

            var process = Process.Start(new ProcessStartInfo(runnerExecutable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = runnerRoot,
                ArgumentList =
                {
                    "--refresh-installer-package",
                    "--config",
                    _configPath,
                    "--payload-root",
                    _payloadRoot,
                    "--parent-process-id",
                    Environment.ProcessId.ToString(),
                    "--restart-gui"
                }
            });

            if (process is null)
            {
                throw new InvalidOperationException("Could not start the installer package refresh process.");
            }
        }

        private bool HasUniversalPackageCandidates()
            => CollectUniversalPackageCandidates(
                _payloadRoot,
                hostChoice: null,
                includeGlobal: true,
                includeHostSpecific: false).Count > 0
                || _configProfiles
                    .Select(CreateUniversalPackageHostChoice)
                    .Any(hostChoice => CollectUniversalPackageCandidates(
                        _payloadRoot,
                        hostChoice,
                        includeGlobal: false,
                        includeHostSpecific: true).Count > 0);

        private UniversalPackageArchiveImportResult ImportUniversalPackageIntoArchiveCore(string packagePath)
        {
            var fullPackagePath = Path.GetFullPath(packagePath);
            var extractionRoot = Path.Join(
                Path.GetTempPath(),
                "omp-installer-universal-import-" + Guid.NewGuid().ToString("N"));
            var lines = new List<string>
            {
                "Universal package import into installer object archive:",
                $"  Package: {fullPackagePath}",
                $"  Installer archive: {_payloadRoot}"
            };
            var warnings = 0;
            var imported = 0;
            var updated = 0;
            var skipped = 0;

            try
            {
                var package = new UniversalModulePackageReader().ExtractToDirectory(fullPackagePath, extractionRoot);
                lines.Add($"  Package key: {package.PackageKey ?? "(none)"}");
                lines.Add($"  Package version: {package.PackageVersion ?? "(none)"}");
                lines.Add($"  Target host profile: {package.TargetHostProfile ?? "(none)"}");
                lines.Add($"  Items: {package.Items.Count}");
                lines.Add(string.Empty);

                var knownHostKeys = BuildHostChoices(_configProfiles)
                    .Select(static choice => choice.HostKey)
                    .Where(static hostKey => !string.IsNullOrWhiteSpace(hostKey))
                    .Select(static hostKey => hostKey!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var item in package.Items)
                {
                    if (!TryResolveUniversalPackageArchiveImportTarget(
                            package,
                            item,
                            knownHostKeys,
                            out var targetPath,
                            out var targetDisplayPath,
                            out var warning))
                    {
                        warnings++;
                        lines.Add($"  WARN   {item.Path}: {warning}");
                        continue;
                    }

                    var existed = File.Exists(targetPath);
                    if (!CopyFileIfDifferent(item.ExtractedPath, targetPath))
                    {
                        skipped++;
                        lines.Add($"  SKIP   {item.Kind,-18} {item.Path} -> {targetDisplayPath} (identical)");
                        continue;
                    }

                    if (existed)
                    {
                        updated++;
                        lines.Add($"  UPDATE {item.Kind,-18} {item.Path} -> {targetDisplayPath}");
                    }
                    else
                    {
                        imported++;
                        lines.Add($"  ADD    {item.Kind,-18} {item.Path} -> {targetDisplayPath}");
                    }
                }
            }
            finally
            {
                DeleteDirectoryBestEffort(extractionRoot);
            }

            lines.Add(string.Empty);
            lines.Add($"Summary: {imported} added, {updated} updated, {skipped} identical skipped, {warnings} warning(s).");
            return new UniversalPackageArchiveImportResult(warnings > 0, lines);
        }

        private bool TryResolveUniversalPackageArchiveImportTarget(
            PortableUniversalModulePackage package,
            PortableUniversalModulePackageItem item,
            IReadOnlySet<string> knownHostKeys,
            out string targetPath,
            out string targetDisplayPath,
            out string warning)
        {
            targetPath = string.Empty;
            targetDisplayPath = string.Empty;
            warning = string.Empty;

            if (!File.Exists(item.ExtractedPath))
            {
                warning = "extracted item file is missing";
                return false;
            }

            var path = NormalizeUniversalPackagePath(item.Path);
            var rootRelativePath = GetUniversalPackageItemRelativePath(path, item.Kind);
            if (string.IsNullOrWhiteSpace(rootRelativePath))
            {
                warning = "item path does not contain a file name";
                return false;
            }

            if (item.Kind == UniversalModulePackageItemKind.DashboardWidget)
            {
                rootRelativePath = EnsureVersionedWidgetRelativePath(rootRelativePath, item.Version);
            }

            var targetRoot = item.Kind switch
            {
                UniversalModulePackageItemKind.ModuleDefinition => ResolvePackageModuleDefinitionsRoot(_payloadRoot),
                UniversalModulePackageItemKind.ArtifactPackage => ResolvePackageArtifactsRoot(_payloadRoot),
                UniversalModulePackageItemKind.HostConfiguration => ResolveHostAwareArchiveImportRoot(
                    package,
                    rootRelativePath,
                    knownHostKeys,
                    "host-configs",
                    ResolvePackageHostConfigurationsRoot(_payloadRoot),
                    out rootRelativePath),
                UniversalModulePackageItemKind.ConfigOverlay => ResolveHostAwareArchiveImportRoot(
                    package,
                    rootRelativePath,
                    knownHostKeys,
                    "config-overlays",
                    ResolvePackageConfigOverlaysRoot(_payloadRoot),
                    out rootRelativePath),
                UniversalModulePackageItemKind.DashboardWidget => ResolveHostAwareArchiveImportRoot(
                    package,
                    rootRelativePath,
                    knownHostKeys,
                    "widgets",
                    ResolvePackageWidgetsRoot(_payloadRoot),
                    out rootRelativePath),
                UniversalModulePackageItemKind.WidgetRuntimeData => ResolveHostAwareArchiveImportRoot(
                    package,
                    rootRelativePath,
                    knownHostKeys,
                    "widget-data",
                    ResolvePackageWidgetDataRoot(_payloadRoot),
                    out rootRelativePath),
                _ => string.Empty
            };

            if (string.IsNullOrWhiteSpace(targetRoot))
            {
                warning = $"unsupported universal package item kind '{item.Kind}'";
                return false;
            }

            targetPath = CombineUnderRoot(targetRoot, rootRelativePath);
            targetDisplayPath = GetDisplayPath(_payloadRoot, targetPath);
            return true;
        }

        private string ResolveHostAwareArchiveImportRoot(
            PortableUniversalModulePackage package,
            string relativePath,
            IReadOnlySet<string> knownHostKeys,
            string archiveFolder,
            string globalRoot,
            out string adjustedRelativePath)
        {
            adjustedRelativePath = relativePath;
            if (TrySplitHostSpecificUniversalPath(
                    package,
                    relativePath,
                    knownHostKeys,
                    out var hostKey,
                    out var hostRelativePath))
            {
                adjustedRelativePath = hostRelativePath;
                return Path.Join(_payloadRoot, "data", "hosts", hostKey, archiveFolder);
            }

            return globalRoot;
        }

        private static bool TrySplitHostSpecificUniversalPath(
            PortableUniversalModulePackage package,
            string relativePath,
            IReadOnlySet<string> knownHostKeys,
            out string hostKey,
            out string hostRelativePath)
        {
            hostKey = string.Empty;
            hostRelativePath = relativePath;
            var segments = NormalizeUniversalPackagePath(relativePath)
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                return false;
            }

            var firstSegment = segments[0];
            var targetHostProfile = string.IsNullOrWhiteSpace(package.TargetHostProfile)
                ? string.Empty
                : SanitizeUniversalPackagePathSegment(package.TargetHostProfile);
            if (!firstSegment.Equals(targetHostProfile, StringComparison.OrdinalIgnoreCase)
                && !knownHostKeys.Contains(firstSegment))
            {
                return false;
            }

            hostKey = firstSegment;
            hostRelativePath = string.Join('/', segments.Skip(1));
            return true;
        }

        private static string GetUniversalPackageItemRelativePath(
            string packagePath,
            UniversalModulePackageItemKind kind)
        {
            var normalized = NormalizeUniversalPackagePath(packagePath);
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                return string.Empty;
            }

            var rootAliases = kind switch
            {
                UniversalModulePackageItemKind.ModuleDefinition => new[] { "module-definition", "module-definitions" },
                UniversalModulePackageItemKind.ArtifactPackage => new[] { "artifact", "artifacts" },
                UniversalModulePackageItemKind.HostConfiguration => new[] { "host-config", "host-configs", "host-configuration", "host-configurations" },
                UniversalModulePackageItemKind.ConfigOverlay => new[] { "config-overlay", "config-overlays" },
                UniversalModulePackageItemKind.DashboardWidget => new[] { "widget", "widgets", "dashboard-widgets" },
                UniversalModulePackageItemKind.WidgetRuntimeData => new[] { "widget-data", "widget-runtime-data" },
                _ => []
            };
            if (segments.Length > 1 && rootAliases.Contains(segments[0], StringComparer.OrdinalIgnoreCase))
            {
                return string.Join('/', segments.Skip(1));
            }

            return string.Join('/', segments);
        }

        internal async Task<DeveloperSourceCheckResult> CheckDeveloperSourceStatusAsync()
        {
            var lines = new List<string>();
            // Structured rows for --json callers, built alongside the human-readable
            // lines so the two outputs can never drift apart.
            var modulePackageStatus = new Dictionary<string, (string? PackageVersion, string Status)>(StringComparer.OrdinalIgnoreCase);
            var componentPackageStatus = new Dictionary<string, (string Target, string State, string Status)>(StringComparer.OrdinalIgnoreCase);
            var sourceRoots = ResolveDeveloperSourceRoots(throwIfMissing: true);
            var primarySourceRoot = ResolveDeveloperSourceRoot(throwIfMissing: true)!;

            lines.Add($"Primary source root: {primarySourceRoot}");
            lines.Add("Source roots:");
            foreach (var sourceRoot in sourceRoots)
            {
                lines.Add($"  {sourceRoot}");
            }

            lines.Add($"Installer package: {_payloadRoot}");
            lines.Add(string.Empty);

            var manifests = await ReadDeveloperManifestsAsync(sourceRoots);
            lines.Add("Source manifests:");
            foreach (var manifest in manifests)
            {
                lines.Add($"  {manifest.RepositoryKey}: {manifest.ManifestPath}");
            }

            lines.Add(string.Empty);

            var sourceDefinitions = manifests
                .SelectMany(manifest => ReadManifestModuleDefinitions(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            var sourceComponents = manifests
                .SelectMany(manifest => ReadManifestComponents(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            var sourceWidgets = manifests
                .SelectMany(manifest => ReadManifestWidgetFiles(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            var hasPackageUpdates = false;

            lines.Add("Module definitions:");
            foreach (var definition in sourceDefinitions)
            {
                var sourcePath = Path.Join(definition.SourceRoot, definition.Path);
                var sourceDocument = await ReadModuleDefinitionAsync(sourcePath);
                var packagePath = FindPackageModuleDefinitionPath(definition);
                if (!File.Exists(packagePath))
                {
                    lines.Add($"  UPDATE  {definition.ModuleKey}: package file is missing ({Path.GetFileName(definition.Path)}).");
                    modulePackageStatus[definition.ModuleKey] = (null, "UPDATE");
                    hasPackageUpdates = true;
                    continue;
                }

                var packageDocument = await ReadModuleDefinitionAsync(packagePath);
                var versionComparison = CompareVersionText(sourceDocument.DefinitionVersion, packageDocument.DefinitionVersion);
                if (versionComparison > 0)
                {
                    lines.Add($"  UPDATE  {definition.ModuleKey}: package {packageDocument.DefinitionVersion}, source {sourceDocument.DefinitionVersion}.");
                    modulePackageStatus[definition.ModuleKey] = (packageDocument.DefinitionVersion, "UPDATE");
                    hasPackageUpdates = true;
                }
                else if (versionComparison < 0)
                {
                    lines.Add($"  DIFF    {definition.ModuleKey}: package {packageDocument.DefinitionVersion}, source {sourceDocument.DefinitionVersion}.");
                    modulePackageStatus[definition.ModuleKey] = (packageDocument.DefinitionVersion, "DIFF");
                    hasPackageUpdates = true;
                }
                else if (versionComparison == 0 && !string.Equals(sourceDocument.DefinitionSha256, packageDocument.DefinitionSha256, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add($"  UPDATE  {definition.ModuleKey}: same version {sourceDocument.DefinitionVersion}, different content hash.");
                    modulePackageStatus[definition.ModuleKey] = (packageDocument.DefinitionVersion, "UPDATE");
                    hasPackageUpdates = true;
                }
                else
                {
                    lines.Add($"  OK      {definition.ModuleKey}: package library {packageDocument.DefinitionVersion}, source {sourceDocument.DefinitionVersion}.");
                    modulePackageStatus[definition.ModuleKey] = (packageDocument.DefinitionVersion, "OK");
                }
            }

            lines.Add(string.Empty);
            lines.Add("Artifact package entries:");
            foreach (var component in sourceComponents)
            {
                var expectedTarget = component.RelativePathTemplate.Replace("{version}", component.Version, StringComparison.OrdinalIgnoreCase);
                var current = FindConfiguredArtifact(component);
                if (current is null)
                {
                    var availablePath = FindAvailableArtifactPackage(component);
                    if (!string.IsNullOrWhiteSpace(availablePath))
                    {
                        lines.Add($"  OK      {component.ComponentKey}: package library artifact is available ({Path.GetFileName(availablePath)}).");
                        componentPackageStatus[component.ComponentKey] = (expectedTarget, "library", "OK");
                        continue;
                    }

                    lines.Add($"  UPDATE  {component.ComponentKey}: package has no configured or library artifact for {component.ModuleKey}/{component.AppKey}/{component.PackageType}/{component.TargetName}.");
                    componentPackageStatus[component.ComponentKey] = (expectedTarget, "missing", "UPDATE");
                    hasPackageUpdates = true;
                    continue;
                }

                var evaluation = EvaluateComponentPackageStatus(component, current);
                lines.Add(evaluation.Line);
                componentPackageStatus[component.ComponentKey] = (current.Target, "configured", evaluation.Status);
                hasPackageUpdates |= IsDeveloperUpdateStatus(evaluation.Status);
            }

            lines.Add(string.Empty);
            lines.Add("Dashboard widgets:");
            foreach (var widget in sourceWidgets)
            {
                var sourcePath = ResolveSourceRelativePath(widget.SourceRoot, widget.SourcePath);
                var packagePath = Path.Join(ResolvePackageWidgetsRoot(_payloadRoot), widget.DestinationName);
                if (!File.Exists(sourcePath))
                {
                    lines.Add($"  UPDATE  {widget.RepositoryKey}: source widget file is missing ({sourcePath}).");
                    hasPackageUpdates = true;
                    continue;
                }

                if (!File.Exists(packagePath))
                {
                    lines.Add($"  UPDATE  {widget.RepositoryKey}: package widget file is missing ({widget.DestinationName}).");
                    hasPackageUpdates = true;
                    continue;
                }

                var sourceJson = NormalizeDashboardWidgetPackageJson(sourcePath, widget.Version);
                var packageJson = File.ReadAllText(packagePath, Encoding.UTF8);
                if (!string.Equals(sourceJson, packageJson, StringComparison.Ordinal))
                {
                    lines.Add(string.IsNullOrWhiteSpace(widget.Version)
                        ? $"  UPDATE  {widget.RepositoryKey}: widget package {widget.DestinationName} differs from source."
                        : $"  UPDATE  {widget.RepositoryKey}: widget package {widget.DestinationName} differs from source {widget.Version}.");
                    hasPackageUpdates = true;
                    continue;
                }

                lines.Add(string.IsNullOrWhiteSpace(widget.Version)
                    ? $"  OK      {widget.RepositoryKey}: widget package {widget.DestinationName}."
                    : $"  OK      {widget.RepositoryKey}: widget package {widget.DestinationName} {widget.Version}.");
            }

            lines.Add(string.Empty);
            var databaseResult = await AppendDatabaseStatusAsync(sourceDefinitions, sourceComponents, lines);
            var hasInstalledUpdates = databaseResult.HasUpdates;

            var moduleRows = sourceDefinitions
                .Select(definition =>
                {
                    modulePackageStatus.TryGetValue(definition.ModuleKey, out var packageInfo);
                    databaseResult.InstalledModuleVersions.TryGetValue(definition.ModuleKey, out var installedVersion);
                    databaseResult.InstalledModuleStatuses.TryGetValue(definition.ModuleKey, out var installedStatus);
                    var effectiveInstalledStatus = databaseResult.DatabaseChecked ? installedStatus : null;
                    return new DeveloperSourceModuleStatus(
                        definition.ModuleKey,
                        packageInfo.PackageVersion,
                        definition.DefinitionVersion,
                        databaseResult.DatabaseChecked ? installedVersion : null,
                        packageInfo.Status,
                        effectiveInstalledStatus,
                        CombineDeveloperSourceStatus(packageInfo.Status, effectiveInstalledStatus));
                })
                .ToArray();
            var componentRows = sourceComponents
                .Select(component =>
                {
                    componentPackageStatus.TryGetValue(component.ComponentKey, out var packageInfo);
                    databaseResult.InstalledComponentVersions.TryGetValue(component.ComponentKey, out var installedVersion);
                    databaseResult.InstalledComponentStatuses.TryGetValue(component.ComponentKey, out var installedStatus);
                    var effectiveInstalledStatus = databaseResult.DatabaseChecked ? installedStatus : null;
                    return new DeveloperSourceComponentStatus(
                        component.ComponentKey,
                        packageInfo.Target,
                        packageInfo.State,
                        component.Version,
                        databaseResult.DatabaseChecked ? installedVersion : null,
                        packageInfo.Status,
                        effectiveInstalledStatus,
                        CombineDeveloperSourceStatus(packageInfo.Status, effectiveInstalledStatus));
                })
                .ToArray();

            lines.Add(string.Empty);
            if (!databaseResult.DatabaseChecked)
            {
                // Never claim "up to date" when the applied-state question is unanswered.
                lines.Add(hasPackageUpdates
                    ? "Result: source contains package objects that are newer/different than this installer package. The installed database state could not be read."
                    : "Result: this installer package matches the source manifest, but the installed database state could not be read.");
            }
            else
            {
                lines.Add(hasPackageUpdates
                    ? "Result: source contains package objects that are newer/different than this installer package."
                    : hasInstalledUpdates
                        ? "Result: this installer package matches the source manifest. The installed database has pending updates for configured modules or artifacts."
                        : "Result: this installer package matches the source manifest. Installed configured modules and artifacts are up to date.");
            }

            return new DeveloperSourceCheckResult(
                hasPackageUpdates || hasInstalledUpdates,
                databaseResult.DatabaseChecked,
                databaseResult.FailureMessage,
                lines,
                moduleRows,
                componentRows);
        }

        private ReleaseComponentSigning? BeginComponentSigning(bool releaseSigning, Action<string> report)
        {
            if (releaseSigning)
            {
                return new ReleaseComponentSigning(ResolveDeveloperSourceRoot(throwIfMissing: true)!);
            }

            report(ReleaseComponentSigning.SkippedNotice);
            return null;
        }

        internal Task<DeveloperPackageObjectSyncResult> SyncDeveloperPackageObjectsCoreAsync(
            Action<string>? progress = null,
            bool quickMode = true,
            bool releaseSigning = false)
            => SyncDeveloperPackageObjectsCoreAsync(
                progress, quickMode, BeginComponentSigning(releaseSigning, progress ?? Console.WriteLine));

        private async Task<DeveloperPackageObjectSyncResult> SyncDeveloperPackageObjectsCoreAsync(
            Action<string>? progress,
            bool quickMode,
            ReleaseComponentSigning? signing)
        {
            var hashes = new ScopedHashCache(_payloadRoot, releaseSigning: signing is not null);
            _sourceHashes = hashes;
            try
            {
                var result = await RefreshPackageObjectsAsync(progress, quickMode, signing);
                if (!result.HasWarnings)
                    hashes.Save();
                return result;
            }
            finally
            {
                _sourceHashes = null;
                (progress ?? Console.WriteLine)(hashes.Summary);
            }
        }

        private async Task<DeveloperPackageObjectSyncResult> RefreshPackageObjectsAsync(
            Action<string>? progress,
            bool quickMode,
            ReleaseComponentSigning? signing)
        {
            void Report(string message) => progress?.Invoke(message);

            var lines = new List<string>();
            Report("Resolving developer source repositories...");
            var sourceRoots = ResolveDeveloperSourceRoots(throwIfMissing: true);
            Report($"Resolved {sourceRoots.Count} developer source root(s).");
            var warnings = 0;
            _unbumpedVersionWarningCount = 0;
            lines.Add("Source repository updates:");
            warnings += PullDeveloperSourceRepositories(
                sourceRoots,
                lines.Add,
                Report,
                throwOnFailure: false);
            // The update may have changed the sources, and an installer window can refresh more than
            // once. Stamps from before the update would report changed components as current.
            _sourceStateStampCache.Clear();
            _scopedSourceStateStampCache.Clear();
            ClearScopedSourceFileCaches();
            lines.Add(string.Empty);
            if (warnings > 0)
            {
                lines.Add("Package object refresh stopped because one or more source repositories could not be updated.");
                lines.Add($"Summary: 0 updated, 0 already current, {warnings} warning(s).");
                return new DeveloperPackageObjectSyncResult(HasWarnings: true, ConfigUpdated: false, Lines: lines);
            }

            Report("Reading developer component manifests...");
            var manifests = await ReadDeveloperManifestsAsync(sourceRoots);
            Report($"Read {manifests.Count} developer component manifest(s).");
            var sourceDefinitions = manifests
                .SelectMany(manifest => ReadManifestModuleDefinitions(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            var sourceComponents = manifests
                .SelectMany(manifest => ReadManifestComponents(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            var sourceWidgets = manifests
                .SelectMany(manifest => ReadManifestWidgetFiles(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            Report($"Found {sourceDefinitions.Length} module definition(s), {sourceComponents.Length} artifact component(s), and {sourceWidgets.Length} widget file(s).");
            var artifactSearchRoots = EnumerateArtifactPackageSearchRoots(sourceRoots).ToArray();
            var updated = 0;
            var unchanged = 0;
            var configUpdated = false;
            var builtPackages = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            lines.Add($"Installer package: {_payloadRoot}");
            lines.Add("Artifact package search roots:");
            foreach (var root in artifactSearchRoots)
            {
                lines.Add($"  {root}");
            }

            lines.Add(string.Empty);
            lines.Add(quickMode
                ? "Fast mode: enabled. Same-version package objects are accepted by version when the expected archive file is present."
                : "Fast mode: disabled. Same-version package objects are verified by content when possible.");
            lines.Add(string.Empty);
            lines.Add("Module definitions:");
            foreach (var definition in sourceDefinitions)
            {
                Report($"Syncing module definition {definition.ModuleKey} {definition.DefinitionVersion}...");
                var sourcePath = Path.Join(definition.SourceRoot, definition.Path);
                if (!File.Exists(sourcePath))
                {
                    lines.Add($"  WARN    {definition.ModuleKey}: source file was not found ({sourcePath}).");
                    warnings++;
                    continue;
                }

                var packagePath = FindPackageModuleDefinitionPath(definition);
                if (quickMode && File.Exists(packagePath))
                {
                    var packageIdentity = await ReadModuleDefinitionIdentityAsync(packagePath);
                    if (string.Equals(packageIdentity.ModuleKey, definition.ModuleKey, StringComparison.OrdinalIgnoreCase)
                        && CompareVersionText(packageIdentity.DefinitionVersion, definition.DefinitionVersion) >= 0)
                    {
                        lines.Add($"  OK      {definition.ModuleKey}: fast mode accepted package definition {packageIdentity.DefinitionVersion}; source is {definition.DefinitionVersion}.");
                        unchanged++;
                        continue;
                    }
                }

                if (await CopyModuleDefinitionIfDifferentAsync(sourcePath, packagePath))
                {
                    lines.Add($"  UPDATED {definition.ModuleKey}: copied {definition.DefinitionVersion} to the package library.");
                    updated++;
                }
                else
                {
                    lines.Add($"  OK      {definition.ModuleKey}: package file already matches source.");
                    unchanged++;
                }
            }

            // Reverse direction of the loop above: it iterates SOURCE definitions,
            // so a library file whose owning repository is not part of
            // developerSource.sourceRoot is never visited - it keeps shipping in
            // every universal package at whatever version it happens to carry.
            // Stale, duplicate and unreadable library files count as warnings,
            // which the refresh-and-stage flow turns into a refused package
            // build; orphans are listed every run but stay non-blocking, because
            // a source root whose repository is not cloned locally is dropped
            // silently and must not brick the sync on machines with fewer clones.
            var libraryReport = await EvaluatePackageLibraryDefinitionsAsync(
                sourceDefinitions,
                FindIncompleteManifestEntries(manifests),
                FindSkippedDeveloperSourceRoots(sourceRoots));
            foreach (var line in libraryReport.Describe())
            {
                lines.Add(line);
            }

            if (libraryReport.BlockingCount > 0)
            {
                warnings += libraryReport.BlockingCount;
            }

            lines.Add(string.Empty);
            lines.Add("Dashboard widgets:");
            foreach (var widget in sourceWidgets)
            {
                Report($"Syncing widget file {widget.DestinationName}...");
                var sourcePath = ResolveSourceRelativePath(widget.SourceRoot, widget.SourcePath);
                if (!File.Exists(sourcePath))
                {
                    lines.Add($"  WARN    {widget.RepositoryKey}: widget file was not found ({sourcePath}).");
                    warnings++;
                    continue;
                }

                if (!Path.GetExtension(widget.DestinationName).Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add($"  WARN    {widget.RepositoryKey}: widget destination must be a JSON file ({widget.DestinationName}).");
                    warnings++;
                    continue;
                }

                var packagePath = Path.Join(ResolvePackageWidgetsRoot(_payloadRoot), widget.DestinationName);
                if (quickMode
                    && File.Exists(packagePath)
                    && TryReadDashboardWidgetPackageVersion(packagePath, out var packageWidgetVersion)
                    && !string.IsNullOrWhiteSpace(widget.Version)
                    && CompareVersionText(packageWidgetVersion, widget.Version) >= 0)
                {
                    lines.Add($"  OK      {widget.RepositoryKey}: fast mode accepted widget package {packageWidgetVersion}; source is {widget.Version}.");
                    unchanged++;
                    continue;
                }

                if (CopyWidgetPackageIfDifferent(sourcePath, packagePath, widget.Version))
                {
                    lines.Add(string.IsNullOrWhiteSpace(widget.Version)
                        ? $"  UPDATED {widget.RepositoryKey}: copied widget file {widget.DestinationName}."
                        : $"  UPDATED {widget.RepositoryKey}: copied widget file {widget.DestinationName} ({widget.Version}).");
                    updated++;
                }
                else
                {
                    lines.Add($"  OK      {widget.RepositoryKey}: widget file {widget.DestinationName} already matches source.");
                    unchanged++;
                }
            }

            lines.Add(string.Empty);
            lines.Add("SQL scripts:");
            foreach (var script in _config.Sql.Scripts.Where(static script => script.Enabled))
            {
                if (string.IsNullOrWhiteSpace(script.Path))
                {
                    lines.Add("  WARN    SQL script entry has no path.");
                    warnings++;
                    continue;
                }

                Report($"Syncing SQL script {script.Path}...");
                var scriptFileName = Path.GetFileName(script.Path);
                var targetPath = ResolvePackagePath(script.Path);
                if (File.Exists(targetPath))
                {
                    lines.Add($"  OK      {script.Path}: package file is present.");
                    unchanged++;
                    continue;
                }

                var sourcePath = FindSourceSqlScript(script, sourceRoots);
                if (sourcePath is null)
                {
                    // bootstrap-local.sql is generated by package-hostagent-first.ps1
                    // at packaging time and never exists in the source repositories,
                    // so a missing source is expected here rather than a problem.
                    if (scriptFileName.Equals("bootstrap-local.sql", StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add($"  OK      {script.Path}: generated at packaging time; no source to sync in this run.");
                        unchanged++;
                    }
                    else
                    {
                        lines.Add($"  WARN    {script.Path}: package file is missing and no source SQL file was found.");
                        warnings++;
                    }

                    continue;
                }

                if (scriptFileName.Equals("bootstrap-local.sql", StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(sourcePath) is { } sourceSqlRoot
                    && Path.GetDirectoryName(targetPath) is { } targetSqlRoot)
                {
                    CopyDirectory(sourceSqlRoot, targetSqlRoot);
                    CopyCurrentOpenModulePlatformSqlTree(sourceRoots, targetSqlRoot);
                    lines.Add($"  UPDATED {script.Path}: restored missing SQL bootstrap tree.");
                }
                else
                {
                    CopyFileIfDifferent(sourcePath, targetPath);
                    lines.Add($"  UPDATED {script.Path}: restored missing SQL script.");
                }

                updated++;
            }

            IReadOnlyDictionary<string, ReleaseArtifactPackagePlan>? releaseArtifactPlans = null;
            if (signing is not null)
            {
                using var gate = new PackageTiming("release-identity-gate");
                Report("Checking registered artifact identities before release signing...");
                releaseArtifactPlans = PlanReleaseArtifactPackages(sourceComponents, artifactSearchRoots, lines, signing);
                await EnforceReleaseVersionGateAsync(releaseArtifactPlans.Values, lines);

                Report("Checking the package library for artifact packages outside the configured sources...");
                var ungated = FindReleaseUngatedArtifactPackages(
                    releaseArtifactPlans.Keys,
                    EnumerateLibraryArtifactPackages());
                if (ungated.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Refusing release sync: these artifact package(s) selected for the release are not backed by any configured source component, so the release version gate never evaluated them: "
                        + string.Join(", ", ungated)
                        + ". Add the owning source repository to the developer sources or remove the file(s), then run the release again.");
                }
            }

            lines.Add(string.Empty);
            lines.Add("Artifact packages:");
            var restores = new DotNetRestorePlan(
                (root, key) => sourceComponents
                    .Where(c => c.SourceRoot == root && c.RepositoryKey == key && !string.IsNullOrWhiteSpace(c.ProjectPath))
                    .Where(c => releaseArtifactPlans is null ||
                        releaseArtifactPlans[GetArtifactPackageFileName(c)].ReusablePackagePath is null)
                    .Select(ResolveComponentProjectFile),
                message => lines.Add($"  BUILD   {message}"));
            foreach (var component in sourceComponents)
            {
                using var refresh = new PackageTiming($"artifact-refresh {component.RepositoryKey} {component.ComponentKey}");
                Report($"Syncing artifact package {component.ComponentKey} {component.Version}...");
                var packageName = GetArtifactPackageFileName(component);
                var expectedTarget = component.RelativePathTemplate.Replace("{version}", component.Version, StringComparison.OrdinalIgnoreCase);
                var libraryPath = Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName);
                var current = FindConfiguredArtifact(component);

                if (signing is not null)
                {
                    var expectedSource = $"data/global/artifacts/{packageName}";
                    var payloadPath = ResolvePackagePath(expectedSource);
                    var signedPackage = ResolveReleaseArtifactPackage(
                        releaseArtifactPlans![packageName], lines, restores, signing);
                    var copied = CopyFileIfDifferent(signedPackage, libraryPath);
                    CopyArtifactBuildStampIfPresent(signedPackage, libraryPath);
                    if (current is not null)
                    {
                        copied |= CopyFileIfDifferent(signedPackage, payloadPath);
                        CopyArtifactBuildStampIfPresent(signedPackage, payloadPath);
                        if (!string.Equals(current.Source, expectedSource, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(current.Target, expectedTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            current.Source = expectedSource;
                            current.Target = expectedTarget;
                            configUpdated = true;
                        }
                    }

                    signing.VerifyArchive(libraryPath);
                    if (current is not null && !string.Equals(libraryPath, payloadPath, StringComparison.OrdinalIgnoreCase))
                    {
                        signing.VerifyArchive(payloadPath);
                    }

                    if (copied)
                    {
                        lines.Add($"  UPDATED {component.ComponentKey}: copied verified release artifact {packageName}.");
                        updated++;
                    }
                    else
                    {
                        lines.Add($"  OK      {component.ComponentKey}: verified release artifact {packageName} is current.");
                        unchanged++;
                    }

                    continue;
                }

                var sourcePackage = quickMode || string.IsNullOrWhiteSpace(component.ProjectPath)
                    ? FindSourceArtifactPackage(packageName, artifactSearchRoots)
                    : null;

                if (current is not null)
                {
                    var expectedSource = $"data/global/artifacts/{packageName}";
                    var payloadPath = ResolvePackagePath(expectedSource);
                    var targetMatches = string.Equals(
                        NormalizePathForMatch(current.Target),
                        NormalizePathForMatch(expectedTarget),
                        StringComparison.OrdinalIgnoreCase);

                    if (!targetMatches)
                    {
                        if (sourcePackage is null)
                        {
                            sourcePackage = ResolveOrBuildSourceArtifactPackage(
                                component,
                                packageName,
                                artifactSearchRoots,
                                builtPackages, restores,
                                lines,
                                existingPackagePath: File.Exists(payloadPath) ? payloadPath : null);
                            if (sourcePackage is null)
                            {
                                lines.Add($"  WARN    {component.ComponentKey}: package target is {current.Target}, source expects {expectedTarget}, but {packageName} was not found and could not be selectively built.");
                                warnings++;
                                continue;
                            }
                        }

                        var copiedPayload = CopyFileIfDifferent(sourcePackage, payloadPath);
                        var copiedLibrary = CopyFileIfDifferent(sourcePackage, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                        CopyArtifactBuildStampIfPresent(sourcePackage, payloadPath);
                        CopyArtifactBuildStampIfPresent(sourcePackage, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                        current.Source = expectedSource;
                        current.Target = expectedTarget;
                        if (copiedPayload || copiedLibrary)
                        {
                            lines.Add($"  UPDATED {component.ComponentKey}: copied {packageName} and updated artifact target to {expectedTarget}.");
                            updated++;
                        }
                        else
                        {
                            lines.Add($"  OK      {component.ComponentKey}: artifact package is present; target normalized to {expectedTarget} for this run.");
                            unchanged++;
                        }

                        configUpdated = true;
                        continue;
                    }

                    if (quickMode && File.Exists(payloadPath))
                    {
                        if (!File.Exists(libraryPath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(libraryPath))!);
                            File.Copy(payloadPath, libraryPath, overwrite: false);
                            CopyArtifactBuildStampIfPresent(payloadPath, libraryPath);
                            lines.Add($"  UPDATED {component.ComponentKey}: mirrored existing package payload to the package library.");
                            updated++;
                        }

                        if (!string.Equals(current.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
                        {
                            current.Source = expectedSource;
                            configUpdated = true;
                            lines.Add($"  UPDATED {component.ComponentKey}: using package library artifact {expectedSource} for this run.");
                            updated++;
                        }
                        else
                        {
                            lines.Add($"  OK      {component.ComponentKey}: fast mode accepted existing artifact package {component.Version}.");
                            unchanged++;
                        }

                        continue;
                    }

                    if (quickMode && File.Exists(libraryPath))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(payloadPath))!);
                        File.Copy(libraryPath, payloadPath, overwrite: false);
                        CopyArtifactBuildStampIfPresent(libraryPath, payloadPath);
                        current.Source = expectedSource;
                        configUpdated = true;
                        lines.Add($"  UPDATED {component.ComponentKey}: restored package payload from library artifact {packageName}.");
                        updated++;
                        continue;
                    }

                    if (File.Exists(payloadPath))
                    {
                        sourcePackage ??= ResolveOrBuildSourceArtifactPackage(
                            component,
                            packageName,
                            artifactSearchRoots,
                            builtPackages, restores,
                            lines,
                            existingPackagePath: payloadPath);

                        // A selective build that produced nothing is a failure, and this
                        // branch used to fall through to "OK: artifact package is present"
                        // -- the previously built payload is indeed present, which is
                        // exactly why the report was wrong. The sibling branch above already
                        // warns and counts it; this one, reached in restore mode
                        // (--full-content-check), reported success for a build that did not
                        // happen (R7-G5).
                        //
                        // No quickMode test here: fast mode returns from the two blocks
                        // above, so this line is only reachable with quickMode false. The
                        // first version of this guard said so anyway, which made it look
                        // conditional on something that could not vary -- the same
                        // decorative-condition trap R7-D5 was about, in code written to fix
                        // R7-G5. CodeQL's constant-condition rule caught it.
                        if (sourcePackage is null && !string.IsNullOrWhiteSpace(component.ProjectPath))
                        {
                            lines.Add($"  WARN    {component.ComponentKey}: {packageName} could not be selectively built; the existing payload was left in place and is NOT known to match the source.");
                            warnings++;
                            continue;
                        }

                        var mirroredLibraryPath = Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName);
                        var refreshed = TryRefreshPackageLibraryArtifactFromSource(
                            sourcePackage,
                            payloadPath,
                            mirroredLibraryPath,
                            component.ComponentKey,
                            lines);
                        if (refreshed)
                        {
                            updated++;
                        }

                        if (!string.Equals(current.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
                        {
                            current.Source = expectedSource;
                            configUpdated = true;
                            lines.Add($"  UPDATED {component.ComponentKey}: using package library artifact {expectedSource} for this run.");
                            updated++;
                        }
                        else if (!refreshed)
                        {
                            lines.Add($"  OK      {component.ComponentKey}: artifact package is present.");
                            unchanged++;
                        }

                        if (!File.Exists(mirroredLibraryPath))
                        {
                            CopyFileIfDifferent(payloadPath, mirroredLibraryPath);
                        }

                        continue;
                    }

                    var currentSourcePath = ResolvePackagePath(current.Source);
                    if (File.Exists(currentSourcePath))
                    {
                        if (quickMode)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(payloadPath))!);
                            File.Copy(currentSourcePath, payloadPath, overwrite: false);
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(libraryPath))!);
                            File.Copy(currentSourcePath, libraryPath, overwrite: false);
                            CopyArtifactBuildStampIfPresent(currentSourcePath, payloadPath);
                            CopyArtifactBuildStampIfPresent(currentSourcePath, libraryPath);
                            current.Source = expectedSource;
                            configUpdated = true;
                            lines.Add($"  UPDATED {component.ComponentKey}: fast mode normalized existing artifact package path to {expectedSource}.");
                            updated++;
                            continue;
                        }

                        sourcePackage ??= ResolveOrBuildSourceArtifactPackage(
                            component,
                            packageName,
                            artifactSearchRoots,
                            builtPackages, restores,
                            lines,
                            existingPackagePath: currentSourcePath);

                        // Same failure as above, one branch over: falling back to
                        // currentSourcePath copies the previously built package and then
                        // reports OK, so a failed build looks identical to a successful one
                        // (R7-G5). Reporting the fallback is what makes the two
                        // distinguishable.
                        //
                        // The quickMode block directly above ends in continue, so this line
                        // only runs with quickMode false. See the note at the sibling guard.
                        if (sourcePackage is null && !string.IsNullOrWhiteSpace(component.ProjectPath))
                        {
                            lines.Add($"  WARN    {component.ComponentKey}: {packageName} could not be selectively built; falling back to the configured package at {currentSourcePath}, which is NOT known to match the source.");
                            warnings++;
                        }

                        var packageToCopy = sourcePackage ?? currentSourcePath;
                        CopyFileIfDifferent(packageToCopy, payloadPath);
                        CopyFileIfDifferent(packageToCopy, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                        CopyArtifactBuildStampIfPresent(packageToCopy, payloadPath);
                        CopyArtifactBuildStampIfPresent(packageToCopy, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                        if (!string.Equals(current.Source, expectedSource, StringComparison.OrdinalIgnoreCase))
                        {
                            current.Source = expectedSource;
                            configUpdated = true;
                            lines.Add($"  UPDATED {component.ComponentKey}: moved configured artifact source to package library path {expectedSource} for this run.");
                            updated++;
                        }
                        else
                        {
                            lines.Add($"  OK      {component.ComponentKey}: configured artifact source is present ({current.Source}).");
                            unchanged++;
                        }

                        continue;
                    }

                    if (sourcePackage is null)
                    {
                        sourcePackage = ResolveOrBuildSourceArtifactPackage(
                            component,
                            packageName,
                            artifactSearchRoots,
                            builtPackages, restores,
                            lines,
                            existingPackagePath: null);
                        if (sourcePackage is null)
                        {
                            lines.Add($"  WARN    {component.ComponentKey}: configured artifact source is missing and {packageName} was not found and could not be selectively built.");
                            warnings++;
                            continue;
                        }
                    }

                    CopyFileIfDifferent(sourcePackage, payloadPath);
                    CopyFileIfDifferent(sourcePackage, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                    CopyArtifactBuildStampIfPresent(sourcePackage, payloadPath);
                    CopyArtifactBuildStampIfPresent(sourcePackage, Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName));
                    if (!string.Equals(current.Source, expectedSource, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(current.Target, expectedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        current.Source = expectedSource;
                        current.Target = expectedTarget;
                        configUpdated = true;
                    }

                    lines.Add($"  UPDATED {component.ComponentKey}: restored missing artifact package {packageName}.");
                    updated++;
                    continue;
                }

                if (File.Exists(libraryPath))
                {
                    if (quickMode)
                    {
                        lines.Add($"  OK      {component.ComponentKey}: fast mode accepted package library artifact {packageName}.");
                        unchanged++;
                        continue;
                    }

                    sourcePackage ??= ResolveOrBuildSourceArtifactPackage(
                        component,
                        packageName,
                        artifactSearchRoots,
                        builtPackages, restores,
                        lines,
                        existingPackagePath: libraryPath);

                    if (sourcePackage is null && !string.IsNullOrWhiteSpace(component.ProjectPath))
                    {
                        lines.Add($"  WARN    {component.ComponentKey}: {packageName} could not be selectively built; the existing package library artifact was left in place and is NOT known to match the source.");
                        warnings++;
                        continue;
                    }

                    if (TryRefreshPackageLibraryArtifactFromSource(
                            sourcePackage,
                            libraryPath,
                            null,
                            component.ComponentKey,
                            lines))
                    {
                        updated++;
                    }
                    else
                    {
                        lines.Add($"  OK      {component.ComponentKey}: package library artifact is present.");
                        unchanged++;
                    }

                    continue;
                }

                if (sourcePackage is null)
                {
                    sourcePackage = ResolveOrBuildSourceArtifactPackage(
                        component,
                        packageName,
                        artifactSearchRoots,
                        builtPackages, restores,
                        lines,
                        existingPackagePath: null);
                    if (sourcePackage is null)
                    {
                        lines.Add($"  WARN    {component.ComponentKey}: {packageName} was not found and could not be selectively built. Build the artifact first or use Create updated installer package.");
                        warnings++;
                        continue;
                    }
                }

                CopyFileIfDifferent(sourcePackage, libraryPath);
                CopyArtifactBuildStampIfPresent(sourcePackage, libraryPath);
                lines.Add($"  UPDATED {component.ComponentKey}: copied package library artifact {packageName}.");
                updated++;
            }

            if (TryUpdateHostAgentPackagePathFromSyncedArtifacts(sourceComponents, lines))
            {
                updated++;
                configUpdated = true;
            }

            lines.Add(string.Empty);
            lines.Add($"Summary: {updated} updated, {unchanged} already current, {warnings} warning(s).");
            if (_unbumpedVersionWarningCount > 0)
            {
                // Deliberately not counted as a blocking warning (R8-P6-3): this cannot see the
                // target host registry, so a component that was rebuilt but never imported would
                // be a false positive. The host rejects a genuine conflict at import with a precise
                // error; this line only makes the cause visible before that happens.
                lines.Add(
                    $"Note: {_unbumpedVersionWarningCount} component(s) were rebuilt at an unchanged version. "
                    + "Bump them before deploying if those versions are already registered on the target host.");
            }

            return new DeveloperPackageObjectSyncResult(warnings > 0, configUpdated, lines);
        }

        private Task<DeveloperPackageObjectSyncResult> SyncAllProfilePackageObjectsCoreAsync(Action<string>? progress = null)
        {
            void Report(string message) => progress?.Invoke(message);

            var hostProfiles = _configProfiles
                .Where(static profile => TryResolveInstallerHostProfileKey(profile.ConfigPath, out _))
                .ToList();
            var lines = new List<string>
            {
                "All-profile host package object preparation:",
                $"  Installer package: {_payloadRoot}",
                $"  Host profiles discovered: {hostProfiles.Count}",
                string.Empty
            };
            var warnings = 0;
            var synced = 0;
            var skipped = 0;
            var seenProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hookSourceRoots = Array.Empty<string>();
            var nonHostProfiles = _configProfiles.Count - hostProfiles.Count;
            if (nonHostProfiles > 0)
            {
                lines.Add($"  Non-host config profiles skipped: {nonHostProfiles}");
                lines.Add(string.Empty);
            }

            try
            {
                Report("Resolving optional developer source roots for host-profile object hooks...");
                hookSourceRoots = ResolveDeveloperSourceRoots(throwIfMissing: false).ToArray();
                if (hookSourceRoots.Length == 0)
                {
                    lines.Add("Host-profile hooks: skipped - no local developer source roots are available.");
                }
                else
                {
                    lines.Add("Host-profile hook source roots:");
                    foreach (var sourceRoot in hookSourceRoots)
                    {
                        lines.Add($"  {sourceRoot}");
                    }
                }
            }
            catch (SystemException ex)
            {
                warnings++;
                lines.Add($"WARN: Host-profile hooks are skipped because source roots could not be resolved: {ex.Message}");
            }

            lines.Add(string.Empty);

            foreach (var profile in hostProfiles.OrderBy(static item => item.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                if (!seenProfiles.Add(Path.GetFullPath(profile.ConfigPath)))
                {
                    continue;
                }

                Report($"Preparing host profile {profile.DisplayName}...");
                try
                {
                    var profilePayloadRoot = ResolvePayloadRoot(_cli, profile.ConfigPath);
                    lines.Add($"> Profile {profile.DisplayName}");
                    lines.Add($"  Config: {profile.ConfigPath}");
                    lines.Add($"  Package root: {profilePayloadRoot}");

                    warnings += SyncHostSpecificPackageObjectsCore(
                        hookSourceRoots,
                        lines,
                        profile.ConfigPath,
                        profilePayloadRoot,
                        Report);

                    synced++;
                    Report($"Prepared host profile {profile.DisplayName}.");
                    lines.Add(string.Empty);
                }
                catch (SystemException ex)
                {
                    warnings++;
                    skipped++;
                    lines.Add($"> Profile {profile.DisplayName}: skipped - {ex.Message}");
                    Report($"Skipped host profile {profile.DisplayName}: {ex.Message}");
                }
            }

            if (synced == 0)
            {
                warnings++;
                lines.Add("WARN: No readable host profiles were found.");
            }

            lines.Add($"Summary: {synced} profile(s) prepared, {skipped} skipped, {warnings} warning(s).");
            return Task.FromResult(new DeveloperPackageObjectSyncResult(warnings > 0, false, lines));
        }

        private int SyncHostSpecificPackageObjectsCore(
            IReadOnlyList<string> sourceRoots,
            List<string> lines,
            string? configPathOverride = null,
            string? payloadRootOverride = null,
            Action<string>? progress = null)
        {
            var warnings = 0;
            var copied = 0;
            var unchanged = 0;
            var configPath = configPathOverride ?? _configPath;
            var payloadRoot = payloadRootOverride ?? _payloadRoot;
            var targetHostProfile = TryResolveInstallerHostProfileKey(configPath, out var hostProfileKey)
                ? hostProfileKey
                : string.Empty;
            var profileDirectory = Path.GetDirectoryName(configPath) ?? Environment.CurrentDirectory;

            lines.Add("  Host-specific package objects:");
            if (string.IsNullOrWhiteSpace(targetHostProfile))
            {
                lines.Add("    WARN    could not resolve target host profile from config path.");
                return 1;
            }

            lines.Add($"    Target host profile: {targetHostProfile}");
            var hostArchiveRoot = Path.Join(payloadRoot, "data", "hosts", targetHostProfile);
            progress?.Invoke($"Preparing host archive {targetHostProfile}...");
            Directory.CreateDirectory(hostArchiveRoot);

            foreach (var folder in GetHostSpecificObjectFolders())
            {
                var sourceFolder = Path.Join(profileDirectory, folder.FolderName);
                if (!Directory.Exists(sourceFolder))
                {
                    continue;
                }

                CopyHostSpecificObjectDirectory(
                    sourceFolder,
                    Path.Join(hostArchiveRoot, folder.FolderName),
                    folder,
                    payloadRoot,
                    lines,
                    ref copied,
                    ref unchanged,
                    ref warnings);
            }

            if (File.Exists(configPath))
            {
                progress?.Invoke($"Reading host profile {targetHostProfile}...");
                using var document = JsonDocument.Parse(File.ReadAllText(configPath));
                CopyHostSpecificObjectLists(
                    document.RootElement,
                    profileDirectory,
                    hostArchiveRoot,
                    "profile",
                    payloadRoot,
                    lines,
                    ref copied,
                    ref unchanged,
                    ref warnings);

                if (document.RootElement.TryGetProperty("modules", out var modules)
                    && modules.ValueKind == JsonValueKind.Object)
                {
                    foreach (var module in modules.EnumerateObject())
                    {
                        CopyHostSpecificObjectLists(
                            module.Value,
                            profileDirectory,
                            hostArchiveRoot,
                            $"module {module.Name}",
                            payloadRoot,
                            lines,
                            ref copied,
                            ref unchanged,
                            ref warnings);
                    }
                }
            }

            warnings += RunHostProfileObjectHooks(
                sourceRoots,
                targetHostProfile,
                hostArchiveRoot,
                configPath,
                payloadRoot,
                lines,
                ref copied,
                ref unchanged,
                progress);

            lines.Add($"    Summary: {copied} copied/updated, {unchanged} already current, {warnings} warning(s).");
            return warnings;
        }

        private static IReadOnlyList<HostSpecificObjectFolder> GetHostSpecificObjectFolders()
            =>
            [
                new("host-configs", "hostConfigurationFiles", IsJsonOrZipFile),
                new("config-overlays", "configOverlayFiles", IsJsonOrZipFile),
                new("widgets", "widgetFiles", static path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)),
                new("widget-data", "widgetDataFiles", static path => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ];

        private void CopyHostSpecificObjectDirectory(
            string sourceFolder,
            string targetFolder,
            HostSpecificObjectFolder folder,
            string payloadRoot,
            List<string> lines,
            ref int copied,
            ref int unchanged,
            ref int warnings)
        {
            foreach (var sourcePath in Directory.EnumerateFiles(sourceFolder, "*.*", SearchOption.AllDirectories)
                         .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (!folder.Filter(sourcePath))
                {
                    continue;
                }

                var relativePath = Path.GetRelativePath(sourceFolder, sourcePath);
                CopyHostSpecificObjectFile(
                    sourcePath,
                    targetFolder,
                    relativePath,
                    $"{folder.FolderName}/{relativePath}",
                    payloadRoot,
                    lines,
                    ref copied,
                    ref unchanged,
                    ref warnings);
            }
        }

        private void CopyHostSpecificObjectLists(
            JsonElement profile,
            string profileDirectory,
            string hostArchiveRoot,
            string sourceLabel,
            string payloadRoot,
            List<string> lines,
            ref int copied,
            ref int unchanged,
            ref int warnings)
        {
            foreach (var folder in GetHostSpecificObjectFolders())
            {
                if (!profile.TryGetProperty(folder.ProfileListName, out var list)
                    || list.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var entry in list.EnumerateArray())
                {
                    if (!TryResolveHostSpecificProfileEntry(
                            entry,
                            profileDirectory,
                            folder,
                            out var sourcePath,
                            out var destinationName,
                            out var warning))
                    {
                        warnings++;
                        lines.Add($"    WARN    {sourceLabel}/{folder.ProfileListName}: {warning}");
                        continue;
                    }

                    CopyHostSpecificObjectFile(
                        sourcePath,
                        Path.Join(hostArchiveRoot, folder.FolderName),
                        destinationName,
                        $"{sourceLabel}/{folder.ProfileListName}/{destinationName}",
                        payloadRoot,
                        lines,
                        ref copied,
                        ref unchanged,
                        ref warnings);
                }
            }
        }

        private static bool TryResolveHostSpecificProfileEntry(
            JsonElement entry,
            string profileDirectory,
            HostSpecificObjectFolder folder,
            out string sourcePath,
            out string destinationName,
            out string warning)
        {
            sourcePath = string.Empty;
            destinationName = string.Empty;
            warning = string.Empty;

            if (entry.ValueKind == JsonValueKind.String)
            {
                var value = entry.GetString() ?? string.Empty;
                var separatorIndex = value.IndexOf('=');
                if (separatorIndex >= 0)
                {
                    destinationName = value[..separatorIndex].Trim();
                    sourcePath = value[(separatorIndex + 1)..].Trim();
                }
                else
                {
                    sourcePath = value.Trim();
                    destinationName = Path.GetFileName(sourcePath);
                }
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                sourcePath = TryGetStringProperty(entry, "sourcePath");
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    sourcePath = TryGetStringProperty(entry, "path");
                }

                destinationName = TryGetStringProperty(entry, "destinationName");
            }
            else
            {
                warning = "entry must be a string or object.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                warning = "source path is empty.";
                return false;
            }

            sourcePath = ResolveProfileRelativePath(sourcePath, profileDirectory);
            if (!File.Exists(sourcePath))
            {
                warning = $"source file was not found: {sourcePath}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(destinationName))
            {
                destinationName = Path.GetFileName(sourcePath);
            }

            destinationName = NormalizeUniversalPackagePath(destinationName);
            if (string.IsNullOrWhiteSpace(destinationName))
            {
                warning = "destination name is empty.";
                return false;
            }

            if (!folder.Filter(destinationName))
            {
                warning = $"destination file type is not supported for {folder.FolderName}: {destinationName}";
                return false;
            }

            return true;
        }

        private static string TryGetStringProperty(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out var property)
                && property.ValueKind == JsonValueKind.String
                ? property.GetString() ?? string.Empty
                : string.Empty;
        }

        private static string ResolveProfileRelativePath(string path, string profileDirectory)
            => Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Join(profileDirectory, path.Replace('/', Path.DirectorySeparatorChar)));

        private static string ResolveSourceRelativePath(string sourceRoot, string path)
            => Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Join(sourceRoot, path.Replace('/', Path.DirectorySeparatorChar)));

        private void CopyHostSpecificObjectFile(
            string sourcePath,
            string targetRoot,
            string destinationName,
            string displayName,
            string payloadRoot,
            List<string> lines,
            ref int copied,
            ref int unchanged,
            ref int warnings)
        {
            try
            {
                var normalizedDestination = NormalizeUniversalPackagePath(destinationName);
                var targetPath = CombineUnderRoot(targetRoot, normalizedDestination);
                if (Path.GetFullPath(sourcePath).Equals(Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase)
                    || !CopyFileIfDifferent(sourcePath, targetPath))
                {
                    unchanged++;
                    lines.Add($"    OK      {displayName}: already current.");
                    return;
                }

                copied++;
                lines.Add($"    UPDATED {displayName}: copied to {GetDisplayPath(payloadRoot, targetPath)}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                warnings++;
                lines.Add($"    WARN    {displayName}: {ex.Message}");
            }
        }

        private int RunHostProfileObjectHooks(
            IReadOnlyList<string> sourceRoots,
            string targetHostProfile,
            string hostArchiveRoot,
            string hostProfilePath,
            string payloadRoot,
            List<string> lines,
            ref int copied,
            ref int unchanged,
            Action<string>? progress = null)
        {
            var warnings = 0;
            foreach (var sourceRoot in sourceRoots.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                var hookPath = Path.Join(sourceRoot, "scripts", "omp", "build-host-profile-objects.ps1");
                if (!File.Exists(hookPath))
                {
                    continue;
                }

                var moduleKeys = ReadRepositoryModuleKeys(sourceRoot);
                if (moduleKeys.Count == 0)
                {
                    continue;
                }

                var tempRoot = Path.Join(
                    Path.GetTempPath(),
                    "omp-host-profile-objects-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(tempRoot);
                    var arguments = new List<string>
                    {
                        "-NoProfile",
                        "-File",
                        hookPath,
                        "-RepositoryRoot",
                        sourceRoot,
                        "-OutputRoot",
                        tempRoot,
                        "-HostProfilePath",
                        hostProfilePath,
                        "-TargetHostProfile",
                        targetHostProfile,
                        "-Configuration",
                        "Release",
                        "-ModuleKey"
                    };
                    arguments.AddRange(moduleKeys);

                    var result = RunProcess(
                        "powershell",
                        arguments,
                        throwOnFailure: false,
                        workingDirectory: sourceRoot,
                        timeout: TimeSpan.FromMinutes(5));
                    if (result.ExitCode != 0)
                    {
                        warnings++;
                        lines.Add($"    WARN    {Path.GetFileName(sourceRoot)} host-profile hook failed: {result.StdOut}{result.StdErr}");
                        continue;
                    }

                    foreach (var folder in GetHostSpecificObjectFolders())
                    {
                        var generatedRoot = Path.Join(tempRoot, folder.FolderName);
                        if (!Directory.Exists(generatedRoot))
                        {
                            continue;
                        }

                        CopyHostSpecificObjectDirectory(
                            generatedRoot,
                            Path.Join(hostArchiveRoot, folder.FolderName),
                            folder,
                            payloadRoot,
                            lines,
                            ref copied,
                            ref unchanged,
                            ref warnings);
                    }
                }
                finally
                {
                    DeleteDirectoryBestEffort(tempRoot);
                }
            }

            return warnings;
        }

        private static IReadOnlyList<string> ReadRepositoryModuleKeys(string sourceRoot)
        {
            var manifestPath = Path.Join(sourceRoot, "omp-components.json");
            if (!File.Exists(manifestPath))
            {
                return [];
            }

            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (document.RootElement.TryGetProperty("moduleDefinitions", out var definitions)
                && definitions.ValueKind == JsonValueKind.Array)
            {
                foreach (var moduleKey in definitions.EnumerateArray()
                    .Select(static definition => TryGetStringProperty(definition, "moduleKey"))
                    .Where(static moduleKey => !string.IsNullOrWhiteSpace(moduleKey)))
                {
                    keys.Add(moduleKey!.Trim());
                }
            }

            if (document.RootElement.TryGetProperty("components", out var components)
                && components.ValueKind == JsonValueKind.Array)
            {
                foreach (var moduleKey in components.EnumerateArray()
                    .Select(static component => TryGetStringProperty(component, "moduleKey"))
                    .Where(static moduleKey => !string.IsNullOrWhiteSpace(moduleKey)))
                {
                    keys.Add(moduleKey!.Trim());
                }
            }

            return keys.OrderBy(static key => key, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private bool TryUpdateHostAgentPackagePathFromSyncedArtifacts(
            IReadOnlyList<ManifestComponent> sourceComponents,
            List<string> lines)
        {
            var component = sourceComponents.FirstOrDefault(static component =>
                component.PackageType.Equals("host-agent", StringComparison.OrdinalIgnoreCase));
            if (component is null)
            {
                return false;
            }

            var expectedSource = $"data/global/artifacts/{GetArtifactPackageFileName(component)}";
            var expectedPath = ResolvePackagePath(expectedSource);
            if (!File.Exists(expectedPath))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_config.HostAgent.PackagePath)
                && File.Exists(ResolvePackagePath(_config.HostAgent.PackagePath)))
            {
                return false;
            }

            _config.HostAgent.PackagePath = expectedSource;
            lines.Add($"  UPDATED HostAgent package path: using synced package {expectedSource} for this run.");
            return true;
        }

        private string? FindSourceSqlScript(SqlScriptOptions script, IReadOnlyList<string> sourceRoots)
        {
            var relativePath = script.Path.Replace('/', Path.DirectorySeparatorChar);
            var fileName = Path.GetFileName(relativePath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_config.DeveloperSource.PackageConfigPath))
            {
                var packageConfigDirectory = Path.GetDirectoryName(Path.GetFullPath(_config.DeveloperSource.PackageConfigPath));
                if (!string.IsNullOrWhiteSpace(packageConfigDirectory))
                {
                    candidates.Add(Path.Join(packageConfigDirectory, relativePath));
                    candidates.Add(Path.Join(packageConfigDirectory, "sql", fileName));
                    if (Directory.Exists(packageConfigDirectory))
                    {
                        candidates.AddRange(Directory
                            .EnumerateFiles(packageConfigDirectory, fileName, SearchOption.AllDirectories)
                            .Order(StringComparer.OrdinalIgnoreCase));
                    }
                }
            }

            foreach (var sourceRoot in sourceRoots)
            {
                candidates.Add(Path.Join(sourceRoot, relativePath));
                var artifactsRoot = Path.Join(sourceRoot, "artifacts");
                if (Directory.Exists(artifactsRoot))
                {
                    candidates.AddRange(Directory
                        .EnumerateFiles(artifactsRoot, fileName, SearchOption.AllDirectories)
                        .OrderByDescending(static path => path.Contains("hostagent-first-public", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(static path => path.Contains("hostagent-first-generic", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(static path => path, StringComparer.OrdinalIgnoreCase));
                }
            }

            return candidates
                .Select(Path.GetFullPath)
                .FirstOrDefault(File.Exists);
        }

        private static void CopyCurrentOpenModulePlatformSqlTree(
            IReadOnlyList<string> sourceRoots,
            string targetSqlRoot)
        {
            var openModulePlatformRoot = sourceRoots.FirstOrDefault(IsDeveloperSourceRoot);
            if (string.IsNullOrWhiteSpace(openModulePlatformRoot))
            {
                return;
            }

            CopySqlFiles(Path.Join(openModulePlatformRoot, "sql"), Path.Join(targetSqlRoot, "OpenModulePlatform"));
            CopySqlDirectory(openModulePlatformRoot, "OpenModulePlatform.Auth", Path.Join(targetSqlRoot, "OpenModulePlatform.Auth"));
            CopySqlDirectory(openModulePlatformRoot, "OpenModulePlatform.Portal", Path.Join(targetSqlRoot, "OpenModulePlatform.Portal"));
            CopySqlDirectory(openModulePlatformRoot, "OpenModulePlatform.Web.ContentWebAppModule", Path.Join(targetSqlRoot, "OpenModulePlatform.Web.ContentWebAppModule"));
            CopySqlDirectory(openModulePlatformRoot, "OpenModulePlatform.Web.iFrameWebAppModule", Path.Join(targetSqlRoot, "OpenModulePlatform.Web.iFrameWebAppModule"));
            CopySqlDirectory(openModulePlatformRoot, Path.Join("examples", "WebAppModule"), Path.Join(targetSqlRoot, "examples", "WebAppModule"));
            CopySqlDirectory(openModulePlatformRoot, Path.Join("examples", "WebAppBlazorModule"), Path.Join(targetSqlRoot, "examples", "WebAppBlazorModule"));
            CopySqlDirectory(openModulePlatformRoot, Path.Join("examples", "ServiceAppModule"), Path.Join(targetSqlRoot, "examples", "ServiceAppModule"));
            CopySqlDirectory(openModulePlatformRoot, Path.Join("examples", "WorkerAppModule"), Path.Join(targetSqlRoot, "examples", "WorkerAppModule"));
        }

        private static void CopySqlDirectory(string sourceRoot, string projectRelativePath, string targetDirectory)
        {
            var sourceDirectory = Path.Join(sourceRoot, projectRelativePath, "sql");
            if (!Directory.Exists(sourceDirectory))
            {
                sourceDirectory = Path.Join(sourceRoot, projectRelativePath, "Sql");
            }

            CopySqlFiles(sourceDirectory, targetDirectory);
        }

        private static void CopySqlFiles(string sourceDirectory, string targetDirectory)
        {
            if (!Directory.Exists(sourceDirectory))
            {
                return;
            }

            Directory.CreateDirectory(targetDirectory);
            foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*.sql", SearchOption.TopDirectoryOnly))
            {
                File.Copy(
                    sourceFile,
                    Path.Join(targetDirectory, Path.GetFileName(sourceFile)),
                    overwrite: true);
            }
        }

        private IEnumerable<string> EnumerateArtifactPackageSearchRoots(IReadOnlyList<string> sourceRoots)
        {
            var roots = new List<string>();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddIfDirectory(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                var fullPath = Path.GetFullPath(path);
                if (Directory.Exists(fullPath) && emitted.Add(fullPath))
                {
                    roots.Add(fullPath);
                }
            }

            foreach (var sourceRoot in sourceRoots)
            {
                AddIfDirectory(Path.Join(sourceRoot, "artifacts", "omp-objects", "artifacts"));
                AddIfDirectory(Path.Join(sourceRoot, "artifacts"));
            }

            return roots;
        }

        private static bool TryRefreshPackageLibraryArtifactFromSource(
            string? sourcePackage,
            string packageLibraryPath,
            string? mirrorPath,
            string componentKey,
            List<string> lines)
        {
            if (string.IsNullOrWhiteSpace(sourcePackage) || !File.Exists(sourcePackage))
            {
                return false;
            }

            var sourceFullPath = Path.GetFullPath(sourcePackage);
            var libraryFullPath = Path.GetFullPath(packageLibraryPath);
            if (sourceFullPath.Equals(libraryFullPath, StringComparison.OrdinalIgnoreCase)
                || FilesHaveSameContent(sourceFullPath, libraryFullPath))
            {
                return false;
            }

            CopyFileIfDifferent(sourceFullPath, libraryFullPath);
            CopyArtifactBuildStampIfPresent(sourceFullPath, libraryFullPath);
            if (!string.IsNullOrWhiteSpace(mirrorPath)
                && !sourceFullPath.Equals(Path.GetFullPath(mirrorPath), StringComparison.OrdinalIgnoreCase))
            {
                CopyFileIfDifferent(sourceFullPath, mirrorPath);
                CopyArtifactBuildStampIfPresent(sourceFullPath, mirrorPath);
            }

            lines.Add($"  UPDATED {componentKey}: refreshed package library artifact from source package.");
            return true;
        }

        /// <summary>
        /// Warns when a component is about to be rebuilt at a version it has already been built
        /// at, which is the local, early symptom of a missing version bump.
        /// </summary>
        /// <remarks>
        /// R8-P6-3. Without this the first sign of trouble is the host rejecting the package
        /// minutes later with "already exists ... use a new version number for changed artifact
        /// content", after a full refresh-and-stage cycle. The lockstep validator catches the same
        /// mistake, but only against origin/main -- so a component bumped once and then edited
        /// again before the push looks correct to it while the host has already registered that
        /// version. This check compares against what was actually built here, which is the state
        /// the host agrees with.
        /// </remarks>
        private void WarnWhenRebuildingUnbumpedVersion(
            ManifestComponent component,
            string? existingPackagePath,
            List<string> lines)
        {
            if (string.IsNullOrWhiteSpace(existingPackagePath))
            {
                return;
            }

            var stampPath = GetArtifactBuildStampPath(existingPackagePath);
            if (!File.Exists(stampPath))
            {
                return;
            }

            try
            {
                var stampDocument = JsonNode.Parse(File.ReadAllText(stampPath, Encoding.UTF8));
                var stampedVersion = GetJsonStringProperty(stampDocument, "artifactVersion");
                if (!string.Equals(stampedVersion, component.Version, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _unbumpedVersionWarningCount++;

                // The two cases are separate findings; ArtifactSourceStamp owns the wording and
                // the reasoning. A scoped stamp measures this artifact's own sources; without one
                // the stamp is repository-wide and any commit forces a rebuild.
                lines.Add(ArtifactSourceStamp.BuildUnbumpedVersionWarning(
                    component.ComponentKey,
                    component.Version,
                    TryGetScopedSourceStateStamp(component) is not null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A stamp we cannot read is not worth failing a sync over.
            }
        }

        private bool TryReuseStampedArtifactPackage(
            ManifestComponent component,
            string packageName,
            string packagePath,
            List<string> lines,
            bool reportReuse = true)
        {
            if (!File.Exists(packagePath))
            {
                return false;
            }

            var stampPath = GetArtifactBuildStampPath(packagePath);
            if (!File.Exists(stampPath))
            {
                return false;
            }

            var expectedStamp = BuildArtifactSourceStamp(component, packageName);
            if (string.IsNullOrWhiteSpace(expectedStamp))
            {
                return false;
            }

            try
            {
                var stampDocument = JsonNode.Parse(File.ReadAllText(stampPath, Encoding.UTF8));
                var actualStamp = GetJsonStringProperty(stampDocument, "sourceStamp");
                if (!string.Equals(actualStamp, expectedStamp, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (reportReuse)
                {
                    lines.Add($"  OK      {component.ComponentKey}: source stamp matches existing artifact package; build skipped.");
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }

        private void WriteArtifactBuildStamp(
            ManifestComponent component,
            string packageName,
            string packagePath)
        {
            var sourceStamp = BuildArtifactSourceStamp(component, packageName);
            if (string.IsNullOrWhiteSpace(sourceStamp))
            {
                return;
            }

            var stampPath = GetArtifactBuildStampPath(packagePath);
            Directory.CreateDirectory(Path.GetDirectoryName(stampPath)!);
            var stampDocument = new JsonObject
            {
                ["formatVersion"] = 1,
                ["componentKey"] = component.ComponentKey,
                ["repositoryKey"] = component.RepositoryKey,
                ["packageName"] = packageName,
                ["artifactVersion"] = component.Version,
                ["sourceStamp"] = sourceStamp,
                ["createdUtc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            AtomicJsonFile.Write(stampPath, stampDocument.ToJsonString(JsonOptions), new UTF8Encoding(false));
        }

        private string? BuildArtifactSourceStamp(ManifestComponent component, string packageName)
        {
            using var timing = new PackageTiming($"source-stamp {component.ComponentKey}");
            try
            {
                // R8-P6-3: prefer the per-component scope; fall back to the repository-wide stamp
                // only when the project closure cannot be resolved.
                var sourceStateStamp = TryGetScopedSourceStateStamp(component)
                    ?? GetSourceStateStamp(component.SourceRoot);
                var stampText = string.Join('\n',
                    "artifact-source-stamp-v2",
                    Path.GetFullPath(component.SourceRoot),
                    component.RepositoryKey,
                    component.ComponentKey,
                    component.ModuleKey,
                    component.AppKey,
                    component.PackageType,
                    component.TargetName,
                    component.Version,
                    component.RelativePathTemplate,
                    component.ProjectPath,
                    component.MinModuleDefinitionVersion,
                    component.MinWorkerHostVersion,
                    packageName,
                    sourceStateStamp,
                    GetArtifactConfigurationFilesStamp(component));
                return GetTextSha256Hex(stampText);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private string GetSourceStateStamp(string sourceRoot)
        {
            var fullSourceRoot = Path.GetFullPath(sourceRoot);
            if (_sourceStateStampCache.TryGetValue(fullSourceRoot, out var cached))
            {
                return cached;
            }

            var stamp = TryGetGitSourceStateStamp(fullSourceRoot)
                ?? GetFallbackSourceStateStamp(fullSourceRoot);
            _sourceStateStampCache[fullSourceRoot] = stamp;
            return stamp;
        }

        private static string? TryGetGitSourceStateStamp(string sourceRoot)
        {
            var topLevelResult = RunProcess(
                "git",
                ["-C", sourceRoot, "rev-parse", "--show-toplevel"],
                throwOnFailure: false,
                timeout: TimeSpan.FromSeconds(15));
            if (topLevelResult.ExitCode != 0)
            {
                return null;
            }

            var gitRoot = SplitTextLines(topLevelResult.StdOut)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(gitRoot) || !Directory.Exists(gitRoot))
            {
                return null;
            }

            var headResult = RunProcess(
                "git",
                ["-C", gitRoot, "rev-parse", "HEAD"],
                throwOnFailure: false,
                timeout: TimeSpan.FromSeconds(15));
            if (headResult.ExitCode != 0)
            {
                return null;
            }

            var changedResult = RunProcess(
                "git",
                ["-C", gitRoot, "diff", "--name-only", "-z", "HEAD", "--", "."],
                throwOnFailure: false,
                timeout: TimeSpan.FromSeconds(30));
            if (changedResult.ExitCode != 0)
            {
                return null;
            }

            var untrackedResult = RunProcess(
                "git",
                ["-C", gitRoot, "ls-files", "--others", "--exclude-standard", "-z"],
                throwOnFailure: false,
                timeout: TimeSpan.FromSeconds(30));
            if (untrackedResult.ExitCode != 0)
            {
                return null;
            }

            var lines = new List<string>
            {
                "git-source-state-v1",
                Path.GetFullPath(gitRoot),
                headResult.StdOut.Trim()
            };

            foreach (var relativePath in SplitNullSeparatedGitPaths(changedResult.StdOut)
                         .Concat(SplitNullSeparatedGitPaths(untrackedResult.StdOut))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsSafeGitRelativePath(relativePath))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(Path.Join(gitRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsSameOrChildPath(gitRoot, fullPath))
                {
                    continue;
                }

                if (File.Exists(fullPath))
                {
                    // Keep the tab-delimited line stable: this text is only hashed, not parsed,
                    // and changing it would invalidate existing artifact source stamps.
                    lines.Add(string.Join(
                        SourceStateStampFieldSeparator,
                        "file",
                        relativePath,
                        new FileInfo(fullPath).Length.ToString(CultureInfo.InvariantCulture),
                        GetFileSha256Hex(fullPath)));
                }
                else
                {
                    lines.Add(string.Join(SourceStateStampFieldSeparator, "missing", relativePath));
                }
            }

            return GetTextSha256Hex(string.Join('\n', lines));
        }

        private static IEnumerable<string> SplitNullSeparatedGitPaths(string value)
            => value
                .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static item => !string.IsNullOrWhiteSpace(item));

        private static IEnumerable<string> SplitTextLines(string value)
            => value
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static item => !string.IsNullOrWhiteSpace(item));

        private static bool IsSafeGitRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)
                || Path.IsPathRooted(relativePath)
                || relativePath.Contains(':', StringComparison.Ordinal)
                || relativePath.IndexOf('\0') >= 0)
            {
                return false;
            }

            return !relativePath
                .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(static segment => segment is "." or "..");
        }

        private static string GetFallbackSourceStateStamp(string sourceRoot)
        {
            var root = Path.GetFullPath(sourceRoot);
            var rootInfo = new DirectoryInfo(root);
            var text = string.Join('\n',
                "fallback-source-state-v1",
                root,
                rootInfo.Exists ? rootInfo.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) : "missing");
            return GetTextSha256Hex(text);
        }

        /// <summary>
        /// Computes a source-state stamp scoped to the files that actually feed one component's
        /// artifact: its own project directory, the transitive project-reference closure, and the
        /// MSBuild directory files that apply to them. Returns <c>null</c> when the closure cannot
        /// be resolved, so the caller falls back to the repository-wide stamp.
        /// </summary>
        /// <remarks>
        /// R8-P6-3. The stamp used to be repository-wide (git HEAD plus every dirty file), so a
        /// single commit -- or one edited file anywhere in the repository -- invalidated the stamp
        /// of every component in it. All of them were rebuilt at their unchanged versions, and the
        /// host then rejected each rebuilt package with "already exists ... use a new version
        /// number for changed artifact content". The only strategy that converged was bumping
        /// every component of a repository at once, which cost five deploy rounds per batch and is
        /// exactly what the lockstep validator exists to avoid. Scoping the stamp per component
        /// makes the rebuild decision agree with the cascade rules in
        /// scripts/omp/validate-component-versions.ps1: change a module's shared Runtime project and web, worker
        /// and file-drop all rebuild (they reference it); change only the FileDrop project and
        /// only file-drop rebuilds.
        ///
        /// Deliberately excluded: omp-components.json. It carries every component's version, so
        /// including it would reintroduce exactly the repository-wide coupling this removes.
        /// The component's own version is already a separate field of the artifact stamp.
        /// </remarks>
        private string? TryGetScopedSourceStateStamp(ManifestComponent component)
        {
            if (string.IsNullOrWhiteSpace(component.ProjectPath))
            {
                return null;
            }

            var sourceRoot = Path.GetFullPath(component.SourceRoot);
            var projectFile = ArtifactSourceStamp.TryResolveComponentProjectFile(sourceRoot, component.ProjectPath);
            if (projectFile is null)
            {
                return null;
            }

            if (_scopedSourceStateStampCache.TryGetValue(projectFile, out var cached))
            {
                return cached;
            }

            ArtifactSourceStamp.ResetDeclineReason();
            var stamp = ComputeArtifactScope(sourceRoot, projectFile, _sourceHashes);
            if (stamp is null && Environment.GetEnvironmentVariable("OMP_STAMP_DIAG") == "1")
            {
                Console.Error.WriteLine($"[stamp-diag] {component.ComponentKey}: scoping declined -- {ArtifactSourceStamp.DeclineReason ?? "unknown"}");
            }

            _scopedSourceStateStampCache[projectFile] = stamp;
            return stamp;
        }

        internal static string? ComputeScopedSourceStateStamp(
            string sourceRoot,
            string projectFile,
            bool includeSourceRoot = true,
            ScopedHashCache? cache = null)
        {
            try
            {
                var projectFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!ArtifactSourceStamp.TryCollectProjectClosure(projectFile, sourceRoot, projectFiles, depth: 0))
                {
                    return null;
                }

                // Every directory that contributes source, plus the MSBuild directory files that
                // apply to it (Directory.Build.props and friends live above the project).
                var scopedDirectories = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var scopedFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var projectDirectories = projectFiles
                    .Select(Path.GetDirectoryName)
                    .Where(directory => !string.IsNullOrWhiteSpace(directory));

                foreach (var projectDirectory in projectDirectories)
                {
                    scopedDirectories.Add(projectDirectory!);
                    CollectDirectoryBuildFiles(projectDirectory!, scopedFiles);
                }

                if (scopedDirectories.Count == 0)
                {
                    return null;
                }

                foreach (var directory in scopedDirectories)
                {
                    // Skip nested projects: they are either already in the closure or genuinely
                    // unrelated, and hashing them twice would couple siblings back together.
                    var isNested = scopedDirectories.Any(other =>
                        !string.Equals(other, directory, StringComparison.OrdinalIgnoreCase)
                        && IsSameOrChildPath(other, directory));
                    if (isNested)
                    {
                        continue;
                    }

                    foreach (var file in GetScopedDirectoryFiles(directory))
                    {
                        scopedFiles.Add(file);
                    }
                }

                // The runner stamp leaves the root out so that a checkout reached through a
                // junction or another drive letter still compares equal to the same sources.
                var lines = new List<string> { "scoped-source-state-v1", includeSourceRoot ? sourceRoot : "<repository-root>" };
                foreach (var file in scopedFiles)
                {
                    var relativePath = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
                    lines.Add(string.Join(
                        SourceStateStampFieldSeparator,
                        "file",
                        relativePath,
                        ScopedHashCache.ContentStamp(file, cache)));
                }

                return GetTextSha256Hex(string.Join('\n', lines));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// Collects the MSBuild directory files that apply to <paramref name="projectDirectory"/>,
        /// walking up to and including the repository root that contains it. The walk is not
        /// bounded by the component's own source root, because a cross-repository reference such
        /// as OpenModulePlatform.Web.Shared is governed by its own repository's build files.
        /// </summary>
        private static void CollectDirectoryBuildFiles(string projectDirectory, SortedSet<string> scopedFiles)
        {
            var current = projectDirectory;
            for (var level = 0; level < 16 && !string.IsNullOrWhiteSpace(current); level++)
            {
                var directory = current;
                foreach (var existingFile in ScopedStampSharedBuildFiles
                    .Select(name => Path.Join(directory, name))
                    .Where(File.Exists)
                    .Select(Path.GetFullPath))
                {
                    scopedFiles.Add(existingFile);
                }

                if (Directory.Exists(Path.Join(current, ".git")) || File.Exists(Path.Join(current, ".git")))
                {
                    break;
                }

                current = Path.GetDirectoryName(current);
            }
        }

        // Refreshes own a new cache each time. Runner checks use a synchronous memory-only memo.
        internal static void ClearScopedSourceFileCaches()
        {
            ScopedHashCache.ClearCheckMemo();
            _scopedDirectoryFileCache.Clear();
        }

        private static IReadOnlyList<string> GetScopedDirectoryFiles(string directory)
        {
            if (_scopedDirectoryFileCache.TryGetValue(directory, out var cached))
            {
                return cached;
            }

            var scopedFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectScopedSourceFiles(directory, scopedFiles);
            var result = scopedFiles.ToArray();
            _scopedDirectoryFileCache[directory] = result;
            return result;
        }

        private static void CollectScopedSourceFiles(string directory, SortedSet<string> scopedFiles)
        {
            var pending = new Stack<string>();
            pending.Push(directory);

            while (pending.Count > 0)
            {
                var current = pending.Pop();

                foreach (var file in Directory.EnumerateFiles(current, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = true
                }))
                {
                    scopedFiles.Add(Path.GetFullPath(file));
                }

                foreach (var child in Directory.EnumerateDirectories(current, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = true
                }))
                {
                    var name = Path.GetFileName(child);
                    if (ScopedStampExcludedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        // Build output is derived, not source; hashing it would make the stamp
                        // change on every build and defeat the purpose.
                        continue;
                    }

                    pending.Push(child);
                }
            }
        }

        private static void CopyArtifactBuildStampIfPresent(string sourcePackagePath, string targetPackagePath)
        {
            var sourceStampPath = GetArtifactBuildStampPath(sourcePackagePath);
            if (!File.Exists(sourceStampPath))
            {
                return;
            }

            var targetStampPath = GetArtifactBuildStampPath(targetPackagePath);
            if (Path.GetFullPath(sourceStampPath).Equals(Path.GetFullPath(targetStampPath), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            CopyFileIfDifferent(sourceStampPath, targetStampPath);
        }

        private static string GetArtifactBuildStampPath(string packagePath)
            => packagePath + ".source-stamp.json";

        private static string? FindSourceArtifactPackage(
            string packageName,
            IReadOnlyList<string> artifactSearchRoots)
        {
            return artifactSearchRoots
                .Select(root => Path.Join(root, packageName))
                .FirstOrDefault(File.Exists);
        }

        private string? ResolveOrBuildSourceArtifactPackage(
            ManifestComponent component,
            string packageName,
            IReadOnlyList<string> artifactSearchRoots,
            Dictionary<string, string?> builtPackages,
            DotNetRestorePlan restores,
            List<string> lines,
            string? existingPackagePath)
        {
            if (!string.IsNullOrWhiteSpace(component.ProjectPath))
            {
                if (!string.IsNullOrWhiteSpace(existingPackagePath)
                    && TryReuseStampedArtifactPackage(component, packageName, existingPackagePath, lines))
                {
                    return existingPackagePath;
                }

                if (builtPackages.TryGetValue(packageName, out var builtPackage))
                {
                    return builtPackage;
                }

                WarnWhenRebuildingUnbumpedVersion(component, existingPackagePath, lines);

                builtPackage = TryBuildSourceArtifactPackage(component, packageName, lines, restores, out var buildFailed);
                builtPackages[packageName] = builtPackage;

                // Only a component this installer cannot build may use an archive from the search
                // roots. After a failed build, an archive with the same name is from an earlier
                // build and must not be reported as the current source.
                if (builtPackage is not null || buildFailed)
                {
                    return builtPackage;
                }
            }

            return FindSourceArtifactPackage(packageName, artifactSearchRoots);
        }

        private string? TryBuildSourceArtifactPackage(
            ManifestComponent component,
            string packageName,
            List<string> lines,
            DotNetRestorePlan restores,
            out bool buildFailed,
            ReleaseComponentSigning? signing = null)
        {
            buildFailed = false;
            if (string.IsNullOrWhiteSpace(component.ProjectPath))
            {
                lines.Add($"  BUILD   {component.ComponentKey}: skipped selective build because the component manifest has no projectPath.");
                return null;
            }

            using var build = new PackageTiming($"component-build {component.ComponentKey}");
            var outputRoot = ResolveSelectiveArtifactOutputRoot(component);
            var destination = Path.Join(outputRoot, packageName);
            var tempRoot = Path.Join(
                Path.GetTempPath(),
                "omp-selective-artifact-build-" + Guid.NewGuid().ToString("N"));
            var publishRoot = Path.Join(tempRoot, "publish");

            try
            {
                Directory.CreateDirectory(publishRoot);
                var projectFile = ResolveComponentProjectFile(component);
                if (projectFile is not null)
                {
                    lines.Add($"  BUILD   {component.ComponentKey}: publishing {GetDisplayPath(component.SourceRoot, projectFile)}.");
                    var arguments = BuildDeterministicDotNetPublishArguments(component, projectFile, publishRoot);
                    arguments = restores.PreparePublish(component.SourceRoot, component.RepositoryKey, arguments, signing is not null);

                    using var publish = new PackageTiming($"dotnet-restore-publish {component.ComponentKey}");
                    RunProcess(
                        "dotnet",
                        arguments,
                        workingDirectory: component.SourceRoot);
                }
                else
                {
                    var nodeProjectDirectory = ResolveComponentNodeProjectDirectory(component);
                    if (nodeProjectDirectory is null)
                    {
                        lines.Add($"  BUILD   {component.ComponentKey}: skipped selective build because projectPath '{component.ProjectPath}' does not resolve to one .NET project file or Node web project.");
                        return null;
                    }

                    BuildNodeWebArtifactPayload(component, nodeProjectDirectory, publishRoot, lines);
                }

                OpenDocViewerArtifactIntegrity.Apply(publishRoot);
                RemoveRuntimeConfigurationFiles(publishRoot);
                if (signing is not null)
                {
                    using var sign = new PackageTiming($"component-sign {component.ComponentKey}");
                    signing.Sign(publishRoot, lines.Add);
                }
                var configurationFiles = ReadArtifactConfigurationFilesForBuild(component);
                var packagePath = signing is null ? destination : Path.Join(tempRoot, packageName);
                new ArtifactPackageWriter().CreateFromPayloadDirectory(
                    publishRoot,
                    packagePath,
                    configurationFiles,
                    component.MinModuleDefinitionVersion,
                    component.MinWorkerHostVersion);
                if (signing is not null)
                {
                    signing.VerifyArchive(packagePath);
                    CopyFileIfDifferent(packagePath, destination);
                }

                if (configurationFiles.Count > 0)
                {
                    lines.Add($"  BUILD   {component.ComponentKey}: packaged {configurationFiles.Count} configuration file(s) from the manifest.");
                }
                WriteArtifactBuildStamp(component, packageName, destination);

                lines.Add($"  BUILD   {component.ComponentKey}: created {destination}.");
                return destination;
            }
            catch (Exception ex) when (signing is null && (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception))
            {
                lines.Add($"  BUILD   {component.ComponentKey}: selective build failed: {ex.Message}");
                buildFailed = true;
                return null;
            }
            finally
            {
                DeleteDirectoryBestEffort(tempRoot);
            }
        }

        private sealed record ReleaseArtifactPackagePlan(
            ManifestComponent Component,
            string PackageName,
            string? ReusablePackagePath)
        {
            public bool WillBeSigned
                => ReusablePackagePath is null && !string.IsNullOrWhiteSpace(Component.ProjectPath);
        }

        private IReadOnlyDictionary<string, ReleaseArtifactPackagePlan> PlanReleaseArtifactPackages(
            IReadOnlyList<ManifestComponent> components,
            IReadOnlyList<string> artifactSearchRoots,
            List<string> lines,
            ReleaseComponentSigning signing)
        {
            var plans = new Dictionary<string, ReleaseArtifactPackagePlan>(StringComparer.OrdinalIgnoreCase);
            foreach (var component in components)
            {
                var packageName = GetArtifactPackageFileName(component);
                var libraryPath = Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName);
                var payloadPath = ResolvePackagePath($"data/global/artifacts/{packageName}");
                var existingPackagePaths = new List<string> { libraryPath, payloadPath };
                var current = FindConfiguredArtifact(component);
                if (current is not null
                    && string.Equals(Path.GetFileName(current.Source), packageName, StringComparison.OrdinalIgnoreCase))
                {
                    existingPackagePaths.Add(ResolvePackagePath(current.Source));
                }

                var hasProject = !string.IsNullOrWhiteSpace(component.ProjectPath);
                var candidates = existingPackagePaths.Concat(artifactSearchRoots.Select(root => Path.Join(root, packageName)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(File.Exists)
                    .ToArray();
                string? reusablePackagePath = null;
                foreach (var candidate in candidates)
                {
                    if ((!hasProject || TryReuseStampedArtifactPackage(component, packageName, candidate, lines, reportReuse: false))
                        && signing.TryVerifyArchive(candidate, lines.Add))
                    {
                        reusablePackagePath = candidate;
                        break;
                    }
                }

                if (reusablePackagePath is null && !hasProject)
                {
                    throw new InvalidOperationException($"No verified archive for {packageName} was found. This component has no project to rebuild.");
                }

                plans.Add(packageName, new ReleaseArtifactPackagePlan(component, packageName, reusablePackagePath));
            }

            return plans;
        }

        private string ResolveReleaseArtifactPackage(
            ReleaseArtifactPackagePlan plan,
            List<string> lines,
            DotNetRestorePlan restores,
            ReleaseComponentSigning signing)
        {
            if (plan.ReusablePackagePath is not null)
            {
                return plan.ReusablePackagePath;
            }

            return TryBuildSourceArtifactPackage(plan.Component, plan.PackageName, lines, restores, out _, signing)
                ?? throw new InvalidOperationException($"Could not build release artifact {plan.PackageName} from its declared project.");
        }

        private string ResolveSelectiveArtifactOutputRoot(ManifestComponent component)
        {
            if (!string.IsNullOrWhiteSpace(_config.ArtifactStoreRoot))
            {
                var artifactStoreRoot = Path.GetFullPath(_config.ArtifactStoreRoot);
                var runtimeRoot = Directory.GetParent(artifactStoreRoot)?.FullName;
                if (!string.IsNullOrWhiteSpace(runtimeRoot))
                {
                    return Path.Join(runtimeRoot, "ArtifactArchive");
                }
            }

            return Path.Join(component.SourceRoot, "artifacts");
        }

        private static string[] BuildDeterministicDotNetPublishArguments(
            ManifestComponent component,
            string projectFile,
            string publishRoot)
        {
            var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(component.SourceRoot));
            if (string.IsNullOrWhiteSpace(sourceRoot))
            {
                throw new InvalidOperationException("Component source root could not be resolved for deterministic publish.");
            }

            var pathMapRoot = "/_/" + SanitizeMsBuildPathMapSegment(component.RepositoryKey);

            return
            [
                "publish",
                projectFile,
                "-c",
                "Release",
                "-o",
                publishRoot,
                "--nologo",
                "--verbosity",
                "minimal",
                "-p:ContinuousIntegrationBuild=true",
                "-p:Deterministic=true",
                $"-p:PathMap={sourceRoot}={pathMapRoot}"
            ];
        }

        private static string SanitizeMsBuildPathMapSegment(string value)
        {
            var chars = value.Trim()
                .Select(static ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-')
                .ToArray();
            var sanitized = new string(chars).Trim('-');
            return string.IsNullOrWhiteSpace(sanitized) ? "repository" : sanitized;
        }

        private static string? ResolveComponentProjectFile(ManifestComponent component)
        {
            var projectPath = ResolveComponentProjectPath(component);

            if (File.Exists(projectPath)
                && projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return projectPath;
            }

            if (!Directory.Exists(projectPath))
            {
                return null;
            }

            var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath));
            if (!string.IsNullOrWhiteSpace(directoryName))
            {
                var preferredProject = Path.Join(projectPath, directoryName + ".csproj");
                if (File.Exists(preferredProject))
                {
                    return preferredProject;
                }
            }

            var projects = Directory.EnumerateFiles(projectPath, "*.csproj", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToArray();
            return projects.Length == 1 ? projects[0] : null;
        }

        private static string? ResolveComponentNodeProjectDirectory(ManifestComponent component)
        {
            if (!component.PackageType.Equals("web-app", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var projectPath = ResolveComponentProjectPath(component);
            var projectDirectory = File.Exists(projectPath)
                ? Path.GetDirectoryName(projectPath)
                : projectPath;
            if (string.IsNullOrWhiteSpace(projectDirectory)
                || !Directory.Exists(projectDirectory)
                || !File.Exists(Path.Join(projectDirectory, "package.json")))
            {
                return null;
            }

            return projectDirectory;
        }

        private static string ResolveComponentProjectPath(ManifestComponent component)
        {
            var projectPath = Path.GetFullPath(Path.Join(
                component.SourceRoot,
                component.ProjectPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsSameOrChildPath(component.SourceRoot, projectPath))
            {
                throw new InvalidOperationException(
                    $"Component projectPath '{component.ProjectPath}' escapes source root '{component.SourceRoot}'.");
            }

            return projectPath;
        }

        private static void BuildNodeWebArtifactPayload(
            ManifestComponent component,
            string projectDirectory,
            string publishRoot,
            List<string> lines)
        {
            NpmRestore.Ensure(projectDirectory, () =>
                {
                    using var versions = JsonDocument.Parse(RunNpm(["--versions", "--json"], projectDirectory));
                    var root = versions.RootElement;
                    return (root.TryGetProperty("node", out var node) ? node.GetString() ?? "" : "",
                        root.TryGetProperty("npm", out var npm) ? npm.GetString() ?? "" : "");
                },
                () =>
                {
                    using var restore = new PackageTiming($"npm-restore {component.ComponentKey}");
                    RunNpm(["ci"], projectDirectory);
                },
                message => lines.Add($"  BUILD   {component.ComponentKey}: {message}"));

            lines.Add($"  BUILD   {component.ComponentKey}: running npm build in {GetDisplayPath(component.SourceRoot, projectDirectory)}.");
            using (new PackageTiming($"npm-build {component.ComponentKey}"))
            {
                RunNpm(["run", "build"], workingDirectory: projectDirectory);
            }

            var distPath = Path.Join(projectDirectory, "dist");
            if (!Directory.Exists(distPath))
            {
                throw new InvalidOperationException($"Node web project did not produce a dist folder: {distPath}");
            }

            CopyDirectory(distPath, publishRoot);
        }

        private static string RunNpm(
            IReadOnlyList<string> arguments,
            string workingDirectory)
        {
            if (OperatingSystem.IsWindows()
                && TryResolveNodeBackedNpm(out var nodePath, out var npmCliPath))
            {
                // npm.cmd probes project-local npm installations on Windows; invoking the global CLI through node avoids stale node_modules\npm shims.
                return RunProcess(nodePath, [npmCliPath, .. arguments], workingDirectory: workingDirectory).StdOut;
            }

            return RunProcess(OperatingSystem.IsWindows() ? "npm.cmd" : "npm", arguments, workingDirectory: workingDirectory).StdOut;
        }

        private static bool TryResolveNodeBackedNpm(
            out string nodePath,
            out string npmCliPath)
        {
            nodePath = FindOnPath("node.exe") ?? string.Empty;
            npmCliPath = string.Empty;
            if (string.IsNullOrWhiteSpace(nodePath))
            {
                return false;
            }

            var nodeDirectory = Path.GetDirectoryName(nodePath);
            if (!string.IsNullOrWhiteSpace(nodeDirectory))
            {
                var siblingNpmCli = Path.Join(nodeDirectory, "node_modules", "npm", "bin", "npm-cli.js");
                if (File.Exists(siblingNpmCli))
                {
                    npmCliPath = siblingNpmCli;
                    return true;
                }
            }

            foreach (var directory in GetPathDirectories())
            {
                var npmCli = Path.Join(directory, "node_modules", "npm", "bin", "npm-cli.js");
                if (File.Exists(npmCli))
                {
                    npmCliPath = npmCli;
                    return true;
                }
            }

            return false;
        }

        private static string? FindOnPath(string fileName)
            => GetPathDirectories()
                .Select(directory => Path.Join(directory, fileName))
                .Where(File.Exists)
                .FirstOrDefault();

        private static IEnumerable<string> GetPathDirectories()
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                yield break;
            }

            foreach (var item in path
                         .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                         .Where(Directory.Exists))
            {
                yield return item;
            }
        }

        private static string GetDisplayPath(string root, string path)
        {
            try
            {
                return Path.GetRelativePath(root, path);
            }
            catch (ArgumentException)
            {
                return path;
            }
        }

        private string ResolvePackagePath(string packageRelativePath)
        {
            if (Path.IsPathRooted(packageRelativePath))
            {
                throw new InvalidOperationException("Package object sources must be relative to the installer package root.");
            }

            var direct = Path.GetFullPath(Path.Join(
                _payloadRoot,
                packageRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            return direct;
        }

        private static bool CopyFileIfDifferent(string sourcePath, string targetPath)
        {
            if (File.Exists(targetPath) && FilesHaveSameContent(sourcePath, targetPath))
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
            File.Copy(sourcePath, targetPath, overwrite: true);
            return true;
        }

        private static async Task<bool> CopyModuleDefinitionIfDifferentAsync(string sourcePath, string targetPath)
        {
            if (File.Exists(targetPath))
            {
                var sourceDocument = await ReadModuleDefinitionAsync(sourcePath);
                var targetDocument = await ReadModuleDefinitionAsync(targetPath);
                if (string.Equals(
                    sourceDocument.DefinitionSha256,
                    targetDocument.DefinitionSha256,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
            File.Copy(sourcePath, targetPath, overwrite: true);
            return true;
        }

        private static async Task<(string ModuleKey, string DefinitionVersion)> ReadModuleDefinitionIdentityAsync(string path)
        {
            var json = await ReadJsonNodeAsync(path);
            var moduleKey = GetJsonStringProperty(json, "moduleKey");
            var definitionVersion = GetJsonStringProperty(json, "definitionVersion");
            if (string.IsNullOrWhiteSpace(moduleKey) || string.IsNullOrWhiteSpace(definitionVersion))
            {
                throw new InvalidOperationException(
                    $"Module definition file '{path}' must contain moduleKey and definitionVersion.");
            }

            return (moduleKey, definitionVersion);
        }

        private static bool FilesHaveSameContent(string firstPath, string secondPath)
        {
            var first = new FileInfo(firstPath);
            var second = new FileInfo(secondPath);
            if (first.Length != second.Length)
            {
                return false;
            }

            using var firstStream = File.OpenRead(firstPath);
            using var secondStream = File.OpenRead(secondPath);
            var firstHash = SHA256.HashData(firstStream);
            var secondHash = SHA256.HashData(secondStream);
            return firstHash.SequenceEqual(secondHash);
        }

        private static string GetFileSha256Hex(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private static string GetTextSha256Hex(string text)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        private async Task EnforceReleaseVersionGateAsync(
            IEnumerable<ReleaseArtifactPackagePlan> plans,
            List<string> lines)
        {
            var components = new List<ReleaseVersionComponent>();
            var databaseChecked = false;
            string? databaseFailure = null;
            var workRoot = Path.Join(Path.GetTempPath(), "omp-release-version-check");
            try
            {
                await using var connection = new SqlConnection(BuildConnectionString(_config.Sql, _config.Sql.Database));
                await connection.OpenAsync();
                foreach (var plan in plans)
                {
                    var component = plan.Component;
                    var identity = new PreStageArtifactIdentity(
                        plan.PackageName,
                        component.ModuleKey,
                        component.AppKey,
                        component.PackageType,
                        component.TargetName,
                        component.Version);
                    var registered = await FindRegisteredArtifactAsync(connection, identity, CancellationToken.None);
                    string? packageSha256 = null;
                    string? measurementFailure = null;
                    if (!plan.WillBeSigned && registered is not null && !string.IsNullOrWhiteSpace(registered.Sha256))
                    {
                        try
                        {
                            packageSha256 = await ReleaseArtifactContentProbe.MeasureAsync(
                                plan.ReusablePackagePath!,
                                registered.Sha256,
                                workRoot,
                                CancellationToken.None);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                        {
                            measurementFailure = ex.Message;
                        }
                    }

                    components.Add(new ReleaseVersionComponent(
                        component.ComponentKey,
                        component.Version,
                        plan.WillBeSigned,
                        registered?.Version,
                        registered?.Sha256,
                        packageSha256,
                        identity.Describe(),
                        measurementFailure));
                }

                databaseChecked = true;
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                databaseFailure = ex.Message;
            }

            var verdict = ReleaseVersionGate.Evaluate(
                releaseSigning: true,
                components,
                databaseChecked,
                databaseFailure);
            if (!verdict.MayProceed)
            {
                throw new InvalidOperationException(verdict.Message);
            }

            lines.Add(verdict.Message);
        }

        private sealed record PreStageMeasurement(
            IReadOnlyList<PreStageComponent> Components,
            bool DatabaseChecked,
            string? DatabaseFailure);

        private async Task<PreStageMeasurement> MeasurePreStageArtifactContentAsync(string universalPackagePath)
        {
            var workRoot = Path.Join(Path.GetTempPath(), "omp-prestage-content-check");
            try
            {
                await using var connection = new SqlConnection(BuildConnectionString(_config.Sql, _config.Sql.Database));
                await connection.OpenAsync();
                var components = await PreStageArtifactContentProbe.MeasureAsync(
                    universalPackagePath,
                    (identity, cancellationToken) => FindRegisteredArtifactAsync(connection, identity, cancellationToken),
                    workRoot,
                    CancellationToken.None);
                return new PreStageMeasurement(components, true, null);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                return new PreStageMeasurement([], false, ex.Message);
            }
        }

        // Same identity lookup as the host agent import
        // (OmpHostArtifactRepository.FindImportedArtifactByIdentityAsync), reached
        // through the module/app keys the artifact package file name declares.
        // The app is resolved like ResolveArtifactZipImportAppAsync: enabled module
        // and enabled app only, lowest AppId first. A disabled app is never
        // compared by the import, so the gate must not compare it either.
        private static async Task<PreStageRegisteredArtifact?> FindRegisteredArtifactAsync(
            SqlConnection connection,
            PreStageArtifactIdentity identity,
            CancellationToken cancellationToken)
        {
            await using var command = new SqlCommand(
                """
SELECT TOP (1) ar.Version, ar.Sha256
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND a.AppKey = @appKey
  AND m.IsEnabled = 1
  AND a.IsEnabled = 1
  AND ar.Version = @version
  AND ar.PackageType = @packageType
  AND ar.TargetName = @targetName
ORDER BY a.AppId, ar.ArtifactId;
""",
                connection);
            command.Parameters.AddWithValue("@moduleKey", identity.ModuleKey);
            command.Parameters.AddWithValue("@appKey", identity.AppKey);
            command.Parameters.AddWithValue("@version", identity.Version);
            command.Parameters.AddWithValue("@packageType", identity.PackageType);
            command.Parameters.AddWithValue("@targetName", identity.TargetName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            return new PreStageRegisteredArtifact(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        private async Task<DeveloperDatabaseStatusResult> AppendDatabaseStatusAsync(
            IReadOnlyList<ManifestModuleDefinition> sourceDefinitions,
            IReadOnlyList<ManifestComponent> sourceComponents,
            List<string> lines)
        {
            lines.Add("Installed database state:");
            var hasUpdates = false;
            var installedModuleVersions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var installedModuleStatuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var installedComponentVersions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var installedComponentStatuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                await using var connection = new SqlConnection(BuildConnectionString(_config.Sql, _config.Sql.Database));
                await connection.OpenAsync();

                foreach (var definition in sourceDefinitions)
                {
                    var installedVersion = await QueryScalarStringAsync(
                        connection,
                        """
SELECT TOP (1) DefinitionVersion
FROM omp.ModuleDefinitionDocuments
WHERE ModuleKey = @moduleKey
  AND IsApplied = 1
ORDER BY AppliedUtc DESC, UpdatedUtc DESC, ModuleDefinitionDocumentId DESC;
""",
                        command => command.Parameters.AddWithValue("@moduleKey", definition.ModuleKey));
                    var status = CompareInstalledVersion(installedVersion, definition.DefinitionVersion);
                    hasUpdates |= IsDeveloperUpdateStatus(status);
                    installedModuleVersions[definition.ModuleKey] = installedVersion;
                    installedModuleStatuses[definition.ModuleKey] = status;
                    lines.Add($"  {status,-7} module {definition.ModuleKey}: installed {installedVersion ?? "(missing)"}, source {definition.DefinitionVersion}.");
                }

                foreach (var component in sourceComponents)
                {
                    var isAvailableOnly = FindConfiguredArtifact(component) is null
                        && !string.IsNullOrWhiteSpace(FindAvailableArtifactPackage(component));
                    var installedVersion = await QueryScalarStringAsync(
                        connection,
                        """
SELECT TOP (1) ar.Version
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND a.AppKey = @appKey
  AND ar.PackageType = @packageType
  AND ISNULL(ar.TargetName, N'') = @targetName
ORDER BY ar.ArtifactId DESC;
""",
                        command =>
                        {
                            command.Parameters.AddWithValue("@moduleKey", component.ModuleKey);
                            command.Parameters.AddWithValue("@appKey", component.AppKey);
                            command.Parameters.AddWithValue("@packageType", component.PackageType);
                            command.Parameters.AddWithValue("@targetName", component.TargetName);
                        });
                    var status = CompareInstalledVersion(installedVersion, component.Version);
                    installedComponentVersions[component.ComponentKey] = installedVersion;
                    if (string.IsNullOrWhiteSpace(installedVersion) && isAvailableOnly)
                    {
                        installedComponentStatuses[component.ComponentKey] = "INFO";
                        lines.Add($"  INFO    artifact {component.ComponentKey}: not installed, source {component.Version} is available for later import.");
                    }
                    else
                    {
                        hasUpdates |= IsDeveloperUpdateStatus(status);
                        installedComponentStatuses[component.ComponentKey] = status;
                        lines.Add($"  {status,-7} artifact {component.ComponentKey}: installed {installedVersion ?? "(missing)"}, source {component.Version}.");
                    }
                }
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                // Deliberately reported instead of thrown so the GUI log stays
                // readable. DatabaseChecked = false lets headless callers map this
                // to exit code 1 instead of a silent "no updates" exit 0.
                lines.Add($"  SKIP    database check failed: {ex.Message}");
                return new DeveloperDatabaseStatusResult(
                    false,
                    false,
                    ex.Message,
                    installedModuleVersions,
                    installedModuleStatuses,
                    installedComponentVersions,
                    installedComponentStatuses);
            }

            return new DeveloperDatabaseStatusResult(
                hasUpdates,
                true,
                null,
                installedModuleVersions,
                installedModuleStatuses,
                installedComponentVersions,
                installedComponentStatuses);
        }

        private ArtifactPayloadOptions? FindConfiguredArtifact(ManifestComponent component)
        {
            var expectedPrefix = NormalizePathForMatch(component.RelativePathTemplate)
                .Replace("{version}", string.Empty, StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');

            return _config.Artifacts.FirstOrDefault(artifact =>
            {
                var target = NormalizePathForMatch(artifact.Target);
                return target.StartsWith(expectedPrefix + "/", StringComparison.OrdinalIgnoreCase)
                    || ParseArtifactPackageIdentity(artifact.Source) is { } identity
                    && string.Equals(identity.ModuleKey, component.ModuleKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(identity.AppKey, component.AppKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(identity.PackageType, component.PackageType, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(identity.TargetName, component.TargetName, StringComparison.OrdinalIgnoreCase);
            });
        }

        private string FindPackageModuleDefinitionPath(ManifestModuleDefinition definition)
        {
            var fileName = Path.GetFileName(definition.Path);
            return Path.Join(ResolvePackageModuleDefinitionsRoot(_payloadRoot), fileName);
        }

        /// <summary>
        /// Reads every module definition file in the package library and evaluates
        /// it against the configured source repositories through
        /// <see cref="PackageLibraryDefinitionGate"/>.
        /// </summary>
        /// <summary>
        /// Evaluates the package-library definition gate for a package build.
        /// Returns null when no developer source roots are configured locally
        /// (operator machine without clones) - the same rule that keeps orphans
        /// non-blocking applies to the whole gate. Throws when the configured
        /// sources cannot be read; callers must treat that as a refusal.
        /// </summary>
        private async Task<PackageLibraryDefinitionGateReport?> TryEvaluatePackageLibraryGateAsync()
        {
            var gateSourceRoots = ResolveDeveloperSourceRoots(throwIfMissing: false);
            if (gateSourceRoots.Count == 0)
            {
                // No source roots locally (operator machine without clones):
                // the same rule that keeps orphans non-blocking applies here.
                return null;
            }

            var gateManifests = await ReadDeveloperManifestsAsync(gateSourceRoots);
            var gateDefinitions = gateManifests
                .SelectMany(manifest => ReadManifestModuleDefinitions(manifest.Json, manifest.SourceRoot, manifest.RepositoryKey))
                .ToArray();
            return await EvaluatePackageLibraryDefinitionsAsync(
                gateDefinitions,
                FindIncompleteManifestEntries(gateManifests),
                FindSkippedDeveloperSourceRoots(gateSourceRoots));
        }

        private static IReadOnlyList<PackageLibraryIncompleteSourceEntry> FindIncompleteManifestEntries(
            IReadOnlyList<DeveloperManifest> manifests)
            => manifests
                .SelectMany(manifest => PackageLibraryDefinitionGate.FindIncompleteManifestEntries(manifest.Json, manifest.RepositoryKey))
                .ToArray();

        private async Task<PackageLibraryDefinitionGateReport> EvaluatePackageLibraryDefinitionsAsync(
            IReadOnlyList<ManifestModuleDefinition> sourceDefinitions,
            IReadOnlyList<PackageLibraryIncompleteSourceEntry> incompleteSourceEntries,
            IReadOnlyList<SkippedDeveloperSourceRoot> skippedSourceRoots)
        {
            var libraryRoot = ResolvePackageModuleDefinitionsRoot(_payloadRoot);
            var libraryDefinitions = new List<PackageLibraryDefinition>();
            if (Directory.Exists(libraryRoot))
            {
                // AllDirectories: the package build collects module definitions
                // recursively, so the gate must see the same set of files it
                // would ship - a definition hidden in a subfolder must not
                // dodge the check while still being packaged.
                foreach (var path in Directory
                             .EnumerateFiles(libraryRoot, "*.json", SearchOption.AllDirectories)
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    // Relative to the library root: top-level files keep their
                    // plain names, subfolder files name their subfolder.
                    var displayName = Path.GetRelativePath(libraryRoot, path);
                    try
                    {
                        var identity = await ReadModuleDefinitionIdentityAsync(path);
                        libraryDefinitions.Add(new PackageLibraryDefinition(
                            displayName,
                            identity.ModuleKey,
                            identity.DefinitionVersion));
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
                    {
                        libraryDefinitions.Add(new PackageLibraryDefinition(
                            displayName,
                            ModuleKey: null,
                            DefinitionVersion: null,
                            ReadError: ex.Message));
                    }
                }
            }

            var sources = sourceDefinitions
                .Select(definition => new PackageLibrarySourceDefinition(
                    definition.ModuleKey,
                    definition.DefinitionVersion,
                    definition.RepositoryKey))
                .ToArray();
            var findings = PackageLibraryDefinitionGate.Evaluate(libraryDefinitions, sources, incompleteSourceEntries);
            return new PackageLibraryDefinitionGateReport(libraryDefinitions.Count, findings, skippedSourceRoots);
        }

        private string? FindAvailableArtifactPackage(ManifestComponent component)
        {
            var packageName = GetArtifactPackageFileName(component);
            var candidate = Path.Join(ResolvePackageArtifactsRoot(_payloadRoot), packageName);
            return File.Exists(candidate) ? candidate : null;
        }

        private static string GetArtifactPackageFileName(ManifestComponent component)
            => string.Join(
                "__",
                component.ModuleKey,
                component.AppKey,
                component.PackageType,
                component.TargetName,
                component.Version) + ".zip";

        private IEnumerable<string> EnumerateLibraryArtifactPackages()
        {
            foreach (var directory in new[] { ResolvePackageArtifactsRoot(_payloadRoot), ResolvePackagePath("data/global/artifacts") })
            {
                if (Directory.Exists(directory))
                {
                    foreach (var file in Directory.EnumerateFiles(directory, "*.zip", SearchOption.TopDirectoryOnly))
                    {
                        yield return file;
                    }
                }
            }
        }

        private static async Task<string?> QueryScalarStringAsync(
            SqlConnection connection,
            string sql,
            Action<SqlCommand> bind)
        {
            await using var command = new SqlCommand(sql, connection);
            bind(command);
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? null : Convert.ToString(value);
        }

        private static async Task<JsonNode> ReadJsonNodeAsync(string path)
        {
            var text = await File.ReadAllTextAsync(path, Encoding.UTF8);
            return JsonNode.Parse(text)
                ?? throw new InvalidOperationException($"JSON file is empty: {path}");
        }

        private static async Task<IReadOnlyList<DeveloperManifest>> ReadDeveloperManifestsAsync(IReadOnlyList<string> sourceRoots)
        {
            var manifests = new List<DeveloperManifest>();
            foreach (var root in EnumerateDeveloperManifestRoots(sourceRoots))
            {
                var manifestPath = Path.Join(root, "omp-components.json");
                var json = await ReadJsonNodeAsync(manifestPath);
                var repositoryKey = GetJsonStringProperty(json, "repositoryKey");
                manifests.Add(new DeveloperManifest(
                    root,
                    manifestPath,
                    string.IsNullOrWhiteSpace(repositoryKey) ? Path.GetFileName(root) : repositoryKey,
                    json));
            }

            return manifests;
        }

        private static IEnumerable<string> EnumerateDeveloperManifestRoots(IReadOnlyList<string> sourceRoots)
        {
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sourceRoot in sourceRoots.Where(emitted.Add))
            {
                yield return sourceRoot;
            }

            var primarySourceRoot = sourceRoots.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(primarySourceRoot))
            {
                yield break;
            }

            var workspaceRoot = Directory.GetParent(primarySourceRoot)?.FullName;
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                yield break;
            }

            var openDocViewerRoot = Path.Join(workspaceRoot, "OpenDocViewer");
            if (File.Exists(Path.Join(openDocViewerRoot, "omp-components.json")) && emitted.Add(openDocViewerRoot))
            {
                yield return openDocViewerRoot;
            }
        }

        private static IReadOnlyList<ManifestModuleDefinition> ReadManifestModuleDefinitions(
            JsonNode manifest,
            string sourceRoot,
            string repositoryKey)
        {
            if (GetJsonObjectProperty(manifest, "moduleDefinitions") is not JsonArray items)
            {
                return [];
            }

            return items
                .OfType<JsonObject>()
                .Select(item => new ManifestModuleDefinition(
                    sourceRoot,
                    repositoryKey,
                    GetJsonStringProperty(item, "moduleKey"),
                    GetJsonStringProperty(item, "definitionVersion"),
                    GetJsonStringProperty(item, "path")))
                .Where(item => !string.IsNullOrWhiteSpace(item.ModuleKey)
                    && !string.IsNullOrWhiteSpace(item.DefinitionVersion)
                    && !string.IsNullOrWhiteSpace(item.Path))
                .ToArray();
        }

        private static IReadOnlyList<ManifestPortableObject> ReadManifestWidgetFiles(
            JsonNode manifest,
            string sourceRoot,
            string repositoryKey)
        {
            if (GetJsonObjectProperty(manifest, "widgetFiles") is not JsonArray items)
            {
                return [];
            }

            var result = new List<ManifestPortableObject>();
            var repositoryVersion = GetJsonStringProperty(manifest, "repositoryVersion");
            foreach (var item in items)
            {
                var sourcePath = string.Empty;
                var destinationName = string.Empty;
                var version = string.Empty;

                if (item is JsonValue value && value.TryGetValue<string>(out var stringValue))
                {
                    sourcePath = stringValue;
                    version = repositoryVersion;
                }
                else if (item is JsonObject obj)
                {
                    sourcePath = GetJsonStringProperty(obj, "sourcePath");
                    if (string.IsNullOrWhiteSpace(sourcePath))
                    {
                        sourcePath = GetJsonStringProperty(obj, "path");
                    }

                    destinationName = GetJsonStringProperty(obj, "destinationName");
                    version = GetJsonStringProperty(obj, "widgetVersion");
                    if (string.IsNullOrWhiteSpace(version))
                    {
                        version = GetJsonStringProperty(obj, "packageVersion");
                    }
                    if (string.IsNullOrWhiteSpace(version))
                    {
                        version = GetJsonStringProperty(obj, "version");
                    }
                    if (string.IsNullOrWhiteSpace(version))
                    {
                        version = repositoryVersion;
                    }
                }

                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(destinationName))
                {
                    destinationName = GetVersionedWidgetFileName(sourcePath, version);
                }

                if (!string.IsNullOrWhiteSpace(destinationName))
                {
                    result.Add(new ManifestPortableObject(
                        sourceRoot,
                        repositoryKey,
                        sourcePath,
                        destinationName,
                        NullIfWhiteSpace(version)));
                }
            }

            return result;
        }

        private static string GetVersionedWidgetFileName(string sourcePath, string? version)
        {
            var fileName = Path.GetFileName(sourcePath);
            if (string.IsNullOrWhiteSpace(version))
            {
                return fileName;
            }

            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var safeVersion = SanitizeUniversalPackagePathSegment(version);
            return baseName.EndsWith("__" + safeVersion, StringComparison.OrdinalIgnoreCase)
                ? baseName + ".json"
                : $"{baseName}__{safeVersion}.json";
        }

        private static string EnsureVersionedWidgetRelativePath(string relativePath, string? version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return relativePath;
            }

            var normalized = NormalizeUniversalPackagePath(relativePath);
            var directory = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? string.Empty;
            var fileName = GetVersionedWidgetFileName(Path.GetFileName(normalized), version);
            return string.IsNullOrWhiteSpace(directory)
                ? fileName
                : NormalizeUniversalPackagePath($"{directory}/{fileName}");
        }

        private static string NormalizeDashboardWidgetPackageJson(string sourcePath, string? version)
        {
            var node = JsonNode.Parse(File.ReadAllText(sourcePath, Encoding.UTF8)) as JsonObject
                ?? throw new InvalidOperationException($"Dashboard widget package JSON must be an object: {sourcePath}");
            var resolvedVersion = string.IsNullOrWhiteSpace(version)
                ? ReadDashboardWidgetPackageVersion(node)
                : version.Trim();
            if (!string.IsNullOrWhiteSpace(resolvedVersion))
            {
                node["packageVersion"] = resolvedVersion;
                if (GetJsonObjectProperty(node, "widgets") is JsonArray widgets)
                {
                    foreach (var widget in widgets.OfType<JsonObject>())
                    {
                        widget["widgetVersion"] = resolvedVersion;
                    }
                }
            }

            return node.ToJsonString(JsonOptions) + Environment.NewLine;
        }

        private static bool CopyWidgetPackageIfDifferent(string sourcePath, string targetPath, string? version)
        {
            var content = NormalizeDashboardWidgetPackageJson(sourcePath, version);
            var targetExists = File.Exists(targetPath);
            if (targetExists
                && string.Equals(File.ReadAllText(targetPath, Encoding.UTF8), content, StringComparison.Ordinal))
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllText(targetPath, content, new UTF8Encoding(false));
            return true;
        }

        private string? ResolveDeveloperSourceRoot(bool throwIfMissing)
        {
            var configuredRoot = ParseConfiguredDeveloperSourceRoots(_config.DeveloperSource.SourceRoot)
                .Select(Path.GetFullPath)
                .FirstOrDefault(IsDeveloperSourceRoot);
            if (configuredRoot is not null)
            {
                return configuredRoot;
            }

            var discoveredRoot = GetDeveloperSourceSearchStarts()
                .SelectMany(EnumerateSelfAndParents)
                .FirstOrDefault(IsDeveloperSourceRoot);
            if (discoveredRoot is not null)
            {
                return discoveredRoot;
            }

            if (throwIfMissing)
            {
                throw new DirectoryNotFoundException("No OpenModulePlatform source repository was found. Set Developer / Source repository root in the installer before using this action.");
            }

            return null;
        }

        private IReadOnlyList<string> ResolveDeveloperSourceRoots(bool throwIfMissing)
        {
            // Normalized and distinct: a root configured twice is read, pulled
            // and counted once.
            var configuredRoots = ParseConfiguredDeveloperSourceRoots(_config.DeveloperSource.SourceRoot)
                .Select(PackageLibraryDefinitionGate.NormalizeSourceRoot)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (configuredRoots.Length > 0)
            {
                var validRoots = configuredRoots
                    .Where(root => File.Exists(Path.Join(root, "omp-components.json")))
                    .ToArray();
                if (validRoots.Any(IsDeveloperSourceRoot))
                {
                    return validRoots;
                }

                if (throwIfMissing)
                {
                    throw new DirectoryNotFoundException(
                        "Configured developer source roots must include an OpenModulePlatform source repository and may include additional repositories with omp-components.json.");
                }
            }

            var primarySourceRoot = ResolveDeveloperSourceRoot(throwIfMissing);
            return string.IsNullOrWhiteSpace(primarySourceRoot)
                ? []
                : [primarySourceRoot];
        }

        /// <summary>
        /// The configured developer source roots that <see cref="ResolveDeveloperSourceRoots"/>
        /// left out of <paramref name="resolvedRoots"/>, so the gate can name them
        /// instead of letting the modules they own read as unexplained orphans.
        /// </summary>
        private IReadOnlyList<SkippedDeveloperSourceRoot> FindSkippedDeveloperSourceRoots(IReadOnlyList<string> resolvedRoots)
            => PackageLibraryDefinitionGate.FindSkippedSourceRoots(
                ParseConfiguredDeveloperSourceRoots(_config.DeveloperSource.SourceRoot),
                resolvedRoots,
                Directory.Exists,
                root => File.Exists(Path.Join(root, "omp-components.json")));

        private static IEnumerable<string> ParseConfiguredDeveloperSourceRoots(string value)
            => value
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static item => !string.IsNullOrWhiteSpace(item));

        private IEnumerable<string> GetDeveloperSourceSearchStarts()
        {
            yield return _payloadRoot;
            yield return Path.GetDirectoryName(_configPath) ?? Environment.CurrentDirectory;
            yield return AppContext.BaseDirectory;
            yield return Environment.CurrentDirectory;
        }

        private static IEnumerable<string> EnumerateSelfAndParents(string path)
        {
            var directory = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : new DirectoryInfo(Path.GetDirectoryName(path) ?? Environment.CurrentDirectory);
            while (directory is not null)
            {
                yield return directory.FullName;
                directory = directory.Parent;
            }
        }

        private static bool IsDeveloperSourceRoot(string path)
            => File.Exists(Path.Join(path, "omp-components.json"))
                && File.Exists(Path.Join(path, "OpenModulePlatform.slnx"))
                && File.Exists(Path.Join(path, "scripts", "deployment", "package-hostagent-first.ps1"));

        internal async Task SaveCurrentConfigAsync()
        {
            // The form owns every editable property, so the whole model is written. BOM-free
            // like the two merge writes in Program.Refresh.cs: hand-maintained profiles carry
            // no BOM and plain Encoding.UTF8 would add one on the first save.
            var json = JsonSerializer.Serialize(_config, JsonOptions);
            await AtomicJsonFile.WriteAsync(_configPath, json + Environment.NewLine, new UTF8Encoding(false));
        }

        private async Task UninstallAsync(bool removeRuntimeFiles, bool removeDatabaseObjects)
        {
            ApplyValues();
            if (!ConfirmUninstall(removeRuntimeFiles, removeDatabaseObjects))
            {
                return;
            }

            await RunGuiOperationAsync(
                "Uninstalling OpenModulePlatform...",
                "Uninstall completed.",
                "Uninstall did not complete.",
                "Uninstall failed.",
                () => RunUninstallAsync(
                    _config,
                    _configPath,
                    removeRuntimeFiles,
                    removeDatabaseObjects,
                    yes: true));
        }

        private async Task RunGuiOperationAsync(
            string runningText,
            string successText,
            string incompleteText,
            string failureText,
            Func<Task<int>> operation)
        {
            SetActionButtonsEnabled(false);
            _exitButton.Enabled = false;
            _operationInFlight = true;
            _logBox.Clear();
            SetBusyStatus(runningText);

            var originalOut = Console.Out;
            var originalError = Console.Error;
            using var writer = new TextBoxWriter(_logBox);
            Console.SetOut(writer);
            Console.SetError(writer);

            try
            {
                // R11-B2. Action execution is the main GUI boundary; log and show the failure
                // so the operator has both summary and details. Earlier this was a catch of
                // Exception, and before that two clauses for JsonException and SystemException
                // that covered nearly every type these actions raise -- but "nearly" is what
                // R10-S1 was: an exception no filter listed, escaping the boundary written to
                // contain it. Awaiting the settled task and reading its failure observes every
                // outcome without a catch clause at all, so nothing can escape and crash the
                // installer.
                var run = Task.Run(operation);
                await WhenSettledAsync(run);
                if (FailureOf(run) is { } failure)
                {
                    ExitCode = 1;
                    writer.WriteLine(failureText);
                    writer.WriteLine(failure.Message);
                    SetReadyStatus(failureText);
                    MessageBox.Show(
                        failure.Message,
                        "OpenModulePlatform installer",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                else
                {
                    ExitCode = run.Result;
                    SetReadyStatus(ExitCode == 0 ? successText : incompleteText);

                    MessageBox.Show(
                        ExitCode == 0 ? successText : incompleteText,
                        "OpenModulePlatform installer",
                        MessageBoxButtons.OK,
                        ExitCode == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _operationInFlight = false;
                Console.SetOut(originalOut);
                Console.SetError(originalError);
                SetActionButtonsEnabled(true);
                _exitButton.Enabled = true;
                if (ExitCode == 2)
                {
                    SetReadyStatus("Operation did not complete.");
                }
            }
        }

        private bool ConfirmUninstall(bool removeRuntimeFiles, bool removeDatabaseObjects)
        {
            var message = BuildUninstallConfirmationMessage(removeRuntimeFiles, removeDatabaseObjects);
            var firstConfirmation = MessageBox.Show(
                message,
                "Confirm OpenModulePlatform uninstall",
                MessageBoxButtons.YesNo,
                removeDatabaseObjects ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (firstConfirmation != DialogResult.Yes)
            {
                return false;
            }

            if (!removeDatabaseObjects)
            {
                return true;
            }

            var databaseConfirmation = MessageBox.Show(
                $"This will remove all user objects from database '{_config.Sql.Database}' on '{_config.Sql.Server}'. The database itself will be kept. Continue?",
                "Confirm database object cleanup",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            return databaseConfirmation == DialogResult.Yes;
        }

        private string BuildUninstallConfirmationMessage(bool removeRuntimeFiles, bool removeDatabaseObjects)
        {
            var builder = new StringBuilder();
            var additionalServiceNames = (_config.HostAgent.AdditionalServiceNamesToRemove ?? [])
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            builder.AppendLine("The uninstall action will affect:");
            builder.AppendLine();
            builder.AppendLine($"Windows services: {ValueOrPlaceholder(_config.HostAgent.ServiceName)} and services under {ValueOrPlaceholder(_config.HostAgent.ServicesRoot)}");
            if (additionalServiceNames.Length > 0)
            {
                builder.AppendLine($"Additional service names: {string.Join(", ", additionalServiceNames)}");
            }

            builder.AppendLine($"IIS site: {ValueOrPlaceholder(_config.HostAgent.IisSiteName)}");
            builder.AppendLine($"IIS app pools with prefix: {ValueOrPlaceholder(_config.HostAgent.IisAppPoolNamePrefix)}");

            if (removeRuntimeFiles)
            {
                builder.AppendLine();
                builder.AppendLine("Runtime folders will be removed:");
                builder.AppendLine($"HostAgent: {ValueOrPlaceholder(_config.HostAgent.InstallPath)}");
                builder.AppendLine($"Portal: {ValueOrPlaceholder(_config.HostAgent.PortalPhysicalPath)}");
                builder.AppendLine($"Web apps: {ValueOrPlaceholder(_config.HostAgent.WebAppsRoot)}");
                builder.AppendLine($"Services: {ValueOrPlaceholder(_config.HostAgent.ServicesRoot)}");
                builder.AppendLine($"ArtifactStore: {ValueOrPlaceholder(_config.ArtifactStoreRoot)}");
                builder.AppendLine($"Local artifact cache: {ValueOrPlaceholder(_config.HostAgent.LocalArtifactCacheRoot)}");
            }
            else
            {
                builder.AppendLine();
                builder.AppendLine("Runtime files will be kept.");
            }

            builder.AppendLine();
            if (removeDatabaseObjects)
            {
                builder.AppendLine($"Database objects will be removed from: {_config.Sql.Server}/{_config.Sql.Database}");
                builder.AppendLine("The database itself will not be dropped.");
            }
            else
            {
                builder.AppendLine($"Database objects will be kept in: {_config.Sql.Server}/{_config.Sql.Database}");
            }

            builder.AppendLine();
            builder.Append("Continue?");
            return builder.ToString();
        }

        private static string ValueOrPlaceholder(string value)
            => string.IsNullOrWhiteSpace(value) ? "(not configured)" : value.Trim();

        /// <summary>
        /// Refuses to close the installer while an action is still running.
        /// </summary>
        /// <remarks>
        /// R11-B3. Starting an action disables every button including Exit, so the intent
        /// that the window stays put for the duration was already there -- but the window's
        /// own close route was never covered. The title bar's X, Alt+F4 and the system menu
        /// all bypass the buttons entirely, and closing the form ends Application.Run and
        /// returns from Main while the action is still running on a thread pool thread. The
        /// process exits mid-write: files half-copied, a service registered but not yet
        /// configured, a SQL script applied in part. Nothing in the installer recovers from
        /// that, because from its next start the installation simply looks finished.
        ///
        /// The same shape as the rest of the campaign: the guard was applied to one route
        /// and its sibling was missed.
        ///
        /// It asks rather than refuses. A flat refusal would make the window unclosable for
        /// as long as an action runs, and an action can genuinely stop making progress --
        /// R11-B4 fixed one way that happens and cannot promise it was the last. Trapping
        /// the operator with no way out but Task Manager trades one bad outcome for
        /// another. A confirmation still stops the accidental click, which is the failure
        /// actually worth preventing, and leaves the deliberate one available.
        /// </remarks>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_operationInFlight && e.CloseReason is CloseReason.UserClosing or CloseReason.None)
            {
                var choice = MessageBox.Show(
                    this,
                    "An action is still running. Closing now stops the installer mid-write and can "
                        + "leave this machine half-installed -- files partly copied, a service registered "
                        + "but not configured, a database script applied in part."
                        + Environment.NewLine
                        + Environment.NewLine
                        + "Close anyway?",
                    "OpenModulePlatform installer",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (choice != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            base.OnFormClosing(e);
        }

        private void SetActionButtonsEnabled(bool enabled)
        {
            _primaryActionButton.Enabled = enabled;
            _refreshPackageBeforePrimaryAction.Enabled = enabled && _hasDeveloperSource;
            _quickPackageObjectRefresh.Enabled = enabled && (_hasDeveloperSource || _hasExistingInstallation);
            _releaseSigning.Enabled = _quickPackageObjectRefresh.Enabled;
            _refreshObjectArchiveButton.Enabled = enabled && _hasDeveloperSource;
            _refreshAndStageGlobalPackageButton.Enabled = enabled && _hasDeveloperSource;
            _showAdvancedActions.Enabled = enabled;
            _installButton.Enabled = enabled;
            _upgradeCompleteButton.Enabled = enabled;
            _checkSourceButton.Enabled = enabled && _hasDeveloperSource;
            _syncPackageObjectsButton.Enabled = enabled && _hasDeveloperSource;
            _syncAllProfilePackageObjectsButton.Enabled = enabled && _configProfiles.Count > 0;
            _importUniversalPackageButton.Enabled = enabled;
            _prunePackageArchiveButton.Enabled = enabled && HasPackageArchivePruneRoots();
            _createUniversalPackageButton.Enabled = enabled && HasUniversalPackageCandidates();
            _createUpdatedInstallerPackageButton.Enabled = enabled && _hasDeveloperSource;
            _uninstallRuntimeButton.Enabled = enabled;
            _cleanUninstallButton.Enabled = enabled;
            _fullUninstallButton.Enabled = enabled;
            _reloadConfigButton.Enabled = enabled;
        }

        private void SetBusyStatus(string text)
        {
            _statusLabel.Text = text;
            _progressBar.Style = ProgressBarStyle.Marquee;
            _progressBar.MarqueeAnimationSpeed = 35;
        }

        private void SetReadyStatus(string text)
        {
            _statusLabel.Text = text;
            _progressBar.MarqueeAnimationSpeed = 0;
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;
        }

        private void Set(string key, string value)
        {
            if (_fields.TryGetValue(key, out var box))
            {
                box.Text = value;
            }
        }

        private string Get(string key)
            => _fields.TryGetValue(key, out var box) ? box.Text.Trim() : string.Empty;
    }

    private sealed class TextBoxWriter : TextWriter
    {
        private readonly TextBox _target;

        public TextBoxWriter(TextBox target)
        {
            _target = target;
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
            => Append(value.ToString());

        public override void Write(string? value)
            => Append(value ?? string.Empty);

        public override void WriteLine(string? value)
            => Append((value ?? string.Empty) + Environment.NewLine);

        private void Append(string text)
        {
            if (_target.IsDisposed)
            {
                return;
            }

            if (_target.InvokeRequired)
            {
                _target.BeginInvoke(() => Append(text));
                return;
            }

            _target.AppendText(text);
        }
    }

    internal sealed record UniversalPackageBuildRequest(
        string PackageKey,
        string PackageVersion,
        string DisplayName,
        string Description,
        string? HostKey,
        string HostDisplayName,
        string OutputPath,
        IReadOnlyList<UniversalPackageCandidate> Items);

    internal sealed record UniversalPackageBuildResult(
        string PackagePath,
        int ItemCount,
        IReadOnlyList<UniversalPackageCandidate> Items);

    internal sealed record UniversalPackageCandidate(
        string Kind,
        string SourcePath,
        string PackagePath,
        string? Version)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(Version)
            ? $"{Kind}: {PackagePath}"
            : $"{Kind}: {PackagePath} ({Version})";
    }

    private sealed record UniversalPackageHostChoice(
        string DisplayName,
        string? HostKey,
        string? ConfigPath,
        string? ExternalDataRoot)
    {
        public override string ToString() => DisplayName;
    }

    private sealed class UniversalPackageCandidateListItem
    {
        public UniversalPackageCandidateListItem(UniversalPackageCandidate candidate)
        {
            Candidate = candidate;
        }

        public UniversalPackageCandidate Candidate { get; }

        public override string ToString() => Candidate.DisplayName;
    }

    private sealed class UniversalPackageBuilderForm : Form
    {
        private readonly string _payloadRoot;
        private readonly IReadOnlyList<UniversalPackageHostChoice> _hostChoices;
        private readonly ComboBox _hostBox = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 360
        };
        private readonly CheckBox _includeGlobalObjects = new()
        {
            AutoSize = true,
            Checked = true,
            Text = "Include global package objects"
        };
        private readonly CheckBox _includeHostObjects = new()
        {
            AutoSize = true,
            Checked = true,
            Text = "Include host-specific package objects"
        };
        private readonly CheckBox _includeHistoricalArtifacts = new()
        {
            AutoSize = true,
            Checked = false,
            Text = "Include older artifact/widget versions"
        };
        private readonly TextBox _packageKeyBox = new() { Width = 220 };
        private readonly TextBox _packageVersionBox = new() { Width = 160 };
        private readonly TextBox _displayNameBox = new() { Width = 420 };
        private readonly TextBox _descriptionBox = new() { Width = 580 };
        private readonly TextBox _outputPathBox = new()
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right
        };
        private readonly CheckedListBox _itemList = new()
        {
            CheckOnClick = true,
            Dock = DockStyle.Fill
        };
        private readonly Label _itemSummaryLabel = new()
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        private readonly Button _selectAllButton = new()
        {
            AutoSize = true,
            Text = "Select all"
        };
        private readonly Button _selectNoneButton = new()
        {
            AutoSize = true,
            Text = "Select none"
        };
        private readonly Button _browseButton = new()
        {
            AutoSize = true,
            Text = "Browse..."
        };
        private readonly Button _createButton = new()
        {
            AutoSize = true,
            Text = "Create"
        };

        // Every offered object is selected unless the operator cleared it. Objects that a new host
        // or filter adds to the list are therefore selected too.
        private readonly HashSet<string> _clearedPackagePaths = new(StringComparer.OrdinalIgnoreCase);

        private bool _outputPathIsAutomatic = true;
        private bool _updatingOutputPath;

        public UniversalPackageBuilderForm(
            string payloadRoot,
            IReadOnlyList<BootstrapConfigProfile> configProfiles,
            string currentConfigPath)
        {
            _payloadRoot = payloadRoot;
            _hostChoices = BuildHostChoices(configProfiles);

            Text = "Create universal module package";
            AutoScroll = true;
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(900, 620);
            Size = new Size(980, 700);

            _packageKeyBox.Text = "omp-universal";
            // Same version rule as refresh-and-stage: past every automatic package
            // already in the exports folder, so the suggested name never collides.
            _packageVersionBox.Text = NextAutomaticUniversalPackageVersion(
                DateTime.UtcNow,
                [Path.Join(_payloadRoot, "exports")]);
            _displayNameBox.Text = "OpenModulePlatform universal package";

            BuildLayout();
            PopulateHostChoices(currentConfigPath);
            RefreshCandidateList();
            UpdateDefaultOutputPath(force: true);
            UpdateHostObjectState();

            _hostBox.SelectedIndexChanged += (_, _) =>
            {
                UpdateHostObjectState();
                RefreshCandidateList();
                UpdateDefaultOutputPath(force: false);
            };
            _includeGlobalObjects.CheckedChanged += (_, _) => RefreshCandidateList();
            _includeHostObjects.CheckedChanged += (_, _) => RefreshCandidateList();
            _includeHistoricalArtifacts.CheckedChanged += (_, _) => RefreshCandidateList();
            _packageKeyBox.TextChanged += (_, _) => UpdateDefaultOutputPath(force: false);
            _packageVersionBox.TextChanged += (_, _) => UpdateDefaultOutputPath(force: false);
            _displayNameBox.TextChanged += (_, _) => UpdateCreateButtonState();
            _descriptionBox.TextChanged += (_, _) => UpdateCreateButtonState();
            _outputPathBox.TextChanged += (_, _) =>
            {
                if (!_updatingOutputPath)
                {
                    _outputPathIsAutomatic = false;
                }

                UpdateCreateButtonState();
            };
            _itemList.ItemCheck += (_, _) => BeginInvoke(UpdateCreateButtonState);
            _selectAllButton.Click += (_, _) => SetAllItemsChecked(checkedState: true);
            _selectNoneButton.Click += (_, _) => SetAllItemsChecked(checkedState: false);
            _browseButton.Click += (_, _) => BrowseOutputPath();
            _createButton.Click += (_, _) => TryCreateRequest();
        }

        public UniversalPackageBuildRequest? Request { get; private set; }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                Padding = new Padding(12),
                RowCount = 7
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            root.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(880, 0),
                Text = "Create a universal package zip from the installer's object archive. The zip uses the same folders as the local archive: module-definitions, artifacts, host-configs, config-overlays, widgets, and widget-data. Packages without a target host are global and host-agnostic: they never include host-configs or config-overlays."
            }, 0, 0);

            var identityGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 4,
                Margin = new Padding(0, 12, 0, 0)
            };
            identityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            identityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 240));
            identityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
            identityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            identityGrid.Controls.Add(CreateFieldLabel("Package key"), 0, 0);
            identityGrid.Controls.Add(_packageKeyBox, 1, 0);
            identityGrid.Controls.Add(CreateFieldLabel("Version"), 2, 0);
            identityGrid.Controls.Add(_packageVersionBox, 3, 0);
            identityGrid.Controls.Add(CreateFieldLabel("Display name"), 0, 1);
            identityGrid.SetColumnSpan(_displayNameBox, 3);
            identityGrid.Controls.Add(_displayNameBox, 1, 1);
            identityGrid.Controls.Add(CreateFieldLabel("Description"), 0, 2);
            identityGrid.SetColumnSpan(_descriptionBox, 3);
            identityGrid.Controls.Add(_descriptionBox, 1, 2);
            root.Controls.Add(identityGrid, 0, 1);

            var hostGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                Margin = new Padding(0, 10, 0, 0)
            };
            hostGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            hostGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            hostGrid.Controls.Add(CreateFieldLabel("Target host"), 0, 0);
            hostGrid.Controls.Add(_hostBox, 1, 0);

            var includePanel = new FlowLayoutPanel
            {
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Padding(110, 4, 0, 0)
            };
            includePanel.Controls.Add(_includeGlobalObjects);
            includePanel.Controls.Add(_includeHostObjects);
            includePanel.Controls.Add(_includeHistoricalArtifacts);
            hostGrid.SetColumnSpan(includePanel, 2);
            hostGrid.Controls.Add(includePanel, 0, 1);
            root.Controls.Add(hostGrid, 0, 2);

            var outputGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                Margin = new Padding(0, 10, 0, 0)
            };
            outputGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            outputGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            outputGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            outputGrid.Controls.Add(CreateFieldLabel("Output zip"), 0, 0);
            outputGrid.Controls.Add(_outputPathBox, 1, 0);
            outputGrid.Controls.Add(_browseButton, 2, 0);
            root.Controls.Add(outputGrid, 0, 3);

            var itemToolbar = new FlowLayoutPanel
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Padding(0, 12, 0, 4)
            };
            itemToolbar.Controls.Add(_itemSummaryLabel);
            itemToolbar.Controls.Add(_selectAllButton);
            itemToolbar.Controls.Add(_selectNoneButton);
            root.Controls.Add(itemToolbar, 0, 4);
            root.Controls.Add(_itemList, 0, 5);

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true,
                Dock = DockStyle.Bottom,
                FlowDirection = FlowDirection.RightToLeft,
                Margin = new Padding(0, 10, 0, 0)
            };
            var cancelButton = new Button
            {
                AutoSize = true,
                DialogResult = DialogResult.Cancel,
                Text = "Cancel"
            };
            buttons.Controls.Add(cancelButton);
            buttons.Controls.Add(_createButton);
            root.Controls.Add(buttons, 0, 6);

            AcceptButton = _createButton;
            CancelButton = cancelButton;
            Controls.Add(root);
        }

        private static Label CreateFieldLabel(string text)
            => new()
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 5, 8, 5),
                Text = text
            };

        private void PopulateHostChoices(string currentConfigPath)
        {
            _hostBox.Items.Add(new UniversalPackageHostChoice(
                "No target host (global package)",
                null,
                null,
                null));

            foreach (var choice in _hostChoices)
            {
                _hostBox.Items.Add(choice);
            }

            var selected = _hostChoices.FirstOrDefault(choice =>
                !string.IsNullOrWhiteSpace(choice.ConfigPath)
                && choice.ConfigPath.Equals(currentConfigPath, StringComparison.OrdinalIgnoreCase));
            _hostBox.SelectedItem = selected ?? _hostBox.Items[0];
        }

        private void UpdateHostObjectState()
        {
            // The option has no effect without a target host. Its value is kept, so that a host
            // selected later gets its host-specific objects.
            _includeHostObjects.Enabled = !string.IsNullOrWhiteSpace(SelectedHostChoice?.HostKey);
        }

        private void RefreshCandidateList()
        {
            var checkedPackagePaths = _itemList.CheckedItems
                .OfType<UniversalPackageCandidateListItem>()
                .Select(item => item.Candidate.PackagePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _clearedPackagePaths.ExceptWith(checkedPackagePaths);
            _clearedPackagePaths.UnionWith(_itemList.Items
                .OfType<UniversalPackageCandidateListItem>()
                .Select(item => item.Candidate.PackagePath)
                .Where(path => !checkedPackagePaths.Contains(path)));

            _itemList.BeginUpdate();
            _itemList.Items.Clear();
            var candidates = CollectUniversalPackageCandidates(
                _payloadRoot,
                SelectedHostChoice,
                _includeGlobalObjects.Checked,
                _includeHostObjects.Checked);
            if (!_includeHistoricalArtifacts.Checked)
            {
                candidates = FilterLatestUniversalPackageVersionedObjects(candidates);
            }

            foreach (var candidate in candidates)
            {
                var item = new UniversalPackageCandidateListItem(candidate);
                _itemList.Items.Add(item, !_clearedPackagePaths.Contains(candidate.PackagePath));
            }

            _itemList.EndUpdate();
            UpdateCreateButtonState();
        }

        private void SetAllItemsChecked(bool checkedState)
        {
            for (var index = 0; index < _itemList.Items.Count; index++)
            {
                _itemList.SetItemChecked(index, checkedState);
            }

            UpdateCreateButtonState();
        }

        private void BrowseOutputPath()
        {
            using var dialog = new SaveFileDialog
            {
                AddExtension = true,
                DefaultExt = "zip",
                Filter = "Universal package (*.zip)|*.zip|All files (*.*)|*.*",
                FileName = Path.GetFileName(_outputPathBox.Text),
                InitialDirectory = ResolveInitialOutputDirectory()
            };

            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            _outputPathIsAutomatic = false;
            SetOutputPath(dialog.FileName);
        }

        private string ResolveInitialOutputDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_outputPathBox.Text)
                && Path.GetDirectoryName(_outputPathBox.Text) is { } currentDirectory
                && Directory.Exists(currentDirectory))
            {
                return currentDirectory;
            }

            var exportsRoot = Path.Join(_payloadRoot, "exports");
            Directory.CreateDirectory(exportsRoot);
            return exportsRoot;
        }

        private void UpdateDefaultOutputPath(bool force)
        {
            if (!force && !_outputPathIsAutomatic)
            {
                return;
            }

            var packageKey = SanitizeUniversalPackageFilePart(_packageKeyBox.Text);
            var packageVersion = SanitizeUniversalPackageFilePart(_packageVersionBox.Text);
            var hostChoice = SelectedHostChoice;
            var hostPart = string.IsNullOrWhiteSpace(hostChoice?.HostKey)
                ? "global"
                : SanitizeUniversalPackageFilePart(hostChoice.HostKey);
            var fileName = $"{packageKey}__{hostPart}__{packageVersion}.zip";
            SetOutputPath(Path.Join(_payloadRoot, "exports", fileName));
            _outputPathIsAutomatic = true;
        }

        private void SetOutputPath(string path)
        {
            _updatingOutputPath = true;
            _outputPathBox.Text = path;
            _updatingOutputPath = false;
        }

        private void UpdateCreateButtonState()
        {
            _itemSummaryLabel.Text = $"{_itemList.CheckedItems.Count} of {_itemList.Items.Count} package object(s) selected";
            _createButton.Enabled =
                !string.IsNullOrWhiteSpace(_packageKeyBox.Text)
                && !string.IsNullOrWhiteSpace(_packageVersionBox.Text)
                && !string.IsNullOrWhiteSpace(_outputPathBox.Text);
        }

        private void TryCreateRequest()
        {
            var selectedItems = _itemList.CheckedItems
                .OfType<UniversalPackageCandidateListItem>()
                .Select(item => item.Candidate)
                .ToArray();
            if (selectedItems.Length == 0)
            {
                var createEmpty = MessageBox.Show(
                    this,
                    "No package objects are selected. Create a manifest-only universal package?",
                    "Create universal module package",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);
                if (createEmpty != DialogResult.Yes)
                {
                    return;
                }
            }

            var outputPath = _outputPathBox.Text.Trim();
            if (File.Exists(outputPath))
            {
                // A package is never replaced: its name carries the version, so a
                // replacement would ship different content under the same name.
                MessageBox.Show(
                    this,
                    $"The output file already exists:{Environment.NewLine}{outputPath}{Environment.NewLine}{Environment.NewLine}"
                        + "An existing package is never replaced. Change the package version or choose another output file.",
                    "Create universal module package",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            var hostChoice = SelectedHostChoice;

            // A host-targeted package must not be written under a global file name.
            // The suggested name always carries the host key, but the operator can edit the
            // path, and the file name is what tells the receiving side whether the payload
            // belongs in the global object tree or under one host. A package holding one
            // host's configuration, filed as global, is the same leak class as the
            // 2026-07-24 incident (R7-G18).
            if (!string.IsNullOrWhiteSpace(hostChoice?.HostKey)
                && Path.GetFileName(outputPath).Contains("__global__", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(
                    this,
                    $"The output file name says '__global__' but the package targets host '{hostChoice.HostKey}'."
                        + $"{Environment.NewLine}{Environment.NewLine}"
                        + "A host-targeted package filed under a global name can have its host configuration merged into the global object tree."
                        + $"{Environment.NewLine}{Environment.NewLine}"
                        + $"Rename the file so it carries the host key instead, for example '__{SanitizeUniversalPackageFilePart(hostChoice.HostKey)}__'.",
                    "Create universal module package",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            Request = new UniversalPackageBuildRequest(
                _packageKeyBox.Text.Trim(),
                _packageVersionBox.Text.Trim(),
                string.IsNullOrWhiteSpace(_displayNameBox.Text)
                    ? _packageKeyBox.Text.Trim()
                    : _displayNameBox.Text.Trim(),
                _descriptionBox.Text.Trim(),
                hostChoice?.HostKey,
                hostChoice?.DisplayName ?? "No target host",
                outputPath,
                selectedItems);
            DialogResult = DialogResult.OK;
            Close();
        }

        private UniversalPackageHostChoice? SelectedHostChoice
            => _hostBox.SelectedItem as UniversalPackageHostChoice;
    }

    private static UniversalPackageHostChoice? CreateUniversalPackageHostChoice(BootstrapConfigProfile profile)
    {
        if (!TryResolveInstallerHostProfileKey(profile.ConfigPath, out var hostKey))
        {
            return null;
        }

        var externalDataRoot = Path.GetDirectoryName(profile.ConfigPath);
        var displayName = string.Equals(profile.DisplayName, hostKey, StringComparison.OrdinalIgnoreCase)
            ? profile.DisplayName
            : $"{profile.DisplayName} ({hostKey})";
        return new UniversalPackageHostChoice(
            displayName,
            hostKey,
            profile.ConfigPath,
            externalDataRoot);
    }

    private static IReadOnlyList<UniversalPackageHostChoice> BuildHostChoices(
        IReadOnlyList<BootstrapConfigProfile> configProfiles)
    {
        var choices = new Dictionary<string, UniversalPackageHostChoice>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in configProfiles
                     .Select(CreateUniversalPackageHostChoice)
                     .Where(static choice => choice is not null && !string.IsNullOrWhiteSpace(choice.HostKey))
                     .Select(static choice => choice!))
        {
            choices.TryAdd(choice.HostKey!, choice);
        }

        return choices.Values
            .OrderBy(static item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<UniversalPackageCandidate> CollectUniversalPackageCandidates(
        string payloadRoot,
        UniversalPackageHostChoice? hostChoice,
        bool includeGlobal,
        bool includeHostSpecific)
    {
        var candidates = new Dictionary<string, UniversalPackageCandidate>(StringComparer.OrdinalIgnoreCase);

        if (includeGlobal)
        {
            AddUniversalPackageCandidates(
                candidates,
                ResolvePackageModuleDefinitionsRoot(payloadRoot),
                "module-definitions",
                "module-definition",
                "*.json");
            AddUniversalPackageCandidates(
                candidates,
                ResolvePackageArtifactsRoot(payloadRoot),
                "artifacts",
                "artifact-package",
                "*.zip");
            if (!string.IsNullOrWhiteSpace(hostChoice?.HostKey))
            {
                // Host configurations and config overlays always carry a hostKey
                // and are per-host by definition. A package without a target host
                // is global and must stay host-agnostic, so global host-configs
                // and config-overlays are only offered for host-targeted packages.
                AddUniversalPackageCandidates(
                    candidates,
                    ResolvePackageHostConfigurationsRoot(payloadRoot),
                    "host-configs",
                    "host-config",
                    "*.*",
                    IsJsonOrZipFile);
                AddUniversalPackageCandidates(
                    candidates,
                    ResolvePackageConfigOverlaysRoot(payloadRoot),
                    "config-overlays",
                    "config-overlay",
                    "*.*",
                    IsJsonOrZipFile);
            }

            AddUniversalPackageCandidates(
                candidates,
                ResolvePackageWidgetsRoot(payloadRoot),
                "widgets",
                "dashboard-widget",
                "*.json");
            AddUniversalPackageCandidates(
                candidates,
                ResolvePackageWidgetDataRoot(payloadRoot),
                "widget-data",
                "widget-data",
                "*.zip");
        }

        if (includeHostSpecific && !string.IsNullOrWhiteSpace(hostChoice?.HostKey))
        {
            var hostSegment = SanitizeUniversalPackagePathSegment(hostChoice.HostKey);
            foreach (var root in EnumerateUniversalPackageHostDataRoots(payloadRoot, hostChoice))
            {
                AddUniversalPackageCandidates(
                    candidates,
                    Path.Join(root, "host-configs"),
                    $"host-configs/{hostSegment}",
                    "host-config",
                    "*.*",
                    IsJsonOrZipFile);
                AddUniversalPackageCandidates(
                    candidates,
                    Path.Join(root, "config-overlays"),
                    $"config-overlays/{hostSegment}",
                    "config-overlay",
                    "*.*",
                    IsJsonOrZipFile);
                AddUniversalPackageCandidates(
                    candidates,
                    Path.Join(root, "widgets"),
                    $"widgets/{hostSegment}",
                    "dashboard-widget",
                    "*.json");
                AddUniversalPackageCandidates(
                    candidates,
                    Path.Join(root, "widget-data"),
                    $"widget-data/{hostSegment}",
                    "widget-data",
                    "*.zip");
            }
        }

        return candidates.Values
            .OrderBy(static item => item.Kind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.PackagePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static string? StageGlobalPackage(
        string outputPath,
        string importRoot,
        int keepGlobalPackages,
        Action<string> report)
    {
        Directory.CreateDirectory(importRoot);
        var importTarget = Path.Join(importRoot, Path.GetFileName(outputPath));
        try
        {
            using var stage = new PackageTiming("staging");
            NoOverwriteFile.Copy(outputPath, importTarget);
        }
        catch (OutputFileExistsException ex)
        {
            report($"> Refusing to stage: {ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report($"> Could not stage {importTarget}: {ex.Message}");
            return null;
        }

        // A broken progress sink must not look like a failed deletion or undo staging.
        void ReportWarning(Exception error)
        {
            try
            {
                report($"> WARN: Global package retention: {error.Message}");
            }
            catch (Exception logError)
            {
                System.Diagnostics.Debug.WriteLine(logError);
            }
        }

        void ReportSafely(string message)
        {
            try
            {
                report("> " + message);
            }
            catch (Exception ex)
            {
                ReportWarning(ex);
            }
        }

        ReportSafely($"Step 3/3 stage: staged package in HostAgent import folder: {importTarget}");

        // Only prune after the no-overwrite copy succeeds, before the optional import watch.
        try
        {
            GlobalPackageRetention.Execute(Path.GetDirectoryName(outputPath)!, keepGlobalPackages, ReportSafely);
        }
        catch (Exception ex)
        {
            ReportWarning(ex);
        }

        return importTarget;
    }

    private const string AutomaticUniversalPackagePrefix = "omp-universal__global__";
    private const string AutomaticUniversalPackageVersionFormat = "yyyyMMdd-HHmm";

    internal static string AutomaticUniversalPackageFileName(string version)
        => $"{AutomaticUniversalPackagePrefix}{version}.zip";

    // Returns the current UTC minute as a package version, raised to one minute past
    // the newest automatic package already present in any of the folders. A new
    // version is therefore never equal to or lower than an existing one, even when
    // the existing package was versioned with a local time ahead of UTC.
    internal static string NextAutomaticUniversalPackageVersion(DateTime utcNow, IEnumerable<string?> folders)
    {
        var candidate = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, utcNow.Minute, 0, DateTimeKind.Unspecified);
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(folder, "*" + AutomaticUniversalPackagePrefix + "*.zip"))
            {
                // The HostAgent import archive prefixes the file name with its own
                // timestamp, so the version is read after the package prefix.
                var name = Path.GetFileNameWithoutExtension(path);
                var rest = name[(name.LastIndexOf(AutomaticUniversalPackagePrefix, StringComparison.OrdinalIgnoreCase) + AutomaticUniversalPackagePrefix.Length)..];
                if (rest.Length < AutomaticUniversalPackageVersionFormat.Length
                    || !DateTime.TryParseExact(
                        rest[..AutomaticUniversalPackageVersionFormat.Length],
                        AutomaticUniversalPackageVersionFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var existing))
                {
                    continue;
                }

                if (existing >= candidate)
                {
                    candidate = existing.AddMinutes(1);
                }
            }
        }

        return candidate.ToString(AutomaticUniversalPackageVersionFormat, CultureInfo.InvariantCulture);
    }

    internal static ArtifactPackageIdentity? ParseArtifactPackageIdentity(string source)
    {
        var fileName = Path.GetFileNameWithoutExtension(source);
        var parts = fileName.Split(["__"], StringSplitOptions.None);
        return parts.Length == 5
            ? new ArtifactPackageIdentity(parts[0], parts[1], parts[2], parts[3], parts[4])
            : null;
    }

    // Artifact packages the release will actually write into the universal
    // package that no configured source component backs: the release version
    // gate only evaluates planned (source-backed) packages, so these would be
    // signature-verified at build time but never version-gated. A signed
    // release refuses them instead of shipping ungated content. Only the
    // latest version per module/app/package/target slot is judged, mirroring
    // the latest-only selection the universal package build applies
    // (FilterLatestUniversalPackageVersionedObjects): older library versions
    // are never written and are ignored.
    internal static IReadOnlyList<string> FindReleaseUngatedArtifactPackages(
        IEnumerable<string> plannedPackageNames,
        IEnumerable<string> libraryPackageFiles)
    {
        ArgumentNullException.ThrowIfNull(plannedPackageNames);
        ArgumentNullException.ThrowIfNull(libraryPackageFiles);

        var planned = new HashSet<string>(plannedPackageNames, StringComparer.OrdinalIgnoreCase);
        var latestBySlot = new Dictionary<string, (string FileName, string Version)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in libraryPackageFiles)
        {
            var fileName = Path.GetFileName(file);
            if (ParseArtifactPackageIdentity(fileName) is not { } identity)
            {
                continue;
            }

            var slot = string.Join(
                "__",
                identity.ModuleKey,
                identity.AppKey,
                identity.PackageType,
                identity.TargetName);
            if (!latestBySlot.TryGetValue(slot, out var current)
                || CompareVersionText(identity.Version, current.Version) > 0)
            {
                latestBySlot[slot] = (fileName, identity.Version);
            }
        }

        var ungated = new List<string>();
        foreach (var (fileName, _) in latestBySlot.Values)
        {
            if (!planned.Contains(fileName)
                && !ungated.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            {
                ungated.Add(fileName);
            }
        }

        ungated.Sort(StringComparer.OrdinalIgnoreCase);
        return ungated;
    }

    internal static UniversalPackageBuildResult CreateUniversalPackageZip(
        UniversalPackageBuildRequest request,
        Action<string>? reportWarning = null,
        ReleaseComponentSigning? signing = null)
    {
        // Leave out retired artifacts first, with the same selection the global
        // staging path applies: an artifact whose identity matches no entry in
        // the module definition shipped in the same package is left out and
        // reported here, so the operator-selected builder and the global build
        // pack the same set. A global staging run reaches this builder with an
        // already-filtered set, so this second evaluation leaves out nothing
        // and logs nothing: no double logging, an unchanged result.
        // Filtering only reads definition files; the output path is untouched
        // until the runtime-configuration validation below passes.
        var items = FilterRetiredArtifactPackages(request.Items, reportWarning);

        // Validate artifact payloads before touching the output path so a failed
        // export never leaves a truncated package behind.
        foreach (var item in items)
        {
            AssertUniversalPackageItemHasNoRuntimeConfiguration(item);
        }

        // Never replace an existing package: the file name carries the version,
        // so a replacement ships different content under the same name. The name
        // is claimed atomically (FileMode.CreateNew) before the zip is written
        // beside it and renamed over the claim, so a concurrent build of the same
        // name fails instead of winning silently (OutputFileExistsException) and
        // no reader sees a partial zip.
        var outputPath = Path.GetFullPath(request.OutputPath);
        var packedRequest = request with { Items = items };
        NoOverwriteFile.Write(outputPath, stream => WriteUniversalPackageZip(stream, packedRequest, signing), reportWarning);
        return new UniversalPackageBuildResult(outputPath, items.Count, items);
    }

    private static void WriteUniversalPackageZip(
        Stream stream,
        UniversalPackageBuildRequest request,
        ReleaseComponentSigning? signing)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        var items = new JsonArray();
        var usedPackagePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in request.Items.OrderBy(static item => item.PackagePath, StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(item.SourcePath))
            {
                throw new FileNotFoundException("A selected universal package item no longer exists.", item.SourcePath);
            }

            if (!usedPackagePaths.Add(item.PackagePath))
            {
                throw new InvalidOperationException($"Duplicate universal package item path '{item.PackagePath}'.");
            }

            // Deny writes and replacement between verification and copying.
            using var sourceGuard = signing is not null && item.Kind == "artifact-package"
                ? File.OpenRead(item.SourcePath)
                : null;
            if (sourceGuard is not null)
            {
                signing!.VerifyArchive(item.SourcePath);
            }

            archive.CreateEntryFromFile(item.SourcePath, item.PackagePath, CompressionLevel.Optimal);
            var manifestItem = new JsonObject
            {
                ["kind"] = item.Kind,
                ["path"] = item.PackagePath
            };
            if (!string.IsNullOrWhiteSpace(item.Version))
            {
                manifestItem["version"] = item.Version;
            }

            items.Add(manifestItem);
        }

        var manifest = new JsonObject
        {
            ["formatVersion"] = 1,
            ["objectType"] = "universal-module-package",
            ["packageKey"] = request.PackageKey,
            ["packageVersion"] = request.PackageVersion,
            ["displayName"] = request.DisplayName,
            ["description"] = request.Description,
            ["targetHostProfile"] = request.HostKey,
            ["createdUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["items"] = items
        };

        var manifestEntry = archive.CreateEntry(
            UniversalModulePackageReader.ManifestEntryName,
            CompressionLevel.Optimal);
        using var manifestStream = manifestEntry.Open();
        using var manifestWriter = new StreamWriter(manifestStream, new UTF8Encoding(false));
        manifestWriter.Write(manifest.ToJsonString(JsonOptions));
    }

    // Fail-fast guard for the GUI export path: an artifact package whose payload
    // contains a runtime configuration file must fail the export instead of being
    // shipped silently and rejected later by the import-time validators. Uses the
    // canonical rule (RuntimeConfigurationFiles.IsRuntimeConfigurationFileName)
    // directly; mirrors Assert-OmpArtifactPackageHasNoRuntimeConfiguration in
    // scripts/omp/runtime-configuration-files.ps1.
    private static void AssertUniversalPackageItemHasNoRuntimeConfiguration(UniversalPackageCandidate item)
    {
        if (!TryParseUniversalPackageArtifactIdentity(item, out _))
        {
            return;
        }

        var offenders = FindRuntimeConfigurationEntriesInArtifactPackage(item.SourcePath);
        if (offenders.Count > 0)
        {
            throw new InvalidOperationException(
                $"Artifact package '{item.PackagePath}' contains runtime configuration file(s): " +
                string.Join(", ", offenders) +
                ". Put runtime configuration in the artifact package configuration-files section instead.");
        }
    }

    // Scans the whole artifact zip (covers legacy whole-zip payloads) plus one
    // level of the nested payload zip used by the current package format
    // (payload/artifact.zip). Configuration-section entries are stored with an
    // index prefix (configuration/000-name.ext) and never match the rule.
    internal static IReadOnlyList<string> FindRuntimeConfigurationEntriesInArtifactPackage(string zipPath)
    {
        var offenders = new List<string>();
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }

            if (RuntimeConfigurationFiles.IsRuntimeConfigurationFileName(entry.Name))
            {
                offenders.Add(entry.FullName);
                continue;
            }

            // Entry names may use backslashes when the zip was created by
            // Windows PowerShell 5.1 Compress-Archive; normalize before the
            // payload prefix check.
            var normalizedFullName = entry.FullName.Replace('\\', '/');
            if (normalizedFullName.StartsWith("payload/", StringComparison.OrdinalIgnoreCase)
                && entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    // A MemoryStream cannot hold a payload above 2 GB, and ZipArchive needs a
                    // seekable stream, so the payload goes through a temporary file.
                    using var payload = new FileStream(
                        Path.Join(Path.GetTempPath(), "omp-artifact-payload-" + Guid.NewGuid().ToString("N") + ".zip"),
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 81920,
                        FileOptions.DeleteOnClose);
                    using (var entryStream = entry.Open())
                    {
                        entryStream.CopyTo(payload);
                    }

                    payload.Position = 0;
                    using var nested = new ZipArchive(payload, ZipArchiveMode.Read);
                    var nestedConfigEntries = nested.Entries.Where(nestedEntry =>
                        !string.IsNullOrWhiteSpace(nestedEntry.Name)
                        && RuntimeConfigurationFiles.IsRuntimeConfigurationFileName(nestedEntry.Name));
                    foreach (var nestedEntry in nestedConfigEntries)
                    {
                        offenders.Add(entry.FullName + "!" + nestedEntry.FullName);
                    }
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidOperationException(
                        $"Artifact package entry '{entry.FullName}' is not a readable zip payload.", ex);
                }
            }
        }

        return offenders;
    }

    internal static IReadOnlyList<UniversalPackageCandidate> FilterLatestUniversalPackageVersionedObjects(
        IReadOnlyList<UniversalPackageCandidate> candidates)
    {
        var latestByIdentity = new Dictionary<string, (UniversalPackageCandidate Candidate, string Version)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            if (TryParseUniversalPackageArtifactIdentity(candidate, out var artifactIdentity))
            {
                var identityKey = string.Join(
                    "__",
                    "artifact",
                    artifactIdentity.ModuleKey,
                    artifactIdentity.AppKey,
                    artifactIdentity.PackageType,
                    artifactIdentity.TargetName);
                AddLatestVersionedCandidate(latestByIdentity, identityKey, candidate, artifactIdentity.Version);
                continue;
            }

            if (TryParseUniversalPackageWidgetIdentity(candidate, out var widgetIdentity, out var widgetVersion))
            {
                AddLatestVersionedCandidate(latestByIdentity, "widget__" + widgetIdentity, candidate, widgetVersion);
            }
        }

        var latestPaths = latestByIdentity.Values
            .Select(static item => item.Candidate.PackagePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return candidates
            .Where(candidate =>
                (!TryParseUniversalPackageArtifactIdentity(candidate, out _)
                 && !TryParseUniversalPackageWidgetIdentity(candidate, out _, out _))
                || latestPaths.Contains(candidate.PackagePath))
            .ToArray();
    }

    private static void AddLatestVersionedCandidate(
        Dictionary<string, (UniversalPackageCandidate Candidate, string Version)> latestByIdentity,
        string identityKey,
        UniversalPackageCandidate candidate,
        string version)
    {
        if (!latestByIdentity.TryGetValue(identityKey, out var current)
            || CompareVersionText(version, current.Version) > 0)
        {
            latestByIdentity[identityKey] = (candidate, version);
        }
    }

    private static bool TryReadDashboardWidgetPackageVersion(string path, out string version)
    {
        version = string.Empty;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            version = ReadDashboardWidgetPackageVersion(node);
            return !string.IsNullOrWhiteSpace(version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string ReadDashboardWidgetPackageVersion(JsonNode? node)
    {
        var packageVersion = GetJsonStringProperty(node, "packageVersion");
        if (!string.IsNullOrWhiteSpace(packageVersion))
        {
            return packageVersion;
        }

        if (GetJsonObjectProperty(node, "widgets") is not JsonArray widgets)
        {
            return string.Empty;
        }

        return widgets
            .Select(widget => GetJsonStringProperty(widget, "widgetVersion"))
            .Where(static widgetVersion => !string.IsNullOrWhiteSpace(widgetVersion))
            .OrderByDescending(static widgetVersion => widgetVersion, VersionTextComparer.Instance)
            .FirstOrDefault() ?? string.Empty;
    }

    private static bool TryParseUniversalPackageArtifactIdentity(
        UniversalPackageCandidate candidate,
        out ArtifactPackageIdentity identity)
    {
        identity = default!;
        if ((!candidate.Kind.Equals("artifact", StringComparison.OrdinalIgnoreCase)
             && !candidate.Kind.Equals("artifact-package", StringComparison.OrdinalIgnoreCase))
            || !candidate.PackagePath.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(candidate.PackagePath);
        var parts = fileName.Split(["__"], StringSplitOptions.None);
        if (parts.Length != 5)
        {
            return false;
        }

        identity = new ArtifactPackageIdentity(parts[0], parts[1], parts[2], parts[3], parts[4]);
        return true;
    }

    private static bool TryParseUniversalPackageWidgetIdentity(
        UniversalPackageCandidate candidate,
        out string identity,
        out string version)
    {
        identity = string.Empty;
        version = string.Empty;
        if (!candidate.Kind.Equals("dashboard-widget", StringComparison.OrdinalIgnoreCase)
            || !candidate.PackagePath.StartsWith("widgets/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        version = candidate.Version ?? string.Empty;
        if (string.IsNullOrWhiteSpace(version)
            && !TryReadDashboardWidgetPackageVersion(candidate.SourcePath, out version))
        {
            version = "0.0.0";
        }

        var fileName = Path.GetFileNameWithoutExtension(candidate.PackagePath);
        var safeVersion = SanitizeUniversalPackagePathSegment(version);
        var versionSuffix = "__" + safeVersion;
        identity = fileName.EndsWith(versionSuffix, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^versionSuffix.Length]
            : fileName;
        return !string.IsNullOrWhiteSpace(identity);
    }

    private static void AddUniversalPackageCandidates(
        Dictionary<string, UniversalPackageCandidate> candidates,
        string sourceRoot,
        string packageFolder,
        string kind,
        string searchPattern,
        Func<string, bool>? filter = null)
    {
        if (!Directory.Exists(sourceRoot))
        {
            return;
        }

        foreach (var sourcePath in Directory.EnumerateFiles(sourceRoot, searchPattern, SearchOption.AllDirectories)
                     .OrderBy(static item => item, StringComparer.OrdinalIgnoreCase))
        {
            if (filter is not null && !filter(sourcePath))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(sourceRoot, sourcePath);
            var packagePath = NormalizeUniversalPackagePath(Path.Join(packageFolder, relativePath));
            if (packagePath.Equals(UniversalModulePackageReader.ManifestEntryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidates.TryAdd(packagePath, new UniversalPackageCandidate(
                kind,
                sourcePath,
                packagePath,
                ReadUniversalPackageCandidateVersion(kind, sourcePath)));
        }
    }

    private static string? ReadUniversalPackageCandidateVersion(string kind, string sourcePath)
    {
        if (kind.Equals("artifact", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("artifact-package", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileNameWithoutExtension(sourcePath);
            var parts = fileName.Split(["__"], StringSplitOptions.None);
            return parts.Length >= 5 ? NullIfWhiteSpace(parts[^1]) : null;
        }

        if (kind.Equals("module-definition", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadJsonFileVersion(sourcePath, "definitionVersion", out var version)
                ? version
                : null;
        }

        if (kind.Equals("host-config", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("host-configuration", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadJsonOrZipManifestVersion(sourcePath, "configurationVersion", "omp-host-config.json", out var version)
                ? version
                : null;
        }

        if (kind.Equals("config-overlay", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadJsonOrZipManifestVersion(sourcePath, "overlayVersion", "omp-config-overlay.json", out var version)
                ? version
                : null;
        }

        if (kind.Equals("dashboard-widget", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadDashboardWidgetPackageVersion(sourcePath, out var version)
                ? version
                : null;
        }

        if (kind.Equals("widget-data", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadJsonOrZipManifestVersion(sourcePath, "packageVersion", "omp-widget-runtime-data.json", out var version)
                ? version
                : null;
        }

        return null;
    }

    private static bool TryReadJsonFileVersion(string path, string propertyName, out string version)
    {
        version = string.Empty;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            version = GetJsonStringProperty(node, propertyName);
            return !string.IsNullOrWhiteSpace(version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryReadJsonOrZipManifestVersion(
        string path,
        string propertyName,
        string zipManifestName,
        out string version)
    {
        version = string.Empty;
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            return TryReadJsonFileVersion(path, propertyName, out version);
        }

        try
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.Entries.FirstOrDefault(candidate =>
                candidate.FullName.Equals(zipManifestName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return false;
            }

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var node = JsonNode.Parse(reader.ReadToEnd());
            version = GetJsonStringProperty(node, propertyName);
            return !string.IsNullOrWhiteSpace(version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateUniversalPackageHostDataRoots(
        string payloadRoot,
        UniversalPackageHostChoice hostChoice)
    {
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void YieldIfUnique(string? path, List<string> result)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var fullPath = Path.GetFullPath(path);
            if (yielded.Add(fullPath))
            {
                result.Add(fullPath);
            }
        }

        var roots = new List<string>();
        YieldIfUnique(hostChoice.ExternalDataRoot, roots);
        if (!string.IsNullOrWhiteSpace(hostChoice.HostKey))
        {
            YieldIfUnique(Path.Join(payloadRoot, "data", "hosts", hostChoice.HostKey), roots);
            YieldIfUnique(Path.Join(payloadRoot, "data", "profiles", hostChoice.HostKey), roots);
        }

        return roots;
    }

    private static bool IsJsonOrZipFile(string path)
        => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool TryResolveInstallerHostProfileKey(string configPath, out string hostProfileKey)
    {
        hostProfileKey = string.Empty;
        var fullPath = Path.GetFullPath(configPath);
        var profileDirectory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(profileDirectory))
        {
            return false;
        }

        var hostsDirectory = Directory.GetParent(profileDirectory);
        if (hostsDirectory is null
            || !hostsDirectory.Name.Equals("hosts", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        hostProfileKey = SanitizeUniversalPackagePathSegment(Path.GetFileName(profileDirectory));
        return !string.IsNullOrWhiteSpace(hostProfileKey);
    }

    private static string NormalizeUniversalPackagePath(string value)
    {
        var normalized = value.Trim().Replace('\\', '/').Trim('/');
        if (normalized.Length == 0
            || normalized.Contains(':', StringComparison.Ordinal)
            || normalized.IndexOf('\0') >= 0)
        {
            throw new InvalidOperationException("Universal package object paths must be relative paths.");
        }

        var invalid = Path.GetInvalidFileNameChars();
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(static segment => segment is "." or "..")
            || segments.Any(segment => segment.IndexOfAny(invalid) >= 0))
        {
            throw new InvalidOperationException("Universal package object paths contain an invalid path segment.");
        }

        return string.Join('/', segments);
    }

    private static string SanitizeUniversalPackagePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars()
            .Concat(['/', '\\', ':'])
            .ToHashSet();
        var chars = value.Trim()
            .Select(ch => invalid.Contains(ch) ? '_' : ch)
            .ToArray();
        var sanitized = new string(chars).Trim('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? "host" : sanitized;
    }

    private static string SanitizeUniversalPackageFilePart(string value)
    {
        var invalid = Path.GetInvalidFileNameChars()
            .Concat(['/', '\\', ':'])
            .ToHashSet();
        var chars = value.Trim()
            .Select(ch => invalid.Contains(ch) || char.IsWhiteSpace(ch) ? '_' : ch)
            .ToArray();
        var sanitized = new string(chars).Trim('.', ' ', '_');
        return string.IsNullOrWhiteSpace(sanitized) ? "package" : sanitized;
    }

    private sealed record HostSpecificObjectFolder(
        string FolderName,
        string ProfileListName,
        Func<string, bool> Filter);

    private sealed record DeveloperSourceCheckResult(
        bool HasUpdates,
        bool DatabaseChecked,
        string? DatabaseFailure,
        IReadOnlyList<string> Lines,
        IReadOnlyList<DeveloperSourceModuleStatus> Modules,
        IReadOnlyList<DeveloperSourceComponentStatus> Components);

    private sealed record DeveloperDatabaseStatusResult(
        bool HasUpdates,
        bool DatabaseChecked,
        string? FailureMessage,
        IReadOnlyDictionary<string, string?> InstalledModuleVersions,
        IReadOnlyDictionary<string, string> InstalledModuleStatuses,
        IReadOnlyDictionary<string, string?> InstalledComponentVersions,
        IReadOnlyDictionary<string, string> InstalledComponentStatuses);

    private sealed record DeveloperSourceModuleStatus(
        string ModuleKey,
        string? PackageVersion,
        string SourceVersion,
        string? InstalledVersion,
        string PackageStatus,
        string? InstalledStatus,
        string Status);

    private sealed record DeveloperSourceComponentStatus(
        string ComponentKey,
        string Target,
        string PackageState,
        string SourceVersion,
        string? InstalledVersion,
        string PackageStatus,
        string? InstalledStatus,
        string Status);

    private sealed record DeveloperPackageObjectSyncResult(
        bool HasWarnings,
        bool ConfigUpdated,
        IReadOnlyList<string> Lines);

    private sealed record DeveloperManifest(
        string SourceRoot,
        string ManifestPath,
        string RepositoryKey,
        JsonNode Json);

    private sealed record ManifestModuleDefinition(
        string SourceRoot,
        string RepositoryKey,
        string ModuleKey,
        string DefinitionVersion,
        string Path);

    internal static string CompareInstalledVersion(string? installedVersion, string sourceVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            return "UPDATE";
        }

        var comparison = CompareVersionText(sourceVersion, installedVersion);
        if (comparison == 0)
        {
            return "OK";
        }

        return comparison > 0 ? "UPDATE" : "DIFF";
    }

    /// <summary>
    /// Pure per-component package-side evaluation for --check-developer-source-status.
    /// An UPDATE must mean a real version difference between the configured artifact
    /// and the source manifest, never a mere path-segment mismatch. The configured
    /// version comes from the artifact package identity in <see cref="ArtifactPayloadOptions.Source"/>,
    /// falling back to the {version}-position segment of <see cref="ArtifactPayloadOptions.Target"/>.
    /// Equal versions with a drifting target path yield NORMALIZED: visible to the
    /// operator, but never an update.
    /// </summary>
    internal static ComponentPackageEvaluation EvaluateComponentPackageStatus(
        ManifestComponent component,
        ArtifactPayloadOptions current)
    {
        var expectedTarget = component.RelativePathTemplate.Replace("{version}", component.Version, StringComparison.OrdinalIgnoreCase);
        var configuredVersion = ParseConfiguredArtifactIdentity(current.Source)?.Version;
        if (string.IsNullOrWhiteSpace(configuredVersion))
        {
            configuredVersion = GetTemplateVersionSegment(component.RelativePathTemplate, current.Target);
        }

        var targetsMatch = string.Equals(
            NormalizePathForMatch(current.Target),
            NormalizePathForMatch(expectedTarget),
            StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(configuredVersion))
        {
            return new ComponentPackageEvaluation(
                "UPDATE",
                $"  UPDATE  {component.ComponentKey}: package target {current.Target} carries no version, source target {expectedTarget}.");
        }

        var comparison = CompareVersionText(component.Version, configuredVersion);
        if (comparison > 0)
        {
            return new ComponentPackageEvaluation(
                "UPDATE",
                $"  UPDATE  {component.ComponentKey}: package {configuredVersion}, source {component.Version}.");
        }

        if (comparison < 0)
        {
            return new ComponentPackageEvaluation(
                "DIFF",
                $"  DIFF    {component.ComponentKey}: package {configuredVersion}, source {component.Version}.");
        }

        if (!targetsMatch)
        {
            return new ComponentPackageEvaluation(
                "NORMALIZED",
                $"  NORMALIZED {component.ComponentKey}: package target {current.Target}, source target {expectedTarget} (same version {component.Version}).");
        }

        return new ComponentPackageEvaluation(
            "OK",
            $"  OK      {component.ComponentKey}: {expectedTarget}.");
    }

    private static string? GetTemplateVersionSegment(string relativePathTemplate, string target)
    {
        var templateSegments = NormalizePathForMatch(relativePathTemplate).Split('/');
        var targetSegments = NormalizePathForMatch(target).Split('/');
        for (var index = 0; index < templateSegments.Length; index++)
        {
            if (string.Equals(templateSegments[index], "{version}", StringComparison.OrdinalIgnoreCase))
            {
                return index < targetSegments.Length ? targetSegments[index] : null;
            }
        }

        return null;
    }

    internal static bool IsDeveloperUpdateStatus(string status)
        => status is "UPDATE" or "DIFF";

    internal static string CombineDeveloperSourceStatus(string packageStatus, string? installedStatus)
    {
        if (packageStatus == "DIFF" || installedStatus == "DIFF")
        {
            return "DIFF";
        }

        if (IsDeveloperUpdateStatus(packageStatus) || IsDeveloperUpdateStatus(installedStatus ?? string.Empty))
        {
            return "UPDATE";
        }

        // Path-only drift must stay visible in the combined row without ever
        // being promoted to an update.
        if (packageStatus == "NORMALIZED")
        {
            return "NORMALIZED";
        }

        return installedStatus is null ? packageStatus : "OK";
    }

    internal sealed record ComponentPackageEvaluation(string Status, string Line);

    internal static IReadOnlyList<ManifestComponent> ReadManifestComponents(
        JsonNode manifest,
        string sourceRoot,
        string repositoryKey)
    {
        if (GetJsonObjectProperty(manifest, "components") is not JsonArray items)
        {
            return [];
        }

        return items
            .OfType<JsonObject>()
            .Select(item => new ManifestComponent(
                sourceRoot,
                repositoryKey,
                GetJsonStringProperty(item, "componentKey"),
                GetJsonStringProperty(item, "moduleKey"),
                GetJsonStringProperty(item, "appKey"),
                GetJsonStringProperty(item, "packageType"),
                GetJsonStringProperty(item, "targetName"),
                GetJsonStringProperty(item, "version"),
                GetJsonStringProperty(item, "relativePathTemplate"),
                GetJsonStringProperty(item, "projectPath"),
                GetJsonStringProperty(item, "packageFileTemplate"),
                GetJsonStringProperty(item, "minModuleDefinitionVersion"),
                GetJsonStringProperty(item, "minWorkerHostVersion"),
                ReadManifestArtifactConfigurationFiles(item, sourceRoot)))
            .Where(static item => item.HasCompleteArtifactIdentity)
            .ToArray();
    }

    // Mirrors Get-ComponentArtifactConfigurationFiles in
    // scripts/deployment/package-hostagent-first.ps1: relativePath plus
    // sourcePath (or the older "path"), resolved against the source root.
    // Entries that name a missing file are reported at build time, not here.
    private static IReadOnlyList<ManifestArtifactConfigurationFile> ReadManifestArtifactConfigurationFiles(
        JsonObject component,
        string sourceRoot)
    {
        if (GetJsonObjectProperty(component, "artifactConfigurationFiles") is not JsonArray items)
        {
            return [];
        }

        var result = new List<ManifestArtifactConfigurationFile>();
        foreach (var entry in items.OfType<JsonObject>())
        {
            var relativePath = GetJsonStringProperty(entry, "relativePath");
            var sourcePath = GetJsonStringProperty(entry, "sourcePath");
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                sourcePath = GetJsonStringProperty(entry, "path");
            }

            if (string.IsNullOrWhiteSpace(relativePath) || string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            var resolved = Path.IsPathRooted(sourcePath)
                ? Path.GetFullPath(sourcePath)
                : Path.GetFullPath(Path.Join(sourceRoot, sourcePath));
            result.Add(new ManifestArtifactConfigurationFile(relativePath.Trim(), resolved));
        }

        return result;
    }

    // The selective build used to hand the writer an empty list, so an
    // artifact built by the Bootstrapper refresh carried no configuration
    // files even when the manifest declared them; only the script-built
    // packages did. HostAgent then kept whatever appsettings.json the slot
    // already had, and a packaged change (for example the SecurityHeaders and
    // NLog sections added to Portal, Auth and Content on 2026-09-21) never
    // reached a refresh-deployed host.
    internal static IReadOnlyList<ArtifactPackageConfigurationFile> ReadArtifactConfigurationFilesForBuild(
        ManifestComponent component)
    {
        var declared = component.ArtifactConfigurationFiles;
        if (declared is null || declared.Count == 0)
        {
            return [];
        }

        var result = new List<ArtifactPackageConfigurationFile>(declared.Count);
        foreach (var file in declared)
        {
            if (!File.Exists(file.SourcePath))
            {
                throw new FileNotFoundException(
                    $"Component '{component.ComponentKey}' declares artifact configuration file '{file.RelativePath}' but its source was not found: {file.SourcePath}",
                    file.SourcePath);
            }

            result.Add(new ArtifactPackageConfigurationFile(
                file.RelativePath,
                File.ReadAllText(file.SourcePath, new UTF8Encoding(false))));
        }

        return result;
    }

    // Manifest configuration files live outside the project closure (Packaging/),
    // so the per-component source stamp would not see a change in them. Hash
    // their content into the stamp; a missing file hashes as "missing" so the
    // build is attempted and fails loudly there instead of being skipped.
    internal static string GetArtifactConfigurationFilesStamp(ManifestComponent component)
    {
        var declared = component.ArtifactConfigurationFiles;
        if (declared is null || declared.Count == 0)
        {
            return "config:none";
        }

        var parts = new List<string>(declared.Count);
        foreach (var file in declared.OrderBy(static f => f.RelativePath, StringComparer.Ordinal))
        {
            var contentHash = File.Exists(file.SourcePath)
                ? GetManifestTextSha256Hex(File.ReadAllText(file.SourcePath, new UTF8Encoding(false)))
                : "missing";
            parts.Add(file.RelativePath + "=" + contentHash);
        }

        return "config:" + string.Join(';', parts);
    }

    private static string GetManifestTextSha256Hex(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal sealed record ManifestComponent(
        string SourceRoot,
        string RepositoryKey,
        string ComponentKey,
        string ModuleKey,
        string AppKey,
        string PackageType,
        string TargetName,
        string Version,
        string RelativePathTemplate,
        string ProjectPath,
        string PackageFileTemplate,
        string MinModuleDefinitionVersion,
        string MinWorkerHostVersion,
        IReadOnlyList<ManifestArtifactConfigurationFile>? ArtifactConfigurationFiles = null)
    {
        public bool HasCompleteArtifactIdentity
            => !string.IsNullOrWhiteSpace(ComponentKey)
                && !string.IsNullOrWhiteSpace(ModuleKey)
                && !string.IsNullOrWhiteSpace(AppKey)
                && !string.IsNullOrWhiteSpace(PackageType)
                && !string.IsNullOrWhiteSpace(TargetName)
                && !string.IsNullOrWhiteSpace(Version)
                && !string.IsNullOrWhiteSpace(RelativePathTemplate);
    }

    // A manifest-declared artifact configuration file (omp-components.json
    // artifactConfigurationFiles[]): the runtime configuration that must travel
    // in the artifact's configuration-files section, never in the payload.
    internal sealed record ManifestArtifactConfigurationFile(string RelativePath, string SourcePath);

    private sealed record ManifestPortableObject(
        string SourceRoot,
        string RepositoryKey,
        string SourcePath,
        string DestinationName,
        string? Version);

    internal sealed record ArtifactPackageIdentity(
        string ModuleKey,
        string AppKey,
        string PackageType,
        string TargetName,
        string Version);

    private sealed record PackageArchivePruneCandidate(
        string Kind,
        string GroupKey,
        string Version,
        string Path,
        string DisplayName);

    private sealed record PackageArchivePrunePlan(
        IReadOnlyList<PackageArchivePruneCandidate> DeleteCandidates,
        IReadOnlyList<PackageArchivePruneCandidate> ProtectedCandidates,
        int LatestKeptCount,
        int WarningCount,
        IReadOnlyList<string> Lines)
    {
        public bool HasWarnings => WarningCount > 0;
    }

    private sealed record PackageArchivePruneResult(
        bool HasWarnings,
        IReadOnlyList<string> Lines);

    private sealed record UniversalPackageArchiveImportResult(
        bool HasWarnings,
        IReadOnlyList<string> Lines);
}
