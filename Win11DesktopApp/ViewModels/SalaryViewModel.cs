using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ClosedXML.Excel;
using Microsoft.Win32;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public partial class SalaryViewModel : ViewModelBase, ICleanable, ISalaryWorkspaceGuard
    {
        private readonly NavigationService _navigationService;
        private readonly FinanceService _financeService;
        private readonly EmployeeService _employeeService;
        private readonly AppSettingsService _appSettingsService;
        private readonly ActivityLogService _activityLogService;
        private readonly EmployeeDetailsViewModelFactory _employeeDetailsViewModelFactory;
        private readonly DocumentLocalizationService _documentLocalizationService;
        private readonly CompanyService _companyService;
        private readonly SyncEventService _syncEventService;
        private readonly SalaryMonthDisplayService _salaryMonthDisplayService;
        private readonly RecentlyDeletedService _recentlyDeletedService;
        private static readonly TimeSpan SalarySyncReceiveDebounce = TimeSpan.FromSeconds(4);
        private readonly object _ratePropagationGate = new();
        private readonly object _salarySyncGate = new();
        private readonly Dictionary<string, CancellationTokenSource> _ratePropagationCtsByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CancellationTokenSource> _salarySyncReloadCtsByKey = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _notePropagationCts;
        private readonly SemaphoreSlim _saveReportGate = new(1, 1);
        private readonly SemaphoreSlim _paidPersistGate = new(1, 1);
        private int _advanceRefreshVersion;
        private int _loadReportVersion;
        // Deterministic snapshot of months that have salary data (works in both SQLite and PostgreSQL
        // modes). Swapped atomically by reference so concurrent loads never see a half-built set.
        private volatile HashSet<(int year, int month)>? _availableSalaryMonths;
        private DateTime _availableSalaryMonthsCachedAtUtc = DateTime.MinValue;
        private static readonly TimeSpan AvailableSalaryMonthsCacheTtl = TimeSpan.FromSeconds(8);
        private int _loadedReportYear;
        private int _loadedReportMonth;
        private bool _hasLoadedReport;
        private bool _suppressEntryChangeTracking;
        private bool _suppressPaidAutoSave;
        // key: folderKey|firmName → note value at load time (for forward propagation)
        private Dictionary<string, string> _originalNotes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SalaryEntrySnapshot> _originalEntrySnapshots = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dirtySalaryEntryKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PendingSalarySyncConflict> _pendingSalaryConflicts = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _salaryConflictGate = new();
        private string? _editingSalaryEntryKey;
        private bool _deferredSalarySyncReload;
        private int _deferredSalarySyncYear;
        private int _deferredSalarySyncMonth;
        // Coalesces OnEntryChanged storms (Hours/Gross/Net) into one RecalcTotals on Background.
        private int _recalcTotalsVersion;
        private bool _recalcTotalsScheduled;

        internal AppSettingsService AppSettingsService => _appSettingsService;

        public event Action? DataLoaded;

        public ObservableCollection<SalaryEntry> Entries { get; } = new();
        private ObservableCollection<FirmSalarySummary> _firmSummaries = new();
        public ObservableCollection<FirmSalarySummary> FirmSummaries
        {
            get => _firmSummaries;
            set => SetProperty(ref _firmSummaries, value);
        }

        private ObservableCollection<string> _availableFirms = new();
        public ObservableCollection<string> AvailableFirms
        {
            get => _availableFirms;
            set => SetProperty(ref _availableFirms, value);
        }

        private ObservableCollection<CustomSalaryField> _activeCustomFields = new();
        public ObservableCollection<CustomSalaryField> ActiveCustomFields
        {
            get => _activeCustomFields;
            set
            {
                if (SetProperty(ref _activeCustomFields, value))
                    OnPropertyChanged(nameof(HasQrTransferColumn));
            }
        }

        public bool HasQrTransferColumn => ActiveCustomFields.Any(f => f.IsQrTransfer);

        private ObservableCollection<FirmExpense> _firmExpenses = new();
        public ObservableCollection<FirmExpense> FirmExpenses
        {
            get => _firmExpenses;
            set => SetProperty(ref _firmExpenses, value);
        }

        public ICollectionView GroupedEntries { get; }

        public ICommand GoBackCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand ExportExcelCommand { get; }
        public ICommand PrevMonthCommand { get; }
        public ICommand NextMonthCommand { get; }
        public ICommand LoadEmployeesCommand { get; }
        public ICommand AddAdvanceCommand { get; }
        public ICommand OpenAdvanceDialogCommand { get; }
        public ICommand CloseAdvanceDialogCommand { get; }
        public ICommand ConfirmAdvanceCommand { get; }
        public ICommand ManageColumnsCommand { get; }
        public ICommand PrintQrCommand { get; }
        public ICommand AddExpenseCommand { get; }
        public ICommand RemoveExpenseCommand { get; }
        public ICommand SelectFirmCommand { get; }
        public ICommand MarkAllPaidCommand { get; }
        public ICommand MarkAllUnpaidCommand { get; }
        public ICommand CreateNextMonthCommand { get; }
        public ICommand OpenEmployeeCommand { get; }
        public ICommand ToggleStatsSettingsCommand { get; }
        public ICommand ToggleNameOrderSettingsCommand { get; }
        public ICommand CloseNameOrderSettingsCommand { get; }
        public ICommand ClearSearchCommand { get; }

        private bool _nextMonthExists;
        public bool NextMonthExists { get => _nextMonthExists; set => SetProperty(ref _nextMonthExists, value); }

        private bool _isLoading;
        public bool IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }

        private bool _isEmployeeDetailsOpen;
        public bool IsEmployeeDetailsOpen { get => _isEmployeeDetailsOpen; set => SetProperty(ref _isEmployeeDetailsOpen, value); }

        private EmployeeDetailsViewModel? _employeeDetailsVm;
        public EmployeeDetailsViewModel? EmployeeDetailsVm { get => _employeeDetailsVm; set => SetProperty(ref _employeeDetailsVm, value); }

        private int _selectedYear;
        public int SelectedYear
        {
            get => _selectedYear;
            set { SetProperty(ref _selectedYear, value); _ = LoadReportAsync(); }
        }

        private int _selectedMonth;
        public int SelectedMonth
        {
            get => _selectedMonth;
            set { SetProperty(ref _selectedMonth, value); _ = LoadReportAsync(); }
        }

        private string _monthDisplay = string.Empty;
        public string MonthDisplay
        {
            get => _monthDisplay;
            set => SetProperty(ref _monthDisplay, value);
        }

        public int NavigationDirection { get; private set; } = 0;

        public ObservableCollection<SalaryPickerMonth> PickerMonths { get; } = new();
        public ICommand PickerPrevYearCommand { get; }
        public ICommand PickerNextYearCommand { get; }
        public ICommand SelectPickerMonthCommand { get; }

        private int _pickerRequestVersion;

        private bool _isMonthPickerOpen;
        public bool IsMonthPickerOpen
        {
            get => _isMonthPickerOpen;
            set
            {
                if (!SetProperty(ref _isMonthPickerOpen, value))
                    return;

                if (value)
                    _ = OpenMonthPickerAsync();
                else
                    _pickerRequestVersion++;
            }
        }

        private int _pickerYear;
        public int PickerYear
        {
            get => _pickerYear;
            private set => SetProperty(ref _pickerYear, value);
        }

        private bool _hasPickerPrevYear;
        public bool HasPickerPrevYear
        {
            get => _hasPickerPrevYear;
            private set => SetProperty(ref _hasPickerPrevYear, value);
        }

        private bool _hasPickerNextYear;
        public bool HasPickerNextYear
        {
            get => _hasPickerNextYear;
            private set => SetProperty(ref _hasPickerNextYear, value);
        }

        private bool _isDirty;
        public bool IsDirty
        {
            get => _isDirty;
            set => SetProperty(ref _isDirty, value);
        }

        public bool IsSalaryReadOnly => !CanEditSalaryModule;

        private static bool CanEditSalaryModule =>
            PolicyService.HasPermission("salary:edit") && !PolicyService.IsReadOnlyMode;

        public bool ShowSalaryViewOnlyBadge => !CanEditAnyVisibleSalary;

        public bool CanEditAnyVisibleSalary =>
            CanEditSalaryModule && Entries.Any(entry => entry.CanEditSalary);

        public bool CanEditVisibleSalaryData =>
            CanEditSalaryModule && VisibleEntries().Any(entry => entry.CanEditSalary);

        public bool CanEditSelectedFirmExpenses => CanEditExpensesForSelectedFirm();

        public bool CanEditSelectedSalaryEntry =>
            SelectedEntry != null && CanEditSalaryEntry(SelectedEntry);

        private DateTime _lastViewOnlyWarningUtc = DateTime.MinValue;

        public bool CanEditSalaryEntry(SalaryEntry? entry)
        {
            if (entry == null || !CanEditSalaryModule)
                return false;

            return CanEditSalaryFirmSilently(entry.FirmName);
        }

        private string _statusMessage = string.Empty;
        public string StatusMessage
        {
            get => _statusMessage;
            set => SetProperty(ref _statusMessage, value);
        }

        private decimal _totalGross;
        public decimal TotalGross { get => _totalGross; set => SetProperty(ref _totalGross, value); }

        private decimal _totalNet;
        public decimal TotalNet { get => _totalNet; set { SetProperty(ref _totalNet, value); OnPropertyChanged(nameof(IsNetNegative)); OnPropertyChanged(nameof(TotalNetText)); } }
        public bool IsNetNegative => _totalNet < 0;

        private decimal _totalHours;
        public decimal TotalHours { get => _totalHours; set => SetProperty(ref _totalHours, value); }

        private int _totalEmployees;
        public int TotalEmployees { get => _totalEmployees; set => SetProperty(ref _totalEmployees, value); }

        private decimal _grandTotal;
        public decimal GrandTotal { get => _grandTotal; set { if (SetProperty(ref _grandTotal, value)) OnPropertyChanged(nameof(GrandTotalText)); } }

        private decimal _totalExpenses;
        public decimal TotalExpenses
        {
            get => _totalExpenses;
            set
            {
                if (SetProperty(ref _totalExpenses, value))
                {
                    OnPropertyChanged(nameof(TotalExpensesText));
                    OnPropertyChanged(nameof(ExpensesSectionSummaryText));
                }
            }
        }

        private int _paidCount;
        public int PaidCount { get => _paidCount; set => SetProperty(ref _paidCount, value); }

        private string _paidDisplay = "0/0";
        public string PaidDisplay { get => _paidDisplay; set => SetProperty(ref _paidDisplay, value); }

        private bool _allPaid;
        public bool AllPaid { get => _allPaid; set => SetProperty(ref _allPaid, value); }

        // ===== Extra stats (optional) =====
        private decimal _statPaid;
        public decimal StatPaid { get => _statPaid; set => SetProperty(ref _statPaid, value); }

        private decimal _statRemaining;
        public decimal StatRemaining { get => _statRemaining; set => SetProperty(ref _statRemaining, value); }

        private decimal _statAdvances;
        public decimal StatAdvances { get => _statAdvances; set => SetProperty(ref _statAdvances, value); }

        private decimal _statCustomAdd;
        public decimal StatCustomAdd { get => _statCustomAdd; set => SetProperty(ref _statCustomAdd, value); }

        private decimal _statCustomSub;
        public decimal StatCustomSub { get => _statCustomSub; set => SetProperty(ref _statCustomSub, value); }

        public bool ShowStatPaid
        {
            get => _appSettingsService.Settings.ShowStatPaid;
            set { _appSettingsService.Settings.ShowStatPaid = value; _appSettingsService.SaveSettings(); OnPropertyChanged(nameof(ShowStatPaid)); }
        }
        public bool ShowStatRemaining
        {
            get => _appSettingsService.Settings.ShowStatRemaining;
            set { _appSettingsService.Settings.ShowStatRemaining = value; _appSettingsService.SaveSettings(); OnPropertyChanged(nameof(ShowStatRemaining)); }
        }
        public bool ShowStatAdvances
        {
            get => _appSettingsService.Settings.ShowStatAdvances;
            set { _appSettingsService.Settings.ShowStatAdvances = value; _appSettingsService.SaveSettings(); OnPropertyChanged(nameof(ShowStatAdvances)); }
        }
        public bool ShowStatCustomAdd
        {
            get => _appSettingsService.Settings.ShowStatCustomAdd;
            set { _appSettingsService.Settings.ShowStatCustomAdd = value; _appSettingsService.SaveSettings(); OnPropertyChanged(nameof(ShowStatCustomAdd)); }
        }
        public bool ShowStatCustomSub
        {
            get => _appSettingsService.Settings.ShowStatCustomSub;
            set { _appSettingsService.Settings.ShowStatCustomSub = value; _appSettingsService.SaveSettings(); OnPropertyChanged(nameof(ShowStatCustomSub)); }
        }

        private bool _isStatsSettingsOpen;
        public bool IsStatsSettingsOpen { get => _isStatsSettingsOpen; set => SetProperty(ref _isStatsSettingsOpen, value); }

        public bool SalaryNameOrderLastFirst
        {
            get => _appSettingsService.Settings.SalaryNameOrderLastFirst;
            set
            {
                _appSettingsService.Settings.SalaryNameOrderLastFirst = value;
                _appSettingsService.SaveSettings();
                SalaryEntry.ShowLastNameFirst = value;
                foreach (var entry in Entries)
                    entry.NotifyDisplayNameChanged();
                OnPropertyChanged(nameof(SalaryNameOrderLastFirst));
            }
        }

        private bool _isNameOrderSettingsOpen;
        public bool IsNameOrderSettingsOpen { get => _isNameOrderSettingsOpen; set => SetProperty(ref _isNameOrderSettingsOpen, value); }

        public bool HoursCustomPrecision
        {
            get => _appSettingsService.Settings.SalaryHoursCustomPrecision;
            set
            {
                if (_appSettingsService.Settings.SalaryHoursCustomPrecision == value)
                    return;
                var before = FinanceSettings;
                ShowFinanceSettings(before with { ExactHours = value });
                _ = SaveFinanceSettingsAsync(before);
            }
        }

        private ServerFinanceSettings FinanceSettings => new(SalaryDisplayCurrency, HoursCustomPrecision);

        /// <summary>On the server they are the same for everybody, so whoever cannot change the salaries only sees them.</summary>
        public bool CanChangeFinanceSettings =>
            !ServerWorkspace.IsActive || !ServerWorkspace.IsViewOnly && ServerWorkspace.Person?.Can(ServerPerson.ChangePay) != false;

        private int _financeSettingsVersion;

        private void ShowFinanceSettings(ServerFinanceSettings wanted)
        {
            var settings = _appSettingsService.Settings;
            settings.SalaryDisplayCurrency = NormalizeDisplayCurrency(wanted.Currency);
            settings.SalaryHoursCustomPrecision = wanted.ExactHours;
            _appSettingsService.SaveSettings();
            SalaryEntry.UseCustomHoursFormat = wanted.ExactHours;
            foreach (var entry in Entries)
                entry.NotifyHoursFormatChanged();
            OnPropertyChanged(nameof(HoursCustomPrecision));
            NotifyDisplayCurrencyChanged();
        }

        private async Task LoadFinanceSettingsAsync()
        {
            if (!ServerWorkspace.IsActive)
                return;
            var version = _financeSettingsVersion;
            try
            {
                if (await Task.Run(() => ServerFinanceSettings.Read(_appSettingsService)) is { } server && version == _financeSettingsVersion)
                    ShowFinanceSettings(server);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("SalaryViewModel.LoadFinanceSettings", ex.Message); // the last known ones stay
            }
        }

        private readonly SemaphoreSlim _financeSettingsGate = new(1);

        private async Task SaveFinanceSettingsAsync(ServerFinanceSettings before)
        {
            if (!ServerWorkspace.IsActive)
                return;
            var version = ++_financeSettingsVersion;
            await _financeSettingsGate.WaitAsync();
            try
            {
                if (version != _financeSettingsVersion)
                    return; // already changed again
                var wanted = FinanceSettings;
                await Task.Run(() =>
                {
                    if (ServerFinanceSettings.Read(_appSettingsService) != null) // an older server: only on this PC, as before
                        wanted.Save(_appSettingsService);
                });
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.SaveFinanceSettings", ex);
                if (version == _financeSettingsVersion)
                    ShowFinanceSettings(before);
                ToastService.Instance.Error(L("FinSettingsNotSaved") ?? "Not saved on the server.");
            }
            finally
            {
                _financeSettingsGate.Release();
            }
        }

        public string SalaryDisplayCurrency
        {
            get => NormalizeDisplayCurrency(_appSettingsService.Settings.SalaryDisplayCurrency);
            set
            {
                var code = NormalizeDisplayCurrency(value);
                if (string.Equals(NormalizeDisplayCurrency(_appSettingsService.Settings.SalaryDisplayCurrency), code, StringComparison.OrdinalIgnoreCase))
                    return;
                var before = FinanceSettings;
                ShowFinanceSettings(before with { Currency = code });
                _ = SaveFinanceSettingsAsync(before);
            }
        }

        public string CurrencySymbol => ResolveCurrencySymbol(SalaryDisplayCurrency);

        public string CurrencySuffix => " " + CurrencySymbol;

        public bool IsDisplayCurrencyUsd
        {
            get => SalaryDisplayCurrency == "USD";
            set { if (value) SalaryDisplayCurrency = "USD"; }
        }

        public bool IsDisplayCurrencyEur
        {
            get => SalaryDisplayCurrency == "EUR";
            set { if (value) SalaryDisplayCurrency = "EUR"; }
        }

        public bool IsDisplayCurrencyCzk
        {
            get => SalaryDisplayCurrency == "CZK";
            set { if (value) SalaryDisplayCurrency = "CZK"; }
        }

        public bool IsDisplayCurrencyPln
        {
            get => SalaryDisplayCurrency == "PLN";
            set { if (value) SalaryDisplayCurrency = "PLN"; }
        }

        private string ExcelCurrencyFormat => FormatExcelCurrency(CurrencySymbol, twoDecimals: true);

        private string ExcelCurrencyFormatWhole => FormatExcelCurrency(CurrencySymbol, twoDecimals: false);

        private static string NormalizeDisplayCurrency(string? value)
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Equals("EUR", StringComparison.OrdinalIgnoreCase) || text == "€")
                return "EUR";
            if (text.Equals("USD", StringComparison.OrdinalIgnoreCase) || text == "$")
                return "USD";
            if (text.Equals("PLN", StringComparison.OrdinalIgnoreCase)
                || text.Equals("zł", StringComparison.OrdinalIgnoreCase)
                || text.Equals("zl", StringComparison.OrdinalIgnoreCase))
                return "PLN";
            return "CZK";
        }

        public static string ResolveCurrencySymbol(string? currencyCode)
        {
            return NormalizeDisplayCurrency(currencyCode) switch
            {
                "EUR" => "€",
                "USD" => "$",
                "PLN" => "zł",
                _ => "Kč"
            };
        }

        private static string FormatExcelCurrency(string symbol, bool twoDecimals)
        {
            var escaped = (symbol ?? "Kč").Replace("\"", "\"\"");
            return twoDecimals ? $"#,##0.00 \"{escaped}\"" : $"#,##0 \"{escaped}\"";
        }

        private string FormatAmountWithCurrency(decimal amount)
            => $"{amount.ToString("N0", CultureInfo.CurrentCulture)} {CurrencySymbol}";

        private void NotifyDisplayCurrencyChanged()
        {
            OnPropertyChanged(nameof(SalaryDisplayCurrency));
            OnPropertyChanged(nameof(CurrencySymbol));
            OnPropertyChanged(nameof(CurrencySuffix));
            OnPropertyChanged(nameof(IsDisplayCurrencyUsd));
            OnPropertyChanged(nameof(IsDisplayCurrencyEur));
            OnPropertyChanged(nameof(IsDisplayCurrencyCzk));
            OnPropertyChanged(nameof(IsDisplayCurrencyPln));
        }

        private bool _isAdvanceDialogOpen;
        public bool IsAdvanceDialogOpen { get => _isAdvanceDialogOpen; set => SetProperty(ref _isAdvanceDialogOpen, value); }

        private string _advanceName = string.Empty;
        public string AdvanceName { get => _advanceName; set => SetProperty(ref _advanceName, value); }

        private string _advanceAmount = string.Empty;
        public string AdvanceAmount { get => _advanceAmount; set => SetProperty(ref _advanceAmount, value); }

        private string _advanceNote = string.Empty;
        public string AdvanceNote { get => _advanceNote; set => SetProperty(ref _advanceNote, value); }

        private DateTime _advanceDate = DateTime.Today;
        public DateTime AdvanceDate { get => _advanceDate; set => SetProperty(ref _advanceDate, value); }

        private SalaryEntry? _selectedEntry;
        public SalaryEntry? SelectedEntry
        {
            get => _selectedEntry;
            set
            {
                if (SetProperty(ref _selectedEntry, value))
                    RefreshSalaryEditCapability();
            }
        }

        private string _searchText = string.Empty;
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                    ApplyFilter();
            }
        }

        private string _selectedFirmFilter;
        public string SelectedFirmFilter
        {
            get => _selectedFirmFilter;
            set
            {
                if (SetProperty(ref _selectedFirmFilter, value))
                {
                    ApplyFilter();
                    LoadExpenses();
                    OnPropertyChanged(nameof(IsFirmFiltered));
                    RefreshSalaryEditCapability();
                }
            }
        }

        public bool IsFirmFiltered
        {
            get
            {
                var allLabel = L("FinFilterAll") ?? "All";
                return !string.IsNullOrEmpty(_selectedFirmFilter) && _selectedFirmFilter != allLabel;
            }
        }

        public string ExpenseHeaderText
        {
            get
            {
                var title = L("FinFirmExpenses") ?? "Firm Expenses";
                return FirmExpenses.Count > 0 ? $"{title} ({FirmExpenses.Count})" : title;
            }
        }

        public event Action? CustomFieldsChanged;

        public FinanceService Finance => _financeService;

        private sealed record RatePropagationRequest(
            string Key,
            string EmployeeId,
            string EmployeeFolder,
            string FirmName,
            string FullName,
            decimal NewRate,
            int FromYear,
            int FromMonth);

        public SalaryViewModel(
            NavigationService? navigationService = null,
            FinanceService? financeService = null,
            EmployeeService? employeeService = null,
            AppSettingsService? appSettingsService = null,
            ActivityLogService? activityLogService = null,
            EmployeeDetailsViewModelFactory? employeeDetailsViewModelFactory = null,
            DocumentLocalizationService? documentLocalizationService = null,
            CompanyService? companyService = null,
            SyncEventService? syncEventService = null,
            SalaryMonthDisplayService? salaryMonthDisplayService = null,
            RecentlyDeletedService? recentlyDeletedService = null)
        {
            _navigationService = navigationService ?? throw new InvalidOperationException("NavigationService is not initialized.");
            _financeService = financeService ?? throw new InvalidOperationException("FinanceService is not initialized.");
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _appSettingsService = appSettingsService ?? throw new InvalidOperationException("AppSettingsService is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _employeeDetailsViewModelFactory = employeeDetailsViewModelFactory ?? throw new InvalidOperationException("EmployeeDetailsViewModelFactory is not initialized.");
            _documentLocalizationService = documentLocalizationService ?? throw new InvalidOperationException("DocumentLocalizationService is not initialized.");
            _companyService = companyService ?? throw new InvalidOperationException("CompanyService is not initialized.");
            _syncEventService = syncEventService ?? throw new InvalidOperationException("SyncEventService is not initialized.");
            _salaryMonthDisplayService = salaryMonthDisplayService ?? throw new InvalidOperationException("SalaryMonthDisplayService is not initialized.");
            _recentlyDeletedService = recentlyDeletedService ?? throw new InvalidOperationException("RecentlyDeletedService is not initialized.");
            _syncEventService.SyncEventReceived += OnSyncEventReceived;

            _selectedYear = DateTime.Now.Year;
            _selectedMonth = DateTime.Now.Month;

            GroupedEntries = CollectionViewSource.GetDefaultView(Entries);
            GroupedEntries.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SalaryEntry.FirmName)));

            _selectedFirmFilter = L("FinFilterAll") ?? "All";
            AvailableFirms.Add(_selectedFirmFilter);

            GoBackCommand = new AsyncRelayCommand(async o =>
            {
                await GoBackAsync();
            });
            SaveCommand = new AsyncRelayCommand(async o => await SaveReportAsync(), _ => CanEditVisibleSalaryData);
            ExportExcelCommand = new RelayCommand(o => ExportToExcel());
            PrevMonthCommand = new AsyncRelayCommand(_ => ChangeMonthAsync(-1), _ => !IsLoading);
            NextMonthCommand = new AsyncRelayCommand(_ => ChangeMonthAsync(1), _ => !IsLoading);
            PickerPrevYearCommand = new RelayCommand(_ => ShowPickerYear(PickerYear - 1));
            PickerNextYearCommand = new RelayCommand(_ => ShowPickerYear(PickerYear + 1));
            SelectPickerMonthCommand = new AsyncRelayCommand(
                o => GoToPickerMonthAsync(o as SalaryPickerMonth),
                _ => !IsLoading);
            LoadEmployeesCommand = new RelayCommand(o => { });
            OpenAdvanceDialogCommand = new RelayCommand(o => OpenAdvanceDialog(), _ => CanEditAnyVisibleSalary);
            CloseAdvanceDialogCommand = new RelayCommand(o => IsAdvanceDialogOpen = false);
            ConfirmAdvanceCommand = new RelayCommand(o => ConfirmAdvance(), _ => CanEditAnyVisibleSalary);
            AddAdvanceCommand = new RelayCommand(o => OpenAdvanceDialog(), _ => CanEditAnyVisibleSalary);
            ManageColumnsCommand = new RelayCommand(o => OpenManageColumns(), _ => CanEditAnyVisibleSalary);
            PrintQrCommand = new RelayCommand(_ => OpenPrintQr(), _ => HasQrTransferColumn);
            AddExpenseCommand = new AsyncRelayCommand(async _ => await AddExpenseAsync(L("FinExpenseNew") ?? "New expense", 0m), _ => CanEditSelectedFirmExpenses);
            InitExpenseCommands();
            RemoveExpenseCommand = new AsyncRelayCommand(
                async o => await RemoveExpenseAsync(o as string),
                o => o is string id && CanRemoveExpense(id));
            SelectFirmCommand = new RelayCommand(o => SelectFirm(o as string));
            MarkAllPaidCommand = new AsyncRelayCommand(async o => await MarkAllPaidAsync(), _ => CanEditVisibleSalaryData);
            MarkAllUnpaidCommand = new AsyncRelayCommand(async o => await MarkAllUnpaidAsync(), _ => CanEditVisibleSalaryData);
            CreateNextMonthCommand = new AsyncRelayCommand(async o => await CreateNextMonthAsync(), _ => CanEditAnyVisibleSalary);
            OpenEmployeeCommand = new RelayCommand(o => OpenEmployee(o as SalaryEntry));
            ToggleStatsSettingsCommand = new RelayCommand(o => IsStatsSettingsOpen = !IsStatsSettingsOpen);
            ToggleNameOrderSettingsCommand = new RelayCommand(o => IsNameOrderSettingsOpen = true);
            CloseNameOrderSettingsCommand = new RelayCommand(o => IsNameOrderSettingsOpen = false);
            ClearSearchCommand = new RelayCommand(o => SearchText = string.Empty);

            SalaryEntry.ShowLastNameFirst = _appSettingsService.Settings.SalaryNameOrderLastFirst;
            SalaryEntry.UseCustomHoursFormat = _appSettingsService.Settings.SalaryHoursCustomPrecision;
            RefreshActiveFields();
            _ = InitializeSelectedMonthAndLoadAsync();
        }

        // On first open, avoid landing on a calendar month that has never been created yet
        // (e.g. the 1st of a new month). Instead, default to the most recent month that already
        // exists in storage, so the new month only gets created when the user explicitly presses
        // "+" (CreateNextMonthCommand) rather than being silently pre-populated on load.
        private async Task InitializeSelectedMonthAndLoadAsync()
        {
            await LoadFinanceSettingsAsync();
            try
            {
                var months = await Task.Run(() => _financeService.GetAvailableSalaryMonths());
                ApplyAvailableSalaryMonths(months);

                if (months.Count > 0 && !months.Any(m => m.year == _selectedYear && m.month == _selectedMonth))
                {
                    var latest = months
                        .OrderByDescending(m => m.year)
                        .ThenByDescending(m => m.month)
                        .First();

                    if (new DateTime(latest.year, latest.month, 1) < new DateTime(_selectedYear, _selectedMonth, 1))
                    {
                        _selectedYear = latest.year;
                        _selectedMonth = latest.month;
                        OnPropertyChanged(nameof(SelectedYear));
                        OnPropertyChanged(nameof(SelectedMonth));
                        RecomputeNextMonthExists();
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.InitializeSelectedMonthAndLoadAsync", ex);
            }

            await LoadReportAsync();
        }

        public void RefreshActiveFields()
        {
            var visibleFirms = Entries.Select(e => e.FirmName).Distinct().ToList();
            var fields = visibleFirms.Count > 0
                ? _financeService.GetActiveFields(visibleFirms)
                : _financeService.GetCustomFields();

            ActiveCustomFields = new ObservableCollection<CustomSalaryField>(fields);

            var fieldList = ActiveCustomFields.ToList();
            foreach (var entry in Entries)
            {
                entry.FieldDefinitions = fieldList;
                entry.RecalcNet();
            }

            CustomFieldsChanged?.Invoke();
            RecalcTotals();
            OnPropertyChanged(nameof(HasQrTransferColumn));
        }

        private Task ChangeMonthAsync(int delta)
        {
            var date = new DateTime(_selectedYear, _selectedMonth, 1).AddMonths(delta);
            return NavigateToMonthAsync(date, delta, requireEntries: delta > 0);
        }

        private async Task NavigateToMonthAsync(DateTime date, int direction, bool requireEntries)
        {
            NavigationDirection = direction;
            var startedLoad = false;
            try
            {
                var monthResult = await Task.Run(() =>
                    _financeService.TryLoadAllFirmPayments(date.Year, date.Month)).ConfigureAwait(true);

                if (!monthResult.success)
                    return;

                var testEntries = monthResult.entries;

                if (requireEntries && testEntries.Count == 0)
                    return;

                if (Entries.Count > 0 && HasUnsavedSalaryChanges() && !await SaveReportAsync())
                    return;

                IsLoading = true;
                startedLoad = true;
                _selectedYear = date.Year;
                _selectedMonth = date.Month;
                OnPropertyChanged(nameof(SelectedYear));
                OnPropertyChanged(nameof(SelectedMonth));
                RecomputeNextMonthExists();
                await LoadReportAsync();
            }
            finally
            {
                if (!startedLoad)
                    IsLoading = false;
            }
        }

        private async Task OpenMonthPickerAsync()
        {
            try
            {
                var culture = GetPickerCulture();
                PickerMonths.Clear();
                for (var month = 1; month <= 12; month++)
                {
                    var name = culture.DateTimeFormat.AbbreviatedMonthNames[month - 1].TrimEnd('.');
                    name = culture.TextInfo.ToUpper(name[0]) + name[1..];
                    PickerMonths.Add(new SalaryPickerMonth(month, name));
                }

                PickerYear = _selectedYear;
                UpdatePickerCells(clearAmounts: true);

                // Picks up months created on another PC since the last scan.
                await RefreshAvailableSalaryMonthsAsync(force: true);
                if (!IsMonthPickerOpen)
                    return;

                UpdatePickerCells(clearAmounts: false);
                await LoadPickerAmountsAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.OpenMonthPickerAsync", ex);
            }
        }

        private void ShowPickerYear(int year)
        {
            PickerYear = year;
            UpdatePickerCells(clearAmounts: true);
            _ = LoadPickerAmountsAsync();
        }

        private void UpdatePickerCells(bool clearAmounts)
        {
            var available = _availableSalaryMonths;
            foreach (var cell in PickerMonths)
            {
                cell.Exists = available?.Contains((PickerYear, cell.Month)) == true;
                cell.IsSelected = PickerYear == _selectedYear && cell.Month == _selectedMonth;
                if (clearAmounts)
                {
                    cell.AmountText = string.Empty;
                    cell.AmountToolTip = null;
                }
            }

            HasPickerPrevYear = available?.Any(m => m.year < PickerYear) == true;
            HasPickerNextYear = available?.Any(m => m.year > PickerYear) == true;
        }

        // Reads only the visible year, off the UI thread; a newer request discards this result.
        private async Task LoadPickerAmountsAsync()
        {
            var version = ++_pickerRequestVersion;
            var year = PickerYear;

            try
            {
                var allLabel = L("FinFilterAll") ?? "All";
                var firmFilter = string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel
                    ? null
                    : _selectedFirmFilter;
                var months = PickerMonths.Where(c => c.Exists).Select(c => c.Month).ToList();

                // Restricted users must only see totals of the firms they can access.
                Dictionary<int, HashSet<string>>? accessibleFirms = null;
                if (PolicyService.IsCompanyDataScopeRestricted)
                    accessibleFirms = months.ToDictionary(m => m, m => GetAccessibleFirmNames(year, m));

                var totals = await Task.Run(() =>
                {
                    var result = new Dictionary<int, decimal>();
                    foreach (var month in months)
                    {
                        var loaded = _financeService.TryLoadAllFirmPayments(year, month);
                        if (!loaded.success)
                            continue;

                        result[month] = loaded.entries
                            .Where(e => firmFilter == null
                                || string.Equals(e.FirmName, firmFilter, StringComparison.OrdinalIgnoreCase))
                            .Where(e => accessibleFirms == null || accessibleFirms[month].Contains(e.FirmName))
                            .SumSavedPayable();
                    }

                    return result;
                });

                if (version != _pickerRequestVersion)
                    return;

                var culture = GetPickerCulture();
                foreach (var cell in PickerMonths)
                {
                    if (year == _selectedYear && cell.Month == _selectedMonth && Entries.Count > 0)
                    {
                        // The open month may hold edits that are not saved yet.
                        totals[cell.Month] = Entries
                            .Where(e => firmFilter == null
                                || string.Equals(e.FirmName, firmFilter, StringComparison.OrdinalIgnoreCase))
                            .SumPayable();
                    }

                    if (!totals.TryGetValue(cell.Month, out var total))
                        continue;

                    cell.AmountText = FormatPickerAmount(total, culture);
                    cell.AmountToolTip = total.ToString("N0", culture);
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.LoadPickerAmountsAsync", ex);
            }
        }

        private async Task GoToPickerMonthAsync(SalaryPickerMonth? cell)
        {
            if (cell == null)
                return;

            var target = new DateTime(PickerYear, cell.Month, 1);
            var current = new DateTime(_selectedYear, _selectedMonth, 1);
            IsMonthPickerOpen = false;

            if (target != current)
                await NavigateToMonthAsync(target, target > current ? 1 : -1, requireEntries: false);
        }

        private CultureInfo GetPickerCulture() =>
            (_appSettingsService.Settings.LanguageCode ?? "uk") switch
            {
                "en" => new CultureInfo("en-US"),
                "cs" => new CultureInfo("cs-CZ"),
                "ru" => new CultureInfo("ru-RU"),
                _ => new CultureInfo("uk-UA")
            };

        internal static string FormatPickerAmount(decimal amount, CultureInfo culture)
        {
            var sign = amount < 0 ? "-" : string.Empty;
            var value = Math.Abs(amount);

            if (value >= 999_500m)
                return sign + (value / 1_000_000m).ToString("0.##", culture) + "M";

            if (value >= 1_000m)
                return sign + Math.Round(value / 1_000m).ToString("0", culture) + "k";

            return sign + value.ToString("0", culture);
        }

        private static string FolderKey(string path) =>
            System.IO.Path.GetFileName(path?.TrimEnd('\\', '/') ?? "");

        private static string NormalizeEmployeePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            return path.Replace('/', '\\').Trim().TrimEnd('\\');
        }

        private static string BuildEmployeeFirmKey(string? employeeId, string? employeeFolder, string? firmName)
        {
            var identity = !string.IsNullOrWhiteSpace(employeeId)
                ? employeeId.Trim()
                : NormalizeEmployeePath(employeeFolder);

            if (string.IsNullOrWhiteSpace(identity))
                identity = FolderKey(employeeFolder ?? string.Empty);

            return identity + "|" + (firmName ?? string.Empty);
        }

        internal static bool ShouldResaveWhenCanonicalSavedEntryDuplicates(HashSet<string> existingKeys, string key)
        {
            return existingKeys.Contains(key);
        }

        internal static bool ShouldReplaceFirmExpenseForSelectedFirm(string? expenseFirmName, string? selectedFirmFilter)
        {
            return string.Equals(expenseFirmName, selectedFirmFilter, StringComparison.OrdinalIgnoreCase);
        }

        private bool MatchesSalaryEntry(SalaryEntry existingEntry, string? employeeId, string employeeFolder, string firmName)
        {
            if (!string.Equals(existingEntry.FirmName, firmName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(employeeId)
                && !string.IsNullOrWhiteSpace(existingEntry.EmployeeId)
                && string.Equals(existingEntry.EmployeeId, employeeId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var existingFolder = NormalizeEmployeePath(_financeService.ResolveEmployeeFolder(existingEntry.EmployeeFolder, existingEntry.EmployeeId));
            var currentFolder = NormalizeEmployeePath(_financeService.ResolveEmployeeFolder(employeeFolder, employeeId));
            return string.Equals(existingFolder, currentFolder, StringComparison.OrdinalIgnoreCase);
        }

        private bool TryGetHourlyRateFromEntries(IReadOnlyList<SalaryEntry> sourceEntries, string? employeeId, string employeeFolder, string firmName, out decimal hourlyRate)
        {
            for (int i = sourceEntries.Count - 1; i >= 0; i--)
            {
                var entry = sourceEntries[i];
                if (!MatchesSalaryEntry(entry, employeeId, employeeFolder, firmName))
                    continue;

                hourlyRate = entry.HourlyRate;
                return true;
            }

            hourlyRate = 0;
            return false;
        }

        private static bool WorkedInMonth(string? startDate, string? endDate, int year, int month)
        {
            var monthStart = new DateTime(year, month, 1);
            var monthEnd = monthStart.AddMonths(1).AddDays(-1);

            var start = DateParsingHelper.TryParseDate(startDate ?? string.Empty);
            if (start == null)
                return false;

            if (start.Value > monthEnd)
                return false;

            if (string.IsNullOrWhiteSpace(endDate))
                return true;

            var end = DateParsingHelper.TryParseDate(endDate ?? string.Empty);
            if (end == null)
                return true;

            return end.Value >= monthStart;
        }

        private static bool EmployeeWorkedInMonth(EmployeeSummary emp, int year, int month) =>
            WorkedInMonth(emp.StartDate, emp.EndDate, year, month);

        // A saved salary row is considered to carry real data (and must not be silently discarded)
        // if it has hours, a rate, an advance, a saved net, any custom field value, or a note.
        private static bool SavedSalaryEntryHasData(SalaryEntry entry)
            => entry?.HasMeaningfulSalaryData == true;

        private static bool ArchivedWorkedInMonth(ArchivedEmployeeSummary arc, int year, int month) =>
            WorkedInMonth(arc.StartDate, arc.EndDate, year, month);

        internal static void AddEmploymentPeriod(
            Dictionary<string, List<(string StartDate, string EndDate)>> employmentByKey,
            string key,
            string? startDate,
            string? endDate)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(startDate))
                return;

            if (!employmentByKey.TryGetValue(key, out var periods))
            {
                periods = new List<(string StartDate, string EndDate)>();
                employmentByKey[key] = periods;
            }

            if (!periods.Any(period =>
                    string.Equals(period.StartDate, startDate, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(period.EndDate, endDate ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
            {
                periods.Add((startDate, endDate ?? string.Empty));
            }
        }

        internal static bool WorkedInAnyEmploymentPeriod(
            IReadOnlyList<(string StartDate, string EndDate)> periods,
            int year,
            int month)
        {
            return periods.Any(period => WorkedInMonth(period.StartDate, period.EndDate, year, month));
        }

        private sealed class SalaryEmployeesSnapshot
        {
            public Dictionary<string, List<EmployeeSummary>> EmployeesByFirm { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> FirstEmployeeIdByFullName { get; } =
                new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class BuildEntriesTimingMetrics
        {
            public bool IsComplete { get; set; }
            public long TotalMs { get; set; }
            public long ArchivedMs { get; set; }
            public long FirmHistoryMs { get; set; }
            public long PeriodMapMs { get; set; }
            public long PrevMonthMs { get; set; }
            public long CurrentMonthMs { get; set; }
            public long CanonicalizeMs { get; set; }
            public long CanonicalizeResolveMs { get; set; }
            public long CanonicalizeIdLookupMs { get; set; }
            public long ActiveMissingMs { get; set; }
            public long ArchivedLoopMs { get; set; }
            public int CompaniesCount { get; set; }
            public int SharedEntriesCount { get; set; }
            public int PrevEntriesCount { get; set; }
            public int HistoryEntriesCount { get; set; }
            public int ActiveEmployeesCount { get; set; }
        }

        private SalaryEmployeesSnapshot BuildEmployeesSnapshot(List<EmployerCompany> companies)
        {
            var snapshot = new SalaryEmployeesSnapshot();

            foreach (var company in companies)
            {
                var employees = _employeeService.GetEmployeesForFirm(company.Name).ToList();
                foreach (var firmName in GetKnownCompanyNames(company))
                    snapshot.EmployeesByFirm[firmName] = employees;

                foreach (var employee in employees)
                {
                    if (string.IsNullOrWhiteSpace(employee.FullName) || string.IsNullOrWhiteSpace(employee.UniqueId))
                        continue;

                    snapshot.FirstEmployeeIdByFullName.TryAdd(employee.FullName, employee.UniqueId);
                }
            }

            return snapshot;
        }

        private List<EmployerCompany> GetVisibleAccessibleCompanies(int year, int month)
        {
            var companyService = _companyService;
            return companyService?.Companies?
                .Where(c => companyService.IsCompanyVisibleForPeriod(c, year, month))
                .Where(PolicyService.CanAccessCompany)
                .ToList()
                ?? new List<EmployerCompany>();
        }

        private HashSet<string> GetAccessibleFirmNames(int year, int month)
        {
            return GetVisibleAccessibleCompanies(year, month)
                .SelectMany(GetKnownCompanyNames)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private EmployerCompany? FindCompanyByName(string firmName)
        {
            return _companyService.Companies.FirstOrDefault(company =>
                GetKnownCompanyNames(company).Any(name =>
                    string.Equals(name, firmName, StringComparison.OrdinalIgnoreCase)));
        }

        private static IEnumerable<string> GetKnownCompanyNames(EmployerCompany company)
        {
            if (!string.IsNullOrWhiteSpace(company.Name))
                yield return company.Name;

            foreach (var period in company.NameHistory ?? new List<CompanyNamePeriod>())
            {
                if (!string.IsNullOrWhiteSpace(period.Name))
                    yield return period.Name;
            }
        }

        private static string ResolveCanonicalFirmName(string firmName, IReadOnlyList<EmployerCompany> companies)
        {
            if (string.IsNullOrWhiteSpace(firmName))
                return firmName;

            foreach (var company in companies)
            {
                foreach (var knownName in GetKnownCompanyNames(company))
                {
                    if (string.Equals(knownName, firmName, StringComparison.OrdinalIgnoreCase))
                        return company.Name;
                }
            }

            return firmName;
        }

        private static bool HasExistingSalaryEntryForCompanyEmployee(
            string? employeeId,
            string? employeeFolder,
            EmployerCompany company,
            ISet<string> existingKeys)
        {
            foreach (var firmName in GetKnownCompanyNames(company))
            {
                if (existingKeys.Contains(BuildEmployeeFirmKey(employeeId, employeeFolder, firmName)))
                    return true;
            }

            return false;
        }

        private bool TryGetHourlyRateFromEntriesForCompany(
            IReadOnlyList<SalaryEntry> sourceEntries,
            string? employeeId,
            string employeeFolder,
            EmployerCompany company,
            out decimal hourlyRate)
        {
            foreach (var firmName in GetKnownCompanyNames(company))
            {
                if (TryGetHourlyRateFromEntries(sourceEntries, employeeId, employeeFolder, firmName, out hourlyRate))
                    return true;
            }

            hourlyRate = 0;
            return false;
        }

        private static bool TryGetInheritedNoteForCompanyEmployee(
            IReadOnlyDictionary<string, string> prevNotes,
            string? employeeId,
            string? employeeFolder,
            EmployerCompany company,
            out string note)
        {
            foreach (var firmName in GetKnownCompanyNames(company))
            {
                if (prevNotes.TryGetValue(BuildEmployeeFirmKey(employeeId, employeeFolder, firmName), out var found)
                    && !string.IsNullOrEmpty(found))
                {
                    note = found;
                    return true;
                }
            }

            note = string.Empty;
            return false;
        }

        private bool CanEditSalaryFirm(string firmName, string actionName)
        {
            if (CanEditSalaryFirmSilently(firmName))
                return true;

            ShowSalaryViewOnlyWarning();
            return false;
        }

        private bool CanEditSalaryFirmSilently(string firmName)
        {
            var company = FindCompanyByName(firmName);
            return company != null
                ? PolicyService.CanEditCompany(company)
                : PolicyService.CanEditEmployer(null, firmName, null);
        }

        private bool CanEditSalaryEntries(IEnumerable<SalaryEntry> entries, string actionName)
        {
            foreach (var firmName in entries
                         .Select(entry => entry.FirmName)
                         .Where(name => !string.IsNullOrWhiteSpace(name))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!CanEditSalaryFirmSilently(firmName))
                {
                    ShowSalaryViewOnlyWarning();
                    return false;
                }
            }

            return true;
        }

        private bool CanEditExpensesForSelectedFirm()
        {
            if (!CanEditSalaryModule)
                return false;

            var allLabel = L("FinFilterAll") ?? "All";
            if (string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel)
                return false;

            return CanEditSalaryFirmSilently(_selectedFirmFilter);
        }

        private bool CanRemoveExpense(string? expenseId)
        {
            if (string.IsNullOrWhiteSpace(expenseId))
                return false;

            var item = FirmExpenses.FirstOrDefault(expense => expense.Id == expenseId);
            return item != null && item.CanEdit;
        }

        private void RefreshSalaryEditCapability()
        {
            OnPropertyChanged(nameof(ShowSalaryViewOnlyBadge));
            OnPropertyChanged(nameof(CanEditAnyVisibleSalary));
            OnPropertyChanged(nameof(CanEditVisibleSalaryData));
            OnPropertyChanged(nameof(CanEditSelectedFirmExpenses));
            OnPropertyChanged(nameof(CanEditSelectedSalaryEntry));
            CommandManager.InvalidateRequerySuggested();
        }

        private void ShowSalaryViewOnlyWarning()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastViewOnlyWarningUtc).TotalSeconds < 2)
                return;

            _lastViewOnlyWarningUtc = now;
            var message = L("FinSalaryViewOnlyMessage")
                ?? "You have view-only access. You cannot change data.";
            StatusMessage = message;
            ToastService.Instance.Warning(message);
        }

        private bool CanEditSalaryEntriesSilently(IEnumerable<SalaryEntry> entries)
        {
            foreach (var firmName in entries
                         .Select(entry => entry.FirmName)
                         .Where(name => !string.IsNullOrWhiteSpace(name))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!CanEditSalaryFirmSilently(firmName))
                    return false;
            }

            return true;
        }

        private async Task GoBackAsync()
        {
            if (!HasUnsavedSalaryChanges())
            {
                _navigationService.NavigateTo<FinanceTablesViewModel>();
                return;
            }

            var changedEntries = BuildChangedEntriesForSave();
            if (!CanEditSalaryModule || !CanEditSalaryEntriesSilently(changedEntries))
            {
                LoggingService.LogInfo(
                    "Salary.GoBack",
                    "Leaving salary screen without auto-save because current user has view-only access.");
                _navigationService.NavigateTo<FinanceTablesViewModel>();
                return;
            }

            if (await SaveReportAsync())
                _navigationService.NavigateTo<FinanceTablesViewModel>();
        }

        private async Task LoadReportAsync()
        {
            var loadVersion = Interlocked.Increment(ref _loadReportVersion);
            try
            {
            var totalSw = Stopwatch.StartNew();
            long snapshotMs = 0;
            long buildEntriesMs = 0;
            long saveMs = 0;
            long ghostsMs = 0;
            long uiRecalcMs = 0;
            long rebuildFirmFilterMs = 0;
            long refreshActiveFieldsMs = 0;
            long refreshAdvanceSumsMs = 0;
            long expensesMs = 0;
            long nextMonthMs = 0;

            IsLoading = true;
            UpdateMonthDisplay();

            // Capture UI-bound state before going to background
            var fieldList = ActiveCustomFields.ToList();
            var year = _selectedYear;
            var month = _selectedMonth;
            var monthEnd = new DateTime(year, month, 1).AddMonths(1).AddDays(-1);
            var companiesSnapshot = GetVisibleAccessibleCompanies(year, month);

            // Build all entries in background — no UI thread blocking
            var snapshotSw = Stopwatch.StartNew();
            var employeesSnapshot = await Task.Run(() => BuildEmployeesSnapshot(companiesSnapshot));
            snapshotMs = snapshotSw.ElapsedMilliseconds;

            BuildEntriesTimingMetrics buildTiming;
            var buildEntriesSw = Stopwatch.StartNew();
            var (newEntries, needResave, activeFoldersByFirm, timedBuildMetrics) = await Task.Run(() =>
                BuildEntriesBackground(fieldList, year, month, monthEnd, companiesSnapshot, employeesSnapshot));
            buildEntriesMs = buildEntriesSw.ElapsedMilliseconds;
            buildTiming = timedBuildMetrics;

            // Set IsFinished (fast loop, no I/O)
            foreach (var entry in newEntries)
            {
                var fn = NormalizeEmployeePath(entry.EmployeeFolder);
                entry.IsFinished = !activeFoldersByFirm.TryGetValue(entry.FirmName, out var active)
                                   || !active.Contains(fn);
            }

            var refreshAdvanceSumsSw = Stopwatch.StartNew();
            await ApplyAdvanceSumsToEntriesAsync(newEntries, year, month);
            refreshAdvanceSumsMs = refreshAdvanceSumsSw.ElapsedMilliseconds;

            if (!IsCurrentLoad(loadVersion, year, month))
            {
                LoggingService.LogInfo(
                    "Salary.LoadReport",
                    $"Skipped stale load for {year:D4}-{month:D2}; current selection is {_selectedYear:D4}-{_selectedMonth:D2}.");
                return;
            }

            // Bulk-update ObservableCollection. Temporarily drop grouping so each Add does not
            // rebuild DataGrid groups (main freeze on weak PCs with 100+ rows).
            foreach (var old in Entries)
                old.PropertyChanged -= OnEntryChanged;

            var groupDescriptions = GroupedEntries.GroupDescriptions.Cast<GroupDescription>().ToList();
            GroupedEntries.GroupDescriptions.Clear();
            var previousFilter = GroupedEntries.Filter;
            GroupedEntries.Filter = null;

            Entries.Clear();
            _originalNotes.Clear();
            _originalEntrySnapshots.Clear();
            _dirtySalaryEntryKeys.Clear();
            _editingSalaryEntryKey = null;
            ClearPendingSalaryConflictsForMonth(year, month);
            if (_deferredSalarySyncYear == year && _deferredSalarySyncMonth == month)
                _deferredSalarySyncReload = _deferredFullLoad = false;
            foreach (var entry in newEntries)
            {
                entry.CanEditSalary = CanEditSalaryEntry(entry);
                entry.PropertyChanged += OnEntryChanged;
                Entries.Add(entry);
                var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                _originalNotes[key] = entry.Note;
                _originalEntrySnapshots[key] = SalaryEntrySnapshot.From(entry);

                // Advance was recomputed before snapshots; if Net no longer matches the
                // last persisted SavedNetSalary, keep the row dirty so an explicit Save
                // updates Dashboard/Telegram without rewriting on every open.
                if (!IsSalaryReadOnly && entry.NetSalary != entry.SavedNetSalary)
                {
                    _dirtySalaryEntryKeys.Add(key);
                    IsDirty = true;
                }
            }

            foreach (var description in groupDescriptions)
                GroupedEntries.GroupDescriptions.Add(description);
            GroupedEntries.Filter = previousFilter;
            GroupedEntries.Refresh();
            _loadedReportYear = year;
            _loadedReportMonth = month;
            _hasLoadedReport = true;

            var uiRecalcSw = Stopwatch.StartNew();
            var rebuildFirmFilterSw = Stopwatch.StartNew();
            RebuildFirmFilter();
            rebuildFirmFilterMs = rebuildFirmFilterSw.ElapsedMilliseconds;

            var refreshActiveFieldsSw = Stopwatch.StartNew();
            RefreshActiveFields();
            refreshActiveFieldsMs = refreshActiveFieldsSw.ElapsedMilliseconds;
            uiRecalcMs = uiRecalcSw.ElapsedMilliseconds;

            var expensesSw = Stopwatch.StartNew();
            LoadExpenses();
            expensesMs = expensesSw.ElapsedMilliseconds;

            // Opening a month is read-only. Orphan/canonical cleanup may change the in-memory
            // grid, but must never rewrite the month DB until the user edits and saves.
            if (needResave)
            {
                LoggingService.LogInfo(
                    "Salary.LoadReport",
                    $"Open-only: skipped automatic resave for {year:D4}-{month:D2} after orphan/canonical cleanup. entries={Entries.Count}, sharedWas={buildTiming.SharedEntriesCount}.");
            }

            var nextMonthSw = Stopwatch.StartNew();
            // Reuse the init scan when still fresh — avoids a second GetAvailableSalaryMonths on open.
            await RefreshAvailableSalaryMonthsAsync(force: false);
            nextMonthMs = nextMonthSw.ElapsedMilliseconds;

            totalSw.Stop();
            LoggingService.LogInfo(
                "Timing.BuildEntries",
                $"BuildEntriesBackground {year:D4}-{month:D2} total={buildTiming.TotalMs}ms | " +
                $"archived={buildTiming.ArchivedMs}ms | firmHistory={buildTiming.FirmHistoryMs}ms | " +
                $"periodMap={buildTiming.PeriodMapMs}ms | prev={buildTiming.PrevMonthMs}ms | " +
                $"current={buildTiming.CurrentMonthMs}ms | canonicalize={buildTiming.CanonicalizeMs}ms" +
                $"(resolve={buildTiming.CanonicalizeResolveMs}ms,idLookup={buildTiming.CanonicalizeIdLookupMs}ms) | " +
                $"activeMissing={buildTiming.ActiveMissingMs}ms | archivedLoop={buildTiming.ArchivedLoopMs}ms | " +
                $"companies={buildTiming.CompaniesCount} | sharedEntries={buildTiming.SharedEntriesCount} | " +
                $"prevEntries={buildTiming.PrevEntriesCount} | historyEntries={buildTiming.HistoryEntriesCount} | " +
                $"activeEmployees={buildTiming.ActiveEmployeesCount}");
            LoggingService.LogInfo(
                "Timing.LoadReport",
                $"LoadReportAsync {year:D4}-{month:D2} total={totalSw.ElapsedMilliseconds}ms | " +
                $"Snapshot={snapshotMs}ms | BuildEntries={buildEntriesMs}ms | Save={saveMs}ms | " +
                $"Ghosts={ghostsMs}ms | UIRecalc={uiRecalcMs}ms(rebuild={rebuildFirmFilterMs}ms,activeFields={refreshActiveFieldsMs}ms,advanceSums={refreshAdvanceSumsMs}ms) | Expenses={expensesMs}ms | " +
                $"NextMonth={nextMonthMs}ms");

            IsLoading = false;
            StatusMessage = ShowSalaryViewOnlyBadge
                ? (L("FinSalaryViewOnlyHint") ?? "View-only access. Data cannot be changed.")
                : (L("FinSalaryLoaded") ?? "Loaded");
            RefreshSalaryEditCapability();
            DataLoaded?.Invoke();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.LoadReport", ex);
            }
            finally
            {
                if (loadVersion == Volatile.Read(ref _loadReportVersion))
                    IsLoading = false;
            }
        }

        public bool HasUnsavedSalaryChanges()
        {
            return IsDirty
                   || _dirtySalaryEntryKeys.Count > 0
                   || EntriesHaveSnapshotChanges(Entries);
        }

        public bool CanPersistUnsavedSalaryChanges => CanEditSalaryModule;

        public Task<bool> PersistUnsavedSalaryChangesAsync() => SaveReportAsync();

        private bool IsCurrentLoad(int loadVersion, int year, int month)
        {
            return loadVersion == Volatile.Read(ref _loadReportVersion)
                   && year == _selectedYear
                   && month == _selectedMonth;
        }

        private bool IsPostgresRuntimeStorage => AppDataStorageFactory.IsPostgresEnabled(_appSettingsService.Settings);

        private (List<SalaryEntry> entries, bool needResave, Dictionary<string, HashSet<string>> activeFoldersByFirm, BuildEntriesTimingMetrics timing)
            BuildEntriesBackground(List<CustomSalaryField> fieldList, int year, int month, DateTime monthEnd,
                                   List<EmployerCompany> companies, SalaryEmployeesSnapshot employeesSnapshot)
        {
            _ = monthEnd;
            var serviceSnapshot = new SalaryMonthDisplayService.EmployeesSnapshot();
            foreach (var kv in employeesSnapshot.EmployeesByFirm)
                serviceSnapshot.EmployeesByFirm[kv.Key] = kv.Value;
            foreach (var kv in employeesSnapshot.FirstEmployeeIdByFullName)
                serviceSnapshot.FirstEmployeeIdByFullName[kv.Key] = kv.Value;

            var result = _salaryMonthDisplayService.BuildEntries(fieldList, year, month, companies, serviceSnapshot);
            var t = result.Timing;
            var timing = new BuildEntriesTimingMetrics
            {
                TotalMs = t.TotalMs,
                ArchivedMs = t.ArchivedMs,
                FirmHistoryMs = t.FirmHistoryMs,
                PeriodMapMs = t.PeriodMapMs,
                PrevMonthMs = t.PrevMonthMs,
                CurrentMonthMs = t.CurrentMonthMs,
                CanonicalizeMs = t.CanonicalizeMs,
                CanonicalizeResolveMs = t.CanonicalizeResolveMs,
                CanonicalizeIdLookupMs = t.CanonicalizeIdLookupMs,
                ActiveMissingMs = t.ActiveMissingMs,
                ArchivedLoopMs = t.ArchivedLoopMs,
                CompaniesCount = t.CompaniesCount,
                SharedEntriesCount = t.SharedEntriesCount,
                PrevEntriesCount = t.PrevEntriesCount,
                HistoryEntriesCount = t.HistoryEntriesCount,
                ActiveEmployeesCount = t.ActiveEmployeesCount,
                IsComplete = result.IsComplete
            };

            return (result.Entries, result.NeedResave, result.ActiveFoldersByFirm, timing);
        }

        private static List<EmployeeSummary> GetEmployeesForFirmSnapshot(string companyName, SalaryEmployeesSnapshot snapshot)
        {
            return snapshot.EmployeesByFirm.TryGetValue(companyName, out var employees)
                ? employees
                : new List<EmployeeSummary>();
        }

        private string? TryResolveEmployeeIdBackground(string employeeFolder, string fullName,
                                                        SalaryEmployeesSnapshot employeesSnapshot, out long resolveMs)
        {
            var resolveSw = Stopwatch.StartNew();
            var folder = _financeService.ResolveEmployeeFolder(employeeFolder);
            resolveMs = resolveSw.ElapsedMilliseconds;
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                var data = _employeeService.LoadEmployeeData(folder);
                if (data != null && !string.IsNullOrEmpty(data.UniqueId))
                    return data.UniqueId;
            }

            return employeesSnapshot.FirstEmployeeIdByFullName.TryGetValue(fullName, out var employeeId)
                ? employeeId
                : null;
        }

        private string? TryResolveEmployeeId(string employeeFolder, string fullName)
        {
            var folder = _financeService.ResolveEmployeeFolder(employeeFolder);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            {
                var data = _employeeService.LoadEmployeeData(folder);
                if (data != null && !string.IsNullOrEmpty(data.UniqueId))
                    return data.UniqueId;
            }

            var companiesForResolve = _companyService.Companies;
            if (companiesForResolve != null)
            {
                foreach (var company in companiesForResolve)
                {
                    var employees = _employeeService.GetEmployeesForFirm(company.Name);
                    var match = employees.FirstOrDefault(e => e.FullName == fullName && !string.IsNullOrEmpty(e.UniqueId));
                    if (match != null) return match.UniqueId;
                }
            }

            return null;
        }

        private SalaryHistoryRecord? TryGetSalaryHistoryRecord(string employeeFolder, string? employeeId, string firmName, int year, int month)
        {
            try
            {
                var resolvedFolder = _financeService.ResolveEmployeeFolder(employeeFolder, employeeId);
                var history = _financeService.SalaryHistoryService.LoadSalaryHistoryFromResolvedFolder(resolvedFolder, employeeId);
                return history.FirstOrDefault(record =>
                    record.Year == year
                    && record.Month == month
                    && string.Equals(record.FirmName, firmName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.TryGetSalaryHistoryRecord", ex);
                return null;
            }
        }

        private static SalaryEntry CreateSalaryEntryFromHistory(
            SalaryHistoryRecord record,
            string employeeId,
            string employeeFolder,
            string fullName,
            string firmName,
            List<CustomSalaryField> fieldList)
        {
            var entry = new SalaryEntry
            {
                EmployeeId = employeeId,
                EmployeeFolder = employeeFolder,
                FullName = string.IsNullOrWhiteSpace(record.FullName) ? fullName : record.FullName,
                FirmName = firmName,
                HoursWorked = record.HoursWorked,
                HourlyRate = record.HourlyRate,
                Advance = record.Advance,
                SavedNetSalary = record.NetSalary,
                Status = "paid",
                Note = record.Note ?? string.Empty,
                CustomValues = new Dictionary<string, decimal>(record.CustomValues, StringComparer.OrdinalIgnoreCase),
                FieldDefinitions = fieldList
            };
            entry.RecalcNet();
            return entry;
        }

        // Synchronously decides whether the "next month" arrow should be shown, based on the cached
        // set of available months for the CURRENT selection. Always writes a value (never bails out),
        // so navigating back can't leave a stale flag behind. Instant and race-free.
        private void RecomputeNextMonthExists()
        {
            var set = _availableSalaryMonths;
            if (set == null)
                return;

            var next = new DateTime(_selectedYear, _selectedMonth, 1).AddMonths(1);
            NextMonthExists = set.Contains((next.Year, next.Month));
        }

        private void ApplyAvailableSalaryMonths(IReadOnlyList<(int year, int month)> months)
        {
            var set = new HashSet<(int year, int month)>();
            foreach (var m in months)
                set.Add((m.year, m.month));

            _availableSalaryMonths = set;
            _availableSalaryMonthsCachedAtUtc = DateTime.UtcNow;
            RecomputeNextMonthExists();
        }

        private void InvalidateAvailableSalaryMonthsCache()
        {
            _availableSalaryMonthsCachedAtUtc = DateTime.MinValue;
        }

        // Rebuilds the available-months snapshot from storage (background) and recomputes the flag for
        // whatever month is selected when the query returns. Picks up months created on other PCs.
        // Skips disk/DB scan when a fresh cache from init/previous refresh still applies.
        private async Task RefreshAvailableSalaryMonthsAsync(bool force = false)
        {
            try
            {
                if (!force
                    && _availableSalaryMonths != null
                    && DateTime.UtcNow - _availableSalaryMonthsCachedAtUtc < AvailableSalaryMonthsCacheTtl)
                {
                    RecomputeNextMonthExists();
                    return;
                }

                var months = await Task.Run(() => _financeService.GetAvailableSalaryMonths());
                ApplyAvailableSalaryMonths(months);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.RefreshAvailableSalaryMonthsAsync", ex);
            }
        }

        private static readonly HashSet<string> _recalcProperties = new()
        {
            nameof(SalaryEntry.HoursWorked), nameof(SalaryEntry.HourlyRate),
            nameof(SalaryEntry.GrossSalary), nameof(SalaryEntry.NetSalary),
            nameof(SalaryEntry.Advance), nameof(SalaryEntry.IsPaid), "Item[]"
        };

        private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != null && _recalcProperties.Contains(e.PropertyName))
                ScheduleRecalcTotals();

            if (_suppressEntryChangeTracking)
                return;

            if (IsSalaryReadOnly)
                return;

            IsDirty = true;
            if (sender is SalaryEntry changedEntry)
                _dirtySalaryEntryKeys.Add(BuildEmployeeFirmKey(changedEntry.EmployeeId, changedEntry.EmployeeFolder, changedEntry.FirmName));

            if (e.PropertyName == nameof(SalaryEntry.HourlyRate) && sender is SalaryEntry entry)
                ScheduleRatePropagation(entry);
        }

        private void ScheduleRatePropagation(SalaryEntry entry)
        {
            var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
            var request = new RatePropagationRequest(
                key,
                entry.EmployeeId,
                entry.EmployeeFolder,
                entry.FirmName,
                entry.FullName,
                entry.HourlyRate,
                _selectedYear,
                _selectedMonth);
            var cts = new CancellationTokenSource();
            CancellationTokenSource? previous = null;

            lock (_ratePropagationGate)
            {
                if (_ratePropagationCtsByKey.TryGetValue(key, out var existing))
                    previous = existing;

                _ratePropagationCtsByKey[key] = cts;
            }

            previous?.Cancel();
            _ = RunRatePropagationAsync(request, cts);
        }

        private async Task RunRatePropagationAsync(RatePropagationRequest request, CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(500, cts.Token);
                await Task.Run(() => PropagateRateForwardCore(request, cts.Token), cts.Token);
            }
            catch (OperationCanceledException)
            {
                // A newer rate edit superseded this propagation.
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.PropagateRateForwardAsync", ex);
            }
            finally
            {
                lock (_ratePropagationGate)
                {
                    if (_ratePropagationCtsByKey.TryGetValue(request.Key, out var current) && ReferenceEquals(current, cts))
                        _ratePropagationCtsByKey.Remove(request.Key);
                }

                cts.Dispose();
            }
        }

        private void PropagateRateForwardCore(RatePropagationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _financeService.UpdateHourlyRateForward(request.EmployeeId, request.EmployeeFolder, request.FirmName, request.NewRate, request.FromYear, request.FromMonth, token);
        }

        private void InitFirstMonth()
        {
            var fieldList = ActiveCustomFields.ToList();
            var initMonthEnd = new DateTime(_selectedYear, _selectedMonth, 1).AddMonths(1).AddDays(-1);

            var companiesInit = GetVisibleAccessibleCompanies(_selectedYear, _selectedMonth);
            if (companiesInit != null)
            {
                foreach (var company in companiesInit)
                {
                    var employees = _employeeService.GetEmployeesForFirm(company.Name);
                foreach (var emp in employees.Where(e => e.Status == "Active" && !e.FullName.Contains("Archived")))
                {
                    if (!EmployeeWorkedInMonth(emp, _selectedYear, _selectedMonth))
                        continue;

                    var entry = new SalaryEntry
                    {
                        EmployeeId = emp.UniqueId,
                        EmployeeFolder = emp.EmployeeFolder,
                        FullName = emp.FullName,
                        FirmName = company.Name,
                        HourlyRate = GetDefaultRate(emp.EmployeeFolder),
                        HoursWorked = 0,
                        FieldDefinitions = fieldList
                    };

                    entry.RecalcNet();
                    entry.CanEditSalary = CanEditSalaryEntry(entry);
                    entry.PropertyChanged += OnEntryChanged;
                    Entries.Add(entry);
                }
                }
            }
        }

        private async Task CreateNextMonthAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("створити наступний місяць зарплат"))
                return;

            if (!await SaveReportAsync())
                return;

            var next = new DateTime(_selectedYear, _selectedMonth, 1).AddMonths(1);
            _selectedYear = next.Year;
            _selectedMonth = next.Month;
            OnPropertyChanged(nameof(SelectedYear));
            OnPropertyChanged(nameof(SelectedMonth));
            UpdateMonthDisplay();

            var previousEntries = Entries.ToList();

            foreach (var old in previousEntries)
                old.PropertyChanged -= OnEntryChanged;

            foreach (var e in previousEntries)
            {
                var canonicalId = TryResolveEmployeeId(e.EmployeeFolder, e.FullName);
                if (!string.IsNullOrEmpty(canonicalId))
                    e.EmployeeId = canonicalId;

                var resolvedFolder = _financeService.ResolveEmployeeFolder(e.EmployeeFolder, e.EmployeeId);
                if (!string.IsNullOrEmpty(resolvedFolder))
                    e.EmployeeFolder = resolvedFolder;
            }

            var prevNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pe in previousEntries)
            {
                if (!string.IsNullOrEmpty(pe.Note))
                    prevNotes[BuildEmployeeFirmKey(pe.EmployeeId, pe.EmployeeFolder, pe.FirmName)] = pe.Note;
            }

            Entries.Clear();

            var fieldList = ActiveCustomFields.ToList();
            var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var nextMonthEnd = new DateTime(_selectedYear, _selectedMonth, 1).AddMonths(1).AddDays(-1);
            var companiesCreate = GetVisibleAccessibleCompanies(_selectedYear, _selectedMonth);
            var allowedFirmNames = companiesCreate
                .SelectMany(GetKnownCompanyNames)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (companiesCreate != null)
            {
                foreach (var company in companiesCreate)
                {
                    var employees = _employeeService.GetEmployeesForFirm(company.Name);
                foreach (var emp in employees.Where(e => e.Status == "Active"))
                {
                    if (!EmployeeWorkedInMonth(emp, _selectedYear, _selectedMonth))
                        continue;

                    if (HasExistingSalaryEntryForCompanyEmployee(emp.UniqueId, emp.EmployeeFolder, company, existingKeys))
                        continue;

                    var key = BuildEmployeeFirmKey(emp.UniqueId, emp.EmployeeFolder, company.Name);
                    TryGetInheritedNoteForCompanyEmployee(prevNotes, emp.UniqueId, emp.EmployeeFolder, company, out var inheritedNote);

                    var entry = new SalaryEntry
                    {
                        EmployeeId = emp.UniqueId,
                        EmployeeFolder = emp.EmployeeFolder,
                        FullName = emp.FullName,
                        FirmName = company.Name,
                        HourlyRate = TryGetHourlyRateFromEntriesForCompany(previousEntries, emp.UniqueId, emp.EmployeeFolder, company, out var prevRate)
                            ? prevRate
                            : GetDefaultRate(emp.EmployeeFolder),
                        HoursWorked = 0,
                        Note = inheritedNote ?? string.Empty,
                        FieldDefinitions = fieldList
                    };

                    entry.RecalcNet();
                    entry.CanEditSalary = CanEditSalaryEntry(entry);
                    entry.PropertyChanged += OnEntryChanged;
                    Entries.Add(entry);
                    existingKeys.Add(key);
                }
                }
            }

            var allHistoryEntries = new List<ArchivedEmployeeSummary>();
            allHistoryEntries.AddRange(_employeeService.GetArchivedEmployees());
            allHistoryEntries.AddRange(_employeeService.GetActiveEmployeeFirmHistory());

            foreach (var arc in allHistoryEntries)
            {
                if (!ArchivedWorkedInMonth(arc, _selectedYear, _selectedMonth))
                    continue;

                var firmName = ResolveCanonicalFirmName(arc.FirmName, companiesCreate ?? new List<EmployerCompany>());
                if (string.IsNullOrEmpty(firmName)) continue;
                if (!allowedFirmNames.Contains(arc.FirmName)) continue;

                    var key = BuildEmployeeFirmKey(arc.UniqueId, arc.EmployeeFolder, firmName);
                if (existingKeys.Contains(key)) continue;

                prevNotes.TryGetValue(BuildEmployeeFirmKey(arc.UniqueId, arc.EmployeeFolder, arc.FirmName), out var inheritedNote);
                if (string.IsNullOrEmpty(inheritedNote))
                    prevNotes.TryGetValue(key, out inheritedNote);

                var historyCompany = FindCompanyByName(firmName);
                var entry = new SalaryEntry
                {
                        EmployeeId = arc.UniqueId,
                    EmployeeFolder = arc.EmployeeFolder,
                    FullName = arc.FullName,
                    FirmName = firmName,
                    HourlyRate = historyCompany != null
                        && TryGetHourlyRateFromEntriesForCompany(previousEntries, arc.UniqueId, arc.EmployeeFolder, historyCompany, out var prevArcRate)
                        ? prevArcRate
                        : TryGetHourlyRateFromEntries(previousEntries, arc.UniqueId, arc.EmployeeFolder, arc.FirmName, out prevArcRate)
                            ? prevArcRate
                            : GetDefaultRate(arc.EmployeeFolder),
                    HoursWorked = 0,
                    Note = inheritedNote ?? string.Empty,
                    FieldDefinitions = fieldList
                };

                entry.RecalcNet();
                entry.CanEditSalary = CanEditSalaryEntry(entry);
                entry.PropertyChanged += OnEntryChanged;
                Entries.Add(entry);
                existingKeys.Add(key);
            }

            RebuildFirmFilter();
            RefreshActiveFields();
            await RefreshAdvanceSumsAsync();
            LoadExpenses();

            // Align loaded-month markers with the newly selected month so PostgreSQL
            // stale-save protection does not block persisting the created month.
            _originalNotes.Clear();
            _originalEntrySnapshots.Clear();
            _dirtySalaryEntryKeys.Clear();
            _editingSalaryEntryKey = null;
            _loadedReportYear = _selectedYear;
            _loadedReportMonth = _selectedMonth;
            _hasLoadedReport = true;

            if (!await SaveReportAsync(forceSaveAllEntries: true))
            {
                LoggingService.LogWarning(
                    "Salary.CreateNextMonth",
                    $"Failed to persist new month {_selectedYear:D4}-{_selectedMonth:D2}. UI kept in memory until a successful save.");
                if (IsPostgresRuntimeStorage && _financeService.LastSalaryConflictMessage is { Length: > 0 } alreadyThere)
                {
                    // Another PC has already made this month: show that one instead of the new empty table.
                    await LoadReportAsync();
                    await RefreshAvailableSalaryMonthsAsync(force: true);
                    StatusMessage = alreadyThere;
                }
                return;
            }

            await RefreshAvailableSalaryMonthsAsync(force: true);
        }

        private decimal GetDefaultRate(string employeeFolder)
        {
            var jsonPath = System.IO.Path.Combine(employeeFolder, "employee.json");
            if (File.Exists(jsonPath))
            {
                try
                {
                    var json = SafeFileService.ReadAllText(jsonPath);
                    var data = System.Text.Json.JsonSerializer.Deserialize<EmployeeModels.EmployeeData>(json);
                    if (data != null && data.HourlySalary > 0)
                        return data.HourlySalary;
                }
                catch (Exception ex) { LoggingService.LogError("SalaryViewModel.GetDefaultRate", ex); }
            }
            return 160;
        }

        private void RebuildFirmFilter()
        {
            var allLabel = L("FinFilterAll") ?? "All";
            var firms = Entries.Select(e => e.FirmName).Distinct().OrderBy(f => f).ToList();

            AvailableFirms = new ObservableCollection<string>(new[] { allLabel }.Concat(firms));

            if (_selectedFirmFilter != allLabel && !firms.Contains(_selectedFirmFilter))
                SelectedFirmFilter = allLabel;
        }

        private void ApplyFilter()
        {
            var allLabel = L("FinFilterAll") ?? "All";
            bool hasFirmFilter = !string.IsNullOrEmpty(_selectedFirmFilter) && _selectedFirmFilter != allLabel;
            bool hasSearch = !string.IsNullOrWhiteSpace(_searchText);

            if (!hasFirmFilter && !hasSearch)
                GroupedEntries.Filter = null;
            else
            {
                var search = _searchText?.Trim() ?? "";
                GroupedEntries.Filter = obj =>
                {
                    if (obj is not SalaryEntry e) return false;
                    if (hasFirmFilter && !string.Equals(e.FirmName, _selectedFirmFilter, StringComparison.OrdinalIgnoreCase)) return false;
                    if (hasSearch && !(e.FullName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                        || e.FirmName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)) return false;
                    return true;
                };
            }

            GroupedEntries.Refresh();
            RecalcTotals();
        }

        private IEnumerable<SalaryEntry> VisibleEntries()
        {
            var allLabel = L("FinFilterAll") ?? "All";
            IEnumerable<SalaryEntry> result = Entries;
            if (!string.IsNullOrEmpty(_selectedFirmFilter) && _selectedFirmFilter != allLabel)
                result = result.Where(e => string.Equals(e.FirmName, _selectedFirmFilter, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(_searchText))
            {
                var search = _searchText.Trim();
                result = result.Where(e => e.FullName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
            }
            return result;
        }

        private void ScheduleRecalcTotals()
        {
            if (_recalcTotalsScheduled)
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                // Avoid Dispatcher.CurrentDispatcher (could be a worker thread whose queue never pumps).
                RecalcTotalsCore();
                return;
            }

            _recalcTotalsScheduled = true;
            var version = Volatile.Read(ref _recalcTotalsVersion);
            dispatcher.BeginInvoke(new Action(() =>
            {
                // Stale callbacks must not clear the flag — a newer schedule may already be pending.
                if (version != Volatile.Read(ref _recalcTotalsVersion))
                    return;

                _recalcTotalsScheduled = false;
                RecalcTotalsCore();
            }), DispatcherPriority.Background);
        }

        /// <summary>
        /// Runs totals immediately and cancels any pending coalesced recalc.
        /// Used after filter/load/bulk actions and before Save.
        /// </summary>
        private void RecalcTotals()
        {
            Interlocked.Increment(ref _recalcTotalsVersion);
            _recalcTotalsScheduled = false;
            RecalcTotalsCore();
        }

        private void RecalcTotalsCore()
        {
            var visible = VisibleEntries().ToList();
            TotalGross = visible.Sum(e => e.GrossSalary);
            TotalNet = visible.SumPayable();
            TotalHours = visible.Sum(e => e.HoursWorked);
            TotalEmployees = visible.Count;
            TotalExpenses = FirmExpenses.Sum(ex => ex.Amount);
            GrandTotal = TotalNet + TotalExpenses;

            PaidCount = visible.Count(e => e.IsPaid);
            PaidDisplay = $"{PaidCount}/{visible.Count}";
            AllPaid = visible.Count > 0 && PaidCount == visible.Count;

            StatPaid = visible.Where(e => e.IsPaid).SumPayable();
            StatRemaining = visible.Where(e => !e.IsPaid).SumPayable();
            StatAdvances = visible.Sum(e => e.Advance);

            decimal addSum = 0, subSum = 0;
            foreach (var entry in visible)
            {
                if (entry.FieldDefinitions == null) continue;
                foreach (var f in entry.FieldDefinitions)
                {
                    if (!entry.CustomValues.TryGetValue(f.Id, out var val) || val == 0) continue;
                    if (f.Operation == FieldOperation.Add) addSum += val;
                    else if (f.Operation == FieldOperation.Subtract) subSum += val;
                }
            }
            StatCustomAdd = addSum;
            StatCustomSub = subSum;

            var summarySource = string.IsNullOrWhiteSpace(_searchText) ? Entries : (IEnumerable<SalaryEntry>)visible;
            var desiredSummaries = summarySource
                .GroupBy(e => e.FirmName)
                .Select(g => new FirmSalarySummary
                {
                    FirmName = g.Key,
                    TotalGross = g.Sum(e => e.GrossSalary),
                    TotalNet = g.SumPayable(),
                    TotalHours = g.Sum(e => e.HoursWorked),
                    EmployeeCount = g.Count(),
                    PaidCount = g.Count(e => e.IsPaid),
                    IsSelected = string.Equals(g.Key, _selectedFirmFilter, StringComparison.OrdinalIgnoreCase)
                })
                .OrderByDescending(s => s.TotalGross)
                .ToList();

            SyncFirmSummaries(desiredSummaries);
            OnPropertyChanged(nameof(FirmsSectionSummaryText));
        }

        /// <summary>
        /// Updates firm cards in place (INPC + Move) instead of replacing the collection,
        /// so ItemsControl does not rebuild ~27 Button templates on every hours commit.
        /// </summary>
        private void SyncFirmSummaries(List<FirmSalarySummary> desired)
        {
            var existingByName = new Dictionary<string, FirmSalarySummary>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in FirmSummaries)
            {
                if (!existingByName.ContainsKey(item.FirmName))
                    existingByName[item.FirmName] = item;
            }

            var desiredNames = new HashSet<string>(desired.Select(d => d.FirmName), StringComparer.OrdinalIgnoreCase);
            for (var i = FirmSummaries.Count - 1; i >= 0; i--)
            {
                if (!desiredNames.Contains(FirmSummaries[i].FirmName))
                    FirmSummaries.RemoveAt(i);
            }

            existingByName.Clear();
            foreach (var item in FirmSummaries)
                existingByName[item.FirmName] = item;

            foreach (var next in desired)
            {
                if (existingByName.TryGetValue(next.FirmName, out var existing))
                {
                    existing.TotalGross = next.TotalGross;
                    existing.TotalNet = next.TotalNet;
                    existing.TotalHours = next.TotalHours;
                    existing.EmployeeCount = next.EmployeeCount;
                    existing.PaidCount = next.PaidCount;
                    existing.IsSelected = next.IsSelected;
                }
                else
                {
                    FirmSummaries.Add(next);
                    existingByName[next.FirmName] = next;
                }
            }

            for (var target = 0; target < desired.Count; target++)
            {
                var name = desired[target].FirmName;
                var current = -1;
                for (var i = 0; i < FirmSummaries.Count; i++)
                {
                    if (string.Equals(FirmSummaries[i].FirmName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        current = i;
                        break;
                    }
                }

                if (current >= 0 && current != target)
                    FirmSummaries.Move(current, target);
            }
        }

        private void SaveReport()
            => _ = SaveReportAsync();

        private async Task<bool> SaveReportAsync()
            => await SaveReportAsync(forceSaveAllEntries: false, publishSyncEvent: true);

        private async Task<bool> SaveReportAsync(bool forceSaveAllEntries)
            => await SaveReportAsync(forceSaveAllEntries, publishSyncEvent: true);

        private async Task<bool> SaveReportAsync(bool forceSaveAllEntries, bool publishSyncEvent)
        {
            // Ensure header totals match committed cell values before any post-save consumers read them.
            RecalcTotals();

            await _saveReportGate.WaitAsync();
            try
            {
                if (!PolicyService.EnsureWriteAllowed("зберегти зарплатний звіт"))
                    return false;

                var saveYear = _selectedYear;
                var saveMonth = _selectedMonth;
                var isPostgresRuntimeStorage = IsPostgresRuntimeStorage;
                if (isPostgresRuntimeStorage && IsLoading)
                {
                    StatusMessage = L("FinSalaryPostgresSaveBlockedLoading")
                        ?? "PostgreSQL save was blocked while the month is still loading. Wait until the table finishes loading and save again.";
                    LoggingService.LogWarning(
                        "Salary.Save.Blocked",
                        $"Blocked PostgreSQL save while loading {saveYear:D4}-{saveMonth:D2}.");
                    return false;
                }

                if (isPostgresRuntimeStorage
                    && (!_hasLoadedReport || _loadedReportYear != saveYear || _loadedReportMonth != saveMonth))
                {
                    StatusMessage = L("FinSalaryPostgresSaveBlockedStale")
                        ?? "PostgreSQL save was blocked because the loaded table does not match the selected month. Reload the month and save again.";
                    LoggingService.LogWarning(
                        "Salary.Save.Blocked",
                        $"Blocked stale PostgreSQL save. Selected={saveYear:D4}-{saveMonth:D2}; loaded={_loadedReportYear:D4}-{_loadedReportMonth:D2}; hasLoaded={_hasLoadedReport}.");
                    return false;
                }

                var expensesForSave = forceSaveAllEntries
                    ? BuildExpensesForSave(saveYear, saveMonth)
                    : new List<FirmExpense>();
                if (PolicyService.IsCompanyDataScopeRestricted && expensesForSave.Count > 0)
                {
                    LoggingService.LogInfo(
                        "Salary.Save.RestrictedScope",
                        $"Skipped bulk expense save for restricted business user in {saveYear:D4}-{saveMonth:D2}; salary rows will be upserted only.");
                    expensesForSave = new List<FirmExpense>();
                }

                var allLabel = L("FinFilterAll") ?? "All";
                var isFirmScopedSave = !forceSaveAllEntries
                    && !string.IsNullOrWhiteSpace(SelectedFirmFilter)
                    && !string.Equals(SelectedFirmFilter, allLabel, StringComparison.Ordinal);
                var entriesForSave = forceSaveAllEntries
                    ? Entries.ToList()
                    : BuildChangedEntriesForSave();
                var isRestrictedBusinessSave = PolicyService.IsCompanyDataScopeRestricted;
                if (!CanEditSalaryEntries(entriesForSave, "зберегти зарплатний звіт"))
                {
                    StatusMessage = L("FinSalaryViewOnlyNoEdit")
                        ?? "You do not have permission to edit salary for the selected firm.";
                    return false;
                }

                var hadDirtySalaryEntries = _dirtySalaryEntryKeys.Count > 0;
                var hadSnapshotChanges = EntriesHaveSnapshotChanges(entriesForSave);

                if (!forceSaveAllEntries && entriesForSave.Count == 0)
                {
                    StatusMessage = L("FinSalarySaved") is string clean && clean.Length > 0 ? clean : "Saved!";
                    IsDirty = _dirtySalaryEntryKeys.Count > 0 || EntriesHaveSnapshotChanges(Entries);
                    return true;
                }

                if (isPostgresRuntimeStorage && entriesForSave.Count == 0 && expensesForSave.Count == 0)
                {
                    StatusMessage = L("FinSalaryPostgresSaveBlockedEmpty")
                        ?? "PostgreSQL save was blocked because the salary table is empty. This prevents accidental deletion of the shared month.";
                    LoggingService.LogWarning(
                        "Salary.Save.Blocked",
                        $"Blocked empty PostgreSQL save for {saveYear:D4}-{saveMonth:D2}. totalEntries={Entries.Count} snapshots={_originalEntrySnapshots.Count} dirty={_dirtySalaryEntryKeys.Count}.");
                    return false;
                }

                LoggingService.LogInfo(
                    "Salary.Save",
                    $"month={saveYear:D4}-{saveMonth:D2} totalEntries={Entries.Count} " +
                    $"snapshots={_originalEntrySnapshots.Count} dirty={_dirtySalaryEntryKeys.Count} " +
                    $"toSave={entriesForSave.Count} expensesToSave={expensesForSave.Count}");

                // Persist NetSalary into SavedNetSalary only for rows about to be written.
                // Roll back on failure so the UI does not look "already saved".
                var savedNetSalaryBackup = new List<(SalaryEntry Entry, decimal Previous)>(entriesForSave.Count);
                foreach (var entry in entriesForSave)
                {
                    savedNetSalaryBackup.Add((entry, entry.SavedNetSalary));
                    entry.SavedNetSalary = entry.NetSalary;
                }

                var useEntryUpsert = (!forceSaveAllEntries || isRestrictedBusinessSave) && expensesForSave.Count == 0;
                var firmFilterForSave = SelectedFirmFilter;

                // Replace-style saves must re-merge soft-deleted rows so Save cannot wipe recycle-bin finance data.
                if (!useEntryUpsert)
                {
                    entriesForSave = MergeRecentlyDeletedEntriesForSave(
                        saveYear,
                        saveMonth,
                        entriesForSave,
                        isFirmScopedSave ? firmFilterForSave : null);
                }

                StatusMessage = L("FinSalarySaving") ?? "Збереження…";
                var saveSucceeded = useEntryUpsert
                    ? await _financeService.UpsertSalaryEntriesAsync(saveYear, saveMonth, entriesForSave).ConfigureAwait(true)
                    : isFirmScopedSave
                        ? await _financeService.SaveFirmPaymentsAsync(saveYear, saveMonth, firmFilterForSave, entriesForSave, expensesForSave).ConfigureAwait(true)
                        : await _financeService.SaveAllFirmPaymentsAsync(saveYear, saveMonth, entriesForSave, expensesForSave).ConfigureAwait(true);

                if (!saveSucceeded)
                {
                    foreach (var (entry, previous) in savedNetSalaryBackup)
                        entry.SavedNetSalary = previous;

                    StatusMessage = !string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage)
                        ? _financeService.LastSalaryConflictMessage
                        : !string.IsNullOrWhiteSpace(_financeService.LastSaveRecoveryPath)
                            ? (L("FinSalarySaveRecoveryCreated") ?? "Could not update the main file, but new data was saved to a recovery file.")
                            : (L("FinSalarySaveGenericError") ?? "Failed to save salary file.");
                    return false;
                }

                var changedNotes = CaptureNotePropagationChanges(entriesForSave);

                // Mark only successfully written rows as clean. Other firms' dirty edits must remain.
                if (forceSaveAllEntries)
                {
                    _originalNotes.Clear();
                    _originalEntrySnapshots.Clear();
                    _dirtySalaryEntryKeys.Clear();
                    foreach (var entry in Entries)
                    {
                        var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                        _originalNotes[key] = entry.Note;
                        _originalEntrySnapshots[key] = SalaryEntrySnapshot.From(entry);
                    }

                    IsDirty = false;
                }
                else
                {
                    foreach (var entry in entriesForSave)
                    {
                        var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                        _dirtySalaryEntryKeys.Remove(key);
                        _originalNotes[key] = entry.Note;
                        _originalEntrySnapshots[key] = SalaryEntrySnapshot.From(entry);
                    }

                    IsDirty = _dirtySalaryEntryKeys.Count > 0 || EntriesHaveSnapshotChanges(Entries);
                }

                StatusMessage = L("FinSalarySaved") is string s && s.Length > 0 ? s : "Saved!";

                if (changedNotes.Count > 0)
                    await PropagateNoteChangesForwardAsync(changedNotes, saveYear, saveMonth);

                var savedFirms = entriesForSave
                    .Select(entry => entry.FirmName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var changedFirm = savedFirms.Count == 1
                    ? savedFirms[0]
                    : string.Empty;
                if (publishSyncEvent && (forceSaveAllEntries || hadDirtySalaryEntries || hadSnapshotChanges || changedNotes.Count > 0))
                {
                    if (useEntryUpsert && entriesForSave.Count is > 0 and <= 25)
                    {
                        foreach (var entry in entriesForSave)
                            _syncEventService.PublishSalaryEntryChanged(saveYear, saveMonth, entry);
                    }
                    else
                    {
                        _syncEventService.PublishSalaryChanged(saveYear, saveMonth, changedFirm);
                    }
                }

                TryFlushPendingSalarySync();
                return true;
            }
            finally
            {
                _saveReportGate.Release();
            }
        }

        /// <summary>
        /// Soft-deleted employees are filtered from <see cref="Entries"/> but must remain in replace-style
        /// month writes (Postgres full replace / firm replace) until permanent purge.
        /// </summary>
        private List<SalaryEntry> MergeRecentlyDeletedEntriesForSave(
            int year,
            int month,
            List<SalaryEntry> entriesForSave,
            string? firmNameFilter)
        {
            var hideIndex = _recentlyDeletedService.BuildFinanceHideIndex();
            if (hideIndex.IsEmpty)
                return entriesForSave;

            var loaded = _financeService.TryLoadAllFirmPayments(year, month, forceReload: true);
            if (!loaded.success || loaded.entries.Count == 0)
                return entriesForSave;

            var merged = new List<SalaryEntry>(entriesForSave);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in merged)
                keys.Add(BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName));

            var restored = 0;
            foreach (var row in loaded.entries)
            {
                if (!string.IsNullOrWhiteSpace(firmNameFilter)
                    && !string.Equals(row.FirmName, firmNameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!hideIndex.Matches(row.EmployeeId, row.EmployeeFolder))
                    continue;

                var key = BuildEmployeeFirmKey(row.EmployeeId, row.EmployeeFolder, row.FirmName);
                if (!keys.Add(key))
                    continue;

                merged.Add(row);
                restored++;
            }

            if (restored > 0)
            {
                LoggingService.LogInfo(
                    "Salary.Save.MergeRecentlyDeleted",
                    $"Preserved {restored} recently-deleted salary row(s) for {year:D4}-{month:D2}.");
            }

            return merged;
        }

        private List<SalaryEntry> BuildChangedEntriesForSave()
        {
            // Firm filter is UI-only. Save must include dirty/changed rows from every firm
            // so switching the filter before Save cannot drop other firms' edits.
            if (_originalEntrySnapshots.Count == 0)
                return Entries.ToList();

            var changed = new List<SalaryEntry>();
            foreach (var entry in Entries)
            {
                var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                if (!_originalEntrySnapshots.TryGetValue(key, out var snapshot))
                {
                    if (_dirtySalaryEntryKeys.Contains(key) || HasMeaningfulSalaryData(entry))
                        changed.Add(entry);

                    continue;
                }

                if (_dirtySalaryEntryKeys.Contains(key)
                    || !snapshot.Matches(entry))
                {
                    changed.Add(entry);
                }
            }

            return changed;
        }

        private bool EntriesHaveSnapshotChanges(IEnumerable<SalaryEntry> entries)
        {
            foreach (var entry in entries)
            {
                var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                if (_originalEntrySnapshots.TryGetValue(key, out var snapshot)
                    && !snapshot.Matches(entry))
                {
                    return true;
                }
            }

            return false;
        }

        private void OnSyncEventReceived(object? sender, SyncEventReceivedEventArgs e)
        {
            if (string.Equals(e.Record.Type, "CompanyChanged", StringComparison.OrdinalIgnoreCase))
            {
                InvalidateAvailableSalaryMonthsCache();
                _financeService.MonthPaymentsService.InvalidatePaymentsCache();
                var companyDispatcher = Application.Current?.Dispatcher;
                if (companyDispatcher != null)
                {
                    _ = companyDispatcher.InvokeAsync(() =>
                    {
                        if (ServerWorkspace.IsActive ? HasOwnUnsavedRows() : ShouldDeferSalarySyncReload())
                        {
                            _deferredFullLoad = true;
                            DeferSalarySyncReload(_selectedYear, _selectedMonth,
                                "Є незбережені зміни зарплати. Оновлення після зміни фірм відкладено.");
                            return;
                        }

                        _ = LoadReportAsync();
                    });
                }
                return;
            }

            if (string.Equals(e.Record.Type, "ExpensesChanged", StringComparison.OrdinalIgnoreCase))
            {
                if (ServerWorkspace.IsActive && e.Record.Year == _selectedYear && e.Record.Month == _selectedMonth)
                    AskForRowRefresh(rows: false);
                return;
            }

            if (!string.Equals(e.Record.Type, "SalaryChanged", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(e.Record.Type, "SalaryEntryChanged", StringComparison.OrdinalIgnoreCase))
                return;

            // New/updated months from another PC — next refresh must rescan available months.
            InvalidateAvailableSalaryMonthsCache();

            if (e.Record.Year != _selectedYear || e.Record.Month != _selectedMonth)
                return;

            if (ServerWorkspace.IsActive)
            {
                AskForRowRefresh(rows: true);
                return;
            }

            if (string.Equals(e.Record.Type, "SalaryEntryChanged", StringComparison.OrdinalIgnoreCase))
            {
                _ = ApplySalaryEntrySyncAsync(e.Record);
                return;
            }

            ScheduleSalarySyncReload(e.Record);
        }

        private async Task ApplySalaryEntrySyncAsync(SyncEventRecord record)
        {
            SalaryEntry? updated = null;
            try
            {
                updated = await Task.Run(() =>
                {
                    var result = _financeService.TryLoadAllFirmPayments(record.Year, record.Month, forceReload: true);
                    if (!result.success)
                        return null;

                    return result.entries.FirstOrDefault(entry =>
                        MatchesSalaryEntry(entry, record.EmployeeId, record.EmployeeFolder, record.FirmName));
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("SalaryViewModel.SyncEntryEvent", ex.Message);
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                if (updated == null || !TryApplyLoadedSalaryEntryOnUi(record, updated))
                    ScheduleSalarySyncReload(record);
                return;
            }

            await dispatcher.InvokeAsync(() =>
            {
                if (updated == null || !TryApplyLoadedSalaryEntryOnUi(record, updated))
                    ScheduleSalarySyncReload(record);
            }).Task.ConfigureAwait(false);
        }

        private bool TryApplyLoadedSalaryEntryOnUi(SyncEventRecord record, SalaryEntry updated)
        {
            if (record.Year != _selectedYear || record.Month != _selectedMonth)
                return false;

            var current = Entries.FirstOrDefault(entry =>
                MatchesSalaryEntry(entry, record.EmployeeId, record.EmployeeFolder, record.FirmName));
            if (current == null)
                return false;

            // Never overwrite a fresher (or equal) local row with a delayed/stale remote event.
            var remoteVsLocal = CompareSalaryUpdatedAt(updated.UpdatedAt, current.UpdatedAt);
            if (remoteVsLocal <= 0)
            {
                LoggingService.LogInfo(
                    "SalaryViewModel.SyncEntry",
                    $"Skipped stale/equal remote entry sync. employee={current.FullName}; remoteUpdatedAt={updated.UpdatedAt}; localUpdatedAt={current.UpdatedAt}; actor={record.ActorName}.");
                return true;
            }

            if (IsEntryLocallyDirty(current))
            {
                EnqueuePendingSalaryConflict(record, updated);
                StatusMessage =
                    $"{record.ActorName} оновив(ла) зарплату: {updated.FullName}. Локальні зміни збережено — конфлікт відкладено.";
                LoggingService.LogInfo(
                    "SalaryViewModel.SyncConflict",
                    $"Deferred entry sync for dirty/editing row. firm={record.FirmName}; employee={updated.FullName}; actor={record.ActorName}.");
                return true;
            }

            ApplySalaryEntrySync(current, updated);
            StatusMessage = $"{record.ActorName} оновив(ла) зарплату: {updated.FullName}";
            return true;
        }

        private void ApplySalaryEntrySync(SalaryEntry target, SalaryEntry source)
        {
            _suppressEntryChangeTracking = true;
            try
            {
                CopySalaryEntry(target, source);

                var key = BuildEmployeeFirmKey(target.EmployeeId, target.EmployeeFolder, target.FirmName);
                _originalNotes[key] = target.Note;
                _originalEntrySnapshots[key] = SalaryEntrySnapshot.From(target);
                _dirtySalaryEntryKeys.Remove(key);
                IsDirty = _dirtySalaryEntryKeys.Count > 0 || EntriesHaveSnapshotChanges(Entries);
                RecalcTotals();
            }
            finally
            {
                _suppressEntryChangeTracking = false;
            }
        }

        private void CopySalaryEntry(SalaryEntry target, SalaryEntry source)
        {
            target.EmployeeId = source.EmployeeId;
            target.EmployeeFolder = source.EmployeeFolder;
            target.FullName = source.FullName;
            target.FirmName = source.FirmName;
            target.UpdatedAt = source.UpdatedAt;
            target.HoursWorked = source.HoursWorked;
            target.HourlyRate = source.HourlyRate;
            target.Advance = source.Advance;
            target.SavedNetSalary = source.SavedNetSalary;
            target.Status = source.Status;
            target.Note = source.Note;
            target.ColorTag = source.ColorTag;
            target.CustomValues = new Dictionary<string, decimal>(
                source.CustomValues ?? new Dictionary<string, decimal>(),
                StringComparer.OrdinalIgnoreCase);
            target.FieldDefinitions = ActiveCustomFields.ToList();
            target.RecalcNet();
        }

        /// <summary>
        /// Marks the DataGrid row currently being edited so sync cannot overwrite
        /// an in-progress cell value before PropertyChanged commits it.
        /// </summary>
        public void BeginSalaryEntryEdit(SalaryEntry? entry)
        {
            if (entry == null)
                return;

            _editingSalaryEntryKey = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
        }

        public void EndSalaryEntryEdit(SalaryEntry? entry)
        {
            if (entry == null)
            {
                _editingSalaryEntryKey = null;
                TryFlushPendingSalarySync();
                return;
            }

            var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
            if (string.Equals(_editingSalaryEntryKey, key, StringComparison.OrdinalIgnoreCase))
                _editingSalaryEntryKey = null;

            TryFlushPendingSalarySync();
        }

        private bool IsEntryLocallyDirty(SalaryEntry entry)
        {
            var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
            if (!string.IsNullOrWhiteSpace(_editingSalaryEntryKey)
                && string.Equals(_editingSalaryEntryKey, key, StringComparison.OrdinalIgnoreCase))
                return true;

            if (_dirtySalaryEntryKeys.Contains(key))
                return true;

            if (_originalEntrySnapshots.TryGetValue(key, out var snapshot) && !snapshot.Matches(entry))
                return true;

            return false;
        }

        private bool ShouldDeferSalarySyncReload()
        {
            return HasUnsavedSalaryChanges()
                   || !string.IsNullOrWhiteSpace(_editingSalaryEntryKey);
        }

        private void DeferSalarySyncReload(int year, int month, string statusMessage)
        {
            _deferredSalarySyncReload = true;
            _deferredSalarySyncYear = year;
            _deferredSalarySyncMonth = month;
            StatusMessage = statusMessage;
            LoggingService.LogInfo(
                "SalaryViewModel.SyncDeferred",
                $"Deferred full salary reload for {year:D4}-{month:D2}. dirty={_dirtySalaryEntryKeys.Count}; editing={_editingSalaryEntryKey ?? "-"}.");
        }

        private void EnqueuePendingSalaryConflict(SyncEventRecord record, SalaryEntry remote)
        {
            var conflictKey = BuildSalaryConflictKey(
                record.Year,
                record.Month,
                record.EmployeeId,
                record.EmployeeFolder,
                record.FirmName);

            var incoming = new PendingSalarySyncConflict(
                record.Year,
                record.Month,
                SalaryEntryCloneHelper.CloneEntry(remote),
                record.ActorName ?? string.Empty,
                remote.UpdatedAt ?? string.Empty);

            lock (_salaryConflictGate)
            {
                if (_pendingSalaryConflicts.TryGetValue(conflictKey, out var existing)
                    && CompareSalaryUpdatedAt(existing.UpdatedAt, incoming.UpdatedAt) > 0)
                {
                    return;
                }

                _pendingSalaryConflicts[conflictKey] = incoming;
            }
        }

        private static int CompareSalaryUpdatedAt(string? left, string? right)
        {
            if (DateTime.TryParse(left, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var leftDt)
                && DateTime.TryParse(right, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var rightDt))
            {
                return leftDt.CompareTo(rightDt);
            }

            return string.Compare(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);
        }

        private static string BuildSalaryConflictKey(
            int year,
            int month,
            string? employeeId,
            string? employeeFolder,
            string? firmName)
        {
            return $"{year:D4}-{month:D2}|{BuildEmployeeFirmKey(employeeId, employeeFolder, firmName)}";
        }

        private void TryFlushPendingSalarySync()
        {
            if (ServerWorkspace.IsActive)
            {
                if (!_deferredSalarySyncReload || HasOwnUnsavedRows())
                    return;

                var full = _deferredFullLoad;
                _deferredSalarySyncReload = _deferredFullLoad = false;
                if (_deferredSalarySyncYear != _selectedYear || _deferredSalarySyncMonth != _selectedMonth)
                    return;
                if (full)
                    _ = LoadReportAsync();
                else
                    AskForRowRefresh(rows: true);
                return;
            }

            if (ShouldDeferSalarySyncReload())
                return;

            if (_deferredSalarySyncReload)
            {
                var year = _deferredSalarySyncYear;
                var month = _deferredSalarySyncMonth;
                _deferredSalarySyncReload = false;

                if (year == _selectedYear && month == _selectedMonth)
                {
                    ClearPendingSalaryConflictsForMonth(year, month);
                    StatusMessage = "Застосовую відкладене оновлення зарплати з іншого ПК...";
                    ScheduleSalarySyncReload(new SyncEventRecord
                    {
                        Type = "SalaryChanged",
                        Year = year,
                        Month = month
                    });
                    return;
                }
            }

            ApplyPendingSalaryConflictsForCurrentMonth();
        }

        private void ClearPendingSalaryConflictsForMonth(int year, int month)
        {
            lock (_salaryConflictGate)
            {
                var prefix = $"{year:D4}-{month:D2}|";
                var toRemove = _pendingSalaryConflicts.Keys
                    .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var key in toRemove)
                    _pendingSalaryConflicts.Remove(key);
            }
        }

        private void ApplyPendingSalaryConflictsForCurrentMonth()
        {
            List<PendingSalarySyncConflict> toApply;
            lock (_salaryConflictGate)
            {
                toApply = _pendingSalaryConflicts.Values
                    .Where(conflict => conflict.Year == _selectedYear && conflict.Month == _selectedMonth)
                    .ToList();
            }

            if (toApply.Count == 0)
                return;

            var discardedStale = 0;
            var keptNewerRemote = 0;

            foreach (var conflict in toApply)
            {
                var current = Entries.FirstOrDefault(entry =>
                    MatchesSalaryEntry(entry, conflict.Remote.EmployeeId, conflict.Remote.EmployeeFolder, conflict.Remote.FirmName));

                var conflictKey = BuildSalaryConflictKey(
                    conflict.Year,
                    conflict.Month,
                    conflict.Remote.EmployeeId,
                    conflict.Remote.EmployeeFolder,
                    conflict.Remote.FirmName);

                if (current == null)
                {
                    lock (_salaryConflictGate)
                        _pendingSalaryConflicts.Remove(conflictKey);
                    discardedStale++;
                    continue;
                }

                if (IsEntryLocallyDirty(current))
                    continue;

                // Never auto-apply just because dirty cleared. Only drop stale/equal remotes;
                // keep newer remotes queued until the user resolves them (phase 2) or a
                // deliberate full reload picks them up from storage.
                var remoteVsLocal = CompareSalaryUpdatedAt(conflict.UpdatedAt, current.UpdatedAt);
                if (remoteVsLocal <= 0)
                {
                    lock (_salaryConflictGate)
                        _pendingSalaryConflicts.Remove(conflictKey);
                    discardedStale++;
                    LoggingService.LogInfo(
                        "SalaryViewModel.SyncConflict",
                        $"Dropped stale/equal queued remote. employee={current.FullName}; remoteUpdatedAt={conflict.UpdatedAt}; localUpdatedAt={current.UpdatedAt}.");
                    continue;
                }

                keptNewerRemote++;
            }

            if (keptNewerRemote > 0)
            {
                StatusMessage = keptNewerRemote == 1
                    ? "Є новіше оновлення з іншого ПК. Локальні дані не перезаписано — remote лишився в черзі."
                    : $"Є новіші оновлення з іншого ПК ({keptNewerRemote}). Локальні дані не перезаписано.";
            }
            else if (discardedStale > 0)
            {
                LoggingService.LogInfo(
                    "SalaryViewModel.SyncConflict",
                    $"Pruned {discardedStale} stale salary sync conflict(s) without applying.");
            }
        }

        private void ScheduleSalarySyncReload(SyncEventRecord record)
        {
            if (ShouldDeferSalarySyncReload())
            {
                DeferSalarySyncReload(record.Year, record.Month,
                    "Є незбережені зміни зарплати. Оновлення з іншого ПК відкладено.");
                return;
            }

            var key = BuildSalarySyncReloadKey(record.Year, record.Month);
            var cts = new CancellationTokenSource();
            CancellationTokenSource? previous = null;

            lock (_salarySyncGate)
            {
                if (_salarySyncReloadCtsByKey.TryGetValue(key, out previous))
                    _salarySyncReloadCtsByKey[key] = cts;
                else
                    _salarySyncReloadCtsByKey.Add(key, cts);
            }

            previous?.Cancel();
            _ = RunDebouncedSalarySyncReloadAsync(key, record.Year, record.Month, cts);
        }

        private async Task RunDebouncedSalarySyncReloadAsync(string key, int year, int month, CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(SalarySyncReceiveDebounce, cts.Token).ConfigureAwait(false);
                _financeService.InvalidatePaymentsCache(year, month);

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !cts.IsCancellationRequested)
                {
                    var reloadTask = await dispatcher.InvokeAsync(async () =>
                    {
                        if (ShouldDeferSalarySyncReload())
                        {
                            DeferSalarySyncReload(year, month,
                                "Є незбережені зміни зарплати. Оновлення з іншого ПК відкладено.");
                            return;
                        }

                        StatusMessage = "Зарплати оновлено на іншому ПК. Дані перезавантажуються...";
                        await LoadReportAsync();
                    });
                    await reloadTask;
                }
            }
            catch (OperationCanceledException)
            {
                // Newer salary sync event for the same month replaced this reload.
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("SalaryViewModel.SyncEvent", ex.Message);
            }
            finally
            {
                lock (_salarySyncGate)
                {
                    if (_salarySyncReloadCtsByKey.TryGetValue(key, out var current) && ReferenceEquals(current, cts))
                        _salarySyncReloadCtsByKey.Remove(key);
                }

                cts.Dispose();
            }
        }

        private static string BuildSalarySyncReloadKey(int year, int month)
        {
            return $"{year:D4}-{month:D2}";
        }

        private sealed class PendingSalarySyncConflict
        {
            public PendingSalarySyncConflict(
                int year,
                int month,
                SalaryEntry remote,
                string actorName,
                string updatedAt)
            {
                Year = year;
                Month = month;
                Remote = remote;
                ActorName = actorName;
                UpdatedAt = updatedAt;
            }

            public int Year { get; }
            public int Month { get; }
            public SalaryEntry Remote { get; }
            public string ActorName { get; }
            public string UpdatedAt { get; }
        }

        // Safety net: even if dirty-tracking missed a property change (e.g. WPF
        // commit edge cases), still persist any row that carries user-entered
        // payroll data. UPSERT is keyed on (firm_name, employee_folder), so this
        // never trespasses on other employees and is safe in multi-PC mode.
        private static bool HasMeaningfulSalaryData(SalaryEntry entry)
        {
            if (entry.HoursWorked != 0m) return true;
            if (entry.Advance != 0m) return true;
            if (entry.NetSalary != 0m) return true;
            if (entry.SavedNetSalary != 0m) return true;
            if (!string.IsNullOrWhiteSpace(entry.Note)) return true;
            if (!string.IsNullOrWhiteSpace(entry.ColorTag)) return true;
            if (entry.CustomValues != null)
            {
                foreach (var pair in entry.CustomValues)
                {
                    if (pair.Value != 0m) return true;
                }
            }
            return false;
        }

        private List<NotePropagationChange> CaptureNotePropagationChanges()
            => CaptureNotePropagationChanges(Entries);

        private List<NotePropagationChange> CaptureNotePropagationChanges(IEnumerable<SalaryEntry> entries)
        {
            var changed = new List<NotePropagationChange>();
            foreach (var entry in entries)
            {
                var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                var oldNote = _originalNotes.TryGetValue(key, out var o) ? o : string.Empty;
                if (oldNote != entry.Note)
                {
                    changed.Add(new NotePropagationChange
                    {
                        EmployeeId = entry.EmployeeId ?? string.Empty,
                        EmployeeFolder = entry.EmployeeFolder ?? string.Empty,
                        FirmName = entry.FirmName ?? string.Empty,
                        OldNote = oldNote,
                        NewNote = entry.Note ?? string.Empty
                    });
                }
            }

            return changed;
        }

        private void ScheduleNotePropagation(List<NotePropagationChange> changed, int fromYear, int fromMonth)
        {
            if (changed.Count == 0)
                return;

            var cts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _notePropagationCts, cts);
            previous?.Cancel();
            _ = RunNotePropagationAsync(changed, fromYear, fromMonth, cts);
        }

        private Task PropagateNoteChangesForwardAsync(
            List<NotePropagationChange> changed,
            int fromYear,
            int fromMonth)
        {
            return Task.Run(() => PropagateNoteChangesForwardCore(changed, fromYear, fromMonth, CancellationToken.None));
        }

        private async Task RunNotePropagationAsync(
            List<NotePropagationChange> changed,
            int fromYear,
            int fromMonth,
            CancellationTokenSource cts)
        {
            try
            {
                await Task.Run(() => PropagateNoteChangesForwardCore(changed, fromYear, fromMonth, cts.Token), cts.Token);
            }
            catch (OperationCanceledException)
            {
                // A newer save superseded this propagation.
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.PropagateNoteChangesForwardAsync", ex);
            }
            finally
            {
                if (ReferenceEquals(_notePropagationCts, cts))
                    _notePropagationCts = null;

                cts.Dispose();
            }
        }

        private void PropagateNoteChangesForwardCore(
            List<NotePropagationChange> changed,
            int fromYear,
            int fromMonth,
            CancellationToken token)
        {
            if (changed.Count == 0)
                return;

            // Walk forward month by month and propagate
            var date = new DateTime(fromYear, fromMonth, 1).AddMonths(1);
            var tries = 0;
            for (int i = 0; i < 24; i++) // max 24 months forward
            {
                token.ThrowIfCancellationRequested();
                var futureMonthResult = _financeService.TryLoadAllFirmPayments(date.Year, date.Month, forceReload: true);
                if (!futureMonthResult.success)
                    break;

                var futureEntries = futureMonthResult.entries;
                var futureExpenses = futureMonthResult.expenses;
                if (futureEntries.Count == 0) break;

                CanonicalizeSalaryEntriesForPropagation(futureEntries);

                bool anyUpdated = false;
                var updatedEntries = new List<SalaryEntry>();
                foreach (var fe in futureEntries)
                {
                    var matched = FindChangedNoteForEntry(changed, fe);
                    if (matched == null)
                        continue;

                    var change = matched;

                    // Only overwrite if future note == old note OR future note == new note (already propagated)
                    if (fe.Note == change.OldNote || fe.Note == change.NewNote || string.IsNullOrEmpty(fe.Note))
                    {
                        fe.Note = change.NewNote;
                        updatedEntries.Add(fe);
                        anyUpdated = true;
                    }
                }

                token.ThrowIfCancellationRequested();
                var saveSucceeded = !anyUpdated
                    // With a shared database only the rows with a new note: the rest may be changed on another PC meanwhile.
                    || (PolicyService.IsCompanyDataScopeRestricted || IsPostgresRuntimeStorage
                        ? _financeService.UpsertSalaryEntries(date.Year, date.Month, updatedEntries)
                        : _financeService.SaveAllFirmPayments(date.Year, date.Month, futureEntries, futureExpenses));
                if (!saveSucceeded && IsPostgresRuntimeStorage && !string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage) && ++tries < 5)
                {
                    i--; // somebody has just saved one of these rows: read the month again
                    continue;
                }
                if (!saveSucceeded)
                {
                    LoggingService.LogWarning(
                        "SalaryViewModel.PropagateNoteChangesForward",
                        $"Failed to save propagated notes for {date.Year:D4}-{date.Month:D2}.");
                    break;
                }

                date = date.AddMonths(1);
            }
        }

        private NotePropagationChange? FindChangedNoteForEntry(
            List<NotePropagationChange> changed,
            SalaryEntry futureEntry)
        {
            foreach (var changedEntry in changed)
            {
                if (!MatchesSalaryEntry(futureEntry, changedEntry.EmployeeId, changedEntry.EmployeeFolder, changedEntry.FirmName))
                    continue;

                return changedEntry;
            }

            return null;
        }

        private sealed class NotePropagationChange
        {
            public string EmployeeId { get; init; } = string.Empty;
            public string EmployeeFolder { get; init; } = string.Empty;
            public string FirmName { get; init; } = string.Empty;
            public string OldNote { get; init; } = string.Empty;
            public string NewNote { get; init; } = string.Empty;
        }

        private void CanonicalizeSalaryEntriesForPropagation(List<SalaryEntry> entries)
        {
            var companyService = _companyService;
            var companies = companyService?.Companies?.ToList() ?? new List<EmployerCompany>();
            var employeesSnapshot = BuildEmployeesSnapshot(companies);

            foreach (var entry in entries)
            {
                var canonicalId = TryResolveEmployeeIdBackground(entry.EmployeeFolder, entry.FullName, employeesSnapshot, out _);
                if (!string.IsNullOrEmpty(canonicalId)
                    && !string.Equals(entry.EmployeeId, canonicalId, StringComparison.OrdinalIgnoreCase))
                {
                    entry.EmployeeId = canonicalId;
                }

                var resolvedFolder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
                if (!string.Equals(resolvedFolder, entry.EmployeeFolder, StringComparison.OrdinalIgnoreCase))
                    entry.EmployeeFolder = resolvedFolder;
            }
        }

        private void UpdateMonthDisplay()
        {
            MonthDisplay = $"{_selectedMonth}.{_selectedYear}";
        }

        private void OpenAdvanceDialog()
        {
            if (!PolicyService.EnsureWriteAllowed("додати аванс"))
                return;

            if (SelectedEntry != null && !SelectedEntry.CanEditSalary)
            {
                ShowSalaryViewOnlyWarning();
                return;
            }

            if (SelectedEntry != null)
                AdvanceName = SelectedEntry.FullName;
            AdvanceAmount = "";
            AdvanceNote = "";
            AdvanceDate = DateTime.Today;
            IsAdvanceDialogOpen = true;
        }

        private void ConfirmAdvance()
        {
            if (!PolicyService.EnsureWriteAllowed("підтвердити аванс"))
                return;

            if (!decimal.TryParse(AdvanceAmount.Replace(",", "."), NumberStyles.Any, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                StatusMessage = L("FinAdvanceInvalid") ?? "Invalid amount";
                return;
            }

            var target = SelectedEntry ?? Entries.FirstOrDefault(e => e.FullName == AdvanceName);
            if (target == null)
            {
                StatusMessage = L("FinAdvanceNotFound") ?? "Employee not found";
                return;
            }
            if (!CanEditSalaryFirm(target.FirmName, "підтвердити аванс"))
                return;

            var advance = new AdvancePayment
            {
                EmployeeFolder = target.EmployeeFolder,
                EmployeeName = target.FullName,
                CompanyId = target.FirmName,
                Amount = amount,
                Date = AdvanceDate,
                Month = $"{_selectedYear:D4}-{_selectedMonth:D2}",
                Note = AdvanceNote,
                AddedBy = _activityLogService.CurrentActorName
            };
            _financeService.AddAdvance(advance);

            _activityLogService.Log("AdvanceAdded", "Advance", target.FirmName, target.FullName,
                $"Аванс {FormatAmountWithCurrency(amount)} → {target.FullName} ({target.FirmName})",
                "", FormatAmountWithCurrency(amount),
                employeeFolder: target.EmployeeFolder);

            RefreshAdvanceSums();

            IsAdvanceDialogOpen = false;
            var msg = L("FinAdvanceAdded") ?? "Advance {0} → {1}";
            StatusMessage = string.Format(msg, FormatAmountWithCurrency(amount), target.FullName);
        }

        private void RefreshAdvanceSums()
        {
            _ = RefreshAdvanceSumsAsync();
        }

        private async Task ApplyAdvanceSumsToEntriesAsync(IReadOnlyList<SalaryEntry> entries, int year, int month)
        {
            var monthKey = $"{year:D4}-{month:D2}";
            var requests = entries
                .Select(entry => (
                    requestKey: BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName),
                    employeeId: entry.EmployeeId,
                    employeeFolder: entry.EmployeeFolder,
                    firmName: entry.FirmName))
                .Distinct()
                .ToList();

            var advanceRequests = requests
                .Select(request => (request.requestKey, request.employeeId, request.employeeFolder, request.firmName))
                .ToList();

            var advancesTask = Task.Run(() =>
                _financeService.GetTotalAdvancesForEmployeeFirms(advanceRequests, monthKey));
            var debtTask = Task.Run(() =>
                _financeService.CalculateCarriedDebtForEntries(requests, year, month));

            await Task.WhenAll(advancesTask, debtTask);
            var currentAdvancesByRequest = advancesTask.Result;
            var carriedDebtByRequest = debtTask.Result;

            // Advance is a derived value (advances + carried debt) recomputed on every load.
            // Suppress change tracking so recomputing it does not mark untouched rows dirty.
            _suppressEntryChangeTracking = true;
            try
            {
                foreach (var entry in entries)
                {
                    var requestKey = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                    currentAdvancesByRequest.TryGetValue(requestKey, out var currentAdvances);
                    carriedDebtByRequest.TryGetValue(requestKey, out var carriedDebt);
                    entry.Advance = currentAdvances + carriedDebt;
                }
            }
            finally
            {
                _suppressEntryChangeTracking = false;
            }
        }

        private async Task RefreshAdvanceSumsAsync()
        {
            var totalSw = Stopwatch.StartNew();
            var monthKey = $"{_selectedYear:D4}-{_selectedMonth:D2}";
            var year = _selectedYear;
            var month = _selectedMonth;
            var version = Interlocked.Increment(ref _advanceRefreshVersion);
            long advancesTaskMs = 0;
            long debtTaskMs = 0;
            long applyMs = 0;
            var requests = Entries
                .Select(entry => (
                    requestKey: BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName),
                    employeeId: entry.EmployeeId,
                    employeeFolder: entry.EmployeeFolder,
                    firmName: entry.FirmName))
                .Distinct()
                .ToList();

            var advanceRequests = requests
                .Select(request => (request.requestKey, request.employeeId, request.employeeFolder, request.firmName))
                .ToList();

            var advancesTask = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var result = _financeService.GetTotalAdvancesForEmployeeFirms(advanceRequests, monthKey);
                advancesTaskMs = sw.ElapsedMilliseconds;
                return result;
            });
            var debtTask = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var result = _financeService.CalculateCarriedDebtForEntries(requests, year, month);
                debtTaskMs = sw.ElapsedMilliseconds;
                return result;
            });

            await Task.WhenAll(advancesTask, debtTask);
            var currentAdvancesByRequest = advancesTask.Result;
            var carriedDebtByRequest = debtTask.Result;

            if (version != Volatile.Read(ref _advanceRefreshVersion)
                || year != _selectedYear
                || month != _selectedMonth)
            {
                return;
            }

            var applySw = Stopwatch.StartNew();
            // Suppress PropertyChanged dirty tracking while assigning Advance (avoids noisy
            // OnEntryChanged). Rows whose derived Advance/Net actually changed are marked
            // dirty below so Save persists SavedNetSalary for Dashboard/Telegram/debt.
            var dirtyFromAdvance = new List<string>();
            _suppressEntryChangeTracking = true;
            try
            {
                foreach (var entry in Entries)
                {
                    var requestKey = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                    currentAdvancesByRequest.TryGetValue(requestKey, out var currentAdvances);
                    carriedDebtByRequest.TryGetValue(requestKey, out var carriedDebt);
                    var newAdvance = currentAdvances + carriedDebt;
                    if (entry.Advance == newAdvance)
                        continue;

                    entry.Advance = newAdvance;
                    dirtyFromAdvance.Add(requestKey);
                }
            }
            finally
            {
                _suppressEntryChangeTracking = false;
            }

            if (dirtyFromAdvance.Count > 0 && !IsSalaryReadOnly)
            {
                foreach (var key in dirtyFromAdvance)
                    _dirtySalaryEntryKeys.Add(key);
                IsDirty = true;
            }
            applyMs = applySw.ElapsedMilliseconds;

            totalSw.Stop();
            LoggingService.LogInfo(
                "Timing.RefreshAdvanceSums",
                $"RefreshAdvanceSumsAsync {year:D4}-{month:D2} total={totalSw.ElapsedMilliseconds}ms | " +
                $"advancesTask={advancesTaskMs}ms | debtTask={debtTaskMs}ms | apply={applyMs}ms | " +
                $"requests={requests.Count} | entries={Entries.Count}");
        }

        public List<AdvancePayment> GetAdvancesForEmployeeFirm(string employeeFolder, string firmName)
        {
            var monthKey = $"{_selectedYear:D4}-{_selectedMonth:D2}";
            return _financeService.GetAdvancesWithAuthors(employeeFolder, firmName, monthKey);
        }

        public List<DebtInfoItem> GetDebtInfoForEmployeeFirm(string employeeFolder, string firmName)
        {
            var (_, details) = _financeService.CalculateCarriedDebtForFirm(employeeFolder, firmName, _selectedYear, _selectedMonth);
            return details;
        }

        public void DeleteAdvance(string advanceId, string employeeName = "", string firmName = "", decimal amount = 0)
        {
            if (!PolicyService.EnsureWriteAllowed("видалити аванс"))
                return;
            if (!string.IsNullOrWhiteSpace(firmName) && !CanEditSalaryFirm(firmName, "видалити аванс"))
                return;

            if (amount >= 1000)
            {
                var msg = $"{L("FinAdvanceDeleteConfirm") ?? "Delete advance"} {FormatAmountWithCurrency(amount)}?";
                var title = L("TitleWarning") ?? "Warning";
                if (AppMessageBox.Show(msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }

            _financeService.RemoveAdvance(advanceId);
            RefreshAdvanceSums();
            if (!string.IsNullOrEmpty(employeeName))
                _activityLogService.Log("AdvanceDeleted", "Advance", firmName, employeeName,
                    $"Видалено аванс {FormatAmountWithCurrency(amount)} ← {employeeName} ({firmName})",
                    newValue: FormatAmountWithCurrency(amount));
        }

        private void OpenManageColumns()
        {
            var firmNames = Entries.Select(e => e.FirmName).Distinct().OrderBy(n => n).ToList();
            var dialog = new Views.ManageColumnsWindow(_financeService, firmNames);
            dialog.Owner = Application.Current.MainWindow;
            if (dialog.ShowDialog() == true)
                RefreshActiveFields();
        }

        public void ShowQrForEntry(SalaryEntry entry, CustomSalaryField field)
        {
            if (entry == null || field == null || !field.IsQrTransfer)
                return;

            EmployeeData? data = null;
            if (!string.IsNullOrWhiteSpace(entry.EmployeeFolder))
                data = _employeeService.LoadEmployeeData(entry.EmployeeFolder);

            var preview = SalaryQrPaymentService.CreatePreview(
                entry.FullName,
                data?.BankAccountNumber,
                data?.BankName,
                entry[field.Id],
                field.QrMessageText);

            var window = new Views.SalaryQrPreviewWindow(preview, CurrencySymbol)
            {
                Owner = Application.Current.MainWindow
            };
            window.ShowDialog();
        }

        private void OpenPrintQr()
        {
            var field = ActiveCustomFields.FirstOrDefault(f => f.IsQrTransfer);
            if (field == null)
                return;

            if (!PolicyService.EnsureExportsAllowed("друкувати QR"))
                return;

            var rows = new List<Views.SalaryQrPrintRow>();
            foreach (var entry in VisibleEntries())
            {
                var amount = entry[field.Id];
                if (amount <= 0m)
                    continue;

                EmployeeData? data = null;
                if (!string.IsNullOrWhiteSpace(entry.EmployeeFolder))
                    data = _employeeService.LoadEmployeeData(entry.EmployeeFolder);

                var account = data?.BankAccountNumber ?? string.Empty;
                if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(CzechBankAccountResolver.TryConvertToIban(account)))
                    continue;

                rows.Add(new Views.SalaryQrPrintRow
                {
                    FullName = entry.FullName ?? string.Empty,
                    FirmName = entry.FirmName ?? string.Empty,
                    Amount = amount,
                    AccountNumber = account,
                    BankName = data?.BankName ?? string.Empty,
                    MessageText = field.QrMessageText ?? string.Empty,
                    CurrencySymbol = CurrencySymbol
                });
            }

            var dialog = new Views.SalaryQrPrintWindow(rows)
            {
                Owner = Application.Current.MainWindow
            };
            if (dialog.ShowDialog() != true)
                return;

            var save = new SaveFileDialog
            {
                Filter = "PDF (*.pdf)|*.pdf",
                FileName = $"Salary_QR_{_selectedYear}-{_selectedMonth:D2}.pdf"
            };
            if (save.ShowDialog() != true)
                return;

            try
            {
                var pdfItems = dialog.SelectedRows.Select(row =>
                {
                    var preview = SalaryQrPaymentService.CreatePreview(
                        row.FullName,
                        row.AccountNumber,
                        row.BankName,
                        row.Amount,
                        row.MessageText);
                    return new SalaryQrPdfItem
                    {
                        EmployeeName = row.FullName,
                        FirmName = row.FirmName,
                        AccountNumber = row.AccountNumber,
                        BankName = preview.BankName,
                        Iban = preview.Iban,
                        Amount = row.Amount,
                        MessageText = preview.MessageText,
                        QrPngBytes = preview.PngBytes
                    };
                }).ToList();

                SalaryQrPdfExportService.GenerateToFile(
                    save.FileName,
                    MonthDisplay,
                    pdfItems,
                    new SalaryQrPdfExportLabels
                    {
                        Title = L("FinQrPrintTitle") ?? "QR",
                        Amount = L("FinQrAmount") ?? "Amount",
                        Account = L("FinQrAccount") ?? "Account",
                        Bank = L("FinQrBank") ?? "Bank",
                        Iban = L("FinQrIban") ?? "IBAN",
                        Message = L("FinQrMessage") ?? "Message"
                    },
                    CurrencySymbol);

                var status = L("FinQrPrinted") ?? "QR PDF saved.";
                StatusMessage = status;
                ToastService.Instance.Success(status);
                _activityLogService.Log("ExportPdf", "Export", "", "",
                    $"Експортовано QR-платежі {MonthDisplay} → PDF",
                    details: $"Працівників: {pdfItems.Count}; Файл: {Path.GetFileName(save.FileName)}");
            }
            catch (Exception ex)
            {
                StatusMessage = $"Export error: {ex.Message}";
                ToastService.Instance.Error(StatusMessage);
            }
        }

        private static string SummarizeForLog(IEnumerable<string> items, string emptyFallback)
        {
            var values = items
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct()
                .OrderBy(v => v)
                .ToList();

            if (values.Count == 0)
                return emptyFallback;

            if (values.Count <= 5)
                return string.Join(", ", values);

            return $"{string.Join(", ", values.Take(5))} +{values.Count - 5}";
        }

        private string BuildSalaryExportDetails(IEnumerable<string> selectedFirms, List<SalaryEntry> exportEntries, List<CustomSalaryField> fields, string outputPath)
        {
            var fieldNames = fields.Select(f => f.Name);
            var paidCount = exportEntries.Count(e => e.IsPaid);

            return $"Місяць: {MonthDisplay}; " +
                   $"Фірми: {SummarizeForLog(selectedFirms, "не вибрано")}; " +
                   $"Працівників: {exportEntries.Count}; " +
                   $"Оплачено: {paidCount}; " +
                   $"Кастомні колонки: {SummarizeForLog(fieldNames, "немає")}; " +
                   $"Файл: {Path.GetFileName(outputPath)}";
        }

        private void ExportToExcel()
        {
            if (!PolicyService.EnsureExportsAllowed("експортувати зарплатний звіт"))
                return;

            if (Entries.Count == 0)
            {
                StatusMessage = L("FinSalaryNoData") is string n && n.Length > 0 ? n : "No data to export";
                return;
            }

            var agencyByFirm = _companyService.Companies
                .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.First().Agency?.Name ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase);

            var firmData = Entries
                .GroupBy(e => e.FirmName)
                .OrderBy(g => g.Key)
                .Select(g => (
                    firmName: g.Key,
                    count: g.Count(),
                    agencyName: agencyByFirm.TryGetValue(g.Key, out var agency) ? agency : string.Empty))
                .ToList();

            var selectDialog = new Views.ExportFirmSelectWindow(firmData, _appSettingsService, ActiveCustomFields.ToList());
            selectDialog.Owner = Application.Current.MainWindow;
            if (selectDialog.ShowDialog() != true) return;

            var selectedFirms = selectDialog.SelectedFirms;
            var exportEntries = Entries.Where(e => selectedFirms.Contains(e.FirmName)).ToList();
            if (selectDialog.HideZeroPayout)
                exportEntries = exportEntries.Where(e => e.HasExportMoney).ToList();

            if (exportEntries.Count == 0)
            {
                StatusMessage = L("FinSalaryNoData") is string n2 && n2.Length > 0 ? n2 : "No data to export";
                return;
            }

            if (selectDialog.ExportAsPdf)
                ExportSelectedFirmsToPdf(selectedFirms, exportEntries, selectDialog.ColumnSelection, selectDialog.FontStep);
            else
                ExportSelectedFirmsToExcel(selectedFirms, exportEntries, selectDialog.ColumnSelection, selectDialog.FontStep);
        }

        private void ExportSelectedFirmsToExcel(
            HashSet<string> selectedFirms,
            List<SalaryEntry> exportEntries,
            SalaryExportColumnSelection? columnSelection = null,
            int fontStep = SalaryExportFontScale.DefaultStep)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = $"Salary_{_selectedYear}-{_selectedMonth:D2}.xlsx"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var columns = columnSelection ?? SalaryExportColumnSelection.All;
                var fields = ActiveCustomFields
                    .Where(f => columns.IsVisible(SalaryExportColumnKeys.Custom(f.Id)))
                    .ToList();

                void ReportExported()
                {
                    StatusMessage = L("FinSalaryExported") is string ex && ex.Length > 0 ? ex : "Exported!";
                    ToastService.Instance.Success(StatusMessage);
                    _activityLogService.Log("ExportExcel", "Export", "", "",
                        $"Експортовано виплату {MonthDisplay} → Excel",
                        details: BuildSalaryExportDetails(selectedFirms, exportEntries, fields, dlg.FileName));
                }

                var style = SalaryExportStyles.Get(_appSettingsService.Settings.SalaryExportStyle);
                if (!style.IsClassic)
                {
                    var report = BuildStyledReport(selectedFirms, exportEntries, fields, columns);
                    SalaryStyledExcelExportService.GenerateToFile(dlg.FileName, MonthDisplay, report, style, fontStep);
                    ReportExported();
                    return;
                }

                using var wb = new XLWorkbook();
                var ws = wb.AddWorksheet(MonthDisplay);
                int totalCols = columns.CountVisible(fields);
                var accentBlue = XLColor.FromHtml("#4472C4");
                var tableFont = SalaryExportFontScale.ExcelTable(fontStep);
                var firmFont = SalaryExportFontScale.ExcelFirm(fontStep);
                var smallFont = SalaryExportFontScale.ExcelSmall(fontStep);

                ws.Style.Font.FontSize = tableFont;

                int row = ExcelWriteTitle(ws, totalCols);
                int headerRow = row;
                row = ExcelWriteHeader(ws, row, fields, columns, totalCols, accentBlue, tableFont);
                row = ExcelWriteDataRows(ws, row, exportEntries, fields, columns, totalCols, accentBlue, firmFont, smallFont);
                row = ExcelWriteTotals(ws, row, exportEntries, fields, columns, totalCols, accentBlue);

                var dataRange = ws.Range(headerRow, 1, row - 1, totalCols);
                dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                dataRange.Style.Border.OutsideBorderColor = accentBlue;
                dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                dataRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#B0B0B0");

                int statsAnchorRow = row + 1;
                row = ExcelWriteExpenses(ws, row, selectedFirms, accentBlue, out statsAnchorRow);
                row = ExcelWriteGrandTotal(ws, row, exportEntries, selectedFirms);
                row = ExcelWriteFirmSummary(ws, row, exportEntries, accentBlue);
                ExcelWriteStats(ws, exportEntries, fields, statsAnchorRow);

                ws.Columns().AdjustToContents();
                if (ws.Column(1).Width < 6) ws.Column(1).Width = 6;
                var nameCol = columns.IsVisible(SalaryExportColumnKeys.Firm) ? 2 : 1;
                ws.Column(nameCol).Width = Math.Max(ws.Column(nameCol).Width, 28);
                for (int c = 1; c <= totalCols; c++)
                    if (c != nameCol && ws.Column(c).Width < 14) ws.Column(c).Width = 14;

                ws.SheetView.FreezeRows(headerRow);
                wb.SaveAs(dlg.FileName);
                ReportExported();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Export error: {ex.Message}";
                ToastService.Instance.Error(StatusMessage);
            }
        }

        private void ExportSelectedFirmsToPdf(
            HashSet<string> selectedFirms,
            List<SalaryEntry> exportEntries,
            SalaryExportColumnSelection? columnSelection = null,
            int fontStep = SalaryExportFontScale.DefaultStep)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "PDF (*.pdf)|*.pdf",
                FileName = $"Salary_{_selectedYear}-{_selectedMonth:D2}.pdf"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var columns = columnSelection ?? SalaryExportColumnSelection.All;
                var fields = ActiveCustomFields
                    .Where(f => columns.IsVisible(SalaryExportColumnKeys.Custom(f.Id)))
                    .ToList();
                var style = SalaryExportStyles.Get(_appSettingsService.Settings.SalaryExportStyle);
                if (style.IsClassic)
                {
                    SalaryPdfExportService.GenerateToFile(
                        dlg.FileName,
                        _selectedYear,
                        _selectedMonth,
                        exportEntries,
                        fields,
                        _financeService.GetFirmExpensesForFirms(_selectedYear, _selectedMonth, selectedFirms),
                        BuildSalaryPdfExportLabels(),
                        CurrencySymbol,
                        columns,
                        fontStep);
                }
                else
                {
                    var report = BuildStyledReport(selectedFirms, exportEntries, fields, columns);
                    SalaryStyledPdfExportService.GenerateToFile(dlg.FileName, report, style, fontStep);
                }

                StatusMessage = L("FinSalaryExportedPdf") is string pdfMsg && pdfMsg.Length > 0
                    ? pdfMsg
                    : "Exported PDF!";
                ToastService.Instance.Success(StatusMessage);
                _activityLogService.Log("ExportPdf", "Export", "", "",
                    $"Експортовано виплату {MonthDisplay} → PDF",
                    details: BuildSalaryExportDetails(selectedFirms, exportEntries, fields, dlg.FileName));
                try
                {
                    Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
                }
                catch (Exception ex2)
                {
                    LoggingService.LogWarning("SalaryViewModel.ExportPdf", $"Open file failed: {ex2.Message}");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Export error: {ex.Message}";
                ToastService.Instance.Error(StatusMessage);
            }
        }

        private SalaryStyledReport BuildStyledReport(
            HashSet<string> selectedFirms, List<SalaryEntry> exportEntries, List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns)
            => SalaryStyledReport.Build(
                _selectedYear, _selectedMonth, exportEntries, fields,
                _financeService.GetFirmExpensesForFirms(_selectedYear, _selectedMonth, selectedFirms),
                columns, BuildSalaryPdfExportLabels(), CurrencySymbol,
                new SalaryReportStatOptions(ShowStatPaid, ShowStatRemaining, ShowStatAdvances, ShowStatCustomAdd, ShowStatCustomSub));

        private SalaryPdfExportLabels BuildSalaryPdfExportLabels()
            => new()
            {
                ColFirm = DocL("FinColFirm") ?? "Firm",
                ColName = DocL("FinColName") ?? "Name",
                ColHours = DocL("FinColHours") ?? "Hours",
                ColRate = DocL("FinColRate") ?? "Rate",
                ColGross = DocL("FinColGross") ?? "Gross",
                ColAdvance = DocL("FinColAdvance") ?? "Advance",
                ColNet = DocL("FinColNet") ?? "Net Pay",
                ColNote = DocL("FinColNote") ?? "Note",
                ColPaid = DocL("FinColPaid") ?? "Paid",
                ColAmount = DocL("FinColAmount") ?? "Amount",
                FirmExpenses = DocL("FinFirmExpenses") ?? "Firm Expenses",
                ExpenseTotal = DocL("FinExpenseTotal") ?? "Total expenses",
                GrandTotal = DocL("FinStatGrandTotal") ?? "Grand Total",
                FirmBreakdown = DocL("FinFirmBreakdown") ?? "By Firm",
                PaidYes = "✓",
                ColNumber = DocL("FinReportNumber") ?? "No.",
                ReportTitle = DocL("FinReportTitle") ?? "Payments",
                People = DocL("FinReportPeople") ?? "people",
                StatusPaid = DocL("FinColPaid") ?? "Paid",
                StatusWaiting = DocL("FinReportWaiting") ?? "Waiting",
                Total = DocL("FinReportTotal") ?? "Total",
                StatPaid = DocL("FinStatPaid") ?? "Paid",
                StatRemaining = DocL("FinStatRemaining") ?? "Remaining",
                StatAdvances = DocL("FinStatAdvances") ?? "Advances",
                StatCustomAdd = DocL("FinStatCustomAdd") ?? "Surcharges",
                StatCustomSub = DocL("FinStatCustomSub") ?? "Deductions"
            };

        private int ExcelWriteTitle(IXLWorksheet ws, int totalCols)
        {
            var titleRange = ws.Range(1, 1, 2, totalCols);
            titleRange.Merge();
            ws.Cell(1, 1).Value = $"{_selectedMonth}.{_selectedYear}";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Font.FontSize = 24;
            ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(1, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            titleRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            titleRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#2F5496");
            titleRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#D9E2F3");
            ws.Row(1).Height = 22;
            ws.Row(2).Height = 22;
            return 3;
        }

        private int ExcelWriteHeader(
            IXLWorksheet ws,
            int row,
            List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns,
            int totalCols,
            XLColor accentBlue,
            double tableFont)
        {
            var headerCols = new List<string>();
            if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                headerCols.Add(DocL("FinColFirm") ?? "Firm");
            headerCols.Add(DocL("FinColName") ?? "Name");
            if (columns.IsVisible(SalaryExportColumnKeys.Hours))
                headerCols.Add(DocL("FinColHours") ?? "Hours");
            if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                headerCols.Add(DocL("FinColRate") ?? "Rate");
            if (columns.IsVisible(SalaryExportColumnKeys.Gross))
                headerCols.Add(DocL("FinColGross") ?? "Gross");
            if (columns.IsVisible(SalaryExportColumnKeys.Advance))
                headerCols.Add(DocL("FinColAdvance") ?? "Advance");
            foreach (var f in fields)
            {
                string prefix = f.Operation switch
                {
                    FieldOperation.Add => "+", FieldOperation.Subtract => "−",
                    FieldOperation.Multiply => "×", FieldOperation.Divide => "÷", _ => ""
                };
                headerCols.Add($"{prefix}{f.Name}");
            }
            if (columns.IsVisible(SalaryExportColumnKeys.Net))
                headerCols.Add(DocL("FinColNet") ?? "Net Pay");
            if (columns.IsVisible(SalaryExportColumnKeys.Note))
                headerCols.Add(DocL("FinColNote") ?? "Note");
            if (columns.IsVisible(SalaryExportColumnKeys.Paid))
                headerCols.Add(DocL("FinColPaid") ?? "Paid");

            for (int c = 0; c < headerCols.Count; c++)
            {
                var cell = ws.Cell(row, c + 1);
                cell.Value = headerCols[c];
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontSize = tableFont;
                cell.Style.Fill.BackgroundColor = accentBlue;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                cell.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
                cell.Style.Border.BottomBorderColor = XLColor.FromHtml("#2F5496");
            }
            ws.Row(row).Height = Math.Max(24, tableFont + 11);
            return row + 1;
        }

        private int ExcelWriteDataRows(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields, SalaryExportColumnSelection columns, int totalCols, XLColor accentBlue,
            double firmFont, double smallFont)
        {
            var lightBlue = XLColor.FromHtml("#D9E2F3");
            var lightGreen = XLColor.FromHtml("#E2EFDA");
            var firmGroups = exportEntries.GroupBy(e => e.FirmName).OrderBy(g => g.Key);
            bool isAlternate = false;

            foreach (var group in firmGroups)
            {
                var firmHeaderRange = ws.Range(row, 1, row, totalCols);
                firmHeaderRange.Merge();
                ws.Cell(row, 1).Value = group.Key;
                ws.Cell(row, 1).Style.Font.Bold = true;
                ws.Cell(row, 1).Style.Font.FontSize = firmFont;
                ws.Cell(row, 1).Style.Fill.BackgroundColor = lightBlue;
                ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                firmHeaderRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                firmHeaderRange.Style.Border.OutsideBorderColor = accentBlue;
                ws.Row(row).Height = Math.Max(26, firmFont + 11);
                row++;
                isAlternate = false;

                foreach (var entry in group.OrderBy(e => e.FullName))
                {
                    int col = 1;
                    var altColor = isAlternate ? XLColor.FromHtml("#F7F9FC") : XLColor.White;

                    if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                    {
                        ws.Cell(row, col).Value = entry.FirmName;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                        ws.Cell(row, col).Style.Font.FontSize = smallFont;
                        col++;
                    }

                    ws.Cell(row, col).Value = entry.DisplayName;
                    ws.Cell(row, col).Style.Font.Bold = true;
                    if (entry.GrossSalary > 0)
                        ws.Cell(row, col).Style.Fill.BackgroundColor = lightGreen;
                    col++;

                    if (columns.IsVisible(SalaryExportColumnKeys.Hours))
                    {
                        ws.Cell(row, col).Value = entry.HoursWorked;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.0";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                    {
                        ws.Cell(row, col).Value = entry.HourlyRate;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Gross))
                    {
                        ws.Cell(row, col).Value = entry.GrossSalary;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Advance))
                    {
                        ws.Cell(row, col).Value = entry.Advance;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        if (entry.Advance > 0)
                            ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#C62828");
                        col++;
                    }

                    foreach (var f in fields)
                    {
                        var val = entry.CustomValues.TryGetValue(f.Id, out var v) ? v : 0;
                        ws.Cell(row, col).Value = val;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Net))
                    {
                        ws.Cell(row, col).Value = entry.NetSalary;
                        ws.Cell(row, col).Style.NumberFormat.Format = "#,##0.00";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        ws.Cell(row, col).Style.Font.Bold = true;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#1565C0");
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Note))
                    {
                        ws.Cell(row, col).Value = entry.Note;
                        ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#888888");
                        ws.Cell(row, col).Style.Font.Bold = true;
                        ws.Cell(row, col).Style.Font.Italic = true;
                        col++;
                    }

                    if (columns.IsVisible(SalaryExportColumnKeys.Paid))
                    {
                        ws.Cell(row, col).Value = entry.IsPaid ? "✓" : "";
                        ws.Cell(row, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        if (entry.IsPaid)
                        {
                            ws.Cell(row, col).Style.Font.FontColor = XLColor.FromHtml("#2E7D32");
                            ws.Cell(row, col).Style.Font.Bold = true;
                        }
                    }

                    var rowBg = entry.IsPaid ? XLColor.FromHtml("#E8F5E9") : altColor;
                    for (int bc = 1; bc <= totalCols; bc++)
                    {
                        if (entry.IsPaid || ws.Cell(row, bc).Style.Fill.BackgroundColor == XLColor.NoColor)
                            ws.Cell(row, bc).Style.Fill.BackgroundColor = rowBg;
                    }

                    row++;
                    isAlternate = !isAlternate;
                }
            }
            return row;
        }

        private int ExcelWriteTotals(
            IXLWorksheet ws,
            int row,
            List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields,
            SalaryExportColumnSelection columns,
            int totalCols,
            XLColor accentBlue)
        {
            var expTotalHours = exportEntries.Sum(e => e.HoursWorked);
            var expTotalGross = exportEntries.Sum(e => e.GrossSalary);
            var expTotalNet = exportEntries.SumPayable();
            int totalsRow = row;

            var totalsYellow = XLColor.FromHtml("#FFF9C4");
            for (int bc = 1; bc <= totalCols; bc++)
                ws.Cell(totalsRow, bc).Style.Fill.BackgroundColor = totalsYellow;
            var totalsRange = ws.Range(totalsRow, 1, totalsRow, totalCols);
            totalsRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            totalsRange.Style.Border.OutsideBorderColor = accentBlue;
            ws.Row(totalsRow).Style.Font.Bold = true;
            ws.Row(totalsRow).Height = 24;

            int col = 1;
            if (columns.IsVisible(SalaryExportColumnKeys.Firm))
                col++;
            col++; // name

            if (columns.IsVisible(SalaryExportColumnKeys.Hours))
            {
                ws.Cell(totalsRow, col).Value = expTotalHours;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.0";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Rate))
                col++;

            if (columns.IsVisible(SalaryExportColumnKeys.Gross))
            {
                ws.Cell(totalsRow, col).Value = expTotalGross;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = ExcelCurrencyFormat;
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Advance))
            {
                var expTotalAdvance = exportEntries.Sum(e => e.Advance);
                ws.Cell(totalsRow, col).Value = expTotalAdvance;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                if (expTotalAdvance > 0)
                    ws.Cell(totalsRow, col).Style.Font.FontColor = XLColor.FromHtml("#C62828");
                col++;
            }

            foreach (var field in fields)
            {
                var fieldTotal = exportEntries.Sum(e => e.CustomValues.TryGetValue(field.Id, out var v) ? v : 0);
                ws.Cell(totalsRow, col).Value = fieldTotal;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                col++;
            }

            if (columns.IsVisible(SalaryExportColumnKeys.Net))
            {
                ws.Cell(totalsRow, col).Value = expTotalNet;
                ws.Cell(totalsRow, col).Style.NumberFormat.Format = ExcelCurrencyFormat;
                ws.Cell(totalsRow, col).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(totalsRow, col).Style.Font.FontColor = XLColor.FromHtml("#1565C0");
            }

            return totalsRow + 1;
        }

        private int ExcelWriteExpenses(IXLWorksheet ws, int row, HashSet<string> selectedFirms, XLColor accentBlue, out int statsAnchorRow)
        {
            var exportExpenses = _financeService.GetFirmExpensesForFirms(_selectedYear, _selectedMonth, selectedFirms);
            var lightOrange = XLColor.FromHtml("#FFF2CC");
            var warmOrange = XLColor.FromHtml("#F4B183");
            var thinBorder = XLBorderStyleValues.Thin;
            statsAnchorRow = row + 1;

            if (exportExpenses.Count == 0) return row;

            row += 1;
            statsAnchorRow = row;
            int expHeaderRow = row;

            var lExpenses = DocL("FinFirmExpenses") ?? "Firm Expenses";
            var expTitleRange = ws.Range(row, 1, row, 4);
            expTitleRange.Merge();
            ws.Cell(row, 1).Value = lExpenses;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Font.FontSize = 14;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#E65100");
            expTitleRange.Style.Fill.BackgroundColor = lightOrange;
            expTitleRange.Style.Border.BottomBorder = thinBorder;
            expTitleRange.Style.Border.BottomBorderColor = warmOrange;
            ws.Row(row).Height = 24;
            row++;

            foreach (var expense in exportExpenses)
            {
                ws.Cell(row, 1).Value = expense.FirmName;
                ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                ws.Cell(row, 1).Style.Font.FontSize = 12;
                ws.Cell(row, 2).Value = expense.Name;
                ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#4E342E");
                ws.Cell(row, 3).Value = expense.Amount;
                ws.Cell(row, 3).Style.NumberFormat.Format = ExcelCurrencyFormatWhole;
                ws.Cell(row, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 3).Style.Font.FontColor = XLColor.FromHtml("#E65100");
                for (int bc = 1; bc <= 4; bc++)
                {
                    ws.Cell(row, bc).Style.Border.BottomBorder = XLBorderStyleValues.Hair;
                    ws.Cell(row, bc).Style.Border.BottomBorderColor = XLColor.FromHtml("#E0D0C0");
                }
                row++;
            }

            var lExpTotal = DocL("FinExpenseTotal") ?? "Total expenses";
            ws.Cell(row, 2).Value = lExpTotal;
            ws.Cell(row, 2).Style.Font.Bold = true;
            ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#BF360C");
            ws.Cell(row, 3).Value = exportExpenses.Sum(e => e.Amount);
            ws.Cell(row, 3).Style.NumberFormat.Format = ExcelCurrencyFormatWhole;
            ws.Cell(row, 3).Style.Font.Bold = true;
            ws.Cell(row, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 3).Style.Font.FontColor = XLColor.FromHtml("#BF360C");
            var expTotalRange = ws.Range(row, 1, row, 4);
            expTotalRange.Style.Fill.BackgroundColor = lightOrange;
            expTotalRange.Style.Border.TopBorder = thinBorder;
            expTotalRange.Style.Border.TopBorderColor = warmOrange;
            expTotalRange.Style.Border.BottomBorder = thinBorder;
            expTotalRange.Style.Border.BottomBorderColor = warmOrange;
            row++;

            var expFullRange = ws.Range(expHeaderRow, 1, row - 1, 4);
            expFullRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            expFullRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#E65100");

            return row;
        }

        private int ExcelWriteGrandTotal(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries, HashSet<string> selectedFirms)
        {
            row += 1;
            var gold = XLColor.FromHtml("#FFD966");
            var lGrandTotal = DocL("FinStatGrandTotal") ?? "Grand Total";
            var exportExpenses = _financeService.GetFirmExpensesForFirms(_selectedYear, _selectedMonth, selectedFirms);
            var expensesTotal = exportExpenses?.Sum(e => e.Amount) ?? 0m;
            var expTotalNet = exportEntries.SumPayable();
            var grandTotalValue = expTotalNet + expensesTotal;

            var gtRange = ws.Range(row, 1, row, 4);
            ws.Cell(row, 1).Value = lGrandTotal;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 1).Style.Font.FontSize = 15;
            ws.Cell(row, 1).Style.Font.FontColor = XLColor.FromHtml("#3E2723");
            ws.Cell(row, 2).Value = grandTotalValue;
            ws.Cell(row, 2).Style.NumberFormat.Format = ExcelCurrencyFormat;
            ws.Cell(row, 2).Style.Font.Bold = true;
            ws.Cell(row, 2).Style.Font.FontSize = 15;
            ws.Cell(row, 2).Style.Font.FontColor = XLColor.FromHtml("#3E2723");
            ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            gtRange.Style.Fill.BackgroundColor = gold;
            gtRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            gtRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#F9A825");
            ws.Row(row).Height = 28;
            return row + 1;
        }

        private int ExcelWriteFirmSummary(IXLWorksheet ws, int row, List<SalaryEntry> exportEntries, XLColor accentBlue)
        {
            row += 1;
            var colHours = DocL("FinColHours") ?? "Hours";
            int firmTableHeaderRow = row;

            var firmHeaderCell = ws.Range(row, 2, row, 3);
            firmHeaderCell.Merge();
            firmHeaderCell.Value = DocL("FinColFirm") ?? "Firm";
            ws.Cell(row, 4).Value = DocL("FinColAmount") ?? "Amount";
            ws.Cell(row, 5).Value = colHours;
            var firmHeaderRange2 = ws.Range(row, 2, row, 5);
            firmHeaderRange2.Style.Font.Bold = true;
            firmHeaderRange2.Style.Font.FontSize = 13;
            firmHeaderRange2.Style.Fill.BackgroundColor = accentBlue;
            firmHeaderRange2.Style.Font.FontColor = XLColor.White;
            firmHeaderRange2.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            firmHeaderRange2.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
            firmHeaderRange2.Style.Border.BottomBorderColor = XLColor.FromHtml("#2F5496");
            row++;

            var expFirmSummaries = exportEntries
                .GroupBy(e => e.FirmName)
                .OrderByDescending(g => g.Sum(e => e.GrossSalary));
            bool firmAlt = false;

            foreach (var g in expFirmSummaries)
            {
                var firmAltColor = firmAlt ? XLColor.FromHtml("#F7F9FC") : XLColor.White;
                var firmNameCell = ws.Range(row, 2, row, 3);
                firmNameCell.Merge();
                firmNameCell.Value = g.Key;
                firmNameCell.Style.Font.FontColor = XLColor.FromHtml("#2F5496");
                firmNameCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                firmNameCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                ws.Cell(row, 4).Value = g.SumPayable();
                ws.Cell(row, 4).Style.NumberFormat.Format = ExcelCurrencyFormatWhole;
                ws.Cell(row, 4).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(row, 5).Value = g.Sum(e => e.HoursWorked);
                ws.Cell(row, 5).Style.NumberFormat.Format = "#,##0.0";
                ws.Cell(row, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                for (int bc = 2; bc <= 5; bc++)
                {
                    ws.Cell(row, bc).Style.Fill.BackgroundColor = firmAltColor;
                    ws.Cell(row, bc).Style.Border.BottomBorder = XLBorderStyleValues.Hair;
                    ws.Cell(row, bc).Style.Border.BottomBorderColor = XLColor.FromHtml("#D0D0D0");
                }
                row++;
                firmAlt = !firmAlt;
            }

            var firmTableRange = ws.Range(firmTableHeaderRow, 2, row - 1, 5);
            firmTableRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
            firmTableRange.Style.Border.OutsideBorderColor = accentBlue;

            var firmNameBlock = ws.Range(firmTableHeaderRow, 2, row - 1, 3);
            firmNameBlock.Style.Border.RightBorder = XLBorderStyleValues.Medium;
            firmNameBlock.Style.Border.RightBorderColor = accentBlue;

            var amountBlock = ws.Range(firmTableHeaderRow, 4, row - 1, 4);
            amountBlock.Style.Border.RightBorder = XLBorderStyleValues.Medium;
            amountBlock.Style.Border.RightBorderColor = accentBlue;
            return row;
        }

        private void ExcelWriteStats(IXLWorksheet ws, List<SalaryEntry> exportEntries,
            List<CustomSalaryField> fields, int statsAnchorRow)
        {
            var anyStats = ShowStatPaid || ShowStatRemaining || ShowStatAdvances || ShowStatCustomAdd || ShowStatCustomSub;
            if (!anyStats) return;

            var sPaid = exportEntries.Where(e => e.IsPaid).SumPayable();
            var sRemaining = exportEntries.Where(e => !e.IsPaid).SumPayable();
            var sAdvances = exportEntries.Sum(e => e.Advance);
            decimal sAdd = 0, sSub = 0;
            foreach (var entry in exportEntries)
            {
                if (entry.FieldDefinitions == null) continue;
                foreach (var f in entry.FieldDefinitions)
                {
                    if (!entry.CustomValues.TryGetValue(f.Id, out var val) || val == 0) continue;
                    if (f.Operation == FieldOperation.Add) sAdd += val;
                    else if (f.Operation == FieldOperation.Subtract) sSub += val;
                }
            }

            int sCol1 = 6, sCol2 = 7;
            int sRow = statsAnchorRow;

            var statItems = new List<(string label, decimal value, string bgColor, string borderColor)>();
            if (ShowStatPaid) statItems.Add((DocL("FinStatPaid") ?? "Paid", sPaid, "#E8F5E9", "#4CAF50"));
            if (ShowStatRemaining) statItems.Add((DocL("FinStatRemaining") ?? "Remaining", sRemaining, "#FBE9E7", "#E53935"));
            if (ShowStatAdvances) statItems.Add((DocL("FinStatAdvances") ?? "Advances", sAdvances, "#FFF3E0", "#FB8C00"));
            if (ShowStatCustomAdd) statItems.Add((DocL("FinStatCustomAdd") ?? "Surcharges", sAdd, "#E3F2FD", "#42A5F5"));
            if (ShowStatCustomSub) statItems.Add((DocL("FinStatCustomSub") ?? "Deductions", sSub, "#F3E5F5", "#AB47BC"));

            foreach (var (label, value, bgColor, borderColor) in statItems)
            {
                var labelCell = ws.Cell(sRow, sCol1);
                labelCell.Value = label;
                labelCell.Style.Font.Bold = true;
                labelCell.Style.Font.FontSize = 12;
                labelCell.Style.Font.FontColor = XLColor.FromHtml(borderColor);
                labelCell.Style.Fill.BackgroundColor = XLColor.FromHtml(bgColor);
                labelCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                var valCell = ws.Cell(sRow, sCol2);
                valCell.Value = value;
                valCell.Style.NumberFormat.Format = ExcelCurrencyFormatWhole;
                valCell.Style.Font.Bold = true;
                valCell.Style.Font.FontSize = 13;
                valCell.Style.Font.FontColor = XLColor.FromHtml(borderColor);
                valCell.Style.Fill.BackgroundColor = XLColor.FromHtml(bgColor);
                valCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                valCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                var statRowRange = ws.Range(sRow, sCol1, sRow, sCol2);
                statRowRange.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                statRowRange.Style.Border.OutsideBorderColor = XLColor.FromHtml(borderColor);
                sRow++;
            }

            ws.Column(sCol1).Width = 24;
            ws.Column(sCol2).Width = 18;
        }

        private void LoadExpenses()
        {
            var allLabel = L("FinFilterAll") ?? "All";
            var isAll = string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel;

            var expenses = isAll
                ? _financeService.GetFirmExpenses(_selectedYear, _selectedMonth)
                : _financeService.GetFirmExpenses(_selectedYear, _selectedMonth, _selectedFirmFilter);

            ShowExpenses(ExpensesToShow(expenses), reloadSuggestions: true);
        }

        /// <summary>Of the chosen firm (or all) and only of the firms this person may see.</summary>
        private List<FirmExpense> ExpensesToShow(List<FirmExpense> expenses)
        {
            var allLabel = L("FinFilterAll") ?? "All";
            if (!string.IsNullOrEmpty(_selectedFirmFilter) && _selectedFirmFilter != allLabel)
            {
                expenses = expenses
                    .Where(expense => string.Equals(expense.FirmName, _selectedFirmFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (PolicyService.IsCompanyDataScopeRestricted)
            {
                var accessibleFirmNames = GetAccessibleFirmNames(_selectedYear, _selectedMonth);
                expenses = expenses
                    .Where(expense => accessibleFirmNames.Contains(expense.FirmName))
                    .ToList();
            }

            return expenses;
        }

        private void ShowExpenses(List<FirmExpense> expenses, bool reloadSuggestions)
        {
            foreach (var old in FirmExpenses)
                old.PropertyChanged -= OnExpenseChanged;

            foreach (var exp in expenses)
            {
                exp.CanEdit = CanEditSalaryFirmSilently(exp.FirmName);
                exp.PropertyChanged += OnExpenseChanged;
            }

            FirmExpenses = new ObservableCollection<FirmExpense>(expenses);
            OnPropertyChanged(nameof(ExpenseHeaderText));
            RecalcTotals();
            RefreshExpenseView(reloadSuggestions);
        }

        private void OnExpenseChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(FirmExpense.Name) or nameof(FirmExpense.Amount)))
                return;

            ScheduleRecalcTotals();
            OnPropertyChanged(nameof(ExpenseHeaderText));
            if (sender is FirmExpense exp)
            {
                if (!CanEditSalaryFirm(exp.FirmName, "змінити витрату"))
                    return;

                _ = PersistExpenseChangeAsync(exp);
            }
        }

        private async Task PersistExpenseChangeAsync(FirmExpense exp)
        {
            // One after another: the second change of an expense must know what the first one has saved.
            await _expenseSaveGate.WaitAsync().ConfigureAwait(true);
            try
            {
                await _financeService.UpdateFirmExpenseAsync(exp).ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage))
                    StatusMessage = _financeService.LastSalaryConflictMessage;
                AfterExpenseSaved(exp);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.PersistExpenseChangeAsync", ex);
                ExpenseNotSaved(exp);
            }
            finally
            {
                _expenseVersion++;
                _expenseSaveGate.Release();
            }
        }

        private async Task<bool> AddExpenseAsync(string name, decimal amount)
        {
            if (!PolicyService.EnsureWriteAllowed("додати витрату"))
                return false;

            var allLabel = L("FinFilterAll") ?? "All";
            var isAll = string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel;

            if (isAll)
            {
                StatusMessage = L("FinExpenseSelectFirm") ?? "Select a firm first to add expenses";
                return false;
            }
            if (!CanEditSalaryFirm(_selectedFirmFilter, "додати витрату"))
                return false;

            var exp = new FirmExpense
            {
                Year = _selectedYear,
                Month = _selectedMonth,
                FirmName = _selectedFirmFilter,
                Name = name,
                Amount = amount,
                CanEdit = true
            };

            try
            {
                await _financeService.AddFirmExpenseAsync(exp).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.AddExpenseAsync", ex);
                ExpenseNotSaved(null);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage))
            {
                StatusMessage = _financeService.LastSalaryConflictMessage;
                return false;
            }

            _expenseVersion++;
            AfterExpenseSaved(exp);
            exp.PropertyChanged += OnExpenseChanged;
            FirmExpenses.Add(exp);
            OnPropertyChanged(nameof(ExpenseHeaderText));
            RecalcTotals();
            RefreshExpenseView(reloadSuggestions: false);
            return true;
        }

        private async Task RemoveExpenseAsync(string? expenseId)
        {
            if (!PolicyService.EnsureWriteAllowed("видалити витрату"))
                return;

            if (string.IsNullOrEmpty(expenseId)) return;
            var item = FirmExpenses.FirstOrDefault(e => e.Id == expenseId);
            if (item == null)
                return;

            if (!CanEditSalaryFirm(item.FirmName, "видалити витрату"))
                return;

            try
            {
                await _financeService.RemoveFirmExpenseAsync(expenseId, item.Year, item.Month, item.Stored).ConfigureAwait(true);
                _expenseVersion++;
                AfterExpenseSaved(item);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.RemoveExpenseAsync", ex);
                ExpenseNotSaved(null);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage))
            {
                StatusMessage = _financeService.LastSalaryConflictMessage;
                return;
            }

            item.PropertyChanged -= OnExpenseChanged;
            FirmExpenses.Remove(item);
            OnPropertyChanged(nameof(ExpenseHeaderText));
            RecalcTotals();
            RefreshExpenseView(reloadSuggestions: false);
        }

        private async Task MarkAllPaidAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("позначити зарплати як оплачені"))
                return;
            var visibleEntries = VisibleEntries()
                .Where(entry => entry.CanEditSalary && !entry.IsPaid)
                .ToList();
            if (visibleEntries.Count == 0)
            {
                if (!VisibleEntries().Any(entry => entry.CanEditSalary))
                    ShowSalaryViewOnlyWarning();
                else
                    StatusMessage = L("FinSalaryAllAlreadyPaid")
                        ?? "Усі видимі працівники вже позначені як виплачені.";
                return;
            }

            await _paidPersistGate.WaitAsync().ConfigureAwait(true);
            var year = _selectedYear;
            var month = _selectedMonth;
            var writtenFolders = new List<(string Folder, string FirmName)>();
            var saved = false;
            try
            {
                SetPaidFlags(visibleEntries, paid: true, trackChanges: true);

                var fields = ActiveCustomFields.ToList();
                var historyJobs = new List<(string Folder, string FirmName, SalaryHistoryRecord Record)>(visibleEntries.Count);
                foreach (var entry in visibleEntries)
                {
                    if (string.IsNullOrEmpty(entry.EmployeeFolder))
                        continue;

                    var folder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
                    var record = _financeService.BuildHistoryRecord(entry, year, month, fields);
                    historyJobs.Add((folder, entry.FirmName, record));
                }

                var written = await Task.Run(() =>
                {
                    var succeeded = new List<(string Folder, string FirmName)>();
                    foreach (var (folder, firmName, record) in historyJobs)
                    {
                        if (!_financeService.TrySaveSalaryHistoryRecord(folder, record))
                            return (ok: false, succeeded);
                        succeeded.Add((folder, firmName));
                    }

                    return (ok: true, succeeded);
                }).ConfigureAwait(true);
                writtenFolders = written.succeeded;

                if (!written.ok)
                {
                    await CompensatePaidHistoryAsync(writtenFolders, year, month).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: false, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                    return;
                }

                RecalcTotals();
                if (!await SaveReportAsync().ConfigureAwait(true))
                {
                    await CompensatePaidHistoryAsync(writtenFolders, year, month).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: false, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                    return;
                }

                saved = true;
                var firmNames = visibleEntries.Select(e => e.FirmName).Distinct().ToList();
                _activityLogService.Log("MonthPaid", "Salary", string.Join(", ", firmNames), "",
                    $"Позначено оплачено: {MonthDisplay} ({visibleEntries.Count} працівників)");
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.MarkAllPaidAsync", ex);
                if (!saved)
                {
                    await CompensatePaidHistoryAsync(writtenFolders, year, month).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: false, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                }
            }
            finally
            {
                _paidPersistGate.Release();
            }
        }

        private async Task MarkAllUnpaidAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("зняти позначку оплати зарплат"))
                return;
            var visibleEntries = VisibleEntries()
                .Where(entry => entry.CanEditSalary && entry.IsPaid)
                .ToList();
            if (visibleEntries.Count == 0)
            {
                if (!VisibleEntries().Any(entry => entry.CanEditSalary))
                    ShowSalaryViewOnlyWarning();
                else
                    StatusMessage = L("FinSalaryAllAlreadyUnpaid")
                        ?? "Усі видимі працівники вже без позначки виплати.";
                return;
            }

            await _paidPersistGate.WaitAsync().ConfigureAwait(true);
            var removedRows = new List<(string Folder, SalaryHistoryRecord? Previous)>();
            var saved = false;
            try
            {
                var year = _selectedYear;
                var month = _selectedMonth;
                var removeJobs = new List<(string Folder, string FirmName, SalaryHistoryRecord? Previous)>(visibleEntries.Count);
                foreach (var entry in visibleEntries)
                {
                    if (string.IsNullOrEmpty(entry.EmployeeFolder))
                        continue;

                    var folder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
                    var previous = TryGetSalaryHistoryRecord(entry.EmployeeFolder, entry.EmployeeId, entry.FirmName, year, month);
                    removeJobs.Add((folder, entry.FirmName, previous));
                }

                SetPaidFlags(visibleEntries, paid: false, trackChanges: true);

                var removed = await Task.Run(() =>
                {
                    var succeeded = new List<(string Folder, SalaryHistoryRecord? Previous)>();
                    foreach (var (folder, firmName, previous) in removeJobs)
                    {
                        if (!_financeService.TryRemoveSalaryHistoryRecord(folder, year, month, firmName))
                            return (ok: false, succeeded);
                        succeeded.Add((folder, previous));
                    }

                    return (ok: true, succeeded);
                }).ConfigureAwait(true);
                removedRows = removed.succeeded;

                if (!removed.ok)
                {
                    await RestoreRemovedHistoryAsync(removedRows).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: true, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                    return;
                }

                RecalcTotals();
                if (!await SaveReportAsync().ConfigureAwait(true))
                {
                    await RestoreRemovedHistoryAsync(removedRows).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: true, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                    return;
                }

                saved = true;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.MarkAllUnpaidAsync", ex);
                if (!saved)
                {
                    await RestoreRemovedHistoryAsync(removedRows).ConfigureAwait(true);
                    SetPaidFlags(visibleEntries, paid: true, trackChanges: false);
                    ShowPaidPersistFailed();
                    RecalcTotals();
                }
            }
            finally
            {
                _paidPersistGate.Release();
            }
        }

        internal void OnEntryPaidChanged(SalaryEntry? entry)
        {
            // Bulk Mark All Paid/Unpaid already writes history and saves once at the end.
            if (_suppressPaidAutoSave)
                return;

            if (entry != null)
            {
                if (!entry.CanEditSalary)
                {
                    _suppressEntryChangeTracking = true;
                    try
                    {
                        entry.IsPaid = !entry.IsPaid;
                    }
                    finally
                    {
                        _suppressEntryChangeTracking = false;
                    }

                    ShowSalaryViewOnlyWarning();
                    return;
                }

                _ = PersistPaidChangeAsync(entry);
                return;
            }

            RecalcTotals();
            SaveReport();
        }

        private async Task PersistPaidChangeAsync(SalaryEntry entry)
        {
            await _paidPersistGate.WaitAsync().ConfigureAwait(true);
            var lastDesiredPaid = entry.IsPaid;
            try
            {
                while (true)
                {
                    lastDesiredPaid = entry.IsPaid;
                    var persisted = await TryPersistPaidStateAsync(entry, lastDesiredPaid).ConfigureAwait(true);
                    if (!persisted)
                    {
                        RevertPaidFlag(entry, !lastDesiredPaid);
                        ShowPaidPersistFailed();
                        break;
                    }

                    if (entry.IsPaid == lastDesiredPaid)
                        break;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("SalaryViewModel.PersistPaidChangeAsync", ex);
                RevertPaidFlag(entry, !lastDesiredPaid);
                ShowPaidPersistFailed();
            }
            finally
            {
                _paidPersistGate.Release();
            }
        }

        private async Task<bool> TryPersistPaidStateAsync(SalaryEntry entry, bool desiredPaid)
        {
            var year = _selectedYear;
            var month = _selectedMonth;
            var firmName = entry.FirmName;
            var historyWritten = false;
            string? folder = null;
            SalaryHistoryRecord? previousHistory = null;

            if (!string.IsNullOrEmpty(entry.EmployeeFolder))
            {
                folder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
                previousHistory = TryGetSalaryHistoryRecord(entry.EmployeeFolder, entry.EmployeeId, firmName, year, month);
                var historyRecord = desiredPaid
                    ? _financeService.BuildHistoryRecord(entry, year, month, ActiveCustomFields.ToList())
                    : null;

                var historyOk = await Task.Run(() =>
                {
                    if (desiredPaid)
                        return historyRecord != null && _financeService.TrySaveSalaryHistoryRecord(folder, historyRecord);

                    return _financeService.TryRemoveSalaryHistoryRecord(folder, year, month, firmName);
                }).ConfigureAwait(true);

                if (!historyOk)
                    return false;

                historyWritten = true;
            }

            try
            {
                RecalcTotals();
                if (await SaveReportAsync().ConfigureAwait(true))
                    return true;
            }
            catch
            {
                if (historyWritten && !string.IsNullOrEmpty(folder))
                    CompensateSingleHistory(desiredPaid, folder, year, month, firmName, previousHistory);
                throw;
            }

            if (historyWritten && !string.IsNullOrEmpty(folder))
                CompensateSingleHistory(desiredPaid, folder, year, month, firmName, previousHistory);

            return false;
        }

        private async Task CompensatePaidHistoryAsync(
            IReadOnlyList<(string Folder, string FirmName)> written,
            int year,
            int month)
        {
            await Task.Run(() =>
            {
                foreach (var (folder, firmName) in written)
                    _financeService.TryRemoveSalaryHistoryRecord(folder, year, month, firmName);
            }).ConfigureAwait(true);
        }

        private async Task RestoreRemovedHistoryAsync(IReadOnlyList<(string Folder, SalaryHistoryRecord? Previous)> removed)
        {
            await Task.Run(() =>
            {
                foreach (var (folder, previous) in removed)
                {
                    if (previous != null)
                        _financeService.TrySaveSalaryHistoryRecord(folder, previous);
                }
            }).ConfigureAwait(true);
        }

        private void CompensateSingleHistory(
            bool desiredPaid,
            string folder,
            int year,
            int month,
            string firmName,
            SalaryHistoryRecord? previousHistory)
        {
            if (desiredPaid)
            {
                _financeService.TryRemoveSalaryHistoryRecord(folder, year, month, firmName);
                return;
            }

            if (previousHistory != null)
                _financeService.TrySaveSalaryHistoryRecord(folder, previousHistory);
        }

        private void SetPaidFlags(IReadOnlyList<SalaryEntry> entries, bool paid, bool trackChanges)
        {
            _suppressPaidAutoSave = true;
            if (!trackChanges)
                _suppressEntryChangeTracking = true;
            try
            {
                foreach (var entry in entries)
                    entry.IsPaid = paid;
            }
            finally
            {
                _suppressPaidAutoSave = false;
                _suppressEntryChangeTracking = false;
            }

            if (trackChanges)
                return;

            RefreshDirtyAfterPaidRevert(entries);
        }

        private void RevertPaidFlag(SalaryEntry entry, bool previousPaid)
        {
            if (entry.IsPaid == previousPaid)
            {
                RecalcTotals();
                return;
            }

            _suppressPaidAutoSave = true;
            _suppressEntryChangeTracking = true;
            try
            {
                entry.IsPaid = previousPaid;
            }
            finally
            {
                _suppressPaidAutoSave = false;
                _suppressEntryChangeTracking = false;
            }

            RefreshDirtyAfterPaidRevert(new[] { entry });
            RecalcTotals();
        }

        private void RefreshDirtyAfterPaidRevert(IEnumerable<SalaryEntry> entries)
        {
            foreach (var entry in entries)
            {
                var key = BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);
                if (_originalEntrySnapshots.TryGetValue(key, out var snapshot) && snapshot.Matches(entry))
                    _dirtySalaryEntryKeys.Remove(key);
            }

            IsDirty = _dirtySalaryEntryKeys.Count > 0 || EntriesHaveSnapshotChanges(Entries);
        }

        private void ShowPaidPersistFailed()
        {
            StatusMessage = !string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage)
                ? _financeService.LastSalaryConflictMessage
                : (L("FinSalaryPaidPersistFailed")
                   ?? "Не вдалося зберегти позначку виплати. Галочку повернуто.");
        }

        private void WriteSalaryHistory(SalaryEntry entry)
        {
            if (string.IsNullOrEmpty(entry.EmployeeFolder)) return;
            var folder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
            var record = _financeService.BuildHistoryRecord(entry, _selectedYear, _selectedMonth, ActiveCustomFields.ToList());
            _financeService.TrySaveSalaryHistoryRecord(folder, record);
        }

        private void RemoveSalaryHistory(SalaryEntry entry)
        {
            if (string.IsNullOrEmpty(entry.EmployeeFolder)) return;
            var folder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
            _financeService.TryRemoveSalaryHistoryRecord(folder, _selectedYear, _selectedMonth, entry.FirmName);
        }

        private void SelectFirm(string? firmName)
        {
            var allLabel = L("FinFilterAll") ?? "All";
            if (string.IsNullOrEmpty(firmName))
            {
                SelectedFirmFilter = allLabel;
                return;
            }
            SelectedFirmFilter = string.Equals(_selectedFirmFilter, firmName, StringComparison.OrdinalIgnoreCase)
                ? allLabel
                : firmName;
        }

        public void SaveExpensesNow()
        {
            if (!PolicyService.EnsureWriteAllowed("зберегти витрати"))
                return;

            var allLabel = L("FinFilterAll") ?? "All";
            var isAll = string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel;
            if (!isAll && !CanEditSalaryFirm(_selectedFirmFilter, "зберегти витрати"))
                return;

            if (PolicyService.IsCompanyDataScopeRestricted && isAll)
            {
                LoggingService.LogInfo(
                    "Salary.SaveExpenses.RestrictedScope",
                    $"Skipped all-firm expense save for restricted business user in {_selectedYear:D4}-{_selectedMonth:D2}.");
                return;
            }

            _financeService.SaveFirmExpenses(FirmExpenses.ToList(), _selectedYear, _selectedMonth, isAll ? null : _selectedFirmFilter);
        }

        private List<FirmExpense> BuildExpensesForSave(int year, int month)
        {
            var allLabel = L("FinFilterAll") ?? "All";
            var isAll = string.IsNullOrEmpty(_selectedFirmFilter) || _selectedFirmFilter == allLabel;
            if (isAll)
                return FirmExpenses.ToList();

            return FirmExpenses.ToList();
        }

        public void Cleanup()
        {
            LoggingService.LogInfo("SalaryViewModel.Cleanup", "Unsubscribed sync and cancelled pending work.");
            _syncEventService.SyncEventReceived -= OnSyncEventReceived;
            _refreshStopped = true;
            _financeService.InvalidatePaymentsCache();
            DataLoaded = null;
            _editingSalaryEntryKey = null;
            _deferredSalarySyncReload = false;
            Interlocked.Increment(ref _recalcTotalsVersion);
            _recalcTotalsScheduled = false;
            lock (_salaryConflictGate)
                _pendingSalaryConflicts.Clear();

            // Invalidate in-flight loads / refreshes so they ignore late completions.
            Interlocked.Increment(ref _loadReportVersion);
            Interlocked.Increment(ref _advanceRefreshVersion);

            CancelPendingCtsMap(_ratePropagationGate, _ratePropagationCtsByKey);
            CancelPendingCtsMap(_salarySyncGate, _salarySyncReloadCtsByKey);

            var noteCts = Interlocked.Exchange(ref _notePropagationCts, null);
            noteCts?.Cancel();

            OnSalaryDetailsClose();
        }

        private static void CancelPendingCtsMap(
            object gate,
            Dictionary<string, CancellationTokenSource> map)
        {
            List<CancellationTokenSource> pending;
            lock (gate)
            {
                pending = map.Values.ToList();
                map.Clear();
            }

            foreach (var cts in pending)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                    // Ignore cancel races from in-flight callbacks.
                }
            }
        }

        private void OnSalaryDetailsClose()
        {
            IsEmployeeDetailsOpen = false;
            if (EmployeeDetailsVm != null)
            {
                EmployeeDetailsVm.RequestClose -= OnSalaryDetailsClose;
                EmployeeDetailsVm.Cleanup();
                EmployeeDetailsVm = null;
            }
        }

        private void OpenEmployee(SalaryEntry? entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.EmployeeFolder)) return;
            var resolvedFolder = _financeService.ResolveEmployeeFolder(entry.EmployeeFolder, entry.EmployeeId);
            if (resolvedFolder != entry.EmployeeFolder)
                entry.EmployeeFolder = resolvedFolder;
            if (!Directory.Exists(resolvedFolder))
            {
                AppMessageBox.Show(
                    $"{L("MsgOpenFolderFail") ?? "Could not open folder."}\n\n{resolvedFolder}",
                    L("TitleWarning") ?? "Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (EmployeeDetailsVm != null)
            {
                EmployeeDetailsVm.RequestClose -= OnSalaryDetailsClose;
                EmployeeDetailsVm.Cleanup();
            }
            EmployeeDetailsVm = _employeeDetailsViewModelFactory.Create(
                entry.FirmName,
                resolvedFolder,
                _employeeService,
                financeContextMonth: new DateTime(_selectedYear, _selectedMonth, 1));
            EmployeeDetailsVm.RequestClose += OnSalaryDetailsClose;
            IsEmployeeDetailsOpen = true;
        }

        private sealed class SalaryEntrySnapshot
        {
            private readonly string _employeeId;
            private readonly string _employeeFolder;
            private readonly string _fullName;
            private readonly string _firmName;
            private readonly string _updatedAt;
            private readonly decimal _hoursWorked;
            private readonly decimal _hourlyRate;
            private readonly decimal _savedNetSalary;
            private readonly string _status;
            private readonly string _note;
            private readonly string _colorTag;
            private readonly Dictionary<string, decimal> _customValues;

            private SalaryEntrySnapshot(SalaryEntry entry)
            {
                _employeeId = entry.EmployeeId ?? string.Empty;
                _employeeFolder = entry.EmployeeFolder ?? string.Empty;
                _fullName = entry.FullName ?? string.Empty;
                _firmName = entry.FirmName ?? string.Empty;
                _updatedAt = entry.UpdatedAt ?? string.Empty;
                _hoursWorked = entry.HoursWorked;
                _hourlyRate = entry.HourlyRate;
                _savedNetSalary = entry.SavedNetSalary;
                _status = entry.Status ?? string.Empty;
                _note = entry.Note ?? string.Empty;
                _colorTag = entry.ColorTag ?? string.Empty;
                _customValues = new Dictionary<string, decimal>(entry.CustomValues ?? new Dictionary<string, decimal>(), StringComparer.OrdinalIgnoreCase);
            }

            public static SalaryEntrySnapshot From(SalaryEntry entry) => new(entry);

            public bool Matches(SalaryEntry entry)
            {
                return string.Equals(_employeeId, entry.EmployeeId ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_employeeFolder, entry.EmployeeFolder ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_fullName, entry.FullName ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_firmName, entry.FirmName ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_updatedAt, entry.UpdatedAt ?? string.Empty, StringComparison.Ordinal)
                    && _hoursWorked == entry.HoursWorked
                    && _hourlyRate == entry.HourlyRate
                    // Advance is a derived value (recomputed on every load), so it must not
                    // by itself mark a row as changed — otherwise every recompute resaves all rows.
                    && _savedNetSalary == entry.SavedNetSalary
                    && string.Equals(_status, entry.Status ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_note, entry.Note ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(_colorTag, entry.ColorTag ?? string.Empty, StringComparison.Ordinal)
                    && CustomValuesMatch(entry.CustomValues);
            }

            private bool CustomValuesMatch(Dictionary<string, decimal>? current)
            {
                current ??= new Dictionary<string, decimal>();
                if (_customValues.Count != current.Count)
                    return false;

                foreach (var pair in _customValues)
                {
                    if (!current.TryGetValue(pair.Key, out var currentValue) || currentValue != pair.Value)
                        return false;
                }

                return true;
            }
        }

        private static string? L(string key)
        {
            return Application.Current?.TryFindResource(key) as string;
        }

        private string? DocL(string key)
        {
            try { return _documentLocalizationService.Get(key) ?? L(key); }
            catch { return L(key); }
        }
    }
}
