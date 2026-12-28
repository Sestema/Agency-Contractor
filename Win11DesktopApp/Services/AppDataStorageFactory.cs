using System;

namespace Win11DesktopApp.Services
{
    public sealed class AppDataStorageFactory
    {
        private readonly AppSettingsService _settingsService;
        private readonly FolderService _folderService;
        private readonly CoreDbService _coreDbService;
        private readonly LocalDbService _localDbService;
        private readonly SalaryDbService _salaryDbService;
        private readonly bool _isPostgresRuntimeActiveAtStartup;

        public AppDataStorageFactory(
            AppSettingsService settingsService,
            FolderService folderService,
            CoreDbService coreDbService,
            LocalDbService localDbService,
            SalaryDbService salaryDbService)
        {
            _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
            _folderService = folderService ?? throw new ArgumentNullException(nameof(folderService));
            _coreDbService = coreDbService ?? throw new ArgumentNullException(nameof(coreDbService));
            _localDbService = localDbService ?? throw new ArgumentNullException(nameof(localDbService));
            _salaryDbService = salaryDbService ?? throw new ArgumentNullException(nameof(salaryDbService));
            _isPostgresRuntimeActiveAtStartup = IsPostgresEnabled;
        }

        public bool IsSqliteMode => !IsPostgresEnabled;

        public bool IsPostgresRuntimeActiveAtStartup => _isPostgresRuntimeActiveAtStartup;

        public ICoreDatabaseStorage CreateCoreDatabaseStorage()
        {
            if (ServerWorkspace.Current is { Person: not null } session)
                return new ServerFirmsStorage(session);

            if (IsPostgresEnabled)
                return new PostgresCoreDatabaseStorage(_settingsService);

            return new SqliteCoreDatabaseStorage(_coreDbService);
        }

        public IFinanceMonthPaymentsStorage CreateMonthPaymentsStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresFinanceMonthPaymentsStorage(_settingsService);

            return new SqliteFinanceMonthPaymentsStorage(_salaryDbService);
        }

        public IFinanceAdvancesStorage CreateAdvancesStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresFinanceAdvancesStorage(_settingsService, _folderService);

            return new SqliteFinanceAdvancesStorage(_localDbService);
        }

        /// <summary>
        /// Renames firm name/folder references in supporting finance tables
        /// (advances, accommodations, custom fields, salary reports, history paths).
        /// Month salary entries are handled separately by <see cref="CreateMonthPaymentsStorage"/>.
        /// </summary>
        public int RenameSupportingFirmReferences(
            string oldName,
            string newName,
            string oldCompanyFolder,
            string newCompanyFolder)
        {
            if (IsPostgresEnabled)
            {
                return PostgresAppFirmRename.Rename(
                    _settingsService,
                    _folderService,
                    oldName,
                    newName,
                    oldCompanyFolder,
                    newCompanyFolder);
            }

            return _localDbService.RenameCurrentFirmReferences(
                oldName,
                newName,
                oldCompanyFolder,
                newCompanyFolder);
        }

        public IFinanceCustomFieldsStorage CreateCustomFieldsStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresFinanceCustomFieldsStorage(_settingsService);

            return new SqliteFinanceCustomFieldsStorage(_localDbService);
        }

        public IFinanceReportsStorage CreateReportsStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresFinanceReportsStorage(_settingsService, _folderService);

            return new SqliteFinanceReportsStorage(_localDbService);
        }

        public IFinanceSalaryHistoryStorage CreateSalaryHistoryStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresFinanceSalaryHistoryStorage(_settingsService, _folderService);

            return new SqliteFinanceSalaryHistoryStorage(_localDbService);
        }

        public IActivityLogStorage CreateActivityLogStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresActivityLogStorage(_settingsService);

            return new SqliteActivityLogStorage(_localDbService);
        }

        public IArchiveLogStorage CreateArchiveLogStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresArchiveLogStorage(_settingsService);

            return new SqliteArchiveLogStorage(_localDbService);
        }

        public IEmployeeHistoryStorage CreateEmployeeHistoryStorage()
        {
            if (IsPostgresEnabled)
                return new PostgresEmployeeHistoryStorage(_settingsService);

            return new SqliteEmployeeHistoryStorage(_localDbService);
        }

        /// <summary>PostgreSQL is only the database of the agency server. A folder always has its own SQLite files.</summary>
        internal static bool IsPostgresEnabled => ServerWorkspace.IsActive;
    }
}
