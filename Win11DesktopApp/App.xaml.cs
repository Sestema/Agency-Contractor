using System.IO;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Markup;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Fonts;
using Win11DesktopApp.AppStartup;
using Win11DesktopApp.AppStartup.Steps;
using Win11DesktopApp.DependencyInjection;
using Win11DesktopApp.Invoices.Services;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.Services.Scanning;
using Win11DesktopApp.Telegram;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp
{
    public partial class App : Application
    {
        private static ServiceProvider? _serviceProvider;
        private static CancellationTokenSource? _backgroundTasksCts;
        private static bool _heartbeatFailureActive;
        private static ClientAccessState _currentGeminiAccessState = new();
        private static string? _recommendedVersionPromptedFor;
        private static Views.SplashWindow? _splashWindow;
        private static int _versionPolicyEnforcementActive;
        private const string AccessPlanTrial = "trial";
        private const string AccessPlanStandard = "standard";
        private const string AccessPlanPro = "pro";
        private static IServiceProvider Services =>
            _serviceProvider ?? throw new InvalidOperationException("Service provider is not initialized.");

        private static CancellationToken BackgroundTaskToken => _backgroundTasksCts?.Token ?? CancellationToken.None;

        private static T GetRequiredService<T>() where T : notnull => Services.GetRequiredService<T>();

        private static NavigationService NavigationService => GetRequiredService<NavigationService>();
        private static ThemeService ThemeService => GetRequiredService<ThemeService>();
        private static LanguageService LanguageService => GetRequiredService<LanguageService>();
        private static AppSettingsService AppSettingsService => GetRequiredService<AppSettingsService>();
        private static FolderService FolderService => GetRequiredService<FolderService>();
        private static CompanyService CompanyService => GetRequiredService<CompanyService>();
        private static EmployeeService EmployeeService => GetRequiredService<EmployeeService>();
        private static AdminMirrorSyncService AdminMirrorSyncService => GetRequiredService<AdminMirrorSyncService>();
        private static RecentlyDeletedService RecentlyDeletedService => GetRequiredService<RecentlyDeletedService>();
        private static DocumentLocalizationService DocumentLocalizationService => GetRequiredService<DocumentLocalizationService>();
        private static FinanceService FinanceService => GetRequiredService<FinanceService>();
        private static LocalDbService LocalDbService => GetRequiredService<LocalDbService>();
        private static SalaryDbService SalaryDbService => GetRequiredService<SalaryDbService>();
        private static ActivityLogService ActivityLogService => GetRequiredService<ActivityLogService>();
        private static AppStatisticsService AppStatisticsService => GetRequiredService<AppStatisticsService>();
        private static GeminiApiService GeminiApiService => GetRequiredService<GeminiApiService>();
        private static ProfileDialogFactory ProfileDialogFactory => GetRequiredService<ProfileDialogFactory>();
        private static StartupDialogFactory StartupDialogFactory => GetRequiredService<StartupDialogFactory>();
        private static UnifiedLoginService UnifiedLoginService => GetRequiredService<UnifiedLoginService>();
        private static BusinessUserAuthService BusinessUserAuthService => GetRequiredService<BusinessUserAuthService>();
        private static ProfileAuthService ProfileAuthService => GetRequiredService<ProfileAuthService>();
        private static ProfileSessionService ProfileSessionService => GetRequiredService<ProfileSessionService>();
        private static BusinessUserSessionService BusinessUserSessionService => GetRequiredService<BusinessUserSessionService>();
        private static BusinessUserDirectoryService BusinessUserDirectoryService => GetRequiredService<BusinessUserDirectoryService>();
        private static WorkspaceSessionService WorkspaceSessionService => GetRequiredService<WorkspaceSessionService>();
        private static AccessStatusService AccessStatusService => GetRequiredService<AccessStatusService>();
        private static CurrentProfileService CurrentProfileService => GetRequiredService<CurrentProfileService>();
        private static TelegramBotService TelegramBotService => GetRequiredService<TelegramBotService>();
        private static AppUpdateNotificationService AppUpdateNotificationService => GetRequiredService<AppUpdateNotificationService>();
        private static WebPanelHostService WebPanelHostService => GetRequiredService<WebPanelHostService>();
        private static SyncEventService SyncEventService => GetRequiredService<SyncEventService>();
        private static ConnectedClientsService ConnectedClientsService => GetRequiredService<ConnectedClientsService>();
        private static ServerNewsService ServerNewsService => GetRequiredService<ServerNewsService>();
        private static DailySqliteBackupService DailySqliteBackupService => GetRequiredService<DailySqliteBackupService>();

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _backgroundTasksCts = new CancellationTokenSource();

            GlobalFontSettings.FontResolver = new PdfFontResolver();
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

            // Gentle fade-in for all windows (dialogs feel lighter, less jarring).
            EventManager.RegisterClassHandler(
                typeof(Window),
                FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnAnyWindowLoaded_FadeIn));

            LoggingService.ErrorLogged = ServerErrorSender.Instance.Take; // does nothing while the program works with a folder
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                    LoggingService.LogError("AppDomain.UnhandledException", ex);
                ServerErrorSender.Instance.SendNow(TimeSpan.FromSeconds(2)); // the program ends now
            };

            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                LoggingService.LogError("TaskScheduler.UnobservedTaskException", args.Exception);
                args.SetObserved();
            };

            DispatcherUnhandledException += (s, args) =>
            {
                LoggingService.LogError("App.DispatcherUnhandledException", args.Exception);
                var isXamlParseError = args.Exception is XamlParseException;

                ErrorHandler.Report("App.DispatcherUnhandledException", args.Exception, ErrorSeverity.Critical, showUser: true);

                if (isXamlParseError)
                {
                    Shutdown(-1);
                    args.Handled = true;
                    return;
                }

                args.Handled = true;
            };

            var startupStopwatch = Stopwatch.StartNew();
            void LogStartupPhase(string phase) =>
                LoggingService.LogInfo("App.Startup", $"{phase} at {startupStopwatch.ElapsedMilliseconds} ms");

            var ctx = new StartupContext(this, LogStartupPhase, BackgroundTaskToken);
            IStartupStep[] steps =
            {
                new ConnectStep(),
                new InitializeServicesStep(),
                new LanguageThemeStep(),
                new SplashStep(),
                new MigrationsStep(),
                new ResolveAccessStep(),
                new UnifiedLoginStep(),
                new ProfileGateStep(),
                new PolicyStep(),
                new ShowMainWindowStep(),
                new BackgroundHostedServicesStep()
            };

            try
            {
                foreach (var step in steps)
                {
                    var result = await step.RunAsync(ctx, ctx.Token);
                    if (result == StartupStepResult.Stop)
                        return;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("App.OnStartup", ex);
                ErrorHandler.Report("App.OnStartup", ex, ErrorSeverity.Critical, showUser: true);
                Shutdown(-1);
            }
        }

        internal void IncludeFinanceStartupState(StartupIntegrityService startupIntegrityService)
        {
            startupIntegrityService.IncludeFinanceStartupState(FinanceService);
        }

        internal void StartStatisticsSession()
        {
            AppStatisticsService.StartSession();
        }

        internal static void ApplySavedLanguageAndTheme()
        {
            if (!string.IsNullOrEmpty(AppSettingsService.Settings.LanguageCode))
            {
                LanguageService.SetLanguage(AppSettingsService.Settings.LanguageCode);
            }

            if (!string.IsNullOrEmpty(AppSettingsService.Settings.DocumentLanguage))
            {
                DocumentLocalizationService.LoadLanguage(AppSettingsService.Settings.DocumentLanguage);
            }
            else if (!string.IsNullOrEmpty(AppSettingsService.Settings.LanguageCode))
            {
                DocumentLocalizationService.LoadLanguage(AppSettingsService.Settings.LanguageCode);
            }

            if (!string.IsNullOrEmpty(AppSettingsService.Settings.ThemeName))
            {
                ThemeService.SetTheme(AppSettingsService.Settings.ThemeName);
            }
        }

        internal static void RunStartupMigrations()
        {
            if (GetRequiredService<AppDataStorageFactory>().IsPostgresRuntimeActiveAtStartup)
            {
                LoggingService.LogInfo("App.StartupMigrations", "SQLite startup migrations skipped because PostgreSQL runtime is active.");

                var postgresEmployeeIndexRebuild = EmployeeService.EnsureEmployeeIndexBuilt();
                if (postgresEmployeeIndexRebuild.WasRebuildAttempted)
                {
                    if (postgresEmployeeIndexRebuild.IsSuccessful)
                    {
                        var successMessage = string.Format(
                            Res("MsgEmployeeIndexBuildSuccess", "Employee index was built in {3}. Imported records: {0}. Folders scanned: {1}. Skipped: {2}"),
                            postgresEmployeeIndexRebuild.RecordsImported,
                            postgresEmployeeIndexRebuild.FoldersScanned,
                            postgresEmployeeIndexRebuild.FoldersSkipped,
                            "PostgreSQL");
                        ToastService.Instance.Warning(successMessage);
                        LoggingService.LogInfo("App.EmployeeIndexBuild", successMessage);
                    }
                    else
                    {
                        var failedMessage = string.Format(
                            Res("MsgEmployeeIndexBuildFailed", "Employee index build in {1} failed. The program will keep using the current source. Details: {0}"),
                            postgresEmployeeIndexRebuild.Message,
                            "PostgreSQL");
                        AppMessageBox.Show(
                            failedMessage,
                            Res("TitleWarning", "Warning"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        LoggingService.LogWarning("App.EmployeeIndexBuild", failedMessage);
                    }
                }

                RemoveDuplicateSalaryHistoryAtStartup("PostgreSQL");
                return;
            }

            var employeeIndexRebuild = EmployeeService.EnsureEmployeeIndexBuilt();
            if (employeeIndexRebuild.WasRebuildAttempted)
            {
                if (employeeIndexRebuild.IsSuccessful)
                {
                    var successMessage = string.Format(
                        Res("MsgEmployeeIndexBuildSuccess", "Employee index was built in {3}. Imported records: {0}. Folders scanned: {1}. Skipped: {2}"),
                        employeeIndexRebuild.RecordsImported,
                        employeeIndexRebuild.FoldersScanned,
                        employeeIndexRebuild.FoldersSkipped,
                        "SQLite");
                    ToastService.Instance.Warning(successMessage);
                    LoggingService.LogInfo("App.EmployeeIndexBuild", successMessage);
                }
                else
                {
                    var failedMessage = string.Format(
                        Res("MsgEmployeeIndexBuildFailed", "Employee index build in {1} failed. The program will keep using the current source. Details: {0}"),
                        employeeIndexRebuild.Message,
                        "SQLite");
                    AppMessageBox.Show(
                        failedMessage,
                        Res("TitleWarning", "Warning"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    LoggingService.LogWarning("App.EmployeeIndexBuild", failedMessage);
                }
            }

            RemoveDuplicateSalaryHistoryAtStartup("SQLite");
            RecentlyDeletedService.EnsureStorage();
        }

        private static void RemoveDuplicateSalaryHistoryAtStartup(string storageName)
        {
            try
            {
                var removed = FinanceService.RemoveDuplicateSalaryHistoryRecordsAtStartup();
                if (removed > 0)
                {
                    LoggingService.LogInfo(
                        "App.SalaryHistoryDuplicateCleanup",
                        $"Removed {removed} duplicate salary history row(s) from {storageName}.");
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("App.SalaryHistoryDuplicateCleanup", ex.Message);
            }
        }

        internal static StartupFlowState CreateStartupFlowState()
        {
            return new StartupFlowState
            {
                SkipLicenseGate =
#if DEBUG
                    true,
#else
                    Debugger.IsAttached,
#endif
                LocalLicenseStatus = LicenseService.GetLocalLicenseStatus()
            };
        }

        private static void SetCurrentProfile(ClientProfileRecord? profile)
        {
            CurrentProfileService.SetCurrentProfile(profile);
        }

        internal static void RestoreBusinessUserSession()
        {
            var userId = AppSettingsService.Settings.CurrentBusinessUserId;
            if (IsServerMode || string.IsNullOrWhiteSpace(userId)) // on the server its own login decides
            {
                CurrentProfileService.SetCurrentBusinessUser(null);
                return;
            }

            var user = AppSettingsService.Settings.BusinessUsers.FirstOrDefault(candidate =>
                candidate.IsActive
                && string.Equals(candidate.UserId, userId, StringComparison.OrdinalIgnoreCase));
            CurrentProfileService.SetCurrentBusinessUser(user);
        }

        internal static void ClearBusinessUserSession()
        {
            BusinessUserAuthService.LogoutSession();
        }

        internal async Task<MultiUserStartupResult> RunMultiUserStartupGateAsync(StartupFlowState state, Action<string> logStartupPhase)
        {
            if (IsServerMode || !AppSettingsService.Settings.ExperimentalMultiUser || HasNoData && AppSettingsService.KnownFolder.Length > 0) // the logins are in the folder
            {
                logStartupPhase("unified_login_skipped");
                return MultiUserStartupResult.Skipped;
            }

            if (!UnifiedLoginService.ShouldShowUnifiedLogin(AppSettingsService.Settings))
            {
                UnifiedLoginService.ImportBusinessUsersFromRootIfAvailable();
                if (BusinessUserSessionService.TryRestoreRememberedSession())
                {
                    logStartupPhase("unified_login_member_remembered");
                    return MultiUserStartupResult.MemberLoggedIn;
                }

                logStartupPhase("unified_login_skipped");
                return MultiUserStartupResult.Skipped;
            }

            if (AppSettingsService.Settings.PendingMemberRoleSelection)
            {
                AppSettingsService.Settings.PendingMemberRoleSelection = false;
                AppSettingsService.SaveSettings();
            }

            ClearBusinessUserSession();
            UnifiedLoginService.ImportBusinessUsersFromRootIfAvailable();

            ClientProfileRecord? ownerProfile = null;
            if (!string.IsNullOrWhiteSpace(state.StartupClientId))
            {
                var profileCheck = await ProfileAuthService.CheckProfileAsync(state.StartupClientId);
                if (profileCheck.IsFeatureAvailable)
                    ownerProfile = profileCheck.Profile;
            }

            var loginWindow = StartupDialogFactory.CreateUnifiedLoginWindow(state.StartupClientId, ownerProfile);
            MainWindow = loginWindow;
            var loginAccepted = loginWindow.ShowDialog() == true;
            MainWindow = null;

            if (!loginAccepted)
            {
                ClearBusinessUserSession();
                Shutdown();
                logStartupPhase("unified_login_cancelled");
                return MultiUserStartupResult.Cancelled;
            }

            if (loginWindow.LoginKind == UnifiedLoginKind.Member)
            {
                if (string.IsNullOrWhiteSpace(AppSettingsService.Settings.RootFolderPath))
                {
                    var folderWindow = StartupDialogFactory.CreateMemberRootFolderWindow();
                    MainWindow = folderWindow;
                    var folderAccepted = folderWindow.ShowDialog() == true
                        && !string.IsNullOrWhiteSpace(folderWindow.SelectedRootFolderPath);
                    MainWindow = null;

                    if (!folderAccepted)
                    {
                        ClearBusinessUserSession();
                        Shutdown();
                        logStartupPhase("unified_login_member_folder_cancelled");
                        return MultiUserStartupResult.Cancelled;
                    }
                }

                if (!UnifiedLoginService.TryImportBusinessUsersFromRoot(out _)
                    || loginWindow.AuthenticatedMember == null
                    || CurrentProfileService.CurrentBusinessUser == null)
                {
                    AppMessageBox.Show(
                        Res("BusinessUserLoginUsersNotImported"),
                        "Agency Contractor",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    ClearBusinessUserSession();
                    Shutdown();
                    logStartupPhase("unified_login_member_import_failed");
                    return MultiUserStartupResult.Cancelled;
                }

                BusinessUserAuthService.ActivateSession(loginWindow.AuthenticatedMember);
                logStartupPhase("unified_login_member_logged_in");
                return MultiUserStartupResult.MemberLoggedIn;
            }

            if (loginWindow.LoginKind == UnifiedLoginKind.Owner && loginWindow.AuthenticatedProfile != null)
            {
                SetCurrentProfile(loginWindow.AuthenticatedProfile);
                ClearBusinessUserSession();
                logStartupPhase("unified_login_owner_logged_in");
                return MultiUserStartupResult.OwnerSelected;
            }

            ClearBusinessUserSession();
            Shutdown();
            logStartupPhase("unified_login_failed");
            return MultiUserStartupResult.Cancelled;
        }

        private static string Res(string key) =>
            Application.Current?.TryFindResource(key) as string ?? key;

        internal static async Task ResolveStartupAccessAsync(StartupFlowState state, Action<string> logStartupPhase)
        {
            var startupClientTask = TelemetryService.GetStartupAccessStateAsync();
            var startupTelemetryCompleted = await Task.WhenAny(startupClientTask, Task.Delay(3500)) == startupClientTask;
            if (startupTelemetryCompleted)
            {
                state.StartupAccess = await startupClientTask;
                state.StartupClientId = state.StartupAccess.ClientId;
                logStartupPhase("telemetry_completed");
            }
            else
            {
                state.StartupAccess = TelemetryService.GetCachedAccessStateSnapshot();
                if (state.StartupAccess.HasKnownState)
                {
                    state.StartupAccess.IsStale = true;
                    state.StartupAccess.Source = state.StartupAccess.IsOfflineGraceActive ? "cache_offline_grace" : "cache_stale";
                }

                state.StartupClientId = state.StartupAccess.ClientId;
                LoggingService.LogWarning("App.ProfileGate",
                    state.StartupAccess.IsOfflineGraceActive
                        ? "Telemetry startup sync timed out. Continuing with cached offline access state."
                        : "Telemetry startup sync timed out. Continuing without profile gate.");
                logStartupPhase("telemetry_timeout");
            }
        }

        internal async Task<bool> RunProfileGateAsync(StartupFlowState state, Action<string> logStartupPhase)
        {
            if (!string.IsNullOrWhiteSpace(state.StartupClientId))
            {
                if (!IsServerMode && !HasNoData) // without data it would send an empty list of firms
                    AdminMirrorSyncService.Start(state.StartupClientId);
                var profileCheckTask = ProfileAuthService.CheckProfileAsync(state.StartupClientId);
                ProfileCheckResult profileCheck;
                if (await Task.WhenAny(profileCheckTask, Task.Delay(2000)) == profileCheckTask)
                {
                    profileCheck = await profileCheckTask;
                }
                else
                {
                    LoggingService.LogWarning("App.ProfileGate",
                        "Profile check timed out after 2000ms. Continuing without profile gate.");
                    profileCheck = new ProfileCheckResult
                    {
                        IsFeatureAvailable = false,
                        ErrorMessage = "Profile check timed out"
                    };
                }

                if (profileCheck.IsFeatureAvailable && profileCheck.RequiresSetup)
                {
                    var profileWindow = ProfileDialogFactory.CreateSetupWindow(state.StartupClientId);
                    MainWindow = profileWindow;
                    var profileAccepted = profileWindow.ShowDialog() == true && profileWindow.IsProfileCreated;
                    MainWindow = null;

                    if (!profileAccepted)
                    {
                        Shutdown();
                        return false;
                    }

                    SetCurrentProfile(await ProfileAuthService.GetProfileByClientIdAsync(state.StartupClientId));
                }
                else if (profileCheck.IsFeatureAvailable && profileCheck.Profile != null)
                {
                    var profile = profileCheck.Profile;
                    var existingProfile = CurrentProfileService.CurrentProfile;
                    if (existingProfile != null
                        && string.Equals(existingProfile.ClientId, profile.ClientId, StringComparison.OrdinalIgnoreCase))
                    {
                        SetCurrentProfile(existingProfile);
                        logStartupPhase("profile_gate_unified_skip");
                        return true;
                    }

                    if (profile.MustResetPassword)
                    {
                        ProfileSessionService.ClearRememberedSession();

                        var resetWindow = ProfileDialogFactory.CreateResetPasswordWindow(profile);
                        MainWindow = resetWindow;
                        var resetAccepted = resetWindow.ShowDialog() == true && resetWindow.IsPasswordReset;
                        MainWindow = null;

                        if (!resetAccepted || resetWindow.ResetProfile == null)
                        {
                            Shutdown();
                            return false;
                        }

                        SetCurrentProfile(resetWindow.ResetProfile);
                    }
                    else if (ProfileSessionService.TryRestoreRememberedSession(profile))
                    {
                        SetCurrentProfile(profile);
                    }
                    else
                    {
                        var loginWindow = ProfileDialogFactory.CreateLoginWindow(profile);
                        MainWindow = loginWindow;
                        var loginAccepted = loginWindow.ShowDialog() == true && loginWindow.IsAuthenticated;
                        MainWindow = null;

                        if (!loginAccepted || loginWindow.AuthenticatedProfile == null)
                        {
                            Shutdown();
                            return false;
                        }

                        SetCurrentProfile(loginWindow.AuthenticatedProfile);
                    }
                }
                else if (!profileCheck.IsFeatureAvailable)
                {
                    LoggingService.LogWarning("App.ProfileGate",
                        $"Profile gate skipped: {profileCheck.ErrorMessage}");
                }

                logStartupPhase("profile_gate_completed");
                return true;
            }

            if (!IsServerMode)
                AdminMirrorSyncService.Start();
            LoggingService.LogWarning("App.ProfileGate",
                "Client ID unavailable during startup. Continuing without profile gate.");
            logStartupPhase("profile_gate_skipped");
            return true;
        }

        internal static async Task TryMigrateLegacyLicenseAsync(StartupFlowState state, Action<string> logStartupPhase)
        {
            if (state.StartupAccess.IsLive
                && !state.StartupAccess.IsBlocked
                && state.LocalLicenseStatus.IsValid
                && string.IsNullOrWhiteSpace(AppSettingsService.Settings.LegacyLicenseMigratedAtUtc)
                && LocalLicenseIsStronger(state.LocalLicenseStatus, state.StartupAccess))
            {
                var migrated = await TelemetryService.MigrateLegacyLicenseAsync(
                    state.LocalLicenseStatus.Plan,
                    state.LocalLicenseStatus.ExpiresOn,
                    state.LocalLicenseStatus.ActivatedOn,
                    state.LocalLicenseStatus.IsUnlimited);
                if (migrated != null)
                {
                    state.StartupAccess = migrated;
                    state.StartupClientId = migrated.ClientId;
                    AppSettingsService.Settings.LegacyLicenseMigratedAtUtc = DateTime.UtcNow.ToString("o");
                    AppSettingsService.SaveSettings();
                    state.LocalLicenseStatus = LicenseService.GetLocalLicenseStatus();
                    logStartupPhase("legacy_license_migrated");
                }
            }
        }

        internal async Task<bool> ApplyStartupPolicyAsync(StartupFlowState state, Action<string> logStartupPhase)
        {
            if (state.StartupAccess.IsBlocked)
            {
                AppMessageBox.Show(
                    Res("PolicyAccessBlocked", "Доступ до програми заблоковано адміністратором."),
                    "Agency Contractor",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Shutdown();
                return false;
            }

            state.StartupPolicy = state.StartupAccess.Policy;
            state.IsRemoteTrialExpired = state.StartupAccess.HasKnownState && state.StartupAccess.IsExpired;
            state.StartupPolicy = BuildEffectivePolicy(state.LocalLicenseStatus, state.StartupAccess, state.StartupPolicy);

            await PolicyService.ApplyPolicyAsync(state.StartupPolicy);
            _currentGeminiAccessState = state.StartupAccess;
            ApplyEffectiveGeminiApiKey(state.StartupAccess, state.StartupPolicy);
            if (!await EnforceVersionPolicyAsync(state.StartupPolicy))
                return false;

            if (!state.SkipLicenseGate && !state.LocalLicenseStatus.IsValid && !state.StartupAccess.HasKnownState)
            {
                var licenseWindow = new Views.LicenseWindow(AccessStatusService, shutdownOnCloseWithoutAccess: true, initialAccessState: state.StartupAccess);
                MainWindow = licenseWindow;
                var licenseAccepted = licenseWindow.ShowDialog() == true && licenseWindow.IsActivated;
                MainWindow = null;

                if (!licenseAccepted)
                {
                    Shutdown();
                    return false;
                }

                state.LocalLicenseStatus = LicenseService.GetLocalLicenseStatus();
                state.StartupAccess = licenseWindow.LatestAccessState.HasKnownState ? licenseWindow.LatestAccessState : state.StartupAccess;
                state.StartupPolicy = BuildEffectivePolicy(state.LocalLicenseStatus, state.StartupAccess, state.StartupAccess.Policy ?? state.StartupPolicy);
                await PolicyService.ApplyPolicyAsync(state.StartupPolicy);
                _currentGeminiAccessState = state.StartupAccess;
                ApplyEffectiveGeminiApiKey(state.StartupAccess, state.StartupPolicy);
                if (!await EnforceVersionPolicyAsync(state.StartupPolicy))
                    return false;
            }

            logStartupPhase("license_gate_completed");
            AccessStatusService.Initialize(state.LocalLicenseStatus, state.StartupAccess, state.StartupPolicy);
            return true;
        }

        internal void ShowMainWindow(Action<string> logStartupPhase)
        {
            NavigationService.NavigateTo<MainViewModel>();

            var mainWindow = new MainWindow(AppSettingsService)
            {
                DataContext = _serviceProvider!.GetRequiredService<MainWindowViewModel>()
            };
            MainWindow = mainWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            mainWindow.Show();
            StartMark.Remove();
            logStartupPhase("main_window_shown");
        }

        internal static bool IsServerMode => AppSettingsService.IsServerMode;

        /// <summary>Neither a folder nor a server: only the settings can be opened, and nothing is made or saved outside of them.</summary>
        internal static bool HasNoData => AppSettingsService.HasNoData;

        internal static void BuildServices() => _serviceProvider = BuildServiceProvider();

        private static readonly StartMark StartMark = new(ProgramFolder);

        private static string ProgramFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgencyContractor");

        /// <summary>
        /// Must run before the other services are made: they read the folder path and choose the database when created.
        /// </summary>
        /// <returns>False when the user closed the window: the program ends.</returns>
        internal async Task<bool> ConnectAsync()
        {
            ApplySavedLanguageAndTheme();
            if (Program.IsWithoutData)
            {
                AppSettingsService.WorkWithoutData();
                return true;
            }
            if (IsServerMode && !await SignInToServerAsync())
                return false;
            var folder = AppSettingsService.Settings.RootFolderPath;
            if (IsServerMode || string.IsNullOrWhiteSpace(folder))
                return true;

            var isAfterFailure = StartMark.IsThere;
            StartMark.Set();
            var check = isAfterFailure ? new DataFolderCheck(DataFolderState.LastStartFailed, folder) : await CheckBehindSplashAsync(folder);
            if (!check.IsReady && !await ChooseConnectionAsync(check))
                return false;
            DataFolder.Opened = IsServerMode ? string.Empty : AppSettingsService.Settings.RootFolderPath;
            return true;
        }

        private static async Task<DataFolderCheck> CheckBehindSplashAsync(string folder)
        {
            ShowSplashWindow();
            var skipped = new TaskCompletionSource<DataFolderCheck>();
            _splashWindow?.ShowConnecting(AppSettingsService.SafeWorkspaceDisplayName(folder), () => skipped.TrySetResult(new(DataFolderState.Silent, folder)));
            var check = await await Task.WhenAny(DataFolder.CheckAsync(folder), skipped.Task);
            _splashWindow?.ShowLoading();
            return check;
        }

        /// <summary>The folder does not open: the user says where to work. Nothing is chosen for them.</summary>
        private async Task<bool> ChooseConnectionAsync(DataFolderCheck problem)
        {
            LoggingService.LogWarning("App.Connect", $"{problem.State}: {problem.Details}");
            var viewModel = new ServerAccountsViewModel(AppSettingsService, problem: problem);
            var window = new Views.ServerAccountsWindow(viewModel);
            MainWindow = window;
            var accepted = window.ShowDialog() == true;
            MainWindow = null;
            switch (accepted ? viewModel.Choice : ServerAccountsChoice.None)
            {
                case ServerAccountsChoice.Account:
                    AppSettingsService.UseServerAtStartup();
                    await OpenSessionAsync(viewModel.Session!);
                    return true;
                case ServerAccountsChoice.Folder:
                    if (!AppSettingsService.PathsEqual(viewModel.Folder, AppSettingsService.Settings.RootFolderPath))
                        AppSettingsService.UseFolderAtStartup(viewModel.Folder);
                    return true;
                case ServerAccountsChoice.NoData:
                    AppSettingsService.WorkWithoutData();
                    return true;
                default:
                    Shutdown();
                    return false;
            }
        }

        /// <summary>
        /// The same window over the open program: it runs without data, or its folder has disappeared. Whatever is chosen
        /// starts the program anew, because every service keeps the folder it was made with.
        /// </summary>
        internal async Task AskForConnectionAsync(DataFolderCheck problem)
        {
            var viewModel = new ServerAccountsViewModel(AppSettingsService, problem: problem, isRunning: true);
            var window = new Views.ServerAccountsWindow(viewModel);
            if (AppMessageBox.FindOwner(this) is { } owner) // an open form, so that the window is not under it
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            if (window.ShowDialog() != true)
                return;
            viewModel.Session?.Dispose(); // only tried; the new run signs in itself

            var hadData = !HasNoData;
            var isBack = viewModel.Choice == ServerAccountsChoice.Folder && AppSettingsService.PathsEqual(viewModel.Folder, AppSettingsService.Settings.RootFolderPath);
            if (isBack && hadData)
                return; // the same folder again: everything goes on, also an open form
            if (hadData && AppMessageBox.Show(Res("ConnectRestartAsk"), "Agency Contractor", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            var switcher = GetRequiredService<WorkspaceSwitchService>();
            if (viewModel.Choice == ServerAccountsChoice.Folder)
                switcher.WritePendingSwitch(viewModel.Folder);
            else if (viewModel.Choice == ServerAccountsChoice.Account)
                AppSettingsService.Settings.UseServer = true;
            await AppSettingsService.SaveSettingsImmediate();
            if (!switcher.TryRestartApplication(out var error, viewModel.AccountId, viewModel.Choice == ServerAccountsChoice.NoData))
                AppMessageBox.Show(error, "Agency Contractor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        /// <summary>
        /// Looks every few seconds whether the folder is still there. Asks once; closed by the user, it only tells when the
        /// folder is back. Nothing is made in place of the folder meanwhile, see <see cref="DataFolder.RefuseWhenGone"/>.
        /// </summary>
        private static async Task WatchFolderAsync(CancellationToken cancel)
        {
            var folder = DataFolder.Opened;
            var isGone = false;
            var misses = 0;
            while (folder.Length > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(misses > 0 ? 3 : 10), cancel).ConfigureAwait(false);
                var isThere = DataFolder.IsThere(folder);
                misses = isThere ? 0 : misses + 1;
                if (isGone && isThere)
                {
                    isGone = false;
                    await Current.Dispatcher.InvokeAsync(() => ToastService.Instance.Success(string.Format(Res("ConnectFolderBack"), AppSettingsService.SafeWorkspaceDisplayName(folder))));
                }
                else if (!isGone && misses >= 3) // a short break of the network is not worth a window
                {
                    isGone = true;
                    await await Current.Dispatcher.InvokeAsync(() => ((App)Current).AskForConnectionAsync(new(DataFolderState.Missing, folder, folder)));
                }
            }
        }

        private async Task<bool> SignInToServerAsync()
        {
            var viewModel = new ServerAccountsViewModel(AppSettingsService, Program.IsRestart, Program.AccountId);
            var window = new Views.ServerAccountsWindow(viewModel);
            MainWindow = window;
            var accepted = window.ShowDialog() == true;
            MainWindow = null;

            if (!accepted)
            {
                Shutdown();
                return false;
            }

            if (viewModel.Session is not { } session)
            {
                AppSettingsService.LeaveServerAtStartup();
                return true;
            }

            await OpenSessionAsync(session);
            return true;
        }

        private async Task OpenSessionAsync(ServerSession session)
        {
            ServerWorkspace.Open(session);
            AppSettingsService.UseServerFolder(session.Root, session.FolderId, session.HasFolders ? session.FolderName : string.Empty);
            if (session.MissingFolder is { } missing)
                AppMessageBox.Show(string.Format(Res("ServerFolderMissingFmt", "{0} → {1}"), missing, session.FolderName), "Agency Contractor", MessageBoxButton.OK, MessageBoxImage.Information);
            if (session.WrongClock != null)
                AppMessageBox.Show(string.Format(Res("ServerWrongClockFmt", "{0} → {1}"), DateTime.Now.ToString("dd.MM.yyyy HH:mm"), ServerWorkspace.Today.ToString("dd.MM.yyyy")),
                    "Agency Contractor", MessageBoxButton.OK, MessageBoxImage.Warning);
            await AppSettingsService.SaveSettingsImmediate();
            session.ProblemFound += messageKey => Dispatcher.BeginInvoke(() => ShowServerProblem(session, messageKey));
        }

        /// <summary>The name and the icon come with the news; the list of accounts shows them at the next start.</summary>
        private static void KeepFaceOfAccount(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ServerNewsService.MyIcon) or nameof(ServerNewsService.MyName) && sender is ServerNewsService { MyIcon: { } icon, MyName: var name })
                Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (ServerAccounts.KeepFace(AppSettingsService.Settings, name, icon))
                        AppSettingsService.SaveSettings();
                });
        }

        private void ShowServerProblem(ServerSession session, string messageKey)
        {
            var dataSource = new DataSourceViewModel(AppSettingsService, GetRequiredService<WorkspaceSwitchService>());
            var window = new Views.ServerSignInWindow(new ServerSignInViewModel(AppSettingsService, session, messageKey, dataSource.UseFolderCommand));
            if (MainWindow is { IsVisible: true } owner)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            // Without the server there is nothing to work with. An open form stays as it is and can be saved later.
            if (window.ShowDialog() != true)
                Shutdown();
        }

        internal static async Task FinalizeStartupAsync(StartupIntegrityService startupIntegrityService, StartupFlowState state)
        {
            if (state.StartupAccess.PendingCommands.Count > 0)
                await CommandService.ExecutePendingCommandsAsync(state.StartupAccess.PendingCommands, state.StartupClientId);

            RunBackgroundTask("App.HeartbeatLoop", StartHeartbeatLoopAsync, BackgroundTaskToken);
            if (!IsServerMode && !HasNoData)
                _ = WorkspaceSessionService.ReportSessionAsync(state.StartupClientId);
            if (!string.IsNullOrEmpty(AppSettingsService.PendingUpdateFrom))
            {
                var previousVersion = AppSettingsService.PendingUpdateFrom;
                TelemetryService.TrackEvent("app_updated", new Dictionary<string, object>
                {
                    ["from_version"] = previousVersion,
                    ["to_version"] = AppSettingsService.CurrentAppVersion
                });
                AppUpdateNotificationService.NotifyInstalledUpdate(previousVersion);
                AppSettingsService.PendingUpdateFrom = null;
            }

            if (state.IsRemoteTrialExpired)
            {
                ToastService.Instance.Warning(
                    Res("PolicyTrialExpired", "Пробний період завершився. Програма працює лише в режимі перегляду до активації в AdminPanel."));
            }

            RunBackgroundTask("App.UpdateNotificationCheck", AppUpdateNotificationService.WatchForUpdatesAsync, BackgroundTaskToken);

            // The rest repairs, cleans or shares the folder of this PC. The server looks after its files itself.
            if (IsServerMode)
            {
                if (!ServerWorkspace.IsViewOnly)
                {
                    ConnectedClientsService.Start();
                    ServerNewsService.PropertyChanged += KeepFaceOfAccount;
                    ServerNewsService.Start();
                }
                else if (ServerWorkspace.NeedsVersion is { } version)
                {
                    ToastService.Instance.Warning(string.Format(Res("ServerOldProgramFmt", "Для змін на сервері потрібна версія {0} або новіша. Оновіть програму в налаштуваннях."), version));
                }
                return;
            }

            if (HasNoData)
                return;

            DataFolder.Opened = AppSettingsService.Settings.RootFolderPath; // may have been chosen for the first time just now
            RunBackgroundTask("App.WatchFolder", WatchFolderAsync, BackgroundTaskToken);
            RunBackgroundTask("StartupIntegrityService.BackgroundCheck", () =>
            {
                startupIntegrityService.RunBackgroundCheck(CompanyService.Companies);
                EmployeeService.RunSessionEmployeeIndexIntegrityCheck(CompanyService.Companies);
            }, BackgroundTaskToken);
            RunBackgroundTask("RecentlyDeletedService.PurgeExpired", () => RecentlyDeletedService.PurgeExpired(), BackgroundTaskToken);
            RunBackgroundTask("DailySqliteBackupService", async token =>
            {
                var result = await DailySqliteBackupService.CreateTodayBackupIfNeededAsync(token).ConfigureAwait(false);
                LoggingService.LogInfo("DailySqliteBackupService", result.Message);
            }, BackgroundTaskToken);
            RunBackgroundTask("App.SalaryPrewarm", PrewarmSalaryPath, BackgroundTaskToken);
            RunBackgroundTask("App.TelegramBotStartup", async _ =>
            {
                if (AppSettingsService.Settings.Telegram.Enabled
                    && !string.IsNullOrWhiteSpace(AppSettingsService.Settings.Telegram.EncryptedBotToken))
                {
                    await TelegramBotService.RestartAsync().ConfigureAwait(false);
                }
            }, BackgroundTaskToken);

            RunBackgroundTask("App.WebPanelStartup", async token =>
            {
                await WebPanelHostService.StartAsync(token).ConfigureAwait(false);
            }, BackgroundTaskToken);

            ConnectedClientsService.Start();
        }

        internal static StartupIntegrityService InitializeCoreServices()
        {
            // Resolve the minimum set first so logging is configured before other services can emit startup diagnostics.
            if (IsServerMode || HasNoData)
            {
                LoggingService.Initialize(Path.Combine(ProgramFolder, "logs"));
            }
            else
            {
                LoggingService.Initialize(FolderService.RootPath);
                FolderService.EnsureWorkspacePassport();
            }

            LoggingService.LogInfo("App", $"Application started v{AppSettingsService.CurrentAppVersion}");

            InitializeStartupServices();

            var startupIntegrityService = GetRequiredService<StartupIntegrityService>();
            startupIntegrityService.IncludeSettingsStartupState(AppSettingsService);
            if (!IsServerMode && !HasNoData)
                startupIntegrityService.RunQuickCheck();

            if (!string.IsNullOrEmpty(AppSettingsService.Settings.GeminiModel))
            {
                // A model Google shut down would show an empty choice and fail every call.
                AppSettingsService.Settings.GeminiModel = GeminiApiService.NormalizeModel(AppSettingsService.Settings.GeminiModel);
                GeminiApiService.SetModel(AppSettingsService.Settings.GeminiModel);
            }

            return startupIntegrityService;
        }

        private static ServiceProvider BuildServiceProvider()
        {
            var services = new ServiceCollection();
            services.AddApplicationServices();
            return services.BuildServiceProvider();
        }

        private static void InitializeStartupServices()
        {
            LicenseService.Initialize(AppSettingsService);
            PolicyService.Initialize(AppSettingsService, CurrentProfileService);
            TelemetryService.Initialize(AppSettingsService, CompanyService);
            CompanyService.InitializeAdminMirrorSyncService(AdminMirrorSyncService);
            CompanyService.InitializeEmployeeService(EmployeeService);
            AdminMirrorSyncService.InitializeEmployeeService(EmployeeService);
            EmployeeService.InitializeFinanceService(FinanceService);
            CommandService.Initialize(AccessStatusService);
            if (!ServerWorkspace.IsViewOnly && !HasNoData)
                SyncEventService.Start();
            SyncEventService.SyncEventReceived += OnStartupSyncEventReceived;
        }

        private static void OnStartupSyncEventReceived(object? sender, SyncEventReceivedEventArgs e)
        {
            // Keep employee list cache from hiding new/removed profiles after inbound sync.
            // Hot-path load uses a light folder-count index check; session deep check runs at startup.
            if (string.Equals(e.Record.Type, "EmployeeCreated", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(e.Record.FirmName))
                    EmployeeService.InvalidateEmployeesCache(e.Record.FirmName);
                return;
            }

            if (string.Equals(e.Record.Type, "CompanyChanged", StringComparison.OrdinalIgnoreCase))
            {
                EmployeeService.InvalidateEmployeesCache();
                FinanceService.InvalidatePaymentsCache();
                return;
            }

            if (string.Equals(e.Record.Type, "SalaryChanged", StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Record.Type, "SalaryEntryChanged", StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Record.Type, "ExpensesChanged", StringComparison.OrdinalIgnoreCase))
            {
                if (e.Record.Year > 0 && e.Record.Month is >= 1 and <= 12)
                    FinanceService.InvalidatePaymentsCache(e.Record.Year, e.Record.Month);
                else
                    FinanceService.InvalidatePaymentsCache();
            }
        }

        internal static void RunBackgroundWarmupTasks()
        {
            RunBackgroundTask("App.PendingCleanupStartup", async _ =>
            {
                await PendingCleanupService.ProcessPendingCleanupAsync(EmployeeService.TryCleanupDeferredDirectory);
            }, BackgroundTaskToken);
        }

        private static void RunBackgroundTask(string module, Action action, CancellationToken cancellationToken)
        {
            RunBackgroundTask(module, _ =>
            {
                action();
                return Task.CompletedTask;
            }, cancellationToken);
        }

        private static void RunBackgroundTask(string module, Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                        return;

                    await action(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    LoggingService.LogInfo(module, "Cancelled.");
                }
                catch (Exception ex)
                {
                    LoggingService.LogError(module, ex);
                }
            });
        }

        private static void PrewarmSalaryPath()
        {
            try
            {
                var sw = Stopwatch.StartNew();

                if (GetRequiredService<AppDataStorageFactory>().IsPostgresRuntimeActiveAtStartup)
                {
                    LoggingService.LogInfo("App.SalaryPrewarm", "Skipped because PostgreSQL runtime is active.");
                    return;
                }

                var monthDbs = SalaryDbService.EnumerateMonthDatabases()
                    .OrderByDescending(monthDb => monthDb.year)
                    .ThenByDescending(monthDb => monthDb.month)
                    .Take(1)
                    .ToList();

                foreach (var monthDb in monthDbs)
                {
                    using var connection = SalaryDbService.OpenMonthConnection(monthDb.year, monthDb.month);
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM salary_entries;";
                    command.ExecuteScalar();
                }

                LoggingService.LogInfo("App.SalaryPrewarm", $"Completed in {sw.ElapsedMilliseconds} ms.");
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("App.SalaryPrewarm", ex.Message);
            }
        }

        private static async Task StartHeartbeatLoopAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var heartbeat = await TelemetryService.SendHeartbeatAsync().ConfigureAwait(false);
                        if (_heartbeatFailureActive)
                        {
                            LoggingService.LogInfo("App.HeartbeatLoop", "Heartbeat connection restored.");
                            _heartbeatFailureActive = false;
                        }
                        if (heartbeat.AccessState.HasKnownState || heartbeat.Policy != null)
                        {
                            var effectivePolicy = BuildEffectivePolicy(LicenseService.GetLocalLicenseStatus(), heartbeat.AccessState, heartbeat.Policy);
                            await PolicyService.ApplyPolicyAsync(effectivePolicy).ConfigureAwait(false);
                            _currentGeminiAccessState = heartbeat.AccessState;
                            ApplyEffectiveGeminiApiKey(heartbeat.AccessState, effectivePolicy);
                            AccessStatusService.UpdateRemoteState(heartbeat.AccessState, effectivePolicy);
                            if (!await EnforceVersionPolicyAsync(effectivePolicy).ConfigureAwait(false))
                                return;
                        }
                        else
                        {
                            ApplyEffectiveGeminiApiKey(new ClientAccessState(), PolicyService.CurrentPolicy);
                        }
                        if (heartbeat.PendingCommands.Count > 0)
                            await CommandService.ExecutePendingCommandsAsync(heartbeat.PendingCommands, heartbeat.ClientId).ConfigureAwait(false);

                        if (!IsServerMode && !HasNoData) // it would also give the server a passport of its own
                            _ = WorkspaceSessionService.ReportSessionAsync(heartbeat.ClientId);
                    }
                    catch (Exception ex)
                    {
                        ApplyEffectiveGeminiApiKey(new ClientAccessState(), PolicyService.CurrentPolicy);
                        if (!_heartbeatFailureActive)
                        {
                            LoggingService.LogWarning("App.HeartbeatLoop", $"Heartbeat sync failed: {ex.Message}");
                            _heartbeatFailureActive = true;
                        }
                        else
                        {
                            LoggingService.LogInfo("App.HeartbeatLoop", $"Heartbeat still unavailable: {ex.Message}");
                        }
                    }

                    await Task.Delay(TimeSpan.FromMinutes(3), ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                LoggingService.LogInfo("App.OnExit", $"Application exit started. ExitCode={e.ApplicationExitCode}.");
                _backgroundTasksCts?.Cancel();
                if (e.ApplicationExitCode == 0)
                    StartMark.Remove(); // closed on purpose
                try { AppStatisticsService.StopSession(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.AppStatisticsService", ex.Message); }

                try { AdminMirrorSyncService.Stop(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.AdminMirrorSyncService", ex.Message); }

                try { TelegramBotService.Stop(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.TelegramBotService", ex.Message); }

                try { SyncEventService.Stop(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.SyncEventService", ex.Message); }

                try { ServerNewsService.Stop(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.ServerNewsService", ex.Message); }

                try { ConnectedClientsService.Stop(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.ConnectedClientsService", ex.Message); }

                try
                {
                    var sessionEnded = WorkspaceSessionService.EndSessionAsync().Wait(TimeSpan.FromSeconds(3));
                    if (!sessionEnded)
                        LoggingService.LogWarning("App.OnExit.WorkspaceSessionService", "Workspace session end timed out after 3s.");
                }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.WorkspaceSessionService", ex.Message); }

                try
                {
                    using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    WebPanelHostService.StopAsync(shutdownCts.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.WebPanelHostService", ex.Message); }

                try { _serviceProvider?.Dispose(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.ServiceProvider", ex.Message); }

                try { ServerErrorSender.Instance.SendNow(TimeSpan.FromSeconds(2)); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.ServerErrorSender", ex.Message); }

                try { ServerWorkspace.Close(); }
                catch (Exception ex) { LoggingService.LogWarning("App.OnExit.ServerWorkspace", ex.Message); }
            }
            finally
            {
                _backgroundTasksCts?.Dispose();
                _backgroundTasksCts = null;
                _serviceProvider = null;
                base.OnExit(e);

                // Some hosted/web/polling libraries can keep background threads alive after WPF closes.
                // The user-visible app is already shut down here, so force the process to end.
                Environment.Exit(e.ApplicationExitCode);
            }
        }

        private static void OnAnyWindowLoaded_FadeIn(object sender, RoutedEventArgs e)
        {
            if (sender is not Window window) return;

            // The first real window (a startup gate dialog or the main window) dismisses the splash.
            if (_splashWindow != null && !ReferenceEquals(window, _splashWindow))
                CloseSplashWindow();

            if (window.AllowsTransparency) return; // layered windows animate poorly
            var anim = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };
            window.BeginAnimation(UIElement.OpacityProperty, anim);
        }

        internal static void ShowSplashWindow()
        {
            try
            {
                if (_splashWindow != null)
                    return;
                _splashWindow = new Views.SplashWindow();
                _splashWindow.Show();
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("App.Splash", $"Could not show splash window: {ex.Message}");
                _splashWindow = null;
            }
        }

        private static void CloseSplashWindow()
        {
            var splash = _splashWindow;
            if (splash == null) return;
            _splashWindow = null;
            try { splash.FadeOutAndClose(); }
            catch { /* window may already be closing */ }
        }

        private static RemotePolicy? BuildEffectivePolicy(LocalLicenseStatus localLicenseStatus, ClientAccessState accessState, RemotePolicy? policy)
        {
            var effective = ClonePolicy(policy) ?? (accessState.IsOfflineGraceActive ? BuildPolicyFromSettings() : null);
            if (accessState.HasKnownState && accessState.IsExpired)
            {
                effective ??= new RemotePolicy
                {
                    ClientId = accessState.ClientId ?? string.Empty
                };

                effective.ReadOnlyMode = true;
                effective.DisableAI = true;
                effective.DisableExports = true;
                effective.HideTemplates = true;
                effective.HideFinance = true;

                if (string.IsNullOrWhiteSpace(effective.AdminMessage))
                {
                    effective.AdminMessage = localLicenseStatus.IsValid
                        ? Res("AccessStatusAdminRenewRequired", "Server access needs to be renewed in AdminPanel. The local license no longer restores full access on its own.")
                        : Res("AccessStatusTrialEndedAdminPanel", "The trial period has ended. Activate this client in AdminPanel to restore full access.");
                }
            }

            if (accessState.HasKnownState && !accessState.IsBlocked && !accessState.IsExpired)
            {
                effective ??= new RemotePolicy
                {
                    ClientId = accessState.ClientId ?? string.Empty
                };

                switch (NormalizeAccessPlan(accessState.Plan))
                {
                    case AccessPlanStandard:
                        effective.DisableAI = true;
                        break;
                    case AccessPlanPro:
                    case AccessPlanTrial:
                        effective.DisableAI = false;
                        break;
                }
            }

            return effective;
        }

        internal static void RefreshGeminiApiKeyConfiguration()
        {
            ApplyEffectiveGeminiApiKey(_currentGeminiAccessState, PolicyService.CurrentPolicy);
        }

        private static void ApplyEffectiveGeminiApiKey(ClientAccessState accessState, RemotePolicy? policy)
        {
            // During shutdown the DI container is disposed and nulled; a late heartbeat
            // callback must not touch App.Services (would throw "Service provider is not initialized").
            if (_serviceProvider == null)
                return;

            if (policy?.DisableAI == true || PolicyService.IsAIDisabled)
            {
                GeminiApiService.SetApiKey(null);
                return;
            }

            var userKey = AppSettingsService.Settings.GeminiApiKey;
            var serverKey = accessState.IsLive ? accessState.ManagedGeminiApiKey : string.Empty;
            var effectiveKey = !string.IsNullOrWhiteSpace(userKey) ? userKey : serverKey;
            GeminiApiService.SetApiKey(!string.IsNullOrWhiteSpace(effectiveKey) ? effectiveKey : null);
        }

        private static RemotePolicy? BuildPolicyFromSettings()
        {
            var settings = AppSettingsService?.Settings;
            if (settings == null)
                return null;

            if (!settings.AdminReadOnlyMode
                && !settings.AdminDisableAI
                && !settings.AdminDisableExports
                && !settings.AdminMaintenanceMode
                && !settings.AdminHideTemplates
                && !settings.AdminHideFinance
                && !settings.AdminForceUpdate
                && string.IsNullOrWhiteSpace(settings.AdminMessage)
                && string.IsNullOrWhiteSpace(settings.AdminMinimumSupportedVersion)
                && string.IsNullOrWhiteSpace(settings.AdminRecommendedVersion)
                && string.IsNullOrWhiteSpace(settings.RemotePolicyVersion))
            {
                return null;
            }

            return new RemotePolicy
            {
                ClientId = settings.CachedAccessClientId,
                MinimumSupportedVersion = settings.AdminMinimumSupportedVersion,
                RecommendedVersion = settings.AdminRecommendedVersion,
                UpdateChannel = settings.AdminUpdateChannel,
                ForceUpdate = settings.AdminForceUpdate,
                MaintenanceMode = settings.AdminMaintenanceMode,
                ReadOnlyMode = settings.AdminReadOnlyMode,
                DisableAI = settings.AdminDisableAI,
                DisableExports = settings.AdminDisableExports,
                HideTemplates = settings.AdminHideTemplates,
                HideFinance = settings.AdminHideFinance,
                AdminMessage = settings.AdminMessage,
                PolicyVersion = settings.RemotePolicyVersion
            };
        }

        private static RemotePolicy? ClonePolicy(RemotePolicy? policy)
        {
            if (policy == null)
                return null;

            return new RemotePolicy
            {
                ClientId = policy.ClientId,
                MinimumSupportedVersion = policy.MinimumSupportedVersion,
                RecommendedVersion = policy.RecommendedVersion,
                UpdateChannel = policy.UpdateChannel,
                ForceUpdate = policy.ForceUpdate,
                MaintenanceMode = policy.MaintenanceMode,
                ReadOnlyMode = policy.ReadOnlyMode,
                DisableAI = policy.DisableAI,
                DisableExports = policy.DisableExports,
                HideTemplates = policy.HideTemplates,
                HideFinance = policy.HideFinance,
                RequireOnlineCheck = policy.RequireOnlineCheck,
                AdminMessage = policy.AdminMessage,
                PolicyVersion = policy.PolicyVersion,
                UpdatedAt = policy.UpdatedAt
            };
        }

        private static string NormalizeAccessPlan(string? plan)
        {
            return (plan ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                AccessPlanStandard => AccessPlanStandard,
                AccessPlanPro => AccessPlanPro,
                _ => AccessPlanTrial
            };
        }

        private static bool LocalLicenseIsStronger(LocalLicenseStatus local, ClientAccessState server)
        {
            if (server.IsBlocked)
                return false;

            if (local.IsUnlimited && !server.ExpiresAtUtc.HasValue)
                return true;

            if (!server.ExpiresAtUtc.HasValue)
                return true;

            if (local.IsUnlimited && server.ExpiresAtUtc.Value < new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                return true;

            if (local.ExpiresAtUtc.HasValue && local.ExpiresAtUtc.Value > server.ExpiresAtUtc.Value)
                return true;

            return false;
        }

        private static async Task<bool> EnforceVersionPolicyAsync(RemotePolicy? policy)
        {
            if (policy == null)
                return true;

            var currentVersion = AppSettingsService.CurrentAppVersion;
            var requiresMinimumVersion = PolicyService.IsCurrentVersionBelowMinimum(currentVersion);
            var requiresForcedUpdate = policy.ForceUpdate
                && !string.IsNullOrWhiteSpace(policy.RecommendedVersion)
                && PolicyService.CompareVersions(currentVersion, policy.RecommendedVersion) < 0;

            if (requiresMinimumVersion || requiresForcedUpdate)
            {
                if (Interlocked.Exchange(ref _versionPolicyEnforcementActive, 1) == 1)
                    return false;

                var dispatcher = Current?.Dispatcher;
                if (dispatcher == null)
                    return false;

                await dispatcher.InvokeAsync(() =>
                {
                    var requiredVersion = requiresMinimumVersion
                        ? policy.MinimumSupportedVersion
                        : policy.RecommendedVersion;
                    var reason = requiresMinimumVersion
                        ? Res("PolicyVersionUnsupported", "Ця версія програми більше не підтримується сервером.")
                        : Res("PolicyForceUpdateRequired", "Адміністратор вимагає оновити програму перед подальшою роботою.");
                    var adminMessage = string.IsNullOrWhiteSpace(policy.AdminMessage)
                        ? string.Empty
                        : $"\n\n{policy.AdminMessage.Trim()}";
                    var currentLine = string.Format(Res("PolicyCurrentVersionFmt", "Поточна версія: {0}"), currentVersion);
                    var requiredLine = string.Format(Res("PolicyRequiredVersionFmt", "Потрібна версія: {0}"), requiredVersion);
                    var closeLine = Res("PolicyVersionWillClose", "Програма буде закрита. Після оновлення її можна відкрити знову.");

                    AppMessageBox.Show(
                        $"{reason}\n\n{currentLine}\n{requiredLine}{adminMessage}\n\n{closeLine}",
                        "Agency Contractor",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    Current?.Shutdown();
                });

                return false;
            }

            if (!string.IsNullOrWhiteSpace(policy.RecommendedVersion)
                && PolicyService.CompareVersions(currentVersion, policy.RecommendedVersion) < 0
                && !string.Equals(_recommendedVersionPromptedFor, policy.RecommendedVersion, StringComparison.OrdinalIgnoreCase))
            {
                _recommendedVersionPromptedFor = policy.RecommendedVersion;
                var dispatcher = Current?.Dispatcher;
                if (dispatcher != null)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        ToastService.Instance.Warning(
                            string.Format(
                                Res("PolicyUpdateRecommendedFmt", "Адміністратор рекомендує оновити програму до версії {0}. Поточна версія: {1}."),
                                policy.RecommendedVersion,
                                currentVersion));
                    });
                }
            }

            return true;
        }

        private static string Res(string key, string fallback)
        {
            return Current?.TryFindResource(key) as string ?? fallback;
        }
    }
}
