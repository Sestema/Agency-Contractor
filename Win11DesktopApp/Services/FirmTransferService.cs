using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    /// <summary>One person whose profile or salaries belong to the firm.</summary>
    public sealed class FirmTransferPerson
    {
        public OtherWorkspacePerson Source { get; init; } = new();

        /// <summary>The person is not in this firm any more: only their time in it is taken, into the archive.</summary>
        public bool IsFormer { get; init; }

        /// <summary>Where the same person already is in the current folder. Empty when nowhere.</summary>
        public string AlreadyInFirm { get; init; } = string.Empty;

        /// <summary>Set when the very same record came here earlier with another firm: it is used instead of a second copy.</summary>
        public string ExistingFolder { get; init; } = string.Empty;

        public bool IsIncluded { get; set; } = true;

        public bool GoesToArchive => IsFormer || Source.IsArchived;
        public bool NeedsDecision => ExistingFolder.Length == 0 && (IsFormer || AlreadyInFirm.Length > 0);

        internal string NewId { get; set; } = string.Empty;
        internal string NewFolder { get; set; } = string.Empty;
    }

    public sealed record FirmTransferMonth(int Year, int Month, int People, decimal Hours, decimal Net, decimal Expenses);

    public sealed class FirmTransferResult
    {
        public int People { get; init; }
        public int Months { get; init; }
        public List<string> Warnings { get; } = new();
    }

    /// <summary>Everything that was read about one firm of the other folder. Nothing is changed while reading.</summary>
    public sealed class FirmTransferPlan
    {
        public string SourceRoot { get; init; } = string.Empty;
        public EmployerCompany Company { get; init; } = new();
        public List<FirmTransferPerson> People { get; init; } = new();
        public int TemplateCount { get; init; }

        /// <summary>Files that OneDrive has to download first.</summary>
        public int NotDownloadedCount { get; internal set; }

        /// <summary>Why the firm cannot be moved. Empty when it can.</summary>
        public string Problem { get; internal set; } = string.Empty;

        internal HashSet<string> FirmNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, List<DbRow>> Tables { get; init; } = new();
        internal List<(int Year, int Month, List<DbRow> Entries, List<DbRow> Expenses)> SalaryMonths { get; init; } = new();

        /// <summary>Month totals without the people who were unticked.</summary>
        public List<FirmTransferMonth> GetMonths() => SalaryMonths
            .Select(month =>
            {
                var entries = month.Entries.Where(IsTaken).ToList();
                return new FirmTransferMonth(month.Year, month.Month, entries.Count,
                    entries.Sum(row => row.Number("hours_worked")),
                    entries.Sum(row => row.Number("saved_net_salary")),
                    month.Expenses.Sum(row => row.Number("amount")));
            })
            .OrderBy(month => month.Year).ThenBy(month => month.Month)
            .ToList();

        internal bool IsTaken(DbRow row) => FindPerson(row)?.IsIncluded != false;

        internal FirmTransferPerson? FindPerson(DbRow row)
        {
            var id = row.Text("employee_id");
            var byId = id.Length > 0 ? People.FirstOrDefault(person => Same(person.Source.Data.UniqueId, id)) : null;
            if (byId != null)
                return byId;

            // Other PCs keep the folder under another path, only its name is the same everywhere.
            var folder = LastPart(row.Text("employee_folder"));
            return folder.Length > 0 ? People.FirstOrDefault(person => Same(Path.GetFileName(person.Source.Folder), folder)) : null;
        }

        internal static string LastPart(string path) => path.Replace('/', '\\').TrimEnd('\\').Split('\\')[^1];

        private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A database row by column name, so rows can be copied without naming every column.</summary>
    internal sealed class DbRow : Dictionary<string, object?>
    {
        public DbRow() : base(StringComparer.OrdinalIgnoreCase) { }
        public DbRow(DbRow other) : base(other, StringComparer.OrdinalIgnoreCase) { }

        public string Text(string column) =>
            TryGetValue(column, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;

        public decimal Number(string column) =>
            decimal.TryParse(Text(column), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    /// <summary>
    /// Moves one firm with its people, templates and salaries from another workspace folder into the current one.
    /// The other folder is only read (from copies of its databases); at the very end the firm is hidden there.
    /// </summary>
    public sealed class FirmTransferService
    {
        private static readonly string[] AppTables =
            { "custom_salary_fields", "salary_history", "advances", "accommodations", "activity_log", "archive_log", "employee_history" };

        private readonly FolderService _folderService;
        private readonly CompanyService _companyService;
        private readonly LocalDbService _localDbService;
        private readonly SalaryDbService _salaryDbService;
        private readonly EmployeeIndexDbService _employeeIndexDbService;
        private readonly SharedOperationLockService _lockService;
        private readonly OtherWorkspaceEmployeeService _otherWorkspaceService;
        private readonly AppDataStorageFactory _storageFactory;
        private readonly EmployeeService _employeeService;
        private readonly FinanceService _financeService;

        public FirmTransferService(
            FolderService folderService,
            CompanyService companyService,
            LocalDbService localDbService,
            SalaryDbService salaryDbService,
            EmployeeIndexDbService employeeIndexDbService,
            SharedOperationLockService lockService,
            OtherWorkspaceEmployeeService otherWorkspaceService,
            AppDataStorageFactory storageFactory,
            EmployeeService employeeService,
            FinanceService financeService)
        {
            _folderService = folderService;
            _companyService = companyService;
            _localDbService = localDbService;
            _salaryDbService = salaryDbService;
            _employeeIndexDbService = employeeIndexDbService;
            _lockService = lockService;
            _otherWorkspaceService = otherWorkspaceService;
            _storageFactory = storageFactory;
            _employeeService = employeeService;
            _financeService = financeService;
        }

        /// <summary>Folders a firm can be taken from. Empty for staff logins and for the PostgreSQL storage.</summary>
        public IReadOnlyList<WorkspaceItem> GetSources() =>
            _storageFactory.IsSqliteMode ? _otherWorkspaceService.GetOtherWorkspaces() : Array.Empty<WorkspaceItem>();

        // ============ READING ============

        public static List<EmployerCompany> ReadFirms(string sourceRoot)
        {
            using var temp = new TempFolder();
            CopyDatabase(Path.Combine(sourceRoot, "SQLite", "core.db"), temp.Path);
            var json = ReadTable(Path.Combine(temp.Path, "core.db"), "app_database").FirstOrDefault()?.Text("payload_json");
            var database = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<DatabaseRoot>(json);
            return (database?.Companies ?? new List<EmployerCompany>())
                .OrderBy(company => company.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public FirmTransferPlan ReadPlan(string sourceRoot, Guid companyId)
        {
            var firms = ReadFirms(sourceRoot);
            var company = firms.First(firm => firm.Id == companyId);
            var names = CollectFirmNames(company, firms);

            using var temp = new TempFolder();
            var sqlite = Path.Combine(sourceRoot, "SQLite");
            CopyDatabase(Path.Combine(sqlite, "app.db"), temp.Path);
            var tables = AppTables.ToDictionary(table => table, table => ReadTable(Path.Combine(temp.Path, "app.db"), table));

            var months = new List<(int Year, int Month, List<DbRow> Entries, List<DbRow> Expenses)>();
            foreach (var (year, month, path) in FindMonthDatabases(Path.Combine(sqlite, "Vyplaty")))
            {
                CopyDatabase(path, temp.Path);
                var copy = Path.Combine(temp.Path, Path.GetFileName(path));
                var entries = ReadTable(copy, "salary_entries").Where(row => names.Contains(row.Text("firm_name").Trim())).ToList();
                var expenses = ReadTable(copy, "salary_expenses").Where(row => names.Contains(row.Text("firm_name").Trim())).ToList();
                if (entries.Count + expenses.Count > 0)
                    months.Add((year, month, entries, expenses));
            }

            var everyone = OtherWorkspaceEmployeeService.ReadEveryone(sourceRoot);
            var companyFolder = Path.Combine(sourceRoot, FolderService.NormalizeFolderName(company.Name));
            var firmRows = months.SelectMany(month => month.Entries)
                .Concat(tables["salary_history"].Where(row => names.Contains(row.Text("firm_name").Trim())))
                .ToList();

            var plan = new FirmTransferPlan
            {
                SourceRoot = sourceRoot,
                Company = company,
                FirmNames = names,
                Tables = tables,
                SalaryMonths = months,
                People = FindPeople(everyone.People, company, names, firmRows),
                TemplateCount = CountTemplates(companyFolder)
            };
            plan.NotDownloadedCount = CountNotDownloaded(companyFolder)
                + plan.People.Where(person => person.GoesToArchive).Sum(person => CountNotDownloaded(person.Source.Folder));
            foreach (var month in months)
            {
                // A person may have an old row under an earlier folder name. The program shows the newest one.
                var newest = month.Entries
                    .OrderByDescending(row => row.Text("updated_at"), StringComparer.Ordinal)
                    .DistinctBy(row => (row.Text("firm_name").Trim().ToUpperInvariant(),
                        plan.FindPerson(row)?.Source.Folder ?? row.Text("employee_id") + row.Text("employee_folder")))
                    .ToList();
                month.Entries.RemoveAll(row => !newest.Contains(row));
            }
            plan.Problem = everyone.UnreadableCount > 0
                ? string.Format(L("FirmMoveUnreadableFmt"), everyone.UnreadableCount)
                : FindTargetProblem(plan);
            return plan;
        }

        /// <summary>Current and earlier names of the firm, without names that another firm uses now.</summary>
        private static HashSet<string> CollectFirmNames(EmployerCompany company, List<EmployerCompany> firms)
        {
            var others = firms.Where(firm => firm.Id != company.Id).Select(firm => firm.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (company.NameHistory ?? new List<CompanyNamePeriod>())
                .Where(period => period.ToYear > 0)
                .Select(period => period.Name?.Trim() ?? string.Empty)
                .Where(name => name.Length > 0 && !others.Contains(name))
                .Append(company.Name.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private List<FirmTransferPerson> FindPeople(
            List<OtherWorkspacePerson> everyone, EmployerCompany company, HashSet<string> names, List<DbRow> firmRows)
        {
            var firmFolder = FolderService.NormalizeFolderName(company.Name);
            var ids = firmRows.Select(row => row.Text("employee_id")).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folders = firmRows.Where(row => row.Text("employee_id").Length == 0)
                .Select(row => FirmTransferPlan.LastPart(row.Text("employee_folder"))).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var here = _employeeIndexDbService.GetAllEmployeeRows()
                .Select(row => (Row: row, Keys: OtherWorkspaceEmployeeService.IdentityKeys(new EmployeeData
                {
                    FirstName = row.FirstName, LastName = row.LastName, BirthDate = row.BirthDate, PassportNumber = row.PassportNumber
                }).ToList()))
                .ToList();

            var result = new List<FirmTransferPerson>();
            // Working people first: an older archive entry may carry the same id.
            foreach (var person in everyone.OrderBy(person => person.IsArchived).ThenBy(person => person.FullName, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!person.IsArchived && person.Data.IsArchived)
                    continue; // what is left of a folder that was already archived

                var belongs = person.IsArchived
                    ? names.Contains(person.FirmName.Trim())
                    : string.Equals(person.FirmFolderName, firmFolder, StringComparison.OrdinalIgnoreCase);
                var id = person.Data.UniqueId ?? string.Empty;
                var worked = id.Length > 0 && ids.Contains(id) || folders.Contains(Path.GetFileName(person.Folder));
                if (!belongs && (!worked || result.Any(other => id.Length > 0 && other.Source.Data.UniqueId == id)))
                    continue;

                var keys = OtherWorkspaceEmployeeService.IdentityKeys(person.Data).ToHashSet();
                var match = here.FirstOrDefault(item => item.Keys.Any(keys.Contains)).Row;
                var sameRecord = id.Length > 0 ? here.FirstOrDefault(item => item.Row.UniqueId == id).Row : null;
                result.Add(new FirmTransferPerson
                {
                    Source = person,
                    IsFormer = !belongs,
                    AlreadyInFirm = match == null ? string.Empty : match.IsArchived ? L("FirmMoveInArchive") : match.FirmName,
                    ExistingFolder = !belongs && sameRecord != null ? Path.Combine(_folderService.RootPath, sameRecord.EmployeeFolder) : string.Empty
                });
            }
            return result;
        }

        /// <summary>The firm must be completely new here: salaries of two firms are never mixed.</summary>
        private string FindTargetProblem(FirmTransferPlan plan)
        {
            var taken = _companyService.Companies.FirstOrDefault(company =>
                plan.FirmNames.Contains(company.Name.Trim())
                || (company.NameHistory ?? new List<CompanyNamePeriod>()).Any(period => plan.FirmNames.Contains(period.Name?.Trim() ?? string.Empty)));
            if (taken != null)
                return string.Format(L("FirmMoveNameTakenFmt"), taken.Name);

            var folder = _folderService.GetCompanyFolder(plan.Company.Name);
            if (Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
                return string.Format(L("FirmMoveFolderTakenFmt"), Path.GetFileName(folder));

            foreach (var (year, month, _) in _salaryDbService.EnumerateMonthDatabases().ToList())
            {
                using var connection = _salaryDbService.OpenMonthConnectionForRead(year, month);
                var rows = ReadTable(connection, "salary_entries").Concat(ReadTable(connection, "salary_expenses"));
                if (rows.Any(row => plan.FirmNames.Contains(row.Text("firm_name").Trim())))
                    return string.Format(L("FirmMoveSalariesTakenFmt"), $"{month:D2}.{year}");
            }
            return string.Empty;
        }

        // ============ MOVING ============

        /// <summary>Call on the UI thread. Either everything is moved, or the current folder stays as it was.</summary>
        public async Task<FirmTransferResult> MoveAsync(FirmTransferPlan plan, IProgress<string>? progress = null)
        {
            var company = JsonSerializer.Deserialize<EmployerCompany>(JsonSerializer.Serialize(plan.Company))!;
            company.Id = Guid.NewGuid(); // staff permissions and statistics of the old folder must not point here
            company.HiddenFromYear = 0;
            company.HiddenFromMonth = 0;
            company.LastModified = DateTime.Now;

            await Task.Run(() => CopyAll(plan, progress));
            progress?.Report(L("FirmMoveFinishing"));
            await _companyService.AddCompanyAsync(company, company.Agency);

            var result = new FirmTransferResult
            {
                People = plan.People.Count(person => person.IsIncluded),
                Months = plan.SalaryMonths.Count
            };
            await Task.Run(() =>
            {
                Try(result, "FirmMoveListWarning", () =>
                {
                    if (new CoreDbService(_folderService).LoadDatabase()?.Companies.Any(item => item.Id == company.Id) != true)
                        throw new IOException("The firm list is saved later.");
                });
                // The firm is here already: a problem below is reported, but it does not take the firm away.
                Try(result, "FirmMoveIndexWarning", () =>
                {
                    foreach (var person in plan.People.Where(person => person.IsIncluded && person.ExistingFolder.Length == 0))
                        _employeeService.SyncEmployeeIndexForFolder(person.NewFolder, company.Name);
                    _financeService.BuildEmployeeIdIndex();
                    _financeService.InvalidatePaymentsCache();
                });
                Try(result, "FirmMoveVacanciesWarning", () => CopyVacancies(plan));
                Try(result, "FirmMoveHideWarning", () => HideInSource(plan));
            });
            LoggingService.LogInfo("FirmTransferService.Move", $"Firm moved: people={result.People}, months={result.Months}, warnings={result.Warnings.Count}.");
            return result;
        }

        private static void Try(FirmTransferResult result, string warningKey, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("FirmTransferService." + warningKey, ex.Message);
                result.Warnings.Add(L(warningKey));
            }
        }

        internal void CopyAll(FirmTransferPlan plan, IProgress<string>? progress)
        {
            using var transferLock = _lockService.TryAcquire("firm-transfer", TimeSpan.FromSeconds(5))
                ?? throw new InvalidOperationException(L("FirmMoveBusy"));

            plan.Problem = FindTargetProblem(plan);
            if (plan.Problem.Length > 0)
                throw new InvalidOperationException(plan.Problem);

            var undo = new Stack<Action>();
            try
            {
                CopyFiles(plan, progress, undo);
                progress?.Report(L("FirmMoveSalaries"));
                CopySalaries(plan, undo);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("FirmTransferService.CopyAll", ex);
                while (undo.Count > 0)
                {
                    try { undo.Pop()(); }
                    catch (Exception undoEx) { LoggingService.LogError("FirmTransferService.Undo", undoEx); }
                }
                throw;
            }
        }

        private void CopyFiles(FirmTransferPlan plan, IProgress<string>? progress, Stack<Action> undo)
        {
            var sourceCompany = Path.Combine(plan.SourceRoot, FolderService.NormalizeFolderName(plan.Company.Name));
            var targetCompany = _folderService.GetCompanyFolder(plan.Company.Name);
            var language = _folderService.FolderLanguageCode;
            var employeesFolder = Path.Combine(targetCompany, FolderNames.GetEmployeesFolder(language));
            var archiveFolder = _folderService.GetArchiveFolder();
            var usedIds = _employeeIndexDbService.GetAllEmployeeRows().Select(row => row.UniqueId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            undo.Push(() => DeleteFolder(targetCompany));
            Directory.CreateDirectory(employeesFolder);

            // Everything of the firm except its people: templates, payment papers, own folders.
            if (Directory.Exists(sourceCompany))
            {
                foreach (var file in Directory.GetFiles(sourceCompany))
                    CopyFile(file, Path.Combine(targetCompany, Path.GetFileName(file)));
                foreach (var folder in Directory.GetDirectories(sourceCompany))
                {
                    var name = Path.GetFileName(folder);
                    if (FolderNames.AllEmployeesFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        continue;
                    if (FolderNames.AllPaymentFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        name = FolderNames.GetPaymentFolder(language);
                    CopyFolder(folder, Path.Combine(targetCompany, name));
                }
            }

            var done = 0;
            var included = plan.People.Where(person => person.IsIncluded).ToList();
            foreach (var person in included)
            {
                progress?.Report(string.Format(L("FirmMovePeopleFmt"), ++done, included.Count));
                if (person.ExistingFolder.Length > 0)
                {
                    person.NewId = person.Source.Data.UniqueId ?? string.Empty;
                    person.NewFolder = person.ExistingFolder;
                    continue;
                }

                var target = UniqueFolder(Path.Combine(person.GoesToArchive ? archiveFolder : employeesFolder, Path.GetFileName(person.Source.Folder)));
                undo.Push(() => DeleteFolder(target));
                CopyFolder(person.Source.Folder, target);

                var oldId = person.Source.Data.UniqueId ?? string.Empty;
                person.NewFolder = target;
                person.NewId = oldId.Length > 0 && usedIds.Add(oldId) ? oldId : Guid.NewGuid().ToString();
                usedIds.Add(person.NewId);
                if (person.IsFormer || person.NewId != oldId)
                    UpdateProfile(plan, person);
            }
        }

        private static void UpdateProfile(FirmTransferPlan plan, FirmTransferPerson person)
        {
            var path = Path.Combine(person.NewFolder, "employee.json");
            var data = SafeFileService.ReadJson<EmployeeData>(path) ?? throw new IOException(path);
            data.UniqueId = person.NewId;
            if (person.IsFormer)
            {
                // Only the time in this firm comes along, as a finished job.
                data.FirmHistory = (data.FirmHistory ?? new List<FirmHistoryEntry>())
                    .Where(entry => plan.FirmNames.Contains(entry.FirmName?.Trim() ?? string.Empty)).ToList();
                var last = data.FirmHistory.LastOrDefault();
                var lastMonth = plan.SalaryMonths.Where(month => month.Entries.Any(row => plan.FindPerson(row) == person))
                    .Select(month => new DateTime(month.Year, month.Month, 1)).DefaultIfEmpty().Max();
                data.StartDate = last?.StartDate ?? string.Empty;
                data.EndDate = !string.IsNullOrWhiteSpace(last?.EndDate) ? last!.EndDate
                    : lastMonth == default ? string.Empty : lastMonth.AddMonths(1).AddDays(-1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                data.IsArchived = true;
                data.ArchivedFromFirm = plan.Company.Name;
                data.Status = "Dismissed";
            }
            SafeFileService.WriteJsonAtomic(path, data);
        }

        private void CopySalaries(FirmTransferPlan plan, Stack<Action> undo)
        {
            _localDbService.EnsureInitialized();
            var backupFolder = Path.Combine(_folderService.GetBackupsFolder(), "FirmTransfers",
                $"{DateTime.Now:yyyyMMdd-HHmmss}-{FolderService.NormalizeFolderName(plan.Company.Name)}");
            Directory.CreateDirectory(backupFolder);

            var columns = BuildColumns(plan);
            foreach (var month in plan.SalaryMonths)
            {
                var path = _salaryDbService.ResolveMonthDbPath(month.Year, month.Month);
                using var connection = _salaryDbService.OpenMonthConnection(month.Year, month.Month);
                Backup(connection, Path.Combine(backupFolder, Path.GetFileName(path)));
                using var transaction = connection.BeginTransaction();

                var entryIds = new List<object>();
                foreach (var row in month.Entries.Where(plan.IsTaken))
                {
                    var copy = MapRow(plan, row, absolutePath: true);
                    copy["custom_values"] = MapColumnIds(row.Text("custom_values"), columns.Ids);
                    copy.Remove("id");
                    entryIds.Add(Insert(connection, transaction, "salary_entries", copy));
                }
                var expenseIds = new List<object>();
                foreach (var row in month.Expenses)
                {
                    var copy = new DbRow(row) { ["id"] = Guid.NewGuid().ToString() };
                    Insert(connection, transaction, "salary_expenses", copy);
                    expenseIds.Add(copy["id"]!);
                }
                transaction.Commit();

                undo.Push(() =>
                {
                    using var undoConnection = _salaryDbService.OpenMonthConnection(month.Year, month.Month);
                    using var undoTransaction = undoConnection.BeginTransaction();
                    Delete(undoConnection, undoTransaction, "salary_entries", entryIds);
                    Delete(undoConnection, undoTransaction, "salary_expenses", expenseIds);
                    undoTransaction.Commit();
                });

                var written = ReadTable(connection, "salary_entries").Where(row => plan.FirmNames.Contains(row.Text("firm_name").Trim())).ToList();
                var expected = month.Entries.Where(plan.IsTaken).ToList();
                if (written.Count != expected.Count
                    || written.Sum(row => row.Number("hours_worked")) != expected.Sum(row => row.Number("hours_worked"))
                    || written.Sum(row => row.Number("saved_net_salary")) != expected.Sum(row => row.Number("saved_net_salary")))
                    throw new InvalidOperationException(string.Format(L("FirmMoveCheckFailedFmt"), $"{month.Month:D2}.{month.Year}"));
            }

            using var app = _localDbService.OpenConnection();
            Backup(app, Path.Combine(backupFolder, "app.db"));
            using var appTransaction = app.BeginTransaction();
            foreach (var field in columns.New)
                Insert(app, appTransaction, "custom_salary_fields", field);

            foreach (var table in AppTables.Where(table => table != "custom_salary_fields"))
            {
                foreach (var row in plan.Tables[table].Where(row => BelongsToFirm(plan, table, row) && plan.IsTaken(row)))
                {
                    var copy = MapRow(plan, row, absolutePath: table is "activity_log" or "archive_log" or "employee_history");
                    if (table is "archive_log" or "employee_history")
                        copy.Remove("id");
                    else if (table != "activity_log") // other log rows refer to these ids
                        copy["id"] = Guid.NewGuid().ToString();
                    if (table == "salary_history")
                        copy["custom_values_json"] = MapColumnIds(row.Text("custom_values_json"), columns.Ids);
                    Insert(app, appTransaction, table, copy, orIgnore: table == "activity_log");
                }
            }
            appTransaction.Commit(); // the last step: nothing after it can fail and need an undo
        }

        private static bool BelongsToFirm(FirmTransferPlan plan, string table, DbRow row)
        {
            var person = plan.FindPerson(row);
            if (table == "employee_history")
                return person != null && person.ExistingFolder.Length == 0
                    && (!person.IsFormer || plan.FirmNames.Contains(row.Text("firm_name").Trim()));

            if (table is not ("advances" or "accommodations"))
                return plan.FirmNames.Contains(row.Text("firm_name").Trim());

            var firm = row.Text("company_id").Trim();
            return plan.FirmNames.Contains(firm)
                // Not tied to any firm: it goes with the person, unless they work somewhere else now.
                || (firm.Length == 0 || firm == FinanceConstants.GlobalKey) && person is { IsFormer: false };
        }

        private DbRow MapRow(FirmTransferPlan plan, DbRow row, bool absolutePath)
        {
            var copy = new DbRow(row);
            var person = plan.FindPerson(row);
            var oldFolder = row.Text("employee_folder");
            if (person != null && copy.ContainsKey("employee_id"))
                copy["employee_id"] = person.NewId;
            if (oldFolder.Length > 0 || person != null)
            {
                // People deleted long ago have no folder any more, but their salaries still count.
                var folder = person?.NewFolder ?? Path.Combine(
                    _folderService.GetCompanyFolder(plan.Company.Name),
                    FolderNames.GetEmployeesFolder(_folderService.FolderLanguageCode),
                    FirmTransferPlan.LastPart(oldFolder));
                copy["employee_folder"] = absolutePath ? folder : Path.GetRelativePath(_folderService.RootPath, folder);
            }
            return copy;
        }

        /// <summary>
        /// Salary columns the firm really uses. A column that exists here with the same name and sign is reused,
        /// the others are added for this firm only.
        /// </summary>
        private (Dictionary<string, string> Ids, List<DbRow> New) BuildColumns(FirmTransferPlan plan)
        {
            var used = plan.SalaryMonths.SelectMany(month => month.Entries).Select(row => row.Text("custom_values"))
                .Concat(plan.Tables["salary_history"].Where(row => plan.FirmNames.Contains(row.Text("firm_name").Trim())).Select(row => row.Text("custom_values_json")))
                .SelectMany(ParseColumnValues).Where(pair => pair.Value != 0m).Select(pair => pair.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var here = _localDbService.GetCustomSalaryFields();
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var added = new List<DbRow>();
            foreach (var field in plan.Tables["custom_salary_fields"].Where(field => used.Contains(field.Text("id"))))
            {
                var same = here.FirstOrDefault(existing => existing.FirmName == FinanceConstants.AllFirmsKey
                    && string.Equals(existing.Name?.Trim(), field.Text("name").Trim(), StringComparison.OrdinalIgnoreCase)
                    && (int)existing.Operation == (int)field.Number("operation"));
                if (same != null)
                {
                    ids[field.Text("id")] = same.Id;
                    continue;
                }

                var copy = new DbRow(field)
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["firm_name"] = plan.Company.Name,
                    ["order_index"] = here.Select(existing => existing.Order).DefaultIfEmpty(-1).Max() + 1 + added.Count
                };
                if (here.Any(existing => existing.IsQrTransfer))
                    copy["is_qr_transfer"] = 0; // only one column may feed the QR payment
                ids[field.Text("id")] = copy.Text("id");
                added.Add(copy);
            }
            return (ids, added);
        }

        private static Dictionary<string, decimal> ParseColumnValues(string json) =>
            string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<Dictionary<string, decimal>>(json) ?? new();

        private static string MapColumnIds(string json, Dictionary<string, string> ids)
        {
            var result = new Dictionary<string, decimal>();
            foreach (var (id, value) in ParseColumnValues(json))
            {
                var key = ids.GetValueOrDefault(id, id);
                result[key] = result.GetValueOrDefault(key) + value;
            }
            return JsonSerializer.Serialize(result);
        }

        private void CopyVacancies(FirmTransferPlan plan)
        {
            var source = new VacancyService(() => plan.SourceRoot);
            var target = new VacancyService(_folderService);
            var existing = target.GetAll().Select(vacancy => vacancy.Id).ToHashSet();
            foreach (var vacancy in source.GetAll().Where(vacancy => plan.FirmNames.Contains(vacancy.FirmName.Trim()) && !existing.Contains(vacancy.Id)))
                target.Save(vacancy);

            var note = source.GetFirmNote(plan.Company.Name);
            if (!string.IsNullOrWhiteSpace(note))
                target.SaveFirmNote(plan.Company.Name, note);
        }

        /// <summary>The firm stays in the other folder as a copy, but nobody keeps working in it there by mistake.</summary>
        private static void HideInSource(FirmTransferPlan plan)
        {
            using var temp = new TempFolder();
            var settings = new AppSettingsService(temp.Path, suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = plan.SourceRoot;
            var persistence = new PersistenceService(settings, new FolderService(settings));
            var database = persistence.LoadDatabase();
            settings.Settings.LanguageCode = database.Settings.LanguageCode;
            settings.Settings.SelectedCompanyId = database.Settings.SelectedCompanyId;

            var company = database.Companies.First(item => item.Id == plan.Company.Id);
            if (company.HiddenFromYear > 0)
                return;
            company.HiddenFromYear = DateTime.Today.Year;
            company.HiddenFromMonth = DateTime.Today.Month;
            persistence.SaveDatabase(database.Companies);

            if (ReadFirms(plan.SourceRoot).First(item => item.Id == plan.Company.Id).HiddenFromYear == 0)
                throw new IOException("The other folder did not save the change.");
        }

        // ============ FILES ============

        private static void CopyFolder(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                CopyFile(file, Path.Combine(target, Path.GetFileName(file)));
            foreach (var folder in Directory.GetDirectories(source))
                CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }

        private static void CopyFile(string source, string target)
        {
            SafeFileService.CopyFile(source, target);
            File.SetAttributes(target, FileAttributes.Normal);
            if (new FileInfo(target).Length != new FileInfo(source).Length)
                throw new IOException(string.Format(L("FirmMoveFileFmt"), Path.GetFileName(source)));
        }

        private static void DeleteFolder(string folder)
        {
            if (Directory.Exists(folder))
                RetryHelper.Execute(() => Directory.Delete(folder, recursive: true));
        }

        private static string UniqueFolder(string path)
        {
            var result = path;
            for (var number = 2; Directory.Exists(result); number++)
                result = $"{path} ({number})";
            return result;
        }

        private static int CountTemplates(string companyFolder)
        {
            var index = FolderNames.AllTemplatesFolderNames.Select(name => Path.Combine(companyFolder, name, "index.json")).FirstOrDefault(File.Exists);
            return index == null ? 0 : SafeFileService.ReadJsonShared<List<JsonElement>>(index)?.Count ?? 0;
        }

        private static int CountNotDownloaded(string folder)
        {
            const FileAttributes recallOnDataAccess = (FileAttributes)0x400000;
            return Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Count(file => (file.Attributes & recallOnDataAccess) != 0)
                : 0;
        }

        // ============ DATABASES ============

        private static IEnumerable<(int Year, int Month, string Path)> FindMonthDatabases(string folder)
        {
            if (!Directory.Exists(folder))
                return Array.Empty<(int, int, string)>();

            var found = new List<(int Year, int Month, string Path)>();
            foreach (var path in Directory.GetFiles(folder, "salary_*.db"))
            {
                var parts = Path.GetFileNameWithoutExtension(path).Split('_');
                if (parts.Length >= 3 && int.TryParse(parts[1], out var year) && int.TryParse(parts[2], out var month))
                    found.Add((year, month, path));
            }
            var twice = found.GroupBy(item => (item.Year, item.Month)).FirstOrDefault(group => group.Count() > 1);
            if (twice != null)
                throw new InvalidOperationException(string.Format(L("FirmMoveTwoMonthsFmt"), $"{twice.Key.Month:D2}.{twice.Key.Year}"));
            return found;
        }

        /// <summary>The other folder's databases are never opened, only copied (with changes not merged yet).</summary>
        private static void CopyDatabase(string path, string targetFolder)
        {
            if (!File.Exists(path))
                return;
            try
            {
                foreach (var file in new[] { path, path + "-wal" }.Where(File.Exists))
                {
                    using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var target = File.Create(Path.Combine(targetFolder, Path.GetFileName(file)));
                    source.CopyTo(target);
                }
            }
            catch (IOException ex)
            {
                throw new IOException(string.Format(L("FirmMoveFileFmt"), Path.GetFileName(path)), ex);
            }
        }

        private static List<DbRow> ReadTable(string path, string table)
        {
            if (!File.Exists(path))
                return new List<DbRow>();
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            return ReadTable(connection, table);
        }

        private static List<DbRow> ReadTable(SqliteConnection connection, string table)
        {
            var rows = new List<DbRow>();
            if (GetColumns(connection, null, table).Count == 0)
                return rows;
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table};";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new DbRow();
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }

        private static HashSet<string> GetColumns(SqliteConnection connection, SqliteTransaction? transaction, string table)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"PRAGMA table_info({table});";
            using var reader = command.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                columns.Add(reader.GetString(1));
            return columns;
        }

        private static object Insert(SqliteConnection connection, SqliteTransaction transaction, string table, DbRow row, bool orIgnore = false)
        {
            var known = GetColumns(connection, transaction, table);
            var columns = row.Keys.Where(known.Contains).ToList();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"INSERT {(orIgnore ? "OR IGNORE " : "")}INTO {table} ({string.Join(", ", columns)}) " +
                $"VALUES ({string.Join(", ", columns.Select((_, i) => "@p" + i))}); SELECT last_insert_rowid();";
            for (var i = 0; i < columns.Count; i++)
                command.Parameters.AddWithValue("@p" + i, row[columns[i]] ?? DBNull.Value);
            return command.ExecuteScalar()!;
        }

        private static void Delete(SqliteConnection connection, SqliteTransaction transaction, string table, List<object> ids)
        {
            foreach (var id in ids)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DELETE FROM {table} WHERE id = @id;";
                command.Parameters.AddWithValue("@id", id);
                command.ExecuteNonQuery();
            }
        }

        private static void Backup(SqliteConnection connection, string path)
        {
            using var backup = new SqliteConnection($"Data Source={path};Pooling=False");
            backup.Open();
            connection.BackupDatabase(backup);
        }

        private static string L(string key) => Application.Current?.TryFindResource(key) as string ?? key;

        private sealed class TempFolder : IDisposable
        {
            public string Path { get; } = Directory.CreateTempSubdirectory("AgencyFirmMove").FullName;

            public void Dispose()
            {
                try { Directory.Delete(Path, recursive: true); }
                catch (Exception ex) { LoggingService.LogWarning("FirmTransferService.TempFolder", ex.Message); }
            }
        }
    }
}
