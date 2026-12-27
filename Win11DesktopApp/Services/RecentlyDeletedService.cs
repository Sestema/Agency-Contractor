using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    public sealed class RecentlyDeletedService
    {
        private const string EmployeesFolderName = "Employees";
        private const string ManifestFileName = "manifest.json";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly FolderService _folderService;
        private readonly EmployeeService _employeeService;
        private readonly CurrentProfileService _currentProfileService;
        private readonly FinanceService? _financeService;
        private readonly ActivityLogService? _activityLogService;
        private readonly LocalDbService? _localDbService;
        private readonly IEmployeeHistoryStorage? _employeeHistoryStorage;
        private readonly EmployeeIndexDbService? _employeeIndexDbService;
        private readonly CompanyService? _companyService;
        private readonly object _manifestLock = new();

        public RecentlyDeletedService(
            FolderService folderService,
            EmployeeService employeeService,
            CurrentProfileService? currentProfileService = null,
            FinanceService? financeService = null,
            ActivityLogService? activityLogService = null,
            LocalDbService? localDbService = null,
            EmployeeIndexDbService? employeeIndexDbService = null,
            AppDataStorageFactory? storageFactory = null,
            CompanyService? companyService = null)
        {
            _folderService = folderService;
            _employeeService = employeeService;
            _currentProfileService = currentProfileService ?? throw new InvalidOperationException("CurrentProfileService is not initialized.");
            _financeService = financeService;
            _activityLogService = activityLogService;
            _localDbService = localDbService;
            _employeeHistoryStorage = storageFactory?.CreateEmployeeHistoryStorage()
                ?? (_localDbService == null ? null : new SqliteEmployeeHistoryStorage(_localDbService));
            _employeeIndexDbService = employeeIndexDbService;
            _companyService = companyService;
        }

        public void EnsureStorage()
        {
            var root = _folderService.RootPath;
            if (string.IsNullOrWhiteSpace(root) || IsForReading)
                return;

            _folderService.EnsureRecentlyDeletedFolder();
            Directory.CreateDirectory(GetEmployeesFolderPath());

            var manifestPath = GetManifestPath();
            if (!File.Exists(manifestPath))
                SafeFileService.WriteJsonAtomic(manifestPath, new List<RecentlyDeletedItem>(), JsonOptions, Encoding.UTF8);
        }

        /// <summary>A person on the server without the right to delete: at most the list is visible, and it stays as it is.</summary>
        private static bool IsForReading => ServerWorkspace.Current?.Person is { } person && !person.Can("people.see delete");

        public List<RecentlyDeletedItem> GetAllItems()
        {
            EnsureStorage();

            // Whoever has no files here is only not shown: they may still be on the way from another PC. The list is
            // tidied when the time of the person is over.
            return LoadManifest()
                .Where(item => !string.IsNullOrWhiteSpace(item.Id)
                    && Directory.Exists(item.DeletedEmployeeFolder) && !IsDirectoryEffectivelyEmpty(item.DeletedEmployeeFolder))
                .OrderByDescending(item => item.DeletedAtUtc)
                .ToList();
        }

        /// <summary>
        /// Manifest-based hide index for Finance. Uses raw manifest (not pruned UI list)
        /// so salary rows stay hidden even if the recycle folder is briefly unavailable.
        /// </summary>
        public RecentlyDeletedFinanceHideIndex BuildFinanceHideIndex()
        {
            try
            {
                EnsureStorage();
                return RecentlyDeletedFinanceHideIndex.FromItems(LoadManifest());
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("RecentlyDeletedService.BuildFinanceHideIndex", ex.Message);
                return RecentlyDeletedFinanceHideIndex.Empty;
            }
        }

        private static bool IsDirectoryEffectivelyEmpty(string path)
        {
            try
            {
                return Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any();
            }
            catch
            {
                return false;
            }
        }

        public RecentlyDeletedItem? FindItem(string? employeeFolder, string? firmName, string? fullName)
        {
            var manifest = GetAllItems();

            if (!string.IsNullOrWhiteSpace(employeeFolder))
            {
                var byFolder = manifest.FirstOrDefault(item =>
                    string.Equals(item.OriginalEmployeeFolder, employeeFolder, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.DeletedEmployeeFolder, employeeFolder, StringComparison.OrdinalIgnoreCase));
                if (byFolder != null)
                    return byFolder;
            }

            if (string.IsNullOrWhiteSpace(fullName))
                return null;

            return manifest.FirstOrDefault(item =>
                string.Equals(item.FullName, fullName, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(firmName) ||
                 string.Equals(item.FirmName, firmName, StringComparison.OrdinalIgnoreCase)));
        }

        public RecentlyDeletedOperationResult MoveEmployeeToRecentlyDeleted(EmployeeSummary employee)
        {
            try
            {
                if (employee == null || string.IsNullOrWhiteSpace(employee.EmployeeFolder))
                    return Fail("Employee folder is missing.");

                if (!Directory.Exists(employee.EmployeeFolder))
                    return Fail("Employee folder was not found.");

                EnsureStorage();

                var data = _employeeService.LoadEmployeeData(employee.EmployeeFolder);
                if (data == null)
                    return Fail("Employee profile could not be loaded.");

                var deletedFolder = BuildDeletedFolderPath(data, employee.EmployeeFolder);
                MoveDirectory(employee.EmployeeFolder, deletedFolder);
                _employeeIndexDbService?.DeleteEmployeeIndex(data.UniqueId ?? string.Empty);

                var item = new RecentlyDeletedItem
                {
                    UniqueId = data.UniqueId ?? string.Empty,
                    FullName = string.IsNullOrWhiteSpace(employee.FullName)
                        ? $"{data.FirstName} {data.LastName}".Trim()
                        : employee.FullName,
                    FirmName = employee.FirmName ?? string.Empty,
                    PositionTitle = employee.PositionTitle ?? string.Empty,
                    StartDate = data.StartDate ?? string.Empty,
                    OriginalEmployeeFolder = employee.EmployeeFolder,
                    DeletedEmployeeFolder = deletedFolder,
                    PhotoPath = ResolvePhotoPath(deletedFolder, data),
                    HasPhoto = !string.IsNullOrWhiteSpace(ResolvePhotoPath(deletedFolder, data)),
                    DeletedBy = GetCurrentActorName(),
                    DeletedAtUtc = DateTime.UtcNow,
                    PurgeAfterUtc = DateTime.UtcNow.AddDays(30)
                };

                ChangeManifest(manifest =>
                {
                    manifest.RemoveAll(existing =>
                        string.Equals(existing.OriginalEmployeeFolder, item.OriginalEmployeeFolder, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(existing.DeletedEmployeeFolder, item.DeletedEmployeeFolder, StringComparison.OrdinalIgnoreCase));
                    manifest.Add(item);
                });

                return new RecentlyDeletedOperationResult
                {
                    Success = true,
                    Item = item
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("RecentlyDeletedService.MoveEmployeeToRecentlyDeleted", ex);
                return Fail(ex.Message);
            }
        }

        public RecentlyDeletedOperationResult RestoreEmployee(string itemId)
        {
            try
            {
                var manifest = LoadManifest();
                var item = manifest.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                if (item == null)
                    return Fail("Item was not found.");

                if (!Directory.Exists(item.DeletedEmployeeFolder))
                    return Fail("Deleted employee folder was not found.");

                var restorePath = ResolveRestorePath(item);
                if (string.IsNullOrWhiteSpace(restorePath))
                    return Fail("Restore destination could not be resolved.");

                var parent = Path.GetDirectoryName(restorePath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);

                MoveDirectory(item.DeletedEmployeeFolder, restorePath);
                _employeeService.SyncEmployeeIndexForFolder(restorePath, item.FirmName);

                // Remap finance paths that still point at the pre-delete / recycle folders.
                var financeFailedSteps = _financeService?.RemapEmployeeFolderReferences(
                    item.UniqueId,
                    item.OriginalEmployeeFolder,
                    item.DeletedEmployeeFolder,
                    restorePath) ?? 0;

                RemoveFromManifest(item);

                item.OriginalEmployeeFolder = restorePath;
                item.PhotoPath = string.Empty;
                item.HasPhoto = false;

                return new RecentlyDeletedOperationResult
                {
                    Success = true,
                    Item = item,
                    FinanceRemapPartial = financeFailedSteps > 0
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("RecentlyDeletedService.RestoreEmployee", ex);
                return Fail(ex.Message);
            }
        }

        public async Task<RecentlyDeletedOperationResult> ArchiveEmployeeAsync(string itemId, string endDate)
        {
            try
            {
                var manifest = LoadManifest();
                var item = manifest.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                if (item == null)
                    return Fail("Item was not found.");

                if (!Directory.Exists(item.DeletedEmployeeFolder))
                    return Fail("Deleted employee folder was not found.");

                var result = await _employeeService.ArchiveEmployeeFromPathAsync(item.DeletedEmployeeFolder, item.FirmName, endDate);
                if (!result.Success)
                    return Fail("Archive operation failed.");

                RemoveFromManifest(item);

                item.PhotoPath = string.Empty;
                item.HasPhoto = false;

                return new RecentlyDeletedOperationResult
                {
                    Success = true,
                    Item = item
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("RecentlyDeletedService.ArchiveEmployeeAsync", ex);
                return Fail(ex.Message);
            }
        }

        public RecentlyDeletedOperationResult DeletePermanently(string itemId)
        {
            try
            {
                var manifest = LoadManifest();
                var item = manifest.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                if (item == null)
                    return Fail("Item was not found.");

                RemoveReferences(item);
                if (!DeleteDirectoryRobust(item.DeletedEmployeeFolder))
                {
                    // It stays in the list with no days left, so the next start of the program finishes it.
                    ChangeManifest(list =>
                    {
                        foreach (var same in list.Where(x => x.Id == item.Id))
                            same.PurgeAfterUtc = DateTime.UtcNow;
                    });
                    return Fail(Res("RecentlyDeletedFilesInUse"));
                }

                RemoveFromManifest(item);

                return new RecentlyDeletedOperationResult
                {
                    Success = true,
                    Item = item
                };
            }
            catch (Exception ex)
            {
                LoggingService.LogError("RecentlyDeletedService.DeletePermanently", ex);
                return Fail(ex.Message);
            }
        }

        public int PurgeExpired()
        {
            try
            {
                // The server does it itself every night.
                if (ServerWorkspace.IsActive)
                    return 0;

                FindLostPeople();

                var now = DateTime.UtcNow;
                var expired = LoadManifest().Where(item => item.PurgeAfterUtc <= now).ToList();
                if (expired.Count == 0)
                    return 0;

                var working = FindWorkingPeople();
                var removed = 0;
                foreach (var item in expired)
                {
                    if (Directory.Exists(item.DeletedEmployeeFolder))
                    {
                        // Somebody who is back in a firm or in the archive keeps the salaries; only the old files go.
                        if (!working.Contains(item.UniqueId))
                            RemoveReferences(item);
                        if (!DeleteDirectoryRobust(item.DeletedEmployeeFolder))
                            continue; // at the next start again
                    }

                    RemoveFromManifest(item);
                    removed++;
                }

                return removed;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("RecentlyDeletedService.PurgeExpired", ex);
                return 0;
            }
        }

        private void RemoveReferences(RecentlyDeletedItem item)
        {
            _financeService?.RemoveEmployeeReferences(item.OriginalEmployeeFolder, item.DeletedEmployeeFolder, item.UniqueId);
            _activityLogService?.RemoveEmployeeEntries(item.OriginalEmployeeFolder, item.DeletedEmployeeFolder, item.FullName, item.FirmName);
            _employeeHistoryStorage?.DeleteEmployeeHistory(item.UniqueId);
            _employeeIndexDbService?.DeleteEmployeeIndex(item.UniqueId);
        }

        /// <summary>
        /// Earlier versions lost people from the list when it was opened on another PC, and their files stayed for ever.
        /// Such a person comes back into the list with 30 new days.
        /// </summary>
        private void FindLostPeople()
        {
            var home = GetEmployeesFolderPath();
            if (string.IsNullOrWhiteSpace(home) || !Directory.Exists(home) || !IsManifestReadable())
                return;

            var known = LoadManifest().Select(item => Path.GetFileName(item.DeletedEmployeeFolder)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lost = Directory.GetDirectories(home).Where(folder => !known.Contains(Path.GetFileName(folder))).ToList();
            if (lost.Count == 0)
                return;

            var working = FindWorkingPeople();
            var log = _activityLogService?.GetAll() ?? [];
            var found = new List<RecentlyDeletedItem>();
            foreach (var folder in lost)
            {
                var data = File.Exists(Path.Combine(folder, "employee.json")) ? _employeeService.LoadEmployeeData(folder) : null;
                // The finances hide everybody who is in the list, so nobody who works may get there.
                if (data == null || string.IsNullOrWhiteSpace(data.UniqueId) || working.Contains(data.UniqueId))
                    continue;

                var deleted = log.LastOrDefault(entry => entry.ActionType == "EmployeeMovedToRecentlyDeleted"
                    && string.Equals(Path.GetFileName(entry.EmployeeFolder?.TrimEnd('\\', '/')), Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase));
                var photo = ResolvePhotoPath(folder, data);
                found.Add(new RecentlyDeletedItem
                {
                    UniqueId = data.UniqueId,
                    FullName = $"{data.FirstName} {data.LastName}".Trim(),
                    FirmName = !string.IsNullOrWhiteSpace(deleted?.FirmName) ? deleted.FirmName : data.ArchivedFromFirm ?? string.Empty,
                    PositionTitle = data.PositionTag ?? string.Empty,
                    StartDate = data.StartDate ?? string.Empty,
                    DeletedEmployeeFolder = folder,
                    PhotoPath = photo,
                    HasPhoto = !string.IsNullOrWhiteSpace(photo),
                    DeletedBy = deleted?.ActorName ?? string.Empty,
                    DeletedAtUtc = DateTime.TryParse(deleted?.Timestamp, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeLocal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) ? at : DateTime.UtcNow
                });
            }

            if (found.Count > 0)
                ChangeManifest(manifest => manifest.AddRange(found.Where(item =>
                    !manifest.Any(other => string.Equals(other.DeletedEmployeeFolder, item.DeletedEmployeeFolder, StringComparison.OrdinalIgnoreCase)))));
        }

        /// <summary>The numbers of all people in the firms and in the archive, read from the folders themselves.</summary>
        private HashSet<string> FindWorkingPeople()
        {
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var top in Directory.GetDirectories(_folderService.RootPath))
            {
                var name = Path.GetFileName(top);
                if (FolderNames.AllRecentlyDeletedFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                var homes = FolderNames.AllArchiveFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                    ? [top]
                    : FolderNames.AllEmployeesFolderNames.Select(sub => Path.Combine(top, sub)).Where(Directory.Exists);
                foreach (var folder in homes.SelectMany(home => Directory.GetDirectories(home)))
                    if (File.Exists(Path.Combine(folder, "employee.json")) && _employeeService.LoadEmployeeData(folder)?.UniqueId is { Length: > 0 } id)
                        people.Add(id);
            }
            return people;
        }

        private string GetRootFolderPath()
        {
            return _folderService.GetRecentlyDeletedFolder();
        }

        private string GetEmployeesFolderPath()
        {
            var root = GetRootFolderPath();
            return string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, EmployeesFolderName);
        }

        private string GetManifestPath()
        {
            var root = GetRootFolderPath();
            return string.IsNullOrWhiteSpace(root) ? string.Empty : Path.Combine(root, ManifestFileName);
        }

        private List<RecentlyDeletedItem> LoadManifest()
        {
            var manifestPath = GetManifestPath();
            if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
                return new List<RecentlyDeletedItem>();

            var items = SafeFileService.ReadJsonOrDefault(manifestPath, new List<RecentlyDeletedItem>(), JsonOptions, Encoding.UTF8);
            foreach (var item in items)
            {
                item.OriginalEmployeeFolder = _folderService.OwnPath(item.OriginalEmployeeFolder);
                item.DeletedEmployeeFolder = HereByName(item.DeletedEmployeeFolder);
                if (!string.IsNullOrWhiteSpace(item.PhotoPath))
                    item.PhotoPath = Path.Combine(item.DeletedEmployeeFolder, Path.GetFileName(item.PhotoPath));
                FollowFirmRename(item);
            }
            return items;
        }

        /// <summary>
        /// The list keeps the whole path of the PC that deleted the person. On another PC, for another Windows user or
        /// in a copy of the workspace it leads elsewhere, but the folder with this name is always here.
        /// </summary>
        private string HereByName(string? folder)
        {
            var name = Path.GetFileName((folder ?? string.Empty).TrimEnd('\\', '/'));
            return string.IsNullOrWhiteSpace(name) || name is "." or ".." ? string.Empty : Path.Combine(GetEmployeesFolderPath(), name);
        }

        /// <summary>A list that is broken or not here yet must not be taken for an empty one.</summary>
        private bool IsManifestReadable()
        {
            try
            {
                return JsonSerializer.Deserialize<List<RecentlyDeletedItem>>(SafeFileService.ReadAllText(GetManifestPath(), Encoding.UTF8), JsonOptions) != null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                LoggingService.LogWarning("RecentlyDeletedService.IsManifestReadable", ex.Message);
                return false;
            }
        }

        /// <summary>Always on the newest list: deleting takes a while, and somebody else may have been added meanwhile.</summary>
        private void ChangeManifest(Action<List<RecentlyDeletedItem>> change)
        {
            lock (_manifestLock)
            {
                var manifest = LoadManifest();
                change(manifest);
                SaveManifest(manifest);
            }
        }

        private void RemoveFromManifest(RecentlyDeletedItem item) => ChangeManifest(manifest => manifest.RemoveAll(other => other.Id == item.Id));

        /// <summary>The firm may have been renamed after the deletion: restoring must not bring back its old folder.</summary>
        private void FollowFirmRename(RecentlyDeletedItem item)
        {
            var currentName = _companyService?.ResolveCurrentName(item.FirmName) ?? item.FirmName;
            if (string.Equals(currentName, item.FirmName, StringComparison.OrdinalIgnoreCase))
                return;

            var oldFolder = _folderService.GetCompanyFolder(item.FirmName) + Path.DirectorySeparatorChar;
            if (item.OriginalEmployeeFolder?.StartsWith(oldFolder, StringComparison.OrdinalIgnoreCase) == true)
                item.OriginalEmployeeFolder = Path.Combine(_folderService.GetCompanyFolder(currentName), item.OriginalEmployeeFolder[oldFolder.Length..]);
            item.FirmName = currentName;
        }

        private void SaveManifest(List<RecentlyDeletedItem> items)
        {
            var manifestPath = GetManifestPath();
            if (string.IsNullOrWhiteSpace(manifestPath))
                return;

            SafeFileService.WriteJsonAtomic(manifestPath, items, JsonOptions, Encoding.UTF8);
        }

        private static readonly Regex ExistingUniqueSuffix = new(@"__[0-9a-fA-F]{6,}(_\d+)?$", RegexOptions.Compiled);

        private string BuildDeletedFolderPath(EmployeeData data, string originalEmployeeFolder)
        {
            var deletedRoot = GetEmployeesFolderPath();
            var baseFolderName = Path.GetFileName(originalEmployeeFolder);
            if (string.IsNullOrWhiteSpace(baseFolderName))
                baseFolderName = FolderService.NormalizeFolderName($"{data.FirstName}_{data.LastName}");

            baseFolderName = ExistingUniqueSuffix.Replace(baseFolderName, string.Empty);

            var uniqueTail = string.IsNullOrWhiteSpace(data.UniqueId)
                ? Guid.NewGuid().ToString("N")[..8]
                : data.UniqueId[..Math.Min(8, data.UniqueId.Length)];
            var preferredName = $"{baseFolderName}__{uniqueTail}";

            var target = Path.Combine(deletedRoot, preferredName);
            var suffix = 1;
            while (Directory.Exists(target))
            {
                target = Path.Combine(deletedRoot, $"{preferredName}_{suffix}");
                suffix++;
            }

            return target;
        }

        private string ResolveRestorePath(RecentlyDeletedItem item)
        {
            var preferred = item.OriginalEmployeeFolder;
            var isHere = !string.IsNullOrWhiteSpace(preferred)
                && preferred.StartsWith(_folderService.RootPath.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (isHere && !Directory.Exists(preferred))
                return preferred;

            if (string.IsNullOrWhiteSpace(item.FirmName))
                return string.Empty;

            var firmFolder = _folderService.GetEmployeesFolder(item.FirmName);
            if (string.IsNullOrWhiteSpace(firmFolder))
                return string.Empty;

            var baseName = Path.GetFileName(item.OriginalEmployeeFolder);
            if (string.IsNullOrWhiteSpace(baseName))
                baseName = ExistingUniqueSuffix.Replace(Path.GetFileName(item.DeletedEmployeeFolder), string.Empty);
            if (string.IsNullOrWhiteSpace(baseName))
                return string.Empty;

            var candidate = Path.Combine(firmFolder, baseName);
            if (!Directory.Exists(candidate))
                return candidate;

            for (var i = 1; i < 100; i++)
            {
                var suffixed = Path.Combine(firmFolder, $"{baseName}.{i}");
                if (!Directory.Exists(suffixed))
                    return suffixed;
            }

            return string.Empty;
        }

        private static string ResolvePhotoPath(string employeeFolder, EmployeeData data)
        {
            if (!string.IsNullOrWhiteSpace(data.Files.Photo))
            {
                var jsonPath = Path.Combine(employeeFolder, data.Files.Photo);
                if (File.Exists(jsonPath))
                    return jsonPath;
            }

            var fallback = Path.Combine(employeeFolder, $"{data.FirstName} {data.LastName} - Photo.jpg");
            return File.Exists(fallback) ? fallback : string.Empty;
        }

        private static void MoveDirectory(string source, string destination)
        {
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            try
            {
                RetryHelper.Execute(() => Directory.Move(source, destination));
            }
            catch (IOException)
            {
                CopyDirectory(source, destination);
                EmployeeService.TryCleanupDeferredDirectory(source);
            }
            catch (UnauthorizedAccessException)
            {
                CopyDirectory(source, destination);
                EmployeeService.TryCleanupDeferredDirectory(source);
            }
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

        private static bool DeleteDirectoryRobust(string path)
        {
            if (!Directory.Exists(path))
                return true;

            if (EmployeeService.TryCleanupDeferredDirectory(path))
                return true;

            _ = ScheduleCleanupAsync(path);
            return false;
        }

        private static async Task ScheduleCleanupAsync(string path)
        {
            try
            {
                await PendingCleanupService.EnqueueAsync(path, "permanent-delete-deferred");
                await Task.Delay(15_000);
                if (EmployeeService.TryCleanupDeferredDirectory(path))
                    await PendingCleanupService.RemoveAsync(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("RecentlyDeletedService.ScheduleCleanupAsync", ex.Message);
            }
        }

        private string GetCurrentActorName()
        {
            var profile = _currentProfileService.CurrentProfile;
            if (profile == null)
                return string.Empty;

            return $"{profile.FirstName} {profile.LastName}".Trim();
        }

        private static string Res(string key) =>
            System.Windows.Application.Current?.TryFindResource(key) as string ?? key;

        private static RecentlyDeletedOperationResult Fail(string message)
        {
            return new RecentlyDeletedOperationResult
            {
                Success = false,
                Message = message
            };
        }
    }
}
