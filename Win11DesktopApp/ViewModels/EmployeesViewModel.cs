using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Win11DesktopApp.Models;
using EmployeeModels = Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Converters;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>Row of the company switcher dropdown in the employees header.</summary>
    public sealed class CompanySwitchItem
    {
        public CompanySwitchItem(EmployerCompany company, bool isCurrent)
        {
            Company = company;
            IsCurrent = isCurrent;
        }

        public EmployerCompany Company { get; }
        public bool IsCurrent { get; }
        public string Name => Company.Name;
    }

    /// <summary>One document line under an employee in the package dialog.</summary>
    public sealed class DocumentPackageDocStatusItem
    {
        public string DocumentName { get; init; } = string.Empty;
        public bool ShowPresence { get; init; }
        public bool ShowScanned { get; init; }
        public bool IsPresent { get; init; }
        public bool IsScanned { get; init; }
        public bool IsComplete =>
            (!ShowPresence || IsPresent) && (!ShowScanned || IsScanned);

        /// <summary>Something is there, but not everything the firm asks for.</summary>
        public bool IsPartial => !IsComplete && ((ShowPresence && IsPresent) || (ShowScanned && IsScanned));

        /// <summary>The state in words, under the name of the document.</summary>
        public string StateText { get; init; } = string.Empty;

        /// <summary>Resource key of <see cref="StateText"/>.</summary>
        internal static string StateKey(bool needsOriginal, bool needsScan, bool original, bool scan) => (needsOriginal, needsScan) switch
        {
            (true, true) => (original, scan) switch
            {
                (true, true) => "DetPackageStatusAllDone",
                (true, false) => "DetPackageStatusNoScan",
                (false, true) => "DetPackageStatusNoOriginal",
                _ => "DetPackageStatusMissing"
            },
            (false, true) => scan ? "DetPackageStatusScanned" : "DetPackageStatusNoScan",
            _ => original ? "DetPackageStatusPresent" : "DetPackageStatusMissing"
        };
    }

    /// <summary>One employee row in the document-package completion dialog.</summary>
    public sealed class DocumentPackageStatRow
    {
        public string DisplayName { get; init; } = string.Empty;
        public string FirmName { get; init; } = string.Empty;
        public string UniqueId { get; init; } = string.Empty;
        public bool IsComplete { get; init; }
        public string Initials { get; init; } = string.Empty;
        public int CompletedCount { get; init; }
        public int RequiredCount { get; init; }
        public string ProgressText { get; init; } = string.Empty;
        public int MissingCount => RequiredCount - CompletedCount;
        public bool IsStarted => CompletedCount > 0 && !IsComplete;
        public string PercentText => RequiredCount == 0 ? string.Empty : $"{(int)Math.Floor(100.0 * CompletedCount / RequiredCount)}%";
        public string? PhotoPath { get; init; }
        /// <summary>Under the name in the list: nothing yet, done 3 of 8, all ready.</summary>
        public string StateText { get; init; } = string.Empty;
        /// <summary>What the chosen person still misses, with the firm when people of all firms are shown.</summary>
        public string SummaryText { get; init; } = string.Empty;
        public IReadOnlyList<DocumentPackageDocStatusItem> Documents { get; init; }
            = Array.Empty<DocumentPackageDocStatusItem>();
        public string EmployeeFolder { get; init; } = string.Empty;

        /// <summary>People who still miss something come first, each group by name.</summary>
        internal static List<DocumentPackageStatRow> InOrder(IEnumerable<DocumentPackageStatRow> rows) => rows
            .OrderBy(r => r.IsComplete)
            .ThenBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        /// <summary>The same person after the list was read again, otherwise the first one.</summary>
        internal static DocumentPackageStatRow? Same(IReadOnlyList<DocumentPackageStatRow> rows, DocumentPackageStatRow? chosen) =>
            (chosen == null ? null : rows.FirstOrDefault(r =>
                (!string.IsNullOrWhiteSpace(chosen.UniqueId)
                 && string.Equals(r.UniqueId, chosen.UniqueId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(chosen.EmployeeFolder)
                    && string.Equals(r.EmployeeFolder, chosen.EmployeeFolder, StringComparison.OrdinalIgnoreCase))))
            ?? rows.FirstOrDefault();
    }

    public partial class EmployeesViewModel : ViewModelBase, ICleanable
    {
        private readonly NavigationService _navigationService;
        private readonly EmployeeService _employeeService;
        private readonly AddEmployeeWizardViewModelFactory _addEmployeeWizardViewModelFactory;
        private readonly CurrentProfileService _currentProfileService;
        private readonly ProfileAuthService _profileAuthService;
        private readonly RecentlyDeletedService _recentlyDeletedService;
        private readonly AppSettingsService _appSettingsService;
        private readonly DocumentLocalizationService _documentLocalizationService;
        private readonly EmployeeDetailsViewModelFactory _employeeDetailsViewModelFactory;
        private readonly ActivityLogService _activityLogService;
        private readonly TemplateService _templateService;
        private readonly DocumentGenerationService _documentGenerationService;
        private readonly TagCatalogService _tagCatalogService;
        private readonly GeminiApiService _geminiApiService;
        private readonly EmployerCompany? _company;
        private readonly CompanyService? _companyService;
        private readonly SyncEventService? _syncEventService;
        private readonly bool _showAllCompanies;
        private List<EmployeeModels.EmployeeSummary> _allEmployees = new List<EmployeeModels.EmployeeSummary>();
        private string _lastStatus = string.Empty;
        private int _loadGeneration;
        private CancellationTokenSource? _filterCts;
        private CancellationTokenSource? _batchAICts;
        private CancellationTokenSource? _thumbnailPreloadCts;
        private readonly DispatcherTimer _searchDebounceTimer;

        private ObservableCollection<EmployeeModels.EmployeeSummary> _employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
        public ObservableCollection<EmployeeModels.EmployeeSummary> Employees
        {
            get => _employees;
            set
            {
                if (SetProperty(ref _employees, value))
                    NotifyActiveViewEmployeesChanged();
            }
        }

        private bool _hasEmployees;
        public bool HasEmployees
        {
            get => _hasEmployees;
            set => SetProperty(ref _hasEmployees, value);
        }

        private bool _hasVisibleEmployees;
        public bool HasVisibleEmployees
        {
            get => _hasVisibleEmployees;
            set => SetProperty(ref _hasVisibleEmployees, value);
        }

        private bool _isCompanySelected;
        public bool IsCompanySelected
        {
            get => _isCompanySelected;
            set => SetProperty(ref _isCompanySelected, value);
        }

        private string _statusMessage = string.Empty;
        public string StatusMessage
        {
            get => _statusMessage;
            set => SetProperty(ref _statusMessage, value);
        }

        private string _searchQuery = string.Empty;
        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value))
                {
                    OnPropertyChanged(nameof(HasActiveFilters));

                    // Debounce keystrokes so filtering (and the batched Employees rebuild
                    // it triggers) doesn't run on every character while the user is typing.
                    // Clearing the search should still feel instant, so skip the delay for that.
                    _searchDebounceTimer.Stop();
                    if (string.IsNullOrEmpty(value))
                        ApplyFilter();
                    else
                        _searchDebounceTimer.Start();
                }
            }
        }

        public bool HasActiveFilters =>
            !string.IsNullOrEmpty(_searchQuery) || _statFilter != "all";

        private bool _isError;
        public bool IsError
        {
            get => _isError;
            set => SetProperty(ref _isError, value);
        }

        private bool _isLoading;
        public bool IsLoading
        {
            get => _isLoading;
            set => SetProperty(ref _isLoading, value);
        }

        private bool _isEmployeeListReady;
        public bool IsEmployeeListReady
        {
            get => _isEmployeeListReady;
            set => SetProperty(ref _isEmployeeListReady, value);
        }

        public string Title => _showAllCompanies
            ? GetString("TitleEmployeesAllActive") ?? "Активні працівники"
            : _company == null
            ? GetString("TitleEmployeesGeneric") ?? "Employees"
            : string.Format(GetString("TitleEmployees") ?? "{0}", _company.Name);

        // Company switcher dropdown (header pill)
        private bool _isCompanyDropdownOpen;
        public bool IsCompanyDropdownOpen
        {
            get => _isCompanyDropdownOpen;
            set => SetProperty(ref _isCompanyDropdownOpen, value);
        }

        public IReadOnlyList<CompanySwitchItem> CompanyDropdownItems =>
            (_companyService?.VisibleCompanies ?? Enumerable.Empty<EmployerCompany>())
                .Where(PolicyService.CanAccessCompany)
                .Select(c => new CompanySwitchItem(c, _company != null && c.Id == _company.Id))
                .ToList();

        public bool HasCompanyDropdownItems => CompanyDropdownItems.Count > 0;

        public string LoadingMessage => _showAllCompanies
            ? GetString("MsgEmployeesLoadingAll") ?? "Завантажуємо активних працівників з усіх фірм..."
            : GetString("MsgEmployeesLoading") ?? "Loading employees...";

        // Statistics
        private int _totalCount;
        public int TotalCount { get => _totalCount; set => SetProperty(ref _totalCount, value); }

        private int _problemsCount;
        public int ProblemsCount { get => _problemsCount; set => SetProperty(ref _problemsCount, value); }

        private int _newThisMonth;
        public int NewThisMonth { get => _newThisMonth; set => SetProperty(ref _newThisMonth, value); }

        private int _documentPackagePercent;
        public int DocumentPackagePercent
        {
            get => _documentPackagePercent;
            set
            {
                if (SetProperty(ref _documentPackagePercent, value))
                    OnPropertyChanged(nameof(DocumentPackagePercentText));
            }
        }

        public string DocumentPackagePercentText => HasDocumentPackageStat
            ? $"{DocumentPackagePercent}%"
            : "—";

        private bool _hasDocumentPackageStat;
        public bool HasDocumentPackageStat
        {
            get => _hasDocumentPackageStat;
            set
            {
                if (SetProperty(ref _hasDocumentPackageStat, value))
                    OnPropertyChanged(nameof(DocumentPackagePercentText));
            }
        }

        private bool _isDocumentPackageDialogOpen;
        private bool _restoreDocumentPackageDialog;
        public bool IsDocumentPackageDialogOpen
        {
            get => _isDocumentPackageDialogOpen;
            set => SetProperty(ref _isDocumentPackageDialogOpen, value);
        }

        private ObservableCollection<DocumentPackageStatRow> _documentPackageStatRows = new();
        public ObservableCollection<DocumentPackageStatRow> DocumentPackageStatRows
        {
            get => _documentPackageStatRows;
            set
            {
                if (SetProperty(ref _documentPackageStatRows, value))
                    OnPropertyChanged(nameof(DocumentPackagePeopleText));
            }
        }

        private DocumentPackageStatRow? _selectedDocumentPackageRow;
        public DocumentPackageStatRow? SelectedDocumentPackageRow
        {
            get => _selectedDocumentPackageRow;
            set => SetProperty(ref _selectedDocumentPackageRow, value);
        }

        public string DocumentPackagePeopleText => string.Format(
            GetString("EmpPackagePeopleDoneFmt") ?? "{0} / {1}",
            DocumentPackageStatRows.Count(r => r.IsComplete), DocumentPackageStatRows.Count) + $" · {DocumentPackagePercentText}";

        private string _statFilter = "all";
        public string StatFilter
        {
            get => _statFilter;
            set
            {
                if (SetProperty(ref _statFilter, value))
                {
                    OnPropertyChanged(nameof(HasActiveFilters));
                    ApplyFilter();
                }
            }
        }

        // Selection mode
        private bool _isSelectionMode;
        public bool IsSelectionMode
        {
            get => _isSelectionMode;
            set => SetProperty(ref _isSelectionMode, value);
        }

        private int _selectedCount;
        public int SelectedCount
        {
            get => _selectedCount;
            set
            {
                if (!SetProperty(ref _selectedCount, value))
                    return;
                OnPropertyChanged(nameof(HasSelection));
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool HasSelection => SelectedCount > 0;

        /// <summary>Says why documents cannot be made while all companies are shown together.</summary>
        public string? GenerateHint => _company == null ? Res("EmpPickOneFirm") : null;

        private bool _areAllSelected;
        /// <summary>Everybody on the screen is chosen, so the same button now clears the choice.</summary>
        public bool AreAllSelected
        {
            get => _areAllSelected;
            private set => SetProperty(ref _areAllSelected, value);
        }

        /// <summary>
        /// Everybody chosen, also those a search or a filter hides at the moment: the number
        /// on the panel and the people a document is made for must always be the same.
        /// </summary>
        private List<EmployeeModels.EmployeeSummary> SelectedEmployees()
            => _allEmployees.Where(e => e.IsSelected).ToList();

        private void ClearSelection()
        {
            foreach (var employee in _allEmployees)
                employee.IsSelected = false;
            UpdateSelectedCount();
        }

        /// <summary>A click on a card, a row or a tile in the selection mode.</summary>
        public void ToggleEmployeeSelection(EmployeeModels.EmployeeSummary employee)
        {
            employee.IsSelected = !employee.IsSelected;
            UpdateSelectedCount();
        }

        /// <summary>A new list from the disk or the server keeps the people chosen before it.</summary>
        private void SetAllEmployees(List<EmployeeModels.EmployeeSummary> employees)
        {
            OnPropertyChanged(nameof(GenerateHint));
            var chosen = IsSelectionMode ? SelectedEmployees() : new List<EmployeeModels.EmployeeSummary>();
            _allEmployees = employees;
            if (chosen.Count > 0)
            {
                var ids = chosen.Select(e => e.UniqueId).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var folders = chosen.Select(e => e.EmployeeFolder).Where(f => !string.IsNullOrWhiteSpace(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var employee in employees)
                {
                    if (string.IsNullOrWhiteSpace(employee.UniqueId)
                            ? folders.Contains(employee.EmployeeFolder ?? string.Empty)
                            : ids.Contains(employee.UniqueId))
                        employee.IsSelected = true;
                }
            }
            UpdateSelectedCount();
        }

        // Batch generate dialog
        private bool _isBatchGenerateOpen;
        public bool IsBatchGenerateOpen
        {
            get => _isBatchGenerateOpen;
            set => SetProperty(ref _isBatchGenerateOpen, value);
        }

        private ObservableCollection<TemplateEntry> _batchTemplates = new();
        public ObservableCollection<TemplateEntry> BatchTemplates
        {
            get => _batchTemplates;
            set => SetProperty(ref _batchTemplates, value);
        }

        private string _batchStatusMessage = string.Empty;
        public string BatchStatusMessage
        {
            get => _batchStatusMessage;
            set => SetProperty(ref _batchStatusMessage, value);
        }

        private string _batchContractSignDateOverride = string.Empty;
        public string BatchContractSignDateOverride
        {
            get => _batchContractSignDateOverride;
            set => SetProperty(ref _batchContractSignDateOverride, value);
        }

        // Batch AI validation dialog
        private bool _isBatchAIValidationOpen;
        public bool IsBatchAIValidationOpen
        {
            get => _isBatchAIValidationOpen;
            set => SetProperty(ref _isBatchAIValidationOpen, value);
        }

        private bool _isBatchAIValidationRunning;
        public bool IsBatchAIValidationRunning
        {
            get => _isBatchAIValidationRunning;
            set => SetProperty(ref _isBatchAIValidationRunning, value);
        }

        private bool _batchAICheckPassport = true;
        public bool BatchAICheckPassport
        {
            get => _batchAICheckPassport;
            set => SetProperty(ref _batchAICheckPassport, value);
        }

        private bool _batchAICheckVisa = true;
        public bool BatchAICheckVisa
        {
            get => _batchAICheckVisa;
            set => SetProperty(ref _batchAICheckVisa, value);
        }

        private bool _batchAICheckInsurance = true;
        public bool BatchAICheckInsurance
        {
            get => _batchAICheckInsurance;
            set => SetProperty(ref _batchAICheckInsurance, value);
        }

        private bool _batchAICheckPermit = true;
        public bool BatchAICheckPermit
        {
            get => _batchAICheckPermit;
            set => SetProperty(ref _batchAICheckPermit, value);
        }

        private bool _batchAICheckOnlySelected;
        public bool BatchAICheckOnlySelected
        {
            get => _batchAICheckOnlySelected;
            set => SetProperty(ref _batchAICheckOnlySelected, value);
        }

        private bool _showBatchAIOptions = true;
        public bool ShowBatchAIOptions
        {
            get => _showBatchAIOptions;
            set => SetProperty(ref _showBatchAIOptions, value);
        }

        private int _batchAIProgressCurrent;
        public int BatchAIProgressCurrent
        {
            get => _batchAIProgressCurrent;
            set => SetProperty(ref _batchAIProgressCurrent, value);
        }

        private int _batchAIProgressTotal;
        public int BatchAIProgressTotal
        {
            get => _batchAIProgressTotal;
            set => SetProperty(ref _batchAIProgressTotal, value);
        }

        private string _batchAIStatusMessage = string.Empty;
        public string BatchAIStatusMessage
        {
            get => _batchAIStatusMessage;
            set => SetProperty(ref _batchAIStatusMessage, value);
        }

        private string _batchAICurrentEmployee = string.Empty;
        public string BatchAICurrentEmployee
        {
            get => _batchAICurrentEmployee;
            set => SetProperty(ref _batchAICurrentEmployee, value);
        }

        private string _batchAICurrentDocument = string.Empty;
        public string BatchAICurrentDocument
        {
            get => _batchAICurrentDocument;
            set => SetProperty(ref _batchAICurrentDocument, value);
        }

        private string _batchAICurrentField = string.Empty;
        public string BatchAICurrentField
        {
            get => _batchAICurrentField;
            set => SetProperty(ref _batchAICurrentField, value);
        }

        private ObservableCollection<BatchAIValidationResultItem> _batchAIResults = new();
        public ObservableCollection<BatchAIValidationResultItem> BatchAIResults
        {
            get => _batchAIResults;
            set => SetProperty(ref _batchAIResults, value);
        }

        public bool HasBatchAIResults => BatchAIResults.Count > 0;

        // Sorting
        private string _sortField;
        public string SortField
        {
            get => _sortField;
            set => SetProperty(ref _sortField, value);
        }

        private bool _sortAscending;
        public bool SortAscending
        {
            get => _sortAscending;
            set => SetProperty(ref _sortAscending, value);
        }

        public ICommand GoBackCommand { get; }
        public ICommand AddEmployeeCommand { get; }
        public ICommand CloseAddEmployeeDialogCommand { get; }
        public ICommand SelectCompanyCommand { get; }
        public ICommand ToggleCompanyDropdownCommand { get; }
        public ICommand SwitchCompanyCommand { get; }
        public ICommand OpenEmployeeCommand { get; }
        public ICommand EditEmployeeCommand { get; }
        public ICommand DeleteEmployeeCommand { get; }
        public ICommand ConfirmDeleteCommand { get; }
        public ICommand CancelDeleteCommand { get; }
        public ICommand OpenEmployeeFolderCommand { get; }
        public ICommand OpenEmployeeDocumentCommand { get; }
        public ICommand ExportToExcelCommand { get; }
        public ICommand ToggleSelectionModeCommand { get; }
        public ICommand SelectAllCommand { get; }
        public ICommand DeselectAllCommand { get; }
        public ICommand BatchGenerateCommand { get; }
        public ICommand CloseBatchGenerateCommand { get; }
        public ICommand BatchGenerateFromTemplateCommand { get; }
        public ICommand BatchGenerateToFolderCommand { get; }
        public ICommand OpenBatchAIValidationCommand { get; }
        public ICommand CloseBatchAIValidationCommand { get; }
        public ICommand StartBatchAIValidationCommand { get; }
        public ICommand CancelBatchAIValidationCommand { get; }
        public ICommand ApplyBatchAISuggestionCommand { get; }
        public ICommand OpenBatchAIDocumentCommand { get; }
        public ICommand ShowBatchAIOptionsCommand { get; }
        public ICommand SortByCommand { get; }
        public ICommand SetSortDirectionCommand { get; }
        public ICommand SetViewModeCommand { get; }
        public ICommand FilterByStatCommand { get; }
        public ICommand ClearFiltersCommand { get; }
        public ICommand OpenDocumentPackageDialogCommand { get; }
        public ICommand CloseDocumentPackageDialogCommand { get; }
        public ICommand OpenDocumentPackageEmployeeCommand { get; }

        private string _viewMode;
        public string ViewMode
        {
            get => _viewMode;
            set
            {
                if (SetProperty(ref _viewMode, value))
                {
                    OnPropertyChanged(nameof(IsTableView));
                    OnPropertyChanged(nameof(IsListView));
                    OnPropertyChanged(nameof(IsTilesView));
                    OnPropertyChanged(nameof(IsIconsView));
                    _appSettingsService.Settings.EmployeeViewMode = value;
                    _appSettingsService.SaveSettings();

                    NotifyActiveViewEmployeesChanged();

                    if (Employees.Count > 0)
                        ScheduleThumbnailPreload(Employees.ToList());
                }
            }
        }

        public bool IsTableView => ViewMode == "Table";
        public bool IsListView => ViewMode == "List";
        public bool IsTilesView => ViewMode == "Tiles";
        public bool IsIconsView => ViewMode == "Icons";

        public IEnumerable<EmployeeModels.EmployeeSummary>? EmployeesForTable =>
            IsTableView ? Employees : null;

        public IEnumerable<EmployeeModels.EmployeeSummary>? EmployeesForList =>
            IsListView ? Employees : null;

        public IEnumerable<EmployeeModels.EmployeeSummary>? EmployeesForTiles =>
            IsTilesView ? Employees : null;

        public IEnumerable<EmployeeModels.EmployeeSummary>? EmployeesForIcons =>
            IsIconsView ? Employees : null;

        private void NotifyActiveViewEmployeesChanged()
        {
            OnPropertyChanged(nameof(EmployeesForTable));
            OnPropertyChanged(nameof(EmployeesForList));
            OnPropertyChanged(nameof(EmployeesForTiles));
            OnPropertyChanged(nameof(EmployeesForIcons));
        }

        private double _zoomLevel = 1.0;
        public double ZoomLevel
        {
            get => _zoomLevel;
            private set => SetProperty(ref _zoomLevel, value);
        }

        private int _tileSizeStep = 4;
        public int TileSizeStep
        {
            get => _tileSizeStep;
            set
            {
                var clamped = Math.Max(1, Math.Min(6, value));
                if (SetProperty(ref _tileSizeStep, clamped))
                {
                    _appSettingsService.Settings.EmployeeTileSizeStep = clamped;
                    _appSettingsService.SaveSettings();
                    RecalculateTileLayout();
                    RecalculateIconsLayout();
                }
            }
        }

        private double _tilesAvailableWidth;
        public double TilesAvailableWidth
        {
            get => _tilesAvailableWidth;
            set
            {
                if (Math.Abs(_tilesAvailableWidth - value) < 0.5)
                    return;
                _tilesAvailableWidth = value;
                RecalculateTileLayout();
            }
        }

        private double _tileCardWidth = 390.0;
        public double TileCardWidth
        {
            get => _tileCardWidth;
            private set => SetProperty(ref _tileCardWidth, value);
        }

        private const double TileBaseCardWidth = 390.0;
        private const double TileBaseHorizontalMargin = 14.0; // card margin '6,14,8,8' => 6 + 8 horizontally
        private const double TileMinCardWidth = 280.0;
        private const double TileMinZoom = 0.6;

        private void RecalculateTileLayout()
        {
            var available = _tilesAvailableWidth;
            if (available < 100)
            {
                TileCardWidth = TileBaseCardWidth;
                ZoomLevel = 1.0;
                return;
            }

            // Step x1..x6 maps to column count: x1 = smallest cards (8 columns), x6 = largest (3 columns).
            var columns = 9 - _tileSizeStep;

            // Card margin scales with zoom (zoom = width / base), so solve slot = width + margin * zoom.
            double CardWidthFor(int cols) =>
                (available / cols) * TileBaseCardWidth / (TileBaseCardWidth + TileBaseHorizontalMargin);

            // Only shrink column count when cards would be too narrow — never bump for max zoom,
            // so x6 always stays at 3 columns even on ultrawide screens.
            while (columns > 1 && CardWidthFor(columns) < TileMinCardWidth)
                columns--;

            var width = Math.Max(160.0, Math.Floor(CardWidthFor(columns)) - 1);
            TileCardWidth = width;
            ZoomLevel = Math.Max(TileMinZoom, width / TileBaseCardWidth);
        }

        private double _iconsAvailableWidth;
        public double IconsAvailableWidth
        {
            get => _iconsAvailableWidth;
            set
            {
                if (Math.Abs(_iconsAvailableWidth - value) < 0.5)
                    return;
                _iconsAvailableWidth = value;
                RecalculateIconsLayout();
            }
        }

        private double _iconCardWidth = IconBaseCardWidth;
        public double IconCardWidth
        {
            get => _iconCardWidth;
            private set => SetProperty(ref _iconCardWidth, value);
        }

        private const double IconBaseCardWidth = 200.0;
        private const double IconBaseHorizontalMargin = 12.0; // card margin '6,14,6,6' => 6 + 6 horizontally
        private const double IconMinCardWidth = 176.0;

        private void RecalculateIconsLayout()
        {
            var available = _iconsAvailableWidth;
            if (available < 100)
            {
                IconCardWidth = IconBaseCardWidth;
                return;
            }

            // Icons cards are much smaller than Tiles, so use a gentler column mapping:
            // x1 = 11 columns, x6 = 6 columns (Tiles' "9 - step" would blow up these compact cards too much).
            var columns = 12 - _tileSizeStep;

            double CardWidthFor(int cols) =>
                (available / cols) * IconBaseCardWidth / (IconBaseCardWidth + IconBaseHorizontalMargin);

            while (columns > 1 && CardWidthFor(columns) < IconMinCardWidth)
                columns--;

            var width = Math.Max(IconMinCardWidth, Math.Floor(CardWidthFor(columns)) - 1);
            IconCardWidth = width;
        }

        private bool _isAddEmployeeDialogOpen;
        public bool IsAddEmployeeDialogOpen
        {
            get => _isAddEmployeeDialogOpen;
            set => SetProperty(ref _isAddEmployeeDialogOpen, value);
        }

        private AddEmployeeWizardViewModel? _addEmployeeVm;
        public AddEmployeeWizardViewModel? AddEmployeeVm
        {
            get => _addEmployeeVm;
            set => SetProperty(ref _addEmployeeVm, value);
        }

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

        private bool _isDeleteConfirmOpen;
        public bool IsDeleteConfirmOpen
        {
            get => _isDeleteConfirmOpen;
            set => SetProperty(ref _isDeleteConfirmOpen, value);
        }

        private EmployeeModels.EmployeeSummary? _employeeToDelete;
        public EmployeeModels.EmployeeSummary? EmployeeToDelete
        {
            get => _employeeToDelete;
            set => SetProperty(ref _employeeToDelete, value);
        }

        public EmployeesViewModel(
            EmployerCompany? company,
            EmployeeService? employeeService = null,
            AddEmployeeWizardViewModelFactory? addEmployeeWizardViewModelFactory = null,
            NavigationService? navigationService = null,
            CurrentProfileService? currentProfileService = null,
            ProfileAuthService? profileAuthService = null,
            RecentlyDeletedService? recentlyDeletedService = null,
            AppSettingsService? appSettingsService = null,
            DocumentLocalizationService? documentLocalizationService = null,
            EmployeeDetailsViewModelFactory? employeeDetailsViewModelFactory = null,
            ActivityLogService? activityLogService = null,
            TemplateService? templateService = null,
            DocumentGenerationService? documentGenerationService = null,
            TagCatalogService? tagCatalogService = null,
            GeminiApiService? geminiApiService = null,
            CompanyService? companyService = null,
            SyncEventService? syncEventService = null,
            bool showAllCompanies = false)
        {
            _company = company;
            _companyService = companyService;
            _showAllCompanies = showAllCompanies;
            _navigationService = navigationService ?? throw new InvalidOperationException("NavigationService is not initialized.");
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _addEmployeeWizardViewModelFactory = addEmployeeWizardViewModelFactory ?? throw new InvalidOperationException("AddEmployeeWizardViewModelFactory is not initialized.");
            _currentProfileService = currentProfileService ?? throw new InvalidOperationException("CurrentProfileService is not initialized.");
            _profileAuthService = profileAuthService ?? throw new InvalidOperationException("ProfileAuthService is not initialized.");
            _recentlyDeletedService = recentlyDeletedService ?? throw new InvalidOperationException("RecentlyDeletedService is not initialized.");
            _appSettingsService = appSettingsService ?? throw new InvalidOperationException("AppSettingsService is not initialized.");
            _documentLocalizationService = documentLocalizationService ?? throw new InvalidOperationException("DocumentLocalizationService is not initialized.");
            _employeeDetailsViewModelFactory = employeeDetailsViewModelFactory ?? throw new InvalidOperationException("EmployeeDetailsViewModelFactory is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _templateService = templateService ?? throw new InvalidOperationException("TemplateService is not initialized.");
            _documentGenerationService = documentGenerationService ?? throw new InvalidOperationException("DocumentGenerationService is not initialized.");
            _tagCatalogService = tagCatalogService ?? throw new InvalidOperationException("TagCatalogService is not initialized.");
            _geminiApiService = geminiApiService ?? throw new InvalidOperationException("GeminiApiService is not initialized.");
            _syncEventService = syncEventService;
            if (_syncEventService != null)
                _syncEventService.SyncEventReceived += OnSyncEventReceived;
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchDebounceTimer.Tick += OnSearchDebounceTick;
            _sortField = _appSettingsService.Settings.EmployeeSortField ?? "Name";
            if (string.Equals(_sortField, "Problems", StringComparison.OrdinalIgnoreCase))
                _sortField = "Name";
            _sortAscending = _appSettingsService.Settings.EmployeeSortAscending;
            _viewMode = _showAllCompanies ? "Tiles" : _appSettingsService.Settings.EmployeeViewMode ?? "List";
            _tileSizeStep = Math.Max(1, Math.Min(6, _appSettingsService.Settings.EmployeeTileSizeStep));
            IsCompanySelected = _company != null;

            GoBackCommand = new RelayCommand(o => _navigationService.NavigateTo<MainViewModel>());
            AddEmployeeCommand = new RelayCommand(o =>
            {
                try
                {
                    if (_company == null) return;
                    if (!PolicyService.CanAccessCompany(_company)) return;
                    if (!PolicyService.RequireCanEditCompany(_company, "Додати працівника")) return;
                    if (!PolicyService.EnsureWriteAllowed("Додати працівника"))
                        return;

                    CleanupAddEmployeeVm();
                    AddEmployeeVm = _addEmployeeWizardViewModelFactory.Create(_company);
                    AddEmployeeVm.RequestClose += OnAddEmployeeClose;
                    IsAddEmployeeDialogOpen = true;
                }
                catch (Exception ex)
                {
                    var errTitle = Application.Current?.TryFindResource("TitleError") as string ?? "Error";
                    var errFmt = Application.Current?.TryFindResource("MsgErrorGeneric") as string ?? "Error: {0}";
                    AppMessageBox.Show(string.Format(errFmt, ex.Message), errTitle, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                }
            });

            CloseAddEmployeeDialogCommand = new RelayCommand(o =>
            {
                IsAddEmployeeDialogOpen = false;
                CleanupAddEmployeeVm();
            });
            SelectCompanyCommand = new RelayCommand(o => _navigationService.NavigateTo<MainViewModel>());
            ToggleCompanyDropdownCommand = new RelayCommand(o =>
            {
                if (!IsCompanyDropdownOpen)
                {
                    OnPropertyChanged(nameof(CompanyDropdownItems));
                    OnPropertyChanged(nameof(HasCompanyDropdownItems));
                }
                IsCompanyDropdownOpen = !IsCompanyDropdownOpen;
            });
            SwitchCompanyCommand = new RelayCommand(o =>
            {
                IsCompanyDropdownOpen = false;
                if (o is not EmployerCompany target)
                    return;
                if (_company != null && target.Id == _company.Id)
                    return;
                if (!PolicyService.CanAccessCompany(target))
                    return;

                if (_companyService != null)
                    _companyService.SelectedCompany = target;

                _navigationService.NavigateTo(new EmployeesViewModel(
                    target,
                    _employeeService,
                    _addEmployeeWizardViewModelFactory,
                    _navigationService,
                    _currentProfileService,
                    _profileAuthService,
                    _recentlyDeletedService,
                    _appSettingsService,
                    _documentLocalizationService,
                    _employeeDetailsViewModelFactory,
                    _activityLogService,
                    _templateService,
                    _documentGenerationService,
                    _tagCatalogService,
                    _geminiApiService,
                    _companyService,
                    _syncEventService));
            }, o => o is EmployerCompany);
            OpenEmployeeCommand = new RelayCommand(o => OpenEmployee(o as EmployeeModels.EmployeeSummary), o => o is EmployeeModels.EmployeeSummary);
            EditEmployeeCommand = new RelayCommand(o => EditEmployee(o as EmployeeModels.EmployeeSummary), o => o is EmployeeModels.EmployeeSummary);
            DeleteEmployeeCommand = new RelayCommand(o => AskDeleteEmployee(o as EmployeeModels.EmployeeSummary), o => o is EmployeeModels.EmployeeSummary);
            ConfirmDeleteCommand = new AsyncRelayCommand(_ => ConfirmDeleteAsync());
            CancelDeleteCommand = new RelayCommand(o => IsDeleteConfirmOpen = false);

            OpenEmployeeFolderCommand = new RelayCommand(o =>
            {
                if (o is EmployeeModels.EmployeeSummary emp && !string.IsNullOrEmpty(emp.EmployeeFolder))
                {
                    if (!CanAccessEmployee(emp)) return;
                    try { ServerExplorer.OpenFolder(emp.EmployeeFolder); }
                    catch (Exception ex) { LoggingService.LogWarning("EmployeesViewModel.OpenFolder", ex.Message); }
                }
            }, o => o is EmployeeModels.EmployeeSummary);

            OpenEmployeeDocumentCommand = new RelayCommand(
                o =>
                {
                    if (o is Tuple<EmployeeModels.EmployeeSummary, string> request)
                        OpenEmployeeDocument(request.Item1, request.Item2);
                },
                o => o is Tuple<EmployeeModels.EmployeeSummary, string>);

            ExportToExcelCommand = new AsyncRelayCommand(_ => ExportToExcelAsync(), _ => _allEmployees.Count > 0);

            ToggleSelectionModeCommand = new RelayCommand(o =>
            {
                IsSelectionMode = !IsSelectionMode;
                if (!IsSelectionMode)
                    ClearSelection();
            });

            SelectAllCommand = new RelayCommand(o =>
            {
                if (AreAllSelected)
                {
                    ClearSelection();
                    return;
                }

                foreach (var e in Employees) e.IsSelected = true;
                UpdateSelectedCount();
            });

            DeselectAllCommand = new RelayCommand(o =>
            {
                ClearSelection();
                IsSelectionMode = false;
            });

            BatchGenerateCommand = new RelayCommand(o => OpenBatchGenerate(), o => HasSelection && _company != null);
            CloseBatchGenerateCommand = new RelayCommand(o => CloseBatchGenerate());
            BatchGenerateFromTemplateCommand = new AsyncRelayCommand(o => BatchGenerateAsync(o as TemplateEntry));
            BatchGenerateToFolderCommand = new AsyncRelayCommand(o => BatchGenerateToFolderAsync(o as TemplateEntry));
            OpenBatchAIValidationCommand = new RelayCommand(o => OpenBatchAIValidation(), o => Employees.Count > 0);
            CloseBatchAIValidationCommand = new RelayCommand(o =>
            {
                if (!IsBatchAIValidationRunning)
                    IsBatchAIValidationOpen = false;
            });
            StartBatchAIValidationCommand = new AsyncRelayCommand(_ => RunBatchAIValidationAsync(), _ => !IsBatchAIValidationRunning);
            CancelBatchAIValidationCommand = new RelayCommand(o => _batchAICts?.Cancel(), _ => IsBatchAIValidationRunning);
            ApplyBatchAISuggestionCommand = new AsyncRelayCommand(
                async o =>
                {
                    if (o is BatchAIValidationResultItem item)
                        await ApplyBatchAISuggestionAsync(item);
                },
                o => o is BatchAIValidationResultItem item && item.CanApply && !item.IsApplied && !IsBatchAIValidationRunning);
            OpenBatchAIDocumentCommand = new RelayCommand(
                o =>
                {
                    if (o is BatchAIValidationResultItem item)
                        OpenBatchAIDocument(item);
                },
                o => o is BatchAIValidationResultItem item && item.CanOpenDocument);
            ShowBatchAIOptionsCommand = new RelayCommand(o => ShowBatchAIOptions = true, _ => !IsBatchAIValidationRunning);

            SortByCommand = new RelayCommand(o => ApplyEmployeeSort(o as string, null));
            SetSortDirectionCommand = new RelayCommand(o =>
            {
                var ascending = string.Equals(o as string, "asc", StringComparison.OrdinalIgnoreCase);
                ApplyEmployeeSort(null, ascending);
            });

            SetViewModeCommand = new RelayCommand(o => ViewMode = o as string ?? "List");
            FilterByStatCommand = new RelayCommand(o => StatFilter = o as string ?? "all");
            ClearFiltersCommand = new RelayCommand(o =>
            {
                SearchQuery = string.Empty;
                StatFilter = "all";
            });
            OpenDocumentPackageDialogCommand = new AsyncRelayCommand(_ => OpenDocumentPackageDialogAsync());
            CloseDocumentPackageDialogCommand = new RelayCommand(_ => CloseDocumentPackageDialog());
            OpenDocumentPackageEmployeeCommand = new RelayCommand(
                o => OpenEmployeeFromDocumentPackage(o as DocumentPackageStatRow),
                o => o is DocumentPackageStatRow);

            _ = LoadEmployeesAsync();
        }

        private void ApplyEmployeeSort(string? field, bool? ascending)
        {
            if (!string.IsNullOrWhiteSpace(field)
                && !string.Equals(SortField, field, StringComparison.OrdinalIgnoreCase))
            {
                SortField = field;
                SortAscending = true;
            }

            if (ascending.HasValue)
                SortAscending = ascending.Value;

            _appSettingsService.Settings.EmployeeSortField = SortField;
            _appSettingsService.Settings.EmployeeSortAscending = SortAscending;
            _appSettingsService.SaveSettings();
            ApplyFilter();
        }

        public IReadOnlyDictionary<string, double> EmployeeTableColumnWidths =>
            _appSettingsService.Settings.EmployeeTableColumnWidths;

        public void SaveEmployeeTableColumnWidths(Dictionary<string, double> widths)
        {
            _appSettingsService.Settings.EmployeeTableColumnWidths = widths;
            _appSettingsService.SaveSettings();
        }

        private async Task LoadEmployeesAsync()
        {
            var generation = ++_loadGeneration;
            CancelEmployeeListRebuild();
            IsLoading = true;
            IsEmployeeListReady = false;
            StatusMessage = LoadingMessage;
            await Dispatcher.Yield(DispatcherPriority.Render);

            try
            {
                if (_showAllCompanies)
                {
                    var companyNames = _companyService?.VisibleCompanies
                        .Where(PolicyService.CanAccessCompany)
                        .Select(company => company.Name)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .ToList() ?? new List<string>();
                    var allResult = await Task.Run(() => LoadAllVisibleCompanyEmployees(companyNames));
                    if (generation != _loadGeneration)
                        return;

                    SetAllEmployees(allResult.Employees);
                    _lastStatus = allResult.Status;
                    IsError = allResult.Status == "LoadError";
                    if (generation != _loadGeneration)
                        return;

                    var allListReady = await RebuildEmployeeListAsync();
                    if (generation != _loadGeneration)
                        return;

                    if (allListReady && HasVisibleEmployees)
                        StatusMessage = string.Empty;

                    await Dispatcher.Yield(DispatcherPriority.Render);
                    if (generation != _loadGeneration)
                        return;

                    RefreshStats();
                    return;
                }

                if (_company == null)
                {
                    SetAllEmployees(new List<EmployeeModels.EmployeeSummary>());
                    Employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
                    HasEmployees = false;
                    HasVisibleEmployees = false;
                    IsError = false;
                    StatusMessage = GetString("MsgEmployeesSelectCompany") ?? "Please select a company.";
                    return;
                }

                if (!PolicyService.CanAccessCompany(_company))
                {
                    SetAllEmployees(new List<EmployeeModels.EmployeeSummary>());
                    Employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
                    HasEmployees = false;
                    HasVisibleEmployees = false;
                    IsError = false;
                    StatusMessage = GetString("MsgEmployeesEmpty") ?? "No employees yet.";
                    return;
                }

                var companyName = _company.Name;
                var result = await Task.Run(() => _employeeService.GetEmployeesForFirmWithStatus(companyName));
                if (generation != _loadGeneration || !string.Equals(_company?.Name, companyName, StringComparison.OrdinalIgnoreCase))
                    return;

                SetAllEmployees(result.Employees);
                _lastStatus = result.Status;
                IsError = result.Status == "LoadError";
                var listReady = await RebuildEmployeeListAsync();
                if (generation != _loadGeneration || !string.Equals(_company?.Name, companyName, StringComparison.OrdinalIgnoreCase))
                    return;

                if (listReady && HasVisibleEmployees)
                    StatusMessage = GetStatusMessage(result.Status);
                await Dispatcher.Yield(DispatcherPriority.Render);
                if (generation != _loadGeneration || !string.Equals(_company?.Name, companyName, StringComparison.OrdinalIgnoreCase))
                    return;

                RefreshStats();
            }
            catch (Exception ex)
            {
                if (generation != _loadGeneration)
                    return;

                LoggingService.LogError("EmployeesViewModel.LoadEmployeesAsync", ex);
                SetAllEmployees(new List<EmployeeModels.EmployeeSummary>());
                Employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
                HasEmployees = false;
                HasVisibleEmployees = false;
                IsError = true;
                StatusMessage = GetString("MsgEmployeesLoadError") ?? "Failed to load employees.";
            }
            finally
            {
                if (generation == _loadGeneration)
                {
                    IsLoading = false;
                    IsEmployeeListReady = true;
                }
            }
        }

        private (List<EmployeeModels.EmployeeSummary> Employees, string Status) LoadAllVisibleCompanyEmployees(IReadOnlyList<string> companyNames)
        {
            if (companyNames.Count == 0)
                return (new List<EmployeeModels.EmployeeSummary>(), "NoEmployees");

            var allEmployees = new List<EmployeeModels.EmployeeSummary>();
            var statuses = new List<string>();

            foreach (var companyName in companyNames)
            {
                try
                {
                    var result = _employeeService.GetEmployeesForFirmWithStatus(companyName);
                    statuses.Add(result.Status);

                    foreach (var employee in result.Employees)
                    {
                        if (string.IsNullOrWhiteSpace(employee.FirmName))
                            employee.FirmName = companyName;
                        allEmployees.Add(employee);
                    }
                }
                catch (Exception ex)
                {
                    statuses.Add("LoadError");
                    LoggingService.LogWarning("EmployeesViewModel.LoadAllVisibleCompanyEmployees",
                        $"Failed to load employees for '{companyName}': {ex.Message}");
                }
            }

            var status = allEmployees.Count > 0
                ? "Ok"
                : statuses.Any(status => status == "LoadError")
                    ? "LoadError"
                    : "NoEmployees";

            return (allEmployees, status);
        }

        private string DocRes(string key) =>
            _documentLocalizationService.Get(key);

        private string? GetString(string key)
        {
            return Application.Current?.TryFindResource(key) as string;
        }

        private string GetStatusMessage(string status)
        {
            if (status == "RootFolderNotSet")
                return GetString("MsgEmployeesRootMissing") ?? "Root folder is not configured.";
            if (status == "EmployeesFolderMissing")
                return GetString("MsgEmployeesFolderMissing") ?? "Employees folder not found.";
            if (status == "NoEmployees")
                return GetString("MsgEmployeesEmpty") ?? "No employees yet.";
            if (status == "LoadError")
                return GetString("MsgEmployeesLoadError") ?? "Failed to load employees.";
            return string.Empty;
        }

        private void ApplyFilter()
        {
            _ = RebuildEmployeeListAsync();
        }

        private void CancelEmployeeListRebuild()
        {
            _filterCts?.Cancel();
        }

        // One list rebuild for both firm load and search. A newer load or keystroke
        // cancels the previous fill so the two cannot append into the same collection.
        private Task<bool> RebuildEmployeeListAsync()
        {
            _filterCts?.Cancel();
            _filterCts = new CancellationTokenSource();
            return FillEmployeeListAsync(_filterCts.Token);
        }

        private async Task<bool> FillEmployeeListAsync(CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return false;

            HasEmployees = _allEmployees.Count > 0;

            if (_allEmployees.Count == 0)
            {
                Employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
                HasVisibleEmployees = false;
                return true;
            }

            var query = SearchQuery?.Trim() ?? string.Empty;
            var list = BuildFilteredEmployees();
            if (token.IsCancellationRequested)
                return false;

            Employees = new ObservableCollection<EmployeeModels.EmployeeSummary>();
            UpdateFilteredState(list.Count, query);

            const int batchSize = 48;
            for (var index = 0; index < list.Count; index += batchSize)
            {
                if (token.IsCancellationRequested)
                    return false;

                foreach (var employee in list.Skip(index).Take(batchSize))
                    Employees.Add(employee);

                if (index + batchSize < list.Count)
                    await Dispatcher.Yield(DispatcherPriority.Background);
            }

            if (token.IsCancellationRequested)
                return false;

            UpdateSelectedCount();
            NotifyActiveViewEmployeesChanged();
            ScheduleThumbnailPreload(list);
            return true;
        }

        private void ScheduleThumbnailPreload(IReadOnlyList<EmployeeModels.EmployeeSummary> employees)
        {
            _thumbnailPreloadCts?.Cancel();
            _thumbnailPreloadCts?.Dispose();
            _thumbnailPreloadCts = new CancellationTokenSource();
            var token = _thumbnailPreloadCts.Token;

            // Must match the ConverterParameter used by each view's <Image> binding in
            // EmployeesView.xaml, otherwise the preload warms the wrong cache key and the
            // first switch to that view has to decode every photo synchronously instead.
            var decodeWidth = ViewMode switch
            {
                "Icons" => 200,
                "List" => 96,
                "Tiles" => 200,
                _ => 128
            };

            var paths = employees
                .Where(employee => employee.HasPhoto && !string.IsNullOrWhiteSpace(employee.PhotoPath))
                .Select(employee => employee.PhotoPath);

            _ = Task.Run(async () =>
            {
                try
                {
                    await ThumbnailPathConverter.PreloadAsync(paths, decodeWidth, token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("EmployeesViewModel.ScheduleThumbnailPreload", ex.Message);
                }
            }, token);
        }

        private List<EmployeeModels.EmployeeSummary> BuildFilteredEmployees()
        {
            var query = SearchQuery?.Trim() ?? string.Empty;
            List<EmployeeModels.EmployeeSummary> list;

            IEnumerable<EmployeeModels.EmployeeSummary> source = _allEmployees;
            if (PolicyService.IsCompanyDataScopeRestricted)
                source = source.Where(CanAccessEmployee);

            if (_statFilter == "problems")
                source = source.Where(e => HasExpiringDocs(e));
            else if (_statFilter == "new")
                source = source.Where(e => IsThisMonth(e));

            if (string.IsNullOrEmpty(query))
            {
                list = source.ToList();
            }
            else
            {
                list = source.Where(e =>
                    (!string.IsNullOrEmpty(e.FullName) && e.FullName.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.FirmName) && e.FirmName.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.PassportNumber) && e.PassportNumber.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.VisaNumber) && e.VisaNumber.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(e.InsuranceNumber) && e.InsuranceNumber.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    PhoneSearchHelper.MatchesPhone(e.Phone, query)
                ).ToList();
            }

            list = SortField switch
            {
                "Name" => SortAscending
                    ? list.OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase).ToList()
                    : list.OrderByDescending(e => e.FullName, StringComparer.CurrentCultureIgnoreCase).ToList(),
                "StartDate" => SortAscending
                    ? list.OrderBy(e => GetParsedStartDate(e) ?? DateTime.MaxValue).ToList()
                    : list.OrderByDescending(e => GetParsedStartDate(e) ?? DateTime.MinValue).ToList(),
                "Status" => SortAscending
                    ? list.OrderBy(e => e.Status ?? string.Empty).ToList()
                    : list.OrderByDescending(e => e.Status ?? string.Empty).ToList(),
                _ => list
            };

            return list;
        }

        private void UpdateFilteredState(int visibleCount, string query)
        {
            HasVisibleEmployees = visibleCount > 0;

            if (!HasVisibleEmployees)
            {
                StatusMessage = string.IsNullOrEmpty(query) && StatFilter == "all"
                    ? GetStatusMessage(_lastStatus)
                    : (GetString("MsgEmployeesSearchEmpty") ?? "No employees found.");
            }
            else
            {
                StatusMessage = string.IsNullOrEmpty(query) ? GetStatusMessage(_lastStatus) : string.Empty;
            }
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

        private void OnAddEmployeeClose()
        {
            IsAddEmployeeDialogOpen = false;
            CleanupAddEmployeeVm();
            _ = LoadEmployeesAsync();
        }

        private void CleanupAddEmployeeVm()
        {
            if (AddEmployeeVm != null)
                AddEmployeeVm.RequestClose -= OnAddEmployeeClose;
        }

        private void OnDetailsClose()
        {
            IsEmployeeDetailsOpen = false;
            if (!_restoreDocumentPackageDialog)
                return;

            _restoreDocumentPackageDialog = false;
            IsDocumentPackageDialogOpen = true;
            _ = RefreshDocumentPackageStatsAsync();
        }

        private void OnDetailsDataChanged(EmployeeModels.EmployeeDataChangedEventArgs e)
        {
            if (e.RequiresListReload || string.IsNullOrWhiteSpace(e.EmployeeFolder))
            {
                _ = LoadEmployeesAsync();
                return;
            }

            _ = PatchEmployeeInListAsync(e);
        }

        private async Task PatchEmployeeInListAsync(EmployeeModels.EmployeeDataChangedEventArgs e)
        {
            try
            {
                var firmName = !string.IsNullOrWhiteSpace(e.FirmName)
                    ? e.FirmName
                    : (_company?.Name ?? string.Empty);

                var updated = await Task.Run(() =>
                    _employeeService.TryBuildEmployeeSummary(firmName, e.EmployeeFolder));

                if (updated == null)
                {
                    await LoadEmployeesAsync();
                    return;
                }

                var applied = false;
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    applied = TryApplyEmployeeSummaryPatch(updated, e);
                });

                if (!applied)
                    await LoadEmployeesAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeesViewModel.PatchEmployeeInListAsync", ex.Message);
                await LoadEmployeesAsync();
            }
        }

        private bool TryApplyEmployeeSummaryPatch(
            EmployeeModels.EmployeeSummary updated,
            EmployeeModels.EmployeeDataChangedEventArgs e)
        {
            var existing = FindEmployeeInList(e.EmployeeFolder, e.UniqueId);
            if (existing == null)
                return false;

            var previousFullName = existing.FullName;
            var previousStartDate = existing.StartDate;
            var previousStatus = existing.Status;
            var wasSelected = existing.IsSelected;

            existing.ApplyFrom(updated);
            existing.IsSelected = wasSelected;

            RefreshStats();

            var query = SearchQuery?.Trim() ?? string.Empty;
            var needsFilterRebuild =
                !string.IsNullOrEmpty(query)
                || !string.Equals(StatFilter, "all", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(SortField, "Name", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(previousFullName, existing.FullName, StringComparison.OrdinalIgnoreCase))
                || (string.Equals(SortField, "StartDate", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(previousStartDate, existing.StartDate, StringComparison.Ordinal))
                || (string.Equals(SortField, "Status", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(previousStatus, existing.Status, StringComparison.OrdinalIgnoreCase));

            if (needsFilterRebuild)
                ApplyFilter();
            else
                NotifyActiveViewEmployeesChanged();

            return true;
        }

        private EmployeeModels.EmployeeSummary? FindEmployeeInList(string? employeeFolder, string? uniqueId)
        {
            if (!string.IsNullOrWhiteSpace(employeeFolder))
            {
                var byFolder = _allEmployees.FirstOrDefault(emp =>
                    string.Equals(emp.EmployeeFolder, employeeFolder, StringComparison.OrdinalIgnoreCase));
                if (byFolder != null)
                    return byFolder;
            }

            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                return _allEmployees.FirstOrDefault(emp =>
                    string.Equals(emp.UniqueId, uniqueId, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        private void OnSyncEventReceived(object? sender, SyncEventReceivedEventArgs e)
        {
            if (!string.Equals(e.Record.Type, "EmployeeCreated", StringComparison.OrdinalIgnoreCase))
                return;

            var affectsThisView = _showAllCompanies
                || (_company != null && string.Equals(_company.Name, e.Record.FirmName, StringComparison.OrdinalIgnoreCase));
            if (!affectsThisView)
                return;
            if (PolicyService.IsCompanyDataScopeRestricted)
            {
                var company = FindCompanyByName(e.Record.FirmName);
                if (company != null && !PolicyService.CanAccessCompany(company))
                    return;
            }

            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                StatusMessage = string.Format(GetString("MsgEmployeeSyncAddedFmt") ?? "Оновлено: додано {0}", e.Record.EmployeeName);
                _ = LoadEmployeesAsync();
            }), DispatcherPriority.Background);
        }

        private void OpenEmployee(EmployeeModels.EmployeeSummary? employee)
        {
            _restoreDocumentPackageDialog = false;
            var firmName = ResolveEmployeeFirmName(employee);
            if (employee == null || string.IsNullOrWhiteSpace(firmName)) return;
            if (!CanAccessEmployee(employee)) return;
            CleanupDetailsVm();
            EmployeeDetailsVm = _employeeDetailsViewModelFactory.Create(
                firmName,
                employee.EmployeeFolder,
                _employeeService,
                employeeId: employee.UniqueId,
                bulkUpdateTargets: BuildBulkUpdateTargets(employee));
            EmployeeDetailsVm.RequestClose += OnDetailsClose;
            EmployeeDetailsVm.DataChanged += OnDetailsDataChanged;
            IsEmployeeDetailsOpen = true;
        }

        private void EditEmployee(EmployeeModels.EmployeeSummary? employee)
        {
            if (!PolicyService.EnsureWriteAllowed("Редагувати працівника"))
                return;
            var firmName = ResolveEmployeeFirmName(employee);
            if (employee == null || string.IsNullOrWhiteSpace(firmName)) return;
            if (!CanAccessEmployee(employee)) return;
            if (!CanEditEmployee(employee)) return;
            CleanupDetailsVm();
            EmployeeDetailsVm = _employeeDetailsViewModelFactory.Create(
                firmName,
                employee.EmployeeFolder,
                _employeeService,
                employeeId: employee.UniqueId,
                bulkUpdateTargets: BuildBulkUpdateTargets(employee));
            EmployeeDetailsVm.RequestClose += OnDetailsClose;
            EmployeeDetailsVm.DataChanged += OnDetailsDataChanged;
            EmployeeDetailsVm.IsEditMode = true;
            EmployeeDetailsVm.TabIndex = 1;
            IsEmployeeDetailsOpen = true;
        }

        private List<EmployeeBulkUpdateTarget> BuildBulkUpdateTargets(EmployeeModels.EmployeeSummary current)
        {
            if (!IsSelectionMode)
                return new List<EmployeeBulkUpdateTarget>();

            return _allEmployees
                .Where(employee => employee.IsSelected
                    && !string.IsNullOrWhiteSpace(employee.EmployeeFolder)
                    && !string.Equals(employee.UniqueId, current.UniqueId, StringComparison.OrdinalIgnoreCase))
                .Select(employee => new EmployeeBulkUpdateTarget
                {
                    EmployeeFolder = employee.EmployeeFolder,
                    UniqueId = employee.UniqueId,
                    FullName = employee.FullName
                })
                .ToList();
        }

        private string ResolveEmployeeFirmName(EmployeeModels.EmployeeSummary? employee)
        {
            if (_company != null)
                return _company.Name;

            return employee?.FirmName ?? string.Empty;
        }

        private bool CanAccessEmployee(EmployeeModels.EmployeeSummary? employee)
        {
            var firmName = ResolveEmployeeFirmName(employee);
            if (employee == null || string.IsNullOrWhiteSpace(firmName))
                return false;

            var company = FindCompanyByName(firmName);
            if (company != null)
                return PolicyService.CanAccessCompany(company);

            return PolicyService.CanAccessEmployer(null, firmName, null);
        }

        private bool CanEditEmployee(EmployeeModels.EmployeeSummary? employee)
        {
            var firmName = ResolveEmployeeFirmName(employee);
            if (employee == null || string.IsNullOrWhiteSpace(firmName))
                return false;

            var company = FindCompanyByName(firmName);
            if (company != null)
                return PolicyService.RequireCanEditCompany(company, "Редагувати працівника");

            return PolicyService.CanEditEmployer(null, firmName, null);
        }

        private void OpenEmployeeDocument(EmployeeModels.EmployeeSummary? employee, string documentType)
        {
            if (employee == null || string.IsNullOrWhiteSpace(employee.EmployeeFolder))
                return;

            if (!CanAccessEmployee(employee))
                return;

            try
            {
                var data = _employeeService.LoadEmployeeData(employee.EmployeeFolder);
                if (data == null)
                    return;

                var document = GetBatchDocumentInfo(employee.EmployeeFolder, data, documentType);
                if (string.IsNullOrWhiteSpace(document.FilePath) || !File.Exists(document.FilePath))
                {
                    ToastService.Instance.Warning(string.Format(GetString("MsgDocumentFileNotFoundFmt") ?? "{0}: файл не знайдено", document.Name));
                    return;
                }

                ServerExplorer.OpenFile(document.FilePath);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeesViewModel.OpenEmployeeDocument", ex.Message);
                ToastService.Instance.Warning(string.Format(GetString("MsgOpenDocumentFailedFmt") ?? "Не вдалося відкрити документ: {0}", ex.Message));
            }
        }

        private EmployerCompany? FindCompanyByName(string firmName)
        {
            return _companyService?.Companies?.FirstOrDefault(company =>
                string.Equals(company.Name, firmName, StringComparison.OrdinalIgnoreCase));
        }

        private void AskDeleteEmployee(EmployeeModels.EmployeeSummary? employee)
        {
            if (!PolicyService.EnsureWriteAllowed("Видалити працівника"))
                return;
            if (employee == null) return;
            if (!CanAccessEmployee(employee)) return;
            if (!CanEditEmployee(employee)) return;
            EmployeeToDelete = employee;
            IsDeleteConfirmOpen = true;
        }

        private async System.Threading.Tasks.Task ConfirmDeleteAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Видалити працівника"))
                return;
            if (EmployeeToDelete == null) return;
            if (!CanAccessEmployee(EmployeeToDelete)) return;
            if (!CanEditEmployee(EmployeeToDelete)) return;

            var currentProfile = _currentProfileService.CurrentProfile;
            if (currentProfile == null || string.IsNullOrWhiteSpace(currentProfile.ClientId))
            {
                AppMessageBox.Show(
                    GetString("ConfirmPasswordNoProfile") ?? "User profile was not found. Deletion is blocked.",
                    GetString("ConfirmPasswordTitle") ?? "Confirm password",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var passwordDialog = new ConfirmPasswordWindow
            {
                Owner = Application.Current?.MainWindow
            };

            var confirmed = passwordDialog.ShowDialog() == true && passwordDialog.IsConfirmed;
            if (!confirmed)
                return;

            var authResult = await _profileAuthService.AuthenticateAsync(currentProfile.ClientId, passwordDialog.EnteredPassword);
            if (!authResult.Success)
            {
                AppMessageBox.Show(
                    GetString("ConfirmPasswordFailed") ?? "Wrong password.",
                    GetString("ConfirmPasswordTitle") ?? "Confirm password",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var employee = EmployeeToDelete;

            var recycleResult = _recentlyDeletedService.MoveEmployeeToRecentlyDeleted(employee);
            if (!recycleResult.Success)
            {
                AppMessageBox.Show(
                    string.Format(GetString("RecentlyDeletedMoveFailed") ?? "Failed to move employee to Recently Deleted: {0}", recycleResult.Message),
                    GetString("TitleError") ?? "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            _activityLogService.Log(
                "EmployeeMovedToRecentlyDeleted",
                "Employee",
                employee.FirmName,
                employee.FullName,
                string.Format(GetString("RecentlyDeletedActionMovedDescription") ?? "Employee {0} was moved to Recently Deleted.", employee.FullName),
                employeeFolder: recycleResult.Item?.DeletedEmployeeFolder ?? string.Empty);

            IsDeleteConfirmOpen = false;
            EmployeeToDelete = null;
            await LoadEmployeesAsync();
            ToastService.Instance.Success(string.Format(
                GetString("RecentlyDeletedMoveSuccess") ?? "Employee {0} was moved to Recently Deleted.",
                employee.FullName));
        }

        private void RefreshStats()
        {
            TotalCount = _allEmployees.Count;
            ProblemsCount = _allEmployees.Count(e => HasExpiringDocs(e));
            NewThisMonth = _allEmployees.Count(e => IsThisMonth(e));
            _ = RefreshDocumentPackageStatsAsync();
        }

        private async Task RefreshDocumentPackageStatsAsync()
        {
            var employeesSnapshot = _allEmployees.ToList();
            var generation = _loadGeneration;

            var result = await Task.Run(() => BuildDocumentPackageStats(employeesSnapshot));
            if (generation != _loadGeneration)
                return;

            HasDocumentPackageStat = result.HasPackage;
            DocumentPackagePercent = result.Percent;
            var chosen = SelectedDocumentPackageRow;
            DocumentPackageStatRows = new ObservableCollection<DocumentPackageStatRow>(result.Rows);
            SelectedDocumentPackageRow = DocumentPackageStatRow.Same(result.Rows, chosen);
        }

        private void CloseDocumentPackageDialog()
        {
            _restoreDocumentPackageDialog = false;
            IsDocumentPackageDialogOpen = false;
        }

        private async Task OpenDocumentPackageDialogAsync()
        {
            await RefreshDocumentPackageStatsAsync();
            if (!HasDocumentPackageStat)
                return;
            SelectedDocumentPackageRow = DocumentPackageStatRows.FirstOrDefault();
            IsDocumentPackageDialogOpen = true;
        }

        private void OpenEmployeeFromDocumentPackage(DocumentPackageStatRow? row)
        {
            if (row == null)
                return;

            var employee = _allEmployees.FirstOrDefault(e =>
                (!string.IsNullOrWhiteSpace(row.UniqueId)
                 && string.Equals(e.UniqueId, row.UniqueId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(row.EmployeeFolder)
                    && string.Equals(e.EmployeeFolder, row.EmployeeFolder, StringComparison.OrdinalIgnoreCase)));

            if (employee == null)
                return;

            IsDocumentPackageDialogOpen = false;
            OpenEmployee(employee);
            if (!IsEmployeeDetailsOpen)
            {
                IsDocumentPackageDialogOpen = true;
                return;
            }

            _restoreDocumentPackageDialog = true;
            if (EmployeeDetailsVm != null && EmployeeDetailsVm.HasDocumentPackage)
                EmployeeDetailsVm.TabIndex = 4;
        }

        private (bool HasPackage, int Percent, List<DocumentPackageStatRow> Rows) BuildDocumentPackageStats(
            IReadOnlyList<EmployeeModels.EmployeeSummary> employees)
        {
            var rows = new List<DocumentPackageStatRow>();
            var totalRequired = 0;
            var totalCompleted = 0;

            var doneFormat = GetString("EmpPackageDoneFmt") ?? "{0} / {1}";

            foreach (var employee in employees)
            {
                var firmName = !string.IsNullOrWhiteSpace(employee.FirmName)
                    ? employee.FirmName
                    : (_company?.Name ?? string.Empty);
                var templates = GetFirmDocumentPackageTemplates(firmName);
                if (templates.Count == 0)
                    continue;

                EmployeeModels.EmployeeData? data = null;
                if (!string.IsNullOrWhiteSpace(employee.EmployeeFolder))
                    data = _employeeService.LoadEmployeeData(employee.EmployeeFolder);

                var statuses = data?.RequiredDocumentStatuses ?? new List<EmployeeModels.RequiredDocumentStatus>();
                var documents = new List<DocumentPackageDocStatusItem>();
                var employeeRequired = 0;
                var employeeCompleted = 0;

                foreach (var template in templates)
                {
                    var templateId = template.Id ?? string.Empty;
                    var status = statuses.FirstOrDefault(s =>
                        !s.IsPeriodClosed
                        && string.Equals(s.FirmName, firmName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(s.TemplateId, templateId, StringComparison.OrdinalIgnoreCase));

                    // Legacy rows without FirmName still count for the current firm.
                    status ??= statuses.FirstOrDefault(s =>
                        !s.IsPeriodClosed
                        && string.IsNullOrWhiteSpace(s.FirmName)
                        && string.Equals(s.TemplateId, templateId, StringComparison.OrdinalIgnoreCase));

                    var docName = string.IsNullOrWhiteSpace(template.Name)
                        ? (status?.NameSnapshot ?? "?")
                        : template.Name.Trim();

                    var isPresent = status?.IsPresent == true;
                    var isScanned = status?.IsScanned == true;

                    if (template.TrackPresence)
                    {
                        employeeRequired++;
                        totalRequired++;
                        if (isPresent)
                        {
                            employeeCompleted++;
                            totalCompleted++;
                        }
                    }

                    if (template.TrackScanned)
                    {
                        employeeRequired++;
                        totalRequired++;
                        if (isScanned)
                        {
                            employeeCompleted++;
                            totalCompleted++;
                        }
                    }

                    if (!template.TrackPresence && !template.TrackScanned)
                        continue;

                    documents.Add(new DocumentPackageDocStatusItem
                    {
                        DocumentName = docName,
                        ShowPresence = template.TrackPresence,
                        ShowScanned = template.TrackScanned,
                        IsPresent = isPresent,
                        IsScanned = isScanned,
                        StateText = GetString(DocumentPackageDocStatusItem.StateKey(
                            template.TrackPresence, template.TrackScanned, isPresent, isScanned)) ?? string.Empty
                    });
                }

                if (employeeRequired == 0 || documents.Count == 0)
                    continue;

                var isComplete = employeeCompleted == employeeRequired && documents.All(d => d.IsComplete);
                var missing = MissingPackageText(documents);
                rows.Add(new DocumentPackageStatRow
                {
                    DisplayName = FormatEmployeeDisplayName(employee),
                    FirmName = firmName,
                    UniqueId = employee.UniqueId ?? string.Empty,
                    IsComplete = isComplete,
                    Initials = employee.Initials,
                    CompletedCount = employeeCompleted,
                    RequiredCount = employeeRequired,
                    ProgressText = $"{employeeCompleted}/{employeeRequired}",
                    PhotoPath = employee.HasPhoto && !string.IsNullOrWhiteSpace(employee.PhotoPath) ? employee.PhotoPath : null,
                    StateText = isComplete ? missing
                        : employeeCompleted == 0 ? GetString("EmpPackageNothingYet") ?? "0"
                        : string.Format(doneFormat, employeeCompleted, employeeRequired),
                    SummaryText = _company == null ? $"{firmName} · {missing}" : missing,
                    Documents = documents,
                    EmployeeFolder = employee.EmployeeFolder ?? string.Empty
                });
            }

            rows = DocumentPackageStatRow.InOrder(rows);

            if (totalRequired == 0)
                return (false, 0, rows);

            var percent = (int)Math.Round(100.0 * totalCompleted / totalRequired);
            return (true, percent, rows);
        }

        /// <summary>"Missing: originals 2, scans 3", or that all is ready.</summary>
        private string MissingPackageText(IReadOnlyCollection<DocumentPackageDocStatusItem> documents)
        {
            var originals = documents.Count(d => d.ShowPresence && !d.IsPresent);
            var scans = documents.Count(d => d.ShowScanned && !d.IsScanned);
            var parts = new List<string>();
            if (originals > 0)
                parts.Add(string.Format(GetString("EmpPackageMissingOriginalsFmt") ?? "{0}", originals));
            if (scans > 0)
                parts.Add(string.Format(GetString("EmpPackageMissingScansFmt") ?? "{0}", scans));

            return parts.Count == 0
                ? GetString("EmpPackageAllReady") ?? string.Empty
                : string.Format(GetString("EmpPackageMissingFmt") ?? "{0}", string.Join(", ", parts));
        }

        private List<RequiredDocumentTemplate> GetFirmDocumentPackageTemplates(string firmName)
        {
            if (string.IsNullOrWhiteSpace(firmName))
                return new List<RequiredDocumentTemplate>();

            EmployerCompany? company = null;
            if (_company != null && string.Equals(_company.Name, firmName, StringComparison.OrdinalIgnoreCase))
                company = _company;
            else
                company = _companyService?.Companies.FirstOrDefault(c =>
                    string.Equals(c.Name, firmName, StringComparison.OrdinalIgnoreCase));

            return (company?.RequiredDocuments ?? new ObservableCollection<RequiredDocumentTemplate>())
                .Where(t => !string.IsNullOrWhiteSpace(t.Name) && (t.TrackPresence || t.TrackScanned))
                .ToList();
        }

        private static string FormatEmployeeDisplayName(EmployeeModels.EmployeeSummary employee)
        {
            var last = (employee.LastName ?? string.Empty).Trim();
            var first = (employee.FirstName ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(last) || !string.IsNullOrEmpty(first))
                return $"{last} {first}".Trim();
            return (employee.FullName ?? string.Empty).Trim();
        }

        private static bool HasExpiringDocs(EmployeeModels.EmployeeSummary emp)
        {
            // Same set as ProblemsViewModel: passport / visa / insurance, plus work permit
            // only for work_permit people. Severities are already on the summary.
            return IsProblemSeverity(emp.PassportSeverity)
                || IsProblemSeverity(emp.VisaSeverity)
                || IsProblemSeverity(emp.InsuranceSeverity)
                || (string.Equals(emp.EmployeeType, "work_permit", StringComparison.OrdinalIgnoreCase)
                    && IsProblemSeverity(emp.WorkPermitSeverity));
        }

        private static bool IsProblemSeverity(string severity)
        {
            return severity == "Expired" || severity == "Critical" || severity == "Warning";
        }

        private static bool IsThisMonth(EmployeeModels.EmployeeSummary emp)
        {
            var dt = GetParsedStartDate(emp);
            if (dt == null) return false;
            return dt.Value.Year == DateTime.Now.Year && dt.Value.Month == DateTime.Now.Month;
        }

        /// <summary>
        /// Returns the pre-parsed start date cached on the summary (populated once by
        /// EmployeeService), falling back to parsing <see cref="EmployeeModels.EmployeeSummary.StartDate"/>
        /// on the fly if the cache wasn't populated (e.g. objects built outside EmployeeService).
        /// </summary>
        private static DateTime? GetParsedStartDate(EmployeeModels.EmployeeSummary emp)
        {
            return emp.ParsedStartDate ?? DateParsingHelper.TryParseDate(emp.StartDate);
        }

        public void UpdateSelectedCount()
        {
            SelectedCount = _allEmployees.Count(e => e.IsSelected);
            AreAllSelected = Employees.Count > 0 && Employees.All(e => e.IsSelected);

            // Keep the "only selected" AI-check option in sync if the user (de)selects
            // employees while the batch AI dialog options are still on screen (i.e. before
            // the check has started). Otherwise the checkbox can stay stale and the batch
            // check silently runs against everyone instead of just the selected employees.
            if (IsBatchAIValidationOpen && ShowBatchAIOptions)
                BatchAICheckOnlySelected = IsSelectionMode && SelectedCount > 0;
        }

        private async Task ExportToExcelAsync()
        {
            if (!PolicyService.EnsureExportsAllowed("Експорт працівників в Excel"))
                return;
            if (_company == null && !_showAllCompanies)
                return;

            var allFirmsLabel = DocRes("ExportAllFirms");
            var fileLabel = _company?.Name ?? allFirmsLabel.Replace(' ', '_');
            var dialog = new SaveFileDialog
            {
                Filter = "Excel|*.xlsx",
                FileName = $"{DocRes("ExportEmployees")}_{fileLabel}_{DateTime.Now:yyyyMMdd}.xlsx"
            };
            if (dialog.ShowDialog() != true)
                return;

            var filePath = dialog.FileName;

            // Everything that needs the UI thread (resources, company access) is read before the background work.
            var labels = new EmployeeExportLabels(
                DocRes("ExportEmployees"),
                new[]
                {
                    DocRes("ExportColFirstName"), DocRes("ExportColLastName"), DocRes("ExportColPosition"), DocRes("ExportColPhone"), "Email",
                    DocRes("ExportColPassportNum"), DocRes("ExportColPassportExp"), DocRes("ExportColVisaNum"), DocRes("ExportColVisaExp"),
                    DocRes("ExportColInsNum"), DocRes("ExportColInsExp"), DocRes("ExportColContractType"),
                    DocRes("ExportColStartDate"), DocRes("ExportColStatus")
                },
                DocRes("ExportColFirm"));
            var employees = (PolicyService.IsCompanyDataScopeRestricted
                ? _allEmployees.Where(CanAccessEmployee)
                : _allEmployees).ToList();
            var includeFirmColumn = _showAllCompanies;

            try
            {
                IsLoading = true;
                var result = await Task.Run(() => EmployeeExcelExporter.Export(
                    employees,
                    _employeeService.LoadEmployeeData,
                    labels,
                    includeFirmColumn,
                    filePath));

                if (result.SkippedNames.Count > 0)
                {
                    var names = string.Join(", ", result.SkippedNames.Take(5));
                    ToastService.Instance.Warning(string.Format(
                        GetString("MsgExportPartialFmt") ?? "Експортовано {0} із {1}. Не вдалося прочитати: {2}",
                        result.ExportedCount,
                        employees.Count,
                        names));
                }

                if (result.ExportedCount == 0)
                    return;

                var firmLabel = _company?.Name ?? allFirmsLabel;
                _activityLogService.Log("ExportExcel", "Export", _company?.Name ?? "", "",
                    $"Експортовано список працівників {firmLabel} → Excel",
                    details: $"Фірма: {firmLabel}; Працівників: {result.ExportedCount}; Файл: {Path.GetFileName(filePath)}");
                Process.Start(new ProcessStartInfo { FileName = ServerWorkspace.LocalPath(filePath), UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeesViewModel.ExportToExcelAsync", ex);
                ToastService.Instance.Error(string.Format(Res("MsgExportError"), ex.Message));
            }
            finally
            {
                IsLoading = false;
            }
        }

        public void Cleanup()
        {
            LoggingService.LogInfo("EmployeesViewModel.Cleanup", "Unsubscribed sync and stopped search timer.");

            if (_syncEventService != null)
                _syncEventService.SyncEventReceived -= OnSyncEventReceived;

            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTick;

            var filterCts = Interlocked.Exchange(ref _filterCts, null);
            filterCts?.Cancel();
            filterCts?.Dispose();

            CleanupDetailsVm();
            CleanupAddEmployeeVm();

            var batchAiCts = Interlocked.Exchange(ref _batchAICts, null);
            batchAiCts?.Cancel();
            batchAiCts?.Dispose();

            var thumbnailPreloadCts = Interlocked.Exchange(ref _thumbnailPreloadCts, null);
            thumbnailPreloadCts?.Cancel();
            thumbnailPreloadCts?.Dispose();
        }

        private void OnSearchDebounceTick(object? sender, EventArgs e)
        {
            _searchDebounceTimer.Stop();
            ApplyFilter();
        }

    }
}
