using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public class ProblemsViewModel : ViewModelBase, ICleanable
    {
        private const int LoadProblemsDebounceMs = 150;
        private readonly NavigationService _navigationService;
        private readonly EmployeeService _employeeService;
        private readonly CompanyService _companyService;
        private readonly EmployeeDetailsViewModelFactory _employeeDetailsViewModelFactory;
        private readonly ActivityLogService _activityLogService;
        private readonly DocumentLocalizationService _documentLocalizationService;
        private readonly Action _onProbDetailsClose;
        private readonly Action<EmployeeDataChangedEventArgs> _onProbDetailsChanged;
        private int _loadProblemsVersion;
        private CancellationTokenSource? _loadProblemsDebounceCts;
        private CancellationTokenSource? _loadProblemsCts;

        public ICommand GoBackCommand { get; }
        public ICommand OpenEmployeeCommand { get; }
        public ICommand IgnoreProblemCommand { get; }
        public ICommand CloseCustomDocumentValidityCommand { get; }
        public ICommand RestoreProblemCommand { get; }
        public ICommand ExportToPdfCommand { get; }
        public ICommand FilterExpiredCommand { get; }
        public ICommand FilterWarningCommand { get; }
        public ICommand FilterIgnoredCommand { get; }
        public ICommand ClearFiltersCommand { get; }
        public ICommand ShowMainTabCommand { get; }
        public ICommand OpenDocumentCommand { get; }
        public ICommand ShowSignedTabCommand { get; }
        public ICommand SetOneColumnCommand { get; }
        public ICommand SetTwoColumnsCommand { get; }

        private readonly AppSettingsService _appSettingsService;
        private string _viewMode;

        public bool IsTwoColumns => _viewMode == "Two";
        public bool IsOneColumn => !IsTwoColumns;

        private void SetViewMode(string mode)
        {
            if (_viewMode != mode)
            {
                _viewMode = mode;
                _appSettingsService.Settings.ProblemsViewMode = mode;
                _appSettingsService.SaveSettings();
            }

            // Raised even when unchanged so a toggle that unchecked itself on click snaps back.
            OnPropertyChanged(nameof(IsTwoColumns));
            OnPropertyChanged(nameof(IsOneColumn));
        }

        private List<EmployeeProblemGroup> _allGroups = new();
        private List<EmployeeProblemGroup> _ignoredGroups = new();
        private List<DocumentExpiryInfo> _ignoredProblems = new();

        private ObservableCollection<EmployeeProblemGroup> _problemGroups = new();
        public ObservableCollection<EmployeeProblemGroup> ProblemGroups
        {
            get => _problemGroups;
            set => SetProperty(ref _problemGroups, value);
        }

        private int _totalProblems;
        public int TotalProblems
        {
            get => _totalProblems;
            set => SetProperty(ref _totalProblems, value);
        }

        private int _totalPeople;
        public int TotalPeople
        {
            get => _totalPeople;
            set => SetProperty(ref _totalPeople, value);
        }

        private int _expiredCount;
        public int ExpiredCount
        {
            get => _expiredCount;
            set => SetProperty(ref _expiredCount, value);
        }

        private int _expiredPeople;
        public int ExpiredPeople
        {
            get => _expiredPeople;
            set { SetProperty(ref _expiredPeople, value); OnPropertyChanged(nameof(ExpiredPeopleText)); }
        }

        public string ExpiredPeopleText => ResF("ProbPeopleCount", ExpiredPeople);

        private int _warningCount;
        public int WarningCount
        {
            get => _warningCount;
            set => SetProperty(ref _warningCount, value);
        }

        private int _warningPeople;
        public int WarningPeople
        {
            get => _warningPeople;
            set { SetProperty(ref _warningPeople, value); OnPropertyChanged(nameof(WarningPeopleText)); }
        }

        public string WarningPeopleText => ResF("ProbPeopleCount", WarningPeople);

        private string _subtitle = "";
        public string Subtitle
        {
            get => _subtitle;
            set => SetProperty(ref _subtitle, value);
        }

        private int _ignoredCount;
        public int IgnoredCount
        {
            get => _ignoredCount;
            set => SetProperty(ref _ignoredCount, value);
        }

        private bool _hasProblems;
        public bool HasProblems
        {
            get => _hasProblems;
            set => SetProperty(ref _hasProblems, value);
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

        private string _activeFilter = "All";
        public string ActiveFilter
        {
            get => _activeFilter;
            set
            {
                var changed = SetProperty(ref _activeFilter, value);

                // Raised even when nothing changed: a ToggleButton unchecks itself on click, and
                // only a fresh notification puts it back in line with the filter.
                OnPropertyChanged(nameof(IsFilterExpired));
                OnPropertyChanged(nameof(IsFilterWarning));
                OnPropertyChanged(nameof(IsFilterIgnored));

                if (changed)
                    ApplyFilter();
            }
        }

        public bool IsFilterExpired => ActiveFilter == "Expired";
        public bool IsFilterWarning => ActiveFilter == "Warning";
        public bool IsFilterIgnored => ActiveFilter == "Ignored";

        /// <summary>The second tab: the agency's own signed documents. The first one holds passport, visa, insurance and permit.</summary>
        private bool _isSignedTab;
        public bool IsSignedTab
        {
            get => _isSignedTab;
            set
            {
                if (!SetProperty(ref _isSignedTab, value))
                    return;
                CountTab();
                ApplyFilter();
            }
        }

        private int _mainTabCount;
        public int MainTabCount
        {
            get => _mainTabCount;
            set => SetProperty(ref _mainTabCount, value);
        }

        private int _signedTabCount;
        public int SignedTabCount
        {
            get => _signedTabCount;
            set => SetProperty(ref _signedTabCount, value);
        }

        private void ToggleFilter(string filter) => ActiveFilter = ActiveFilter == filter ? "All" : filter;

        private string _allFirmsLabel = "";

        private ObservableCollection<string> _firmOptions = new();
        public ObservableCollection<string> FirmOptions
        {
            get => _firmOptions;
            set => SetProperty(ref _firmOptions, value);
        }

        private string _selectedFirm = "";
        public string SelectedFirm
        {
            get => _selectedFirm;
            set
            {
                if (SetProperty(ref _selectedFirm, value))
                {
                    OnPropertyChanged(nameof(HasActiveFilters));
                    ApplyFilter();
                }
            }
        }

        private string _searchQuery = "";
        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetProperty(ref _searchQuery, value))
                {
                    OnPropertyChanged(nameof(HasActiveFilters));
                    ApplyFilter();
                }
            }
        }

        public bool HasActiveFilters =>
            !string.IsNullOrWhiteSpace(_searchQuery)
            || (!string.IsNullOrEmpty(_selectedFirm) && _selectedFirm != _allFirmsLabel);

        private bool _isAllClear;
        public bool IsAllClear
        {
            get => _isAllClear;
            set => SetProperty(ref _isAllClear, value);
        }

        private string _allClearTitle = "";
        /// <summary>"All is fine" may be said for everything only when the other tab is empty too.</summary>
        public string AllClearTitle
        {
            get => _allClearTitle;
            set => SetProperty(ref _allClearTitle, value);
        }

        private bool _isFilteredEmpty;
        public bool IsFilteredEmpty
        {
            get => _isFilteredEmpty;
            set => SetProperty(ref _isFilteredEmpty, value);
        }

        private bool _isIgnoredEmpty;
        public bool IsIgnoredEmpty
        {
            get => _isIgnoredEmpty;
            set => SetProperty(ref _isIgnoredEmpty, value);
        }

        public string Title => Res("ProbTitle") ?? "Problems — all companies";

        private static new string? Res(string key)
        {
            try { return Application.Current.FindResource(key) as string; }
            catch (Exception ex) { LoggingService.LogError("ProblemsViewModel.Res", ex); return null; }
        }

        private static string ResF(string key, params object[] args)
        {
            var fmt = Res(key);
            return fmt != null ? string.Format(fmt, args) : string.Join(" ", args);
        }

        private string? DocRes(string key)
        {
            try { return _documentLocalizationService.Get(key) ?? Res(key); }
            catch (Exception ex) { LoggingService.LogError("ProblemsViewModel.DocRes", ex); return Res(key); }
        }

        private string DocResF(string key, params object[] args)
        {
            var fmt = DocRes(key);
            return fmt != null ? string.Format(fmt, args) : string.Join(" ", args);
        }

        internal const string DocKeyPassport = "Паспорт";
        internal const string DocKeyVisa = "Віза";
        internal const string DocKeyInsurance = "Страховка";
        internal const string DocKeyWorkPermit = "Дозвіл на роботу";

        internal static string LocalizeDocType(string internalKey) => internalKey switch
        {
            DocKeyPassport => Res("ProbDocPassport") ?? internalKey,
            DocKeyVisa => Res("ProbDocVisa") ?? internalKey,
            DocKeyInsurance => Res("ProbDocInsurance") ?? internalKey,
            DocKeyWorkPermit => Res("ProbDocWorkPermit") ?? internalKey,
            _ => internalKey
        };

        private static string LocalizePassportPage2() => Res("StepPassportPage2Data") ?? "Дані з паспорту (стор. 2)";

        private string DocLocalizeDocType(DocumentExpiryInfo info) => info.IsPassportPage2
            ? DocRes("StepPassportPage2Data") ?? info.DocumentTypeDisplay
            : DocLocalizeDocType(info.DocumentType);

        private string DocLocalizeDocType(string internalKey) => internalKey switch
        {
            DocKeyPassport => DocRes("ProbDocPassport") ?? internalKey,
            DocKeyVisa => DocRes("ProbDocVisa") ?? internalKey,
            DocKeyInsurance => DocRes("ProbDocInsurance") ?? internalKey,
            DocKeyWorkPermit => DocRes("ProbDocWorkPermit") ?? internalKey,
            _ => internalKey
        };

        /// <summary>
        /// Short status for the badge. Long overdue documents read in months or years, because
        /// "531 days" is hard to take in at a glance; <paramref name="exact"/> always gives days.
        /// </summary>
        public static string DaysRemainingText(int days, bool exact = false)
        {
            if (days < 0)
            {
                var overdue = -days;
                if (exact || overdue < 60)
                    return ResF("ProbDaysExpired", overdue);
                if (overdue < 365)
                    return ResF("ProbExpiredMonths", overdue / 30);

                var years = overdue / 365;
                var months = overdue % 365 / 30;
                return months == 0
                    ? ResF("ProbExpiredYears", years)
                    : ResF("ProbExpiredYearsMonths", years, months);
            }
            if (days == 0)
                return Res("ProbDaysToday") ?? "expires today";
            return ResF("ProbDaysLeft", days);
        }

        private string DocDaysRemainingText(int days)
        {
            if (days < 0)
                return DocResF("ProbDaysExpired", Math.Abs(days));
            if (days == 0)
                return DocRes("ProbDaysToday") ?? "expires today";
            return DocResF("ProbDaysLeft", days);
        }

        public ProblemsViewModel(
            NavigationService? navigationService = null,
            EmployeeService? employeeService = null,
            CompanyService? companyService = null,
            EmployeeDetailsViewModelFactory? employeeDetailsViewModelFactory = null,
            ActivityLogService? activityLogService = null,
            DocumentLocalizationService? documentLocalizationService = null,
            AppSettingsService? appSettingsService = null)
        {
            _appSettingsService = appSettingsService ?? throw new InvalidOperationException("AppSettingsService is not initialized.");
            _viewMode = _appSettingsService.Settings.ProblemsViewMode == "Two" ? "Two" : "One";
            _navigationService = navigationService ?? throw new InvalidOperationException("NavigationService is not initialized.");
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _companyService = companyService ?? throw new InvalidOperationException("CompanyService is not initialized.");
            _employeeDetailsViewModelFactory = employeeDetailsViewModelFactory ?? throw new InvalidOperationException("EmployeeDetailsViewModelFactory is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _documentLocalizationService = documentLocalizationService ?? throw new InvalidOperationException("DocumentLocalizationService is not initialized.");
            _onProbDetailsClose = () => IsEmployeeDetailsOpen = false;
            _onProbDetailsChanged = _ => LoadProblems();

            GoBackCommand = new RelayCommand(o => _navigationService.NavigateTo<MainViewModel>());
            OpenEmployeeCommand = new RelayCommand(o =>
            {
                if (o is EmployeeProblemGroup group)
                {
                    if (EmployeeDetailsVm != null)
                    {
                        EmployeeDetailsVm.RequestClose -= _onProbDetailsClose;
                        EmployeeDetailsVm.DataChanged -= _onProbDetailsChanged;
                        EmployeeDetailsVm.Cleanup();
                    }
                    EmployeeDetailsVm = _employeeDetailsViewModelFactory.Create(group.FirmName, group.EmployeeFolder, employeeId: group.UniqueId);
                    EmployeeDetailsVm.RequestClose += _onProbDetailsClose;
                    EmployeeDetailsVm.DataChanged += _onProbDetailsChanged;
                    IsEmployeeDetailsOpen = true;
                }
            });

            FilterExpiredCommand = new RelayCommand(o => ToggleFilter("Expired"));
            FilterWarningCommand = new RelayCommand(o => ToggleFilter("Warning"));
            FilterIgnoredCommand = new RelayCommand(o => ToggleFilter("Ignored"));
            OpenDocumentCommand = new RelayCommand(o =>
            {
                if (o is DocumentExpiryInfo info)
                    OpenDocument(info);
            });
            ShowMainTabCommand = new RelayCommand(o => IsSignedTab = false);
            ShowSignedTabCommand = new RelayCommand(o => IsSignedTab = true);
            SetOneColumnCommand = new RelayCommand(o => SetViewMode("One"));
            SetTwoColumnsCommand = new RelayCommand(o => SetViewMode("Two"));
            ClearFiltersCommand = new RelayCommand(o =>
            {
                _searchQuery = "";
                OnPropertyChanged(nameof(SearchQuery));
                _selectedFirm = _allFirmsLabel;
                OnPropertyChanged(nameof(SelectedFirm));
                OnPropertyChanged(nameof(HasActiveFilters));
                ActiveFilter = "All";
                ApplyFilter();
            });

            IgnoreProblemCommand = new RelayCommand(o =>
            {
                if (o is DocumentExpiryInfo info)
                    ShowIgnoreMenu(info);
            });

            CloseCustomDocumentValidityCommand = new RelayCommand(o =>
            {
                if (o is DocumentExpiryInfo info)
                    CloseCustomDocumentValidity(info);
            });

            RestoreProblemCommand = new RelayCommand(o =>
            {
                if (o is DocumentExpiryInfo info)
                {
                    _employeeService.ClearIgnoredDocument(info.EmployeeFolder, info.DocumentType);
                    LoadProblems();
                }
            });

            ExportToPdfCommand = new RelayCommand(o => ExportToPdf());

            LoadProblems();
        }

        private void ShowIgnoreMenu(DocumentExpiryInfo info)
        {
            var snoozeOptions = new[] { 7, 14, 30, 60, 90 };

            var contextMenu = new System.Windows.Controls.ContextMenu();
            foreach (var days in snoozeOptions)
            {
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = ResF("ProbIgnoreForDays", days),
                    Tag = days
                };
                item.Click += (s, e) =>
                {
                    var d = (int)((System.Windows.Controls.MenuItem)s!).Tag;
                    var untilDate = DateTime.Now.AddDays(d).ToString("yyyy-MM-dd");
                    _employeeService.SetIgnoredDocument(info.EmployeeFolder, info.DocumentType, untilDate);
                    LoadProblems();
                };
                contextMenu.Items.Add(item);
            }

            if (System.Windows.Input.Mouse.DirectlyOver is System.Windows.UIElement target)
                contextMenu.PlacementTarget = target;

            contextMenu.IsOpen = true;
        }

        /// <summary>Opens the file itself, the same one as the employee card does.</summary>
        private void OpenDocument(DocumentExpiryInfo info)
        {
            try
            {
                // Read again: the file may have been replaced since the list was made.
                var path = FileOf(info, _employeeService.LoadEmployeeData(info.EmployeeFolder));
                if (path.Length == 0 || !File.Exists(path))
                {
                    LoggingService.LogWarning("ProblemsViewModel.OpenDocument", $"File not found for {info.EmployeeFolder}: {info.DocumentType}");
                    ToastService.Instance.Warning(ResF("MsgDocumentFileNotFoundFmt", info.DocumentTypeDisplay));
                    return;
                }

                ServerExplorer.OpenFile(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ProblemsViewModel.OpenDocument", ex);
                ToastService.Instance.Warning(ResF("MsgOpenDocumentFailedFmt", ex.Message));
            }
        }

        internal static string FileOf(DocumentExpiryInfo info, EmployeeData? data)
        {
            if (data == null)
                return string.Empty;

            if (info.IsSigned)
            {
                var doc = EmployeeService.FindCustomDocument(data.CustomDocuments ?? new List<CustomSignedDocument>(),
                    info.CustomDocumentId, info.DocumentType, info.ExpiryDateStr, info.CustomDocumentFileName);
                return string.IsNullOrWhiteSpace(doc?.FileName)
                    ? string.Empty
                    : Path.Combine(info.EmployeeFolder, "CustomDocs", doc.FileName);
            }

            var files = data.Files ?? new EmployeeFiles();
            var name = info.DocumentType switch
            {
                DocKeyPassport => files.Passport,
                DocKeyVisa => info.IsPassportPage2 || string.IsNullOrWhiteSpace(files.Visa) ? files.PassportPage2 : files.Visa,
                DocKeyInsurance => files.Insurance,
                DocKeyWorkPermit => files.WorkPermit,
                _ => string.Empty
            };
            return string.IsNullOrWhiteSpace(name) ? string.Empty : Path.Combine(info.EmployeeFolder, name);
        }

        private void CloseCustomDocumentValidity(DocumentExpiryInfo info)
        {
            if (!info.IsCustomDocument)
                return;

            if (!PolicyService.EnsureWriteAllowed("Завершити дійсність документа"))
                return;

            var closed = _employeeService.SetCustomDocumentValidityClosed(
                info.EmployeeFolder,
                info.CustomDocumentId,
                info.DocumentType,
                info.ExpiryDateStr,
                info.CustomDocumentFileName,
                isClosed: true);

            if (!closed)
            {
                LoggingService.LogWarning("ProblemsViewModel.CloseCustomDocumentValidity",
                    $"Custom document not found for {info.EmployeeFolder}: {info.DocumentType} / {info.ExpiryDateStr}");
                return;
            }

            var desc = string.IsNullOrWhiteSpace(info.ExpiryDateStr)
                ? info.DocumentType
                : $"{info.DocumentType} ({info.ExpiryDateStr})";
            _activityLogService.Log("CustomDocValidityClosed", "Document", info.FirmName, info.EmployeeName,
                desc, employeeFolder: info.EmployeeFolder);

            LoadProblems();
        }

        private void LoadProblems()
        {
            var debounceCts = new CancellationTokenSource();
            var previousDebounce = Interlocked.Exchange(ref _loadProblemsDebounceCts, debounceCts);
            previousDebounce?.Cancel();
            _ = DebounceLoadProblemsAsync(debounceCts);
        }

        private async Task DebounceLoadProblemsAsync(CancellationTokenSource debounceCts)
        {
            var token = debounceCts.Token;
            try
            {
                await Task.Delay(LoadProblemsDebounceMs, token);
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _loadProblemsDebounceCts, null, debounceCts), debounceCts))
                    return;

                var loadCts = new CancellationTokenSource();
                var previousLoad = Interlocked.Exchange(ref _loadProblemsCts, loadCts);
                previousLoad?.Cancel();

                var version = Interlocked.Increment(ref _loadProblemsVersion);
                await LoadProblemsAsync(version, loadCts);
            }
            catch (OperationCanceledException)
            {
                // A newer debounce request superseded this one.
            }
            finally
            {
                if (ReferenceEquals(_loadProblemsDebounceCts, debounceCts))
                    _loadProblemsDebounceCts = null;

                debounceCts.Dispose();
            }
        }

        private async Task LoadProblemsAsync(int version, CancellationTokenSource loadCts)
        {
            var token = loadCts.Token;
            try
            {
                var cs = _companyService;
                var allCompanies = cs.Companies;
                if (token.IsCancellationRequested) return;

                var visibleCompanies = allCompanies.Where(c => cs!.IsCompanyVisible(c)).ToList();
                var snapshot = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var activeProblems = new List<DocumentExpiryInfo>();
                    var ignoredProblems = new List<DocumentExpiryInfo>();

                    foreach (var company in visibleCompanies)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var employees = _employeeService.GetEmployeesForFirm(company.Name);
                            foreach (var emp in employees)
                            {
                                token.ThrowIfCancellationRequested();

                                EmployeeExpiryDocuments? employeeData = null;
                                try
                                {
                                    employeeData = _employeeService.LoadEmployeeExpiryDocuments(emp.EmployeeFolder);
                                }
                                catch (Exception ex)
                                {
                                    LoggingService.LogError("ProblemsViewModel.LoadProblems.EmployeeData", ex);
                                }

                                var ignoredDocuments = employeeData?.IgnoredDocuments;
                                var needsPassport = IsProblematic(emp.PassportExpiry);
                                var needsVisa = emp.WatchesVisaExpiry && IsProblematic(emp.VisaExpiry);
                                var needsInsurance = IsProblematic(emp.InsuranceExpiry);
                                var needsWorkPermit = emp.EmployeeType == "work_permit" && IsProblematic(emp.WorkPermitExpiry);

                                if (needsPassport)
                                    CollectProblem(activeProblems, ignoredProblems, emp, DocKeyPassport, emp.PassportExpiry, ignoredDocuments);
                                if (needsVisa)
                                    CollectProblem(activeProblems, ignoredProblems, emp, DocKeyVisa, emp.VisaExpiry, ignoredDocuments);
                                if (needsInsurance)
                                    CollectProblem(activeProblems, ignoredProblems, emp, DocKeyInsurance, emp.InsuranceExpiry, ignoredDocuments);
                                if (needsWorkPermit)
                                    CollectProblem(activeProblems, ignoredProblems, emp, DocKeyWorkPermit, emp.WorkPermitExpiry, ignoredDocuments);

                                if (employeeData?.CustomDocuments != null)
                                {
                                    foreach (var cd in employeeData.CustomDocuments)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        if (cd.IsHidden || cd.IsFinished || string.IsNullOrWhiteSpace(cd.ExpiryDate))
                                            continue;

                                        CollectProblem(activeProblems, ignoredProblems, emp, cd.Name, cd.ExpiryDate, ignoredDocuments,
                                            customDocumentId: cd.Id, customDocumentFileName: cd.FileName);
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LoggingService.LogError("ProblemsViewModel.LoadProblems", ex);
                        }
                    }

                    var groups = GroupByEmployee(activeProblems)
                        .OrderBy(g => g.Issues.Min(i => i.DaysRemaining))
                        .ToList();
                    var ignoredGroups = GroupByEmployee(ignoredProblems)
                        .OrderBy(g => g.EmployeeName, StringComparer.CurrentCulture)
                        .ToList();

                    return new ProblemsSnapshot
                    {
                        Groups = groups,
                        IgnoredGroups = ignoredGroups,
                        IgnoredProblems = ignoredProblems.OrderBy(p => p.EmployeeName).ToList(),
                        ActiveProblemCount = activeProblems.Count,
                        GroupCount = groups.Count
                    };
                }, token);

                if (token.IsCancellationRequested || version != Volatile.Read(ref _loadProblemsVersion))
                    return;

                _allGroups = snapshot.Groups;
                _ignoredGroups = snapshot.IgnoredGroups;
                _ignoredProblems = snapshot.IgnoredProblems;
                RebuildFirmOptions();
                TotalProblems = snapshot.ActiveProblemCount;
                TotalPeople = snapshot.GroupCount;
                CountTab();
                var firmsWithProblems = _allGroups.Select(g => g.FirmName).Distinct(StringComparer.Ordinal).Count();
                Subtitle = ResF("ProbSubtitle", TotalProblems, TotalPeople, firmsWithProblems, DateTime.Now.ToString("HH:mm"));
                ApplyFilter();
            }
            catch (OperationCanceledException)
            {
                // A newer problems refresh superseded this one.
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ProblemsViewModel.LoadProblems", ex);
            }
            finally
            {
                if (ReferenceEquals(_loadProblemsCts, loadCts))
                    _loadProblemsCts = null;

                loadCts.Dispose();
            }
        }

        /// <summary>The numbers on the filter buttons belong to the open tab.</summary>
        private void CountTab()
        {
            var issues = _allGroups.SelectMany(g => g.Issues).Where(i => i.IsSigned == _isSignedTab).ToList();
            var expired = issues.Where(IsExpired).ToList();
            var warning = issues.Where(i => i.Severity == "Warning").ToList();

            ExpiredCount = expired.Count;
            ExpiredPeople = expired.Select(i => i.EmployeeFolder).Distinct(StringComparer.Ordinal).Count();
            WarningCount = warning.Count;
            WarningPeople = warning.Select(i => i.EmployeeFolder).Distinct(StringComparer.Ordinal).Count();
            IgnoredCount = _ignoredProblems.Count(i => i.IsSigned == _isSignedTab);
        }

        private static bool IsExpired(DocumentExpiryInfo issue) => issue.Severity == "Expired" || issue.Severity == "Critical";

        private static IEnumerable<EmployeeProblemGroup> GroupByEmployee(IEnumerable<DocumentExpiryInfo> problems) =>
            problems
                .GroupBy(p => p.EmployeeFolder)
                .Select(g =>
                {
                    var first = g.First();
                    return new EmployeeProblemGroup
                    {
                        UniqueId = first.UniqueId,
                        EmployeeName = first.EmployeeName,
                        EmployeeFolder = first.EmployeeFolder,
                        FirmName = first.FirmName,
                        Issues = new ObservableCollection<DocumentExpiryInfo>(
                            g.OrderBy(x => x.DaysRemaining))
                    };
                });

        private void RebuildFirmOptions()
        {
            _allFirmsLabel = Res("ProbAllFirms") ?? "All companies";

            var firms = _allGroups
                .Concat(_ignoredGroups)
                .Select(g => g.FirmName)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(f => f, StringComparer.CurrentCulture)
                .ToList();

            var options = new ObservableCollection<string> { _allFirmsLabel };
            foreach (var f in firms)
                options.Add(f);
            FirmOptions = options;

            if (string.IsNullOrEmpty(_selectedFirm) || !options.Contains(_selectedFirm))
            {
                _selectedFirm = _allFirmsLabel;
                OnPropertyChanged(nameof(SelectedFirm));
                OnPropertyChanged(nameof(HasActiveFilters));
            }
        }

        private void ApplyFilter()
        {
            var showIgnored = _activeFilter == "Ignored";
            var mine = FilteredGroups(_isSignedTab);
            var other = FilteredGroups(!_isSignedTab);

            SyncProblemGroups(mine);

            // The numbers on the tabs follow the search, so it shows in which tab the person is.
            var mineCount = mine.Sum(t => t.Issues.Count);
            var otherCount = other.Sum(t => t.Issues.Count);
            MainTabCount = _isSignedTab ? otherCount : mineCount;
            SignedTabCount = _isSignedTab ? mineCount : otherCount;

            HasProblems = mine.Count > 0;
            IsAllClear = !showIgnored && ExpiredCount + WarningCount == 0;
            AllClearTitle = Res(_allGroups.Count == 0 ? "ProbAllOk" : "ProbTabOk") ?? "";
            IsIgnoredEmpty = showIgnored && IgnoredCount == 0;
            IsFilteredEmpty = mine.Count == 0 && !IsAllClear && !IsIgnoredEmpty;
        }

        /// <summary>
        /// Works out what should be shown without building any group objects: the tab and the
        /// severity filters only narrow each employee's issue list, so a source group plus the
        /// issues that survive is all the sync below needs. Without a tab it gives both.
        /// </summary>
        private List<(EmployeeProblemGroup Source, List<DocumentExpiryInfo> Issues)> FilteredGroups(bool? signed) =>
            FilterGroups(_activeFilter == "Ignored" ? _ignoredGroups : _allGroups, signed, _activeFilter,
                _selectedFirm == _allFirmsLabel ? string.Empty : _selectedFirm, _searchQuery);

        internal static List<(EmployeeProblemGroup Source, List<DocumentExpiryInfo> Issues)> FilterGroups(
            IEnumerable<EmployeeProblemGroup> groups, bool? signed, string filter, string? firm, string? search)
        {
            var query = (search ?? string.Empty).Trim();
            var hasQuery = query.Length > 0;
            var firmActive = !string.IsNullOrEmpty(firm);
            var targets = new List<(EmployeeProblemGroup Source, List<DocumentExpiryInfo> Issues)>();

            foreach (var g in groups)
            {
                if (firmActive && !string.Equals(g.FirmName, firm, StringComparison.Ordinal))
                    continue;

                var issues = g.Issues.Where(i => signed == null || i.IsSigned == signed).ToList();

                if (hasQuery
                    && !(g.EmployeeName?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    && !(g.FirmName?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    && !issues.Any(i => i.DocumentTypeDisplay?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                if (filter == "Expired")
                    issues = issues.Where(IsExpired).ToList();
                else if (filter == "Warning")
                    issues = issues.Where(i => i.Severity == "Warning").ToList();

                if (issues.Count > 0)
                    targets.Add((g, issues));
            }

            // The groups come ordered by their most urgent document; within one tab that may be another one.
            return filter == "Ignored" || signed == null
                ? targets
                : targets.OrderBy(t => t.Source.Issues.Where(i => i.IsSigned == signed).Min(i => i.DaysRemaining)).ToList();
        }

        /// <summary>
        /// Brings ProblemGroups to match the target list by editing it in place. Handing the view a
        /// brand new collection would drop every container and send the list back to the top, which
        /// is what used to happen on each keystroke; here a card that did not change is left alone.
        /// Identity is EmployeeFolder because the groups are built by grouping on it, so it is unique
        /// by construction - UniqueId can repeat when it is missing from the source data.
        /// </summary>
        private void SyncProblemGroups(List<(EmployeeProblemGroup Source, List<DocumentExpiryInfo> Issues)> targets)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var (source, issues) = targets[i];

                int existing = -1;
                for (int j = i; j < _problemGroups.Count; j++)
                {
                    if (string.Equals(_problemGroups[j].EmployeeFolder, source.EmployeeFolder, StringComparison.Ordinal))
                    {
                        existing = j;
                        break;
                    }
                }

                if (existing < 0)
                {
                    _problemGroups.Insert(i, new EmployeeProblemGroup
                    {
                        UniqueId = source.UniqueId,
                        EmployeeName = source.EmployeeName,
                        EmployeeFolder = source.EmployeeFolder,
                        FirmName = source.FirmName,
                        Issues = new ObservableCollection<DocumentExpiryInfo>(issues)
                    });
                    continue;
                }

                if (existing != i)
                    _problemGroups.Move(existing, i);

                UpdateDisplayGroup(_problemGroups[i], source, issues);
            }

            // Anything left past the end of the target list no longer passes the filter.
            while (_problemGroups.Count > targets.Count)
                _problemGroups.RemoveAt(_problemGroups.Count - 1);
        }

        private static void UpdateDisplayGroup(EmployeeProblemGroup display, EmployeeProblemGroup source,
            List<DocumentExpiryInfo> issues)
        {
            display.UniqueId = source.UniqueId;
            display.EmployeeName = source.EmployeeName;
            display.FirmName = source.FirmName;

            if (SameIssues(display.Issues, issues)) return;

            display.Issues.Clear();
            foreach (var issue in issues)
                display.Issues.Add(issue);

            // IssueCount and WorstSeverity are computed, so the collection's own notification
            // is not enough for them.
            display.Refresh();
        }

        private static bool SameIssues(IList<DocumentExpiryInfo> current, List<DocumentExpiryInfo> next)
        {
            if (current.Count != next.Count) return false;

            for (int i = 0; i < next.Count; i++)
            {
                if (!ReferenceEquals(current[i], next[i])) return false;
            }

            return true;
        }

        private static bool CollectProblem(List<DocumentExpiryInfo> activeList, List<DocumentExpiryInfo> ignoredList,
            EmployeeSummary emp, string docType, string expiryDate, IReadOnlyDictionary<string, string>? ignoredDocuments,
            string? customDocumentId = null, string? customDocumentFileName = null)
        {
            if (string.IsNullOrWhiteSpace(expiryDate)) return false;

            var severity = DateParsingHelper.GetSeverity(expiryDate);
            if (severity == "Ok" || severity == "Unknown") return false;

            var days = DateParsingHelper.GetDaysRemaining(expiryDate);
            var isPassportPage2 = docType == DocKeyVisa && emp.IsVisaExpiryOfPassportPage2;
            var info = new DocumentExpiryInfo
            {
                UniqueId = emp.UniqueId,
                EmployeeName = emp.FullName,
                EmployeeFolder = emp.EmployeeFolder,
                FirmName = emp.FirmName,
                DocumentType = docType,
                DocumentTypeDisplay = isPassportPage2 ? LocalizePassportPage2() : LocalizeDocType(docType),
                IsPassportPage2 = isPassportPage2,
                ExpiryDateStr = expiryDate,
                ExpiryDate = DateParsingHelper.TryParseDate(expiryDate) ?? DateTime.MinValue,
                DaysRemaining = days,
                Severity = severity,
                CustomDocumentId = customDocumentId ?? string.Empty,
                CustomDocumentFileName = customDocumentFileName ?? string.Empty,
                IsSigned = customDocumentId != null || customDocumentFileName != null,
                IsCustomDocument = !string.IsNullOrWhiteSpace(customDocumentId) || !string.IsNullOrWhiteSpace(customDocumentFileName)
            };

            if (TryGetIgnoredUntil(ignoredDocuments, docType, out var untilStr))
            {
                info.IgnoredUntil = untilStr;
                ignoredList.Add(info);
            }
            else
            {
                activeList.Add(info);
            }

            return true;
        }

        /// <summary>
        /// Static helper to count problems across ALL companies (used by MainViewModel for badge).
        /// </summary>
        public static int CountAllProblems(CompanyService companyService, EmployeeService employeeService)
        {
            try
            {
                var cs2 = companyService;
                var companies = cs2.Companies;
                var empService = employeeService;

                var visibleCompanies = companies.Where(c => cs2!.IsCompanyVisible(c)).ToList();
                int count = 0;
                foreach (var company in visibleCompanies)
                {
                    try
                    {
                        var employees = empService.GetEmployeesForFirm(company.Name);
                        foreach (var emp in employees)
                        {
                            var needsPassport = IsProblematic(emp.PassportExpiry);
                            var needsVisa = emp.WatchesVisaExpiry && IsProblematic(emp.VisaExpiry);
                            var needsInsurance = IsProblematic(emp.InsuranceExpiry);
                            var needsWorkPermit = emp.EmployeeType == "work_permit" && IsProblematic(emp.WorkPermitExpiry);
                            if (!needsPassport && !needsVisa && !needsInsurance && !needsWorkPermit)
                                continue;

                            var ignoredDocuments = empService.LoadEmployeeExpiryDocuments(emp.EmployeeFolder)?.IgnoredDocuments;
                            if (needsPassport && !TryGetIgnoredUntil(ignoredDocuments, DocKeyPassport, out _)) count++;
                            if (needsVisa && !TryGetIgnoredUntil(ignoredDocuments, DocKeyVisa, out _)) count++;
                            if (needsInsurance && !TryGetIgnoredUntil(ignoredDocuments, DocKeyInsurance, out _)) count++;
                            if (needsWorkPermit && !TryGetIgnoredUntil(ignoredDocuments, DocKeyWorkPermit, out _)) count++;
                        }
                    }
                    catch (Exception ex) { LoggingService.LogError("ProblemsViewModel.CountAllProblems", ex); }
                }
                return count;
            }
            catch (Exception ex) { LoggingService.LogError("ProblemsViewModel.CountAllProblems", ex); return 0; }
        }

        public static int CountProblemsForCompany(EmployerCompany? company, EmployeeService employeeService)
        {
            if (company == null) return 0;

            try
            {
                var employees = employeeService.GetEmployeesForFirm(company.Name);
                var count = 0;

                foreach (var emp in employees)
                {
                    var needsPassport = IsProblematic(emp.PassportExpiry);
                    var needsVisa = emp.WatchesVisaExpiry && IsProblematic(emp.VisaExpiry);
                    var needsInsurance = IsProblematic(emp.InsuranceExpiry);
                    var needsWorkPermit = emp.EmployeeType == "work_permit" && IsProblematic(emp.WorkPermitExpiry);
                    if (!needsPassport && !needsVisa && !needsInsurance && !needsWorkPermit)
                        continue;

                    var ignoredDocuments = employeeService.LoadEmployeeExpiryDocuments(emp.EmployeeFolder)?.IgnoredDocuments;
                    if (needsPassport && !TryGetIgnoredUntil(ignoredDocuments, DocKeyPassport, out _)) count++;
                    if (needsVisa && !TryGetIgnoredUntil(ignoredDocuments, DocKeyVisa, out _)) count++;
                    if (needsInsurance && !TryGetIgnoredUntil(ignoredDocuments, DocKeyInsurance, out _)) count++;
                    if (needsWorkPermit && !TryGetIgnoredUntil(ignoredDocuments, DocKeyWorkPermit, out _)) count++;
                }

                return count;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ProblemsViewModel.CountProblemsForCompany", ex);
                return 0;
            }
        }

        private static bool IsProblematic(string dateStr)
        {
            var s = DateParsingHelper.GetSeverity(dateStr);
            return s == "Expired" || s == "Critical" || s == "Warning";
        }

        private static bool TryGetIgnoredUntil(IReadOnlyDictionary<string, string>? ignoredDocuments, string docType, out string untilStr)
        {
            untilStr = string.Empty;
            if (ignoredDocuments == null || !ignoredDocuments.TryGetValue(docType, out var candidate) || string.IsNullOrWhiteSpace(candidate))
                return false;

            if (!EmployeeService.IsIgnoredUntilActive(candidate))
                return false;

            untilStr = candidate;
            return true;
        }

        public void Cleanup()
        {
            if (EmployeeDetailsVm != null)
            {
                EmployeeDetailsVm.RequestClose -= _onProbDetailsClose;
                EmployeeDetailsVm.DataChanged -= _onProbDetailsChanged;
                EmployeeDetailsVm.Cleanup();
                EmployeeDetailsVm = null;
            }

            var debounceCts = Interlocked.Exchange(ref _loadProblemsDebounceCts, null);
            debounceCts?.Cancel();

            var loadCts = Interlocked.Exchange(ref _loadProblemsCts, null);
            loadCts?.Cancel();
        }

        private sealed class ProblemsSnapshot
        {
            public List<EmployeeProblemGroup> Groups { get; init; } = new();
            public List<EmployeeProblemGroup> IgnoredGroups { get; init; } = new();
            public List<DocumentExpiryInfo> IgnoredProblems { get; init; } = new();
            public int ActiveProblemCount { get; init; }
            public int GroupCount { get; init; }
        }

        private bool EnsureExportPathReady(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            try
            {
                var fullPath = Path.GetFullPath(filePath);
                if (Directory.Exists(fullPath))
                    throw new IOException("Selected path is a directory.");

                var outputDirectory = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(outputDirectory))
                    throw new DirectoryNotFoundException("Export folder not found.");

                if (!Directory.Exists(outputDirectory))
                    Directory.CreateDirectory(outputDirectory);

                return true;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ProblemsViewModel.EnsureExportPathReady", ex.Message);
                AppMessageBox.Show(ResF("ProbPdfExportError", ex.Message), Res("ProbPdfError") ?? "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private void ExportToPdf()
        {
            try
            {
                var exportFilterLabel = ActiveFilter switch
                {
                    "Expired" => DocRes("ProbPdfExpired") ?? "Expired",
                    "Warning" => DocRes("ProbPdfWarning") ?? "Warning",
                    "Ignored" => DocRes("ProbPdfIgnored") ?? "Ignored",
                    _ => DocRes("ProbPdfTotal") ?? "Total"
                };

                var exportTitle = ActiveFilter == "All"
                    ? DocRes("ProbPdfTitle") ?? "Problems — report"
                    : $"{DocRes("ProbPdfTitle") ?? "Problems — report"} - {exportFilterLabel}";

                // In the ignored view the cards on screen are the ignored documents themselves,
                // so they go to the ignored section and the active list stays empty.
                // The report holds both tabs, one block per person.
                var showIgnored = ActiveFilter == "Ignored";
                var shown = FilteredGroups(signed: null);
                var exportGroups = showIgnored ? new List<EmployeeProblemGroup>() : shown.Select(t => new EmployeeProblemGroup
                {
                    UniqueId = t.Source.UniqueId,
                    EmployeeName = t.Source.EmployeeName,
                    EmployeeFolder = t.Source.EmployeeFolder,
                    FirmName = t.Source.FirmName,
                    Issues = new ObservableCollection<DocumentExpiryInfo>(t.Issues)
                }).ToList();
                var exportIgnored = ActiveFilter switch
                {
                    "Expired" => _ignoredProblems.Where(IsExpired).ToList(),
                    "Warning" => _ignoredProblems.Where(i => i.Severity == "Warning").ToList(),
                    "Ignored" => shown.SelectMany(t => t.Issues).ToList(),
                    _ => _ignoredProblems.ToList()
                };

                var exportTotalPeople = exportGroups.Count;
                var exportTotalProblems = exportGroups.Sum(g => g.Issues.Count);
                var exportExpiredCount = exportGroups.Sum(g => g.Issues.Count(IsExpired));
                var exportExpiredPeople = exportGroups.Count(g => g.Issues.Any(IsExpired));
                var exportWarningCount = exportGroups.Sum(g => g.Issues.Count(i => i.Severity == "Warning"));
                var exportWarningPeople = exportGroups.Count(g => g.Issues.Any(i => i.Severity == "Warning"));
                var exportIgnoredCount = exportIgnored.Count;

                var dialog = new SaveFileDialog
                {
                    Filter = "PDF (*.pdf)|*.pdf",
                    FileName = $"{exportTitle}_{DateTime.Now:yyyy-MM-dd}.pdf",
                    Title = Res("ProbPdfSaveTitle") ?? "Save problems report"
                };

                if (dialog.ShowDialog() != true) return;
                if (!EnsureExportPathReady(dialog.FileName)) return;

                var doc = new PdfDocument();
                doc.Info.Title = exportTitle;

                var page = doc.AddPage();
                page.Width = XUnit.FromMillimeter(210);
                page.Height = XUnit.FromMillimeter(297);
                var gfx = XGraphics.FromPdfPage(page);

                var fontTitle = new XFont("Arial", 18, XFontStyleEx.Bold);
                var fontSubtitle = new XFont("Arial", 11);
                var fontEmployeeName = new XFont("Arial", 13, XFontStyleEx.Bold);
                var fontFirm = new XFont("Arial", 10);
                var fontIssue = new XFont("Arial", 10);
                var fontIssueBold = new XFont("Arial", 10, XFontStyleEx.Bold);
                var fontBadge = new XFont("Arial", 9, XFontStyleEx.Bold);

                var topLeftFormat = new XStringFormat
                {
                    Alignment = XStringAlignment.Near,
                    LineAlignment = XLineAlignment.Near
                };

                double marginLeft = 40;
                double marginRight = 40;
                double pageWidth = page.Width.Point;
                double pageHeight = page.Height.Point;
                double contentWidth = pageWidth - marginLeft - marginRight;
                double y = 40;

                var brushBlack = XBrushes.Black;
                var brushGray = new XSolidBrush(XColor.FromArgb(128, 128, 128));
                var brushRed = new XSolidBrush(XColor.FromArgb(198, 40, 40));
                var brushOrange = new XSolidBrush(XColor.FromArgb(239, 108, 0));
                var brushRedBg = new XSolidBrush(XColor.FromArgb(255, 235, 238));
                var brushOrangeBg = new XSolidBrush(XColor.FromArgb(255, 243, 224));
                var penBorder = new XPen(XColor.FromArgb(200, 200, 200), 0.5);

                // --- Title ---
                gfx.DrawString(exportTitle, fontTitle, brushBlack,
                    new XPoint(marginLeft, y), topLeftFormat);
                y += 26;

                gfx.DrawString(DocResF("ProbPdfDate", DateTime.Now.ToString("dd.MM.yyyy")), fontSubtitle, brushGray,
                    new XPoint(marginLeft, y), topLeftFormat);
                y += 20;

                // --- Stats bar ---
                var fontStat = new XFont("Arial", 11, XFontStyleEx.Bold);
                var fontStatLabel = new XFont("Arial", 9);
                double statBoxH = 38;
                double statBoxW = contentWidth / 4 - 4;
                double statY = y;
                var statPenBorder = new XPen(XColor.FromArgb(180, 180, 180), 0.8);

                var statItems = new[]
                {
                    (Label: DocRes("ProbPdfExpired") ?? "Expired", Value: $"{exportExpiredPeople} / {exportExpiredCount}", Bg: XColor.FromArgb(255, 235, 238), Fg: XColor.FromArgb(198, 40, 40)),
                    (Label: DocRes("ProbPdfWarning") ?? "Warning", Value: $"{exportWarningPeople} / {exportWarningCount}", Bg: XColor.FromArgb(255, 243, 224), Fg: XColor.FromArgb(239, 108, 0)),
                    (Label: DocRes("ProbPdfTotal") ?? "Total", Value: $"{exportTotalPeople} / {exportTotalProblems}", Bg: XColor.FromArgb(240, 240, 240), Fg: XColor.FromArgb(50, 50, 50)),
                    (Label: DocRes("ProbPdfIgnored") ?? "Ignored", Value: $"{exportIgnoredCount}", Bg: XColor.FromArgb(232, 245, 253), Fg: XColor.FromArgb(30, 90, 150)),
                };

                for (int si = 0; si < statItems.Length; si++)
                {
                    double sx = marginLeft + si * (statBoxW + 5);
                    var rect = new XRect(sx, statY, statBoxW, statBoxH);
                    gfx.DrawRoundedRectangle(statPenBorder, new XSolidBrush(statItems[si].Bg), rect, new XSize(4, 4));
                    var valBrush = new XSolidBrush(statItems[si].Fg);
                    gfx.DrawString(statItems[si].Value, fontStat, valBrush, new XPoint(sx + 8, statY + 10), topLeftFormat);
                    gfx.DrawString(statItems[si].Label, fontStatLabel, valBrush, new XPoint(sx + 8, statY + 24), topLeftFormat);
                }

                y = statY + statBoxH + 12;

                // --- Employee groups ---
                foreach (var group in exportGroups)
                {
                    double blockHeight = 24 + group.Issues.Count * 20 + 14;
                    if (y + blockHeight > pageHeight - 40)
                    {
                        page = doc.AddPage();
                        page.Width = XUnit.FromMillimeter(210);
                        page.Height = XUnit.FromMillimeter(297);
                        gfx = XGraphics.FromPdfPage(page);
                        y = 40;
                    }

                    // Employee name
                    gfx.DrawString(group.EmployeeName, fontEmployeeName, brushBlack,
                        new XPoint(marginLeft, y), topLeftFormat);
                    y += 17;

                    // Firm name
                    gfx.DrawString(group.FirmName, fontFirm, brushGray,
                        new XPoint(marginLeft + 12, y), topLeftFormat);
                    y += 16;

                    // Issues
                    foreach (var issue in group.Issues)
                    {
                        if (y > pageHeight - 40)
                        {
                            page = doc.AddPage();
                            page.Width = XUnit.FromMillimeter(210);
                            page.Height = XUnit.FromMillimeter(297);
                            gfx = XGraphics.FromPdfPage(page);
                            y = 40;
                        }

                        var isExpired = issue.Severity == "Expired" || issue.Severity == "Critical";
                        var severityBrush = isExpired ? brushRed : brushOrange;
                        var bgBrush = isExpired ? brushRedBg : brushOrangeBg;

                        // Background stripe
                        gfx.DrawRectangle(bgBrush, marginLeft + 8, y - 1, contentWidth - 8, 16);

                        // Severity dot
                        var dotBrush = isExpired ? brushRed : brushOrange;
                        gfx.DrawEllipse(dotBrush, marginLeft + 14, y + 2, 6, 6);

                        // Document type
                        gfx.DrawString(DocLocalizeDocType(issue), fontIssueBold, brushBlack,
                            new XPoint(marginLeft + 26, y), topLeftFormat);

                        // Expiry date
                        gfx.DrawString(issue.ExpiryDateStr, fontIssue, brushGray,
                            new XPoint(marginLeft + 120, y), topLeftFormat);

                        // Status text
                        var statusText = DocDaysRemainingText(issue.DaysRemaining);
                        gfx.DrawString(statusText, fontBadge, severityBrush,
                            new XPoint(marginLeft + 220, y), topLeftFormat);

                        y += 18;
                    }

                    // Separator after group
                    y += 4;
                    gfx.DrawLine(penBorder, marginLeft, y, marginLeft + contentWidth, y);
                    y += 10;
                }

                // --- Ignored section ---
                if (exportIgnored.Count > 0)
                {
                    if (y + 40 > pageHeight - 40)
                    {
                        page = doc.AddPage();
                        page.Width = XUnit.FromMillimeter(210);
                        page.Height = XUnit.FromMillimeter(297);
                        gfx = XGraphics.FromPdfPage(page);
                        y = 40;
                    }

                    var brushIndigo = new XSolidBrush(XColor.FromArgb(57, 73, 171));

                    y += 6;
                    gfx.DrawString(DocResF("ProbPdfIgnoredSection", exportIgnored.Count), fontEmployeeName, brushIndigo,
                        new XPoint(marginLeft, y), topLeftFormat);
                    y += 20;

                    foreach (var ign in exportIgnored)
                    {
                        if (y > pageHeight - 40)
                        {
                            page = doc.AddPage();
                            page.Width = XUnit.FromMillimeter(210);
                            page.Height = XUnit.FromMillimeter(297);
                            gfx = XGraphics.FromPdfPage(page);
                            y = 40;
                        }

                        gfx.DrawString($"{ign.EmployeeName} — {DocLocalizeDocType(ign)}", fontIssue, brushBlack,
                            new XPoint(marginLeft + 12, y), topLeftFormat);
                        var untilPrefix = DocRes("ProbUntil") ?? "until ";
                        gfx.DrawString($"{untilPrefix}{ign.IgnoredUntil}", fontFirm, brushIndigo,
                            new XPoint(marginLeft + 300, y), topLeftFormat);
                        y += 16;
                    }
                }

                doc.Save(dialog.FileName);
                _activityLogService.Log("ExportPdf", "Export", "", "",
                    $"Експортовано звіт проблем → PDF",
                    details: BuildProblemsExportDetails(dialog.FileName, exportFilterLabel, exportTotalPeople, exportTotalProblems, exportIgnoredCount));
                DocumentGenerationService.OpenFile(dialog.FileName);
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(ResF("ProbPdfExportError", ex.Message), Res("ProbPdfError") ?? "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string BuildProblemsExportDetails(string outputPath, string filterLabel, int peopleCount, int problemCount, int ignoredCount)
        {
            return $"Фільтр: {filterLabel}; Людей: {peopleCount}; Проблем: {problemCount}; " +
                   $"Ігнорованих: {ignoredCount}; Файл: {Path.GetFileName(outputPath)}";
        }
    }
}
