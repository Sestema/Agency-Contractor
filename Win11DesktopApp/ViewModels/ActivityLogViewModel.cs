using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using ClosedXML.Excel;
using Microsoft.Win32;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public class CategoryItem
    {
        public string Key { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Color { get; set; } = "#1976D2";
        public string Icon { get; set; } = "\uE7C3";
    }

    public class ActivityLogViewModel : ViewModelBase, ICleanable
    {
        private readonly NavigationService _navigationService;
        private readonly ActivityLogService _logService;
        private readonly RecentlyDeletedService _recentlyDeletedService;
        private readonly EmployeeService _employeeService;
        private readonly ProfileAuthService _profileAuthService;
        private readonly EmployeeDetailsViewModelFactory _employeeDetailsViewModelFactory;
        private readonly CurrentProfileService _currentProfileService;
        private List<ActivityLogEntry> _allEntries = new();
        private readonly EmployeeHistoryCleanupService? _historyCleanupService;
        private HashSet<string> _undoableArchiveOperationIds = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _undoableRestoreOperationIds = new(StringComparer.OrdinalIgnoreCase);
        private int _loadVersion;

        private static readonly Dictionary<string, (string colorHex, string icon, string resKey)> CategoryMeta = new()
        {
            ["Employee"]  = ("#43A047", "\uE77B", "ActLogCatEmployee"),
            ["Salary"]    = ("#1976D2", "\uE8CB", "ActLogCatSalary"),
            ["Advance"]   = ("#E65100", "\uE8C7", "ActLogCatAdvance"),
            ["Archive"]   = ("#C62828", "\uE7B8", "ActLogCatArchive"),
            ["Document"]  = ("#7B1FA2", "\uE8A5", "ActLogCatDocument"),
            ["Export"]    = ("#00838F", "\uE8A1", "ActLogCatExport"),
            ["Company"]   = ("#4E342E", "\uE731", "ActLogCatCompany"),
            ["Template"]  = ("#F57F17", "\uE8A5", "ActLogCatTemplate"),
            ["Settings"]  = ("#546E7A", "\uE713", "ActLogCatSettings"),
            ["Candidate"] = ("#FF9800", "\uE77B", "ActLogCatCandidate"),
        };

        public ICommand GoBackCommand { get; }
        public ICommand ClearFilterCommand { get; }
        public ICommand FilterByCategoryCommand { get; }
        public ICommand OpenEmployeeCommand { get; }
        public ICommand UndoCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand ClearAllCommand { get; }

        private readonly BulkObservableCollection<ActivityLogEntry> _entries = new();
        private readonly DispatcherTimer _searchDebounce;
        public ObservableCollection<ActivityLogEntry> Entries => _entries;
        public ICollectionView GroupedEntries { get; }

        private string _searchText = string.Empty;
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                    ScheduleSearchFilter();
            }
        }

        private string _selectedCategory = "";
        public string SelectedCategory
        {
            get => _selectedCategory;
            set { if (SetProperty(ref _selectedCategory, value)) ApplyFilter(); }
        }

        private string _selectedFirm = "";
        public string SelectedFirm
        {
            get => _selectedFirm;
            set { if (SetProperty(ref _selectedFirm, value ?? "")) ApplyFilter(); }
        }

        private DateTime? _dateFrom;
        public DateTime? DateFrom
        {
            get => _dateFrom;
            set { if (SetProperty(ref _dateFrom, value)) ApplyFilter(); }
        }

        private DateTime? _dateTo;
        public DateTime? DateTo
        {
            get => _dateTo;
            set { if (SetProperty(ref _dateTo, value)) ApplyFilter(); }
        }

        public ObservableCollection<CategoryItem> Categories { get; } = new();
        public ObservableCollection<string> FirmNames { get; } = new();

        private int _totalCount;
        public int TotalCount { get => _totalCount; set => SetProperty(ref _totalCount, value); }

        private int _filteredCount;
        public int FilteredCount { get => _filteredCount; set => SetProperty(ref _filteredCount, value); }

        private bool _hasEntries;
        public bool HasEntries { get => _hasEntries; set => SetProperty(ref _hasEntries, value); }

        private bool _isLoading;
        public bool IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }

        private bool _isEmployeeDetailsOpen;
        public bool IsEmployeeDetailsOpen
        {
            get => _isEmployeeDetailsOpen;
            set => SetProperty(ref _isEmployeeDetailsOpen, value);
        }

        private EmployeeDetailsViewModel? _employeeDetailsVm;
        public EmployeeDetailsViewModel? EmployeeDetailsVm
        {
            get => _employeeDetailsVm;
            set => SetProperty(ref _employeeDetailsVm, value);
        }

        public ActivityLogViewModel(
            ActivityLogService? activityLogService = null,
            NavigationService? navigationService = null,
            RecentlyDeletedService? recentlyDeletedService = null,
            EmployeeService? employeeService = null,
            ProfileAuthService? profileAuthService = null,
            EmployeeDetailsViewModelFactory? employeeDetailsViewModelFactory = null,
            CurrentProfileService? currentProfileService = null,
            EmployeeHistoryCleanupService? historyCleanupService = null)
        {
            _historyCleanupService = historyCleanupService;
            _logService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _navigationService = navigationService ?? throw new InvalidOperationException("NavigationService is not initialized.");
            _recentlyDeletedService = recentlyDeletedService ?? throw new InvalidOperationException("RecentlyDeletedService is not initialized.");
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _profileAuthService = profileAuthService ?? throw new InvalidOperationException("ProfileAuthService is not initialized.");
            _employeeDetailsViewModelFactory = employeeDetailsViewModelFactory ?? throw new InvalidOperationException("EmployeeDetailsViewModelFactory is not initialized.");
            _currentProfileService = currentProfileService ?? throw new InvalidOperationException("CurrentProfileService is not initialized.");

            _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _searchDebounce.Tick += OnSearchDebounceTick;

            GroupedEntries = CollectionViewSource.GetDefaultView(Entries);
            GroupedEntries.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ActivityLogEntry.Timestamp),
                new DateGroupConverter()));

            GoBackCommand = new RelayCommand(o => _navigationService.NavigateTo<MainViewModel>());
            ClearFilterCommand = new RelayCommand(o =>
            {
                SearchText = "";
                SelectedCategory = "";
                SelectedFirm = "";
                DateFrom = null;
                DateTo = null;
            });
            FilterByCategoryCommand = new RelayCommand(o =>
            {
                if (o is string cat)
                    SelectedCategory = SelectedCategory == cat ? "" : cat;
            });
            OpenEmployeeCommand = new RelayCommand(OpenEmployeeProfile, CanOpenEmployeeProfile);
            UndoCommand = new AsyncRelayCommand(UndoAsync, CanUndo);
            ExportCommand = new RelayCommand(o => ExportToExcel());
            ClearAllCommand = new RelayCommand(o => ClearAllHistory());

            _ = LoadEntriesAsync();
        }

        public static string GetCategoryColor(string category)
        {
            return CategoryMeta.TryGetValue(category, out var meta) ? meta.colorHex : "#757575";
        }

        public static string GetCategoryIcon(string category)
        {
            return CategoryMeta.TryGetValue(category, out var meta) ? meta.icon : "\uE7C3";
        }

        private bool CanOpenEmployeeProfile(object? o)
        {
            return o is ActivityLogEntry entry && !string.IsNullOrEmpty(entry.EmployeeName);
        }

        private void OpenEmployeeProfile(object? o)
        {
            if (o is not ActivityLogEntry entry) return;

            var folder = entry.EmployeeFolder;
            var firmName = entry.FirmName;
            var isReadOnlyPreview = false;

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                var recentlyDeleted = _recentlyDeletedService.FindItem(entry.EmployeeFolder, entry.FirmName, entry.EmployeeName);
                if (recentlyDeleted != null && Directory.Exists(recentlyDeleted.DeletedEmployeeFolder))
                {
                    folder = recentlyDeleted.DeletedEmployeeFolder;
                    firmName = recentlyDeleted.FirmName;
                    isReadOnlyPreview = true;
                }
                else
                {
                    var resolved = ResolveEmployeeFolder(entry.FirmName, entry.EmployeeName);
                    if (resolved == null)
                    {
                        AppMessageBox.Show(
                            Res("MsgEmployeeProfileMissing"),
                            Res("TitleWarning"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                        return;
                    }

                    folder = resolved.Value.folder;
                    firmName = resolved.Value.firm;
                }
            }

            CleanupDetailsVm();
            EmployeeDetailsVm = _employeeDetailsViewModelFactory.Create(
                firmName,
                folder,
                isReadOnlyMode: isReadOnlyPreview);
            EmployeeDetailsVm.RequestClose += OnDetailsClose;
            EmployeeDetailsVm.DataChanged += OnDetailsDataChanged;
            IsEmployeeDetailsOpen = true;
        }

        private void CleanupDetailsVm()
        {
            if (EmployeeDetailsVm != null)
            {
                EmployeeDetailsVm.RequestClose -= OnDetailsClose;
                EmployeeDetailsVm.DataChanged -= OnDetailsDataChanged;
                EmployeeDetailsVm.Cleanup();
            }
        }

        public void Cleanup()
        {
            LoggingService.LogInfo("ActivityLogViewModel.Cleanup", "Invalidated load and cleared details.");
            _loadVersion++;
            _searchDebounce.Stop();
            _searchDebounce.Tick -= OnSearchDebounceTick;
            CleanupDetailsVm();
            EmployeeDetailsVm = null;
            IsEmployeeDetailsOpen = false;
        }

        private void OnDetailsClose() => IsEmployeeDetailsOpen = false;
        private void OnDetailsDataChanged(EmployeeDataChangedEventArgs e) => _ = LoadEntriesAsync();

        private (string folder, string firm)? ResolveEmployeeFolder(string firmName, string employeeName)
        {
            if (string.IsNullOrEmpty(employeeName)) return null;

            try
            {
                if (!string.IsNullOrEmpty(firmName))
                {
                    var employees = _employeeService.GetEmployeesForFirm(firmName);
                    var match = employees.FirstOrDefault(e => e.FullName == employeeName);
                    if (match != null && Directory.Exists(match.EmployeeFolder))
                        return (match.EmployeeFolder, firmName);
                }

                var archived = _employeeService.GetArchivedEmployees();
                var archiveMatch = archived.FirstOrDefault(a => a.FullName == employeeName
                    && (string.IsNullOrEmpty(firmName) || a.FirmName == firmName));
                if (archiveMatch != null && Directory.Exists(archiveMatch.EmployeeFolder))
                    return (archiveMatch.EmployeeFolder, archiveMatch.FirmName);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ActivityLogViewModel.ResolveEmployeeFolder", ex.Message);
            }

            return null;
        }

        private async Task LoadEntriesAsync()
        {
            var version = ++_loadVersion;
            IsLoading = true;

            try
            {
                var snapshot = await Task.Run(() =>
                {
                    var entries = _logService.GetAll();
                    foreach (var entry in entries)
                    {
                        entry.ParsedTimestamp = DateTime.TryParse(entry.Timestamp, out var parsed)
                            ? parsed
                            : null;
                    }

                    var archiveLog = _employeeService.LoadArchiveLog();
                    var undoableArchiveOperationIds = BuildUndoableArchiveIds(archiveLog);
                    var undoableRestoreOperationIds = _historyCleanupService?.IsSupported == true
                        ? BuildUndoableRestoreIds(archiveLog, DateTime.Now,
                            entry => _employeeService.HasTransferSnapshot(entry.OperationId) && Directory.Exists(entry.EmployeeFolder))
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    var categories = entries.Select(e => e.Category)
                        .Where(c => !string.IsNullOrEmpty(c)).Distinct().OrderBy(c => c).ToList();
                    var firms = entries.Select(e => e.FirmName)
                        .Where(f => !string.IsNullOrEmpty(f)).Distinct().OrderBy(f => f).ToList();

                    return new ActivityLogSnapshot(entries, undoableArchiveOperationIds, undoableRestoreOperationIds, categories, firms);
                });

                if (version != _loadVersion)
                    return;

                _allEntries = snapshot.Entries;
                _undoableArchiveOperationIds = snapshot.UndoableArchiveOperationIds;
                _undoableRestoreOperationIds = snapshot.UndoableRestoreOperationIds;
                TotalCount = _allEntries.Count;

                Categories.Clear();
                foreach (var c in snapshot.Categories)
                {
                    var hasMeta = CategoryMeta.TryGetValue(c, out var m);
                    Categories.Add(new CategoryItem
                    {
                        Key = c,
                        DisplayName = hasMeta ? Res(m.resKey) : c,
                        Color = hasMeta ? m.colorHex : "#757575",
                        Icon = hasMeta ? m.icon : "\uE7C3"
                    });
                }

                // Clearing the list drops the selection in the ComboBox, so put it back afterwards.
                var selectedFirm = SelectedFirm;
                FirmNames.Clear();
                FirmNames.Add("");
                foreach (var f in snapshot.Firms) FirmNames.Add(f);
                _selectedFirm = FirmNames.Contains(selectedFirm) ? selectedFirm : "";
                OnPropertyChanged(nameof(SelectedFirm));

                ApplyFilter();
                CommandManager.InvalidateRequerySuggested();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ActivityLogViewModel.LoadEntriesAsync", ex);
            }
            finally
            {
                if (version == _loadVersion)
                    IsLoading = false;
            }
        }

        private void ScheduleSearchFilter()
        {
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void OnSearchDebounceTick(object? sender, EventArgs e)
        {
            _searchDebounce.Stop();
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            var query = _searchText?.Trim() ?? string.Empty;
            var filtered = new List<ActivityLogEntry>();

            foreach (var entry in _allEntries)
            {
                if (!string.IsNullOrEmpty(_selectedCategory) &&
                    !string.Equals(entry.Category, _selectedCategory, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!string.IsNullOrEmpty(_selectedFirm) &&
                    !string.Equals(entry.FirmName, _selectedFirm, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (_dateFrom.HasValue || _dateTo.HasValue)
                {
                    if (entry.ParsedTimestamp is DateTime entryDate)
                    {
                        if (_dateFrom.HasValue && entryDate.Date < _dateFrom.Value.Date) continue;
                        if (_dateTo.HasValue && entryDate.Date > _dateTo.Value.Date) continue;
                    }
                    else
                    {
                        continue;
                    }
                }

                if (!string.IsNullOrEmpty(query))
                {
                    if (!(entry.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !(entry.Details?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !(entry.ActorName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !(entry.EmployeeName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !(entry.FirmName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !(entry.ActionType?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                        continue;
                }

                filtered.Add(entry);
            }

            _entries.ReplaceAll(filtered);
            FilteredCount = filtered.Count;
            HasEntries = filtered.Count > 0;
        }

        private bool CanUndo(object? parameter)
            => CanUndoArchive(parameter)
               || IsTransferUndoEligible(parameter as ActivityLogEntry, _undoableRestoreOperationIds, DateTime.Now);

        private Task UndoAsync(object? parameter)
        {
            if (parameter is ActivityLogEntry { ActionType: "EmployeeRestored" })
                return UndoTransferAsync(parameter);
            return UndoArchiveAsync(parameter);
        }

        /// <summary>
        /// Archive operations that can still be undone: not undone yet and the person was not restored
        /// into a firm afterwards (then the archive copy is gone, or worse, a stale copy would make a duplicate).
        /// </summary>
        internal static HashSet<string> BuildUndoableArchiveIds(IReadOnlyList<ArchiveLogEntry> archiveLog)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archiveLog)
            {
                if (!string.Equals(entry.Action, "Archived", StringComparison.OrdinalIgnoreCase)
                    || entry.IsReverted
                    || string.IsNullOrWhiteSpace(entry.OperationId))
                    continue;

                var archivedAt = ParseLogTime(entry.Timestamp);
                var restoredLater = archiveLog.Any(other =>
                    string.Equals(other.Action, "Restored", StringComparison.OrdinalIgnoreCase)
                    && SameName(other.EmployeeName, entry.EmployeeName)
                    && ParseLogTime(other.Timestamp) >= archivedAt);
                if (!restoredLater)
                    result.Add(entry.OperationId);
            }
            return result;
        }

        /// <summary>
        /// Restore operations that can be put back: from the last 10 days, the last move of that person
        /// (not archived again afterwards) and still in place (snapshot and folder exist).
        /// </summary>
        /// <summary>How long a transfer can be put back: time to decide.</summary>
        internal static readonly TimeSpan TransferUndoWindow = TimeSpan.FromDays(10);

        internal static HashSet<string> BuildUndoableRestoreIds(IReadOnlyList<ArchiveLogEntry> archiveLog, DateTime now, Func<ArchiveLogEntry, bool> stillInPlace)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archiveLog)
            {
                if (!string.Equals(entry.Action, "Restored", StringComparison.OrdinalIgnoreCase)
                    || entry.IsReverted
                    || string.IsNullOrWhiteSpace(entry.OperationId))
                    continue;

                var restoredAt = ParseLogTime(entry.Timestamp);
                if (restoredAt == null || now - restoredAt.Value > TransferUndoWindow)
                    continue;

                var movedLater = archiveLog.Any(other =>
                    !ReferenceEquals(other, entry)
                    && (string.Equals(other.Action, "Archived", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(other.Action, "Restored", StringComparison.OrdinalIgnoreCase))
                    && SameName(other.EmployeeName, entry.EmployeeName)
                    && ParseLogTime(other.Timestamp) > restoredAt);
                if (!movedLater && stillInPlace(entry))
                    result.Add(entry.OperationId);
            }
            return result;
        }

        internal static bool IsTransferUndoEligible(ActivityLogEntry? entry, ISet<string> undoableRestoreOperationIds, DateTime now)
        {
            if (entry == null
                || !string.Equals(entry.ActionType, "EmployeeRestored", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(entry.RelatedOperationId)
                || !undoableRestoreOperationIds.Contains(entry.RelatedOperationId))
                return false;

            var ts = entry.ParsedTimestamp ?? ParseLogTime(entry.Timestamp);
            return ts != null && now - ts.Value <= TransferUndoWindow;
        }

        private static bool SameName(string? a, string? b)
            => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        private static DateTime? ParseLogTime(string? text)
            => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value) ? value : null;

        private async Task<bool> ConfirmWithPasswordAsync()
        {
            var currentProfile = _currentProfileService.CurrentProfile;
            if (currentProfile == null || string.IsNullOrWhiteSpace(currentProfile.ClientId))
            {
                AppMessageBox.Show(Res("ConfirmPasswordNoProfile"), Res("ConfirmPasswordTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var passwordWindow = new Views.ConfirmPasswordWindow { Owner = Application.Current?.MainWindow };
            if (passwordWindow.ShowDialog() != true || !passwordWindow.IsConfirmed)
                return false;

            var authResult = await _profileAuthService.AuthenticateAsync(currentProfile.ClientId, passwordWindow.EnteredPassword);
            if (!authResult.Success)
            {
                AppMessageBox.Show(Res("ConfirmPasswordFailed"), Res("ConfirmPasswordTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        private async Task UndoTransferAsync(object? parameter)
        {
            if (parameter is not ActivityLogEntry entry || _historyCleanupService == null)
                return;

            if (!IsTransferUndoEligible(entry, _undoableRestoreOperationIds, DateTime.Now))
            {
                AppMessageBox.Show(Res("ActLogUndoUnavailable"), Res("TitleWarning"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Check before asking for the password, so the user sees at once why it cannot be done.
            var check = await Task.Run(() => _historyCleanupService.CheckTransferUndo(entry.RelatedOperationId));
            if (!check.CanUndo)
            {
                AppMessageBox.Show(check.Reason, Res("TitleWarning"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!await ConfirmWithPasswordAsync())
                return;

            var confirm = AppMessageBox.Show(
                string.Format(Res("ActLogUndoTransferConfirmFmt"), check.EmployeeName, check.RestoredFirm, check.OriginalFirm),
                Res("TitleWarning"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;

            var result = await _historyCleanupService.UndoTransferAsync(entry.RelatedOperationId);
            if (!result.Success)
            {
                AppMessageBox.Show(
                    string.IsNullOrWhiteSpace(result.Message) ? Res("ActLogUndoFailed") : result.Message,
                    Res("TitleError"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            var description = string.Format(Res("ActLogUndoTransferDoneFmt"),
                result.EmployeeName, result.OriginalFirm, result.RestoredFirm, result.OriginalFirm);
            _logService.Log(
                "TransferUndone",
                "Archive",
                result.OriginalFirm,
                result.EmployeeName,
                description,
                result.RestoredFirm,
                result.OriginalFirm,
                details: result.BackupPath,
                employeeFolder: result.NewFolder,
                relatedOperationId: entry.RelatedOperationId);

            await LoadEntriesAsync();
            ToastService.Instance.Success(description);
        }

        private bool CanUndoArchive(object? parameter)
        {
            return ServerWorkspace.Person == null && IsUndoEligible(parameter as ActivityLogEntry, _undoableArchiveOperationIds, DateTime.Now);
        }

        internal static bool IsUndoEligible(ActivityLogEntry? entry, ISet<string> undoableArchiveOperationIds, DateTime now)
        {
            if (entry == null)
                return false;

            if (!string.Equals(entry.ActionType, "EmployeeArchived", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.IsNullOrWhiteSpace(entry.RelatedOperationId))
                return false;

            if (!undoableArchiveOperationIds.Contains(entry.RelatedOperationId))
                return false;

            var ts = entry.ParsedTimestamp
                ?? (DateTime.TryParse(entry.Timestamp, out var parsed) ? parsed : (DateTime?)null);
            if (ts == null)
                return false;

            return now - ts.Value <= TimeSpan.FromHours(24);
        }

        private async Task UndoArchiveAsync(object? parameter)
        {
            if (parameter is not ActivityLogEntry entry)
                return;

            if (!CanUndoArchive(entry))
            {
                AppMessageBox.Show(
                    Res("ActLogUndoUnavailable"),
                    Res("TitleWarning"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var currentProfile = _currentProfileService.CurrentProfile;
            if (currentProfile == null || string.IsNullOrWhiteSpace(currentProfile.ClientId))
            {
                AppMessageBox.Show(
                    Res("ConfirmPasswordNoProfile"),
                    Res("ConfirmPasswordTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var passwordWindow = new Views.ConfirmPasswordWindow
            {
                Owner = Application.Current?.MainWindow
            };
            if (passwordWindow.ShowDialog() != true || !passwordWindow.IsConfirmed)
                return;

            var authResult = await _profileAuthService.AuthenticateAsync(currentProfile.ClientId, passwordWindow.EnteredPassword);
            if (!authResult.Success)
            {
                AppMessageBox.Show(
                    Res("ConfirmPasswordFailed"),
                    Res("ConfirmPasswordTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var confirm = AppMessageBox.Show(
                Res("ActLogUndoConfirm"),
                Res("TitleWarning"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;

            var result = await _employeeService.UndoArchiveAsync(entry.RelatedOperationId);
            if (!result.Success)
            {
                AppMessageBox.Show(
                    Res("ActLogUndoFailed"),
                    Res("TitleError"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            _logService.Log(
                "ArchiveUndone",
                "Archive",
                entry.FirmName,
                entry.EmployeeName,
                Res("ActLogUndoSuccess"),
                entry.NewValue,
                entry.OldValue,
                employeeFolder: result.RestoredFolder,
                relatedOperationId: result.UndoOperationId);

            await LoadEntriesAsync();
            AppMessageBox.Show(
                Res("ActLogUndoSuccess"),
                Res("TitleSuccess"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void ExportToExcel()
        {
            var toExport = Entries.ToList();
            if (toExport.Count == 0) return;

            var dlg = new SaveFileDialog
            {
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = $"ActivityLog_{DateTime.Now:yyyy-MM-dd}.xlsx"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                using var wb = new XLWorkbook();
                var ws = wb.AddWorksheet(Res("BtnActivityLog"));

                ws.Cell(1, 1).Value = Res("ActLogColDate");
                ws.Cell(1, 2).Value = Res("ActLogColDescription");
                ws.Cell(1, 3).Value = Res("ActLogColCategory");
                ws.Cell(1, 4).Value = Res("ActLogColFirm");
                ws.Cell(1, 5).Value = Res("ActLogColEmployee");
                ws.Cell(1, 6).Value = Res("ActLogColOld");
                ws.Cell(1, 7).Value = Res("ActLogColNew");
                ws.Cell(1, 8).Value = "Actor";
                ws.Cell(1, 9).Value = "Details";

                var headerRange = ws.Range(1, 1, 1, 9);
                headerRange.Style.Font.Bold = true;
                headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#E3F2FD");

                for (int i = 0; i < toExport.Count; i++)
                {
                    var e = toExport[i];
                    int r = i + 2;
                    ws.Cell(r, 1).Value = e.Timestamp;
                    ws.Cell(r, 2).Value = e.Description;
                    ws.Cell(r, 3).Value = e.Category;
                    ws.Cell(r, 4).Value = e.FirmName;
                    ws.Cell(r, 5).Value = e.EmployeeName;
                    ws.Cell(r, 6).Value = e.OldValue;
                    ws.Cell(r, 7).Value = e.NewValue;
                    ws.Cell(r, 8).Value = e.ActorName;
                    ws.Cell(r, 9).Value = e.Details;
                }

                ws.Columns().AdjustToContents();
                wb.SaveAs(dlg.FileName);
                _logService.Log("ExportExcel", "Export", SelectedFirm, "",
                    "Експортовано журнал дій → Excel",
                    details: BuildExportDetailsForLog(dlg.FileName));

                AppMessageBox.Show(Res("ActLogExported"), Res("TitleSuccess"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ActivityLogViewModel.ExportToExcel", ex);
            }
        }

        private string BuildExportDetailsForLog(string outputPath)
        {
            var activeFilters = new List<string>
            {
                $"Записів: {Entries.Count}"
            };

            if (!string.IsNullOrWhiteSpace(SearchText))
                activeFilters.Add($"Пошук: {SearchText}");

            if (!string.IsNullOrWhiteSpace(SelectedCategory))
                activeFilters.Add($"Категорія: {SelectedCategory}");

            if (!string.IsNullOrWhiteSpace(SelectedFirm))
                activeFilters.Add($"Фірма: {SelectedFirm}");

            if (DateFrom != null || DateTo != null)
                activeFilters.Add($"Період: {DateFrom?.ToString("dd.MM.yyyy") ?? "..." } - {DateTo?.ToString("dd.MM.yyyy") ?? "..."}");

            activeFilters.Add($"Файл: {Path.GetFileName(outputPath)}");
            return string.Join("; ", activeFilters);
        }

        private void ClearAllHistory()
        {
            var result = AppMessageBox.Show(Res("ActLogClearConfirm"), Res("TitleWarning"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) return;

            _logService.ClearAll();
            _ = LoadEntriesAsync();
        }
    }

    internal sealed class ActivityLogSnapshot
    {
        public ActivityLogSnapshot(
            List<ActivityLogEntry> entries,
            HashSet<string> undoableArchiveOperationIds,
            HashSet<string> undoableRestoreOperationIds,
            List<string> categories,
            List<string> firms)
        {
            Entries = entries;
            UndoableArchiveOperationIds = undoableArchiveOperationIds;
            UndoableRestoreOperationIds = undoableRestoreOperationIds;
            Categories = categories;
            Firms = firms;
        }

        public List<ActivityLogEntry> Entries { get; }
        public HashSet<string> UndoableArchiveOperationIds { get; }
        public HashSet<string> UndoableRestoreOperationIds { get; }
        public List<string> Categories { get; }
        public List<string> Firms { get; }
    }

    internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        private bool _suppressNotifications;

        public void ReplaceAll(IEnumerable<T> items)
        {
            _suppressNotifications = true;
            try
            {
                Items.Clear();
                foreach (var item in items)
                    Items.Add(item);
            }
            finally
            {
                _suppressNotifications = false;
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
        {
            if (!_suppressNotifications)
                base.OnCollectionChanged(e);
        }

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            if (!_suppressNotifications)
                base.OnPropertyChanged(e);
        }
    }

    public class DateGroupConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (value is string ts && DateTime.TryParse(ts, out var dt))
                return dt.ToString("dd.MM.yyyy");
            return value?.ToString() ?? "";
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            => System.Windows.Data.Binding.DoNothing;
    }

    public class EqualityConverter : IMultiValueConverter
    {
        public static readonly EqualityConverter Instance = new();

        public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (values.Length < 2) return false;
            var a = values[0]?.ToString() ?? "";
            var b = values[1]?.ToString() ?? "";
            return !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.Ordinal);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture)
            => Array.ConvertAll<Type, object>(targetTypes, _ => System.Windows.Data.Binding.DoNothing);
    }
}
