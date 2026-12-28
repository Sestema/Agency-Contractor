using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;
using Win11DesktopApp.Converters;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    public sealed class ArchiveEmployeeResult
    {
        public string ArchiveFolder { get; init; } = string.Empty;
        public string OperationId { get; init; } = string.Empty;
        public bool SourceCleanupDeferred { get; init; }
        public bool Success => !string.IsNullOrEmpty(ArchiveFolder);
    }

    public sealed class RestoreEmployeeResult
    {
        public string RestoredFolder { get; init; } = string.Empty;
        public string OperationId { get; init; } = string.Empty;
        public bool Success => !string.IsNullOrEmpty(RestoredFolder);
    }

    public sealed class UndoArchiveResult
    {
        public string RestoredFolder { get; init; } = string.Empty;
        public string UndoOperationId { get; init; } = string.Empty;
        public bool Success => !string.IsNullOrEmpty(RestoredFolder);
    }

    public class EmployeeService
    {
        private readonly AppSettingsService _appSettingsService;
        private readonly TagCatalogService _tagCatalogService;
        private readonly FolderService _folderService;
        private readonly LocalDbService? _localDbService;
        private readonly IArchiveLogStorage? _archiveLogStorage;
        private readonly IEmployeeHistoryStorage? _employeeHistoryStorage;
        private readonly EmployeeIndexDbService? _employeeIndexDbService;
        private readonly CurrentProfileService _currentProfileService;
        private readonly AdminMirrorSyncService? _adminMirrorSyncService;
        private FinanceService? _financeService;
        private readonly CompanyService? _companyService;
        private bool _useLocalDbArchiveLog;
        private bool _useLocalDbHistory;
        private static readonly SemaphoreSlim _historyLock = new(1, 1);
        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
        private static readonly TimeSpan EmployeeListCacheTtl = TimeSpan.FromSeconds(10);
        private const long SlowEmployeeIndexLoadMs = 500;
        private readonly object _employeeListCacheLock = new();
        private readonly Dictionary<string, EmployeeListCacheEntry> _employeeListCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _indexRowCacheLock = new();
        private Dictionary<string, EmployeeIndexRow>? _indexRowsByFolder;
        private DateTime _indexRowsCachedAtUtc;
        private readonly Dictionary<string, object> _employeeListLoadLocks = new(StringComparer.OrdinalIgnoreCase);
        private int _sessionEmployeeIndexIntegrityRan;
        private readonly object _firmsLightIndexCheckedLock = new();
        private readonly HashSet<string> _firmsLightIndexCheckedThisSession = new(StringComparer.OrdinalIgnoreCase);

        private sealed class EmployeeListCacheEntry
        {
            public DateTime CreatedAtUtc { get; init; }
            public List<EmployeeSummary> Employees { get; init; } = new();
        }

        public EmployeeService(
            AppSettingsService appSettingsService,
            TagCatalogService tagCatalogService,
            FolderService folderService,
            LocalDbService? localDbService = null,
            EmployeeIndexDbService? employeeIndexDbService = null,
            CurrentProfileService? currentProfileService = null,
            AdminMirrorSyncService? adminMirrorSyncService = null,
            FinanceService? financeService = null,
            CompanyService? companyService = null,
            AppDataStorageFactory? storageFactory = null)
        {
            _appSettingsService = appSettingsService;
            _tagCatalogService = tagCatalogService;
            _folderService = folderService;
            _localDbService = localDbService;
            _archiveLogStorage = storageFactory?.CreateArchiveLogStorage()
                ?? (_localDbService == null ? null : new SqliteArchiveLogStorage(_localDbService));
            _employeeHistoryStorage = storageFactory?.CreateEmployeeHistoryStorage()
                ?? (_localDbService == null ? null : new SqliteEmployeeHistoryStorage(_localDbService));
            _employeeIndexDbService = employeeIndexDbService;
            _currentProfileService = currentProfileService ?? throw new InvalidOperationException("CurrentProfileService is not initialized.");
            _adminMirrorSyncService = adminMirrorSyncService;
            _financeService = financeService;
            _companyService = companyService;
            _useLocalDbArchiveLog = _archiveLogStorage != null;
            _useLocalDbHistory = _employeeHistoryStorage != null;
            CleanupStaleTempFolders();
        }

        internal void InitializeFinanceService(FinanceService financeService)
        {
            _financeService = financeService ?? throw new InvalidOperationException("FinanceService is not initialized.");
        }

        private static T? ReadJson<T>(string path)
        {
            return SafeFileService.ReadJson<T>(path, _jsonOptions, System.Text.Encoding.UTF8);
        }

        private static T ReadJsonOrDefault<T>(string path, T fallback)
        {
            return SafeFileService.ReadJsonOrDefault(path, fallback, _jsonOptions, System.Text.Encoding.UTF8);
        }

        private static void WriteJsonAtomic<T>(string path, T value)
        {
            SafeFileService.WriteJsonAtomic(path, value, _jsonOptions, System.Text.Encoding.UTF8);
        }

        private static void CleanupStaleTempFolders()
        {
            try
            {
                var wizardRoot = Path.Combine(Path.GetTempPath(), "AgencyContractor", "EmployeeWizard");
                if (!Directory.Exists(wizardRoot)) return;
                foreach (var dir in Directory.GetDirectories(wizardRoot))
                {
                    try { Directory.Delete(dir, true); }
                    catch (Exception ex) { LoggingService.LogWarning("EmployeeService.CleanupStaleTempFolders", ex.Message); }
                }
            }
            catch (Exception ex) { LoggingService.LogError("EmployeeService.CleanupStaleTempFolders", ex); }
        }

        public string CreateTempFolder()
        {
            var root = Path.Combine(Path.GetTempPath(), "AgencyContractor", "EmployeeWizard", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Debug.WriteLine($"EmployeeService.CreateTempFolder: {root}");
            return root;
        }

        public void CleanupTempFolder(string tempFolder)
        {
            if (!Directory.Exists(tempFolder)) return;

            try
            {
                foreach (var file in Directory.GetFiles(tempFolder, "*", SearchOption.AllDirectories))
                {
                    try { SafeFileService.DeleteFile(file); }
                    catch (Exception ex) { LoggingService.LogWarning("EmployeeService.CleanupTempFolder", ex.Message); }
                }

                Directory.Delete(tempFolder, true);
            }
            catch
            {
                // Schedule a delayed retry on a background thread
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(3000);
                    try
                    {
                        if (Directory.Exists(tempFolder))
                            Directory.Delete(tempFolder, true);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("EmployeeService.CleanupTempFolder",
                            $"Deferred cleanup failed, will be cleaned on next startup: {ex.Message}");
                    }
                });
            }
        }

        public EmployeeDocumentTemp PrepareTempDocument(string sourcePath, string tempFolder, string baseName)
        {
            var ext = Path.GetExtension(sourcePath).ToLower();
            var temp = new EmployeeDocumentTemp { OriginalExtension = ext };
            Debug.WriteLine($"EmployeeService.PrepareTempDocument: {sourcePath} -> {tempFolder} ({ext})");

            try
            {
                if (!File.Exists(sourcePath))
                {
                    LoggingService.LogWarning("PrepareTempDocument", $"Source file not found: {sourcePath}");
                    return temp;
                }

                if (ext == ".pdf")
                {
                    var destPdf = Path.Combine(tempFolder, $"{baseName}.pdf");
                    SafeFileService.CopyFile(sourcePath, destPdf);
                    temp.PdfPath = destPdf;
                    temp.IsPdf = true;
                    return temp;
                }

                var destImage = Path.Combine(tempFolder, $"{baseName}.jpg");
                ConvertImageToJpg(sourcePath, destImage);
                temp.ImagePath = destImage;
                temp.IsPdf = false;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.PrepareTempDocument", ex);
            }
            return temp;
        }

        public List<string> RenderPdfPages(string pdfPath, string tempFolder, string baseName, int? maxPages = null)
        {
            var result = new List<string>();
            try
            {
                using var docReader = DocLib.Instance.GetDocReader(ServerWorkspace.LocalPath(pdfPath), new PageDimensions(2));
                int pageCount = docReader.GetPageCount();
                int pagesToRender = maxPages.HasValue
                    ? Math.Min(pageCount, Math.Max(0, maxPages.Value))
                    : pageCount;

                for (int i = 0; i < pagesToRender; i++)
                {
                    using var pageReader = docReader.GetPageReader(i);
                    var rawBytes = pageReader.GetImage();
                    var width = pageReader.GetPageWidth();
                    var height = pageReader.GetPageHeight();

                    if (width <= 0 || height <= 0) continue;

                    var stride = width * 4;
                    var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, rawBytes, stride);
                    bmp.Freeze();

                    var pagePath = Path.Combine(tempFolder, $"{baseName}_page{i + 1}.png");
                    using var fs = new FileStream(pagePath, FileMode.Create);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    encoder.Save(fs);

                    result.Add(pagePath);
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.RenderPdfPages", ex);
            }
            return result;
        }

        public string SaveEmployee(string firmName, EmployeeData data, EmployeeDocumentTemp passport, EmployeeDocumentTemp visa, EmployeeDocumentTemp insurance, string photoPath,
            EmployeeDocumentTemp? idCardFront = null, EmployeeDocumentTemp? idCardBack = null, EmployeeDocumentTemp? workPermit = null, EmployeeDocumentTemp? passportPage2 = null,
            EmployeeDocumentTemp? visaPage2 = null)
        {
            var employeesFolder = _folderService.GetEmployeesFolder(firmName);
            if (string.IsNullOrEmpty(employeesFolder))
            {
                Debug.WriteLine("EmployeeService.SaveEmployee: employees folder path is empty");
                LoggingService.LogWarning("EmployeeService.SaveEmployee", $"Employees folder path is empty for firm '{firmName}'");
                return string.Empty;
            }

            string employeeFolder = string.Empty;
            var employeeFolderExisted = false;

            try
            {
                Directory.CreateDirectory(employeesFolder);

                employeeFolder = ResolveEmployeeFolder(employeesFolder, data);
                employeeFolderExisted = Directory.Exists(employeeFolder);
                Directory.CreateDirectory(employeeFolder);

                data.Files.Passport = SaveDocument(passport, employeeFolder, $"{data.FirstName} {data.LastName} - Pass");

                var isIdCard = data.VisaDocType == "id_card";
                var visaFileName = isIdCard ? $"{data.FirstName} {data.LastName} - Carta 1" : $"{data.FirstName} {data.LastName} - Viza";
                data.Files.Visa = SaveDocument(visa, employeeFolder, visaFileName);

                if (isIdCard)
                    data.Files.VisaPage2 = SaveDocument(visaPage2, employeeFolder, $"{data.FirstName} {data.LastName} - Carta 2");

                var insName = string.IsNullOrWhiteSpace(data.InsuranceCompanyShort) ? "Insurance" : data.InsuranceCompanyShort;
                data.Files.Insurance = SaveDocument(insurance, employeeFolder, $"{data.FirstName} {data.LastName} - {insName}");

                data.Files.WorkPermit = SaveDocument(workPermit, employeeFolder, $"{data.FirstName} {data.LastName} - Povolení k práci");
                data.Files.PassportPage2 = SaveDocument(passportPage2, employeeFolder, $"{data.FirstName} {data.LastName} - Pass Page2");

                if (!string.IsNullOrEmpty(photoPath))
                {
                    if (!File.Exists(photoPath))
                    {
                        LoggingService.LogWarning("EmployeeService.SaveEmployee",
                            $"Photo file not found: {photoPath}");
                    }
                    else
                    {
                        var photoDest = Path.Combine(employeeFolder, $"{data.FirstName} {data.LastName} - Photo.jpg");
                        SafeFileService.CopyFile(photoPath, photoDest);
                        data.Files.Photo = Path.GetFileName(photoDest);
                    }
                }

                RepairEmployeeProfile(employeeFolder, data, firmName);

                if (!SaveEmployeeData(employeeFolder, data, notifyUser: false))
                {
                    if (!employeeFolderExisted)
                        TryDeleteIncompleteEmployeeFolder(employeeFolder);
                    return string.Empty;
                }

                _tagCatalogService.AddTagsForEmployee(firmName, data);
                LoggingService.LogInfo("EmployeeService", $"Employee saved: {data.FirstName} {data.LastName} in {firmName}");
                Debug.WriteLine($"EmployeeService.SaveEmployee: saved to {employeeFolder}");
                return employeeFolder;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.SaveEmployee", ex);
                if (!employeeFolderExisted && !string.IsNullOrWhiteSpace(employeeFolder))
                    TryDeleteIncompleteEmployeeFolder(employeeFolder);
                return string.Empty;
            }
        }

        public IReadOnlyList<EmployeeDuplicateMatch> FindPossibleDuplicates(string firstName, string lastName, string? passportNumber)
        {
            if (_employeeIndexDbService == null)
            {
                LoggingService.LogWarning(
                    "EmployeeService.FindPossibleDuplicates",
                    "Employee index is not configured; skipping duplicate check.");
                return Array.Empty<EmployeeDuplicateMatch>();
            }

            try
            {
                return _employeeIndexDbService.FindPossibleDuplicates(firstName, lastName, passportNumber);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning(
                    "EmployeeService.FindPossibleDuplicates",
                    $"Duplicate check skipped because index is unavailable: {ex.Message}");
                return Array.Empty<EmployeeDuplicateMatch>();
            }
        }

        public List<EmployeeSummary> GetEmployeesForFirm(string firmName)
            => GetEmployeesForFirm(firmName, allowIndexRepair: true);

        /// <param name="allowIndexRepair">
        /// false = only read (dashboard): a stale index is not rewritten, the list comes from the
        /// profile files instead and the repair stays for the next normal load.
        /// </param>
        public List<EmployeeSummary> GetEmployeesForFirm(string firmName, bool allowIndexRepair)
        {
            var stopwatch = Stopwatch.StartNew();
            var employeesFolder = _folderService.GetEmployeesFolder(firmName);
            if (string.IsNullOrEmpty(employeesFolder))
            {
                Debug.WriteLine("EmployeeService.GetEmployeesForFirm: employees folder path is empty");
                return new List<EmployeeSummary>();
            }

            if (!Directory.Exists(employeesFolder))
            {
                if (TryGetEmployeesFromIndexWhenFolderUnavailable(
                    "EmployeeService.GetEmployeesForFirm",
                    firmName,
                    employeesFolder,
                    out var indexEmployees))
                {
                    return indexEmployees;
                }

                Debug.WriteLine($"EmployeeService.GetEmployeesForFirm: missing folder {employeesFolder}");
                return new List<EmployeeSummary>();
            }

            if (TryGetCachedEmployeesForFirm(firmName, out var cachedEmployees))
                return cachedEmployees;

            var firmLoadLock = GetEmployeeListLoadLock(firmName);
            lock (firmLoadLock)
            {
                if (TryGetCachedEmployeesForFirm(firmName, out cachedEmployees))
                    return cachedEmployees;

                if (_employeeIndexDbService != null)
                {
                    try
                    {
                        var rows = _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
                        if (rows.Count > 0)
                        {
                            // Read-only load: a stale index is read from files, not repaired.
                            if (!allowIndexRepair && ShouldRebuildEmployeeIndexForFirm(rows, employeesFolder, out var readOnlyReason))
                            {
                                LoggingService.LogInfo("EmployeeService.GetEmployeesForFirm",
                                    $"Read-only load for '{firmName}': {readOnlyReason}. Using profile files, index left as is.");
                                var fromFiles = GetEmployeesForFirmFromFiles(firmName, employeesFolder);
                                StoreEmployeesForFirmCache(firmName, fromFiles);
                                return fromFiles;
                            }

                            // 1c: light count vs folders at most once per firm per session.
                            // 1b: on mismatch repair this firm only (never global DELETE ALL).
                            if (allowIndexRepair
                                && TryConsumeLightIndexCheckForFirm(firmName)
                                && ShouldRebuildEmployeeIndexForFirm(rows, employeesFolder, out var reason))
                            {
                                rows = TryRepairEmployeeIndexForFirm(
                                    "EmployeeService.GetEmployeesForFirm",
                                    firmName,
                                    reason,
                                    removeOrphans: false);
                                if (rows.Count == 0)
                                    throw new InvalidOperationException("Employee index firm repair returned no rows.");
                            }

                            var employees = rows
                                .Select(BuildSummaryFromIndexRow)
                                .ToList();
                            LogSlowEmployeeIndexLoad("EmployeeService.GetEmployeesForFirm", firmName, employees.Count, stopwatch.ElapsedMilliseconds);
                            StoreEmployeesForFirmCache(firmName, employees);
                            return employees;
                        }

                        if (!HasAnyEmployeeFolders(employeesFolder))
                            return new List<EmployeeSummary>();

                        if (!allowIndexRepair)
                        {
                            var fromFiles = GetEmployeesForFirmFromFiles(firmName, employeesFolder);
                            StoreEmployeesForFirmCache(firmName, fromFiles);
                            return fromFiles;
                        }

                        var repairedRows = TryRepairEmployeeIndexForFirm(
                            "EmployeeService.GetEmployeesForFirm",
                            firmName,
                            "index returned no rows while employee folders exist",
                            removeOrphans: false);
                        if (repairedRows.Count > 0)
                        {
                            var employees = repairedRows
                                .Select(BuildSummaryFromIndexRow)
                                .ToList();
                            StoreEmployeesForFirmCache(firmName, employees);
                            return employees;
                        }
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("EmployeeService.GetEmployeesForFirm",
                            $"Employee index read failed for '{firmName}', falling back to file scan. {ex.Message}");
                    }
                }

                var fileScanEmployees = GetEmployeesForFirmFromFiles(firmName, employeesFolder);
                LoggingService.LogWarning("EmployeeService.GetEmployeesForFirm",
                    $"Loaded {fileScanEmployees.Count} employees for '{firmName}' by file scan in {stopwatch.ElapsedMilliseconds} ms. Employee index was not used.");
                StoreEmployeesForFirmCache(firmName, fileScanEmployees);
                return fileScanEmployees;
            }
        }

        public (List<EmployeeSummary> Employees, string Status) GetEmployeesForFirmWithStatus(string firmName)
        {
            var stopwatch = Stopwatch.StartNew();
            var employeesFolder = _folderService.GetEmployeesFolder(firmName);
            if (string.IsNullOrEmpty(employeesFolder))
            {
                return (new List<EmployeeSummary>(), "RootFolderNotSet");
            }

            if (!Directory.Exists(employeesFolder))
            {
                if (TryGetEmployeesFromIndexWhenFolderUnavailable(
                    "EmployeeService.GetEmployeesForFirmWithStatus",
                    firmName,
                    employeesFolder,
                    out var indexEmployees))
                {
                    return (indexEmployees, "EmployeesFolderMissing");
                }

                return (new List<EmployeeSummary>(), "EmployeesFolderMissing");
            }

            // Same in-memory TTL cache as GetEmployeesForFirm (10s, invalidated on mutations).
            if (TryGetCachedEmployeesForFirm(firmName, out var cachedEmployees))
                return (cachedEmployees, "Ok");

            var firmLoadLock = GetEmployeeListLoadLock(firmName);
            lock (firmLoadLock)
            {
                if (TryGetCachedEmployeesForFirm(firmName, out cachedEmployees))
                    return (cachedEmployees, "Ok");

                if (_employeeIndexDbService != null)
                {
                    try
                    {
                        var rows = _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
                        if (rows.Count > 0)
                        {
                            if (TryConsumeLightIndexCheckForFirm(firmName)
                                && ShouldRebuildEmployeeIndexForFirm(rows, employeesFolder, out var reason))
                            {
                                rows = TryRepairEmployeeIndexForFirm(
                                    "EmployeeService.GetEmployeesForFirmWithStatus",
                                    firmName,
                                    reason,
                                    removeOrphans: false);
                                if (rows.Count == 0)
                                    throw new InvalidOperationException("Employee index firm repair returned no rows.");
                            }

                            var employees = rows.Select(BuildSummaryFromIndexRow).ToList();
                            LogSlowEmployeeIndexLoad("EmployeeService.GetEmployeesForFirmWithStatus", firmName, employees.Count, stopwatch.ElapsedMilliseconds);
                            StoreEmployeesForFirmCache(firmName, employees);
                            return (employees, "Ok");
                        }

                        if (!HasAnyEmployeeFolders(employeesFolder))
                            return (new List<EmployeeSummary>(), "NoEmployees");

                        var repairedRows = TryRepairEmployeeIndexForFirm(
                            "EmployeeService.GetEmployeesForFirmWithStatus",
                            firmName,
                            "index returned no rows while employee folders exist",
                            removeOrphans: false);
                        if (repairedRows.Count > 0)
                        {
                            var employees = repairedRows.Select(BuildSummaryFromIndexRow).ToList();
                            StoreEmployeesForFirmCache(firmName, employees);
                            return (employees, "Ok");
                        }
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("EmployeeService.GetEmployeesForFirmWithStatus",
                            $"Employee index read failed for '{firmName}', falling back to file scan. {ex.Message}");
                    }
                }

                var fileScanResult = GetEmployeesForFirmWithStatusFromFiles(firmName, employeesFolder);
                LoggingService.LogWarning("EmployeeService.GetEmployeesForFirmWithStatus",
                    $"Loaded {fileScanResult.Employees.Count} employees for '{firmName}' by file scan in {stopwatch.ElapsedMilliseconds} ms. Employee index was not used. Status: {fileScanResult.Status}.");
                if (string.Equals(fileScanResult.Status, "Ok", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileScanResult.Status, "NoEmployees", StringComparison.OrdinalIgnoreCase))
                {
                    StoreEmployeesForFirmCache(firmName, fileScanResult.Employees);
                }

                return fileScanResult;
            }
        }

        private bool TryGetEmployeesFromIndexWhenFolderUnavailable(
            string source,
            string firmName,
            string employeesFolder,
            out List<EmployeeSummary> employees)
        {
            employees = new List<EmployeeSummary>();
            if (_employeeIndexDbService == null)
                return false;

            try
            {
                var rows = _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
                if (rows.Count == 0)
                    return false;

                employees = rows.Select(BuildSummaryFromIndexRow).ToList();
                LoggingService.LogWarning(source,
                    $"Employees folder is missing ('{employeesFolder}'). Showing {employees.Count} employees for '{firmName}' from index without disk repair.");
                return true;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning(source,
                    $"Employees folder is missing ('{employeesFolder}') and index read failed for '{firmName}'. {ex.Message}");
                return false;
            }
        }

        private void LogSlowEmployeeIndexLoad(string module, string firmName, int count, long elapsedMs)
        {
            if (elapsedMs < SlowEmployeeIndexLoadMs)
                return;

            var storageName = _employeeIndexDbService?.ActiveStorageDisplay ?? "employee";
            LoggingService.LogWarning(module,
                $"Slow {storageName} index load: {count} employees for '{firmName}' in {elapsedMs} ms.");
        }

        private bool TryGetCachedEmployeesForFirm(string firmName, out List<EmployeeSummary> employees)
        {
            employees = new List<EmployeeSummary>();
            var cacheKey = NormalizeFirmCacheKey(firmName);
            if (string.IsNullOrWhiteSpace(cacheKey))
                return false;

            lock (_employeeListCacheLock)
            {
                if (!_employeeListCache.TryGetValue(cacheKey, out var entry))
                    return false;

                if (DateTime.UtcNow - entry.CreatedAtUtc > EmployeeListCacheTtl)
                {
                    _employeeListCache.Remove(cacheKey);
                    return false;
                }

                employees = CloneEmployeeSummaries(entry.Employees);
                return true;
            }
        }

        private object GetEmployeeListLoadLock(string firmName)
        {
            var cacheKey = NormalizeFirmCacheKey(firmName);
            if (string.IsNullOrWhiteSpace(cacheKey))
                return _employeeListCacheLock;

            lock (_employeeListCacheLock)
            {
                if (!_employeeListLoadLocks.TryGetValue(cacheKey, out var loadLock))
                {
                    loadLock = new object();
                    _employeeListLoadLocks[cacheKey] = loadLock;
                }

                return loadLock;
            }
        }

        private void StoreEmployeesForFirmCache(string firmName, List<EmployeeSummary> employees)
        {
            var cacheKey = NormalizeFirmCacheKey(firmName);
            if (string.IsNullOrWhiteSpace(cacheKey))
                return;

            lock (_employeeListCacheLock)
            {
                _employeeListCache[cacheKey] = new EmployeeListCacheEntry
                {
                    CreatedAtUtc = DateTime.UtcNow,
                    Employees = CloneEmployeeSummaries(employees)
                };
            }
        }

        private void InvalidateEmployeeListCache(string? firmName = null)
        {
            lock (_employeeListCacheLock)
            {
                if (string.IsNullOrWhiteSpace(firmName))
                {
                    _employeeListCache.Clear();
                    return;
                }

                _employeeListCache.Remove(NormalizeFirmCacheKey(firmName));
            }
        }

        public void InvalidateEmployeesCache(string? firmName = null)
            => InvalidateEmployeeListCache(firmName);

        private static string NormalizeFirmCacheKey(string? firmName)
        {
            return (firmName ?? string.Empty).Trim();
        }

        private static List<EmployeeSummary> CloneEmployeeSummaries(IEnumerable<EmployeeSummary> employees)
        {
            return employees.Select(CloneEmployeeSummary).ToList();
        }

        private static EmployeeSummary CloneEmployeeSummary(EmployeeSummary source)
        {
            return new EmployeeSummary
            {
                UniqueId = source.UniqueId,
                FirstName = source.FirstName,
                LastName = source.LastName,
                FullName = source.FullName,
                PositionTitle = source.PositionTitle,
                StartDate = source.StartDate,
                ParsedStartDate = source.ParsedStartDate,
                EndDate = source.EndDate,
                ContractType = source.ContractType,
                Gender = source.Gender,
                PhotoPath = source.PhotoPath,
                HasPhoto = source.HasPhoto,
                HasPassport = source.HasPassport,
                HasVisa = source.HasVisa,
                HasInsurance = source.HasInsurance,
                PassportNumber = source.PassportNumber,
                VisaNumber = source.VisaNumber,
                InsuranceNumber = source.InsuranceNumber,
                EmployeeFolder = source.EmployeeFolder,
                FirmName = source.FirmName,
                PassportExpiry = source.PassportExpiry,
                VisaExpiry = source.VisaExpiry,
                InsuranceExpiry = source.InsuranceExpiry,
                PassportSeverity = source.PassportSeverity,
                VisaSeverity = source.VisaSeverity,
                IsVisaExpiryOfPassportPage2 = source.IsVisaExpiryOfPassportPage2,
                InsuranceSeverity = source.InsuranceSeverity,
                WorkPermitSeverity = source.WorkPermitSeverity,
                Status = source.Status,
                Phone = source.Phone,
                Email = source.Email,
                BankAccountNumber = source.BankAccountNumber,
                BankName = source.BankName,
                EmployeeType = source.EmployeeType,
                WorkPermitName = source.WorkPermitName,
                WorkPermitExpiry = source.WorkPermitExpiry
            };
        }

        /// <summary>
        /// Builds a fresh <see cref="EmployeeSummary"/> for one folder (after profile save)
        /// so list screens can patch a single row without reloading the whole firm.
        /// </summary>
        public EmployeeSummary? TryBuildEmployeeSummary(string firmName, string employeeFolder)
        {
            if (string.IsNullOrWhiteSpace(employeeFolder))
                return null;

            var data = LoadEmployeeData(employeeFolder);
            if (data == null)
                return null;

            return BuildSummary(firmName ?? string.Empty, employeeFolder, data);
        }

        public EmployeeData? LoadEmployeeData(string employeeFolder)
        {
            var jsonPath = Path.Combine(employeeFolder, "employee.json");
            if (!File.Exists(jsonPath)) return null;
            try
            {
                var data = ReadJson<EmployeeData>(jsonPath);
                if (data == null) return null;

                // Display-only. Never persist from Load: on OneDrive a read would race
                // another PC and AutoDiscover used to wipe scans that were not downloaded yet.
                NormalizeEducationInMemory(data);
                return data;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.LoadEmployeeData", ex);
                return null;
            }
        }

        /// <summary>
        /// In-memory profile repair (education, discover scans, stamp missing custom-doc firms).
        /// Does not write. Call from explicit Save / wizard create, never from Load.
        /// </summary>
        public bool RepairEmployeeProfile(string employeeFolder, EmployeeData data, string? currentFirmName = null)
        {
            if (data == null || string.IsNullOrWhiteSpace(employeeFolder))
                return false;

            var changed = NormalizeEducationInMemory(data);
            if (AutoDiscoverFiles(employeeFolder, data))
                changed = true;

            var currentFirm = currentFirmName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(currentFirm))
            {
                currentFirm = _adminMirrorSyncService?.InferFirmNameFromEmployeeFolder(employeeFolder)
                    ?? ResolveFirmNameForHistory(employeeFolder);
            }

            // Do not guess from folder path: parent.parent.Name is a disk name
            // (ABC_s.r.o. or workspace root for archive), not company.Name.
            var fallbackFirm = InferCustomDocumentFirm(data, currentFirm ?? string.Empty);
            if (AssignMissingCustomDocumentFirms(data, fallbackFirm))
                changed = true;

            return changed;
        }

        private static bool NormalizeEducationInMemory(EmployeeData data)
        {
            var normalizedEducationCode = EducationCatalog.NormalizeCode(data.HighestEducationCode);
            if (string.Equals(data.HighestEducationCode, normalizedEducationCode, StringComparison.Ordinal))
                return false;

            data.HighestEducationCode = normalizedEducationCode;
            return true;
        }

        /// <summary>
        /// Reads only the ignored and custom document entries, for the expiry scans that walk
        /// every employee of every company. Same as <see cref="LoadEmployeeData"/> this path
        /// never rewrites the file.
        /// </summary>
        public EmployeeExpiryDocuments? LoadEmployeeExpiryDocuments(string employeeFolder)
        {
            var data = ReadEmployeeDataUsingIndex(employeeFolder, null);
            if (data == null)
                return null;

            foreach (var doc in data.CustomDocuments ?? new List<CustomSignedDocument>())
                doc.IsFinished = CustomDocumentValidity.IsFinished(doc, data.IsArchived, data.FirmHistory);

            return new EmployeeExpiryDocuments
            {
                IgnoredDocuments = data.IgnoredDocuments ?? new Dictionary<string, string>(),
                CustomDocuments = data.CustomDocuments ?? new List<CustomSignedDocument>()
            };
        }

        public EmployeeData? LoadReportEmployeeData(string employeeFolder)
        {
            return ReadEmployeeDataUsingIndex(employeeFolder, null);
        }

        private EmployeeData? ReadEmployeeDataUsingIndex(string employeeFolder, string? firmNameHint)
        {
            if (string.IsNullOrWhiteSpace(employeeFolder))
                return null;

            var jsonPath = Path.Combine(employeeFolder, "employee.json");
            var fileExists = File.Exists(jsonPath);
            DateTime? jsonWriteUtc = null;
            if (fileExists)
            {
                try
                {
                    jsonWriteUtc = File.GetLastWriteTimeUtc(jsonPath);
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeeService.ReadEmployeeDataUsingIndex", ex.Message);
                }
            }

            var row = FindCachedIndexRow(employeeFolder);
            if (row != null && EmployeeIndexExtras.IsFresh(row, fileExists ? jsonWriteUtc : null))
                return EmployeeIndexExtras.ToEmployeeData(row);

            if (!fileExists)
                return null;

            try
            {
                var data = ReadJson<EmployeeData>(jsonPath);
                if (data == null)
                    return null;

                if (!string.IsNullOrWhiteSpace(data.UniqueId))
                {
                    var firmName = firmNameHint;
                    if (string.IsNullOrWhiteSpace(firmName))
                    {
                        firmName = data.IsArchived && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm)
                            ? data.ArchivedFromFirm
                            : row?.FirmName;
                    }

                    UpsertEmployeeIndex(employeeFolder, data, firmName);
                }

                return data;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.ReadEmployeeDataUsingIndex", ex);
                return null;
            }
        }

        private EmployeeIndexRow? FindCachedIndexRow(string employeeFolder)
        {
            if (_employeeIndexDbService == null || string.IsNullOrWhiteSpace(employeeFolder))
                return null;

            try
            {
                Dictionary<string, EmployeeIndexRow> map;
                lock (_indexRowCacheLock)
                {
                    if (_indexRowsByFolder == null || DateTime.UtcNow - _indexRowsCachedAtUtc > TimeSpan.FromSeconds(30))
                    {
                        var loaded = new Dictionary<string, EmployeeIndexRow>(StringComparer.OrdinalIgnoreCase);
                        foreach (var indexed in _employeeIndexDbService.GetAllEmployeeRows())
                        {
                            if (string.IsNullOrWhiteSpace(indexed.EmployeeFolder))
                                continue;
                            loaded[NormalizeEmployeeFolderKey(indexed.EmployeeFolder)] = indexed;
                        }

                        _indexRowsByFolder = loaded;
                        _indexRowsCachedAtUtc = DateTime.UtcNow;
                    }

                    map = _indexRowsByFolder;
                }

                map.TryGetValue(NormalizeEmployeeFolderKey(employeeFolder), out var row);
                return row;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.FindCachedIndexRow", ex.Message);
                return null;
            }
        }

        private void InvalidateIndexRowCache()
        {
            lock (_indexRowCacheLock)
                _indexRowsByFolder = null;
        }

        private void RememberIndexRow(EmployeeIndexRow row)
        {
            if (string.IsNullOrWhiteSpace(row.EmployeeFolder))
                return;

            lock (_indexRowCacheLock)
            {
                if (_indexRowsByFolder == null)
                    return;

                _indexRowsByFolder[NormalizeEmployeeFolderKey(row.EmployeeFolder)] = row;
            }
        }

        private static string NormalizeEmployeeFolderKey(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        internal static bool AutoDiscoverFiles(string employeeFolder, EmployeeData data)
        {
            if (!Directory.Exists(employeeFolder) || data.Files == null) return false;

            bool changed = false;

            // Never clear Files.* because File.Exists is false: on OneDrive that often
            // means "not downloaded yet", not "deleted". Clearing belongs to Replace/Delete.

            // Fix misassigned entries: visa-like file stored as insurance
            if (!string.IsNullOrEmpty(data.Files.Insurance))
            {
                var insLower = data.Files.Insurance.ToLowerInvariant();
                if (insLower.Contains("- vize") || insLower.Contains("- viza") || insLower.Contains("- visa") || insLower.Contains("- víza"))
                {
                    if (string.IsNullOrEmpty(data.Files.Visa))
                        data.Files.Visa = data.Files.Insurance;
                    data.Files.Insurance = "";
                    changed = true;
                }
            }

            bool needsScan = string.IsNullOrEmpty(data.Files.Passport)
                          || string.IsNullOrEmpty(data.Files.Visa)
                          || string.IsNullOrEmpty(data.Files.Insurance)
                          || string.IsNullOrEmpty(data.Files.Photo);
            if (!needsScan) return changed;

            var files = Directory.GetFiles(employeeFolder);
            var fullNameLower = $"{data.FirstName} {data.LastName}".ToLowerInvariant();

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                var nameLower = name.ToLowerInvariant();

                if (string.IsNullOrEmpty(data.Files.Passport) && !nameLower.Contains("page2")
                    && (nameLower.Contains("- pass.") || nameLower.Contains("- pass ")))
                {
                    data.Files.Passport = name;
                    changed = true;
                }
                else if (string.IsNullOrEmpty(data.Files.Visa)
                    && (nameLower.Contains("- viza.") || nameLower.Contains("- viza ")
                        || nameLower.Contains("- visa.") || nameLower.Contains("- visa ")
                        || nameLower.Contains("- vize.") || nameLower.Contains("- vize ")
                        || nameLower.Contains("- víza.") || nameLower.Contains("- víza ")))
                {
                    data.Files.Visa = name;
                    changed = true;
                }
                else if (string.IsNullOrEmpty(data.Files.Photo)
                    && (nameLower.Contains("- photo.") || nameLower.Contains("- photo ")
                        || nameLower.Contains("- foto.") || nameLower.Contains("- foto ")))
                {
                    data.Files.Photo = name;
                    changed = true;
                }
                else if (string.IsNullOrEmpty(data.Files.Insurance)
                    && !nameLower.Contains("- pass") && !nameLower.Contains("- viza")
                    && !nameLower.Contains("- visa") && !nameLower.Contains("- vize")
                    && !nameLower.Contains("- víza") && !nameLower.Contains("- photo")
                    && !nameLower.Contains("- foto") && !nameLower.Contains("- id ")
                    && !nameLower.Contains("- povolen") && !nameLower.Contains("work permit")
                    && !nameLower.EndsWith(".json") && !nameLower.EndsWith(".tmp")
                    && !nameLower.EndsWith(".bak") && !nameLower.EndsWith(".xlsx")
                    && !nameLower.EndsWith(".rtf")
                    && !nameLower.EndsWith(".docx")
                    && !nameLower.EndsWith(".pdf")
                    && !nameLower.EndsWith(".doc")
                    && nameLower.StartsWith(fullNameLower))
                {
                    data.Files.Insurance = name;
                    changed = true;
                }

                if (string.IsNullOrEmpty(data.Files.PassportPage2)
                    && (nameLower.Contains("- pass page2") || nameLower.Contains("- pass_page2")))
                {
                    data.Files.PassportPage2 = name;
                    changed = true;
                }
                if (string.IsNullOrEmpty(data.Files.WorkPermit)
                    && (nameLower.Contains("- povolen") || nameLower.Contains("work permit") || nameLower.Contains("workpermit") || nameLower.Contains("- workpermit")))
                {
                    data.Files.WorkPermit = name;
                    changed = true;
                }
            }

            if (changed)
                LoggingService.LogInfo("EmployeeService.AutoDiscoverFiles", $"Discovered files for {data.FirstName} {data.LastName}: P={data.Files.Passport}, V={data.Files.Visa}, I={data.Files.Insurance}, Ph={data.Files.Photo}, WP={data.Files.WorkPermit}");

            return changed;
        }

        public bool SaveEmployeeData(string employeeFolder, EmployeeData data, bool notifyUser = true)
        {
            if (string.IsNullOrWhiteSpace(employeeFolder))
            {
                LoggingService.LogWarning("EmployeeService.SaveEmployeeData", "Employee folder path is empty.");
                if (notifyUser)
                    NotifySaveFailure(Res("MsgProfileSaveFail"));
                return false;
            }

            if (data == null)
            {
                LoggingService.LogWarning("EmployeeService.SaveEmployeeData", $"Employee data is null for {employeeFolder}");
                if (notifyUser)
                    NotifySaveFailure(Res("MsgProfileSaveFail"));
                return false;
            }

            try
            {
                Directory.CreateDirectory(employeeFolder);
                if (string.IsNullOrWhiteSpace(data.UniqueId))
                    data.UniqueId = Guid.NewGuid().ToString();
                var jsonPath = Path.Combine(employeeFolder, "employee.json");
                // OneDrive often holds the file for a second or two while it syncs: wait and try again.
                RetryWhileFileBusy(() => WriteJsonAtomic(jsonPath, data), Thread.Sleep, jsonPath);
                // A recovery copy from an earlier failed save is out of date now.
                TryDeleteFile(Path.Combine(employeeFolder, "employee.recovery.json"));
                string? firmName = null;
                if (data.IsArchived && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm))
                    firmName = data.ArchivedFromFirm;
                else
                    firmName = _adminMirrorSyncService?.InferFirmNameFromEmployeeFolder(employeeFolder)
                        ?? ResolveFirmNameForHistory(employeeFolder);
                _adminMirrorSyncService?.EnqueueEmployeeUpsert(firmName, employeeFolder, data);
                UpsertEmployeeIndex(employeeFolder, data, firmName);
                return true;
            }
            catch (ServerRefusedException ex)
            {
                // Told even when the caller shows its own message: only this one says what to do.
                LoggingService.LogWarning("EmployeeService.SaveEmployeeData", ex.Message);
                NotifySaveFailure(ex is ServerChangedException ? Res("ServerCardChanged") : ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.SaveEmployeeData", ex);
                if (notifyUser)
                {
                    if (IsFileBusy(ex))
                        NotifySaveFailure(Res("MsgProfileFileBusy"));
                    else
                        NotifySaveFailure(Res("MsgProfileSaveFail"), ex.Message);
                }
                return false;
            }
        }

        /// <summary>Waits between the tries while the file is busy; about 2.5 seconds in total.</summary>
        internal static readonly int[] FileBusyRetryDelaysMs = { 250, 500, 750, 1000 };

        /// <summary>The file is held by another program (usually OneDrive) and could not be replaced.</summary>
        internal static bool IsFileBusy(Exception ex)
            => ex is SafeFileRecoveryException or IOException or UnauthorizedAccessException && ex is not ServerRefusedException;

        /// <summary>Runs the write; while the file is busy, waits and tries again a few times.</summary>
        internal static void RetryWhileFileBusy(Action write, Action<int> sleep, string pathForLog)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    write();
                    if (attempt > 0)
                        LoggingService.LogInfo("EmployeeService.RetryWhileFileBusy", $"Saved after {attempt} retries: {pathForLog}");
                    return;
                }
                catch (Exception ex) when (IsFileBusy(ex) && attempt < FileBusyRetryDelaysMs.Length)
                {
                    LoggingService.LogWarning("EmployeeService.RetryWhileFileBusy",
                        $"File busy, try {attempt + 1} of {FileBusyRetryDelaysMs.Length + 1}: {pathForLog} ({ex.Message})");
                    sleep(FileBusyRetryDelaysMs[attempt]);
                }
            }
        }

        public void SetIgnoredDocument(string employeeFolder, string docType, string untilDate)
        {
            var data = LoadEmployeeData(employeeFolder);
            if (data == null) return;
            data.IgnoredDocuments ??= new Dictionary<string, string>();
            data.IgnoredDocuments[docType] = untilDate;
            SaveEmployeeData(employeeFolder, data);
        }

        public bool SetCustomDocumentValidityClosed(
            string employeeFolder,
            string customDocumentId,
            string documentName,
            string expiryDate,
            string fileName,
            bool isClosed)
        {
            var data = LoadEmployeeData(employeeFolder);
            if (data?.CustomDocuments == null)
                return false;

            var doc = FindCustomDocument(data.CustomDocuments, customDocumentId, documentName, expiryDate, fileName);
            if (doc == null)
                return false;

            doc.IsClosed = isClosed;
            return SaveEmployeeData(employeeFolder, data);
        }

        public static bool AssignMissingCustomDocumentFirms(EmployeeData? data, string firmName)
        {
            if (data?.CustomDocuments == null || string.IsNullOrWhiteSpace(firmName))
                return false;

            var stamp = firmName.Trim();
            var changed = false;
            foreach (var doc in data.CustomDocuments)
            {
                if (!string.IsNullOrWhiteSpace(doc.FirmName))
                    continue;
                doc.FirmName = stamp;
                changed = true;
            }

            return changed;
        }

        public static string InferCustomDocumentFirm(EmployeeData? data, string currentFirmName)
        {
            var current = currentFirmName?.Trim() ?? string.Empty;
            if (data == null)
                return current;

            var previous = (data.FirmHistory ?? new List<FirmHistoryEntry>())
                .Select(entry => entry.FirmName?.Trim())
                .Where(name => !string.IsNullOrWhiteSpace(name)
                    && !string.Equals(name, current, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (previous.Count > 0)
                return previous[previous.Count - 1]!;

            var archivedFrom = data.ArchivedFromFirm?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(archivedFrom)
                && !string.Equals(archivedFrom, current, StringComparison.OrdinalIgnoreCase))
                return archivedFrom;

            return current;
        }

        private static CustomSignedDocument? FindCustomDocument(
            List<CustomSignedDocument> docs,
            string customDocumentId,
            string documentName,
            string expiryDate,
            string fileName)
        {
            if (!string.IsNullOrWhiteSpace(customDocumentId))
            {
                var byId = docs.FirstOrDefault(d =>
                    string.Equals(d.Id, customDocumentId, StringComparison.Ordinal));
                if (byId != null)
                    return byId;
            }

            return docs.FirstOrDefault(d =>
                string.Equals(d.Name, documentName, StringComparison.Ordinal) &&
                string.Equals(d.ExpiryDate ?? string.Empty, expiryDate ?? string.Empty, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(fileName)
                    || string.Equals(d.FileName, fileName, StringComparison.OrdinalIgnoreCase)));
        }

        public void ClearIgnoredDocument(string employeeFolder, string docType)
        {
            var data = LoadEmployeeData(employeeFolder);
            if (data == null) return;
            data.IgnoredDocuments ??= new Dictionary<string, string>();
            data.IgnoredDocuments.Remove(docType);
            SaveEmployeeData(employeeFolder, data);
        }

        public bool IsDocumentIgnored(string employeeFolder, string docType)
        {
            var data = LoadEmployeeData(employeeFolder);
            if (data?.IgnoredDocuments == null) return false;
            if (!data.IgnoredDocuments.TryGetValue(docType, out var untilStr)) return false;
            return IsIgnoredUntilActive(untilStr);
        }

        internal static bool IsIgnoredUntilActive(string? untilStr)
        {
            var until = DateParsingHelper.TryParseDate(untilStr ?? string.Empty);
            return until != null && DateTime.Now <= until.Value;
        }

        public string? GetIgnoredUntil(string employeeFolder, string docType)
        {
            var data = LoadEmployeeData(employeeFolder);
            if (data?.IgnoredDocuments == null) return null;
            data.IgnoredDocuments.TryGetValue(docType, out var val);
            return val;
        }

        public bool DeleteEmployee(string employeeFolder)
        {
            try
            {
                var data = LoadEmployeeData(employeeFolder);
                var employeeId = data?.UniqueId ?? string.Empty;
                var firmName = _adminMirrorSyncService?.InferFirmNameFromEmployeeFolder(employeeFolder);
                if (Directory.Exists(employeeFolder))
                {
                    Directory.Delete(employeeFolder, true);
                }
                _adminMirrorSyncService?.EnqueueEmployeeDelete(firmName, data);
                DeleteEmployeeIndex(employeeId);
                LoggingService.LogInfo("EmployeeService", $"Employee deleted: {employeeFolder}");
                return true;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.DeleteEmployee", ex);
                return false;
            }
        }

        public string SaveCustomDocument(string employeeFolder, string sourcePath, string baseName)
        {
            try
            {
                var customDocsFolder = Path.Combine(employeeFolder, "CustomDocs");
                Directory.CreateDirectory(customDocsFolder);
                var ext = Path.GetExtension(sourcePath).ToLower();
                if (ext == ".pdf")
                {
                    var destPdf = Path.Combine(customDocsFolder, $"{baseName}.pdf");
                    SafeFileService.CopyFile(sourcePath, destPdf);
                    return Path.GetFileName(destPdf);
                }
                var destImage = Path.Combine(customDocsFolder, $"{baseName}.jpg");
                ConvertImageToJpg(sourcePath, destImage);
                return Path.GetFileName(destImage);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.SaveCustomDocument", ex);
                return string.Empty;
            }
        }

        public string GetCustomDocPath(string employeeFolder, string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return string.Empty;
            var path = Path.Combine(employeeFolder, "CustomDocs", fileName);
            return File.Exists(path) ? path : string.Empty;
        }

        public void DeleteCustomDocFile(string employeeFolder, string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return;
            try
            {
                var path = Path.Combine(employeeFolder, "CustomDocs", fileName);
                SafeFileService.DeleteFile(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.DeleteCustomDocFile", ex);
            }
        }

        public string RenameCustomDocument(string employeeFolder, string currentFileName, string newBaseName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(employeeFolder)
                    || string.IsNullOrWhiteSpace(currentFileName)
                    || string.IsNullOrWhiteSpace(newBaseName))
                    return string.Empty;

                var folder = Path.Combine(employeeFolder, "CustomDocs");
                var source = Path.Combine(folder, currentFileName);
                if (!File.Exists(source))
                    return string.Empty;

                var ext = Path.GetExtension(currentFileName);
                if (string.IsNullOrWhiteSpace(ext))
                    ext = Path.GetExtension(source);

                var safeBase = SanitizeCustomDocBaseName(newBaseName);
                var destName = $"{safeBase}{ext}";
                var dest = Path.Combine(folder, destName);

                if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileName(source);

                var counter = 1;
                while (File.Exists(dest))
                {
                    destName = $"{safeBase} ({counter}){ext}";
                    dest = Path.Combine(folder, destName);
                    counter++;
                }

                SafeFileService.MoveFile(source, dest);
                return destName;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.RenameCustomDocument", ex);
                return string.Empty;
            }
        }

        public string RestoreCustomDocumentFileName(string employeeFolder, string currentFileName, string originalFileName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(employeeFolder)
                    || string.IsNullOrWhiteSpace(currentFileName)
                    || string.IsNullOrWhiteSpace(originalFileName))
                    return string.Empty;

                var folder = Path.Combine(employeeFolder, "CustomDocs");
                var source = Path.Combine(folder, currentFileName);
                var dest = Path.Combine(folder, originalFileName);
                if (!File.Exists(source))
                    return string.Empty;

                if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileName(source);

                SafeFileService.MoveFile(source, dest);
                return originalFileName;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.RestoreCustomDocumentFileName", ex);
                return string.Empty;
            }
        }

        private static string SanitizeCustomDocBaseName(string baseName)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = string.Join("_", baseName.Split(invalid, StringSplitOptions.RemoveEmptyEntries)).Trim();
            return string.IsNullOrWhiteSpace(cleaned) ? "document" : cleaned;
        }

        public string SaveDocumentFromSource(string sourcePath, string employeeFolder, string baseName)
        {
            var ext = Path.GetExtension(sourcePath).ToLower();
            if (ext == ".pdf")
            {
                var destPdf = Path.Combine(employeeFolder, $"{baseName}.pdf");
                SafeFileService.CopyFile(sourcePath, destPdf);
                return Path.GetFileName(destPdf);
            }

            var destImage = Path.Combine(employeeFolder, $"{baseName}.jpg");
            ConvertImageToJpg(sourcePath, destImage);
            return Path.GetFileName(destImage);
        }

        public string CreateCroppedPhoto(string sourcePath, Int32Rect rect, string outputPath)
        {
            var bitmap = LoadBitmap(sourcePath);
            var cropped = new CroppedBitmap(bitmap, rect);
            SaveJpeg(cropped, outputPath);
            return outputPath;
        }

        public string RotateImage(string sourcePath, int angle, string outputPath)
        {
            var bitmap = LoadBitmap(sourcePath);
            var rotated = new TransformedBitmap(bitmap, new RotateTransform(angle));
            SaveJpeg(rotated, outputPath);
            return outputPath;
        }

        private string SaveDocument(EmployeeDocumentTemp? doc, string employeeFolder, string baseName)
        {
            if (doc == null) return string.Empty;

            if (doc.IsPdf)
            {
                if (string.IsNullOrEmpty(doc.PdfPath))
                    return string.Empty;
                if (!File.Exists(doc.PdfPath))
                {
                    LoggingService.LogWarning("EmployeeService.SaveDocument", $"PDF source file not found: {doc.PdfPath}");
                    return string.Empty;
                }
                var pdfPath = Path.Combine(employeeFolder, $"{baseName}.pdf");
                SafeFileService.CopyFile(doc.PdfPath, pdfPath);
                return Path.GetFileName(pdfPath);
            }

            if (string.IsNullOrEmpty(doc.ImagePath))
                return string.Empty;
            if (!File.Exists(doc.ImagePath))
            {
                LoggingService.LogWarning("EmployeeService.SaveDocument", $"Image source file not found: {doc.ImagePath}");
                return string.Empty;
            }
            var jpgPath = Path.Combine(employeeFolder, $"{baseName}.jpg");
            SafeFileService.CopyFile(doc.ImagePath, jpgPath);
            return Path.GetFileName(jpgPath);
        }

        private static void TryDeleteIncompleteEmployeeFolder(string employeeFolder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(employeeFolder) || !Directory.Exists(employeeFolder))
                    return;

                if (File.Exists(Path.Combine(employeeFolder, "employee.json")))
                    return;

                TryDeleteDirectory(employeeFolder);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.TryDeleteIncompleteEmployeeFolder", ex.Message);
            }
        }

        private static string Res(string key) =>
            Application.Current?.TryFindResource(key) as string ?? key;

        private static void NotifySaveFailure(string message, string? details = null)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            var fullMessage = string.IsNullOrWhiteSpace(details)
                ? message
                : $"{message} {details}";

            Application.Current?.Dispatcher?.BeginInvoke(() =>
            {
                if (Application.Current?.MainWindow?.IsVisible == true)
                {
                    ToastService.Instance.Error(fullMessage);
                    return;
                }

                AppMessageBox.Show(fullMessage, Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }

        private static void NotifyOperationFailure(string message, string? details = null)
        {
            NotifySaveFailure(message, details);
        }

        private void ConvertImageToJpg(string inputPath, string outputPath)
        {
            var bitmap = LoadBitmap(inputPath);
            SaveJpeg(bitmap, outputPath);
        }

        private static BitmapSource LoadBitmap(string inputPath)
        {
            using var stream = File.OpenRead(inputPath);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames[0];
        }

        private static void SaveJpeg(BitmapSource source, string outputPath)
        {
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var memory = new MemoryStream();
            encoder.Save(memory);
            SafeFileService.WriteBytesAtomic(outputPath, memory.ToArray());
        }

        private static string NormalizeGender(string? gender)
        {
            return string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase) ? "female" : "male";
        }

        private EmployeeSummary BuildSummary(string firmName, string employeeFolder, EmployeeData data)
        {
            var photoPath = ResolvePhotoPath(employeeFolder, data);
            if (string.IsNullOrWhiteSpace(data.UniqueId))
            {
                LoggingService.LogWarning(
                    "EmployeeService.BuildSummary",
                    $"employee.json has empty UniqueId (not written on read): {employeeFolder}");
            }

            return new EmployeeSummary
            {
                UniqueId = data.UniqueId,
                FirstName = (data.FirstName ?? string.Empty).Trim(),
                LastName = (data.LastName ?? string.Empty).Trim(),
                FullName = $"{data.FirstName} {data.LastName}".Trim(),
                PositionTitle = data.PositionTag,
                StartDate = data.StartDate,
                ParsedStartDate = DateParsingHelper.TryParseDate(data.StartDate),
                EndDate = data.EndDate,
                ContractType = data.ContractType,
                Gender = NormalizeGender(data.Gender),
                PhotoPath = File.Exists(photoPath) ? photoPath : string.Empty,
                HasPhoto = File.Exists(photoPath),
                HasPassport = !string.IsNullOrEmpty(data.Files.Passport),
                HasVisa = !string.IsNullOrEmpty(data.Files.Visa),
                HasInsurance = !string.IsNullOrEmpty(data.Files.Insurance),
                PassportNumber = data.PassportNumber,
                VisaNumber = data.VisaNumber,
                InsuranceNumber = data.InsuranceNumber,
                PassportExpiry = data.PassportExpiry,
                VisaExpiry = data.VisaExpiry,
                InsuranceExpiry = data.InsuranceExpiry,
                PassportSeverity = DateParsingHelper.GetSeverity(data.PassportExpiry),
                VisaSeverity = DateParsingHelper.GetSeverity(data.VisaExpiry),
                IsVisaExpiryOfPassportPage2 = IsProblemSeverity(DateParsingHelper.GetSeverity(data.VisaExpiry)) && data.HasPassportPage2WithoutVisa(),
                InsuranceSeverity = DateParsingHelper.GetSeverity(data.InsuranceExpiry),
                WorkPermitSeverity = DateParsingHelper.GetSeverity(data.WorkPermitExpiry),
                Status = StatusHelper.Normalize(data.Status),
                Phone = data.Phone,
                Email = data.Email,
                BankAccountNumber = data.HasBankAccountData ? data.BankAccountNumber : string.Empty,
                BankName = data.HasBankAccountData ? data.BankName : string.Empty,
                EmployeeFolder = employeeFolder,
                FirmName = firmName,
                EmployeeType = data.EmployeeType ?? "visa",
                WorkPermitName = data.WorkPermitName ?? string.Empty,
                WorkPermitExpiry = data.WorkPermitExpiry
            };
        }

        private EmployeeSummary BuildSummaryFromIndexRow(EmployeeIndexRow row)
        {
            var summary = new EmployeeSummary();
            PopulateSummaryFromIndexRow(summary, row);
            summary.IsVisaExpiryOfPassportPage2 = IsDateOfPassportPage2(summary);
            return summary;
        }

        private static bool IsProblemSeverity(string severity) => severity is "Expired" or "Critical" or "Warning";

        /// <summary>The index does not know about page 2, so the card itself is read, but only for the few people without a visa whose date is a problem.</summary>
        private static bool IsDateOfPassportPage2(EmployeeSummary summary)
        {
            if (!IsProblemSeverity(summary.VisaSeverity) || summary.EmployeeType is not ("eu_citizen" or "passport_only"))
                return false;

            try
            {
                var jsonPath = Path.Combine(summary.EmployeeFolder, "employee.json");
                return File.Exists(jsonPath) && ReadJson<EmployeeData>(jsonPath)?.HasPassportPage2WithoutVisa() == true;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.IsDateOfPassportPage2", ex.Message);
                return false;
            }
        }

        private ArchivedEmployeeSummary BuildArchivedSummaryFromIndexRow(EmployeeIndexRow row)
        {
            var summary = new ArchivedEmployeeSummary();
            PopulateSummaryFromIndexRow(summary, row);
            summary.ParsedEndDate = DateParsingHelper.TryParseDate(row.EndDate);
            return summary;
        }

        private void PopulateSummaryFromIndexRow(EmployeeSummary summary, EmployeeIndexRow row)
        {
            var employeeFolder = ResolveEmployeeFolderFromIndexRow(row);
            var photoPath = ResolvePhotoPathFromIndexRow(row, employeeFolder);
            var hasPhoto = !string.IsNullOrWhiteSpace(photoPath);
            summary.UniqueId = row.UniqueId;
            summary.FirstName = row.FirstName;
            summary.LastName = row.LastName;
            summary.FullName = row.FullName;
            summary.PositionTitle = row.PositionTitle;
            summary.StartDate = row.StartDate;
            summary.ParsedStartDate = DateParsingHelper.TryParseDate(row.StartDate);
            summary.EndDate = row.EndDate;
            summary.ContractType = row.ContractType;
            // List/index path must not touch employee.json; the index already keeps the gender.
            summary.Gender = string.IsNullOrWhiteSpace(row.Gender) ? "male" : row.Gender;
            summary.PhotoPath = hasPhoto ? photoPath : string.Empty;
            summary.HasPhoto = hasPhoto;
            summary.HasPassport = row.HasPassport;
            summary.HasVisa = row.HasVisa;
            summary.HasInsurance = row.HasInsurance;
            summary.PassportNumber = row.PassportNumber;
            summary.VisaNumber = row.VisaNumber;
            summary.InsuranceNumber = row.InsuranceNumber;
            summary.PassportExpiry = row.PassportExpiry;
            summary.VisaExpiry = row.VisaExpiry;
            summary.InsuranceExpiry = row.InsuranceExpiry;
            summary.PassportSeverity = DateParsingHelper.GetSeverity(row.PassportExpiry);
            summary.VisaSeverity = DateParsingHelper.GetSeverity(row.VisaExpiry);
            summary.InsuranceSeverity = DateParsingHelper.GetSeverity(row.InsuranceExpiry);
            summary.WorkPermitSeverity = DateParsingHelper.GetSeverity(row.WorkPermitExpiry);
            summary.Status = StatusHelper.Normalize(row.Status);
            summary.Phone = row.Phone;
            summary.Email = row.Email;
            summary.BankAccountNumber = row.BankAccountNumber;
            summary.BankName = row.BankName;
            summary.EmployeeFolder = employeeFolder;
            summary.FirmName = row.FirmName;
            summary.EmployeeType = row.EmployeeType ?? "visa";
            summary.WorkPermitName = row.WorkPermitName ?? string.Empty;
            summary.WorkPermitExpiry = row.WorkPermitExpiry ?? string.Empty;
        }

        private void PopulateArchivedSummaryFromEmployeeData(
            ArchivedEmployeeSummary summary,
            EmployeeData data,
            string employeeFolder,
            string firmName,
            string startDate,
            string endDate,
            string photoPath,
            bool hasPhoto)
        {
            summary.UniqueId = data.UniqueId ?? string.Empty;
            summary.FirstName = data.FirstName ?? string.Empty;
            summary.LastName = data.LastName ?? string.Empty;
            summary.FullName = $"{data.FirstName} {data.LastName}".Trim();
            summary.PositionTitle = data.PositionTag ?? string.Empty;
            summary.FirmName = firmName ?? string.Empty;
            summary.StartDate = startDate ?? string.Empty;
            summary.EndDate = endDate ?? string.Empty;
            summary.ParsedStartDate = DateParsingHelper.TryParseDate(startDate ?? string.Empty);
            summary.ParsedEndDate = DateParsingHelper.TryParseDate(endDate ?? string.Empty);
            summary.EmployeeFolder = employeeFolder;
            summary.PhotoPath = hasPhoto ? photoPath : string.Empty;
            summary.HasPhoto = hasPhoto;
            summary.ContractType = data.ContractType ?? string.Empty;
            summary.Gender = data.Gender ?? "male";
            summary.HasPassport = !string.IsNullOrWhiteSpace(data.PassportNumber);
            summary.HasVisa = !string.IsNullOrWhiteSpace(data.VisaNumber);
            summary.HasInsurance = !string.IsNullOrWhiteSpace(data.InsuranceNumber);
            summary.PassportNumber = data.PassportNumber ?? string.Empty;
            summary.VisaNumber = data.VisaNumber ?? string.Empty;
            summary.InsuranceNumber = data.InsuranceNumber ?? string.Empty;
            summary.PassportExpiry = data.PassportExpiry ?? string.Empty;
            summary.VisaExpiry = data.VisaExpiry ?? string.Empty;
            summary.InsuranceExpiry = data.InsuranceExpiry ?? string.Empty;
            summary.PassportSeverity = DateParsingHelper.GetSeverity(data.PassportExpiry ?? string.Empty);
            summary.VisaSeverity = DateParsingHelper.GetSeverity(data.VisaExpiry ?? string.Empty);
            summary.InsuranceSeverity = DateParsingHelper.GetSeverity(data.InsuranceExpiry ?? string.Empty);
            summary.WorkPermitSeverity = DateParsingHelper.GetSeverity(data.WorkPermitExpiry);
            summary.Status = StatusHelper.Normalize(data.Status);
            summary.Phone = data.Phone ?? string.Empty;
            summary.Email = data.Email ?? string.Empty;
            summary.BankAccountNumber = data.HasBankAccountData ? data.BankAccountNumber ?? string.Empty : string.Empty;
            summary.BankName = data.HasBankAccountData ? data.BankName ?? string.Empty : string.Empty;
            summary.EmployeeType = data.EmployeeType ?? "visa";
            summary.WorkPermitName = data.WorkPermitName ?? string.Empty;
            summary.WorkPermitExpiry = data.WorkPermitExpiry ?? string.Empty;
        }

        private string ResolveEmployeeFolderFromIndexRow(EmployeeIndexRow row)
        {
            var employeeFolder = row.EmployeeFolder ?? string.Empty;
            return _financeService?.ResolveEmployeeFolder(employeeFolder, row.UniqueId) ?? employeeFolder;
        }

        private static string ResolvePhotoPathFromIndexRow(EmployeeIndexRow row, string employeeFolder)
        {
            var photoPath = row.PhotoPath ?? string.Empty;
            var hasStoredPath = !string.IsNullOrWhiteSpace(photoPath);

            // Index already knows there is no photo: skip Directory/File.Exists on OneDrive.
            // Keep probing only when HasPhoto or a stored path exists (other PC / moved root).
            if (!row.HasPhoto && !hasStoredPath)
                return string.Empty;

            if (hasStoredPath && File.Exists(photoPath))
                return photoPath;

            if (string.IsNullOrWhiteSpace(employeeFolder) || !Directory.Exists(employeeFolder))
                return string.Empty;

            if (hasStoredPath)
            {
                var fileName = Path.GetFileName(photoPath);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    var rebasedPath = Path.Combine(employeeFolder, fileName);
                    if (File.Exists(rebasedPath))
                        return rebasedPath;
                }
            }

            var fallbackFileName = $"{row.FirstName} {row.LastName} - Photo.jpg".Trim();
            if (!string.IsNullOrWhiteSpace(fallbackFileName))
            {
                var fallbackPath = Path.Combine(employeeFolder, fallbackFileName);
                if (File.Exists(fallbackPath))
                    return fallbackPath;
            }

            return string.Empty;
        }

        // Offline | RecallOnOpen | RecallOnDataAccess: the file is still only in the cloud.
        private const FileAttributes OnlineOnlyAttributes = (FileAttributes)0x00001000 | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

        /// <summary>
        /// True when some employee.json files are OneDrive placeholders not downloaded yet.
        /// The repair would then index half-synced data, so it waits for the next load.
        /// </summary>
        internal static bool HasOnlineOnlyProfiles(string employeesFolder, out int count)
        {
            count = 0;
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(employeesFolder))
                {
                    var jsonPath = Path.Combine(folder, "employee.json");
                    if (!File.Exists(jsonPath))
                        continue;
                    if ((File.GetAttributes(jsonPath) & OnlineOnlyAttributes) != 0)
                        count++;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }

            return count > 0;
        }

        private static bool HasAnyEmployeeFolders(string employeesFolder)
        {
            return Directory.Exists(employeesFolder)
                && Directory.GetDirectories(employeesFolder).Length > 0;
        }

        private bool ShouldRebuildEmployeeIndexForFirm(IReadOnlyList<EmployeeIndexRow> rows, string employeesFolder, out string reason)
            => ShouldRebuildEmployeeIndexForFirm(rows, employeesFolder, deepValidation: false, out reason);

        /// <summary>
        /// Light mode (hot path): compare index row count vs profile folders only — no per-row
        /// employee.json reads. Deep mode: also check missing folders, timestamps, UniqueId.
        /// </summary>
        private bool ShouldRebuildEmployeeIndexForFirm(
            IReadOnlyList<EmployeeIndexRow> rows,
            string employeesFolder,
            bool deepValidation,
            out string reason)
        {
            reason = string.Empty;
            if (!Directory.Exists(employeesFolder))
                return false;

            var profileFolders = Directory.GetDirectories(employeesFolder)
                .Where(folder => File.Exists(Path.Combine(folder, "employee.json")))
                .ToList();

            if (rows.Count != profileFolders.Count)
            {
                reason = $"index has {rows.Count} row(s), but {profileFolders.Count} employee profile folder(s) exist";
                return true;
            }

            if (!deepValidation)
                return false;

            foreach (var row in rows)
            {
                var employeeFolder = ResolveEmployeeFolderFromIndexRow(row);
                var jsonPath = string.IsNullOrWhiteSpace(employeeFolder)
                    ? string.Empty
                    : Path.Combine(employeeFolder, "employee.json");
                if (string.IsNullOrWhiteSpace(employeeFolder) || !File.Exists(jsonPath))
                {
                    reason = $"index row points to a missing employee profile folder: '{row.EmployeeFolder}'";
                    return true;
                }

                if (IsEmployeeIndexRowOlderThanJson(row, jsonPath, out reason))
                    return true;

                if (!string.IsNullOrWhiteSpace(row.UniqueId))
                {
                    var jsonData = ReadJson<EmployeeData>(jsonPath);
                    if (jsonData != null
                        && !string.IsNullOrWhiteSpace(jsonData.UniqueId)
                        && !string.Equals(row.UniqueId.Trim(), jsonData.UniqueId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"index row UniqueId '{row.UniqueId}' does not match employee.json UniqueId '{jsonData.UniqueId}'";
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Full employee-index vs disk validation once per app session (startup background).
        /// Hot-path GetEmployeesForFirm uses a throttled light check and firm-local repair only.
        /// Same as the list hot-path: never delete orphan index rows here. A folder OneDrive has
        /// not downloaded yet must not wipe a shared Postgres/SQLite row.
        /// </summary>
        public void RunSessionEmployeeIndexIntegrityCheck(IEnumerable<EmployerCompany>? companies)
        {
            if (Interlocked.Exchange(ref _sessionEmployeeIndexIntegrityRan, 1) != 0)
                return;

            if (_employeeIndexDbService == null)
                return;

            var stopwatch = Stopwatch.StartNew();
            var companyList = companies?
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => c.Name!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
                ?? new List<string>();

            int firmsChecked = 0;
            int firmsRepaired = 0;

            try
            {
                foreach (var firmName in companyList)
                {
                    firmsChecked++;
                    var employeesFolder = _folderService.GetEmployeesFolder(firmName);
                    if (string.IsNullOrWhiteSpace(employeesFolder) || !Directory.Exists(employeesFolder))
                        continue;

                    try
                    {
                        // Session integrity always may touch disk; mark light-check consumed so
                        // subsequent list loads for this firm skip the hot-path count scan.
                        TryConsumeLightIndexCheckForFirm(firmName);

                        var rows = _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
                        if (rows.Count == 0)
                        {
                            if (!HasAnyEmployeeFolders(employeesFolder))
                                continue;

                            TryRepairEmployeeIndexForFirm(
                                "EmployeeService.SessionIndexIntegrity",
                                firmName,
                                "index returned no rows while employee folders exist",
                                removeOrphans: false);
                            firmsRepaired++;
                            continue;
                        }

                        if (ShouldRebuildEmployeeIndexForFirm(rows, employeesFolder, deepValidation: true, out var reason))
                        {
                            TryRepairEmployeeIndexForFirm(
                                "EmployeeService.SessionIndexIntegrity",
                                firmName,
                                reason,
                                removeOrphans: false);
                            firmsRepaired++;
                        }
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning(
                            "EmployeeService.SessionIndexIntegrity",
                            $"Firm '{firmName}': {ex.Message}");
                    }
                }

                RefreshStaleEmployeeIndexExtras(companyList);

                LoggingService.LogInfo(
                    "EmployeeService.SessionIndexIntegrity",
                    $"Completed in {stopwatch.ElapsedMilliseconds} ms. Firms={firmsChecked}, repaired={firmsRepaired}.");
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.SessionIndexIntegrity", ex);
            }
        }

        /// <summary>
        /// Allow another deep session check (e.g. after inbound sync). Safe to call often —
        /// the next RunSessionEmployeeIndexIntegrityCheck will run at most once until then.
        /// Also re-enables per-firm light index checks on the list hot-path.
        /// </summary>
        public void RequestSessionEmployeeIndexIntegrityRecheck()
        {
            Interlocked.Exchange(ref _sessionEmployeeIndexIntegrityRan, 0);
            lock (_firmsLightIndexCheckedLock)
                _firmsLightIndexCheckedThisSession.Clear();
        }

        /// <summary>
        /// Returns true the first time a firm is light-checked in this session (caller should run the check).
        /// Subsequent calls for the same firm return false until RequestSessionEmployeeIndexIntegrityRecheck.
        /// </summary>
        private bool TryConsumeLightIndexCheckForFirm(string firmName)
        {
            if (string.IsNullOrWhiteSpace(firmName))
                return false;

            lock (_firmsLightIndexCheckedLock)
                return _firmsLightIndexCheckedThisSession.Add(firmName);
        }

        private void RefreshStaleEmployeeIndexExtras(IReadOnlyList<string> companyNames)
        {
            if (_employeeIndexDbService == null)
                return;

            Dictionary<string, EmployeeIndexRow> rowsByFolder;
            try
            {
                rowsByFolder = new Dictionary<string, EmployeeIndexRow>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in _employeeIndexDbService.GetAllEmployeeRows())
                {
                    if (string.IsNullOrWhiteSpace(row.EmployeeFolder))
                        continue;
                    rowsByFolder[NormalizeEmployeeFolderKey(row.EmployeeFolder)] = row;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.RefreshStaleEmployeeIndexExtras", ex.Message);
                return;
            }

            var refreshed = 0;
            foreach (var firmName in companyNames)
                refreshed += RefreshStaleExtrasInFolder(_folderService.GetEmployeesFolder(firmName), firmName, rowsByFolder);

            refreshed += RefreshStaleExtrasInFolder(_folderService.GetArchiveFolder(), null, rowsByFolder);
            if (refreshed > 0)
            {
                LoggingService.LogInfo(
                    "EmployeeService.RefreshStaleEmployeeIndexExtras",
                    $"Updated index extras for {refreshed} employee profile(s).");
            }
        }

        private int RefreshStaleExtrasInFolder(string? parentFolder, string? firmName, Dictionary<string, EmployeeIndexRow> rowsByFolder)
        {
            if (string.IsNullOrWhiteSpace(parentFolder) || !Directory.Exists(parentFolder))
                return 0;

            var refreshed = 0;
            foreach (var employeeFolder in Directory.GetDirectories(parentFolder))
            {
                var jsonPath = Path.Combine(employeeFolder, "employee.json");
                if (!File.Exists(jsonPath))
                    continue;

                try
                {
                    if (!rowsByFolder.TryGetValue(NormalizeEmployeeFolderKey(employeeFolder), out var row))
                        continue;

                    var jsonWriteUtc = File.GetLastWriteTimeUtc(jsonPath);
                    if (EmployeeIndexExtras.IsFresh(row, jsonWriteUtc))
                        continue;

                    var data = ReadJson<EmployeeData>(jsonPath);
                    if (data == null || string.IsNullOrWhiteSpace(data.UniqueId))
                        continue;

                    var indexFirm = firmName;
                    if (string.IsNullOrWhiteSpace(indexFirm))
                    {
                        indexFirm = data.IsArchived && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm)
                            ? data.ArchivedFromFirm
                            : row.FirmName;
                    }

                    UpsertEmployeeIndex(employeeFolder, data, indexFirm);
                    refreshed++;
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeeService.RefreshStaleEmployeeIndexExtras", $"{employeeFolder}: {ex.Message}");
                }
            }

            return refreshed;
        }

        private static bool IsEmployeeIndexRowOlderThanJson(EmployeeIndexRow row, string jsonPath, out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath))
                return false;

            if (!DateTime.TryParse(
                    row.UpdatedAt,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var indexUpdatedAt))
            {
                reason = $"index row has no valid UpdatedAt for '{row.EmployeeFolder}'";
                return true;
            }

            var jsonUpdatedAt = File.GetLastWriteTimeUtc(jsonPath);
            var indexUpdatedUtc = indexUpdatedAt.Kind == DateTimeKind.Utc
                ? indexUpdatedAt
                : indexUpdatedAt.ToUniversalTime();

            if (jsonUpdatedAt > indexUpdatedUtc.AddSeconds(2))
            {
                reason = $"employee.json is newer than index row for '{row.EmployeeFolder}'";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Repairs employee_index for a single firm from its folders (Upsert; optional orphan delete).
        /// Never runs a global DELETE FROM employee_index — safe for multi-PC / OneDrive.
        /// Hot-path and session-startup repairs should pass <paramref name="removeOrphans"/> = false
        /// so incomplete OneDrive sync cannot drop index rows for folders not yet visible.
        /// </summary>
        private List<EmployeeIndexRow> TryRepairEmployeeIndexForFirm(
            string source,
            string firmName,
            string reason,
            bool removeOrphans)
        {
            if (_employeeIndexDbService == null)
                return new List<EmployeeIndexRow>();

            LoggingService.LogWarning(source,
                $"Employee index is stale for '{firmName}' ({reason}). Repairing this firm only (no global rebuild, removeOrphans={removeOrphans}).");

            var employeesFolder = _folderService.GetEmployeesFolder(firmName);
            if (string.IsNullOrWhiteSpace(employeesFolder) || !Directory.Exists(employeesFolder))
            {
                LoggingService.LogWarning(source,
                    $"Firm repair skipped for '{firmName}': employees folder missing.");
                return _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
            }

            if (HasOnlineOnlyProfiles(employeesFolder, out var onlineOnlyCount))
            {
                LoggingService.LogWarning(source,
                    $"Firm repair skipped for '{firmName}': {onlineOnlyCount} profile file(s) are not downloaded from OneDrive yet.");
                return _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
            }

            try
            {
                var previousRows = removeOrphans
                    ? _employeeIndexDbService.GetEmployeesForFirmRows(firmName)
                    : null;
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var repaired = new List<EmployeeIndexRow>();

                foreach (var folder in Directory.GetDirectories(employeesFolder))
                {
                    var jsonPath = Path.Combine(folder, "employee.json");
                    if (!File.Exists(jsonPath))
                        continue;

                    try
                    {
                        var data = ReadJson<EmployeeData>(jsonPath);
                        if (data == null)
                            continue;

                        if (string.IsNullOrWhiteSpace(data.UniqueId))
                        {
                            LoggingService.LogWarning(source,
                                $"Employee json has empty UniqueId (not written on repair): '{folder}'");
                            continue;
                        }

                        var row = BuildEmployeeIndexRow(data, firmName, folder);
                        if (string.IsNullOrWhiteSpace(row.UniqueId))
                            continue;

                        seenIds.Add(row.UniqueId);
                        _employeeIndexDbService.UpsertEmployeeIndex(row);
                        repaired.Add(row);
                        _tagCatalogService.AddTagsForEmployee(firmName, data);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning(source, $"Firm repair skipped folder '{folder}': {ex.Message}");
                    }
                }

                if (removeOrphans && previousRows != null)
                {
                    foreach (var old in previousRows)
                    {
                        if (string.IsNullOrWhiteSpace(old.UniqueId))
                            continue;
                        if (seenIds.Contains(old.UniqueId))
                            continue;

                        try
                        {
                            _employeeIndexDbService.DeleteEmployeeIndex(old.UniqueId);
                        }
                        catch (Exception ex)
                        {
                            LoggingService.LogWarning(source,
                                $"Could not delete orphan index row '{old.UniqueId}': {ex.Message}");
                        }
                    }
                }

                InvalidateEmployeeListCache(firmName);
                TryConsumeLightIndexCheckForFirm(firmName);

                // After upsert-only repair, prefer full firm rows from DB so pre-existing rows
                // that were not visible on disk yet remain in the list.
                var rows = _employeeIndexDbService.GetEmployeesForFirmRows(firmName);

                LoggingService.LogInfo(source,
                    $"Firm index repair completed for '{firmName}'. Rows after repair: {rows.Count} (upserted={repaired.Count}).");
                return rows;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning(source,
                    $"Employee index firm repair failed for '{firmName}'. Falling back to current index/file scan. {ex.Message}");
                return _employeeIndexDbService.GetEmployeesForFirmRows(firmName);
            }
        }

        private List<EmployeeSummary> GetEmployeesForFirmFromFiles(string firmName, string employeesFolder)
        {
            var summaries = new List<EmployeeSummary>();
            foreach (var folder in Directory.GetDirectories(employeesFolder))
            {
                var jsonPath = Path.Combine(folder, "employee.json");
                if (!File.Exists(jsonPath))
                {
                    Debug.WriteLine($"EmployeeService.GetEmployeesForFirm: missing {jsonPath}");
                    continue;
                }

                try
                {
                    var data = ReadJson<EmployeeData>(jsonPath);
                    if (data == null)
                        continue;

                    _tagCatalogService.AddTagsForEmployee(firmName, data);
                    summaries.Add(BuildSummary(firmName, folder, data));
                }
                catch (Exception ex)
                {
                    LoggingService.LogError("EmployeeService.GetEmployeesForFirm", ex);
                }
            }

            Debug.WriteLine($"EmployeeService.GetEmployeesForFirm: {summaries.Count} items for {firmName}");
            return summaries;
        }

        private (List<EmployeeSummary> Employees, string Status) GetEmployeesForFirmWithStatusFromFiles(string firmName, string employeesFolder)
        {
            var summaries = GetEmployeesForFirmFromFiles(firmName, employeesFolder);
            if (summaries.Count == 0)
                return (summaries, "NoEmployees");

            return (summaries, "Ok");
        }

        private List<ArchivedEmployeeSummary> GetArchivedEmployeesFromFiles(string archiveFolder)
        {
            var result = new List<ArchivedEmployeeSummary>();
            foreach (var folder in Directory.GetDirectories(archiveFolder))
            {
                var jsonPath = Path.Combine(folder, "employee.json");
                if (!File.Exists(jsonPath))
                    continue;

                try
                {
                    var data = ReadJson<EmployeeData>(jsonPath);
                    if (data == null)
                        continue;

                    var photo = ResolvePhotoPath(folder, data);
                    var hasPhoto = !string.IsNullOrEmpty(photo);

                    if (data.FirmHistory != null && data.FirmHistory.Count > 0)
                    {
                        var deduplicated = data.FirmHistory
                            .GroupBy(fh => $"{fh.FirmName}|{fh.StartDate}")
                            .Select(g => g.Last())
                            .ToList();

                        // Dedup in memory only. Persisting here rewrote archive cards on read
                        // and could overwrite another PC's employee.json over OneDrive.

                        var last = deduplicated.Last();
                        var archived = new ArchivedEmployeeSummary();
                        PopulateArchivedSummaryFromEmployeeData(
                            archived, data, folder, last.FirmName, last.StartDate, last.EndDate, photo, hasPhoto);
                        result.Add(archived);
                    }
                    else
                    {
                        var archived = new ArchivedEmployeeSummary();
                        PopulateArchivedSummaryFromEmployeeData(
                            archived, data, folder, data.ArchivedFromFirm, data.StartDate, data.EndDate, photo, hasPhoto);
                        result.Add(archived);
                    }
                }
                catch (Exception ex)
                {
                    LoggingService.LogError("EmployeeService.GetArchivedEmployees", ex);
                }
            }

            return result;
        }

        /// <summary>
        /// After a company rename: rewrite the old firm name inside employee.json
        /// (document package, signed docs, firm history, archived-from). Does not rename folders.
        /// </summary>
        public int RenameFirmReferencesInEmployeeProfiles(string oldName, string newName)
        {
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName)
                || string.Equals(oldName.Trim(), newName.Trim(), StringComparison.Ordinal))
                return 0;

            var fromName = oldName.Trim();
            var toName = newName.Trim();
            var updated = 0;

            foreach (var folder in CollectEmployeeProfileFolders())
            {
                var jsonPath = Path.Combine(folder, "employee.json");
                try
                {
                    var data = ReadJson<EmployeeData>(jsonPath);
                    if (data == null || !RenameFirmNameInEmployeeData(data, fromName, toName))
                        continue;

                    WriteJsonAtomic(jsonPath, data);
                    if (!string.IsNullOrWhiteSpace(data.UniqueId))
                    {
                        var indexFirm = ResolveFirmNameForHistory(folder);
                        if (string.IsNullOrWhiteSpace(indexFirm) && data.IsArchived)
                            indexFirm = data.ArchivedFromFirm;
                        UpsertEmployeeIndex(folder, data, string.IsNullOrWhiteSpace(indexFirm) ? null : indexFirm);
                    }

                    updated++;
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning(
                        "EmployeeService.RenameFirmReferencesInEmployeeProfiles",
                        $"{folder}: {ex.Message}");
                }
            }

            LoggingService.LogInfo(
                "EmployeeService.RenameFirmReferencesInEmployeeProfiles",
                $"Updated {updated} employee profile(s) from '{fromName}' to '{toName}'.");
            return updated;
        }

        private static bool RenameFirmNameInEmployeeData(EmployeeData data, string oldName, string newName)
        {
            var changed = false;

            if (FirmNamesEqual(data.ArchivedFromFirm, oldName))
            {
                data.ArchivedFromFirm = newName;
                changed = true;
            }

            if (data.FirmHistory != null)
            {
                foreach (var entry in data.FirmHistory)
                {
                    if (!FirmNamesEqual(entry.FirmName, oldName))
                        continue;
                    entry.FirmName = newName;
                    changed = true;
                }
            }

            if (data.CustomDocuments != null)
            {
                foreach (var doc in data.CustomDocuments)
                {
                    if (!FirmNamesEqual(doc.FirmName, oldName))
                        continue;
                    doc.FirmName = newName;
                    changed = true;
                }
            }

            if (data.RequiredDocumentStatuses != null)
            {
                foreach (var status in data.RequiredDocumentStatuses)
                {
                    if (!FirmNamesEqual(status.FirmName, oldName))
                        continue;
                    status.FirmName = newName;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool FirmNamesEqual(string? left, string right)
        {
            return !string.IsNullOrWhiteSpace(left)
                && string.Equals(left.Trim(), right, StringComparison.OrdinalIgnoreCase);
        }

        private List<string> CollectEmployeeProfileFolders()
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFromParent(string? parent)
            {
                if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                    return;

                try
                {
                    foreach (var dir in Directory.GetDirectories(parent))
                    {
                        if (File.Exists(Path.Combine(dir, "employee.json")))
                            folders.Add(dir);
                    }
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeeService.CollectEmployeeProfileFolders", ex.Message);
                }
            }

            var root = _folderService.RootPath;
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                try
                {
                    foreach (var companyDir in Directory.GetDirectories(root))
                    {
                        var folderName = Path.GetFileName(companyDir);
                        if (string.Equals(folderName, "Backup", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(folderName, "backups", StringComparison.OrdinalIgnoreCase))
                            continue;

                        foreach (var employeesName in FolderNames.AllEmployeesFolderNames)
                            AddFromParent(Path.Combine(companyDir, employeesName));
                    }

                    foreach (var archiveName in FolderNames.AllArchiveFolderNames)
                        AddFromParent(Path.Combine(root, archiveName));

                    foreach (var deletedName in FolderNames.AllRecentlyDeletedFolderNames)
                        AddFromParent(Path.Combine(root, deletedName));
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeeService.CollectEmployeeProfileFolders", ex.Message);
                }
            }

            return folders.ToList();
        }

        private EmployeeIndexRow BuildEmployeeIndexRow(EmployeeData data, string firmName, string employeeFolder)
        {
            var photoPath = ResolvePhotoPath(employeeFolder, data);
            var hasPhoto = !string.IsNullOrWhiteSpace(photoPath) && File.Exists(photoPath);
            var row = new EmployeeIndexRow
            {
                UniqueId = data.UniqueId ?? string.Empty,
                FullName = $"{data.FirstName} {data.LastName}".Trim(),
                FirstName = data.FirstName ?? string.Empty,
                LastName = data.LastName ?? string.Empty,
                FirmName = firmName ?? string.Empty,
                EmployeeFolder = employeeFolder ?? string.Empty,
                EmployeeType = data.EmployeeType ?? "visa",
                Status = StatusHelper.Normalize(data.Status),
                StartDate = data.StartDate ?? string.Empty,
                EndDate = data.EndDate ?? string.Empty,
                ContractType = data.ContractType ?? string.Empty,
                PositionTitle = data.PositionTag ?? string.Empty,
                PositionNumber = data.PositionNumber ?? string.Empty,
                Phone = data.Phone ?? string.Empty,
                Email = data.Email ?? string.Empty,
                PassportNumber = data.PassportNumber ?? string.Empty,
                VisaNumber = data.VisaNumber ?? string.Empty,
                InsuranceNumber = data.InsuranceNumber ?? string.Empty,
                PassportExpiry = data.PassportExpiry ?? string.Empty,
                VisaExpiry = data.VisaExpiry ?? string.Empty,
                InsuranceExpiry = data.InsuranceExpiry ?? string.Empty,
                WorkPermitName = data.WorkPermitName ?? string.Empty,
                WorkPermitExpiry = data.WorkPermitExpiry ?? string.Empty,
                BankAccountNumber = data.HasBankAccountData ? data.BankAccountNumber ?? string.Empty : string.Empty,
                BankName = data.HasBankAccountData ? data.BankName ?? string.Empty : string.Empty,
                IsArchived = data.IsArchived,
                ArchivedFromFirm = data.ArchivedFromFirm ?? string.Empty,
                PhotoPath = hasPhoto ? photoPath : string.Empty,
                HasPhoto = hasPhoto,
                HasPassport = !string.IsNullOrEmpty(data.Files.Passport),
                HasVisa = !string.IsNullOrEmpty(data.Files.Visa),
                HasInsurance = !string.IsNullOrEmpty(data.Files.Insurance),
                UpdatedAt = DateTime.UtcNow.ToString("O")
            };
            EmployeeIndexExtras.Apply(row, data, employeeFolder ?? string.Empty);
            return row;
        }

        private void UpsertEmployeeIndex(string employeeFolder, EmployeeData data, string? firmNameOverride = null)
        {
            if (data == null)
                return;

            if (string.IsNullOrWhiteSpace(data.UniqueId))
            {
                LoggingService.LogWarning(
                    "EmployeeService.UpsertEmployeeIndex",
                    $"Skipped (empty UniqueId, not generated on index sync): {employeeFolder}");
                return;
            }

            var firmName = firmNameOverride;
            if (string.IsNullOrWhiteSpace(firmName))
            {
                if (data.IsArchived && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm))
                    firmName = data.ArchivedFromFirm;
                else
                    firmName = _adminMirrorSyncService?.InferFirmNameFromEmployeeFolder(employeeFolder) ?? ResolveFirmNameForHistory(employeeFolder);
            }

            InvalidateEmployeeListCache(firmName);
            if (_employeeIndexDbService == null)
                return;

            var row = BuildEmployeeIndexRow(data, firmName ?? string.Empty, employeeFolder);
            _employeeIndexDbService.UpsertEmployeeIndex(row);
            RememberIndexRow(row);
        }

        private void DeleteEmployeeIndex(string? uniqueId)
        {
            InvalidateEmployeeListCache();
            InvalidateIndexRowCache();
            if (_employeeIndexDbService == null || string.IsNullOrWhiteSpace(uniqueId))
                return;

            _employeeIndexDbService.DeleteEmployeeIndex(uniqueId);
        }

        public void RemoveEmployeeIndexEntry(string? uniqueId)
        {
            DeleteEmployeeIndex(uniqueId);
        }

        public void SyncEmployeeIndexForFolder(string employeeFolder, string? firmName = null)
        {
            if (string.IsNullOrWhiteSpace(employeeFolder))
                return;

            var data = LoadEmployeeData(employeeFolder);
            if (data == null)
                return;

            UpsertEmployeeIndex(employeeFolder, data, firmName);
        }

        // ============ DUPLICATE RESOLUTION ============

        /// <summary>
        /// Resolves the correct employee folder, handling duplicates:
        /// - If folder doesn't exist → use it (new employee)
        /// - If folder exists and BirthDate matches → reuse it (update existing)
        /// - If folder exists but BirthDate differs → append .1, .2, etc. (different person)
        /// </summary>
        private string ResolveEmployeeFolder(string employeesFolder, EmployeeData data)
        {
            var baseName = NormalizeFolderName($"{data.FirstName}_{data.LastName} - {data.StartDate}");
            var basePath = Path.Combine(employeesFolder, baseName);

            // Case 1: folder doesn't exist → new employee
            if (!Directory.Exists(basePath))
                return basePath;

            // Case 2: folder exists → check if same person (by BirthDate)
            if (IsSameEmployee(basePath, data))
                return basePath;

            // Case 3: folder exists but different person → find next available suffix
            for (int i = 1; i < 100; i++)
            {
                var suffixedPath = Path.Combine(employeesFolder, $"{baseName}.{i}");

                if (!Directory.Exists(suffixedPath))
                    return suffixedPath;

                if (IsSameEmployee(suffixedPath, data))
                    return suffixedPath;
            }

            // Fallback: should never happen
            return basePath;
        }

        /// <summary>
        /// Checks if the employee in the given folder has the same BirthDate as the incoming data.
        /// </summary>
        private static bool IsSameEmployee(string folderPath, EmployeeData newData)
        {
            try
            {
                var jsonPath = Path.Combine(folderPath, "employee.json");
                if (!File.Exists(jsonPath)) return false;

                var existing = ReadJson<EmployeeData>(jsonPath);
                if (existing == null) return false;

                return string.Equals(existing.BirthDate?.Trim(), newData.BirthDate?.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.IsSameEmployee", ex);
                return false;
            }
        }

        // ============ ARCHIVE LOG ============

        private string GetArchiveLogPath()
        {
            var archiveFolder = _folderService.GetArchiveFolder();
            if (string.IsNullOrEmpty(archiveFolder)) return string.Empty;
            Directory.CreateDirectory(archiveFolder);
            return Path.Combine(archiveFolder, "archive_log.json");
        }

        public EmployeeIndexRebuildResult EnsureEmployeeIndexBuilt()
        {
            try
            {
                if (_employeeIndexDbService == null)
                    return new EmployeeIndexRebuildResult { Message = "EmployeeIndexDbService is not configured." };

                if (_employeeIndexDbService.HasAnyRows())
                {
                    if (_employeeIndexDbService.HasLegacyAbsolutePaths())
                    {
                        LoggingService.LogWarning("EmployeeService.EnsureEmployeeIndexBuilt",
                            "Employee index contains legacy absolute paths. Rebuilding index for current root.");
                        return RebuildEmployeeIndex();
                    }

                    var existingCount = _employeeIndexDbService.GetEmployeeIndexCount();
                    return new EmployeeIndexRebuildResult
                    {
                        WasRebuildAttempted = false,
                        IsSuccessful = true,
                        RecordsFound = existingCount,
                        RecordsImported = existingCount,
                        Message = "Employee index already exists."
                    };
                }

                return RebuildEmployeeIndex();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.EnsureEmployeeIndexBuilt", ex);
                return new EmployeeIndexRebuildResult
                {
                    WasRebuildAttempted = true,
                    IsSuccessful = false,
                    Message = ex.Message
                };
            }
        }

        public EmployeeIndexRebuildResult RebuildEmployeeIndex()
        {
            if (_employeeIndexDbService == null)
                return new EmployeeIndexRebuildResult { Message = "EmployeeIndexDbService is not configured." };

            var foldersScanned = 0;
            var foldersSkipped = 0;
            var rows = new List<EmployeeIndexRow>();

            foreach (var source in EnumerateEmployeeFolders())
            {
                foldersScanned++;
                var jsonPath = Path.Combine(source.EmployeeFolder, "employee.json");
                if (!File.Exists(jsonPath))
                {
                    LoggingService.LogWarning("EmployeeService.RebuildEmployeeIndex",
                        $"Skipped (no employee.json): {source.EmployeeFolder} [firm: {source.FirmName}]");
                    foldersSkipped++;
                    continue;
                }

                var data = ReadJson<EmployeeData>(jsonPath);
                if (data == null)
                {
                    LoggingService.LogWarning("EmployeeService.RebuildEmployeeIndex",
                        $"Skipped (unreadable employee.json): {source.EmployeeFolder} [firm: {source.FirmName}]");
                    foldersSkipped++;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(data.UniqueId))
                {
                    LoggingService.LogWarning("EmployeeService.RebuildEmployeeIndex",
                        $"Skipped (empty UniqueId, not written on rebuild): {source.EmployeeFolder} [firm: {source.FirmName}]");
                    foldersSkipped++;
                    continue;
                }

                _tagCatalogService.AddTagsForEmployee(source.FirmName, data);
                rows.Add(BuildEmployeeIndexRow(data, source.FirmName, source.EmployeeFolder));
            }

            var result = _employeeIndexDbService.RebuildEmployeeIndex(rows, _localDbService, foldersScanned, foldersSkipped);
            if (result.WasRebuildAttempted)
                InvalidateEmployeeListCache();
            return result;
        }

        public List<ArchiveLogEntry> LoadArchiveLog()
        {
            try
            {
                if (_useLocalDbArchiveLog && _archiveLogStorage != null)
                    return _archiveLogStorage.GetAllArchiveLogs();

                var path = GetArchiveLogPath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return new List<ArchiveLogEntry>();
                return LoadArchiveLogEntries(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.LoadArchiveLog", ex);
                return new List<ArchiveLogEntry>();
            }
        }

        private static List<ArchiveLogEntry> LoadArchiveLogEntries(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return new List<ArchiveLogEntry>();

            try
            {
                var raw = SafeFileService.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    LoggingService.LogWarning("EmployeeService.LoadArchiveLogEntries",
                        $"archive_log.json is empty and will be treated as an empty log: {path}");
                    return new List<ArchiveLogEntry>();
                }

                return ReadJsonOrDefault(path, new List<ArchiveLogEntry>());
            }
            catch (JsonException ex)
            {
                LoggingService.LogWarning("EmployeeService.LoadArchiveLogEntries",
                    $"archive_log.json is invalid and will be treated as an empty log: {path}. {ex.Message}");
                return new List<ArchiveLogEntry>();
            }
        }

        private async Task AppendArchiveLog(ArchiveLogEntry entry)
        {
            await _historyLock.WaitAsync();
            try
            {
                if (string.IsNullOrWhiteSpace(entry.OperationId))
                    entry.OperationId = Guid.NewGuid().ToString();

                if (_useLocalDbArchiveLog && _archiveLogStorage != null)
                {
                    _archiveLogStorage.InsertArchiveLog(entry);
                    return;
                }

                var path = GetArchiveLogPath();
                if (string.IsNullOrEmpty(path)) return;

                var entries = LoadArchiveLogEntries(path);
                entries.Add(entry);
                WriteJsonAtomic(path, entries);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.AppendArchiveLog", ex);
            }
            finally
            {
                _historyLock.Release();
            }
        }

        /// <summary>Removes the given archive log entries. Used to erase a period that was added by mistake.</summary>
        public async Task<int> RemoveArchiveLogEntriesAsync(IReadOnlyCollection<ArchiveLogEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return 0;

            await _historyLock.WaitAsync();
            try
            {
                if (_useLocalDbArchiveLog && _archiveLogStorage is SqliteArchiveLogStorage sqlite)
                    return sqlite.DeleteArchiveLogEntries(entries);

                if (_useLocalDbArchiveLog && _archiveLogStorage != null)
                    throw new InvalidOperationException("Archive log removal is supported only for local SQLite storage.");

                var path = GetArchiveLogPath();
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return 0;

                var log = LoadArchiveLogEntries(path);
                var removed = log.RemoveAll(existing => entries.Any(entry =>
                    string.Equals(existing.OperationId, entry.OperationId, StringComparison.Ordinal)
                    && string.Equals(existing.Action, entry.Action, StringComparison.Ordinal)
                    && string.Equals(existing.FirmName, entry.FirmName, StringComparison.Ordinal)
                    && string.Equals(existing.EmployeeFolder, entry.EmployeeFolder, StringComparison.Ordinal)
                    && string.Equals(existing.Date, entry.Date, StringComparison.Ordinal)));
                if (removed > 0)
                    WriteJsonAtomic(path, log);
                return removed;
            }
            finally
            {
                _historyLock.Release();
            }
        }

        // ============ ARCHIVE ============

        public List<ArchivedEmployeeSummary> GetArchivedEmployees()
        {
            var archiveFolder = _folderService.GetArchiveFolder();
            if (string.IsNullOrEmpty(archiveFolder) || !Directory.Exists(archiveFolder))
                return new List<ArchivedEmployeeSummary>();

            if (_employeeIndexDbService != null)
            {
                try
                {
                    var rows = _employeeIndexDbService.GetArchivedEmployeeRows();
                    if (rows.Count > 0)
                    {
                        var indexed = rows
                            .Select(BuildArchivedSummaryFromIndexRow)
                            .ToList();
                        EnrichArchivedSummariesWithArchiveDates(indexed);
                        return indexed;
                    }

                    if (!HasAnyEmployeeFolders(archiveFolder))
                        return new List<ArchivedEmployeeSummary>();

                    LoggingService.LogWarning("EmployeeService.GetArchivedEmployees",
                        "Employee index returned no archived rows while archive folders exist. Falling back to file scan.");
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeeService.GetArchivedEmployees",
                        $"Employee index read failed for archive list, falling back to file scan. {ex.Message}");
                }
            }

            var fromFiles = GetArchivedEmployeesFromFiles(archiveFolder);
            EnrichArchivedSummariesWithArchiveDates(fromFiles);
            return fromFiles;
        }

        private void EnrichArchivedSummariesWithArchiveDates(List<ArchivedEmployeeSummary> summaries)
        {
            if (summaries.Count == 0)
                return;

            var latestByFolder = new Dictionary<string, (string Timestamp, string Display)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in LoadArchiveLog())
            {
                if (!string.Equals(entry.Action, "Archived", StringComparison.OrdinalIgnoreCase)
                    || entry.IsReverted
                    || string.IsNullOrWhiteSpace(entry.EmployeeFolder))
                {
                    continue;
                }

                var display = TryFormatArchiveLogTimestamp(entry.Timestamp)
                    ?? TryFormatArchiveLogTimestamp(entry.Date);
                if (string.IsNullOrEmpty(display))
                    continue;

                var timestampKey = string.IsNullOrWhiteSpace(entry.Timestamp) ? entry.Date : entry.Timestamp;
                if (!latestByFolder.TryGetValue(entry.EmployeeFolder, out var current)
                    || string.Compare(timestampKey, current.Timestamp, StringComparison.Ordinal) > 0)
                {
                    latestByFolder[entry.EmployeeFolder] = (timestampKey, display);
                }
            }

            foreach (var summary in summaries)
            {
                if (string.IsNullOrWhiteSpace(summary.EmployeeFolder))
                    continue;

                if (latestByFolder.TryGetValue(summary.EmployeeFolder, out var archived))
                {
                    summary.ArchivedOn = archived.Display;
                    continue;
                }

                try
                {
                    if (Directory.Exists(summary.EmployeeFolder))
                        summary.ArchivedOn = Directory.GetLastWriteTime(summary.EmployeeFolder).ToString("dd.MM.yyyy");
                }
                catch
                {
                    // Best-effort metadata only.
                }
            }
        }

        private static string? TryFormatArchiveLogTimestamp(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var exact))
            {
                return exact.ToString("dd.MM.yyyy");
            }

            if (DateTime.TryParseExact(value.Trim(), "dd.MM.yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var dotted))
            {
                return dotted.ToString("dd.MM.yyyy");
            }

            return DateParsingHelper.TryParseDate(value)?.ToString("dd.MM.yyyy");
        }

        public List<ArchivedEmployeeSummary> GetActiveEmployeeFirmHistory()
        {
            var result = new List<ArchivedEmployeeSummary>();
            if (_companyService == null)
                return result;

            foreach (var company in _companyService.Companies)
            {
                var employeesFolder = _folderService.GetEmployeesFolder(company.Name);
                if (string.IsNullOrEmpty(employeesFolder) || !Directory.Exists(employeesFolder))
                    continue;

                foreach (var folder in Directory.GetDirectories(employeesFolder))
                {
                    try
                    {
                        var data = ReadEmployeeDataUsingIndex(folder, company.Name);
                        if (data == null || data.FirmHistory == null || data.FirmHistory.Count == 0) continue;

                        var fullName = $"{data.FirstName} {data.LastName}";
                        var row = FindCachedIndexRow(folder);
                        var photo = row != null && EmployeeIndexExtras.IsFresh(row, null)
                            ? row.PhotoPath
                            : ResolvePhotoPath(folder, data);
                        var hasPhoto = !string.IsNullOrEmpty(photo);
                        var deduplicated = data.FirmHistory
                            .Where(fh => !string.Equals(fh.FirmName, company.Name, StringComparison.OrdinalIgnoreCase)
                                || !string.IsNullOrWhiteSpace(fh.EndDate))
                            .GroupBy(fh => $"{fh.FirmName}|{fh.StartDate}")
                            .Select(g => g.Last())
                            .ToList();

                        foreach (var fh in deduplicated)
                        {
                            result.Add(new ArchivedEmployeeSummary
                            {
                                UniqueId = data.UniqueId,
                                FullName = fullName,
                                PositionTitle = data.PositionTag,
                                FirmName = fh.FirmName,
                                StartDate = fh.StartDate,
                                EndDate = fh.EndDate,
                                EmployeeFolder = folder,
                                PhotoPath = photo,
                                HasPhoto = hasPhoto,
                                ParsedStartDate = DateParsingHelper.TryParseDate(fh.StartDate),
                                ParsedEndDate = DateParsingHelper.TryParseDate(fh.EndDate)
                            });
                        }
                    }
                    catch (Exception ex) { LoggingService.LogError("EmployeeService.GetActiveEmployeeFirmHistory", ex); }
                }
            }
            return result;
        }

        /// <summary>
        /// Expands every <see cref="EmployeeData.FirmHistory"/> period of ARCHIVED employees into
        /// individual <see cref="ArchivedEmployeeSummary"/> rows. <see cref="GetArchivedEmployees"/>
        /// only surfaces the last firm, so without this the previous firm of an employee who was
        /// archived → restored to another firm → archived again becomes invisible to finance
        /// (salary for the earlier firm/month disappears). Mirrors
        /// <see cref="GetActiveEmployeeFirmHistory"/> but scans the archive folder.
        /// </summary>
        public List<ArchivedEmployeeSummary> GetArchivedEmployeeFirmHistory()
        {
            var result = new List<ArchivedEmployeeSummary>();
            var archiveFolder = _folderService.GetArchiveFolder();
            if (string.IsNullOrEmpty(archiveFolder) || !Directory.Exists(archiveFolder))
                return result;

            foreach (var folder in Directory.GetDirectories(archiveFolder))
            {
                try
                {
                    var data = ReadEmployeeDataUsingIndex(folder, null);
                    if (data == null || data.FirmHistory == null || data.FirmHistory.Count == 0) continue;

                    var fullName = $"{data.FirstName} {data.LastName}";
                    var row = FindCachedIndexRow(folder);
                    var photo = row != null && row.ExtrasVersion >= EmployeeIndexExtras.CurrentVersion
                        ? row.PhotoPath
                        : ResolvePhotoPath(folder, data);
                    var hasPhoto = !string.IsNullOrEmpty(photo);
                    var deduplicated = data.FirmHistory
                        .Where(fh => !string.IsNullOrWhiteSpace(fh.FirmName))
                        .GroupBy(fh => $"{fh.FirmName}|{fh.StartDate}")
                        .Select(g => g.Last())
                        .ToList();

                    foreach (var fh in deduplicated)
                    {
                        result.Add(new ArchivedEmployeeSummary
                        {
                            UniqueId = data.UniqueId,
                            FullName = fullName,
                            PositionTitle = data.PositionTag,
                            FirmName = fh.FirmName,
                            StartDate = fh.StartDate,
                            EndDate = fh.EndDate,
                            EmployeeFolder = folder,
                            PhotoPath = photo,
                            HasPhoto = hasPhoto,
                            ParsedStartDate = DateParsingHelper.TryParseDate(fh.StartDate),
                            ParsedEndDate = DateParsingHelper.TryParseDate(fh.EndDate)
                        });
                    }
                }
                catch (Exception ex) { LoggingService.LogError("EmployeeService.GetArchivedEmployeeFirmHistory", ex); }
            }
            return result;
        }

        public async Task<RestoreEmployeeResult> RestoreFromArchive(string archiveEmployeeFolder, string newFirmName, string newStartDate, string newContractSignDate, string positionTag, string positionNumber, string workAddressTag)
        {
            if (ServerWorkspace.Current is { Person: not null } session)
            {
                var place = await MoveOnServerAsync(session, archiveEmployeeFolder, (client, card) =>
                    client.RestoreAsync(card.UniqueId, newFirmName, positionTag, positionNumber, workAddressTag, newStartDate, newContractSignDate));
                return new RestoreEmployeeResult { RestoredFolder = place };
            }
            try
            {
                // Read the archive copy before it is moved, so a wrong transfer can be put back later.
                var archivedJsonBefore = TryReadText(Path.Combine(archiveEmployeeFolder, "employee.json"));
                var archivedFilesBefore = ListRelativeFiles(archiveEmployeeFolder);

                var destFolder = await RestoreArchivedEmployeeCore(
                    archiveEmployeeFolder,
                    newFirmName,
                    newStartDate,
                    newContractSignDate,
                    positionTag,
                    positionNumber,
                    workAddressTag);

                if (string.IsNullOrWhiteSpace(destFolder))
                    return new RestoreEmployeeResult();

                var restoredData = LoadEmployeeData(destFolder);
                var opId = Guid.NewGuid().ToString();
                await AppendArchiveLog(new ArchiveLogEntry
                {
                    OperationId = opId,
                    EmployeeName = restoredData == null
                        ? Path.GetFileName(destFolder)
                        : $"{restoredData.FirstName} {restoredData.LastName}",
                    FirmName = newFirmName,
                    EmployeeFolder = destFolder,
                    Action = "Restored",
                    Date = newStartDate,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });

                WriteTransferSnapshot(new TransferSnapshot
                {
                    RestoreOperationId = opId,
                    UniqueId = restoredData?.UniqueId ?? string.Empty,
                    EmployeeName = restoredData == null ? Path.GetFileName(destFolder) : $"{restoredData.FirstName} {restoredData.LastName}",
                    OriginalFirm = ReadArchivedFromFirm(archivedJsonBefore),
                    RestoredFirm = newFirmName,
                    ArchiveFolder = archiveEmployeeFolder,
                    RestoredFolder = destFolder,
                    ArchivedJson = archivedJsonBefore,
                    Files = archivedFilesBefore.ToList()
                });

                LoggingService.LogInfo("EmployeeService", $"Employee restored to {newFirmName}: {destFolder}");
                _adminMirrorSyncService?.EnqueueEmployeeUpsert(newFirmName, destFolder, restoredData);
                if (restoredData != null)
                    UpsertEmployeeIndex(destFolder, restoredData, newFirmName);
                _financeService?.CleanupGhostFolders();
                return new RestoreEmployeeResult
                {
                    RestoredFolder = destFolder,
                    OperationId = opId
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.RestoreFromArchive", ex);
                return new RestoreEmployeeResult();
            }
        }

        public async Task<UndoArchiveResult> UndoArchiveAsync(string operationId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(operationId) || ServerWorkspace.Person != null) // a person takes people back in the archive itself
                    return new UndoArchiveResult();

                ArchiveLogEntry? target;
                if (_useLocalDbArchiveLog && _archiveLogStorage != null)
                {
                    target = _archiveLogStorage.GetActiveArchiveLogEntry(operationId);
                }
                else
                {
                    var archiveEntries = LoadArchiveLog();
                    target = archiveEntries.FirstOrDefault(entry =>
                        string.Equals(entry.OperationId, operationId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(entry.Action, "Archived", StringComparison.OrdinalIgnoreCase)
                        && !entry.IsReverted);
                }

                if (target == null)
                    return new UndoArchiveResult();

                var archiveFolderPath = !string.IsNullOrWhiteSpace(target.EmployeeFolder) && Directory.Exists(target.EmployeeFolder)
                    ? target.EmployeeFolder
                    : Path.Combine(_folderService.GetArchiveFolder(), Path.GetFileName(target.EmployeeFolder ?? string.Empty));
                if (string.IsNullOrWhiteSpace(archiveFolderPath) || !Directory.Exists(archiveFolderPath))
                {
                    LoggingService.LogWarning("EmployeeService.UndoArchiveAsync",
                        $"Archive folder was not found for operation {operationId}");
                    return new UndoArchiveResult();
                }

                var archivedUniqueId = ReadEmployeeUniqueId(archiveFolderPath);
                var activeFolder = FindActiveEmployeeFolder(archivedUniqueId);
                if (!string.IsNullOrWhiteSpace(activeFolder))
                {
                    LoggingService.LogWarning("EmployeeService.UndoArchiveAsync",
                        $"Undo blocked: the person is already active in {activeFolder} (operation {operationId})");
                    return new UndoArchiveResult();
                }

                var restoredFolder = await RestoreArchivedEmployeeCore(
                    archiveFolderPath,
                    target.FirmName,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    isUndo: true);
                if (string.IsNullOrWhiteSpace(restoredFolder))
                    return new UndoArchiveResult();

                var undoOperationId = Guid.NewGuid().ToString();
                await MarkArchiveLogReverted(operationId, undoOperationId);

                await AddHistoryEntry(restoredFolder, new EmployeeHistoryEntry
                {
                    EventType = "ArchiveUndone",
                    Action = Res("HistoryActionArchiveUndone"),
                    Field = target.FirmName,
                    Description = string.Format(Res("HistoryDescArchiveUndone"), target.FirmName)
                });

                var restoredData = LoadEmployeeData(restoredFolder);
                _adminMirrorSyncService?.EnqueueEmployeeUpsert(target.FirmName, restoredFolder, restoredData);
                if (restoredData != null)
                    UpsertEmployeeIndex(restoredFolder, restoredData, target.FirmName);
                return new UndoArchiveResult
                {
                    RestoredFolder = restoredFolder,
                    UndoOperationId = undoOperationId
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.UndoArchiveAsync", ex);
                return new UndoArchiveResult();
            }
        }

        // ------------------------------------------------------------ transfer undo

        private string GetTransferSnapshotFolder()
        {
            var backups = _folderService.GetBackupsFolder();
            return string.IsNullOrWhiteSpace(backups) ? string.Empty : Path.Combine(backups, "transfer-undo");
        }

        private string GetTransferSnapshotPath(string restoreOperationId)
        {
            var folder = GetTransferSnapshotFolder();
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(restoreOperationId)
                || restoreOperationId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return string.Empty;
            return Path.Combine(folder, restoreOperationId + ".json");
        }

        private void WriteTransferSnapshot(TransferSnapshot snapshot)
        {
            if (ServerWorkspace.IsActive) // a transfer is undone only in the folder mode, and the server has no "backups" folder
                return;
            try
            {
                if (string.IsNullOrWhiteSpace(snapshot.ArchivedJson) || string.IsNullOrWhiteSpace(snapshot.OriginalFirm))
                    return;
                var path = GetTransferSnapshotPath(snapshot.RestoreOperationId);
                if (string.IsNullOrWhiteSpace(path))
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                WriteJsonAtomic(path, snapshot);

                // Undo is offered for 10 days; older snapshots are not needed.
                foreach (var old in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.json"))
                {
                    if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-14))
                        TryDeleteFile(old);
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.WriteTransferSnapshot", ex.Message);
            }
        }

        public TransferSnapshot? LoadTransferSnapshot(string restoreOperationId)
        {
            var path = GetTransferSnapshotPath(restoreOperationId);
            return string.IsNullOrWhiteSpace(path) || !File.Exists(path) ? null : ReadJson<TransferSnapshot>(path);
        }

        public bool HasTransferSnapshot(string restoreOperationId)
        {
            var path = GetTransferSnapshotPath(restoreOperationId);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        public void DeleteTransferSnapshot(string restoreOperationId)
        {
            var path = GetTransferSnapshotPath(restoreOperationId);
            if (!string.IsNullOrWhiteSpace(path))
                TryDeleteFile(path);
        }

        /// <summary>The folder of an active (not archived) person with this id in any firm, or null.</summary>
        public string? FindActiveEmployeeFolder(string? uniqueId)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || _companyService == null)
                return null;
            foreach (var company in _companyService.Companies.ToList())
            {
                var folder = FindEmployeeFolderInFirm(company.Name, uniqueId);
                if (!string.IsNullOrWhiteSpace(folder))
                    return folder;
            }
            return null;
        }

        public string? FindEmployeeFolderInFirm(string firmName, string? uniqueId)
        {
            if (string.IsNullOrWhiteSpace(firmName) || string.IsNullOrWhiteSpace(uniqueId))
                return null;
            var employeesFolder = _folderService.GetEmployeesFolder(firmName);
            return FindEmployeeFolderByUniqueId(employeesFolder, uniqueId);
        }

        /// <summary>
        /// Moves an active person's folder into another firm with the given profile.
        /// Returns the new folder, or an empty string when nothing was changed.
        /// </summary>
        public async Task<string> MoveEmployeeToFirmAsync(string currentFolder, string targetFirm, EmployeeData data)
        {
            if (string.IsNullOrWhiteSpace(currentFolder) || !Directory.Exists(currentFolder) || data == null)
                return string.Empty;

            var employeesFolder = _folderService.GetEmployeesFolder(targetFirm);
            if (string.IsNullOrWhiteSpace(employeesFolder))
                return string.Empty;
            Directory.CreateDirectory(employeesFolder);

            if (!string.IsNullOrWhiteSpace(FindEmployeeFolderByUniqueId(employeesFolder, data.UniqueId)))
            {
                LoggingService.LogWarning("EmployeeService.MoveEmployeeToFirmAsync",
                    $"Move blocked: {data.UniqueId} already exists in {targetFirm}");
                return string.Empty;
            }

            var destFolder = ResolveAvailableFolder(employeesFolder,
                NormalizeFolderName($"{data.FirstName}_{data.LastName} - {data.StartDate}"));
            if (string.IsNullOrWhiteSpace(destFolder))
                return string.Empty;

            try
            {
                CopyDirectory(currentFolder, destFolder);
                // Check the copy before the profile is rewritten (the check compares file sizes).
                var copyComplete = ArchiveCopyContainsAllSourceFiles(currentFolder, destFolder, out _);
                var jsonPath = Path.Combine(destFolder, "employee.json");
                if (copyComplete)
                    WriteJsonAtomic(jsonPath, data);

                var verify = copyComplete ? ReadJson<EmployeeData>(jsonPath) : null;
                if (verify == null || string.IsNullOrEmpty(verify.FirstName)
                    || !string.Equals(verify.UniqueId, data.UniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    LoggingService.LogWarning("EmployeeService.MoveEmployeeToFirmAsync", $"Copy check failed for {destFolder}");
                    await TryDeleteDirectoryAsync(destFolder);
                    return string.Empty;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.MoveEmployeeToFirmAsync", ex);
                await TryDeleteDirectoryAsync(destFolder);
                return string.Empty;
            }

            await TryCleanupDeferredDirectoryAsync(currentFolder);
            if (Directory.Exists(currentFolder))
            {
                await PendingCleanupService.EnqueueAsync(currentFolder, "undo-transfer-folder");
                ScheduleDeferredCleanupRetry(currentFolder, "EmployeeService.MoveEmployeeToFirmAsync");
            }

            _adminMirrorSyncService?.EnqueueEmployeeUpsert(targetFirm, destFolder, data);
            UpsertEmployeeIndex(destFolder, data, targetFirm);
            InvalidateEmployeeListCache();
            _financeService?.CleanupGhostFolders();
            return destFolder;
        }

        /// <summary>All files under the folder, relative to it.</summary>
        internal static IReadOnlyList<string> ListRelativeFiles(string folder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    return Array.Empty<string>();
                return Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(folder, file))
                    .ToList();
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.ListRelativeFiles", ex.Message);
                return Array.Empty<string>();
            }
        }

        private static string TryReadText(string path)
        {
            try
            {
                return File.Exists(path) ? SafeFileService.ReadAllText(path, System.Text.Encoding.UTF8) : string.Empty;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.TryReadText", ex.Message);
                return string.Empty;
            }
        }

        private static string ReadArchivedFromFirm(string json)
        {
            try
            {
                return string.IsNullOrWhiteSpace(json) ? string.Empty : JsonSerializer.Deserialize<EmployeeData>(json)?.ArchivedFromFirm ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.TryDeleteFile", ex.Message);
            }
        }

        private async Task<string> RestoreArchivedEmployeeCore(
            string archiveEmployeeFolder,
            string targetFirmName,
            string newStartDate,
            string newContractSignDate,
            string positionTag,
            string positionNumber,
            string workAddressTag,
            bool isUndo = false)
        {
            if (string.IsNullOrWhiteSpace(archiveEmployeeFolder) || !Directory.Exists(archiveEmployeeFolder))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Archive employee folder not found: {archiveEmployeeFolder}");
                NotifyOperationFailure(Res("MsgRestoreSourceMissing"));
                return string.Empty;
            }

            var jsonPath = Path.Combine(archiveEmployeeFolder, "employee.json");
            if (!File.Exists(jsonPath))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Archive employee.json not found: {jsonPath}");
                NotifyOperationFailure(Res("MsgRestoreSourceMissing"));
                return string.Empty;
            }

            var data = ReadJson<EmployeeData>(jsonPath);
            if (data == null)
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Could not read archived employee data: {jsonPath}");
                NotifyOperationFailure(Res("MsgRestoreError"));
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(data.UniqueId))
                data.UniqueId = Guid.NewGuid().ToString();

            if (!isUndo)
            {
                DocumentPackagePeriods.CloseOpenPeriods(data);
                CustomDocumentValidity.CloseAll(data);
                data.StartDate = newStartDate;
                data.ContractSignDate = newContractSignDate;
                data.PositionTag = positionTag;
                data.PositionNumber = positionNumber;
                data.WorkAddressTag = workAddressTag;
            }

            data.EndDate = string.Empty;
            data.IsArchived = false;
            data.ArchivedFromFirm = string.Empty;
            data.Status = "Active";

            if (isUndo && !string.IsNullOrWhiteSpace(targetFirmName))
            {
                data.FirmHistory ??= new List<FirmHistoryEntry>();
                var latestFirmEntry = data.FirmHistory.LastOrDefault(fh =>
                    string.Equals(fh.FirmName, targetFirmName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fh.StartDate, data.StartDate, StringComparison.OrdinalIgnoreCase));
                if (latestFirmEntry != null)
                    latestFirmEntry.EndDate = string.Empty;
            }

            var employeesFolder = _folderService.GetEmployeesFolder(targetFirmName);
            if (string.IsNullOrEmpty(employeesFolder))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Employees folder path is empty for firm '{targetFirmName}'");
                NotifyOperationFailure(Res("MsgEmployeesRootMissing"));
                return string.Empty;
            }

            Directory.CreateDirectory(employeesFolder);

            var existingFolderWithSameId = FindEmployeeFolderByUniqueId(employeesFolder, data.UniqueId);
            if (!string.IsNullOrWhiteSpace(existingFolderWithSameId))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Restore blocked because employee with the same UniqueId already exists: {existingFolderWithSameId}");
                NotifyOperationFailure(Res("MsgRestoreConflict"));
                return string.Empty;
            }

            var destFolder = ResolveAvailableFolder(employeesFolder,
                NormalizeFolderName($"{data.FirstName}_{data.LastName} - {data.StartDate}"));
            if (string.IsNullOrWhiteSpace(destFolder))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Could not resolve destination folder for {data.FirstName} {data.LastName} in {employeesFolder}");
                NotifyOperationFailure(Res("MsgRestoreError"));
                return string.Empty;
            }

            CopyDirectory(archiveEmployeeFolder, destFolder);

            var restoredJsonPath = Path.Combine(destFolder, "employee.json");
            WriteJsonAtomic(restoredJsonPath, data);

            var verify = ReadJson<EmployeeData>(restoredJsonPath);
            if (verify == null || string.IsNullOrEmpty(verify.FirstName) || !string.Equals(verify.UniqueId, data.UniqueId, StringComparison.OrdinalIgnoreCase))
            {
                LoggingService.LogError("EmployeeService.RestoreArchivedEmployeeCore", new InvalidOperationException(
                    $"Restored employee.json validation failed for {restoredJsonPath}"));
                await TryDeleteDirectoryAsync(destFolder);
                NotifyOperationFailure(Res("MsgRestoreError"));
                return string.Empty;
            }

            await TryCleanupDeferredDirectoryAsync(archiveEmployeeFolder);
            if (Directory.Exists(archiveEmployeeFolder))
            {
                LoggingService.LogWarning("EmployeeService.RestoreArchivedEmployeeCore",
                    $"Archive folder still exists after restore, scheduling cleanup: {archiveEmployeeFolder}");
                await PendingCleanupService.EnqueueAsync(archiveEmployeeFolder, isUndo ? "undo-archive-folder" : "restore-archive-folder");
                ScheduleDeferredCleanupRetry(archiveEmployeeFolder, "EmployeeService.RestoreArchivedEmployeeCore");
            }

            return destFolder;
        }

        private async Task MarkArchiveLogReverted(string operationId, string undoOperationId)
        {
            await _historyLock.WaitAsync();
            try
            {
                if (_useLocalDbArchiveLog && _archiveLogStorage != null)
                {
                    _archiveLogStorage.MarkArchiveLogReverted(operationId, undoOperationId);
                    return;
                }

                var path = GetArchiveLogPath();
                if (string.IsNullOrWhiteSpace(path))
                    return;

                var entries = LoadArchiveLogEntries(path);
                var target = entries.FirstOrDefault(entry =>
                    string.Equals(entry.OperationId, operationId, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                    return;

                target.IsReverted = true;
                target.RevertedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                target.RevertedByOperationId = undoOperationId;
                WriteJsonAtomic(path, entries);
            }
            finally
            {
                _historyLock.Release();
            }
        }

        /// <summary>
        /// A person with an own login does not see everything in the folder, so the server moves it and writes the history. Empty when it did not work.
        /// </summary>
        private async Task<string> MoveOnServerAsync(ServerSession session, string folder, Func<AgencyServerClient, EmployeeData, Task<string>> move)
        {
            try
            {
                if (LoadEmployeeData(folder) is not { } card)
                    return string.Empty;
                var place = await move(session.Client, card);
                await session.Files.RefreshAsync();
                InvalidateEmployeeListCache();
                return Path.Combine(session.Root, place.Replace('/', '\\'));
            }
            catch (AgencyServerException ex)
            {
                LoggingService.LogWarning("EmployeeService.MoveOnServer", ex.MessageKey);
                NotifyOperationFailure(Res(ex.MessageKey));
                return string.Empty;
            }
        }

        public async Task<ArchiveEmployeeResult> ArchiveEmployee(string employeeFolder, string firmName, string endDate)
        {
            if (ServerWorkspace.Current is { Person: not null } session)
                return new ArchiveEmployeeResult { ArchiveFolder = await MoveOnServerAsync(session, employeeFolder, (client, card) => client.ArchiveAsync(card.UniqueId, firmName, card.StartDate, endDate)) };

            string jsonPath = string.Empty;
            string? originalJson = null;
            string destFolder = string.Empty;
            var archiveCommitted = false;
            try
            {
                if (string.IsNullOrWhiteSpace(employeeFolder) || !Directory.Exists(employeeFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee",
                        $"Employee folder not found: {employeeFolder}");
                    NotifyOperationFailure(Res("MsgArchiveSourceMissing"));
                    return new ArchiveEmployeeResult();
                }

                var archiveFolder = _folderService.GetArchiveFolder();
                if (string.IsNullOrEmpty(archiveFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee", "Archive folder path is empty.");
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }
                Directory.CreateDirectory(archiveFolder);

                jsonPath = Path.Combine(employeeFolder, "employee.json");
                if (!File.Exists(jsonPath))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee",
                        $"employee.json not found: {jsonPath}");
                    NotifyOperationFailure(Res("MsgArchiveSourceMissing"));
                    return new ArchiveEmployeeResult();
                }

                string employeeName = "";
                string? employeeUniqueId = null;

                if (File.Exists(jsonPath))
                {
                    originalJson = SafeFileService.ReadAllText(jsonPath, System.Text.Encoding.UTF8);
                    var data = JsonSerializer.Deserialize<EmployeeData>(originalJson);
                    if (data != null)
                    {
                        if (string.IsNullOrWhiteSpace(data.UniqueId))
                            data.UniqueId = Guid.NewGuid().ToString();

                        employeeUniqueId = data.UniqueId;
                        employeeName = $"{data.FirstName} {data.LastName}";
                        data.FirmHistory ??= new List<FirmHistoryEntry>();

                        var alreadyExists = data.FirmHistory.Any(fh =>
                            fh.FirmName == firmName && fh.StartDate == data.StartDate);
                        if (!alreadyExists)
                        {
                            data.FirmHistory.Add(new FirmHistoryEntry
                            {
                                FirmName = firmName,
                                StartDate = data.StartDate,
                                EndDate = endDate
                            });
                        }
                        else
                        {
                            var existing = data.FirmHistory.Last(fh =>
                                fh.FirmName == firmName && fh.StartDate == data.StartDate);
                            existing.EndDate = endDate;
                        }

                        data.EndDate = endDate;
                        data.IsArchived = true;
                        data.ArchivedFromFirm = firmName;
                        data.Status = "Dismissed";
                        AssignMissingCustomDocumentFirms(data, firmName);
                        WriteJsonAtomic(jsonPath, data);
                    }
                }

                var folderName = Path.GetFileName(employeeFolder);
                destFolder = ResolveArchiveDestinationFolder(archiveFolder, folderName, employeeUniqueId) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(destFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee",
                        $"Archive blocked because conflicting archive folder already exists for '{employeeFolder}'");
                    if (originalJson != null)
                        SafeFileService.WriteTextAtomic(jsonPath, originalJson, System.Text.Encoding.UTF8);
                    NotifyOperationFailure(Res("MsgArchiveConflict"));
                    return new ArchiveEmployeeResult();
                }

                CopyDirectory(employeeFolder, destFolder);

                var archivedJsonPath = Path.Combine(destFolder, "employee.json");
                if (!Directory.Exists(destFolder) || !File.Exists(archivedJsonPath))
                {
                    LoggingService.LogError("ArchiveEmployee",
                        new IOException($"Copy to archive failed for {employeeFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                var verifyData = ReadJson<EmployeeData>(archivedJsonPath);
                if (verifyData == null || string.IsNullOrEmpty(verifyData.FirstName))
                {
                    LoggingService.LogError("ArchiveEmployee",
                        new InvalidOperationException($"Archive verification failed for {destFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                if (!string.IsNullOrWhiteSpace(employeeUniqueId)
                    && !string.Equals(verifyData.UniqueId, employeeUniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    LoggingService.LogError("ArchiveEmployee",
                        new InvalidOperationException($"Archive UniqueId mismatch for {destFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                if (!ArchiveCopyContainsAllSourceFiles(employeeFolder, destFolder, out var copyMismatch))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee",
                        $"Archive copy is incomplete, source folder will not be deleted. {copyMismatch}");
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                archiveCommitted = true;
                var sourceCleanupDeferred = !await CleanupArchivedSourceFolderAsync(employeeFolder);
                if (sourceCleanupDeferred)
                {
                    LoggingService.LogWarning("ArchiveEmployee",
                        $"Employee folder still exists after archive, scheduling cleanup: {employeeFolder}");
                    await PendingCleanupService.EnqueueAsync(employeeFolder, "archive-source-folder");
                    ScheduleDeferredCleanupRetry(employeeFolder, "EmployeeService.ArchiveEmployee");
                }

                var opId = Guid.NewGuid().ToString();
                await AppendArchiveLog(new ArchiveLogEntry
                {
                    OperationId = opId,
                    EmployeeName = employeeName,
                    FirmName = firmName,
                    EmployeeFolder = destFolder,
                    Action = "Archived",
                    Date = endDate,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });

                LoggingService.LogInfo("EmployeeService", $"Employee archived: {employeeName} from {firmName}");
                _adminMirrorSyncService?.EnqueueEmployeeUpsert(firmName, destFolder, verifyData);
                if (verifyData != null)
                    UpsertEmployeeIndex(destFolder, verifyData, firmName);
                _financeService?.CleanupGhostFolders();
                return new ArchiveEmployeeResult
                {
                    ArchiveFolder = destFolder,
                    OperationId = opId,
                    SourceCleanupDeferred = sourceCleanupDeferred
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.ArchiveEmployee", ex);
                if (archiveCommitted)
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployee",
                        $"Archive copy was already committed; leaving archive folder in place: '{destFolder}'");
                }
                else
                {
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                }

                NotifyOperationFailure(Res("MsgArchiveError"));
                return new ArchiveEmployeeResult();
            }
        }

        public async Task<ArchiveEmployeeResult> ArchiveEmployeeFromPathAsync(string sourceEmployeeFolder, string firmName, string endDate)
        {
            if (ServerWorkspace.Person != null)
            {
                NotifyOperationFailure(Res("ServerPersonOwnerOnly")); // first back to the firm, then into the archive
                return new ArchiveEmployeeResult();
            }
            string jsonPath = string.Empty;
            string? originalJson = null;
            string destFolder = string.Empty;
            var archiveCommitted = false;
            try
            {
                if (string.IsNullOrWhiteSpace(sourceEmployeeFolder) || !Directory.Exists(sourceEmployeeFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync",
                        $"Employee folder not found: {sourceEmployeeFolder}");
                    NotifyOperationFailure(Res("MsgArchiveSourceMissing"));
                    return new ArchiveEmployeeResult();
                }

                var archiveFolder = _folderService.GetArchiveFolder();
                if (string.IsNullOrEmpty(archiveFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync", "Archive folder path is empty.");
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                Directory.CreateDirectory(archiveFolder);

                jsonPath = Path.Combine(sourceEmployeeFolder, "employee.json");
                if (!File.Exists(jsonPath))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync",
                        $"employee.json not found: {jsonPath}");
                    NotifyOperationFailure(Res("MsgArchiveSourceMissing"));
                    return new ArchiveEmployeeResult();
                }

                string employeeName = "";
                string? employeeUniqueId = null;

                originalJson = SafeFileService.ReadAllText(jsonPath, System.Text.Encoding.UTF8);
                var data = JsonSerializer.Deserialize<EmployeeData>(originalJson);
                if (data != null)
                {
                    if (string.IsNullOrWhiteSpace(data.UniqueId))
                        data.UniqueId = Guid.NewGuid().ToString();

                    employeeUniqueId = data.UniqueId;
                    employeeName = $"{data.FirstName} {data.LastName}";
                    data.FirmHistory ??= new List<FirmHistoryEntry>();

                    var alreadyExists = data.FirmHistory.Any(fh =>
                        fh.FirmName == firmName && fh.StartDate == data.StartDate);
                    if (!alreadyExists)
                    {
                        data.FirmHistory.Add(new FirmHistoryEntry
                        {
                            FirmName = firmName,
                            StartDate = data.StartDate,
                            EndDate = endDate
                        });
                    }
                    else
                    {
                        var existing = data.FirmHistory.Last(fh =>
                            fh.FirmName == firmName && fh.StartDate == data.StartDate);
                        existing.EndDate = endDate;
                    }

                    data.EndDate = endDate;
                    data.IsArchived = true;
                    data.ArchivedFromFirm = firmName;
                    data.Status = "Dismissed";
                    AssignMissingCustomDocumentFirms(data, firmName);
                    WriteJsonAtomic(jsonPath, data);
                }

                var folderName = Path.GetFileName(sourceEmployeeFolder);
                destFolder = ResolveArchiveDestinationFolder(archiveFolder, folderName, employeeUniqueId) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(destFolder))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync",
                        $"Archive blocked because conflicting archive folder already exists for '{sourceEmployeeFolder}'");
                    if (originalJson != null)
                        SafeFileService.WriteTextAtomic(jsonPath, originalJson, System.Text.Encoding.UTF8);
                    NotifyOperationFailure(Res("MsgArchiveConflict"));
                    return new ArchiveEmployeeResult();
                }

                CopyDirectory(sourceEmployeeFolder, destFolder);

                var archivedJsonPath = Path.Combine(destFolder, "employee.json");
                if (!Directory.Exists(destFolder) || !File.Exists(archivedJsonPath))
                {
                    LoggingService.LogError("ArchiveEmployeeFromPathAsync",
                        new IOException($"Copy to archive failed for {sourceEmployeeFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                var verifyData = ReadJson<EmployeeData>(archivedJsonPath);
                if (verifyData == null || string.IsNullOrEmpty(verifyData.FirstName))
                {
                    LoggingService.LogError("ArchiveEmployeeFromPathAsync",
                        new InvalidOperationException($"Archive verification failed for {destFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                if (!string.IsNullOrWhiteSpace(employeeUniqueId)
                    && !string.Equals(verifyData.UniqueId, employeeUniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    LoggingService.LogError("ArchiveEmployeeFromPathAsync",
                        new InvalidOperationException($"Archive UniqueId mismatch for {destFolder}"));
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                if (!ArchiveCopyContainsAllSourceFiles(sourceEmployeeFolder, destFolder, out var copyMismatch))
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync",
                        $"Archive copy is incomplete, source folder will not be deleted. {copyMismatch}");
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                    NotifyOperationFailure(Res("MsgArchiveError"));
                    return new ArchiveEmployeeResult();
                }

                archiveCommitted = true;
                var sourceCleanupDeferred = !await CleanupArchivedSourceFolderAsync(sourceEmployeeFolder);
                if (sourceCleanupDeferred)
                {
                    LoggingService.LogWarning("ArchiveEmployeeFromPathAsync",
                        $"Employee folder still exists after archive, scheduling cleanup: {sourceEmployeeFolder}");
                    await PendingCleanupService.EnqueueAsync(sourceEmployeeFolder, "archive-rd-source-folder");
                    ScheduleDeferredCleanupRetry(sourceEmployeeFolder, "EmployeeService.ArchiveEmployeeFromPathAsync");
                }

                var opId = Guid.NewGuid().ToString();
                await AppendArchiveLog(new ArchiveLogEntry
                {
                    OperationId = opId,
                    EmployeeName = employeeName,
                    FirmName = firmName,
                    EmployeeFolder = destFolder,
                    Action = "Archived",
                    Date = endDate,
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                });

                LoggingService.LogInfo("EmployeeService", $"Employee archived from Recently Deleted: {employeeName} from {firmName}");
                _adminMirrorSyncService?.EnqueueEmployeeUpsert(firmName, destFolder, verifyData);
                if (verifyData != null)
                    UpsertEmployeeIndex(destFolder, verifyData, firmName);
                return new ArchiveEmployeeResult
                {
                    ArchiveFolder = destFolder,
                    OperationId = opId,
                    SourceCleanupDeferred = sourceCleanupDeferred
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.ArchiveEmployeeFromPathAsync", ex);
                if (archiveCommitted)
                {
                    LoggingService.LogWarning("EmployeeService.ArchiveEmployeeFromPathAsync",
                        $"Archive copy was already committed; leaving archive folder in place: '{destFolder}'");
                }
                else
                {
                    await RollbackFailedArchiveAsync(jsonPath, originalJson, destFolder);
                }

                NotifyOperationFailure(Res("MsgArchiveError"));
                return new ArchiveEmployeeResult();
            }
        }

        internal async Task RollbackFailedArchiveAsync(string jsonPath, string? originalJson, string? destFolder)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(jsonPath) && originalJson != null && File.Exists(jsonPath))
                    SafeFileService.WriteTextAtomic(jsonPath, originalJson, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.RollbackFailedArchive",
                    $"Could not restore employee.json: {ex.Message}");
            }

            if (!string.IsNullOrWhiteSpace(destFolder) && Directory.Exists(destFolder))
                await TryDeleteDirectoryAsync(destFolder);
        }

        // ============ HISTORY ============

        public async Task AddHistoryEntry(string employeeFolder, string employeeId, EmployeeHistoryEntry entry)
        {
            await _historyLock.WaitAsync();
            try
            {
                if (string.IsNullOrWhiteSpace(entry.ActorName))
                {
                    var profile = _currentProfileService.CurrentProfile;
                    if (profile != null)
                        entry.ActorName = $"{profile.FirstName} {profile.LastName}".Trim();
                }

                if (_useLocalDbHistory && _employeeHistoryStorage != null && !string.IsNullOrWhiteSpace(employeeId))
                {
                    _employeeHistoryStorage.InsertEmployeeHistory(employeeId, employeeFolder, ResolveFirmNameForHistory(employeeFolder), entry);
                    return;
                }

                await AddHistoryEntryToJsonAsync(employeeFolder, entry);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.AddHistoryEntry", ex);
            }
            finally
            {
                _historyLock.Release();
            }
        }

        public async Task AddHistoryEntry(string employeeFolder, EmployeeHistoryEntry entry)
        {
            var employeeId = ReadEmployeeUniqueId(employeeFolder) ?? string.Empty;
            await AddHistoryEntry(employeeFolder, employeeId, entry);
        }

        public List<EmployeeHistoryEntry> LoadHistory(string employeeFolder)
        {
            try
            {
                var employeeId = ReadEmployeeUniqueId(employeeFolder) ?? string.Empty;
                if (_useLocalDbHistory && _employeeHistoryStorage != null && !string.IsNullOrWhiteSpace(employeeId))
                {
                    var dbEntries = _employeeHistoryStorage.GetEmployeeHistory(employeeId);
                    if (dbEntries.Count > 0)
                        return dbEntries;
                }

                var historyFile = Path.Combine(employeeFolder, "history.json");
                if (!File.Exists(historyFile) || File.Exists(historyFile + ".migrated"))
                    return new List<EmployeeHistoryEntry>();

                return LoadHistoryEntries(historyFile);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.LoadHistory", ex);
                return new List<EmployeeHistoryEntry>();
            }
        }

        public async Task DeleteHistoryEntry(string employeeFolder, string employeeId, EmployeeHistoryEntry entry)
        {
            if (entry == null)
                return;

            await _historyLock.WaitAsync();
            try
            {
                if (_useLocalDbHistory && _employeeHistoryStorage != null && !string.IsNullOrWhiteSpace(employeeId) && entry.Id > 0)
                {
                    _employeeHistoryStorage.DeleteEmployeeHistoryEntry(employeeId, entry.Id);
                    return;
                }

                var historyFile = Path.Combine(employeeFolder, "history.json");
                if (!File.Exists(historyFile))
                    return;

                var entries = LoadHistoryEntries(historyFile);
                var removed = entries.RemoveAll(x =>
                    x.Timestamp == entry.Timestamp
                    && string.Equals(x.EventType, entry.EventType, StringComparison.Ordinal)
                    && string.Equals(x.Action, entry.Action, StringComparison.Ordinal)
                    && string.Equals(x.Description, entry.Description, StringComparison.Ordinal)
                    && string.Equals(x.ActorName, entry.ActorName, StringComparison.Ordinal));

                if (removed > 0)
                    WriteJsonAtomic(historyFile, entries);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.DeleteHistoryEntry", ex);
            }
            finally
            {
                _historyLock.Release();
            }
        }

        /// <summary>
        /// Compares old and new employee data, logging any changed fields to history.
        /// </summary>
        public async Task RecordChanges(string employeeFolder, EmployeeData oldData, EmployeeData newData)
        {
            try
            {
                var changes = new List<(string Field, string OldVal, string NewVal)>();

                void Check(string field, string oldVal, string newVal)
                {
                    if (oldVal != newVal) changes.Add((field, oldVal, newVal));
                }

                Check(Res("HistFieldFirstName"), oldData.FirstName, newData.FirstName);
                Check(Res("HistFieldLastName"), oldData.LastName, newData.LastName);
                Check(Res("HistFieldBirthDate"), oldData.BirthDate, newData.BirthDate);
                Check(Res("HistFieldGender"),
                    oldData.Gender == "female" ? Res("GenderFemale") : Res("GenderMale"),
                    newData.Gender == "female" ? Res("GenderFemale") : Res("GenderMale"));
                Check(Res("HistFieldDocumentProfileType"), FormatDocumentProfile(oldData), FormatDocumentProfile(newData));
                Check(Res("HistFieldPassportNum"), oldData.PassportNumber, newData.PassportNumber);
                Check(Res("HistFieldPassportAuthority"), oldData.PassportAuthority, newData.PassportAuthority);
                Check(Res("HistFieldPassportExp"), oldData.PassportExpiry, newData.PassportExpiry);
                Check(Res("HistFieldPassportCity"), oldData.PassportCity, newData.PassportCity);
                Check(Res("HistFieldPassportCountry"), oldData.PassportCountry, newData.PassportCountry);
                Check(Res("HistFieldCitizenship"), oldData.Citizenship, newData.Citizenship);
                Check(Res("HistFieldIssuingCountry"), oldData.IssuingCountry, newData.IssuingCountry);
                Check(Res("HistFieldVisaNum"), oldData.VisaNumber, newData.VisaNumber);
                Check(Res("HistFieldVisaAuthority"), oldData.VisaAuthority, newData.VisaAuthority);
                Check(Res("HistFieldVisaType"), oldData.VisaType, newData.VisaType);
                Check(Res("HistFieldVisaStartDate"), oldData.VisaStartDate, newData.VisaStartDate);
                Check(Res("HistFieldVisaExp"), oldData.VisaExpiry, newData.VisaExpiry);
                Check(Res("HistFieldInsNum"), oldData.InsuranceNumber, newData.InsuranceNumber);
                Check(Res("HistFieldInsCompany"), oldData.InsuranceCompanyShort, newData.InsuranceCompanyShort);
                Check(Res("HistFieldInsCompanyFull"), oldData.InsuranceCompanyFull, newData.InsuranceCompanyFull);
                Check(Res("HistFieldInsExp"), oldData.InsuranceExpiry, newData.InsuranceExpiry);
                Check(Res("HistFieldPhone"), oldData.Phone, newData.Phone);
                Check(Res("HistFieldEmail"), oldData.Email, newData.Email);
                Check(Res("HistFieldProfileNote"), oldData.ProfileNote, newData.ProfileNote);
                Check(Res("HistFieldStatus"), oldData.Status, newData.Status);
                Check(Res("HistFieldPosition"), oldData.PositionTag, newData.PositionTag);
                Check(Res("HistFieldPosNumber"), oldData.PositionNumber, newData.PositionNumber);
                Check(Res("HistFieldWorkAddr"), oldData.WorkAddressTag, newData.WorkAddressTag);
                Check(Res("HistFieldWorkPermitName"), oldData.WorkPermitName, newData.WorkPermitName);
                Check(Res("HistFieldSignDate"), oldData.ContractSignDate, newData.ContractSignDate);
                Check(Res("HistFieldContractType"), oldData.ContractType, newData.ContractType);
                Check(Res("HistFieldSalary"), oldData.MonthlySalaryBrutto.ToString(), newData.MonthlySalaryBrutto.ToString());
                Check(Res("HistFieldHourly"), oldData.HourlySalary.ToString(), newData.HourlySalary.ToString());
                Check(Res("HistFieldDepartment"), oldData.Department, newData.Department);
                Check(Res("HistFieldStartDate"), oldData.StartDate, newData.StartDate);

                foreach (var (field, oldVal, newVal) in changes)
                {
                    var evtType = field == Res("HistFieldStatus") ? "StatusChanged" : "ProfileChanged";
                    var employeeId = newData.UniqueId ?? string.Empty;
                    await AddHistoryEntry(employeeFolder, employeeId, new EmployeeHistoryEntry
                    {
                        EventType = evtType,
                        Action = Res("HistoryActionProfileChange"),
                        Field = field,
                        OldValue = oldVal,
                        NewValue = newVal,
                        Description = $"{field}: {oldVal} → {newVal}"
                    });
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.RecordChanges", ex);
            }
        }

        private static string FormatDocumentProfile(EmployeeData data)
        {
            var key = string.IsNullOrWhiteSpace(data.DocumentProfileType)
                ? DeriveDocumentProfileKey(data)
                : data.DocumentProfileType;

            return GetDocumentProfileDisplayName(key);
        }

        public static string GetDocumentProfileDisplayName(string key)
        {
            var resourceKey = key switch
            {
                "passport_only" => "DocProfilePassportOnly",
                "passport_page2" => "DocProfilePassportPage2",
                "passport_insurance" => "DocProfilePassportInsurance",
                "passport_page2_insurance" => "DocProfilePassportPage2Insurance",
                "eu_id_card_insurance" => "DocProfileEuIdCardInsurance",
                "eu_id_card_page2_insurance" => "DocProfileEuIdCardPage2Insurance",
                "passport_visa_insurance" => "DocProfilePassportVisaInsurance",
                "passport_visa_id_card_insurance" => "DocProfilePassportVisaIdCardInsurance",
                "passport_visa_work_permit_insurance" => "DocProfilePassportVisaWorkPermitInsurance",
                _ => null
            };

            if (resourceKey == null)
                return key;

            var text = Res(resourceKey);
            return string.IsNullOrWhiteSpace(text) || text == resourceKey ? key : text;
        }

        private static string DeriveDocumentProfileKey(EmployeeData data)
        {
            if (string.Equals(data.EmployeeType, "work_permit", StringComparison.OrdinalIgnoreCase))
                return "passport_visa_work_permit_insurance";
            if (string.Equals(data.EmployeeType, "passport_only", StringComparison.OrdinalIgnoreCase))
                return !string.IsNullOrWhiteSpace(data.Files?.PassportPage2) ? "passport_page2" : "passport_only";
            if (string.Equals(data.EmployeeType, "eu_citizen", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(data.EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase))
                    return !string.IsNullOrWhiteSpace(data.Files?.PassportPage2)
                        ? "eu_id_card_page2_insurance"
                        : "eu_id_card_insurance";
                if (!string.IsNullOrWhiteSpace(data.Files?.PassportPage2))
                    return "passport_page2_insurance";
                return "passport_insurance";
            }

            return string.Equals(data.VisaDocType, "id_card", StringComparison.OrdinalIgnoreCase)
                ? "passport_visa_id_card_insurance"
                : "passport_visa_insurance";
        }

        private async Task AddHistoryEntryToJsonAsync(string employeeFolder, EmployeeHistoryEntry entry)
        {
            var historyFile = Path.Combine(employeeFolder, "history.json");
            var entries = LoadHistoryEntries(historyFile);

            entries.Add(entry);
            WriteJsonAtomic(historyFile, entries);
            await Task.CompletedTask;
        }

        private IEnumerable<(string EmployeeFolder, string FirmName)> EnumerateEmployeeFolders()
        {
            var companies = _companyService?.Companies;
            if (companies != null)
            {
                foreach (var company in companies)
                {
                    var employeesFolder = _folderService.GetEmployeesFolder(company.Name);
                    if (string.IsNullOrWhiteSpace(employeesFolder) || !Directory.Exists(employeesFolder))
                        continue;

                    foreach (var folder in Directory.GetDirectories(employeesFolder))
                        yield return (folder, company.Name);
                }
            }

            var archiveFolder = _folderService.GetArchiveFolder();
            if (string.IsNullOrWhiteSpace(archiveFolder) || !Directory.Exists(archiveFolder))
                yield break;

            foreach (var folder in Directory.GetDirectories(archiveFolder))
            {
                var jsonPath = Path.Combine(folder, "employee.json");
                var data = File.Exists(jsonPath) ? ReadJson<EmployeeData>(jsonPath) : null;
                var firmName = data?.ArchivedFromFirm;
                yield return (folder, string.IsNullOrWhiteSpace(firmName) ? "archive" : firmName);
            }
        }

        /// <summary>
        /// Resolves the firm an employee currently belongs to: the archived-from firm for
        /// archived employees, otherwise the firm whose employees folder contains their folder.
        /// Used by the details card to tell an ongoing stint (no end date) from a finished one.
        /// </summary>
        public string GetCurrentFirmName(string employeeFolder) => ResolveFirmNameForHistory(employeeFolder);

        private string ResolveFirmNameForHistory(string employeeFolder)
        {
            var jsonPath = Path.Combine(employeeFolder, "employee.json");
            var data = File.Exists(jsonPath) ? ReadJson<EmployeeData>(jsonPath) : null;
            if (data?.IsArchived == true && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm))
                return data.ArchivedFromFirm;

            var companies = _companyService?.Companies;
            if (companies == null)
                return string.Empty;

            foreach (var company in companies)
            {
                var employeesFolder = _folderService.GetEmployeesFolder(company.Name);
                if (!string.IsNullOrWhiteSpace(employeesFolder)
                    && employeeFolder.StartsWith(employeesFolder, StringComparison.OrdinalIgnoreCase))
                {
                    return company.Name;
                }
            }

            return string.Empty;
        }

        private static List<EmployeeHistoryEntry> LoadHistoryEntries(string path)
        {
            if (!File.Exists(path))
                return new();

            try
            {
                var raw = SafeFileService.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    LoggingService.LogWarning("EmployeeService.LoadHistoryEntries",
                        $"history.json is empty and will be treated as an empty history: {path}");
                    return new();
                }

                return SafeFileService.ReadJsonOrDefault(path, new List<EmployeeHistoryEntry>(), _jsonOptions, Encoding.UTF8);
            }
            catch (JsonException ex)
            {
                LoggingService.LogWarning("EmployeeService.LoadHistoryEntries",
                    $"history.json is invalid and will be treated as an empty history: {path}. {ex.Message}");
                return new();
            }
        }

        // ============ HELPERS ============

        private static string ResolvePhotoPath(string employeeFolder, EmployeeData data)
        {
            if (!string.IsNullOrEmpty(data.Files.Photo))
            {
                var fromJson = Path.Combine(employeeFolder, data.Files.Photo);
                if (File.Exists(fromJson)) return fromJson;
            }

            var fallback = Path.Combine(employeeFolder, $"{data.FirstName} {data.LastName} - Photo.jpg");
            if (File.Exists(fallback)) return fallback;

            return string.Empty;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var destFile = Path.Combine(destDir, Path.GetFileName(file));
                SafeFileService.CopyFile(file, destFile);
            }
            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
                CopyDirectory(dir, destSubDir);
            }
        }

        /// <summary>
        /// Cheap archive safety check: every source file must exist in the copy with the same size.
        /// Extra files in the destination are allowed. On mismatch the source folder must stay.
        /// </summary>
        internal static bool ArchiveCopyContainsAllSourceFiles(string sourceDir, string destDir, out string mismatchReason)
        {
            mismatchReason = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
                {
                    mismatchReason = $"source folder is missing: '{sourceDir}'";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
                {
                    mismatchReason = $"archive folder is missing: '{destDir}'";
                    return false;
                }

                var destinationSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var destFile in EnumerateArchiveFiles(destDir))
                    destinationSizes[destFile.RelativePath] = destFile.Size;

                foreach (var sourceFile in EnumerateArchiveFiles(sourceDir))
                {
                    if (!destinationSizes.TryGetValue(sourceFile.RelativePath, out var destSize))
                    {
                        mismatchReason = $"missing in archive: '{sourceFile.RelativePath}' ({sourceFile.Size} bytes)";
                        return false;
                    }

                    if (destSize != sourceFile.Size)
                    {
                        mismatchReason =
                            $"size mismatch for '{sourceFile.RelativePath}': source {sourceFile.Size} bytes, archive {destSize} bytes";
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                mismatchReason = ex.Message;
                return false;
            }
        }

        private static IEnumerable<(string RelativePath, long Size)> EnumerateArchiveFiles(string root)
        {
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith("..", StringComparison.Ordinal))
                    continue;

                yield return (relative, new FileInfo(file).Length);
            }
        }

        private static void TryDeleteDirectory(string dir)
        {
            if (!Directory.Exists(dir)) return;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(300);

            if (TryBulkDelete(dir)) return;

            TryDeleteFilesIndividually(dir);
            TryRemoveEmptyRoot(dir);

            if (Directory.Exists(dir))
            {
                var message = IsDirectoryEmpty(dir)
                    ? $"Empty folder cleanup deferred: {dir}"
                    : $"Directory cleanup incomplete: {dir}";
                LoggingService.LogWarning("TryDeleteDirectory", message);
            }
        }

        private static async Task TryDeleteDirectoryAsync(string dir)
        {
            if (!Directory.Exists(dir)) return;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(300);

            if (await TryBulkDeleteAsync(dir)) return;

            await TryDeleteFilesIndividuallyAsync(dir, logWarnings: false);
            await TryRemoveEmptyRootAsync(dir, logWarnings: false);

            if (Directory.Exists(dir))
            {
                var message = IsDirectoryEmpty(dir)
                    ? $"Empty folder cleanup deferred: {dir}"
                    : $"Directory cleanup incomplete: {dir}";
                LoggingService.LogWarning("TryDeleteDirectory", message);
            }
        }

        private static bool TryBulkDelete(string dir)
        {
            Exception? lastError = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return true;
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                    Directory.Delete(dir, true);
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Thread.Sleep(500 * (attempt + 1));
                }
            }

            if (Directory.Exists(dir) && lastError != null)
                LoggingService.LogInfo("EmployeeService.TryBulkDelete", $"Bulk delete fallback needed for '{dir}': {lastError.Message}");

            return false;
        }

        private static async Task<bool> TryBulkDeleteAsync(string dir)
        {
            Exception? lastError = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return true;
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                    Directory.Delete(dir, true);
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    await Task.Delay(500 * (attempt + 1));
                }
            }

            if (Directory.Exists(dir) && lastError != null)
                LoggingService.LogWarning("EmployeeService.TryBulkDelete", $"Bulk delete deferred for '{dir}': {lastError.Message}");

            return false;
        }

        private static void TryDeleteFilesIndividually(string dir)
        {
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        SafeFileService.DeleteFile(file);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("TryDeleteDirectory.File", $"Cannot delete {file}: {ex.Message}");
                    }
                }

                Thread.Sleep(200);
                DeleteEmptyDirectories(dir);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.TryDeleteDirectory", ex);
            }
        }

        private static async Task TryDeleteFilesIndividuallyAsync(string dir, bool logWarnings = true)
        {
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        SafeFileService.DeleteFile(file);
                    }
                    catch (Exception ex)
                    {
                        if (logWarnings)
                            LoggingService.LogWarning("TryDeleteDirectory.File", $"Cannot delete {file}: {ex.Message}");
                    }
                }

                await Task.Delay(200);
                DeleteEmptyDirectories(dir, logWarnings);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeService.TryDeleteDirectory", ex);
            }
        }

        private static bool TryRemoveEmptyRoot(string dir)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!Directory.Exists(dir)) return true;
                try
                {
                    if (IsDirectoryEmpty(dir))
                    {
                        Directory.Delete(dir, false);
                        return !Directory.Exists(dir);
                    }
                    return false;
                }
                catch (Exception ex)
                {
                    if (i == 2)
                        LoggingService.LogWarning("EmployeeService.TryRemoveEmptyRoot", $"Cannot remove empty root '{dir}': {ex.Message}");
                }
                Thread.Sleep(400);
            }
            return !Directory.Exists(dir);
        }

        private static async Task<bool> TryRemoveEmptyRootAsync(string dir, bool logWarnings = true)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!Directory.Exists(dir)) return true;
                try
                {
                    if (IsDirectoryEmpty(dir))
                    {
                        Directory.Delete(dir, false);
                        return !Directory.Exists(dir);
                    }
                    return false;
                }
                catch (Exception ex)
                {
                    if (logWarnings && i == 2)
                        LoggingService.LogWarning("EmployeeService.TryRemoveEmptyRoot", $"Cannot remove empty root '{dir}': {ex.Message}");
                }
                await Task.Delay(400);
            }
            return !Directory.Exists(dir);
        }

        private static void DeleteEmptyDirectories(string dir, bool logWarnings = true)
        {
            if (!Directory.Exists(dir)) return;

            foreach (var subDir in Directory.GetDirectories(dir))
                DeleteEmptyDirectories(subDir, logWarnings);

            try
            {
                if (Directory.Exists(dir)
                    && Directory.GetFiles(dir).Length == 0
                    && Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch (Exception ex)
            {
                if (logWarnings)
                    LoggingService.LogWarning("TryDeleteDirectory.EmptyDir", $"Cannot delete {dir}: {ex.Message}");
            }
        }

        private static bool IsDirectoryEmpty(string dir)
        {
            try
            {
                return Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any();
            }
            catch
            {
                return false;
            }
        }

        public static bool TryCleanupDeferredDirectory(string dir)
        {
            if (!Directory.Exists(dir)) return true;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(300);

            TryDeleteFilesIndividually(dir);
            DeleteEmptyDirectories(dir);

            if (TryRemoveEmptyRoot(dir)) return true;

            if (TryBulkDelete(dir)) return true;

            return TryForceDeleteViaCmd(dir);
        }

        public static async Task<bool> TryCleanupDeferredDirectoryAsync(string dir)
        {
            if (!Directory.Exists(dir)) return true;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(300);

            await TryDeleteFilesIndividuallyAsync(dir, logWarnings: false);
            DeleteEmptyDirectories(dir, logWarnings: false);

            if (await TryRemoveEmptyRootAsync(dir, logWarnings: false)) return true;

            if (await TryBulkDeleteAsync(dir)) return true;

            return TryForceDeleteViaCmd(dir);
        }

        private static void ScheduleDeferredCleanupRetry(string directory, string context)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(15000);
                    if (await TryCleanupDeferredDirectoryAsync(directory))
                        await PendingCleanupService.RemoveAsync(directory);
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning(context, $"Deferred cleanup retry failed: {ex.Message}");
                }
            });
        }

        private static bool TryForceDeleteViaCmd(string dir)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c rd /s /q \"{dir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true
                };

                var process = Process.Start(psi);
                if (process != null)
                {
                    process.WaitForExit(10000);
                    if (!Directory.Exists(dir))
                    {
                        LoggingService.LogInfo("EmployeeService", $"Force-deleted via cmd: {dir}");
                        return true;
                    }
                    var error = process.StandardError.ReadToEnd();
                    if (!string.IsNullOrEmpty(error))
                        LoggingService.LogWarning("EmployeeService.TryForceDeleteViaCmd", error.Trim());
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.TryForceDeleteViaCmd", ex.Message);
            }

            return false;
        }

        private static bool CleanupArchivedSourceFolder(string dir)
        {
            return TryCleanupDeferredDirectory(dir);
        }

        private static Task<bool> CleanupArchivedSourceFolderAsync(string dir)
        {
            return TryCleanupDeferredDirectoryAsync(dir);
        }

        private static string? FindEmployeeFolderByUniqueId(string employeesFolder, string? uniqueId)
        {
            if (string.IsNullOrWhiteSpace(employeesFolder) || string.IsNullOrWhiteSpace(uniqueId) || !Directory.Exists(employeesFolder))
                return null;

            try
            {
                foreach (var folder in Directory.GetDirectories(employeesFolder))
                {
                    var folderUniqueId = ReadEmployeeUniqueId(folder);
                    if (string.Equals(folderUniqueId, uniqueId, StringComparison.OrdinalIgnoreCase))
                        return folder;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.FindEmployeeFolderByUniqueId", ex.Message);
            }

            return null;
        }

        private static string ResolveArchiveDestinationFolder(string archiveFolder, string folderName, string? uniqueId)
        {
            if (string.IsNullOrWhiteSpace(archiveFolder) || string.IsNullOrWhiteSpace(folderName))
                return string.Empty;

            for (var i = 0; i < 100; i++)
            {
                var candidateName = i == 0 ? folderName : $"{folderName}.{i}";
                var candidatePath = Path.Combine(archiveFolder, candidateName);
                if (!Directory.Exists(candidatePath))
                    return candidatePath;

                var existingUniqueId = ReadEmployeeUniqueId(candidatePath);
                if (!string.IsNullOrWhiteSpace(uniqueId)
                    && string.Equals(existingUniqueId, uniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }
            }

            return string.Empty;
        }

        private static string ResolveAvailableFolder(string parentFolder, string baseFolderName)
        {
            if (string.IsNullOrWhiteSpace(parentFolder) || string.IsNullOrWhiteSpace(baseFolderName))
                return string.Empty;

            for (var i = 0; i < 100; i++)
            {
                var candidateName = i == 0 ? baseFolderName : $"{baseFolderName}.{i}";
                var candidatePath = Path.Combine(parentFolder, candidateName);
                if (!Directory.Exists(candidatePath))
                    return candidatePath;
            }

            return string.Empty;
        }

        private static string? ReadEmployeeUniqueId(string folderPath)
        {
            try
            {
                var jsonPath = Path.Combine(folderPath, "employee.json");
                if (!File.Exists(jsonPath))
                    return null;

                return ReadJson<EmployeeData>(jsonPath)?.UniqueId;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeService.ReadEmployeeUniqueId", ex.Message);
                return null;
            }
        }

        private static string NormalizeFolderName(string name)
        {
            return FolderService.NormalizeFolderName(name);
        }
    }
}
