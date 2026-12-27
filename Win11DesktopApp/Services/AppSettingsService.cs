using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Win11DesktopApp.Models;
using Win11DesktopApp.Telegram;

namespace Win11DesktopApp.Services
{
    public class AppSettingsService
    {
        private const string SettingsFileName = "settings.json";
        private const string BackupFileName = "settings.json.bak";
        private static readonly Lazy<string> _currentAppVersion = new(ResolveCurrentAppVersion);
        public static string CurrentAppVersion => _currentAppVersion.Value;
        public static string? PendingUpdateFrom { get; set; }
        private readonly bool _suppressStartupNotifications;
        private string _settingsPath;
        private string _backupPath;
        private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        private readonly SemaphoreSlim _saveLock = new(1, 1);
        private Timer? _debounceTimer;
        private string? _liveUiWorkspacePath;
        private bool _suspendPersist;
        private bool _workspaceHandoffInProgress;
        private bool _workspaceHandoffPersisted;

        public class ReportColumnSetting
        {
            public string Key { get; set; } = string.Empty;
            public bool IsVisible { get; set; } = true;
            public int DisplayIndex { get; set; }
            public double Width { get; set; } = 120;
        }

        public class UserAccessScopeSetting
        {
            public string Mode { get; set; } = "AllData";
            public List<string> AgencyNames { get; set; } = new();
            public List<string> EmployerCompanyIds { get; set; } = new();
        }

        public class ModulePermissionSetting
        {
            public string ModuleKey { get; set; } = string.Empty;
            public string AccessLevel { get; set; } = "None";
        }

        public class EmployerPermissionSetting
        {
            public string EmployerCompanyId { get; set; } = string.Empty;
            public string AccessLevel { get; set; } = "None";
        }

        public class WorkspaceSetting
        {
            public string Path { get; set; } = string.Empty;
            public string WorkspaceId { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public DateTime? LastOpenedAtUtc { get; set; }
        }

        public class WorkspaceUiSettings
        {
            public string SalaryDisplayCurrency { get; set; } = "CZK";
            public bool ShowStatPaid { get; set; }
            public bool ShowStatRemaining { get; set; }
            public bool ShowStatAdvances { get; set; }
            public bool ShowStatCustomAdd { get; set; }
            public bool ShowStatCustomSub { get; set; }
            public bool SalaryNameOrderLastFirst { get; set; }
            public bool SalaryHoursCustomPrecision { get; set; }
            public double SalarySidebarTopRatio { get; set; } = 2.0;
            public double SalarySidebarWidth { get; set; } = 230.0;
            public List<double> SalaryColumnWidths { get; set; } = new();
            public Dictionary<string, double> SalaryColumnWidthByKey { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public List<ReportColumnSetting> EmployeeReportColumns { get; set; } = new();

            public static WorkspaceUiSettings FromActive(AppSettings settings)
            {
                return new WorkspaceUiSettings
                {
                    SalaryDisplayCurrency = string.IsNullOrWhiteSpace(settings.SalaryDisplayCurrency)
                        ? "CZK"
                        : settings.SalaryDisplayCurrency,
                    ShowStatPaid = settings.ShowStatPaid,
                    ShowStatRemaining = settings.ShowStatRemaining,
                    ShowStatAdvances = settings.ShowStatAdvances,
                    ShowStatCustomAdd = settings.ShowStatCustomAdd,
                    ShowStatCustomSub = settings.ShowStatCustomSub,
                    SalaryNameOrderLastFirst = settings.SalaryNameOrderLastFirst,
                    SalaryHoursCustomPrecision = settings.SalaryHoursCustomPrecision,
                    SalarySidebarTopRatio = settings.SalarySidebarTopRatio,
                    SalarySidebarWidth = settings.SalarySidebarWidth,
                    SalaryColumnWidths = settings.SalaryColumnWidths?.ToList() ?? new List<double>(),
                    SalaryColumnWidthByKey = new Dictionary<string, double>(
                        settings.SalaryColumnWidthByKey ?? new Dictionary<string, double>(),
                        StringComparer.OrdinalIgnoreCase),
                    EmployeeReportColumns = CloneReportColumns(settings.EmployeeReportColumns)
                };
            }

            public static WorkspaceUiSettings CreateDefaults() => new();

            public bool HasSalaryColumnLayout =>
                (SalaryColumnWidthByKey != null && SalaryColumnWidthByKey.Count > 0)
                || (SalaryColumnWidths != null && SalaryColumnWidths.Count > 0);

            public void ApplyTo(AppSettings settings)
            {
                settings.SalaryDisplayCurrency = string.IsNullOrWhiteSpace(SalaryDisplayCurrency)
                    ? "CZK"
                    : SalaryDisplayCurrency;
                settings.ShowStatPaid = ShowStatPaid;
                settings.ShowStatRemaining = ShowStatRemaining;
                settings.ShowStatAdvances = ShowStatAdvances;
                settings.ShowStatCustomAdd = ShowStatCustomAdd;
                settings.ShowStatCustomSub = ShowStatCustomSub;
                settings.SalaryNameOrderLastFirst = SalaryNameOrderLastFirst;
                settings.SalaryHoursCustomPrecision = SalaryHoursCustomPrecision;
                settings.SalarySidebarTopRatio = SalarySidebarTopRatio;
                settings.SalarySidebarWidth = SalarySidebarWidth;
                settings.SalaryColumnWidths = SalaryColumnWidths?.ToList() ?? new List<double>();
                settings.SalaryColumnWidthByKey = new Dictionary<string, double>(
                    SalaryColumnWidthByKey ?? new Dictionary<string, double>(),
                    StringComparer.OrdinalIgnoreCase);
                settings.EmployeeReportColumns = CloneReportColumns(EmployeeReportColumns);
            }

            private static List<ReportColumnSetting> CloneReportColumns(List<ReportColumnSetting>? source) =>
                source?.Select(column => new ReportColumnSetting
                {
                    Key = column.Key,
                    IsVisible = column.IsVisible,
                    DisplayIndex = column.DisplayIndex,
                    Width = column.Width
                }).ToList() ?? new List<ReportColumnSetting>();
        }

        public class BusinessUserSetting
        {
            public string UserId { get; set; } = string.Empty;
            public string Login { get; set; } = string.Empty;
            public string FirstName { get; set; } = string.Empty;
            public string LastName { get; set; } = string.Empty;
            public string RoleKey { get; set; } = "manager";
            public bool IsActive { get; set; } = true;
            public string PasswordHash { get; set; } = string.Empty;
            public string PasswordSalt { get; set; } = string.Empty;
            public bool MustChangePassword { get; set; } = true;
            public DateTime? CreatedAtUtc { get; set; }
            public DateTime? LastLoginAtUtc { get; set; }
            public UserAccessScopeSetting AccessScope { get; set; } = new();
            public List<ModulePermissionSetting> ModulePermissions { get; set; } = new();
            public List<EmployerPermissionSetting> EmployerPermissions { get; set; } = new();
        }

        public class AppSettings
        {
            public string RootFolderPath { get; set; } = string.Empty;
            public string LanguageCode { get; set; } = "uk";
            public string ThemeName { get; set; } = "Light";
            public string AccentColor { get; set; } = string.Empty;
            public List<string> HiddenTags { get; set; } = new List<string>();
            public List<string> HiddenCompanyIds { get; set; } = new List<string>();
            public string SelectedCompanyId { get; set; } = string.Empty;
            public string CompanySortMode { get; set; } = "Default";
            public string AppVersion { get; set; } = CurrentAppVersion;
            public string EmployeeSortField { get; set; } = "Name";
            public bool EmployeeSortAscending { get; set; } = true;
            public string EmployeeViewMode { get; set; } = "List";
            public string ProblemsViewMode { get; set; } = "One";
            public double EmployeeZoomLevel { get; set; } = 1.0;
            public int EmployeeTileSizeStep { get; set; } = 4;
            public Dictionary<string, double> EmployeeTableColumnWidths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public string ArchiveSortField { get; set; } = "EndDate";
            public bool ArchiveSortAscending { get; set; } = false;
            public string ArchiveViewMode { get; set; } = "List";
            public double ArchiveZoomLevel { get; set; } = 1.0;
            public int ArchiveTileSizeStep { get; set; } = 4;
            public double CandidateZoomLevel { get; set; } = 1.0;
            public string CandidateViewMode { get; set; } = "List";
            public double SalarySidebarTopRatio { get; set; } = 2.0;
            public double SalarySidebarWidth { get; set; } = 230.0;
            public double EmployeeDetailsPanelWidth { get; set; } = 1120.0;
            public double EmployeeDetailsPanelHeight { get; set; } = 760.0;
            public double EmployeeDetailsSidebarWidth { get; set; } = 292.0;
            public int EmployeeDetailsLastTabIndex { get; set; } = 0;
            public double PdfEditorSidebarWidth { get; set; } = 360.0;
            public double PdfEditorFieldsPanelHeight { get; set; } = 260.0;
            public double PdfEditorAiPanelHeight { get; set; } = 280.0;
            public bool PdfEditorAiPanelOpen { get; set; } = false;
            public bool ShowStatPaid { get; set; } = false;
            public bool ShowStatRemaining { get; set; } = false;
            public bool ShowStatAdvances { get; set; } = false;
            public bool ShowStatCustomAdd { get; set; } = false;
            public bool ShowStatCustomSub { get; set; } = false;
            public bool SalaryNameOrderLastFirst { get; set; } = false;
            public bool SalaryHoursCustomPrecision { get; set; } = false;
            public string SalaryDisplayCurrency { get; set; } = "CZK";
            public string InterfaceSize { get; set; } = "Medium";
            public string TextSize { get; set; } = "Medium";
            public string DocumentLanguage { get; set; } = "";
            public List<double> SalaryColumnWidths { get; set; } = new List<double>();
            public Dictionary<string, double> SalaryColumnWidthByKey { get; set; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            public List<ReportColumnSetting> EmployeeReportColumns { get; set; } = new List<ReportColumnSetting>();
            public string ReportDateFrom { get; set; } = "";
            public string ReportDateTo { get; set; } = "";
            public string GeminiApiKey { get; set; } = "";
            public string GeminiModel { get; set; } = "gemini-2.5-flash";
            public bool AdminReadOnlyMode { get; set; } = false;
            public bool AdminDisableAI { get; set; } = false;
            public bool AdminDisableExports { get; set; } = false;
            public bool AdminMaintenanceMode { get; set; } = false;
            public bool AdminHideTemplates { get; set; } = false;
            public bool AdminHideFinance { get; set; } = false;
            public bool AdminForceUpdate { get; set; } = false;
            public string AdminMessage { get; set; } = "";
            public string AdminUpdateChannel { get; set; } = "stable";
            public string AdminMinimumSupportedVersion { get; set; } = "";
            public string AdminRecommendedVersion { get; set; } = "";
            public string RemotePolicyVersion { get; set; } = "";
            public double WindowLeft { get; set; } = -1;
            public double WindowTop { get; set; } = -1;
            public double WindowWidth { get; set; } = -1;
            public double WindowHeight { get; set; } = -1;
            public bool WindowMaximized { get; set; } = false;
            public double ExportFirmSelectWindowWidth { get; set; } = -1;
            public double ExportFirmSelectWindowHeight { get; set; } = -1;
            public bool SalaryExportHideZeroPayout { get; set; } = false;
            public bool PaySignHideZeroPayout { get; set; } = true;
            public List<string> SalaryExportHiddenColumns { get; set; } = new();
            public int SalaryExportFontStep { get; set; } = 1;
            public string SalaryExportStyle { get; set; } = SalaryExportStyles.ClassicKey;
            public List<string> MenuCardOrder { get; set; } = new List<string>();
            public string DashSlot0 { get; set; } = "expiring";
            public string DashSlot1 { get; set; } = "companies";
            public string DashSlot2 { get; set; } = "salary";
            public string DashSlot3 { get; set; } = "charts";
            public double DashLeftBottomRatio { get; set; } = 0.42;
            public double DashColumnRatio { get; set; } = 1.0;
            public double DashRowRatio { get; set; } = 0.4;
            public int DashMovementMonthCount { get; set; } = 1;
            public List<string> DashSalaryChartsOrder { get; set; } = new();
            public int ScanDefaultDpi { get; set; } = 300;
            public int ScanDefaultColorMode { get; set; } = 0;
            public int ScanDefaultSource { get; set; } = 0;
            public string ScanDefaultDeviceId { get; set; } = string.Empty;
            public bool RememberProfileLogin { get; set; } = false;
            public string EncryptedProfileSessionToken { get; set; } = string.Empty;
            public int ProfileSessionVersion { get; set; } = 0;
            public string ProfileClientId { get; set; } = string.Empty;
            public string CachedAccessClientId { get; set; } = string.Empty;
            public string CachedAccessExpiresAtUtc { get; set; } = string.Empty;
            public string CachedAccessLastCheckedAtUtc { get; set; } = string.Empty;
            public bool CachedAccessIsBlocked { get; set; } = false;
            public string CachedAccessSource { get; set; } = string.Empty;
            public string CachedAccessPlan { get; set; } = string.Empty;
            public string LegacyLicenseMigratedAtUtc { get; set; } = string.Empty;
            public string CachedMachineId { get; set; } = string.Empty;
            public bool WebPanelEnabled { get; set; } = false;
            public int WebPanelPort { get; set; } = 47831;
            public string WebPanelBindAddress { get; set; } = "127.0.0.1";
            public bool WebPanelPreventSleep { get; set; } = true;
            public bool ExperimentalMultiUser { get; set; } = false;
            public bool PendingMemberRoleSelection { get; set; } = false;
            public bool PermissionSoftMode { get; set; } = true;
            public bool UseApiV2ForWebPanel { get; set; } = false;
            public bool UsePostgresNotify { get; set; } = false;
            public bool MultiUserHardEnforcement { get; set; } = false;
            public List<WorkspaceSetting> Workspaces { get; set; } = new();
            public string PendingWorkspacePath { get; set; } = string.Empty;
            /// <summary>The folder whose view settings are the active ones in this file.</summary>
            public string ActiveUiPath { get; set; } = string.Empty;
            public Dictionary<string, WorkspaceUiSettings> WorkspaceUiById { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public List<BusinessUserSetting> BusinessUsers { get; set; } = new();
            public string CurrentBusinessUserId { get; set; } = string.Empty;
            public bool RememberBusinessUserLogin { get; set; } = false;
            public string RememberedBusinessUserId { get; set; } = string.Empty;
            public string EncryptedBusinessUserSessionToken { get; set; } = string.Empty;
            public string DatabaseStorageMode { get; set; } = "Sqlite";
            public string PostgresConnectionString { get; set; } = string.Empty;
            public string PostgresHost { get; set; } = "localhost";
            public int PostgresPort { get; set; } = 5432;
            public string PostgresDatabase { get; set; } = "agency_db";
            public string PostgresUsername { get; set; } = "postgres";
            public string EncryptedPostgresPassword { get; set; } = string.Empty;
            public string PostgresMigrationCompletedAtUtc { get; set; } = string.Empty;
            public string PostgresEnabledAtUtc { get; set; } = string.Empty;
            public TelegramBotSettings Telegram { get; set; } = new TelegramBotSettings();

            /// <summary>Work with the agency server instead of a folder. Applied at the next start.</summary>
            public bool UseServer { get; set; } = false;
            /// <summary>The address in the home network, or the only one.</summary>
            public string ServerAddress { get; set; } = string.Empty;
            /// <summary>The same server over the internet.</summary>
            public string ServerOutsideAddress { get; set; } = string.Empty;
            public ServerWay ServerWay { get; set; } = ServerWay.Auto;
            public string ServerLogin { get; set; } = string.Empty;
            /// <summary>Kept only when the user asks for it. Only this Windows user on this PC can decrypt it.</summary>
            public string EncryptedServerPassword { get; set; } = string.Empty;
            /// <summary>The folder of the server this PC works with. The name finds it when it was cleared and has a new number.</summary>
            public string ServerFolderId { get; set; } = string.Empty;
            public string ServerFolderName { get; set; } = string.Empty;
            /// <summary>The folder that was open before the server; the program returns to it.</summary>
            public string FolderBeforeServer { get; set; } = string.Empty;
            /// <summary>The folder of this PC the user has linked with a folder of the server, by the number of the latter.</summary>
            public Dictionary<string, string> LinkedFolders { get; set; } = new();
            /// <summary>All saved sign-ins. The open one is also in the fields above; use <see cref="Services.ServerAccounts"/>.</summary>
            public List<ServerAccount> ServerAccounts { get; set; } = new();
            public string ServerAccountId { get; set; } = string.Empty;
        }

        /// <summary>True when this run works with the server. The folder path is empty until the sign-in, then it is the path of the server.</summary>
        public bool IsServerMode { get; private set; }

        public AppSettings Settings { get; private set; } = new AppSettings();
        public bool WasRecoveredFromBackupOnLoad { get; private set; }
        public bool WasResetToDefaultsOnLoad { get; private set; }

        public AppSettingsService(bool suppressStartupNotifications = false)
            : this(GetDefaultSettingsDirectory(), suppressStartupNotifications)
        {
        }

        internal AppSettingsService(string settingsDirectory, bool suppressStartupNotifications)
        {
            _suppressStartupNotifications = suppressStartupNotifications;
            Directory.CreateDirectory(settingsDirectory);
            _settingsPath = Path.Combine(settingsDirectory, SettingsFileName);
            _backupPath = Path.Combine(settingsDirectory, BackupFileName);
            LoadSettings();
        }

        private static string GetDefaultSettingsDirectory()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "AgencyContractor");
        }

        private static string ResolveCurrentAppVersion()
        {
            try
            {
                var assembly = typeof(AppSettingsService).Assembly;
                var assemblyVersion = assembly.GetName().Version;
                if (assemblyVersion != null)
                {
                    return assemblyVersion.Build >= 0
                        ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}"
                        : $"{assemblyVersion.Major}.{assemblyVersion.Minor}";
                }

                var fileVersion = FileVersionInfo.GetVersionInfo(assembly.Location).FileVersion;
                if (!string.IsNullOrWhiteSpace(fileVersion))
                    return fileVersion;
            }
            catch
            {
            }

            return "0.0.0";
        }

        private void LoadSettings()
        {
            _suspendPersist = true;
            var persistAfterLoad = false;
            try
            {
                persistAfterLoad = LoadSettingsCore();
                EnsureWorkspaceUiStore();
                _liveUiWorkspacePath = CurrentUiPath;
                // After a switch between two folders of the server the active ones are still of the folder before.
                var isOfAnother = ServerWorkspace.IsServerPath(Settings.ActiveUiPath) && !PathsEqual(Settings.ActiveUiPath, _liveUiWorkspacePath);
                if (string.IsNullOrWhiteSpace(Settings.PendingWorkspacePath) && !isOfAnother)
                    CaptureActiveUiIntoStore();
                if (ApplyPendingWorkspace())
                    persistAfterLoad = true;
                if (ApplyDataSource())
                    persistAfterLoad = true;
                if (ForgetOldPostgres(Settings, IsServerMode ? Settings.FolderBeforeServer : Settings.RootFolderPath))
                    persistAfterLoad = true;
                if (SeedWorkspaceListFromCurrentRoot())
                    persistAfterLoad = true;
                RestoreActiveUiFromStore();
                _liveUiWorkspacePath = CurrentUiPath;
            }
            finally
            {
                _suspendPersist = false;
            }

            if (persistAfterLoad)
                PersistSettingsNow();
        }

        private bool LoadSettingsCore()
        {
            var shouldPersist = false;

            if (File.Exists(_settingsPath))
            {
                try
                {
                    Settings = SafeFileService.ReadJsonOrDefault(_settingsPath, new AppSettings(), _jsonOptions, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    LoggingService.LogError("AppSettingsService.LoadSettings", ex);
                    BackupUnreadableFile(_settingsPath, "settings");
                    if (TryRestoreFromBackup())
                        return true;

                    Settings = new AppSettings();
                    WasResetToDefaultsOnLoad = true;
                    shouldPersist = true;
                    NotifyStartupWarning(Res("MsgSettingsResetToDefaults"));
                }
            }
            else
            {
                if (TryRestoreFromBackup())
                    return true;

                Settings = new AppSettings();
                shouldPersist = true;
            }

            if (Settings.AppVersion != CurrentAppVersion)
            {
                PendingUpdateFrom = Settings.AppVersion;
                Settings.AppVersion = CurrentAppVersion;
                shouldPersist = true;
            }

            return shouldPersist;
        }

        private bool ApplyPendingWorkspace()
        {
            Settings.Workspaces ??= new List<WorkspaceSetting>();
            var pending = Settings.PendingWorkspacePath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(pending))
                return false;

            if (Directory.Exists(pending))
            {
                Settings.UseServer = false; // a chosen folder disconnects the server
                Settings.RootFolderPath = pending;
                Settings.PendingWorkspacePath = string.Empty;
                TouchWorkspaceLastOpened(pending);
                LoggingService.LogInfo("AppSettingsService.ApplyPendingWorkspace",
                    $"Switched active workspace to '{pending}'.");
                return true;
            }

            LoggingService.LogWarning("AppSettingsService.ApplyPendingWorkspace",
                $"Pending workspace folder is missing, keeping current root. Path: '{pending}'");
            Settings.PendingWorkspacePath = string.Empty;
            return true;
        }

        private bool ApplyDataSource()
        {
            IsServerMode = Settings.UseServer;
            var root = Settings.RootFolderPath;
            var hasFolder = !string.IsNullOrWhiteSpace(root) && !ServerWorkspace.IsServerPath(root);
            if (IsServerMode)
            {
                if (hasFolder)
                    Settings.FolderBeforeServer = root;
                Settings.RootFolderPath = string.Empty;
                return !string.IsNullOrWhiteSpace(root);
            }

            if (!hasFolder)
                Settings.RootFolderPath = Settings.FolderBeforeServer;
            var changed = !string.IsNullOrWhiteSpace(Settings.FolderBeforeServer) || (!hasFolder && !string.IsNullOrWhiteSpace(root));
            Settings.FolderBeforeServer = string.Empty;
            return changed;
        }

        /// <summary>
        /// Removes the address and the password of the old PostgreSQL, unless this PC still works with it and its data
        /// was not brought into the folder yet.
        /// </summary>
        internal static bool ForgetOldPostgres(AppSettings settings, string? folder)
        {
            if (AppDataStorageFactory.IsOldPostgresEnabled(settings) && !PostgresToSqliteBackupService.IsMovedToFolder(folder))
                return false;

            var none = new AppSettings();
            var changed = settings.DatabaseStorageMode != none.DatabaseStorageMode
                || settings.PostgresHost != none.PostgresHost
                || settings.PostgresConnectionString.Length + settings.EncryptedPostgresPassword.Length
                    + settings.PostgresMigrationCompletedAtUtc.Length + settings.PostgresEnabledAtUtc.Length > 0;
            settings.DatabaseStorageMode = none.DatabaseStorageMode;
            settings.PostgresConnectionString = none.PostgresConnectionString;
            settings.PostgresHost = none.PostgresHost;
            settings.PostgresPort = none.PostgresPort;
            settings.PostgresDatabase = none.PostgresDatabase;
            settings.PostgresUsername = none.PostgresUsername;
            settings.EncryptedPostgresPassword = none.EncryptedPostgresPassword;
            settings.PostgresMigrationCompletedAtUtc = none.PostgresMigrationCompletedAtUtc;
            settings.PostgresEnabledAtUtc = none.PostgresEnabledAtUtc;
            return changed;
        }

        /// <summary>After the sign-in: the whole program works with the server through this path.</summary>
        internal void UseServerFolder(string serverRoot, string id, string name)
        {
            if (!string.Equals(Settings.ServerFolderId, id, StringComparison.OrdinalIgnoreCase)) // another one than the last time
            {
                CaptureActiveUiIntoStore();
                Settings.ServerFolderId = id;
                RestoreActiveUiFromStore();
                _liveUiWorkspacePath = CurrentUiPath;
            }
            Settings.RootFolderPath = serverRoot;
            Settings.ServerFolderName = name;
        }

        /// <summary>The same folder under a new number: everything looks as before.</summary>
        internal void MoveToServerFolder(string newId)
        {
            Settings.WorkspaceUiById[ServerWorkspace.PathOfFolder(newId)] = WorkspaceUiSettings.FromActive(Settings);
            Settings.ServerFolderId = newId;
        }

        /// <summary>The view settings of any folder of this PC; null when it was never open.</summary>
        internal WorkspaceUiSettings? UiOf(string folder) =>
            PathsEqual(folder, CurrentUiPath) ? WorkspaceUiSettings.FromActive(Settings) : FindStoredWorkspaceUi(GetWorkspaceUiKeys(folder));

        /// <summary>For a folder that has just been made from the server and was never open.</summary>
        internal void StartUiOf(string folder, string currency, bool exactHours)
        {
            if (UiOf(folder) == null)
                Settings.WorkspaceUiById[NormalizeWorkspacePath(folder)] = new WorkspaceUiSettings { SalaryDisplayCurrency = currency, SalaryHoursCustomPrecision = exactHours };
        }

        /// <summary>
        /// This run works with the folder, without a restart, because nothing was opened yet. The next start asks
        /// again; the settings disconnect the server for good.
        /// </summary>
        internal void LeaveServerAtStartup()
        {
            CaptureActiveUiIntoStore();
            Settings.UseServer = false;
            ApplyDataSource();
            Settings.UseServer = true;
            RestoreActiveUiFromStore();
            _liveUiWorkspacePath = CurrentUiPath;
            SaveSettings();
        }

        // The view settings of a server folder are kept under its number, whatever it is called.
        private string CurrentUiPath =>
            IsServerMode || ServerWorkspace.IsServerPath(Settings.RootFolderPath)
                ? ServerWorkspace.PathOfFolder(Settings.ServerFolderId ?? string.Empty)
                : Settings.RootFolderPath;

        private bool SeedWorkspaceListFromCurrentRoot()
        {
            Settings.Workspaces ??= new List<WorkspaceSetting>();
            if (Settings.Workspaces.Count > 0)
                return false;

            var current = Settings.RootFolderPath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(current))
                return false;

            Settings.Workspaces.Add(new WorkspaceSetting
            {
                Path = current,
                DisplayName = SafeWorkspaceDisplayName(current),
                LastOpenedAtUtc = DateTime.UtcNow
            });
            return true;
        }

        private void TouchWorkspaceLastOpened(string folderPath)
        {
            Settings.Workspaces ??= new List<WorkspaceSetting>();
            var match = Settings.Workspaces.FirstOrDefault(item =>
                PathsEqual(item.Path, folderPath));
            if (match == null)
            {
                Settings.Workspaces.Add(new WorkspaceSetting
                {
                    Path = folderPath,
                    DisplayName = SafeWorkspaceDisplayName(folderPath),
                    LastOpenedAtUtc = DateTime.UtcNow
                });
                return;
            }

            match.LastOpenedAtUtc = DateTime.UtcNow;
            match.DisplayName = SafeWorkspaceDisplayName(folderPath);
        }

        internal static string SafeWorkspaceDisplayName(string folderPath)
        {
            try
            {
                var name = new DirectoryInfo(folderPath.TrimEnd('\\', '/')).Name;
                return string.IsNullOrWhiteSpace(name) ? folderPath : name;
            }
            catch
            {
                return folderPath;
            }
        }

        internal static bool PathsEqual(string? left, string? right)
        {
            return string.Equals(NormalizeWorkspacePath(left), NormalizeWorkspacePath(right), StringComparison.OrdinalIgnoreCase);
        }

        internal static string NormalizeWorkspacePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            try
            {
                var full = Path.GetFullPath(path.Trim());
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd('\\', '/');
            }
        }

        private void EnsureWorkspaceUiStore()
        {
            var current = Settings.WorkspaceUiById;
            if (current == null || !ReferenceEquals(current.Comparer, StringComparer.OrdinalIgnoreCase))
            {
                Settings.WorkspaceUiById = current == null
                    ? new Dictionary<string, WorkspaceUiSettings>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, WorkspaceUiSettings>(current, StringComparer.OrdinalIgnoreCase);
            }
        }

        public void BeginWorkspaceHandoff()
        {
            EnsureWorkspaceUiStore();
            CaptureActiveUiIntoStore();
            _workspaceHandoffInProgress = true;
            _workspaceHandoffPersisted = false;
        }

        private void CaptureActiveUiIntoStore()
        {
            var folder = string.IsNullOrWhiteSpace(_liveUiWorkspacePath)
                ? Settings.RootFolderPath
                : _liveUiWorkspacePath;
            var keys = GetWorkspaceUiKeys(folder);
            if (keys.Count == 0)
                return;

            var snapshot = WorkspaceUiSettings.FromActive(Settings);
            foreach (var key in keys)
                Settings.WorkspaceUiById[key] = snapshot;
        }

        private void RestoreActiveUiFromStore()
        {
            // The first time on the server everything looks as it did with the folder.
            var stored = FindStoredWorkspaceUi(GetWorkspaceUiKeys(CurrentUiPath))
                ?? (IsServerMode ? FindStoredWorkspaceUi(GetWorkspaceUiKeys(ServerWorkspace.BasePath)) // when the server had only one folder
                    ?? FindStoredWorkspaceUi(GetWorkspaceUiKeys(Settings.FolderBeforeServer)) : null);

            var keepColumns = SalaryColumnWidthLayout.ResolveStore(
                Settings.SalaryColumnWidthByKey,
                Settings.SalaryColumnWidths);
            var keepLegacy = Settings.SalaryColumnWidths?.ToList() ?? new List<double>();

            (stored ?? WorkspaceUiSettings.CreateDefaults()).ApplyTo(Settings);

            if (!HasSalaryColumnLayout(Settings) && keepColumns.Count > 0)
            {
                Settings.SalaryColumnWidthByKey = keepColumns;
                Settings.SalaryColumnWidths = keepLegacy;
            }
        }

        private WorkspaceUiSettings? FindStoredWorkspaceUi(IReadOnlyList<string> keys)
        {
            WorkspaceUiSettings? best = null;
            var bestScore = -1;
            foreach (var key in keys)
            {
                if (!Settings.WorkspaceUiById.TryGetValue(key, out var stored) || stored == null)
                    continue;

                var score = stored.HasSalaryColumnLayout ? 1 : 0;
                score += stored.SalaryColumnWidthByKey?.Count ?? 0;
                if (best != null && score <= bestScore)
                    continue;

                best = stored;
                bestScore = score;
            }

            return best;
        }

        private static bool HasSalaryColumnLayout(AppSettings settings) =>
            (settings.SalaryColumnWidthByKey != null && settings.SalaryColumnWidthByKey.Count > 0)
            || (settings.SalaryColumnWidths != null && settings.SalaryColumnWidths.Count > 0);

        private List<string> GetWorkspaceUiKeys(string? folderPath)
        {
            var keys = new List<string>();
            var normalized = NormalizeWorkspacePath(folderPath);
            if (string.IsNullOrWhiteSpace(normalized))
                return keys;

            Settings.Workspaces ??= new List<WorkspaceSetting>();
            var match = Settings.Workspaces.FirstOrDefault(item => PathsEqual(item.Path, normalized));
            // A copy of a workspace has the same number: each of the two then keeps its own settings under its place.
            if (!string.IsNullOrWhiteSpace(match?.WorkspaceId) && !Settings.Workspaces.Any(other => other != match
                    && string.Equals(other.WorkspaceId?.Trim(), match.WorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase)))
                keys.Add(match.WorkspaceId.Trim());
            keys.Add(normalized);
            return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private bool TryRestoreFromBackup()
        {
            try
            {
                if (!File.Exists(_backupPath)) return false;
                Settings = SafeFileService.ReadJsonOrDefault(_backupPath, new AppSettings(), _jsonOptions, Encoding.UTF8);
                WasRecoveredFromBackupOnLoad = true;
                LoggingService.LogInfo("AppSettingsService", "Restored settings from backup");
                NotifyStartupWarning(Res("MsgSettingsRecoveredFromBackup"));
                return true;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AppSettingsService.TryRestoreFromBackup", ex.Message);
                BackupUnreadableFile(_backupPath, "settings-backup");
                return false;
            }
        }

        private static void BackupUnreadableFile(string path, string label)
        {
            try
            {
                if (!File.Exists(path))
                    return;

                var directory = Path.GetDirectoryName(path);
                var fileName = Path.GetFileName(path);
                var quarantineName = $"{fileName}.corrupt.{DateTime.Now:yyyyMMdd_HHmmss}";
                var quarantinePath = string.IsNullOrWhiteSpace(directory)
                    ? quarantineName
                    : Path.Combine(directory, quarantineName);
                SafeFileService.MoveFile(path, quarantinePath);
                LoggingService.LogWarning("AppSettingsService.BackupUnreadableFile",
                    $"Moved unreadable {label} file to {quarantinePath}");
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AppSettingsService.BackupUnreadableFile", ex.Message);
            }
        }

        private static string Res(string key) =>
            Application.Current?.TryFindResource(key) as string ?? key;

        private void NotifyStartupWarning(string message)
        {
            if (_suppressStartupNotifications)
                return;

            NotifyWarning(message);
        }

        private static void NotifyWarning(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            Application.Current?.Dispatcher?.BeginInvoke(() =>
            {
                if (Application.Current?.MainWindow?.IsVisible == true)
                {
                    ToastService.Instance.Warning(message);
                    return;
                }

                AppMessageBox.Show(message, Res("TitleWarning"), MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        }

        private static double SafeDouble(double value, double fallback = -1)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return fallback;
            return value;
        }

        private void SanitizeSettings()
        {
            Settings.Workspaces ??= new List<WorkspaceSetting>();
            EnsureWorkspaceUiStore();
            Settings.Telegram ??= new TelegramBotSettings();
            Settings.Telegram.AuthorizedUsers ??= new List<TelegramAuthorizedUser>();
            Settings.Telegram.BotUsername ??= string.Empty;
            Settings.Telegram.EncryptedBotToken ??= string.Empty;
            Settings.Telegram.DailyDigestTime = string.IsNullOrWhiteSpace(Settings.Telegram.DailyDigestTime)
                ? "08:00"
                : Settings.Telegram.DailyDigestTime.Trim();
            Settings.BusinessUsers ??= new List<BusinessUserSetting>();
            foreach (var user in Settings.BusinessUsers)
            {
                user.UserId = user.UserId?.Trim() ?? string.Empty;
                user.Login = user.Login?.Trim() ?? string.Empty;
                user.FirstName = user.FirstName?.Trim() ?? string.Empty;
                user.LastName = user.LastName?.Trim() ?? string.Empty;
                user.RoleKey = string.IsNullOrWhiteSpace(user.RoleKey) ? "manager" : user.RoleKey.Trim();
                user.PasswordHash ??= string.Empty;
                user.PasswordSalt ??= string.Empty;
                user.AccessScope ??= new UserAccessScopeSetting();
                user.AccessScope.Mode = NormalizeUserAccessScopeMode(user.AccessScope.Mode);
                user.AccessScope.AgencyNames = user.AccessScope.AgencyNames?
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? new List<string>();
                user.AccessScope.EmployerCompanyIds = user.AccessScope.EmployerCompanyIds?
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? new List<string>();
                user.ModulePermissions = user.ModulePermissions?
                    .Where(permission => !string.IsNullOrWhiteSpace(permission.ModuleKey))
                    .Select(permission => new ModulePermissionSetting
                    {
                        ModuleKey = permission.ModuleKey.Trim(),
                        AccessLevel = NormalizeUserAccessLevel(permission.AccessLevel, allowExport: true)
                    })
                    .GroupBy(permission => permission.ModuleKey, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToList() ?? new List<ModulePermissionSetting>();
                user.EmployerPermissions = user.EmployerPermissions?
                    .Where(permission => !string.IsNullOrWhiteSpace(permission.EmployerCompanyId))
                    .Select(permission => new EmployerPermissionSetting
                    {
                        EmployerCompanyId = permission.EmployerCompanyId.Trim(),
                        AccessLevel = NormalizeUserAccessLevel(permission.AccessLevel)
                    })
                    .GroupBy(permission => permission.EmployerCompanyId, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToList() ?? new List<EmployerPermissionSetting>();
            }
            Settings.CurrentBusinessUserId = Settings.BusinessUsers.Any(user =>
                    string.Equals(user.UserId, Settings.CurrentBusinessUserId, StringComparison.OrdinalIgnoreCase)
                    && user.IsActive)
                ? Settings.CurrentBusinessUserId.Trim()
                : string.Empty;

            Settings.DatabaseStorageMode = string.Equals(Settings.DatabaseStorageMode, "Postgres", StringComparison.OrdinalIgnoreCase)
                ? "Postgres"
                : "Sqlite";
            Settings.PostgresHost = string.IsNullOrWhiteSpace(Settings.PostgresHost)
                ? "localhost"
                : Settings.PostgresHost.Trim();
            Settings.PostgresPort = Math.Clamp(Settings.PostgresPort <= 0 ? 5432 : Settings.PostgresPort, 1, 65535);
            Settings.PostgresDatabase = string.IsNullOrWhiteSpace(Settings.PostgresDatabase)
                ? "agency_db"
                : Settings.PostgresDatabase.Trim();
            Settings.PostgresUsername = string.IsNullOrWhiteSpace(Settings.PostgresUsername)
                ? "postgres"
                : Settings.PostgresUsername.Trim();
            Settings.EncryptedPostgresPassword ??= string.Empty;

            Settings.WindowLeft = SafeDouble(Settings.WindowLeft);
            Settings.WindowTop = SafeDouble(Settings.WindowTop);
            Settings.WindowWidth = SafeDouble(Settings.WindowWidth);
            Settings.WindowHeight = SafeDouble(Settings.WindowHeight);
            Settings.ExportFirmSelectWindowWidth = SafeDouble(Settings.ExportFirmSelectWindowWidth);
            Settings.ExportFirmSelectWindowHeight = SafeDouble(Settings.ExportFirmSelectWindowHeight);
            Settings.SalaryExportHiddenColumns = Settings.SalaryExportHiddenColumns?
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();
            Settings.SalaryExportFontStep = SalaryExportFontScale.Clamp(Settings.SalaryExportFontStep);
            Settings.SalaryExportStyle = SalaryExportStyles.Get(Settings.SalaryExportStyle).Key;
            Settings.EmployeeZoomLevel = SafeDouble(Settings.EmployeeZoomLevel, 1.0);
            Settings.EmployeeTileSizeStep = Math.Min(6, Math.Max(1, Settings.EmployeeTileSizeStep));
            Settings.ArchiveZoomLevel = SafeDouble(Settings.ArchiveZoomLevel, 1.0);
            Settings.ArchiveTileSizeStep = Math.Min(6, Math.Max(1, Settings.ArchiveTileSizeStep));
            Settings.CandidateZoomLevel = SafeDouble(Settings.CandidateZoomLevel, 1.0);
            Settings.SalarySidebarTopRatio = SafeDouble(Settings.SalarySidebarTopRatio, 2.0);
            Settings.SalarySidebarWidth = SafeDouble(Settings.SalarySidebarWidth, 230.0);
            Settings.PdfEditorSidebarWidth = Math.Max(240, SafeDouble(Settings.PdfEditorSidebarWidth, 360.0));
            Settings.PdfEditorFieldsPanelHeight = Math.Max(180, SafeDouble(Settings.PdfEditorFieldsPanelHeight, 260.0));
            Settings.PdfEditorAiPanelHeight = Math.Max(160, SafeDouble(Settings.PdfEditorAiPanelHeight, 280.0));

            if (Settings.SalaryColumnWidths?.Count > 0)
                Settings.SalaryColumnWidths = Settings.SalaryColumnWidths
                    .Select(w => SafeDouble(w, 100)).ToList();

            Settings.SalaryColumnWidthByKey = SalaryColumnWidthLayout.ResolveStore(
                Settings.SalaryColumnWidthByKey,
                Settings.SalaryColumnWidths);

            if (Settings.EmployeeReportColumns?.Count > 0)
            {
                Settings.EmployeeReportColumns = Settings.EmployeeReportColumns
                    .Where(c => !string.IsNullOrWhiteSpace(c.Key))
                    .Select(c => new ReportColumnSetting
                    {
                        Key = c.Key.Trim(),
                        IsVisible = c.IsVisible,
                        DisplayIndex = Math.Max(0, c.DisplayIndex),
                        Width = Math.Max(40, SafeDouble(c.Width, 120))
                    })
                    .ToList();
            }
        }

        private static string NormalizeUserAccessScopeMode(string? mode)
        {
            return (mode ?? string.Empty).Trim() switch
            {
                "SelectedAgencies" => "SelectedAgencies",
                "SelectedEmployers" => "SelectedEmployers",
                "SelectedAgenciesAndEmployers" => "SelectedAgenciesAndEmployers",
                _ => "AllData"
            };
        }

        private static string NormalizeUserAccessLevel(string? accessLevel, bool allowExport = false)
        {
            return (accessLevel ?? string.Empty).Trim() switch
            {
                "View" => "View",
                "Edit" => "Edit",
                "Export" when allowExport => "Export",
                _ => "None"
            };
        }

        public void SaveSettings()
        {
            var newTimer = new Timer(_ => { _ = SaveSettingsImmediate(); }, null, 500, Timeout.Infinite);
            var oldTimer = Interlocked.Exchange(ref _debounceTimer, newTimer);
            oldTimer?.Dispose();
        }

        public async Task SaveSettingsImmediate()
        {
            if (_suspendPersist)
                return;

            await _saveLock.WaitAsync().ConfigureAwait(false);
            try
            {
                WriteSettingsCore();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("AppSettingsService.SaveSettings", ex);
            }
            finally
            {
                _saveLock.Release();
            }
        }

        /// <summary>
        /// Flush settings during app shutdown without blocking the UI thread on async
        /// continuations. Cancels any pending debounce, waits up to <paramref name="timeout"/>
        /// for the save lock + write, then returns so Closing can finish even if disk is slow.
        /// </summary>
        public bool SaveSettingsForShutdown(TimeSpan timeout)
        {
            var oldTimer = Interlocked.Exchange(ref _debounceTimer, null);
            oldTimer?.Dispose();

            var sw = Stopwatch.StartNew();
            try
            {
                var task = Task.Run(() =>
                {
                    if (!_saveLock.Wait(timeout))
                    {
                        LoggingService.LogWarning(
                            "AppSettingsService.SaveSettingsForShutdown",
                            $"Could not acquire settings lock within {timeout.TotalSeconds:0.#}s.");
                        return false;
                    }

                    try
                    {
                        WriteSettingsCore();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogError("AppSettingsService.SaveSettingsForShutdown.Write", ex);
                        return false;
                    }
                    finally
                    {
                        _saveLock.Release();
                    }
                });

                if (!task.Wait(timeout))
                {
                    LoggingService.LogWarning(
                        "AppSettingsService.SaveSettingsForShutdown",
                        $"Timed out after {sw.ElapsedMilliseconds}ms. Closing will continue.");
                    return false;
                }

                LoggingService.LogInfo(
                    "AppSettingsService.SaveSettingsForShutdown",
                    $"Completed in {sw.ElapsedMilliseconds}ms. ok={task.Result}.");
                return task.Result;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("AppSettingsService.SaveSettingsForShutdown", ex);
                return false;
            }
        }

        private void PersistSettingsNow()
        {
            try
            {
                if (!_saveLock.Wait(TimeSpan.FromSeconds(5)))
                {
                    LoggingService.LogWarning(
                        "AppSettingsService.PersistSettingsNow",
                        "Could not acquire settings lock while finishing load.");
                    return;
                }

                try
                {
                    WriteSettingsCore();
                }
                finally
                {
                    _saveLock.Release();
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("AppSettingsService.PersistSettingsNow", ex);
            }
        }

        private void WriteSettingsCore()
        {
            SanitizeSettings();
            EnsureWorkspaceUiStore();
            CaptureActiveUiIntoStore();

            if (_workspaceHandoffInProgress && _workspaceHandoffPersisted)
            {
                MergeLiveUiIntoExistingFile();
                return;
            }

            Settings.ActiveUiPath = _liveUiWorkspacePath ?? string.Empty;
            BackupCurrentSettingsFile();
            SafeFileService.WriteJsonAtomic(_settingsPath, Settings, _jsonOptions, Encoding.UTF8);

            if (_workspaceHandoffInProgress)
                _workspaceHandoffPersisted = true;
        }

        private void MergeLiveUiIntoExistingFile()
        {
            if (!File.Exists(_settingsPath))
            {
                BackupCurrentSettingsFile();
                SafeFileService.WriteJsonAtomic(_settingsPath, Settings, _jsonOptions, Encoding.UTF8);
                return;
            }

            AppSettings disk;
            try
            {
                disk = SafeFileService.ReadJsonOrDefault(_settingsPath, new AppSettings(), _jsonOptions, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AppSettingsService.MergeLiveUiIntoExistingFile", ex.Message);
                return;
            }

            disk.WorkspaceUiById ??= new Dictionary<string, WorkspaceUiSettings>(StringComparer.OrdinalIgnoreCase);
            if (!ReferenceEquals(disk.WorkspaceUiById.Comparer, StringComparer.OrdinalIgnoreCase))
            {
                disk.WorkspaceUiById = new Dictionary<string, WorkspaceUiSettings>(
                    disk.WorkspaceUiById, StringComparer.OrdinalIgnoreCase);
            }

            var snapshot = WorkspaceUiSettings.FromActive(Settings);
            foreach (var key in GetWorkspaceUiKeys(_liveUiWorkspacePath))
                disk.WorkspaceUiById[key] = snapshot;

            BackupCurrentSettingsFile();
            SafeFileService.WriteJsonAtomic(_settingsPath, disk, _jsonOptions, Encoding.UTF8);
            LoggingService.LogInfo(
                "AppSettingsService.MergeLiveUiIntoExistingFile",
                $"Merged UI for '{_liveUiWorkspacePath}' without replacing the active workspace.");
        }

        private void BackupCurrentSettingsFile()
        {
            if (!File.Exists(_settingsPath))
                return;

            var existingJson = SafeFileService.ReadAllText(_settingsPath, Encoding.UTF8);
            SafeFileService.WriteTextAtomic(_backupPath, existingJson, Encoding.UTF8);
        }
    }
}
