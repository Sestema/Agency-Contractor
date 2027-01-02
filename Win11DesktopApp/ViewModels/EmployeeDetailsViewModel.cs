using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Win11DesktopApp.Converters;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;
using PdfSharp.Pdf;
using PdfSharp.Drawing;

namespace Win11DesktopApp.ViewModels
{
    public sealed class DocumentProfileOption
    {
        public string Key { get; init; } = string.Empty;
        public string DisplayName => EmployeeService.GetDocumentProfileDisplayName(Key);
        public string EmployeeType { get; init; } = "visa";
        public string EuDocumentType { get; init; } = "passport";
        public string VisaDocType { get; init; } = "visa_sticker";
        public bool RequiresInsurance { get; init; }
        public bool RequiresVisa { get; init; }
        public bool RequiresPassportPage2 { get; init; }
        public bool RequiresWorkPermit { get; init; }
    }

    public sealed class EmployeeBulkUpdateTarget
    {
        public string EmployeeFolder { get; init; } = string.Empty;
        public string UniqueId { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
    }

    public sealed class DocumentPackageCheckboxChange
    {
        public string DocumentName { get; init; } = string.Empty;
        public string FieldKey { get; init; } = string.Empty; // presence | scanned
        public bool OldValue { get; init; }
        public bool NewValue { get; init; }
    }

    public sealed class DocumentPackageItemViewModel : ViewModelBase
    {
        private readonly RequiredDocumentStatus _status;
        private readonly Action<DocumentPackageCheckboxChange>? _onChanged;
        private readonly Action<string, string, string>? _onNoteChanged;
        private bool _isEditing;
        private bool _originalIsPresent;
        private bool _originalIsScanned;
        private string _originalNote = string.Empty;

        public DocumentPackageItemViewModel(
            RequiredDocumentTemplate template,
            RequiredDocumentStatus status,
            Action<DocumentPackageCheckboxChange>? onChanged,
            bool isReadOnly,
            Action<string, string, string>? onNoteChanged = null)
        {
            Name = (template.Name ?? string.Empty).Trim();
            ShowPresence = template.TrackPresence;
            ShowScanned = template.TrackScanned;
            IsReadOnly = isReadOnly;
            _status = status;
            _onChanged = onChanged;
            _onNoteChanged = onNoteChanged;
        }

        public DocumentPackageItemViewModel(
            RequiredDocumentStatus status,
            bool isReadOnly)
        {
            Name = string.IsNullOrWhiteSpace(status.NameSnapshot)
                ? (Res("LabelDocumentPackageName") ?? "Document")
                : status.NameSnapshot.Trim();
            ShowPresence = status.TrackPresence;
            ShowScanned = status.TrackScanned;
            IsReadOnly = isReadOnly;
            _status = status;
            _onChanged = null;
            _onNoteChanged = null;
        }

        public string Name { get; }

        private string _overText = string.Empty;
        /// <summary>The signed document with this name is no longer valid and there is no new one.</summary>
        public string OverText
        {
            get => _overText;
            set => SetProperty(ref _overText, value);
        }

        public bool ShowPresence { get; }
        public bool ShowScanned { get; }
        public bool IsReadOnly { get; }
        public bool CanEdit => !IsReadOnly && IsEditing;
        public bool IsEditing
        {
            get => _isEditing;
            private set
            {
                if (SetProperty(ref _isEditing, value))
                {
                    OnPropertyChanged(nameof(CanEdit));
                    OnPropertyChanged(nameof(ShowNotePreview));
                }
            }
        }

        public bool IsPresent
        {
            get => _status.IsPresent;
            set
            {
                if (IsReadOnly || _status.IsPresent == value)
                    return;
                var oldValue = _status.IsPresent;
                _status.IsPresent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsComplete));
                OnPropertyChanged(nameof(StatusText));
                _onChanged?.Invoke(new DocumentPackageCheckboxChange
                {
                    DocumentName = Name,
                    FieldKey = "presence",
                    OldValue = oldValue,
                    NewValue = value
                });
            }
        }

        public bool IsScanned
        {
            get => _status.IsScanned;
            set
            {
                if (IsReadOnly || _status.IsScanned == value)
                    return;
                var oldValue = _status.IsScanned;
                _status.IsScanned = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsComplete));
                OnPropertyChanged(nameof(StatusText));
                _onChanged?.Invoke(new DocumentPackageCheckboxChange
                {
                    DocumentName = Name,
                    FieldKey = "scanned",
                    OldValue = oldValue,
                    NewValue = value
                });
            }
        }

        public string Note
        {
            get => _status.Note ?? string.Empty;
            set
            {
                // Keep raw text while typing so spaces are preserved.
                // Trim once on save via GetPendingNoteChange / CompleteEdit.
                var next = value ?? string.Empty;
                var previous = _status.Note ?? string.Empty;
                if (IsReadOnly || string.Equals(previous, next, StringComparison.Ordinal))
                    return;
                _status.Note = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasNote));
                OnPropertyChanged(nameof(ShowNotePreview));
                _onNoteChanged?.Invoke(Name, previous, next);
            }
        }

        public bool HasNote => !string.IsNullOrWhiteSpace(Note);
        public bool ShowNotePreview => HasNote && !IsEditing;

        public void BeginEdit()
        {
            if (IsReadOnly || IsEditing)
                return;

            _originalIsPresent = IsPresent;
            _originalIsScanned = IsScanned;
            _originalNote = Note;
            IsEditing = true;
        }

        public IReadOnlyList<DocumentPackageCheckboxChange> GetPendingCheckboxChanges()
        {
            var changes = new List<DocumentPackageCheckboxChange>();
            if (ShowPresence && _originalIsPresent != IsPresent)
            {
                changes.Add(new DocumentPackageCheckboxChange
                {
                    DocumentName = Name,
                    FieldKey = "presence",
                    OldValue = _originalIsPresent,
                    NewValue = IsPresent
                });
            }

            if (ShowScanned && _originalIsScanned != IsScanned)
            {
                changes.Add(new DocumentPackageCheckboxChange
                {
                    DocumentName = Name,
                    FieldKey = "scanned",
                    OldValue = _originalIsScanned,
                    NewValue = IsScanned
                });
            }

            return changes;
        }

        public (string DocumentName, string OldNote, string NewNote)? GetPendingNoteChange()
        {
            var current = (Note ?? string.Empty).Trim();
            var original = (_originalNote ?? string.Empty).Trim();
            // Normalize whitespace only when committing the edit session.
            if (!string.Equals(_status.Note ?? string.Empty, current, StringComparison.Ordinal))
            {
                _status.Note = current;
                OnPropertyChanged(nameof(Note));
                OnPropertyChanged(nameof(HasNote));
                OnPropertyChanged(nameof(ShowNotePreview));
            }

            return string.Equals(original, current, StringComparison.Ordinal)
                ? null
                : (Name, original, current);
        }

        public void CompleteEdit() => IsEditing = false;

        public void CancelEdit()
        {
            if (!IsEditing)
                return;

            _status.IsPresent = _originalIsPresent;
            _status.IsScanned = _originalIsScanned;
            _status.Note = _originalNote;
            OnPropertyChanged(nameof(IsPresent));
            OnPropertyChanged(nameof(IsScanned));
            OnPropertyChanged(nameof(Note));
            OnPropertyChanged(nameof(HasNote));
            OnPropertyChanged(nameof(ShowNotePreview));
            OnPropertyChanged(nameof(IsComplete));
            OnPropertyChanged(nameof(StatusText));
            IsEditing = false;
        }

        public bool IsComplete
        {
            get
            {
                if (!ShowPresence && !ShowScanned)
                    return false;
                if (ShowPresence && !_status.IsPresent)
                    return false;
                if (ShowScanned && !_status.IsScanned)
                    return false;
                return true;
            }
        }

        /// <summary>Short readable state, limited to what this document actually tracks.</summary>
        public string StatusText
        {
            get
            {
                var key = (ShowPresence, ShowScanned, _status.IsPresent, _status.IsScanned) switch
                {
                    (false, false, _, _) => null,
                    (true, true, true, true) => "DetPackageStatusAllDone",
                    (true, true, true, false) => "DetPackageStatusNoScan",
                    (true, true, false, true) => "DetPackageStatusNoOriginal",
                    (true, _, false, _) => "DetPackageStatusMissing",
                    (true, false, true, _) => "DetPackageStatusPresent",
                    (false, true, _, true) => "DetPackageStatusScanned",
                    (false, true, _, false) => "DetPackageStatusNoScan"
                };
                return key == null ? string.Empty : Res(key) ?? string.Empty;
            }
        }
    }

    public sealed class DocumentPackageFirmSectionViewModel : ViewModelBase
    {
        public DocumentPackageFirmSectionViewModel(
            string firmName,
            bool isCurrent,
            IEnumerable<DocumentPackageItemViewModel> items,
            bool isRetired = false,
            string periodStart = "",
            string periodEnd = "",
            bool isClosedPeriod = false)
        {
            FirmName = firmName;
            IsCurrent = isCurrent;
            IsRetired = isRetired;
            IsClosedPeriod = isClosedPeriod;
            PeriodText = BuildPeriodText(periodStart, periodEnd, isClosedPeriod);
            Items = new ObservableCollection<DocumentPackageItemViewModel>(items);
        }

        private static string BuildPeriodText(string periodStart, string periodEnd, bool isClosedPeriod)
        {
            var dates = new[] { periodStart, periodEnd }.Where(date => !string.IsNullOrWhiteSpace(date)).ToList();
            if (dates.Count > 0)
                return string.Join(" – ", dates);

            return isClosedPeriod ? Res("DetDocumentPackagePreviousPeriod") : string.Empty;
        }

        public bool IsClosedPeriod { get; }
        public string PeriodText { get; }
        public bool HasPeriodText => !string.IsNullOrWhiteSpace(PeriodText);
        public string FirmName { get; }
        public bool IsCurrent { get; }
        public bool IsRetired { get; }
        public bool ShowHistoryHint => !IsCurrent || IsRetired;
        public bool CanEdit => IsCurrent && !IsRetired && Items.Any(item => !item.IsReadOnly);
        public ObservableCollection<DocumentPackageItemViewModel> Items { get; }

        public int CompletedCount => Items.Count(item => item.IsComplete);
        public int TotalCount => Items.Count;

        public string ProgressText
        {
            get
            {
                var format = Res("DetDocumentPackageProgress");
                if (string.IsNullOrWhiteSpace(format) || format == "DetDocumentPackageProgress")
                    format = "Готово: {0}/{1}";
                return string.Format(format, CompletedCount, TotalCount);
            }
        }

        public string HeaderText
        {
            get
            {
                if (IsRetired)
                {
                    var retired = Res("DetDocumentPackageRetiredSection");
                    if (string.IsNullOrWhiteSpace(retired) || retired == "DetDocumentPackageRetiredSection")
                        retired = "Раніше в пакеті цієї фірми (більше не вимагається)";
                    return retired;
                }

                if (IsCurrent)
                {
                    var format = Res("DetDocumentPackageCurrentFirm");
                    if (string.IsNullOrWhiteSpace(format) || format == "DetDocumentPackageCurrentFirm")
                        format = "Поточна фірма: {0}";
                    return string.Format(format, FirmName);
                }

                return FirmName;
            }
        }

        public string HintText
        {
            get
            {
                if (IsRetired)
                {
                    var hint = Res("DetDocumentPackageRetiredHint");
                    if (string.IsNullOrWhiteSpace(hint) || hint == "DetDocumentPackageRetiredHint")
                        hint = "Документ прибрали з пакету фірми. Статуси збережено тільки для перегляду.";
                    return hint;
                }

                if (IsClosedPeriod)
                    return Res("DetDocumentPackagePeriodHint");

                var historyHint = Res("DetDocumentPackageHistoryHint");
                if (string.IsNullOrWhiteSpace(historyHint) || historyHint == "DetDocumentPackageHistoryHint")
                    historyHint = "Тільки перегляд — дані з попередньої фірми.";
                return historyHint;
            }
        }

        public double ProgressFraction => TotalCount == 0 ? 0 : (double)CompletedCount / TotalCount;
        public string CountText => $"{CompletedCount}/{TotalCount}";
        public bool IsAllComplete => TotalCount > 0 && CompletedCount == TotalCount;

        public void NotifyProgressChanged()
        {
            OnPropertyChanged(nameof(CompletedCount));
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(ProgressFraction));
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(IsAllComplete));
        }
    }

    public sealed class CustomDocumentFirmSectionViewModel : ViewModelBase
    {
        private readonly Action<bool>? _onExpandedChanged;
        private readonly bool _isCollapsible;
        private bool _isExpanded;

        internal CustomDocumentFirmSectionViewModel(
            string firmName,
            bool isCurrent,
            IEnumerable<CustomSignedDocument> documents,
            string rangeText,
            bool isCollapsible = false,
            bool isExpanded = false,
            Action<bool>? onExpandedChanged = null)
        {
            FirmName = firmName;
            IsCurrent = isCurrent;
            RangeText = rangeText;
            var newestFirst = documents
                .OrderByDescending(doc => DateParsingHelper.TryParseDate(doc.SignDate) ?? DateTime.MinValue)
                .ToList();
            ValidDocuments = newestFirst.Where(doc => !doc.IsOver).ToList();
            OverDocuments = newestFirst.Where(doc => doc.IsOver).ToList();
            OverTitle = string.Format(Res("DetCustomDocOverFmt"), OverDocuments.Count);
            CountText = string.Format(Res("DetCustomDocPeriodCount"), newestFirst.Count);
            _isCollapsible = isCollapsible;
            _isExpanded = isExpanded;
            _onExpandedChanged = onExpandedChanged;
            ToggleExpandedCommand = new RelayCommand(_ =>
            {
                IsExpanded = !IsExpanded;
                _onExpandedChanged?.Invoke(IsExpanded);
            });
        }

        public string FirmName { get; }
        public bool IsCurrent { get; }
        public IReadOnlyList<CustomSignedDocument> ValidDocuments { get; }
        /// <summary>Finished or past their term. They stay as history until somebody deletes them.</summary>
        public IReadOnlyList<CustomSignedDocument> OverDocuments { get; }
        public string OverTitle { get; }
        public bool HasOver => OverDocuments.Count > 0;
        public bool IsEmpty => ValidDocuments.Count == 0 && OverDocuments.Count == 0;

        /// <summary>When the person worked there.</summary>
        public string RangeText { get; }
        public string CountText { get; }
        public ICommand ToggleExpandedCommand { get; }
        public bool ShowHeader => !_isCollapsible;
        public bool ShowHint => !IsCurrent && RangeText.Length == 0;
        public bool ShowCollapsedHeader => _isCollapsible;
        public bool ShowDocuments => !_isCollapsible || IsExpanded;

        public bool IsExpanded
        {
            get => _isExpanded;
            private set
            {
                if (SetProperty(ref _isExpanded, value))
                    OnPropertyChanged(nameof(ShowDocuments));
            }
        }

        public string HeaderText
        {
            get
            {
                if (IsCurrent)
                {
                    var format = Application.Current?.TryFindResource("DetDocumentPackageCurrentFirm") as string;
                    if (string.IsNullOrWhiteSpace(format) || format == "DetDocumentPackageCurrentFirm")
                        format = "Поточна фірма: {0}";
                    return string.Format(format, FirmName);
                }

                return string.IsNullOrWhiteSpace(FirmName)
                    ? (Application.Current?.TryFindResource("DetCustomDocUnknownFirm") as string ?? "Попередні фірми")
                    : FirmName;
            }
        }

        public string HintText
        {
            get
            {
                var hint = Application.Current?.TryFindResource("DetCustomDocPreviousFirmHint") as string;
                if (string.IsNullOrWhiteSpace(hint) || hint == "DetCustomDocPreviousFirmHint")
                    hint = "Додано, коли працівник працював у цій фірмі.";
                return hint;
            }
        }
    }

    public partial class EmployeeDetailsViewModel : ViewModelBase
    {
        private string DocRes(string key) =>
            _documentLocalizationService.Get(key) ?? Res(key);

        private static string FormatCustomDocHistory(string name, string signDate, string? expiryDate)
        {
            if (string.IsNullOrEmpty(expiryDate))
                return string.Format(Res("HistCustomDocSignedFmt"), name, signDate);

            return string.Format(Res("HistCustomDocSignedExpiryFmt"), name, signDate, expiryDate);
        }

        private readonly EmployeeService _employeeService;
        private readonly GeminiApiService _geminiApiService;
        private readonly FinanceService _financeService;
        private readonly AppSettingsService _appSettingsService;
        private readonly ActivityLogService _activityLogService;
        private readonly CompanyService _companyService;
        private readonly DocumentLocalizationService _documentLocalizationService;
        private readonly TemplateService _templateService;
        private readonly DocumentGenerationService _documentGenerationService;
        private readonly TagCatalogService _tagCatalogService;
        private readonly AppStatisticsService _appStatisticsService;
        private readonly AiWindowFactory _aiWindowFactory;
        // Only needed for DeleteEmployeeCommand (Archive mode "delete employee" action, see
        // ConfirmDeleteEmployeeAsync). Optional/nullable so older call sites and tests that don't
        // wire these up (e.g. read-only viewers) keep working; the command itself no-ops safely
        // if any of them is missing.
        private readonly CurrentProfileService? _currentProfileService;
        private readonly ProfileAuthService? _profileAuthService;
        private readonly RecentlyDeletedService? _recentlyDeletedService;
        private string _employeeFolder;
        private readonly string _expectedEmployeeId;
        private readonly string _firmName;
        private readonly DateTime? _financeContextMonth;
        private readonly IReadOnlyList<EmployeeBulkUpdateTarget> _bulkUpdateTargets;
        private bool _profileUnavailable;
        private bool _profileUnavailableNotified;
        private bool _profileCloseScheduled;

        private const string WorkPermitDocumentSuffix = "Povolení k práci";

        public event Action? RequestClose;
        public event Action<EmployeeDataChangedEventArgs>? DataChanged;

        public EmployeeData Data { get; private set; }
        public string EmployeeFolderPath => _employeeFolder;

        // End date of employment in the firm this card was opened from (finance/employees context).
        // Pulled from FirmHistory so that, after archiving, the card shows the firm-specific end
        // date under the start date (e.g. firm A → its end date, firm B → its end date).
        private string _firmEndDate = string.Empty;
        public string FirmEndDate => _firmEndDate;

        public bool HasFirmEndDate => !string.IsNullOrWhiteSpace(_firmEndDate);

        private void RecomputeFirmEndDate()
        {
            _firmEndDate = ResolveFirmEndDateCore();
            OnPropertyChanged(nameof(FirmEndDate));
            OnPropertyChanged(nameof(HasFirmEndDate));
        }

        private string ResolveFirmEndDateCore()
        {
            var history = Data?.FirmHistory;
            if (history == null || history.Count == 0 || string.IsNullOrWhiteSpace(_firmName))
                return string.Empty;

            // Still actively working in this firm: any closed FirmHistory record for it belongs
            // to a PREVIOUS stint (e.g. re-hired into the same firm), so its end date is stale —
            // don't show an end date for an ongoing employment.
            if (Data != null && !Data.IsArchived)
            {
                var currentFirm = _employeeService.GetCurrentFirmName(_employeeFolder);
                if (string.Equals(currentFirm, _firmName, StringComparison.OrdinalIgnoreCase))
                    return string.Empty;
            }

            var firmEntries = history
                .Where(fh => string.Equals(fh.FirmName, _firmName, StringComparison.OrdinalIgnoreCase)
                             && !string.IsNullOrWhiteSpace(fh.EndDate))
                .ToList();
            if (firmEntries.Count == 0)
                return string.Empty;

            // Opened from a specific finance month: prefer the stint that actually covers that
            // month (handles multiple stints in the same firm). Fall back to the latest below.
            if (_financeContextMonth.HasValue)
            {
                var monthStart = new DateTime(_financeContextMonth.Value.Year, _financeContextMonth.Value.Month, 1);
                var monthEnd = monthStart.AddMonths(1).AddDays(-1);
                var covering = firmEntries
                    .Where(fh =>
                    {
                        var start = DateParsingHelper.TryParseDate(fh.StartDate) ?? DateTime.MinValue;
                        var end = DateParsingHelper.TryParseDate(fh.EndDate) ?? DateTime.MaxValue;
                        return start <= monthEnd && end >= monthStart;
                    })
                    .OrderBy(fh => DateParsingHelper.TryParseDate(fh.EndDate) ?? DateTime.MinValue)
                    .LastOrDefault();
                if (covering != null)
                    return covering.EndDate;
            }

            return firmEntries
                .OrderBy(fh => DateParsingHelper.TryParseDate(fh.EndDate) ?? DateTime.MinValue)
                .Last()
                .EndDate;
        }

        public bool HasBankAccountData
        {
            get => Data?.HasBankAccountData ?? false;
            set
            {
                if (Data == null || Data.HasBankAccountData == value)
                    return;

                Data.HasBankAccountData = value;
                NotifyBankAccountStateChanged();
                OnPropertyChanged(nameof(Data));
            }
        }

        public bool ShowBankAccountSection => HasBankAccountData;
        public bool ShowBankAccountCard => IsEditMode || HasBankAccountData;

        public bool HasRodneCisloData
        {
            get => Data?.HasRodneCisloData ?? false;
            set
            {
                if (Data == null || Data.HasRodneCisloData == value)
                    return;

                Data.HasRodneCisloData = value;
                NotifyRodneCisloStateChanged();
                OnPropertyChanged(nameof(Data));
            }
        }

        public bool ShowRodneCisloField => HasRodneCisloData;

        public string RodneCislo
        {
            get => Data?.RodneCislo ?? string.Empty;
            set
            {
                if (Data == null)
                    return;

                var normalized = value ?? string.Empty;
                if (Data.RodneCislo == normalized)
                    return;

                Data.RodneCislo = normalized;
                OnPropertyChanged(nameof(RodneCislo));
                OnPropertyChanged(nameof(Data));
            }
        }

        public string BankAccountNumber
        {
            get => Data?.BankAccountNumber ?? string.Empty;
            set
            {
                if (Data == null)
                    return;

                var normalized = value ?? string.Empty;
                if (Data.BankAccountNumber == normalized)
                    return;

                Data.BankAccountNumber = normalized;
                OnPropertyChanged(nameof(BankAccountNumber));
                TryAutofillBankName(normalized);
                OnPropertyChanged(nameof(Data));
            }
        }

        public string BankName
        {
            get => Data?.BankName ?? string.Empty;
            set
            {
                if (Data == null)
                    return;

                var normalized = value ?? string.Empty;
                if (Data.BankName == normalized)
                    return;

                Data.BankName = normalized;
                OnPropertyChanged(nameof(BankName));
                OnPropertyChanged(nameof(Data));
            }
        }

        private int _tabIndex;
        public int TabIndex
        {
            get => _tabIndex;
            set
            {
                if (_tabIndex == 4 && value != 4 && IsDocumentPackageEditing)
                    CancelDocumentPackageEdit();
                SetProperty(ref _tabIndex, value);
            }
        }

        private bool _isEditMode;
        public bool IsEditMode
        {
            get => _isEditMode;
            set
            {
                if (SetProperty(ref _isEditMode, value))
                {
                    OnPropertyChanged(nameof(ShowBankAccountCard));
                    OnPropertyChanged(nameof(ShowRodneCisloField));
                    if (!value)
                        IsDocumentProfileEditorOpen = false;
                    else
                        SyncSelectedWorkAddressFromData(allowOrphan: true);
                }
            }
        }

        private bool _isDocumentProfileEditorOpen;
        public bool IsDocumentProfileEditorOpen
        {
            get => _isDocumentProfileEditorOpen;
            set => SetProperty(ref _isDocumentProfileEditorOpen, value);
        }

        private bool _isArchiveMode;
        public bool IsArchiveMode
        {
            get => _isArchiveMode;
            set
            {
                if (SetProperty(ref _isArchiveMode, value))
                {
                    OnPropertyChanged(nameof(IsNotArchiveMode));
                    OnPropertyChanged(nameof(ShowGenerateActions));
                    OnPropertyChanged(nameof(HeaderSubtitle));
                    OnPropertyChanged(nameof(ShowArchiveModeChip));
                    NotifyProfileNoteUi();
                    NotifyDocumentEditButtons();
                }
            }
        }
        private bool _isReadOnlyMode;
        public bool IsReadOnlyMode
        {
            get => _isReadOnlyMode;
            set
            {
                if (SetProperty(ref _isReadOnlyMode, value))
                {
                    if (value && IsEditMode)
                        IsEditMode = false;
                    OnPropertyChanged(nameof(IsNotArchiveMode));
                    OnPropertyChanged(nameof(ShowGenerateActions));
                    OnPropertyChanged(nameof(HeaderSubtitle));
                    NotifyProfileNoteUi();
                    NotifyDocumentEditButtons();
                }
            }
        }

        public bool IsNotArchiveMode => !IsArchiveMode && !IsReadOnlyMode;
        public bool ShowGenerateActions => !IsReadOnlyMode;
        public bool CanEditPassportDocument => IsNotArchiveMode && HasPassport;
        public bool CanEditSecondaryDocument => IsNotArchiveMode && HasSecondaryDocumentFile;
        public bool CanEditInsuranceDocument => IsNotArchiveMode && HasInsurance;
        public bool CanEditWorkPermitDocument => IsNotArchiveMode && HasWorkPermit;
        public bool CanEditPhotoDocument => IsNotArchiveMode && HasPhoto;

        private void NotifyDocumentEditButtons()
        {
            OnPropertyChanged(nameof(CanEditPassportDocument));
            OnPropertyChanged(nameof(CanEditSecondaryDocument));
            OnPropertyChanged(nameof(CanEditInsuranceDocument));
            OnPropertyChanged(nameof(CanEditWorkPermitDocument));
            OnPropertyChanged(nameof(CanEditPhotoDocument));
        }

        public bool IsGenderMale
        {
            get => Data?.Gender == "male" || string.IsNullOrEmpty(Data?.Gender);
            set { if (value && Data != null) { Data.Gender = "male"; OnPropertyChanged(nameof(IsGenderMale)); OnPropertyChanged(nameof(IsGenderFemale)); OnPropertyChanged(nameof(Data)); } }
        }

        public bool IsGenderFemale
        {
            get => Data?.Gender == "female";
            set { if (value && Data != null) { Data.Gender = "female"; OnPropertyChanged(nameof(IsGenderMale)); OnPropertyChanged(nameof(IsGenderFemale)); OnPropertyChanged(nameof(Data)); } }
        }

        private void NotifyBankAccountStateChanged()
        {
            OnPropertyChanged(nameof(HasBankAccountData));
            OnPropertyChanged(nameof(ShowBankAccountSection));
            OnPropertyChanged(nameof(ShowBankAccountCard));
            OnPropertyChanged(nameof(BankAccountNumber));
            OnPropertyChanged(nameof(BankName));
        }

        private void NotifyRodneCisloStateChanged()
        {
            OnPropertyChanged(nameof(HasRodneCisloData));
            OnPropertyChanged(nameof(ShowRodneCisloField));
            OnPropertyChanged(nameof(RodneCislo));
        }

        private void TryAutofillBankName(string accountNumber)
        {
            if (Data == null)
                return;

            if (string.IsNullOrWhiteSpace(accountNumber))
            {
                if (!string.IsNullOrEmpty(Data.BankName))
                {
                    Data.BankName = string.Empty;
                    OnPropertyChanged(nameof(BankName));
                }

                return;
            }

            if (CzechBankAccountResolver.TryResolveBankName(accountNumber, out var resolvedBankName))
            {
                if (!string.Equals(Data.BankName, resolvedBankName, StringComparison.Ordinal))
                {
                    Data.BankName = resolvedBankName;
                    OnPropertyChanged(nameof(BankName));
                }

                return;
            }

            if (!string.IsNullOrEmpty(CzechBankAccountResolver.ExtractBankCode(accountNumber)) && !string.IsNullOrEmpty(Data.BankName))
            {
                Data.BankName = string.Empty;
                OnPropertyChanged(nameof(BankName));
            }
        }

        private string _statusMessage = string.Empty;
        public string StatusMessage
        {
            get => _statusMessage;
            set => SetProperty(ref _statusMessage, value);
        }

        private bool _isPageBusy;
        public bool IsPageBusy
        {
            get => _isPageBusy;
            set
            {
                if (SetProperty(ref _isPageBusy, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(BusyMessage));
                }
            }
        }

        private string _pageBusyMessage = string.Empty;
        public string PageBusyMessage
        {
            get => _pageBusyMessage;
            set
            {
                if (SetProperty(ref _pageBusyMessage, value))
                    OnPropertyChanged(nameof(BusyMessage));
            }
        }

        public bool IsBusy => IsPageBusy || IsGenerating || IsAIValidating;

        public string BusyMessage
        {
            get
            {
                if (IsPageBusy)
                    return string.IsNullOrWhiteSpace(PageBusyMessage)
                        ? (Res("DashLoading") ?? "Завантаження...")
                        : PageBusyMessage;

                if (IsGenerating)
                    return string.IsNullOrWhiteSpace(GenerateStatusMessage)
                        ? (Res("MsgGenerating") ?? "Генерація документа...")
                        : GenerateStatusMessage;

                if (IsAIValidating)
                    return string.IsNullOrWhiteSpace(AIValidationResult)
                        ? (Res("AIChatThinking") ?? "Обробка...")
                        : AIValidationResult;

                return string.Empty;
            }
        }

        public string HeaderSubtitle => Notice == CardNotice.Moved
            ? _firmName
            : ShowArchiveModeChip
            ? $"{_firmName} · {Res("BtnArchive") ?? "Архів"}"
            : IsReadOnlyMode
                ? $"{_firmName} · {Res("BtnRecentlyDeleted") ?? "Недавно видалені"}"
                : _firmName;

        public bool ShowArchiveModeChip => IsArchiveMode || Notice == CardNotice.Archived;

        private string _passportFilePath = string.Empty;
        public string PassportFilePath
        {
            get => _passportFilePath;
            set => SetProperty(ref _passportFilePath, value);
        }

        private string _passportPreviewPath = string.Empty;
        public string PassportPreviewPath
        {
            get => _passportPreviewPath;
            set => SetProperty(ref _passportPreviewPath, value);
        }

        private DocPreviewState _passportPreviewState = DocPreviewState.Empty;
        public DocPreviewState PassportPreviewState
        {
            get => _passportPreviewState;
            set => SetProperty(ref _passportPreviewState, value);
        }

        private string _visaFilePath = string.Empty;
        public string VisaFilePath
        {
            get => _visaFilePath;
            set => SetProperty(ref _visaFilePath, value);
        }

        private string _visaPreviewPath = string.Empty;
        public string VisaPreviewPath
        {
            get => _visaPreviewPath;
            set
            {
                if (SetProperty(ref _visaPreviewPath, value))
                    NotifySecondaryDocumentPreviewBindings();
            }
        }

        private DocPreviewState _visaPreviewState = DocPreviewState.Empty;
        public DocPreviewState VisaPreviewState
        {
            get => _visaPreviewState;
            set
            {
                if (SetProperty(ref _visaPreviewState, value))
                    NotifySecondaryDocumentPreviewBindings();
            }
        }

        private string _passportPage2FilePath = string.Empty;
        public string PassportPage2FilePath
        {
            get => _passportPage2FilePath;
            set => SetProperty(ref _passportPage2FilePath, value);
        }

        private string _passportPage2PreviewPath = string.Empty;
        public string PassportPage2PreviewPath
        {
            get => _passportPage2PreviewPath;
            set
            {
                if (SetProperty(ref _passportPage2PreviewPath, value))
                    NotifySecondaryDocumentPreviewBindings();
            }
        }

        private DocPreviewState _passportPage2PreviewState = DocPreviewState.Empty;
        public DocPreviewState PassportPage2PreviewState
        {
            get => _passportPage2PreviewState;
            set
            {
                if (SetProperty(ref _passportPage2PreviewState, value))
                    NotifySecondaryDocumentPreviewBindings();
            }
        }

        private string _insuranceFilePath = string.Empty;
        public string InsuranceFilePath
        {
            get => _insuranceFilePath;
            set => SetProperty(ref _insuranceFilePath, value);
        }

        private string _insurancePreviewPath = string.Empty;
        public string InsurancePreviewPath
        {
            get => _insurancePreviewPath;
            set => SetProperty(ref _insurancePreviewPath, value);
        }

        private DocPreviewState _insurancePreviewState = DocPreviewState.Empty;
        public DocPreviewState InsurancePreviewState
        {
            get => _insurancePreviewState;
            set => SetProperty(ref _insurancePreviewState, value);
        }

        private string _photoFilePath = string.Empty;
        public string PhotoFilePath
        {
            get => _photoFilePath;
            set => SetProperty(ref _photoFilePath, value);
        }

        private bool _hasPassport;
        public bool HasPassport
        {
            get => _hasPassport;
            set => SetProperty(ref _hasPassport, value);
        }

        private bool _hasVisa;
        public bool HasVisa
        {
            get => _hasVisa;
            set => SetProperty(ref _hasVisa, value);
        }

        private bool _hasInsurance;
        public bool HasInsurance
        {
            get => _hasInsurance;
            set => SetProperty(ref _hasInsurance, value);
        }

        private bool _hasPhoto;
        public bool HasPhoto
        {
            get => _hasPhoto;
            set => SetProperty(ref _hasPhoto, value);
        }

        private bool _passportIsPdf;
        public bool PassportIsPdf
        {
            get => _passportIsPdf;
            set => SetProperty(ref _passportIsPdf, value);
        }

        private bool _visaIsPdf;
        public bool VisaIsPdf
        {
            get => _visaIsPdf;
            set => SetProperty(ref _visaIsPdf, value);
        }

        private bool _hasPassportPage2;
        public bool HasPassportPage2
        {
            get => _hasPassportPage2;
            set => SetProperty(ref _hasPassportPage2, value);
        }

        private bool _passportPage2IsPdf;
        public bool PassportPage2IsPdf
        {
            get => _passportPage2IsPdf;
            set => SetProperty(ref _passportPage2IsPdf, value);
        }

        private bool _insuranceIsPdf;
        public bool InsuranceIsPdf
        {
            get => _insuranceIsPdf;
            set => SetProperty(ref _insuranceIsPdf, value);
        }

        private string _workPermitFilePath = string.Empty;
        public string WorkPermitFilePath
        {
            get => _workPermitFilePath;
            set => SetProperty(ref _workPermitFilePath, value);
        }

        private string _workPermitPreviewPath = string.Empty;
        public string WorkPermitPreviewPath
        {
            get => _workPermitPreviewPath;
            set => SetProperty(ref _workPermitPreviewPath, value);
        }

        private DocPreviewState _workPermitPreviewState = DocPreviewState.Empty;
        public DocPreviewState WorkPermitPreviewState
        {
            get => _workPermitPreviewState;
            set => SetProperty(ref _workPermitPreviewState, value);
        }

        private bool _hasWorkPermit;
        public bool HasWorkPermit
        {
            get => _hasWorkPermit;
            set => SetProperty(ref _hasWorkPermit, value);
        }

        private bool _workPermitIsPdf;
        public bool WorkPermitIsPdf
        {
            get => _workPermitIsPdf;
            set => SetProperty(ref _workPermitIsPdf, value);
        }

        private string? _pdfPreviewTempFolder;
        private CancellationTokenSource? _previewLoadCts;
        private bool _isCleanedUp;

        public bool RequiresSecondaryDocument =>
            SelectedDocumentProfileOption?.RequiresVisa == true || SelectedDocumentProfileOption?.RequiresPassportPage2 == true;
        public bool UsesPassportPage2SecondaryDocument =>
            SelectedDocumentProfileOption?.RequiresPassportPage2 == true
            || (HasPassportPage2SecondaryDocument && SelectedDocumentProfileOption?.RequiresVisa != true);
        public bool IsWorkPermitType => Data.EmployeeType == "work_permit";
        public bool IsEuIdCardEmployee =>
            string.Equals(Data.EmployeeType, "eu_citizen", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Data.EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase);
        public bool HasPassportPage2SecondaryDocument => !string.IsNullOrWhiteSpace(PassportPage2FilePath);
        public bool ShowVisaDocumentCard => !UsesPassportPage2SecondaryDocument;
        public bool ShowIdCardSecondSideCard => IsEuIdCardEmployee && HasPassportPage2SecondaryDocument;
        public string SecondaryDocumentDisplayName =>
            UsesPassportPage2SecondaryDocument
                ? (IsEuIdCardEmployee
                    ? (Res("StepIdCardPage2Data") ?? "Дані ID-карти (2 сторони)")
                    : (Res("StepPassportPage2Data") ?? "Дані з паспорту (стор. 2)"))
                : (Res("DetDocVisa") ?? "Віза");
        public bool HasSecondaryDocument => RequiresSecondaryDocument || HasPassportPage2 || HasVisa;
        public bool HasSecondaryDocumentFile => HasPassportPage2 || HasVisa;
        public string SecondaryDocumentFilePath =>
            UsesPassportPage2SecondaryDocument ? PassportPage2FilePath : VisaFilePath;
        public string SecondaryDocumentPreviewPath =>
            UsesPassportPage2SecondaryDocument ? PassportPage2PreviewPath : VisaPreviewPath;
        public DocPreviewState SecondaryDocumentPreviewState =>
            UsesPassportPage2SecondaryDocument ? PassportPage2PreviewState : VisaPreviewState;
        public string SecondaryDocumentNumberLabel => IsEuIdCardEmployee
            ? $"{Res("DetFieldVisaNum")} ({Res("WizIdCardNumberHint")})"
            : (Res("DetFieldVisaNum") ?? "Номер візи");
        public string SecondaryDocumentAuthorityLabel => IsEuIdCardEmployee
            ? $"{Res("DetFieldVisaAuthority")} ({Res("WizIdCardAuthorityHint")})"
            : (Res("DetFieldVisaAuthority") ?? "Орган, що видав візу");
        public string SecondaryDocumentExpiryLabel => IsEuIdCardEmployee
            ? $"{Res("DetFieldExpiry")} ({Res("WizIdCardExpiryHint")})"
            : (Res("DetFieldExpiry") ?? "Термін дії");
        public string SecondaryDocumentRetryPreviewKey => UsesPassportPage2SecondaryDocument
            ? "passport_page2"
            : "visa";

        private void NotifySecondaryDocumentPreviewBindings()
        {
            OnPropertyChanged(nameof(SecondaryDocumentPreviewPath));
            OnPropertyChanged(nameof(SecondaryDocumentPreviewState));
        }

        public string SecondaryDocumentAIValidationKey => UsesPassportPage2SecondaryDocument
            ? (IsEuIdCardEmployee ? "id_card_back" : "passport2")
            : "visa";
        public string SecondaryDocumentSourceDocumentKey => UsesPassportPage2SecondaryDocument
            ? (IsEuIdCardEmployee ? "id_card_back" : "passport2")
            : "visa";

        // ---- Firm document package (current + history by firm) ----
        private ObservableCollection<DocumentPackageFirmSectionViewModel> _documentPackageSections = new();
        public ObservableCollection<DocumentPackageFirmSectionViewModel> DocumentPackageSections
        {
            get => _documentPackageSections;
            set
            {
                if (SetProperty(ref _documentPackageSections, value))
                {
                    OnPropertyChanged(nameof(HasDocumentPackage));
                    OnPropertyChanged(nameof(HasPreviousDocumentPackageFirms));
                    OnPropertyChanged(nameof(DocumentPackageProgressText));
                    OnPropertyChanged(nameof(DocumentPackageCompletedCount));
                    OnPropertyChanged(nameof(DocumentPackageTotalCount));
                    OnPropertyChanged(nameof(DocumentPackageProgressPercent));
                    OnPropertyChanged(nameof(ShowSidebarInsights));
                    OnPropertyChanged(nameof(CurrentDocumentPackageSection));
                    OnPropertyChanged(nameof(CanEditDocumentPackage));
                }
            }
        }

        public DocumentPackageFirmSectionViewModel? CurrentDocumentPackageSection =>
            DocumentPackageSections.FirstOrDefault(section => section.IsCurrent);

        public bool HasDocumentPackage => DocumentPackageSections.Any(section => section.Items.Count > 0);

        public bool HasPreviousDocumentPackageFirms =>
            DocumentPackageSections.Any(section => !section.IsCurrent && section.Items.Count > 0);

        public bool CanEditDocumentPackage =>
            !IsReadOnlyMode
            && !IsArchiveMode
            && CurrentDocumentPackageSection != null;

        public int DocumentPackageCompletedCount => CurrentDocumentPackageSection?.CompletedCount
            ?? DocumentPackageSections.Sum(section => section.CompletedCount);

        public int DocumentPackageTotalCount => CurrentDocumentPackageSection?.TotalCount
            ?? DocumentPackageSections.Sum(section => section.TotalCount);

        public string DocumentPackageProgressText
        {
            get
            {
                var format = Res("DetDocumentPackageProgress");
                if (string.IsNullOrWhiteSpace(format) || format == "DetDocumentPackageProgress")
                    format = "Готово: {0}/{1}";
                return string.Format(format, DocumentPackageCompletedCount, DocumentPackageTotalCount);
            }
        }

        public int DocumentPackageProgressPercent
        {
            get
            {
                if (DocumentPackageTotalCount <= 0)
                    return 0;
                return (int)Math.Round(100.0 * DocumentPackageCompletedCount / DocumentPackageTotalCount);
            }
        }

        public bool HasAnyExpiryWarning =>
            !string.IsNullOrEmpty(PassportExpiryWarning)
            || !string.IsNullOrEmpty(VisaExpiryWarning)
            || !string.IsNullOrEmpty(InsuranceExpiryWarning)
            || !string.IsNullOrEmpty(WorkPermitExpiryWarning);

        public bool ShowSidebarInsights => HasDocumentPackage || HasAnyExpiryWarning;

        private string _profileNoteDraft = string.Empty;
        public string ProfileNoteDraft
        {
            get => _profileNoteDraft;
            set => SetProperty(ref _profileNoteDraft, value ?? string.Empty);
        }

        private bool _isProfileNoteEditing;
        public bool IsProfileNoteEditing
        {
            get => _isProfileNoteEditing;
            private set
            {
                if (SetProperty(ref _isProfileNoteEditing, value))
                    NotifyProfileNoteUi();
            }
        }

        public bool HasProfileNote => !string.IsNullOrWhiteSpace(Data?.ProfileNote);
        public bool CanEditProfileNote => !IsReadOnlyMode && !IsArchiveMode;
        public bool ShowWriteProfileNote => CanEditProfileNote && !IsProfileNoteEditing && !HasProfileNote;
        public bool ShowEditProfileNote => CanEditProfileNote && !IsProfileNoteEditing && HasProfileNote;
        public bool ShowSaveProfileNote => CanEditProfileNote && IsProfileNoteEditing;
        public bool ShowProfileNoteText => !IsProfileNoteEditing && HasProfileNote;
        public bool ShowProfileNoteEmpty => !IsProfileNoteEditing && !HasProfileNote;

        private void NotifyProfileNoteUi()
        {
            OnPropertyChanged(nameof(HasProfileNote));
            OnPropertyChanged(nameof(CanEditProfileNote));
            OnPropertyChanged(nameof(ShowWriteProfileNote));
            OnPropertyChanged(nameof(ShowEditProfileNote));
            OnPropertyChanged(nameof(ShowSaveProfileNote));
            OnPropertyChanged(nameof(ShowProfileNoteText));
            OnPropertyChanged(nameof(ShowProfileNoteEmpty));
        }

        private bool _isDocumentPackageEditing;
        public bool IsDocumentPackageEditing
        {
            get => _isDocumentPackageEditing;
            private set => SetProperty(ref _isDocumentPackageEditing, value);
        }

        // ---- Custom Signed Documents ----
        private ObservableCollection<CustomSignedDocument> _customDocuments = new();
        public ObservableCollection<CustomSignedDocument> CustomDocuments
        {
            get => _customDocuments;
            set => SetProperty(ref _customDocuments, value);
        }

        private ObservableCollection<CustomDocumentFirmSectionViewModel> _customDocumentSections = new();
        public ObservableCollection<CustomDocumentFirmSectionViewModel> CustomDocumentSections
        {
            get => _customDocumentSections;
            set => SetProperty(ref _customDocumentSections, value);
        }

        private CustomSignedDocument? _editingCustomDoc;
        public bool IsEditingCustomDoc => _editingCustomDoc != null;
        public string CustomDocDialogTitle =>
            IsEditingCustomDoc
                ? (Res("DetEditCustomDocTitle") ?? "Редагувати документ")
                : (Res("DetAddCustomDocTitle") ?? "Додати підписаний документ");

        private bool _isAddCustomDocOpen;
        public bool IsAddCustomDocOpen
        {
            get => _isAddCustomDocOpen;
            set => SetProperty(ref _isAddCustomDocOpen, value);
        }

        private string _newCustomDocName = string.Empty;
        public string NewCustomDocName
        {
            get => _newCustomDocName;
            set => SetProperty(ref _newCustomDocName, value);
        }

        private string _newCustomDocSignDate = string.Empty;
        public string NewCustomDocSignDate
        {
            get => _newCustomDocSignDate;
            set => SetProperty(ref _newCustomDocSignDate, value);
        }

        private string _newCustomDocExpiryDate = string.Empty;
        public string NewCustomDocExpiryDate
        {
            get => _newCustomDocExpiryDate;
            set => SetProperty(ref _newCustomDocExpiryDate, value);
        }

        private string _newCustomDocFilePath = string.Empty;
        public string NewCustomDocFilePath
        {
            get => _newCustomDocFilePath;
            set => SetProperty(ref _newCustomDocFilePath, value);
        }

        private string _addCustomDocError = string.Empty;
        public string AddCustomDocError
        {
            get => _addCustomDocError;
            set => SetProperty(ref _addCustomDocError, value);
        }

        public ICommand AddCustomDocCommand { get; private set; } = null!;
        public ICommand EditCustomDocCommand { get; private set; } = null!;
        public ICommand CancelAddCustomDocCommand { get; private set; } = null!;
        public ICommand ConfirmAddCustomDocCommand { get; private set; } = null!;
        public ICommand BrowseCustomDocFileCommand { get; private set; } = null!;
        public ICommand ScanCustomDocFileCommand { get; private set; } = null!;
        public ICommand OpenCustomDocCommand { get; private set; } = null!;
        public ICommand OpenCustomDocFolderCommand { get; private set; } = null!;
        public ICommand ToggleHideCustomDocCommand { get; private set; } = null!;
        public ICommand DeleteCustomDocCommand { get; private set; } = null!;

        private ObservableCollection<CustomSignedDocument> _hiddenCustomDocuments = new();
        public ObservableCollection<CustomSignedDocument> HiddenCustomDocuments
        {
            get => _hiddenCustomDocuments;
            set => SetProperty(ref _hiddenCustomDocuments, value);
        }

        private bool _isHiddenSectionVisible;
        public bool IsHiddenSectionVisible
        {
            get => _isHiddenSectionVisible;
            set => SetProperty(ref _isHiddenSectionVisible, value);
        }

        public bool HasHiddenDocs => HiddenCustomDocuments.Count > 0;
        public int HiddenCustomDocsCount => HiddenCustomDocuments.Count;
        public ICommand HideCustomDocCommand { get; private set; } = null!;
        public ICommand UnhideCustomDocCommand { get; private set; } = null!;
        public ICommand RestoreCustomDocValidityCommand { get; private set; } = null!;
        public ICommand FinishCustomDocCommand { get; private set; } = null!;
        public ICommand ToggleHiddenDocsSectionCommand { get; private set; } = null!;

        public string FullName => $"{Data.FirstName} {Data.LastName}";

        // ---- Generate Document ----
        public ICommand OpenMadeDocumentCommand { get; private set; } = null!;
        public ICommand SaveMadeDocumentCommand { get; private set; } = null!;
        private bool _isGenerateDialogOpen;
        public bool IsGenerateDialogOpen
        {
            get => _isGenerateDialogOpen;
            set => SetProperty(ref _isGenerateDialogOpen, value);
        }

        private ObservableCollection<TemplateEntry> _availableTemplates = new();
        public ObservableCollection<TemplateEntry> AvailableTemplates
        {
            get => _availableTemplates;
            set => SetProperty(ref _availableTemplates, value);
        }

        private bool _isGenerating;
        public bool IsGenerating
        {
            get => _isGenerating;
            set
            {
                if (SetProperty(ref _isGenerating, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(BusyMessage));
                }
            }
        }

        private string _generateStatusMessage = string.Empty;
        public string GenerateStatusMessage
        {
            get => _generateStatusMessage;
            set
            {
                if (SetProperty(ref _generateStatusMessage, value))
                    OnPropertyChanged(nameof(BusyMessage));
            }
        }

        // ---- AI Validation ----
        private bool _isAIValidating;
        public bool IsAIValidating
        {
            get => _isAIValidating;
            set
            {
                if (SetProperty(ref _isAIValidating, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(BusyMessage));
                }
            }
        }

        private string _aiValidationResult = string.Empty;
        public string AIValidationResult
        {
            get => _aiValidationResult;
            set
            {
                if (SetProperty(ref _aiValidationResult, value))
                    OnPropertyChanged(nameof(BusyMessage));
            }
        }

        private bool _isAIValidationOpen;
        public bool IsAIValidationOpen
        {
            get => _isAIValidationOpen;
            set => SetProperty(ref _isAIValidationOpen, value);
        }

        private ObservableCollection<AIFieldCheckItem> _aiValidationItems = new();
        public ObservableCollection<AIFieldCheckItem> AIValidationItems
        {
            get => _aiValidationItems;
            set => SetProperty(ref _aiValidationItems, value);
        }

        public IEnumerable<AIFieldCheckItem> AIValidationAutofillItems =>
            AIValidationItems.Where(i => i.CanAutofill && !string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));

        public IEnumerable<AIFieldCheckItem> AIValidationErrorItems =>
            AIValidationItems.Where(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));

        public IEnumerable<AIFieldCheckItem> AIValidationWarningItems =>
            AIValidationItems.Where(i => string.Equals(i.Severity, "warning", StringComparison.OrdinalIgnoreCase) && !i.CanAutofill);

        public IEnumerable<AIFieldCheckItem> AIValidationAttentionItems =>
            AIValidationItems.Where(i => !string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));

        public IEnumerable<AIFieldCheckItem> AIValidationOkItems =>
            AIValidationItems.Where(i => string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));

        public bool HasAIValidationItems => AIValidationItems.Count > 0;
        public bool HasAIValidationAttentionItems => AIValidationItems.Any(i => !string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));
        public bool HasAIValidationAutofillItems => AIValidationItems.Any(i => i.CanAutofill && !string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));
        public bool HasAIValidationErrorItems => AIValidationItems.Any(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));
        public bool HasAIValidationWarningItems => AIValidationItems.Any(i => string.Equals(i.Severity, "warning", StringComparison.OrdinalIgnoreCase) && !i.CanAutofill);
        public bool HasAIValidationOkItems => AIValidationItems.Any(i => string.Equals(i.Severity, "ok", StringComparison.OrdinalIgnoreCase));

        public ICommand AIValidateCommand { get; }
        public ICommand CloseAIValidationCommand { get; }
        public ICommand ApplyAISuggestionCommand { get; }
        public ICommand ApplyAllAISuggestionsCommand { get; }
        public ICommand OpenAIValidationSourceCommand { get; }

        // ---- Commands ----
        public ICommand CloseCommand { get; }
        public ICommand ShowDocumentsCommand { get; }
        public ICommand ShowProfileCommand { get; }
        public ICommand EditProfileCommand { get; }
        public ICommand SaveProfileCommand { get; }
        public ICommand CancelEditCommand { get; }
        public ICommand ToggleDocumentProfileEditorCommand { get; }
        public ICommand ReplacePassportCommand { get; }
        public ICommand ReplaceVisaCommand { get; }
        public ICommand ReplaceInsuranceCommand { get; }
        public ICommand ReplaceWorkPermitCommand { get; }
        public ICommand ReplacePhotoCommand { get; }
        public ICommand EditPassportCommand { get; }
        public ICommand EditVisaCommand { get; }
        public ICommand EditInsuranceCommand { get; }
        public ICommand EditWorkPermitCommand { get; }
        public ICommand EditPhotoCommand { get; }
        public ICommand OpenPassportCommand { get; }
        public ICommand OpenVisaCommand { get; }
        public ICommand OpenInsuranceCommand { get; }
        public ICommand OpenPhotoCommand { get; }
        public ICommand OpenGenerateDialogCommand { get; }
        public ICommand CloseGenerateDialogCommand { get; }
        public ICommand GenerateFromTemplateCommand { get; }
        public ICommand OpenFolderCommand { get; }
        public ICommand ExtendVisaCommand { get; }
        public ICommand ExtendInsuranceCommand { get; }
        public ICommand ConfirmExtendCommand { get; }
        public ICommand CancelExtendCommand { get; }
        public ICommand OpenWorkPermitCommand { get; }
        public ICommand RetryPreviewCommand { get; }
        public ICommand ArchiveEmployeeCommand { get; }
        public ICommand ConfirmArchiveCommand { get; }
        public ICommand CancelArchiveCommand { get; }
        public ICommand DeleteEmployeeCommand { get; }
        public ICommand ConfirmDeleteEmployeeCommand { get; }
        public ICommand CancelDeleteEmployeeCommand { get; }
        public ICommand ShowHistoryCommand { get; }
        public ICommand DeleteHistoryEntryCommand { get; }

        public ICommand ShowSalaryCommand { get; }
        public ICommand ShowDocumentPackageCommand { get; }
        public ICommand BeginProfileNoteEditCommand { get; }
        public ICommand SaveProfileNoteCommand { get; }
        public ICommand EditDocumentPackageCommand { get; }
        public ICommand SaveDocumentPackageCommand { get; }
        public ICommand CancelDocumentPackageEditCommand { get; }

        // Salary History
        private ObservableCollection<SalaryHistoryRecord> _salaryHistoryEntries = new();
        public ObservableCollection<SalaryHistoryRecord> SalaryHistoryEntries
        {
            get => _salaryHistoryEntries;
            set => SetProperty(ref _salaryHistoryEntries, value);
        }

        private bool _hasSalaryHistory;
        public bool HasSalaryHistory
        {
            get => _hasSalaryHistory;
            set => SetProperty(ref _hasSalaryHistory, value);
        }

        private decimal _totalSalaryEarned;
        /// <summary>The sign of the folder's currency, with a space before it.</summary>
        public string CurrencySuffix => " " + DisplayCurrency.SymbolOf(_appSettingsService.Settings.SalaryDisplayCurrency);

        public decimal TotalSalaryEarned
        {
            get => _totalSalaryEarned;
            set => SetProperty(ref _totalSalaryEarned, value);
        }

        private decimal _totalHoursAll;
        public decimal TotalHoursAll
        {
            get => _totalHoursAll;
            set => SetProperty(ref _totalHoursAll, value);
        }

        private int _salaryMonthCount;
        public int SalaryMonthCount
        {
            get => _salaryMonthCount;
            set => SetProperty(ref _salaryMonthCount, value);
        }

        private decimal _averageMonthlySalary;
        public decimal AverageMonthlySalary
        {
            get => _averageMonthlySalary;
            set => SetProperty(ref _averageMonthlySalary, value);
        }

        private IReadOnlyList<double> _salaryChartValues = Array.Empty<double>();
        public IReadOnlyList<double> SalaryChartValues
        {
            get => _salaryChartValues;
            set => SetProperty(ref _salaryChartValues, value);
        }

        private ObservableCollection<SalaryMonthDisplay> _salaryMonthDisplays = new();
        public ObservableCollection<SalaryMonthDisplay> SalaryMonthDisplays
        {
            get => _salaryMonthDisplays;
            set => SetProperty(ref _salaryMonthDisplays, value);
        }

        private bool _isHistoryLoaded;
        private bool _isSalaryHistoryLoaded;

        private bool _hasAdvances;
        public bool HasAdvances
        {
            get => _hasAdvances;
            set => SetProperty(ref _hasAdvances, value);
        }

        private decimal _totalAdvances;
        public decimal TotalAdvances
        {
            get => _totalAdvances;
            set => SetProperty(ref _totalAdvances, value);
        }

        // History
        private List<EmployeeHistoryEntry> _allHistoryEntries = new();
        private ObservableCollection<EmployeeHistoryEntry> _historyEntries = new();
        public ObservableCollection<EmployeeHistoryEntry> HistoryEntries
        {
            get => _historyEntries;
            set => SetProperty(ref _historyEntries, value);
        }

        private bool _hasHistory;
        public bool HasHistory
        {
            get => _hasHistory;
            set => SetProperty(ref _hasHistory, value);
        }

        private string _historyFilter = "All";
        public string HistoryFilter
        {
            get => _historyFilter;
            set
            {
                if (SetProperty(ref _historyFilter, value))
                    ApplyHistoryFilter();
            }
        }

        public ICommand SetHistoryFilterCommand { get; private set; } = null!;

        // Extend dialog
        private bool _isExtendDialogOpen;
        public bool IsExtendDialogOpen
        {
            get => _isExtendDialogOpen;
            set => SetProperty(ref _isExtendDialogOpen, value);
        }

        private string _extendDialogTitle = string.Empty;
        public string ExtendDialogTitle
        {
            get => _extendDialogTitle;
            set => SetProperty(ref _extendDialogTitle, value);
        }

        private string _newExpiryDate = string.Empty;
        public string NewExpiryDate
        {
            get => _newExpiryDate;
            set => SetProperty(ref _newExpiryDate, value);
        }

        private string _extendType = string.Empty;

        // Archive dialog
        private bool _isArchiveDialogOpen;
        public bool IsArchiveDialogOpen
        {
            get => _isArchiveDialogOpen;
            set => SetProperty(ref _isArchiveDialogOpen, value);
        }

        private string _archiveEndDate = string.Empty;
        public string ArchiveEndDate
        {
            get => _archiveEndDate;
            set => SetProperty(ref _archiveEndDate, value);
        }

        private string _archiveStatus = string.Empty;
        public string ArchiveStatus
        {
            get => _archiveStatus;
            set => SetProperty(ref _archiveStatus, value);
        }

        // Delete dialog (Archive mode only - permanently removes the employee from the Archive by
        // moving them to Recently Deleted, same logic as EmployeesViewModel.DeleteEmployeeCommand)
        private bool _isDeleteEmployeeDialogOpen;
        public bool IsDeleteEmployeeDialogOpen
        {
            get => _isDeleteEmployeeDialogOpen;
            set => SetProperty(ref _isDeleteEmployeeDialogOpen, value);
        }

        private string _deleteEmployeeStatus = string.Empty;
        public string DeleteEmployeeStatus
        {
            get => _deleteEmployeeStatus;
            set => SetProperty(ref _deleteEmployeeStatus, value);
        }

        // Available statuses for ComboBox
        public List<string> AvailableStatuses { get; } = new(StatusHelper.AllKeys);

        // Company positions for ComboBox
        public ObservableCollection<Position> CompanyPositions { get; } = new();
        public ObservableCollection<WorkAddress> CompanyAddresses { get; } = new();
        public ObservableCollection<InsuranceCompanyOption> InsuranceCompanies { get; } =
            new ObservableCollection<InsuranceCompanyOption>(InsuranceCompanyCatalog.All);
        public ObservableCollection<EducationOption> EducationOptions { get; } =
            new ObservableCollection<EducationOption>(EducationCatalog.All);
        public ObservableCollection<DocumentProfileOption> DocumentProfileOptions { get; } =
            new ObservableCollection<DocumentProfileOption>
            {
                new() { Key = "passport_only", EmployeeType = "passport_only" },
                new() { Key = "passport_page2", EmployeeType = "passport_only", RequiresPassportPage2 = true },
                new() { Key = "passport_insurance", EmployeeType = "eu_citizen", RequiresInsurance = true },
                new() { Key = "passport_page2_insurance", EmployeeType = "eu_citizen", RequiresInsurance = true, RequiresPassportPage2 = true },
                new() { Key = "eu_id_card_insurance", EmployeeType = "eu_citizen", EuDocumentType = "id_card", RequiresInsurance = true },
                new() { Key = "eu_id_card_page2_insurance", EmployeeType = "eu_citizen", EuDocumentType = "id_card", RequiresInsurance = true, RequiresPassportPage2 = true },
                new() { Key = "passport_visa_insurance", EmployeeType = "visa", RequiresInsurance = true, RequiresVisa = true },
                new() { Key = "passport_visa_id_card_insurance", EmployeeType = "visa", VisaDocType = "id_card", RequiresInsurance = true, RequiresVisa = true },
                new() { Key = "passport_visa_work_permit_insurance", EmployeeType = "work_permit", RequiresInsurance = true, RequiresVisa = true, RequiresWorkPermit = true }
            };

        private bool _isUpdatingDocumentProfileFlags;
        private bool _profileHasInsurance;
        public bool ProfileHasInsurance
        {
            get => _profileHasInsurance;
            set
            {
                if (SetProperty(ref _profileHasInsurance, value))
                {
                    if (!value)
                    {
                        ProfileHasVisa = false;
                        ProfileHasWorkPermit = false;
                    }

                    ApplyDocumentProfileFlags();
                }
            }
        }

        private bool _profileHasVisa;
        public bool ProfileHasVisa
        {
            get => _profileHasVisa;
            set
            {
                if (SetProperty(ref _profileHasVisa, value))
                {
                    if (value)
                        ProfileHasInsurance = true;
                    else
                        ProfileHasWorkPermit = false;

                    ApplyDocumentProfileFlags();
                }
            }
        }

        private bool _profileHasWorkPermit;
        public bool ProfileHasWorkPermit
        {
            get => _profileHasWorkPermit;
            set
            {
                if (SetProperty(ref _profileHasWorkPermit, value))
                {
                    if (value)
                    {
                        ProfileHasVisa = true;
                        ProfileHasInsurance = true;
                    }

                    ApplyDocumentProfileFlags();
                }
            }
        }

        private bool _profileHasPassportPage2;
        public bool ProfileHasPassportPage2
        {
            get => _profileHasPassportPage2;
            set
            {
                if (SetProperty(ref _profileHasPassportPage2, value))
                    ApplyDocumentProfileFlags();
            }
        }

        public bool ProfileIsPassportDocument
        {
            get => !ProfileIsIdCardDocument;
            set
            {
                if (value)
                    ProfileIsIdCardDocument = false;
            }
        }

        private bool _profileIsIdCardDocument;
        public bool ProfileIsIdCardDocument
        {
            get => _profileIsIdCardDocument;
            set
            {
                if (SetProperty(ref _profileIsIdCardDocument, value))
                {
                    OnPropertyChanged(nameof(ProfileIsPassportDocument));
                    if (value)
                        ProfileHasInsurance = true;

                    ApplyDocumentProfileFlags();
                }
            }
        }

        public bool ProfileVisaIsSticker
        {
            get => !ProfileVisaIsIdCard;
            set
            {
                if (value)
                    ProfileVisaIsIdCard = false;
            }
        }

        private bool _profileVisaIsIdCard;
        public bool ProfileVisaIsIdCard
        {
            get => _profileVisaIsIdCard;
            set
            {
                if (SetProperty(ref _profileVisaIsIdCard, value))
                {
                    OnPropertyChanged(nameof(ProfileVisaIsSticker));
                    ApplyDocumentProfileFlags();
                }
            }
        }

        public string ProfileSecondDocumentLabel => ProfileIsIdCardDocument
            ? (Res("ChkVisaPage2") ?? "ID-карта (стор. 2)")
            : (Res("ChkPassportPage2") ?? "Паспорт (стор. 2)");

        private bool _isInitializingSelectedDocumentProfileOption;
        private DocumentProfileOption? _selectedDocumentProfileOption;
        public DocumentProfileOption? SelectedDocumentProfileOption
        {
            get => _selectedDocumentProfileOption;
            set
            {
                if (SetProperty(ref _selectedDocumentProfileOption, value) && value != null)
                {
                    if (_isInitializingSelectedDocumentProfileOption)
                        return;

                    ApplyDocumentProfileOption(value);
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        private bool _isInitializingSelectedPosition;
        private Position? _selectedPosition;
        public Position? SelectedPosition
        {
            get => _selectedPosition;
            set
            {
                if (SetProperty(ref _selectedPosition, value) && value != null)
                {
                    if (_isInitializingSelectedPosition)
                        return;

                    Data.PositionTag = value.Title;
                    Data.PositionNumber = value.PositionNumber;
                    Data.MonthlySalaryBrutto = value.MonthlySalaryBrutto;
                    Data.HourlySalary = value.HourlySalary;
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        private WorkAddress? _selectedWorkAddress;
        private WorkAddress? _orphanWorkAddress;
        private bool _isSyncingSelectedWorkAddress;
        public WorkAddress? SelectedWorkAddress
        {
            get => _selectedWorkAddress;
            set
            {
                if (SetProperty(ref _selectedWorkAddress, value) && value != null && !_isSyncingSelectedWorkAddress)
                {
                    Data.WorkAddressTag = WorkAddressHelper.Format(value);
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        private bool _isInitializingSelectedInsuranceCompany;
        private InsuranceCompanyOption? _selectedInsuranceCompany;
        public InsuranceCompanyOption? SelectedInsuranceCompany
        {
            get => _selectedInsuranceCompany;
            set
            {
                if (SetProperty(ref _selectedInsuranceCompany, value) && value != null)
                {
                    if (_isInitializingSelectedInsuranceCompany)
                        return;

                    Data.InsuranceCompanyShort = value.ShortName;
                    Data.InsuranceCompanyFull = value.FullName;
                    OnPropertyChanged(nameof(InsuranceCompanyFullDisplay));
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        public string InsuranceCompanyFullDisplay => SelectedInsuranceCompany?.DisplayName
            ?? (string.IsNullOrWhiteSpace(Data.InsuranceCompanyFull) ? string.Empty : Data.InsuranceCompanyFull);

        private bool _isInitializingSelectedEducationOption;
        private EducationOption? _selectedEducationOption;
        public EducationOption? SelectedEducationOption
        {
            get => _selectedEducationOption;
            set
            {
                if (SetProperty(ref _selectedEducationOption, value) && value != null)
                {
                    if (_isInitializingSelectedEducationOption)
                        return;

                    Data.HighestEducationCode = value.Code;
                    OnPropertyChanged(nameof(HighestEducationDisplay));
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        public string HighestEducationDisplay => EducationCatalog.GetFullDisplay(Data?.HighestEducationCode);

        // Profile completion
        public int ProfileCompletionPercent => CalcProfileCompletion();

        private int CalcProfileCompletion()
        {
            var fields = new List<string> {
                Data.FirstName, Data.LastName, Data.BirthDate,
                Data.PassportNumber, Data.PassportExpiry, Data.PassportCity, Data.PassportCountry, Data.Citizenship, Data.IssuingCountry,
                Data.Phone, Data.Email, Data.StartDate, Data.ContractSignDate,
                Data.AddressLocal.Street, Data.AddressLocal.City,
                Data.PositionTag, Data.ContractType
            };

            if (Data.EmployeeType != "passport_only")
            {
                fields.AddRange(new[] { Data.VisaNumber, Data.VisaStartDate, Data.VisaExpiry, Data.InsuranceNumber, Data.InsuranceExpiry });
            }

            int filled = fields.Count(f => !string.IsNullOrWhiteSpace(f));
            return fields.Count == 0 ? 0 : (int)Math.Round(filled * 100.0 / fields.Count);
        }

        // Expiry warnings
        public string PassportExpiryWarning => GetExpiryWarning(Data.PassportExpiry);
        public string VisaExpiryWarning => GetExpiryWarning(Data.VisaExpiry);
        public string InsuranceExpiryWarning => GetExpiryWarning(Data.InsuranceExpiry);
        public string WorkPermitExpiryWarning => GetExpiryWarning(Data.WorkPermitExpiry);

        private string GetExpiryWarning(string dateStr)
        {
            if (string.IsNullOrWhiteSpace(dateStr)) return string.Empty;
            if (DateTime.TryParse(dateStr, System.Globalization.CultureInfo.GetCultureInfo("cs-CZ"), System.Globalization.DateTimeStyles.None, out var dt) ||
                DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt))
            {
                var days = (dt - DateTime.Today).Days;
                if (days < 0) return "expired";
                if (days <= 7) return "critical";
                if (days <= 30) return "warning";
            }
            return string.Empty;
        }

        // Export PDF
        public ICommand ExportProfilePdfCommand { get; }
        public ICommand ExportDocumentsPdfCommand { get; }

        public EmployeeDetailsViewModel(
            string firmName,
            string employeeFolder,
            EmployeeService? employeeService = null,
            bool isReadOnlyMode = false,
            string? employeeId = null,
            GeminiApiService? geminiApiService = null,
            FinanceService? financeService = null,
            AppSettingsService? appSettingsService = null,
            ActivityLogService? activityLogService = null,
            CompanyService? companyService = null,
            DocumentLocalizationService? documentLocalizationService = null,
            TemplateService? templateService = null,
            DocumentGenerationService? documentGenerationService = null,
            TagCatalogService? tagCatalogService = null,
            AiWindowFactory? aiWindowFactory = null,
            AppStatisticsService? appStatisticsService = null,
            IReadOnlyList<EmployeeBulkUpdateTarget>? bulkUpdateTargets = null,
            DateTime? financeContextMonth = null,
            CurrentProfileService? currentProfileService = null,
            ProfileAuthService? profileAuthService = null,
            RecentlyDeletedService? recentlyDeletedService = null)
        {
            _firmName = firmName;
            _currentProfileService = currentProfileService;
            _profileAuthService = profileAuthService;
            _recentlyDeletedService = recentlyDeletedService;
            _financeContextMonth = financeContextMonth;
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _geminiApiService = geminiApiService ?? throw new InvalidOperationException("GeminiApiService is not initialized.");
            _financeService = financeService ?? throw new InvalidOperationException("FinanceService is not initialized.");
            _appSettingsService = appSettingsService ?? throw new InvalidOperationException("AppSettingsService is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _companyService = companyService ?? throw new InvalidOperationException("CompanyService is not initialized.");
            _documentLocalizationService = documentLocalizationService ?? throw new InvalidOperationException("DocumentLocalizationService is not initialized.");
            _templateService = templateService ?? throw new InvalidOperationException("TemplateService is not initialized.");
            _documentGenerationService = documentGenerationService ?? throw new InvalidOperationException("DocumentGenerationService is not initialized.");
            _tagCatalogService = tagCatalogService ?? throw new InvalidOperationException("TagCatalogService is not initialized.");
            _aiWindowFactory = aiWindowFactory ?? throw new InvalidOperationException("AiWindowFactory is not initialized.");
            _appStatisticsService = appStatisticsService ?? throw new InvalidOperationException("AppStatisticsService is not initialized.");
            _isReadOnlyMode = isReadOnlyMode;
            _employeeFolder = Directory.Exists(employeeFolder)
                ? employeeFolder
                : (_financeService.ResolveEmployeeFolder(employeeFolder, employeeId) ?? employeeFolder);
            _expectedEmployeeId = employeeId ?? string.Empty;
            _bulkUpdateTargets = bulkUpdateTargets ?? Array.Empty<EmployeeBulkUpdateTarget>();

            var settings = _appSettingsService.Settings;
            _tabIndex = Math.Clamp(settings.EmployeeDetailsLastTabIndex, 0, 4);

            Data = LoadInitialEmployeeData();
            Data.ProfileNote ??= string.Empty;
            ProfileNoteDraft = Data.ProfileNote;
            Data.Status = StatusHelper.Normalize(Data.Status);
            RecomputeFirmEndDate();
            NormalizeInsuranceCompanyFields();
            NormalizeEducationFields();
            NormalizeDocumentProfileFields();
            NotifyBankAccountStateChanged();
            NotifyRodneCisloStateChanged();
            TryAutofillBankName(Data.BankAccountNumber);
            RefreshDocuments();
            LoadCompanyPositions();
            LoadCompanyAddresses();
            LoadDocumentPackage();

            if (_tabIndex == 4 && !HasDocumentPackage)
                _tabIndex = 0;

            if (_tabIndex == 2)
                EnsureHistoryLoaded();
            else if (_tabIndex == 3)
                EnsureSalaryHistoryLoaded();

            CloseCommand = new RelayCommand(o => RaiseRequestClose());
            ShowDocumentsCommand = new RelayCommand(o => TabIndex = 0);
            ShowProfileCommand = new RelayCommand(o => TabIndex = 1);
            ShowHistoryCommand = new RelayCommand(o =>
            {
                TabIndex = 2;
                EnsureHistoryLoaded();
            });
            SetHistoryFilterCommand = new RelayCommand(o => HistoryFilter = o?.ToString() ?? "All");
            ShowSalaryCommand = new RelayCommand(o =>
            {
                TabIndex = 3;
                EnsureSalaryHistoryLoaded();
            });
            ShowDocumentPackageCommand = new RelayCommand(o =>
            {
                if (!HasDocumentPackage)
                    return;
                TabIndex = 4;
            });
            BeginProfileNoteEditCommand = new RelayCommand(_ => BeginProfileNoteEdit(), _ => CanEditProfileNote);
            SaveProfileNoteCommand = new AsyncRelayCommand(_ => SaveProfileNoteAsync(), _ => CanEditProfileNote && !IsGone);
            EditDocumentPackageCommand = new RelayCommand(_ => BeginDocumentPackageEdit());
            SaveDocumentPackageCommand = new RelayCommand(_ => SaveDocumentPackageEdit());
            CancelDocumentPackageEditCommand = new RelayCommand(_ => CancelDocumentPackageEdit());
            EditProfileCommand = new RelayCommand(o =>
            {
                if (!PolicyService.EnsureWriteAllowed("Редагувати профіль працівника"))
                    return;
                if (!CanEditCurrentFirm("Редагувати профіль працівника"))
                    return;

                IsEditMode = true;
            }, _ => !IsReadOnlyMode && !IsArchiveMode);
            SaveProfileCommand = new AsyncRelayCommand(_ => SaveProfileAsync(), _ => !IsReadOnlyMode && !IsGone);
            CancelEditCommand = new RelayCommand(o => CancelEdit(), _ => !IsReadOnlyMode);
            ToggleDocumentProfileEditorCommand = new RelayCommand(o => IsDocumentProfileEditorOpen = !IsDocumentProfileEditorOpen, _ => IsEditMode && !IsReadOnlyMode);

            ReplacePassportCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("passport"), _ => !IsReadOnlyMode);
            ReplaceVisaCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync(UsesPassportPage2SecondaryDocument ? "passport_page2" : "visa"), _ => !IsReadOnlyMode);
            ReplaceInsuranceCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("insurance"), _ => !IsReadOnlyMode);
            ReplaceWorkPermitCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("work_permit"), _ => !IsReadOnlyMode);
            ReplacePhotoCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("photo"), _ => !IsReadOnlyMode);
            EditPassportCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("passport", editCurrent: true), _ => CanEditPassportDocument);
            EditVisaCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync(UsesPassportPage2SecondaryDocument ? "passport_page2" : "visa", editCurrent: true), _ => CanEditSecondaryDocument);
            EditInsuranceCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("insurance", editCurrent: true), _ => CanEditInsuranceDocument);
            EditWorkPermitCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("work_permit", editCurrent: true), _ => CanEditWorkPermitDocument);
            EditPhotoCommand = new AsyncRelayCommand(_ => ReplaceDocumentAsync("photo", editCurrent: true), _ => CanEditPhotoDocument);

            OpenPassportCommand = new RelayCommand(o => OpenFile(PassportFilePath), o => HasPassport);
            OpenVisaCommand = new RelayCommand(o => OpenFile(SecondaryDocumentFilePath), o => HasSecondaryDocumentFile);
            OpenInsuranceCommand = new RelayCommand(o => OpenFile(InsuranceFilePath), o => HasInsurance);
            OpenPhotoCommand = new RelayCommand(o => OpenFile(PhotoFilePath), o => HasPhoto);
            RetryPreviewCommand = new RelayCommand(o =>
            {
                if (o is string docType)
                    RebuildSinglePreview(docType);
            });

            OpenGenerateDialogCommand = new RelayCommand(o => OpenGenerateDialog(), _ => !IsReadOnlyMode);
            CloseGenerateDialogCommand = new RelayCommand(o => IsGenerateDialogOpen = false);
            OpenMadeDocumentCommand = new RelayCommand(o => OpenFile((o as MadeDocument)?.Path ?? string.Empty));
            SaveMadeDocumentCommand = new AsyncRelayCommand(o => SaveMadeDocumentAsync(o as MadeDocument));
            GenerateFromTemplateCommand = new AsyncRelayCommand(o => GenerateDocumentAsync(o as TemplateEntry), _ => !IsReadOnlyMode);

            OpenFolderCommand = new RelayCommand(o =>
            {
                if (!EnsureEmployeeFolderAvailable("EmployeeDetailsViewModel.OpenFolder", notifyUser: true))
                    return;

                try
                {
                    ServerExplorer.OpenFolder(_employeeFolder);
                }
                catch (Exception ex) { LoggingService.LogError("EmployeeDetailsViewModel.OpenFolder", ex); StatusMessage = Res("MsgOpenFolderFail"); }
            });

            ExtendVisaCommand = new RelayCommand(o => ShowExtendDialog("visa"), _ => !IsReadOnlyMode);
            ExtendInsuranceCommand = new RelayCommand(o => ShowExtendDialog("insurance"), _ => !IsReadOnlyMode);
            ConfirmExtendCommand = new AsyncRelayCommand(_ => ConfirmExtendAsync(), _ => !IsReadOnlyMode);
            CancelExtendCommand = new RelayCommand(o => IsExtendDialogOpen = false, _ => !IsReadOnlyMode);

            OpenWorkPermitCommand = new RelayCommand(o => OpenFile(WorkPermitFilePath), o => HasWorkPermit);

            ArchiveEmployeeCommand = new RelayCommand(o =>
            {
                ArchiveEndDate = ServerWorkspace.Today.ToString("dd.MM.yyyy");
                ArchiveStatus = string.Empty;
                IsArchiveDialogOpen = true;
            }, _ => !IsReadOnlyMode);
            ConfirmArchiveCommand = new AsyncRelayCommand(_ => ConfirmArchiveAsync(), _ => !IsReadOnlyMode);
            CancelArchiveCommand = new RelayCommand(o => IsArchiveDialogOpen = false, _ => !IsReadOnlyMode);

            DeleteEmployeeCommand = new RelayCommand(o =>
            {
                DeleteEmployeeStatus = string.Empty;
                IsDeleteEmployeeDialogOpen = true;
            }, _ => IsArchiveMode && !IsReadOnlyMode);
            ConfirmDeleteEmployeeCommand = new AsyncRelayCommand(_ => ConfirmDeleteEmployeeAsync(), _ => IsArchiveMode && !IsReadOnlyMode);
            CancelDeleteEmployeeCommand = new RelayCommand(o => IsDeleteEmployeeDialogOpen = false, _ => IsArchiveMode && !IsReadOnlyMode);
            DeleteHistoryEntryCommand = new AsyncRelayCommand(
                async o =>
                {
                    if (o is EmployeeHistoryEntry item)
                        await DeleteHistoryEntryAsync(item);
                },
                o => o is EmployeeHistoryEntry && !IsReadOnlyMode);
            ExportProfilePdfCommand = new RelayCommand(o => ExportProfilePdf());
            ExportDocumentsPdfCommand = new AsyncRelayCommand(
                _ => ExportDocumentsPdfAsync(),
                _ => GetDocumentsForPdf().Count > 0);
            AIValidateCommand = new AsyncRelayCommand(_ => RunAIValidationAsync(), _ => !IsAIValidating);
            CloseAIValidationCommand = new RelayCommand(o => IsAIValidationOpen = false);
            ApplyAISuggestionCommand = new AsyncRelayCommand(
                async o =>
                {
                    if (o is AIFieldCheckItem item)
                        await ApplyAISuggestionAsync(item);
                },
                o => o is AIFieldCheckItem item && item.CanAutofill && !item.IsApplied && !IsAIValidating && !IsReadOnlyMode);
            ApplyAllAISuggestionsCommand = new AsyncRelayCommand(
                async _ => await ApplyAllAISuggestionsAsync(),
                _ => !IsAIValidating && !IsReadOnlyMode && AIValidationAutofillItems.Any(i => !i.IsApplied));
            OpenAIValidationSourceCommand = new RelayCommand(
                o =>
                {
                    if (o is AIFieldCheckItem item)
                        OpenAIValidationSource(item);
                },
                o => o is AIFieldCheckItem item && CanOpenAIValidationSource(item));


            AddCustomDocCommand = new RelayCommand(o =>
            {
                if (!PolicyService.EnsureWriteAllowed("Додати підписаний документ"))
                    return;

                _editingCustomDoc = null;
                OnPropertyChanged(nameof(IsEditingCustomDoc));
                OnPropertyChanged(nameof(CustomDocDialogTitle));
                NewCustomDocName = string.Empty;
                NewCustomDocSignDate = DateTime.Today.ToString("dd.MM.yyyy");
                NewCustomDocExpiryDate = string.Empty;
                NewCustomDocFilePath = string.Empty;
                AddCustomDocError = string.Empty;
                IsAddCustomDocOpen = true;
            }, _ => !IsReadOnlyMode);
            EditCustomDocCommand = new RelayCommand(o =>
            {
                if (o is not CustomSignedDocument cd)
                    return;
                if (!PolicyService.EnsureWriteAllowed("Редагувати підписаний документ"))
                    return;

                _editingCustomDoc = cd;
                OnPropertyChanged(nameof(IsEditingCustomDoc));
                OnPropertyChanged(nameof(CustomDocDialogTitle));
                NewCustomDocName = cd.Name;
                NewCustomDocSignDate = cd.SignDate;
                NewCustomDocExpiryDate = cd.ExpiryDate ?? string.Empty;
                NewCustomDocFilePath = string.Empty;
                AddCustomDocError = string.Empty;
                IsAddCustomDocOpen = true;
            }, _ => !IsReadOnlyMode);
            CancelAddCustomDocCommand = new RelayCommand(o => CloseCustomDocDialog(), _ => !IsReadOnlyMode);
            ConfirmAddCustomDocCommand = new AsyncRelayCommand(_ => ConfirmAddCustomDocAsync(), _ => !IsReadOnlyMode);
            BrowseCustomDocFileCommand = new RelayCommand(o => BrowseCustomDocFile(), _ => !IsReadOnlyMode);
            ScanCustomDocFileCommand = new RelayCommand(o => ScanCustomDocFile(), _ => !IsReadOnlyMode);
            OpenCustomDocCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd)
                {
                    var path = _employeeService.GetCustomDocPath(_employeeFolder, cd.FileName);
                    if (!string.IsNullOrEmpty(path))
                    {
                        OpenFile(path);
                    }
                    else
                    {
                        LoggingService.LogWarning("EmployeeDetailsViewModel.OpenCustomDocCommand",
                            $"Custom document file not found for {_employeeFolder}: {cd.FileName}");
                        StatusMessage = Res("MsgFileNotFound");
                    }
                }
            });
            HideCustomDocCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) ToggleHideDoc(cd, true);
            }, _ => !IsReadOnlyMode);
            UnhideCustomDocCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) ToggleHideDoc(cd, false);
            }, _ => !IsReadOnlyMode);
            FinishCustomDocCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) SetCustomDocClosed(cd, closed: true);
            });
            RestoreCustomDocValidityCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) SetCustomDocClosed(cd, closed: false);
            }, _ => !IsReadOnlyMode);
            ToggleHiddenDocsSectionCommand = new RelayCommand(o =>
                IsHiddenSectionVisible = !IsHiddenSectionVisible);

            OpenCustomDocFolderCommand = new RelayCommand(o =>
            {
                if (!EnsureEmployeeFolderAvailable("EmployeeDetailsViewModel.OpenCustomDocFolder", notifyUser: true))
                    return;

                var folderPath = System.IO.Path.Combine(_employeeFolder, "CustomDocs");
                if (!Directory.Exists(folderPath))
                    Directory.CreateDirectory(folderPath);
                try
                {
                    ServerExplorer.OpenFolder(folderPath);
                }
                catch (Exception ex) { LoggingService.LogError("OpenCustomDocFolder", ex); }
            });
            ToggleHideCustomDocCommand = new RelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) ToggleHideDoc(cd, !cd.IsHidden);
            }, _ => !IsReadOnlyMode);
            DeleteCustomDocCommand = new AsyncRelayCommand(o =>
            {
                if (o is CustomSignedDocument cd) return DeleteCustomDocAsync(cd);
                return Task.CompletedTask;
            }, _ => !IsReadOnlyMode);

            LoadCustomDocuments();

            RefreshExpiryWarnings();

            if (_profileUnavailable)
                ScheduleProfileClose();
            StartWatchingOthers();
        }

        private void SetBusyState(bool isBusy, string? message = null)
        {
            PageBusyMessage = isBusy ? (message ?? string.Empty) : string.Empty;
            IsPageBusy = isBusy;
        }

        private bool CanEditCurrentFirm(string actionName)
        {
            var company = _companyService.Companies.FirstOrDefault(c =>
                string.Equals(c.Name, _firmName, StringComparison.OrdinalIgnoreCase));
            if (company != null)
                return PolicyService.RequireCanEditCompany(company, actionName);

            return PolicyService.CanEditEmployer(null, _firmName, null);
        }

        private void ShowExtendDialog(string type)
        {
            _extendType = type;
            ExtendDialogTitle = type == "visa" ? Res("DetExtendTitleVisa") : Res("DetExtendTitleIns");
            NewExpiryDate = type == "visa" ? Data.VisaExpiry : Data.InsuranceExpiry;
            IsExtendDialogOpen = true;
        }

        private async Task ConfirmExtendAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Продовжити документ"))
                return;

            if (string.IsNullOrWhiteSpace(NewExpiryDate))
            {
                StatusMessage = Res("MsgEnterNewDate");
                return;
            }

            try
            {
                SetBusyState(true, Res("DashLoading") ?? "Завантаження...");
                var oldDate = _extendType == "visa" ? Data.VisaExpiry : Data.InsuranceExpiry;
                var fieldName = _extendType == "visa" ? Res("DetExtendFieldVisa") : Res("DetExtendFieldIns");
                var actionName = _extendType == "visa" ? Res("HistoryExtendVisa") : Res("HistoryExtendIns");

                if (_extendType == "visa")
                    Data.VisaExpiry = NewExpiryDate;
                else if (_extendType == "insurance")
                    Data.InsuranceExpiry = NewExpiryDate;

                if (_employeeService.SaveEmployeeData(_employeeFolder, Data, notifyUser: false))
                {
                    await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
                    {
                        EventType = "DocumentExtended",
                        Action = actionName,
                        Field = fieldName,
                        OldValue = oldDate,
                        NewValue = NewExpiryDate,
                        Description = $"{fieldName}: {oldDate} → {NewExpiryDate}"
                    });

                    _activityLogService.Log(_extendType == "visa" ? "VisaExtended" : "InsuranceExtended",
                        "Document", _firmName, FullName,
                        $"{fieldName}: {oldDate} → {NewExpiryDate}",
                        oldDate, NewExpiryDate, employeeFolder: _employeeFolder);

                    IsExtendDialogOpen = false;
                    OnPropertyChanged(nameof(Data));
                    InvalidateDetailCaches();
                    RaiseDataChanged();
                    StatusMessage = string.Empty;
                }
                else
                {
                    StatusMessage = Res("MsgSaveFail");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
            finally
            {
                SetBusyState(false);
            }
        }

        /// <summary>Shows the date warnings and asks whether to continue; true when there is nothing to ask.</summary>
        private static bool ConfirmMoveDateWarnings(IReadOnlyList<Helpers.MoveDateCheck.Warning> warnings, string date, string otherDate)
        {
            if (warnings.Count == 0)
                return true;

            var lines = new List<string>();
            foreach (var warning in warnings)
            {
                lines.Add(warning switch
                {
                    Helpers.MoveDateCheck.Warning.EndBeforeStart => string.Format(Res("MoveDateWarnEndBeforeStartFmt"), date, otherDate),
                    Helpers.MoveDateCheck.Warning.StartBeforeArchiveEnd => string.Format(Res("MoveDateWarnStartBeforeArchiveFmt"), date, otherDate),
                    _ => string.Format(Res("MoveDateWarnFarFmt"), date)
                });
            }
            lines.Add(string.Empty);
            lines.Add(Res("MoveDateWarnContinue"));

            return AppMessageBox.Show(string.Join("\n", lines), Res("MoveDateWarnTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private async Task ConfirmArchiveAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Архівувати працівника"))
                return;

            if (string.IsNullOrWhiteSpace(ArchiveEndDate))
            {
                ArchiveStatus = Res("MsgEnterArchiveDate");
                return;
            }

            // A date that cannot be read is refused; an unusual one only asks for confirmation.
            if (!Helpers.MoveDateCheck.TryNormalize(ArchiveEndDate, out var normalizedEndDate, out var endDate))
            {
                ArchiveStatus = Res("MoveDateInvalid");
                return;
            }
            ArchiveEndDate = normalizedEndDate;
            var dateWarnings = Helpers.MoveDateCheck.ForArchive(endDate, DateParsingHelper.TryParseDate(Data.StartDate ?? string.Empty), ServerWorkspace.Today);
            if (!ConfirmMoveDateWarnings(dateWarnings, normalizedEndDate, Data.StartDate ?? string.Empty))
                return;

            try
            {
                SetBusyState(true, Res("DetArchiveTitle") ?? "Перемістити в архів");
                PhotoFilePath = string.Empty;
                HasPhoto = false;
                PassportFilePath = string.Empty;
                VisaFilePath = string.Empty;
                InsuranceFilePath = string.Empty;
                WorkPermitFilePath = string.Empty;
                PassportPreviewPath = string.Empty;
                VisaPreviewPath = string.Empty;
                InsurancePreviewPath = string.Empty;
                WorkPermitPreviewPath = string.Empty;
                OnPropertyChanged(nameof(PhotoFilePath));
                OnPropertyChanged(nameof(PassportFilePath));
                OnPropertyChanged(nameof(VisaFilePath));
                OnPropertyChanged(nameof(InsuranceFilePath));
                OnPropertyChanged(nameof(WorkPermitFilePath));

                // Force WPF to release image file handles
                Converters.ImagePathConverter.InvalidateCache();
                await Task.Delay(100);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(200);

                var result = await _employeeService.ArchiveEmployee(_employeeFolder, _firmName, ArchiveEndDate);
                if (result.Success)
                {
                    // Written only after the archive really happened, into the person's archive folder. For a person with an own login the server has written it.
                    if (ServerWorkspace.Person == null)
                    {
                    await _employeeService.AddHistoryEntry(result.ArchiveFolder, Data.UniqueId, new EmployeeHistoryEntry
                    {
                        EventType = "Archived",
                        Action = Res("HistoryActionArchive"),
                        Field = Res("HistoryFieldArchive"),
                        OldValue = _firmName,
                        NewValue = ArchiveEndDate,
                        Description = string.Format(Res("HistoryDescArchive"), _firmName, ArchiveEndDate)
                    });

                    _activityLogService.Log("EmployeeArchived", "Archive", _firmName, FullName,
                        $"Архівовано {FullName} з {_firmName}, дата закінчення: {ArchiveEndDate}",
                        _firmName, ArchiveEndDate, employeeFolder: _employeeFolder,
                        relatedOperationId: result.OperationId);
                    }

                    if (result.SourceCleanupDeferred)
                        ToastService.Instance.Warning(Res("MsgArchiveCleanupDeferred"));
                    else
                        ToastService.Instance.Success(Res("MsgArchiveSuccess"));

                    IsArchiveDialogOpen = false;
                    InvalidateDetailCaches();
                    RaiseDataChanged(requiresListReload: true);
                    RaiseRequestClose();
                }
                else
                {
                    ArchiveStatus = Res("MsgArchiveError");
                }
            }
            catch (Exception ex)
            {
                ArchiveStatus = string.Format(Res("MsgErrorFmt"), ex.Message);
            }
            finally
            {
                SetBusyState(false);
            }
        }

        /// <summary>
        /// Permanently removes the employee from the Archive by moving them to Recently Deleted.
        /// Mirrors EmployeesViewModel.ConfirmDeleteAsync (password confirmation + RecentlyDeletedService
        /// + activity log) so archived employees can be deleted with the exact same logic/safety as
        /// active employees in the "Працівник" tab.
        /// </summary>
        private async Task ConfirmDeleteEmployeeAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Видалити працівника"))
                return;

            if (_currentProfileService == null || _profileAuthService == null || _recentlyDeletedService == null)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.ConfirmDeleteEmployeeAsync",
                    "Delete dependencies were not provided to this view model instance.");
                DeleteEmployeeStatus = string.Format(Res("MsgDeleteError"), Res("ConfirmPasswordNoProfile"));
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

            var passwordDialog = new ConfirmPasswordWindow
            {
                Owner = Application.Current?.MainWindow
            };

            var confirmed = passwordDialog.ShowDialog() == true && passwordDialog.IsConfirmed;
            if (!confirmed)
                return;

            try
            {
                SetBusyState(true, Res("DetBtnDeleteEmployee"));

                var authResult = await _profileAuthService.AuthenticateAsync(currentProfile.ClientId, passwordDialog.EnteredPassword);
                if (!authResult.Success)
                {
                    AppMessageBox.Show(
                        Res("ConfirmPasswordFailed"),
                        Res("ConfirmPasswordTitle"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }

                var summary = new EmployeeSummary
                {
                    UniqueId = Data.UniqueId,
                    FullName = FullName,
                    FirmName = _firmName,
                    PositionTitle = Data.PositionTag,
                    EmployeeFolder = _employeeFolder
                };

                var recycleResult = _recentlyDeletedService.MoveEmployeeToRecentlyDeleted(summary);
                if (!recycleResult.Success)
                {
                    AppMessageBox.Show(
                        string.Format(Res("RecentlyDeletedMoveFailed"), recycleResult.Message),
                        Res("TitleError"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }

                _activityLogService.Log(
                    "EmployeeMovedToRecentlyDeleted",
                    "Employee",
                    _firmName,
                    summary.FullName,
                    string.Format(Res("RecentlyDeletedActionMovedDescription"), summary.FullName),
                    employeeFolder: recycleResult.Item?.DeletedEmployeeFolder ?? string.Empty);

                IsDeleteEmployeeDialogOpen = false;
                ToastService.Instance.Success(string.Format(Res("RecentlyDeletedMoveSuccess"), summary.FullName));
                RaiseDataChanged(requiresListReload: true);
                RaiseRequestClose();
            }
            catch (Exception ex)
            {
                DeleteEmployeeStatus = string.Format(Res("MsgErrorFmt"), ex.Message);
            }
            finally
            {
                SetBusyState(false);
            }
        }

        // Document generation methods moved to EmployeeDetailsViewModel.Documents.cs
        // History and salary methods moved to EmployeeDetailsViewModel.History.cs

        private void BeginProfileNoteEdit()
        {
            if (!CanEditProfileNote)
                return;
            if (!PolicyService.EnsureWriteAllowed("Редагувати профіль працівника"))
                return;
            if (!CanEditCurrentFirm("Редагувати профіль працівника"))
                return;

            ProfileNoteDraft = Data.ProfileNote ?? string.Empty;
            IsProfileNoteEditing = true;
        }

        private async Task SaveProfileNoteAsync()
        {
            if (!CanEditProfileNote)
                return;
            if (!PolicyService.EnsureWriteAllowed("Зберегти профіль працівника"))
                return;
            if (!CanEditCurrentFirm("Зберегти профіль працівника"))
                return;

            var trimmed = (ProfileNoteDraft ?? string.Empty).Trim();
            try
            {
                var oldData = _employeeService.LoadEmployeeData(_employeeFolder);
                Data.ProfileNote = trimmed;
                if (_employeeService.SaveEmployeeData(_employeeFolder, Data, notifyUser: false))
                {
                    if (oldData != null)
                    {
                        await _employeeService.RecordChanges(_employeeFolder, oldData, Data);
                        LogProfileChanges(oldData, Data);
                    }

                    ProfileNoteDraft = trimmed;
                    IsProfileNoteEditing = false;
                    NotifyProfileNoteUi();
                }
                else
                {
                    StatusMessage = Res("MsgProfileSaveFail");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
        }

        private async Task SaveProfileAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Зберегти профіль працівника"))
                return;
            if (!CanEditCurrentFirm("Зберегти профіль працівника"))
                return;

            try
            {
                SetBusyState(true, Res("EditorSaving") ?? "Збереження...");
                NormalizeInsuranceCompanyFields();
                NormalizeDocumentProfileFields();
                _employeeService.RepairEmployeeProfile(_employeeFolder, Data, _firmName);
                var oldData = _employeeService.LoadEmployeeData(_employeeFolder);

                if (_employeeService.SaveEmployeeData(_employeeFolder, Data)) // a failure is told, not only written under the form
                {
                    var bulkUpdatedCount = 0;
                    if (oldData != null)
                    {
                        await _employeeService.RecordChanges(_employeeFolder, oldData, Data);
                        LogProfileChanges(oldData, Data);
                        bulkUpdatedCount = await ApplyBulkProfileChangesAsync(oldData, Data);
                    }

                    IsEditMode = false;
                    OnPropertyChanged(nameof(IsGenderMale));
                    OnPropertyChanged(nameof(IsGenderFemale));
                    InvalidateDetailCaches();
                    RaiseDataChanged(requiresListReload: bulkUpdatedCount > 0);
                }
                else
                {
                    StatusMessage = Res("MsgProfileSaveFail");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
                ErrorHandler.Report("EmployeeDetailsViewModel.SaveProfile", ex, ErrorSeverity.Error);
            }
            finally
            {
                SetBusyState(false);
            }
        }

        private sealed class BulkProfileFieldChange
        {
            public string Label { get; init; } = string.Empty;
            public string OldValue { get; init; } = string.Empty;
            public string NewValue { get; init; } = string.Empty;
            public Action<EmployeeData> Apply { get; init; } = _ => { };
        }

        private async Task<int> ApplyBulkProfileChangesAsync(EmployeeData oldData, EmployeeData newData)
        {
            var targets = _bulkUpdateTargets
                .Where(target => !string.IsNullOrWhiteSpace(target.EmployeeFolder)
                    && !string.Equals(target.EmployeeFolder, _employeeFolder, StringComparison.OrdinalIgnoreCase))
                .GroupBy(target => target.EmployeeFolder, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            if (targets.Count == 0)
                return 0;

            var changes = BuildSafeBulkProfileChanges(oldData, newData);
            if (changes.Count == 0)
                return 0;

            var fields = string.Join(Environment.NewLine, changes.Select(change => $"• {change.Label}: {change.OldValue} → {change.NewValue}"));
            var message = string.Format(Res("EmpBulkUpdateConfirmFmt"), targets.Count)
                          + Environment.NewLine + Environment.NewLine + fields;
            var confirm = AppMessageBox.Show(
                message,
                Res("EmpBulkUpdateTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return 0;

            var updated = 0;
            var skipped = 0;
            foreach (var target in targets)
            {
                var targetData = _employeeService.LoadEmployeeData(target.EmployeeFolder);
                if (targetData == null)
                {
                    skipped++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(target.UniqueId)
                    && !string.IsNullOrWhiteSpace(targetData.UniqueId)
                    && !string.Equals(target.UniqueId.Trim(), targetData.UniqueId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.BulkProfileUpdate",
                        $"Skipped '{target.FullName}' because selected id '{target.UniqueId}' does not match employee.json id '{targetData.UniqueId}'.");
                    skipped++;
                    continue;
                }

                var before = CloneEmployeeData(targetData);
                foreach (var change in changes)
                    change.Apply(targetData);

                if (_employeeService.SaveEmployeeData(target.EmployeeFolder, targetData, notifyUser: false))
                {
                    await _employeeService.RecordChanges(target.EmployeeFolder, before, targetData);
                    updated++;
                }
                else
                {
                    skipped++;
                }
            }

            StatusMessage = skipped == 0
                ? string.Format(Res("EmpBulkUpdateDoneFmt"), updated)
                : string.Format(Res("EmpBulkUpdateDoneSkippedFmt"), updated, skipped);
            return updated;
        }

        private List<BulkProfileFieldChange> BuildSafeBulkProfileChanges(EmployeeData oldData, EmployeeData newData)
        {
            var changes = new List<BulkProfileFieldChange>();

            void AddStringChange(string label, string oldValue, string newValue, Action<EmployeeData, string> apply)
            {
                oldValue ??= string.Empty;
                newValue ??= string.Empty;
                if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
                    return;

                changes.Add(new BulkProfileFieldChange
                {
                    Label = label,
                    OldValue = oldValue,
                    NewValue = newValue,
                    Apply = target => apply(target, newValue)
                });
            }

            AddStringChange(Res("DetFieldSignDate"), oldData.ContractSignDate, newData.ContractSignDate, (target, value) => target.ContractSignDate = value);
            AddStringChange(Res("DetFieldStartDate"), oldData.StartDate, newData.StartDate, (target, value) => target.StartDate = value);
            AddStringChange(Res("DetFieldContractType"), oldData.ContractType, newData.ContractType, (target, value) => target.ContractType = value);
            AddStringChange(Res("DetFieldWorkAddr"), oldData.WorkAddressTag, newData.WorkAddressTag, (target, value) => target.WorkAddressTag = value);

            if (!string.Equals(oldData.PositionTag ?? string.Empty, newData.PositionTag ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(oldData.PositionNumber ?? string.Empty, newData.PositionNumber ?? string.Empty, StringComparison.Ordinal))
            {
                var newPositionTag = newData.PositionTag ?? string.Empty;
                var newPositionNumber = newData.PositionNumber ?? string.Empty;
                changes.Add(new BulkProfileFieldChange
                {
                    Label = Res("DetFieldPosition"),
                    OldValue = FormatPositionForBulk(oldData),
                    NewValue = FormatPositionForBulk(newData),
                    Apply = target =>
                    {
                        target.PositionTag = newPositionTag;
                        target.PositionNumber = newPositionNumber;
                    }
                });
            }

            return changes;
        }

        private static string FormatPositionForBulk(EmployeeData data)
        {
            var title = data.PositionTag ?? string.Empty;
            var number = data.PositionNumber ?? string.Empty;
            return string.IsNullOrWhiteSpace(number) ? title : $"{title} ({number})";
        }

        private static EmployeeData CloneEmployeeData(EmployeeData source)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(source);
            return System.Text.Json.JsonSerializer.Deserialize<EmployeeData>(json) ?? source;
        }

        private void CancelEdit()
        {
            var data = _employeeService.LoadEmployeeData(_employeeFolder);
            if (data != null)
            {
                Data = data;
                NormalizeInsuranceCompanyFields();
                NormalizeDocumentProfileFields();
                OnPropertyChanged(nameof(InsuranceCompanyFullDisplay));
                OnPropertyChanged(nameof(Data));
                OnPropertyChanged(nameof(FullName));
                RecomputeFirmEndDate();
                NotifyBankAccountStateChanged();
                NotifyRodneCisloStateChanged();
                TryAutofillBankName(Data.BankAccountNumber);
                SyncSelectedWorkAddressFromData(allowOrphan: false);
            }
            IsEditMode = false;
            OnPropertyChanged(nameof(IsGenderMale));
            OnPropertyChanged(nameof(IsGenderFemale));
        }

        private async Task ReplaceDocumentAsync(string type, bool editCurrent = false)
        {
            if (!PolicyService.EnsureWriteAllowed("Оновити документ працівника"))
                return;

            try
            {
                if (type == "photo" && !editCurrent)
                {
                    SetBusyState(true, Res("DashLoading") ?? "Завантаження...");
                    await ReplacePhotoSimple();
                    return;
                }

                string? existingPath = null;
                if (editCurrent)
                {
                    existingPath = ResolveCurrentDocumentFullPath(type);
                    if (string.IsNullOrWhiteSpace(existingPath) || !File.Exists(existingPath))
                    {
                        StatusMessage = Res("MsgFileNotFound");
                        return;
                    }
                }

                var window = _aiWindowFactory.CreateReplaceDocumentWindow(type, Data, existingPath, editCurrent);
                window.Owner = Application.Current?.MainWindow;
                if (window.ShowDialog() != true || !window.Saved)
                    return;

                SetBusyState(true, Res("DashLoading") ?? "Завантаження...");
                var tempFile = window.ResultFilePath;
                try
                {
                    if (await WhyNotToWriteAsync() is { } reason)
                    {
                        StatusMessage = reason;
                        ToastService.Instance.Error(reason);
                        return;
                    }
                    var fileChanged = !editCurrent || window.FileChanged;
                    if (fileChanged)
                    {
                        if (!SaveReplacedDocumentFile(type, tempFile, editCurrent, window.NewValues.GetValueOrDefault(nameof(Data.InsuranceCompanyShort))))
                        {
                            StatusMessage = Res("MsgFileNotFound");
                            return;
                        }
                    }

                    var oldIssuer = Data.PassportAuthority;
                    var changes = ApplyNewFieldValues(window.NewValues);
                    if (type == "passport_page2" && IsEuIdCardEmployee)
                    {
                        var oldVisaIssuer = Data.VisaAuthority;
                        if (EmployeeScanFiller.TakeIssuerOfBack(Data, oldIssuer))
                            changes.Add($"VisaAuthority: {oldVisaIssuer} → {Data.VisaAuthority}");
                    }
                    if (!fileChanged && changes.Count == 0)
                        return;

                    if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
                    {
                        StatusMessage = Res("MsgProfileSaveFail");
                        return;
                    }
                    var fileReplaced = fileChanged && !editCurrent;
                    await LogDocumentReplacement(type, changes, fileReplaced);
                    ToastService.Instance.Success(string.Format(
                        Res(fileReplaced ? "ToastDocReplaced" : "ToastDocUpdated"),
                        GetDocumentDisplayName(type)));

                    OnPropertyChanged(nameof(Data));
                    OnPropertyChanged(nameof(FullName));
                    RefreshDocuments();
                    RefreshExpiryWarnings();
                    InvalidateDetailCaches();
                    RaiseDataChanged();
                }
                finally
                {
                    window.CleanupSessionTemp();
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
            finally
            {
                SetBusyState(false);
            }
        }

        /// <param name="newInsuranceCompany">The company of the new insurance: the card still has the old one here. Null: it does not change.</param>
        internal bool SaveReplacedDocumentFile(string type, string? filePath, bool overwriteCurrent = false, string? newInsuranceCompany = null)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                    $"Skipped {type}: uploaded file not found at '{filePath ?? "(null)"}'.");
                return false;
            }

            var suffix = type switch
            {
                "passport" => "Pass",
                "visa" => "Viza",
                "passport_page2" => "PassPage2",
                "insurance" => InsuranceDocumentSuffix(Data.InsuranceCompanyShort),
                "work_permit" => WorkPermitDocumentSuffix,
                "photo" => "Photo",
                _ => type
            };

            string saved;
            if (overwriteCurrent)
            {
                var currentPath = ResolveCurrentDocumentFullPath(type);
                if (string.IsNullOrWhiteSpace(currentPath) || !File.Exists(currentPath))
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                        $"Cannot overwrite {type}: current file missing.");
                    return false;
                }

                var destFolder = Path.GetDirectoryName(currentPath);
                if (string.IsNullOrWhiteSpace(destFolder))
                    destFolder = _employeeFolder;

                saved = _employeeService.SaveDocumentFromSource(
                    filePath, destFolder, Path.GetFileNameWithoutExtension(currentPath));

                if (string.IsNullOrWhiteSpace(saved))
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                        $"Failed to overwrite {type} from '{filePath}'.");
                    return false;
                }

                var savedFullPath = Path.Combine(destFolder, saved);
                if (!string.Equals(Path.GetFullPath(savedFullPath), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase)
                    && File.Exists(currentPath))
                {
                    try { SafeFileService.DeleteFile(currentPath); }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                            $"Could not remove old {type} after overwrite: {ex.Message}");
                    }
                }
            }
            else
            {
                ArchiveOldDocument(type, suffix);
                if (type == "insurance" && newInsuranceCompany != null)
                    suffix = InsuranceDocumentSuffix(newInsuranceCompany);

                saved = _employeeService.SaveDocumentFromSource(
                    filePath, _employeeFolder,
                    $"{Data.FirstName} {Data.LastName} - {suffix}");

                if (string.IsNullOrWhiteSpace(saved))
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                        $"Failed to save {type} from '{filePath}'.");
                    return false;
                }
            }

            switch (type)
            {
                case "passport": Data.Files.Passport = saved; break;
                case "visa": Data.Files.Visa = saved; break;
                case "passport_page2": Data.Files.PassportPage2 = saved; break;
                case "insurance": Data.Files.Insurance = saved; break;
                case "work_permit": Data.Files.WorkPermit = saved; break;
                case "photo": Data.Files.Photo = saved; break;
            }

            LoggingService.LogInfo("EmployeeDetailsViewModel.SaveReplacedDocumentFile",
                overwriteCurrent ? $"Overwrote {type} → {saved}" : $"Saved {type} → {saved}");
            return true;
        }

        private static string InsuranceDocumentSuffix(string? company)
        {
            if (string.IsNullOrWhiteSpace(company))
                return "Insurance";
            return string.Join("_", company.Trim().Split(Path.GetInvalidFileNameChars()));
        }

        private static void CleanupTempFile(string? path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)
                    && path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                {
                    SafeFileService.DeleteFile(path);
                }
            }
            catch (Exception ex) { LoggingService.LogWarning("CleanupTempFile", ex.Message); }
        }

        /// <summary>Moves the current file to CustomDocs. Returns where it was and where it is now; null when nothing was moved.</summary>
        private (string From, string To)? ArchiveOldDocument(string type, string suffix)
        {
            try
            {
                // Get the current file path and expiry date for the document type
                string? currentRelativePath = type switch
                {
                    "passport"    => Data.Files.Passport,
                    "visa"        => Data.Files.Visa,
                    "passport_page2" => !string.IsNullOrWhiteSpace(Data.Files.PassportPage2) ? Data.Files.PassportPage2 : Data.Files.Visa,
                    "insurance"   => Data.Files.Insurance,
                    "work_permit" => Data.Files.WorkPermit,
                    // The card may not know the photo that is shown.
                    "photo"       => string.IsNullOrWhiteSpace(Data.Files.Photo) ? $"{Data.FirstName} {Data.LastName} - Photo.jpg" : Data.Files.Photo,
                    _             => null
                };

                string? expiryDate = type switch
                {
                    "passport"    => Data.PassportExpiry,
                    "visa"        => Data.VisaExpiry,
                    "passport_page2" => Data.VisaExpiry,
                    "insurance"   => Data.InsuranceExpiry,
                    "work_permit" => Data.WorkPermitExpiry,
                    _             => null
                };

                if (string.IsNullOrEmpty(currentRelativePath) && type != "work_permit")
                    return null;

                var oldFullPath = ResolveOldDocumentFullPath(type, currentRelativePath);
                if (string.IsNullOrEmpty(oldFullPath) || !File.Exists(oldFullPath))
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.ArchiveOldDocument",
                        $"No existing {type} file to archive in '{_employeeFolder}' (json path: '{currentRelativePath ?? ""}').");
                    return null;
                }

                // Build archive filename: "Ruslan Polishchuk - Pass_31.03.2026.jpg"
                var ext = Path.GetExtension(oldFullPath);
                var dateSuffix = string.IsNullOrWhiteSpace(expiryDate)
                    ? DateTime.Today.ToString("dd.MM.yyyy")
                    : expiryDate.Replace("/", ".").Replace("-", ".");
                // Sanitize date for filename
                foreach (var c in Path.GetInvalidFileNameChars())
                    dateSuffix = dateSuffix.Replace(c, '_');

                var archiveName = $"{Data.FirstName} {Data.LastName} - {suffix}_{dateSuffix}{ext}";
                foreach (var c in Path.GetInvalidFileNameChars())
                    archiveName = archiveName.Replace(c, '_');

                var customDocsFolder = Path.Combine(_employeeFolder, "CustomDocs");
                Directory.CreateDirectory(customDocsFolder);

                var destPath = Path.Combine(customDocsFolder, archiveName);

                // If destination already exists, add a counter
                if (File.Exists(destPath))
                {
                    var counter = 1;
                    while (File.Exists(destPath))
                    {
                        destPath = Path.Combine(customDocsFolder,
                            $"{Path.GetFileNameWithoutExtension(archiveName)}_{counter}{ext}");
                        counter++;
                    }
                }

                SafeFileService.MoveFile(oldFullPath, destPath);
                LoggingService.LogInfo("EmployeeDetailsViewModel.ArchiveOldDocument",
                    $"Archived old {type} → {Path.GetFileName(destPath)}");
                return (oldFullPath, destPath);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.ArchiveOldDocument",
                    $"Could not archive old {type}: {ex.Message}");
                return null;
            }
        }

        private string? ResolveOldDocumentFullPath(string type, string? currentRelativePath)
        {
            if (!string.IsNullOrWhiteSpace(currentRelativePath))
            {
                var rootPath = Path.Combine(_employeeFolder, currentRelativePath);
                if (File.Exists(rootPath))
                    return rootPath;

                var customDocsPath = Path.Combine(_employeeFolder, "CustomDocs", currentRelativePath);
                if (File.Exists(customDocsPath))
                    return customDocsPath;
            }

            if (!string.Equals(type, "work_permit", StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(_employeeFolder))
            {
                return null;
            }

            var fullNameLower = $"{Data.FirstName} {Data.LastName}".Trim().ToLowerInvariant();
            if (fullNameLower.Length == 0)
                return null;

            try
            {
                foreach (var file in Directory.EnumerateFiles(_employeeFolder))
                {
                    var fileName = Path.GetFileName(file);
                    var lower = fileName.ToLowerInvariant();
                    if (!lower.StartsWith(fullNameLower, StringComparison.Ordinal))
                        continue;

                    if (lower.Contains("- povolen")
                        || lower.Contains("work permit")
                        || lower.Contains("workpermit")
                        || lower.Contains("- workpermit"))
                    {
                        return file;
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.ResolveOldDocumentFullPath",
                    $"Work permit scan failed in '{_employeeFolder}': {ex.Message}");
            }

            return null;
        }

        private List<string> ApplyNewFieldValues(Dictionary<string, string> newValues)
        {
            var changes = new List<string>();
            foreach (var (key, value) in newValues)
            {
                var prop = typeof(EmployeeData).GetProperty(key);
                if (prop == null) continue;
                var oldVal = prop.GetValue(Data)?.ToString() ?? "";
                if (value != oldVal)
                {
                    prop.SetValue(Data, value);
                    changes.Add($"{key}: {oldVal} → {value}");
                }
            }
            return changes;
        }

        private string? ResolveCurrentDocumentFullPath(string type) => type switch
        {
            "passport" => PassportFilePath,
            "visa" => SecondaryDocumentFilePath,
            "passport_page2" => SecondaryDocumentFilePath,
            "insurance" => InsuranceFilePath,
            "work_permit" => WorkPermitFilePath,
            "photo" => PhotoFilePath,
            _ => null
        };

        private string GetDocumentDisplayName(string type) => type switch
        {
            "passport" => Res("DetDocPassport"),
            "visa" => Res("DetDocVisa"),
            "passport_page2" => SecondaryDocumentDisplayName,
            "insurance" => Res("DetDocInsurance"),
            "work_permit" => Res("DetDocWorkPermit"),
            "photo" => Res("DetDocPhoto"),
            _ => type
        };

        private async Task LogDocumentReplacement(string type, List<string> changes, bool fileReplaced = true)
        {
            var fieldName = GetDocumentDisplayName(type);
            var descName = fieldName;

            var descKey = fileReplaced ? "HistoryDescDocReplace" : "HistoryDescDocEdit";
            var desc = string.Format(Res(descKey), descName);
            if (changes.Count > 0)
                desc += " | " + string.Join(", ", changes);

            await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
            {
                EventType = "DocumentUpdated",
                Action = Res(fileReplaced ? "HistoryActionDocReplace" : "HistoryActionDocEdit"),
                Field = fieldName,
                Description = desc
            });
        }

        /// <summary>The old photo goes to CustomDocs, as the other documents do.</summary>
        internal void SaveReplacedPhoto(string sourcePath)
        {
            // The new one is made first: the old photo stays in its place when the chosen file cannot be read, and it may itself be the chosen file.
            var tempFolder = Directory.CreateTempSubdirectory("AgencyContractorPhoto").FullName;
            try
            {
                var name = _employeeService.SaveDocumentFromSource(sourcePath, tempFolder, $"{Data.FirstName} {Data.LastName} - Photo");
                var archived = ArchiveOldDocument("photo", "Photo");
                try
                {
                    SafeFileService.CopyFile(Path.Combine(tempFolder, name), Path.Combine(_employeeFolder, name));
                }
                catch
                {
                    if (archived is { } old)
                        SafeFileService.MoveFile(old.To, old.From);
                    throw;
                }
                Data.Files.Photo = name;
            }
            finally
            {
                try { Directory.Delete(tempFolder, recursive: true); }
                catch (Exception ex) { LoggingService.LogWarning("EmployeeDetailsViewModel.SaveReplacedPhoto", ex.Message); }
            }
        }

        private async Task ReplacePhotoSimple()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Images|*.jpg;*.jpeg;*.png;*.heic"
            };
            if (dialog.ShowDialog() != true) return;

            try
            {
                if (await WhyNotToWriteAsync() is { } reason)
                {
                    StatusMessage = reason;
                    ToastService.Instance.Error(reason);
                    return;
                }
                SaveReplacedPhoto(dialog.FileName);
                _employeeService.SaveEmployeeData(_employeeFolder, Data);
                await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
                {
                    EventType = "DocumentUpdated",
                    Action = Res("HistoryActionDocReplace"),
                    Field = Res("DetDocPhoto"),
                    Description = string.Format(Res("HistoryDescDocReplace"), Res("DetDocPhoto"))
                });
                ToastService.Instance.Success(string.Format(Res("ToastDocReplaced"), Res("DetDocPhoto")));
                RefreshDocuments();
                InvalidateDetailCaches();
                RaiseDataChanged();
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
        }

        internal void RefreshDocuments()
        {
            if (!EnsureEmployeeFolderAvailable("EmployeeDetailsViewModel.RefreshDocuments"))
            {
                ClearDocumentState();
                return;
            }

            CleanupPdfPreviews();

            PassportFilePath = ResolveDocumentPath(Data.Files.Passport, "passport");
            VisaFilePath = ResolveDocumentPath(Data.Files.Visa, "visa");
            PassportPage2FilePath = ResolveDocumentPath(Data.Files.PassportPage2, "passport page 2");
            InsuranceFilePath = ResolveDocumentPath(Data.Files.Insurance, "insurance");
            PhotoFilePath = ResolveDocumentPath(Data.Files.Photo, "photo");
            if (string.IsNullOrEmpty(PhotoFilePath))
            {
                var fallbackPhotoPath = Path.Combine(_employeeFolder, $"{Data.FirstName} {Data.LastName} - Photo.jpg");
                if (File.Exists(fallbackPhotoPath))
                    PhotoFilePath = fallbackPhotoPath;
            }
            WorkPermitFilePath = ResolveDocumentPath(Data.Files.WorkPermit, "work permit");

            HasPassport = !string.IsNullOrEmpty(PassportFilePath);
            HasVisa = !string.IsNullOrEmpty(VisaFilePath);
            HasPassportPage2 = !string.IsNullOrEmpty(PassportPage2FilePath);
            HasInsurance = !string.IsNullOrEmpty(InsuranceFilePath);
            HasPhoto = !string.IsNullOrEmpty(PhotoFilePath);
            HasWorkPermit = !string.IsNullOrEmpty(WorkPermitFilePath);

            PassportIsPdf = IsPdf(PassportFilePath);
            VisaIsPdf = IsPdf(VisaFilePath);
            PassportPage2IsPdf = IsPdf(PassportPage2FilePath);
            InsuranceIsPdf = IsPdf(InsuranceFilePath);
            WorkPermitIsPdf = IsPdf(WorkPermitFilePath);
            PassportPreviewPath = PassportIsPdf ? string.Empty : PassportFilePath;
            VisaPreviewPath = VisaIsPdf ? string.Empty : VisaFilePath;
            PassportPage2PreviewPath = PassportPage2IsPdf ? string.Empty : PassportPage2FilePath;
            InsurancePreviewPath = InsuranceIsPdf ? string.Empty : InsuranceFilePath;
            WorkPermitPreviewPath = WorkPermitIsPdf ? string.Empty : WorkPermitFilePath;
            PassportPreviewState = !HasPassport ? DocPreviewState.Empty : PassportIsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;
            VisaPreviewState = !HasVisa ? DocPreviewState.Empty : VisaIsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;
            PassportPage2PreviewState = !HasPassportPage2 ? DocPreviewState.Empty : PassportPage2IsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;
            InsurancePreviewState = !HasInsurance ? DocPreviewState.Empty : InsuranceIsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;
            WorkPermitPreviewState = !HasWorkPermit ? DocPreviewState.Empty : WorkPermitIsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;

            // A replaced document usually keeps its file name: without this the screen would go on showing the old picture.
            OnPropertyChanged(nameof(PassportPreviewPath));
            OnPropertyChanged(nameof(InsurancePreviewPath));
            OnPropertyChanged(nameof(WorkPermitPreviewPath));
            OnPropertyChanged(nameof(PhotoFilePath));
            OnPropertyChanged(nameof(RequiresSecondaryDocument));
            OnPropertyChanged(nameof(UsesPassportPage2SecondaryDocument));
            OnPropertyChanged(nameof(IsEuIdCardEmployee));
            OnPropertyChanged(nameof(HasPassportPage2SecondaryDocument));
            OnPropertyChanged(nameof(ShowVisaDocumentCard));
            OnPropertyChanged(nameof(ShowIdCardSecondSideCard));
            OnPropertyChanged(nameof(SecondaryDocumentDisplayName));
            OnPropertyChanged(nameof(HasSecondaryDocument));
            OnPropertyChanged(nameof(HasSecondaryDocumentFile));
            OnPropertyChanged(nameof(SecondaryDocumentFilePath));
            OnPropertyChanged(nameof(SecondaryDocumentPreviewPath));
            OnPropertyChanged(nameof(SecondaryDocumentPreviewState));
            OnPropertyChanged(nameof(SecondaryDocumentNumberLabel));
            OnPropertyChanged(nameof(SecondaryDocumentAuthorityLabel));
            OnPropertyChanged(nameof(SecondaryDocumentExpiryLabel));
            OnPropertyChanged(nameof(SecondaryDocumentRetryPreviewKey));
            NotifyDocumentEditButtons();

            StartPdfPreviewLoading();
        }

        private void LoadDocumentPackage()
        {
            try
            {
                Data.RequiredDocumentStatuses ??= new List<RequiredDocumentStatus>();
                var statuses = Data.RequiredDocumentStatuses;
                MigrateRequiredDocumentStatuses(statuses);

                var company = _companyService.Companies.FirstOrDefault(c =>
                    string.Equals(c.Name, _firmName, StringComparison.OrdinalIgnoreCase));
                var templates = (company?.RequiredDocuments ?? new ObservableCollection<RequiredDocumentTemplate>())
                    .Where(template => !string.IsNullOrWhiteSpace(template.Name))
                    .ToList();

                var sections = new List<DocumentPackageFirmSectionViewModel>();

                // Current firm — editable rows from live templates; never drop other firms' statuses.
                var currentIsReadOnly = IsReadOnlyMode || IsArchiveMode;
                var activeTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (templates.Count > 0 && !string.IsNullOrWhiteSpace(_firmName))
                {
                    var currentItems = new List<DocumentPackageItemViewModel>();
                    foreach (var template in templates)
                    {
                        var templateId = string.IsNullOrWhiteSpace(template.Id)
                            ? Guid.NewGuid().ToString()
                            : template.Id;
                        activeTemplateIds.Add(templateId);

                        var status = statuses.FirstOrDefault(s =>
                            !s.IsPeriodClosed
                            && string.Equals(s.FirmName, _firmName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(s.TemplateId, templateId, StringComparison.OrdinalIgnoreCase));

                        if (status == null)
                        {
                            status = new RequiredDocumentStatus
                            {
                                FirmName = _firmName,
                                TemplateId = templateId,
                                NameSnapshot = template.Name.Trim(),
                                TrackPresence = template.TrackPresence,
                                TrackScanned = template.TrackScanned,
                                IsPresent = false,
                                IsScanned = false,
                                Note = string.Empty
                            };
                            statuses.Add(status);
                        }
                        else
                        {
                            status.FirmName = _firmName;
                            status.NameSnapshot = template.Name.Trim();
                            status.TrackPresence = template.TrackPresence;
                            status.TrackScanned = template.TrackScanned;
                        }

                        currentItems.Add(new DocumentPackageItemViewModel(
                            template,
                            status,
                            OnDocumentPackageCheckboxChanged,
                            isReadOnly: currentIsReadOnly,
                            onNoteChanged: OnDocumentPackageNoteChanged));
                    }

                    sections.Add(new DocumentPackageFirmSectionViewModel(_firmName, isCurrent: true, currentItems));
                }

                // Soft archive: statuses for this firm whose template was removed from the package.
                if (!string.IsNullOrWhiteSpace(_firmName))
                {
                    var retiredStatuses = statuses
                        .Where(s => !s.IsPeriodClosed
                                    && string.Equals(s.FirmName, _firmName, StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrWhiteSpace(s.NameSnapshot)
                                    && !activeTemplateIds.Contains(s.TemplateId ?? string.Empty))
                        .ToList();
                    if (retiredStatuses.Count > 0)
                    {
                        var retiredItems = retiredStatuses
                            .Select(status => new DocumentPackageItemViewModel(status, isReadOnly: true))
                            .ToList();
                        sections.Add(new DocumentPackageFirmSectionViewModel(
                            _firmName, isCurrent: false, retiredItems, isRetired: true));
                    }
                }

                // Previous firms and closed work periods — read-only history, never deleted.
                foreach (var group in DocumentPackagePeriods.BuildHistory(statuses, _firmName, Data.FirmHistory))
                {
                    var historyItems = group.Statuses
                        .Select(status => new DocumentPackageItemViewModel(status, isReadOnly: true))
                        .ToList();
                    sections.Add(new DocumentPackageFirmSectionViewModel(
                        group.FirmName,
                        isCurrent: false,
                        historyItems,
                        periodStart: group.PeriodStart,
                        periodEnd: group.PeriodEnd,
                        isClosedPeriod: group.IsClosedPeriod));
                }

                DocumentPackageSections = new ObservableCollection<DocumentPackageFirmSectionViewModel>(sections);
                MarkPackageDocumentsOver();
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.LoadDocumentPackage", ex.Message);
                DocumentPackageSections = new ObservableCollection<DocumentPackageFirmSectionViewModel>();
            }
        }

        /// <summary>
        /// Legacy statuses had no FirmName / Track* flags. Assign current firm and keep checkboxes visible.
        /// Never removes existing rows.
        /// </summary>
        private void MigrateRequiredDocumentStatuses(List<RequiredDocumentStatus> statuses)
        {
            if (statuses.Count == 0)
                return;

            var company = _companyService.Companies.FirstOrDefault(c =>
                string.Equals(c.Name, _firmName, StringComparison.OrdinalIgnoreCase));
            var templates = company?.RequiredDocuments?.ToList()
                ?? new List<RequiredDocumentTemplate>();

            foreach (var status in statuses)
            {
                var wasLegacy = string.IsNullOrWhiteSpace(status.FirmName);
                if (wasLegacy)
                    status.FirmName = _firmName ?? string.Empty;

                if (string.IsNullOrWhiteSpace(status.TemplateId))
                    status.TemplateId = Guid.NewGuid().ToString();

                var template = templates.FirstOrDefault(t =>
                    string.Equals(t.Id, status.TemplateId, StringComparison.OrdinalIgnoreCase));
                if (template != null)
                {
                    if (string.IsNullOrWhiteSpace(status.NameSnapshot))
                        status.NameSnapshot = template.Name.Trim();
                    if (wasLegacy && !status.TrackPresence && !status.TrackScanned)
                    {
                        status.TrackPresence = template.TrackPresence;
                        status.TrackScanned = template.TrackScanned;
                    }
                }
                else if (!status.TrackPresence && !status.TrackScanned)
                {
                    // Preserve visibility of already checked legacy rows.
                    status.TrackPresence = true;
                    status.TrackScanned = true;
                }

                if (string.IsNullOrWhiteSpace(status.NameSnapshot))
                    status.NameSnapshot = Res("LabelDocumentPackageName") ?? "Document";
            }
        }

        private void BeginDocumentPackageEdit()
        {
            if (IsDocumentPackageEditing || CurrentDocumentPackageSection == null)
                return;
            if (IsReadOnlyMode || IsArchiveMode)
                return;
            if (!PolicyService.EnsureWriteAllowed("Редагувати пакет документів"))
                return;
            if (!CanEditCurrentFirm("Редагувати пакет документів"))
                return;

            foreach (var item in CurrentDocumentPackageSection.Items)
                item.BeginEdit();

            IsDocumentPackageEditing = true;
        }

        private void SaveDocumentPackageEdit()
        {
            if (!IsDocumentPackageEditing || CurrentDocumentPackageSection == null)
                return;
            if (IsReadOnlyMode || IsArchiveMode)
                return;
            if (!PolicyService.EnsureWriteAllowed("Зберегти пакет документів"))
                return;
            if (!CanEditCurrentFirm("Зберегти пакет документів"))
                return;

            var items = CurrentDocumentPackageSection.Items.ToList();
            var checkboxChanges = items
                .SelectMany(item => item.GetPendingCheckboxChanges())
                .ToList();
            var noteChanges = items
                .Select(item => item.GetPendingNoteChange())
                .Where(change => change.HasValue)
                .Select(change => change!.Value)
                .ToList();

            if (checkboxChanges.Count > 0 || noteChanges.Count > 0)
            {
                if (!_employeeService.SaveEmployeeData(_employeeFolder, Data, notifyUser: false))
                {
                    StatusMessage = Res("MsgProfileSaveFail");
                    return;
                }
            }

            foreach (var item in items)
                item.CompleteEdit();
            IsDocumentPackageEditing = false;
            NotifyDocumentPackageProgressChanged();
            StatusMessage = Res("MsgSaved") ?? "Saved.";

            foreach (var change in checkboxChanges)
                _ = LogDocumentPackageCheckboxChangeAsync(change);
            foreach (var change in noteChanges)
                _ = LogDocumentPackageNoteChangeAsync(change.DocumentName, change.OldNote, change.NewNote);
        }

        private void CancelDocumentPackageEdit()
        {
            if (!IsDocumentPackageEditing)
                return;

            if (CurrentDocumentPackageSection != null)
            {
                foreach (var item in CurrentDocumentPackageSection.Items)
                    item.CancelEdit();
            }

            IsDocumentPackageEditing = false;
            NotifyDocumentPackageProgressChanged();
        }

        private void NotifyDocumentPackageProgressChanged()
        {
            CurrentDocumentPackageSection?.NotifyProgressChanged();
            OnPropertyChanged(nameof(DocumentPackageProgressText));
            OnPropertyChanged(nameof(DocumentPackageCompletedCount));
            OnPropertyChanged(nameof(DocumentPackageTotalCount));
            OnPropertyChanged(nameof(DocumentPackageProgressPercent));
            OnPropertyChanged(nameof(ShowSidebarInsights));
        }

        private void OnDocumentPackageCheckboxChanged(DocumentPackageCheckboxChange change)
        {
            // Changes stay in memory while edit mode is active and are persisted together
            // by SaveDocumentPackageCommand.
            NotifyDocumentPackageProgressChanged();
        }

        private void OnDocumentPackageNoteChanged(string documentName, string oldNote, string newNote)
        {
            // Explicit Save persists and logs all note changes together.
        }

        private async Task LogDocumentPackageNoteChangeAsync(string documentName, string oldNote, string newNote)
        {
            try
            {
                var action = Res("HistoryActionDocumentPackage") ?? "Пакет документів";
                var noteLabel = Res("LabelDocumentPackageNote") ?? "Примітка";
                var empty = Res("HistoryValueEmpty") ?? "(порожньо)";
                var oldText = string.IsNullOrWhiteSpace(oldNote) ? empty : oldNote;
                var newText = string.IsNullOrWhiteSpace(newNote) ? empty : newNote;
                var description = string.Format(
                    Res("HistoryDescDocumentPackageNote") ?? "{0}: {1} — {2}: {3} → {4}",
                    action,
                    documentName,
                    noteLabel,
                    oldText,
                    newText);

                await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
                {
                    EventType = "DocumentPackageUpdated",
                    Action = action,
                    Field = $"{documentName} / {noteLabel}",
                    OldValue = oldText,
                    NewValue = newText,
                    Description = description
                });

                if (_tabIndex == 2)
                {
                    _isHistoryLoaded = false;
                    EnsureHistoryLoaded();
                }

                _activityLogService.Log(
                    "DocumentPackageNoteChanged",
                    "Document",
                    _firmName,
                    FullName,
                    description,
                    oldValue: oldText,
                    newValue: newText,
                    details: documentName,
                    employeeFolder: _employeeFolder,
                    entityType: "DocumentPackage",
                    entityId: documentName);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.LogDocumentPackageNoteChange", ex.Message);
            }
        }

        private async Task LogDocumentPackageCheckboxChangeAsync(DocumentPackageCheckboxChange change)
        {
            try
            {
                var fieldLabel = string.Equals(change.FieldKey, "scanned", StringComparison.OrdinalIgnoreCase)
                    ? (Res("LabelTrackScanned") ?? "Насканований")
                    : (Res("LabelTrackPresence") ?? "Наявність");
                var yesText = Res("HistoryValueYes") ?? "Так";
                var noText = Res("HistoryValueNo") ?? "Ні";
                var oldText = change.OldValue ? yesText : noText;
                var newText = change.NewValue ? yesText : noText;
                var action = Res("HistoryActionDocumentPackage") ?? "Пакет документів";
                var description = string.Format(
                    Res("HistoryDescDocumentPackageCheckbox") ?? "{0}: {1} — {2}: {3} → {4}",
                    action,
                    change.DocumentName,
                    fieldLabel,
                    oldText,
                    newText);

                await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
                {
                    EventType = "DocumentPackageUpdated",
                    Action = action,
                    Field = $"{change.DocumentName} / {fieldLabel}",
                    OldValue = oldText,
                    NewValue = newText,
                    Description = description
                });

                if (_tabIndex == 2)
                {
                    _isHistoryLoaded = false;
                    EnsureHistoryLoaded();
                }

                _activityLogService.Log(
                    "DocumentPackageCheckboxChanged",
                    "Document",
                    _firmName,
                    FullName,
                    description,
                    oldValue: oldText,
                    newValue: newText,
                    details: $"{change.DocumentName}|{change.FieldKey}",
                    employeeFolder: _employeeFolder,
                    entityType: "DocumentPackage",
                    entityId: change.DocumentName);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.LogDocumentPackageCheckboxChange", ex.Message);
            }
        }

        private void LoadCompanyPositions()
        {
            try
            {
                var company = _companyService.Companies.FirstOrDefault(c => c.Name == _firmName);
                if (company == null) return;

                CompanyPositions.Clear();
                foreach (var pos in company.Positions)
                    CompanyPositions.Add(pos);

                if (!string.IsNullOrWhiteSpace(Data.PositionTag) || !string.IsNullOrWhiteSpace(Data.PositionNumber))
                {
                    var matchedPosition = CompanyPositions.FirstOrDefault(p =>
                        string.Equals(p.Title, Data.PositionTag, StringComparison.OrdinalIgnoreCase))
                        ?? CompanyPositions.FirstOrDefault(p =>
                            string.Equals(p.PositionNumber, Data.PositionNumber, StringComparison.OrdinalIgnoreCase))
                        ?? CompanyPositions.FirstOrDefault(p =>
                            string.Equals(p.PositionNumber, Data.PositionTag, StringComparison.OrdinalIgnoreCase));

                    if (matchedPosition != null)
                    {
                        _isInitializingSelectedPosition = true;
                        try
                        {
                            SelectedPosition = matchedPosition;
                        }
                        finally
                        {
                            _isInitializingSelectedPosition = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeDetailsViewModel.LoadCompanyPositions", ex);
            }
        }

        private async void LoadCompanyAddresses()
        {
            try
            {
                var company = _companyService.Companies.FirstOrDefault(c =>
                    string.Equals(c.Name, _firmName, StringComparison.OrdinalIgnoreCase));
                if (company == null) return;

                CompanyAddresses.Clear();
                _orphanWorkAddress = null;
                foreach (var address in company.Addresses)
                    CompanyAddresses.Add(address);

                await SyncSelectedWorkAddressFromDataAsync(allowOrphan: true);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeDetailsViewModel.LoadCompanyAddresses", ex);
            }
        }

        private void SyncSelectedWorkAddressFromData(bool allowOrphan)
        {
            _ = SyncSelectedWorkAddressFromDataAsync(allowOrphan);
        }

        private async Task SyncSelectedWorkAddressFromDataAsync(bool allowOrphan)
        {
            try
            {
                if (_orphanWorkAddress != null)
                {
                    CompanyAddresses.Remove(_orphanWorkAddress);
                    _orphanWorkAddress = null;
                }

                if (string.IsNullOrWhiteSpace(Data?.WorkAddressTag))
                {
                    _isSyncingSelectedWorkAddress = true;
                    SelectedWorkAddress = null;
                    _isSyncingSelectedWorkAddress = false;
                    return;
                }

                var matchedAddress = WorkAddressHelper.FindMatch(CompanyAddresses, Data.WorkAddressTag);
                if (matchedAddress == null && allowOrphan)
                {
                    _orphanWorkAddress = WorkAddressHelper.CreateOrphanFromTag(Data.WorkAddressTag);
                    CompanyAddresses.Insert(0, _orphanWorkAddress);
                    matchedAddress = _orphanWorkAddress;
                }

                if (matchedAddress == null)
                {
                    _isSyncingSelectedWorkAddress = true;
                    SelectedWorkAddress = null;
                    _isSyncingSelectedWorkAddress = false;
                    return;
                }

                var isOrphan = ReferenceEquals(matchedAddress, _orphanWorkAddress);
                var normalizedAddress = WorkAddressHelper.Format(matchedAddress);
                var shouldResave = !isOrphan
                    && !string.Equals(Data.WorkAddressTag, normalizedAddress, StringComparison.OrdinalIgnoreCase);
                var oldData = shouldResave
                    ? _employeeService.LoadEmployeeData(_employeeFolder)
                    : null;

                _isSyncingSelectedWorkAddress = true;
                SelectedWorkAddress = matchedAddress;
                _isSyncingSelectedWorkAddress = false;

                if (shouldResave)
                {
                    Data.WorkAddressTag = normalizedAddress;
                    OnPropertyChanged(nameof(Data));

                    if (_employeeService.SaveEmployeeData(_employeeFolder, Data) && oldData != null)
                    {
                        await _employeeService.RecordChanges(_employeeFolder, oldData, Data);
                        LogProfileChanges(oldData, Data);
                        InvalidateDetailCaches();
                        RaiseDataChanged();

                        if (TabIndex == 2)
                            EnsureHistoryLoaded();
                    }
                }
            }
            catch (Exception ex)
            {
                _isSyncingSelectedWorkAddress = false;
                LoggingService.LogError("EmployeeDetailsViewModel.SyncSelectedWorkAddressFromData", ex);
            }
        }

        private static string FormatWorkAddress(WorkAddress address) => WorkAddressHelper.Format(address);

        private string BuildPath(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return string.Empty;
            if (string.IsNullOrWhiteSpace(_employeeFolder)) return string.Empty;
            return Path.Combine(_employeeFolder, fileName);
        }

        private static bool IsPdf(string path)
        {
            return !string.IsNullOrEmpty(path) && Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        }

        private string BuildDocPreviewPath(string filePath, string baseName, CancellationToken token = default)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return string.Empty;

            if (!IsPdf(filePath))
                return filePath;

            try
            {
                _pdfPreviewTempFolder ??= Path.Combine(Path.GetTempPath(), "AC_DetPreview_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(_pdfPreviewTempFolder);
                token.ThrowIfCancellationRequested();

                var pages = _employeeService.RenderPdfPages(filePath, _pdfPreviewTempFolder, baseName, maxPages: 1);
                token.ThrowIfCancellationRequested();
                if (pages.Count == 0)
                {
                    LoggingService.LogWarning("EmployeeDetailsViewModel.BuildDocPreviewPath",
                        $"PDF preview generation returned no pages for '{filePath}'.");
                    return string.Empty;
                }

                return pages[0];
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.BuildDocPreviewPath", ex.Message);
                return string.Empty;
            }
        }

        private void StartPdfPreviewLoading(string? docType = null)
        {
            if (_isCleanedUp)
                return;

            _previewLoadCts?.Cancel();
            _previewLoadCts?.Dispose();
            _previewLoadCts = new CancellationTokenSource();
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            var token = _previewLoadCts.Token;
            var previewRequests = new List<(string DocType, string FilePath, string BaseName, Action<string> AssignPreview, Action<DocPreviewState> AssignState)>
            {
                ("passport", PassportFilePath, "det_pass", path => PassportPreviewPath = path, state => PassportPreviewState = state),
                ("visa", VisaFilePath, "det_visa", path => VisaPreviewPath = path, state => VisaPreviewState = state),
                ("passport_page2", PassportPage2FilePath, "det_pass2", path => PassportPage2PreviewPath = path, state => PassportPage2PreviewState = state),
                ("insurance", InsuranceFilePath, "det_ins", path => InsurancePreviewPath = path, state => InsurancePreviewState = state),
                ("work_permit", WorkPermitFilePath, "det_wp", path => WorkPermitPreviewPath = path, state => WorkPermitPreviewState = state)
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var request in previewRequests)
                    {
                        token.ThrowIfCancellationRequested();

                        if (!string.IsNullOrWhiteSpace(docType)
                            && !string.Equals(request.DocType, docType, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!IsPdf(request.FilePath) || !File.Exists(request.FilePath))
                            continue;

                        var previewPath = BuildDocPreviewPath(request.FilePath, request.BaseName, token);
                        token.ThrowIfCancellationRequested();

                        await dispatcher.InvokeAsync(() =>
                        {
                            if (_isCleanedUp || token.IsCancellationRequested)
                                return;

                            request.AssignPreview(previewPath);
                            request.AssignState(string.IsNullOrWhiteSpace(previewPath) ? DocPreviewState.Error : DocPreviewState.Ready);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }

        private void RebuildSinglePreview(string docType)
        {
            if (_isCleanedUp || string.IsNullOrWhiteSpace(docType))
                return;

            switch (docType)
            {
                case "passport":
                    if (!PassportIsPdf || string.IsNullOrWhiteSpace(PassportFilePath))
                        return;
                    PassportPreviewPath = string.Empty;
                    PassportPreviewState = DocPreviewState.Loading;
                    break;
                case "visa":
                    if (!VisaIsPdf || string.IsNullOrWhiteSpace(VisaFilePath))
                        return;
                    VisaPreviewPath = string.Empty;
                    VisaPreviewState = DocPreviewState.Loading;
                    break;
                case "passport_page2":
                    if (!PassportPage2IsPdf || string.IsNullOrWhiteSpace(PassportPage2FilePath))
                        return;
                    PassportPage2PreviewPath = string.Empty;
                    PassportPage2PreviewState = DocPreviewState.Loading;
                    break;
                case "insurance":
                    if (!InsuranceIsPdf || string.IsNullOrWhiteSpace(InsuranceFilePath))
                        return;
                    InsurancePreviewPath = string.Empty;
                    InsurancePreviewState = DocPreviewState.Loading;
                    break;
                case "work_permit":
                    if (!WorkPermitIsPdf || string.IsNullOrWhiteSpace(WorkPermitFilePath))
                        return;
                    WorkPermitPreviewPath = string.Empty;
                    WorkPermitPreviewState = DocPreviewState.Loading;
                    break;
                default:
                    return;
            }

            StartPdfPreviewLoading(docType);
        }

        private void CleanupPdfPreviews()
        {
            _previewLoadCts?.Cancel();
            _previewLoadCts?.Dispose();
            _previewLoadCts = null;

            if (!string.IsNullOrWhiteSpace(_pdfPreviewTempFolder) && Directory.Exists(_pdfPreviewTempFolder))
            {
                try
                {
                    Directory.Delete(_pdfPreviewTempFolder, true);
                }
                catch
                {
                }
            }

            _pdfPreviewTempFolder = null;
        }

        /// <summary>
        /// Stops background PDF preview work and releases temp files.
        /// Safe to call multiple times; parents must call this when discarding the profile VM
        /// without going through <see cref="RaiseRequestClose"/>.
        /// </summary>
        public void Cleanup()
        {
            if (_isCleanedUp)
                return;

            _isCleanedUp = true;
            CleanupPdfPreviews();
            PhotoFilePath = string.Empty;
            HasPhoto = false;
            PassportPreviewPath = string.Empty;
            VisaPreviewPath = string.Empty;
            PassportPage2PreviewPath = string.Empty;
            InsurancePreviewPath = string.Empty;
            WorkPermitPreviewPath = string.Empty;
            PassportPreviewState = DocPreviewState.Empty;
            VisaPreviewState = DocPreviewState.Empty;
            PassportPage2PreviewState = DocPreviewState.Empty;
            InsurancePreviewState = DocPreviewState.Empty;
            WorkPermitPreviewState = DocPreviewState.Empty;
            Converters.ImagePathConverter.InvalidateCacheForFolder(_employeeFolder);
        }

        /// <summary>
        /// Esc: close overlays first, then cancel edit modes, then leave the profile.
        /// </summary>
        public bool TryHandleEscape()
        {
            if (IsBusy)
                return true;

            if (IsDeleteEmployeeDialogOpen)
            {
                IsDeleteEmployeeDialogOpen = false;
                return true;
            }

            if (IsArchiveDialogOpen)
            {
                IsArchiveDialogOpen = false;
                return true;
            }

            if (IsExtendDialogOpen)
            {
                IsExtendDialogOpen = false;
                return true;
            }

            if (IsGenerateDialogOpen)
            {
                IsGenerateDialogOpen = false;
                return true;
            }

            if (IsAIValidationOpen)
            {
                IsAIValidationOpen = false;
                return true;
            }

            if (IsAddCustomDocOpen)
            {
                CloseCustomDocDialog();
                return true;
            }

            if (IsDocumentProfileEditorOpen)
            {
                IsDocumentProfileEditorOpen = false;
                return true;
            }

            if (IsDocumentPackageEditing)
            {
                CancelDocumentPackageEdit();
                return true;
            }

            if (IsEditMode)
            {
                CancelEdit();
                return true;
            }

            RaiseRequestClose();
            return true;
        }

        private void RaiseRequestClose()
        {
            SaveLayoutSettings();
            Cleanup();
            RequestClose?.Invoke();
        }

        private void RaiseDataChanged(bool requiresListReload = false)
        {
            DataChanged?.Invoke(new EmployeeDataChangedEventArgs
            {
                RequiresListReload = requiresListReload,
                FirmName = _firmName ?? string.Empty,
                EmployeeFolder = _employeeFolder ?? string.Empty,
                UniqueId = Data?.UniqueId ?? string.Empty
            });
        }

        public void SaveLayoutSettings()
        {
            var settingsService = _appSettingsService;
            settingsService.Settings.EmployeeDetailsLastTabIndex = Math.Clamp(TabIndex, 0, 4);
            settingsService.SaveSettings();
        }

        private void OpenFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.OpenFile", $"File not found: {path}");
                StatusMessage = Res("MsgFileNotFound");
                return;
            }
            try
            {
                ServerExplorer.OpenFile(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeDetailsViewModel.OpenFile", ex);
                StatusMessage = Res("MsgOpenFileFail");
            }
        }

        private void OpenAIValidationSource(AIFieldCheckItem item)
        {
            var path = ResolveAIValidationSourcePath(item);
            if (string.IsNullOrWhiteSpace(path))
                return;

            OpenFile(path);
        }

        private bool CanOpenAIValidationSource(AIFieldCheckItem item)
        {
            var path = ResolveAIValidationSourcePath(item);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        private string ResolveAIValidationSourcePath(AIFieldCheckItem item)
        {
            if (item == null)
                return string.Empty;

            return item.SourceDocument switch
            {
                "passport" => PassportFilePath,
                "visa" => VisaFilePath,
                "passport2" => SecondaryDocumentFilePath,
                "id_card_back" => SecondaryDocumentFilePath,
                "insurance" => InsuranceFilePath,
                "permit" => WorkPermitFilePath,
                "cross-check" => ResolveCrossCheckSourcePath(item),
                _ => string.Empty
            };
        }

        private string ResolveCrossCheckSourcePath(AIFieldCheckItem item)
        {
            var key = item.FieldKey ?? string.Empty;
            if (key.Contains("insurance", StringComparison.OrdinalIgnoreCase))
                return InsuranceFilePath;

            if (key.Contains("permit", StringComparison.OrdinalIgnoreCase))
                return WorkPermitFilePath;

            if (key.Contains("visa", StringComparison.OrdinalIgnoreCase))
                return SecondaryDocumentFilePath;

            return PassportFilePath;
        }

        private EmployeeData LoadInitialEmployeeData()
        {
            if (!EnsureEmployeeFolderAvailable("EmployeeDetailsViewModel.LoadInitialEmployeeData", notifyUser: true))
                return new EmployeeData();

            var data = _employeeService.LoadEmployeeData(_employeeFolder);
            if (data != null)
            {
                NormalizeInsuranceCompanyFields(data);
                NormalizeEducationFields(data);
                return data;
            }

            LoggingService.LogWarning("EmployeeDetailsViewModel.LoadInitialEmployeeData",
                $"Employee profile could not be loaded from {_employeeFolder}");
            NotifyProfileUnavailable(Res("MsgEmployeeProfileMissing"));
            return new EmployeeData();
        }

        private void NormalizeInsuranceCompanyFields()
        {
            NormalizeInsuranceCompanyFields(Data);
        }

        private void NormalizeInsuranceCompanyFields(EmployeeData data)
        {
            var option = InsuranceCompanyNormalizer.Normalize(
                data.InsuranceCompanyShort,
                shortName: data.InsuranceCompanyShort,
                fullName: data.InsuranceCompanyFull);

            if (option != null)
            {
                data.InsuranceCompanyShort = option.ShortName;
                data.InsuranceCompanyFull = option.FullName;
            }

            _isInitializingSelectedInsuranceCompany = true;
            try
            {
                SelectedInsuranceCompany = option;
            }
            finally
            {
                _isInitializingSelectedInsuranceCompany = false;
            }

            OnPropertyChanged(nameof(InsuranceCompanyFullDisplay));
        }

        private void NormalizeEducationFields()
        {
            NormalizeEducationFields(Data);
        }

        private void NormalizeEducationFields(EmployeeData data)
        {
            data.HighestEducationCode = EducationCatalog.NormalizeCode(data.HighestEducationCode);

            _isInitializingSelectedEducationOption = true;
            try
            {
                SelectedEducationOption = EducationCatalog.FindByCode(data.HighestEducationCode);
            }
            finally
            {
                _isInitializingSelectedEducationOption = false;
            }

            OnPropertyChanged(nameof(HighestEducationDisplay));
        }

        private void NormalizeDocumentProfileFields()
        {
            NormalizeDocumentProfileFields(Data);
        }

        private void NormalizeDocumentProfileFields(EmployeeData data)
        {
            var option = DocumentProfileOptions.FirstOrDefault(o =>
                string.Equals(o.Key, data.DocumentProfileType, StringComparison.OrdinalIgnoreCase))
                ?? DocumentProfileOptions.FirstOrDefault(o =>
                    string.Equals(o.Key, DeriveDocumentProfileKey(data), StringComparison.OrdinalIgnoreCase))
                ?? DocumentProfileOptions.First();

            data.DocumentProfileType = option.Key;
            data.EmployeeType = option.EmployeeType;
            data.EuDocumentType = option.EuDocumentType;
            data.VisaDocType = option.VisaDocType;

            _isUpdatingDocumentProfileFlags = true;
            try
            {
                ProfileHasInsurance = option.RequiresInsurance;
                ProfileHasVisa = option.RequiresVisa;
                ProfileHasWorkPermit = option.RequiresWorkPermit;
                ProfileHasPassportPage2 = option.RequiresPassportPage2;
                ProfileIsIdCardDocument = string.Equals(option.EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase);
                ProfileVisaIsIdCard = string.Equals(option.VisaDocType, "id_card", StringComparison.OrdinalIgnoreCase);

                _isInitializingSelectedDocumentProfileOption = true;
                SelectedDocumentProfileOption = option;
            }
            finally
            {
                _isInitializingSelectedDocumentProfileOption = false;
                _isUpdatingDocumentProfileFlags = false;
            }

            NotifyDocumentProfileStateChanged();
            NotifyDocumentProfileFlagStateChanged();
        }

        private string DeriveDocumentProfileKey(EmployeeData data)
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

        private void ApplyDocumentProfileOption(DocumentProfileOption option)
        {
            Data.DocumentProfileType = option.Key;
            Data.EmployeeType = option.EmployeeType;
            Data.EuDocumentType = option.EuDocumentType;
            Data.VisaDocType = option.VisaDocType;
            SetDocumentProfileFlagsFromOption(option);
            NotifyDocumentProfileStateChanged();
        }

        private void ApplyDocumentProfileFlags()
        {
            if (_isUpdatingDocumentProfileFlags)
                return;

            _isUpdatingDocumentProfileFlags = true;
            try
            {
                if (ProfileHasWorkPermit)
                {
                    _profileHasVisa = true;
                    _profileHasInsurance = true;
                }

                if (ProfileHasVisa)
                    _profileHasInsurance = true;

                if (ProfileIsIdCardDocument)
                    _profileHasInsurance = true;

                var option = ResolveDocumentProfileOptionFromFlags();
                Data.DocumentProfileType = option.Key;
                Data.EmployeeType = option.EmployeeType;
                Data.EuDocumentType = option.EuDocumentType;
                Data.VisaDocType = option.VisaDocType;

                _isInitializingSelectedDocumentProfileOption = true;
                SelectedDocumentProfileOption = option;
            }
            finally
            {
                _isInitializingSelectedDocumentProfileOption = false;
                _isUpdatingDocumentProfileFlags = false;
            }

            NotifyDocumentProfileFlagStateChanged();
            NotifyDocumentProfileStateChanged();
            OnPropertyChanged(nameof(Data));
        }

        private DocumentProfileOption ResolveDocumentProfileOptionFromFlags()
        {
            var key = BuildDocumentProfileKeyFromFlags();
            return DocumentProfileOptions.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))
                ?? DocumentProfileOptions.First();
        }

        private string BuildDocumentProfileKeyFromFlags()
        {
            if (ProfileHasWorkPermit)
                return "passport_visa_work_permit_insurance";
            if (ProfileHasVisa)
                return ProfileVisaIsIdCard ? "passport_visa_id_card_insurance" : "passport_visa_insurance";
            if (ProfileIsIdCardDocument)
                return ProfileHasPassportPage2 ? "eu_id_card_page2_insurance" : "eu_id_card_insurance";
            if (ProfileHasInsurance)
                return ProfileHasPassportPage2 ? "passport_page2_insurance" : "passport_insurance";
            return ProfileHasPassportPage2 ? "passport_page2" : "passport_only";
        }

        private void SetDocumentProfileFlagsFromOption(DocumentProfileOption option)
        {
            _isUpdatingDocumentProfileFlags = true;
            try
            {
                ProfileHasInsurance = option.RequiresInsurance;
                ProfileHasVisa = option.RequiresVisa;
                ProfileHasWorkPermit = option.RequiresWorkPermit;
                ProfileHasPassportPage2 = option.RequiresPassportPage2;
                ProfileIsIdCardDocument = string.Equals(option.EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase);
                ProfileVisaIsIdCard = string.Equals(option.VisaDocType, "id_card", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                _isUpdatingDocumentProfileFlags = false;
            }

            NotifyDocumentProfileFlagStateChanged();
        }

        private void NotifyDocumentProfileStateChanged()
        {
            OnPropertyChanged(nameof(RequiresSecondaryDocument));
            OnPropertyChanged(nameof(UsesPassportPage2SecondaryDocument));
            OnPropertyChanged(nameof(IsWorkPermitType));
            OnPropertyChanged(nameof(IsEuIdCardEmployee));
            OnPropertyChanged(nameof(HasPassportPage2SecondaryDocument));
            OnPropertyChanged(nameof(ShowVisaDocumentCard));
            OnPropertyChanged(nameof(ShowIdCardSecondSideCard));
            OnPropertyChanged(nameof(SecondaryDocumentDisplayName));
            OnPropertyChanged(nameof(HasSecondaryDocument));
            OnPropertyChanged(nameof(HasSecondaryDocumentFile));
            OnPropertyChanged(nameof(SecondaryDocumentFilePath));
            OnPropertyChanged(nameof(SecondaryDocumentPreviewPath));
            OnPropertyChanged(nameof(SecondaryDocumentPreviewState));
            OnPropertyChanged(nameof(SecondaryDocumentNumberLabel));
            OnPropertyChanged(nameof(SecondaryDocumentAuthorityLabel));
            OnPropertyChanged(nameof(SecondaryDocumentExpiryLabel));
            OnPropertyChanged(nameof(SecondaryDocumentRetryPreviewKey));
            OnPropertyChanged(nameof(SecondaryDocumentAIValidationKey));
            OnPropertyChanged(nameof(SecondaryDocumentSourceDocumentKey));
        }

        private void NotifyDocumentProfileFlagStateChanged()
        {
            OnPropertyChanged(nameof(ProfileHasInsurance));
            OnPropertyChanged(nameof(ProfileHasVisa));
            OnPropertyChanged(nameof(ProfileHasWorkPermit));
            OnPropertyChanged(nameof(ProfileHasPassportPage2));
            OnPropertyChanged(nameof(ProfileIsPassportDocument));
            OnPropertyChanged(nameof(ProfileIsIdCardDocument));
            OnPropertyChanged(nameof(ProfileSecondDocumentLabel));
            OnPropertyChanged(nameof(ProfileVisaIsSticker));
            OnPropertyChanged(nameof(ProfileVisaIsIdCard));
        }

        private bool EnsureEmployeeFolderAvailable(string source, bool notifyUser = false)
        {
            if (!string.IsNullOrWhiteSpace(_employeeFolder) && Directory.Exists(_employeeFolder))
                return true;

            _profileUnavailable = true;
            ClearDocumentState();
            LoggingService.LogWarning(source, $"Employee folder not found: {_employeeFolder}");
            StatusMessage = Res("MsgEmployeeFolderMissing");
            if (notifyUser)
                NotifyProfileUnavailable(StatusMessage);
            return false;
        }

        private void NotifyProfileUnavailable(string message)
        {
            if (_profileUnavailableNotified || string.IsNullOrWhiteSpace(message))
                return;

            _profileUnavailableNotified = true;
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

        private void ScheduleProfileClose()
        {
            if (_profileCloseScheduled)
                return;

            _profileCloseScheduled = true;
            Application.Current?.Dispatcher?.BeginInvoke(new Action(RaiseRequestClose));
        }

        private string ResolveDocumentPath(string fileName, string documentLabel)
        {
            var path = BuildPath(fileName);
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            if (File.Exists(path))
                return path;

            LoggingService.LogWarning("EmployeeDetailsViewModel.ResolveDocumentPath",
                $"Missing {documentLabel} file for {_employeeFolder}: {path}");
            return string.Empty;
        }

        private void ClearDocumentState()
        {
            CleanupPdfPreviews();
            PassportFilePath = string.Empty;
            VisaFilePath = string.Empty;
            PassportPage2FilePath = string.Empty;
            InsuranceFilePath = string.Empty;
            PhotoFilePath = string.Empty;
            WorkPermitFilePath = string.Empty;
            PassportPreviewPath = string.Empty;
            VisaPreviewPath = string.Empty;
            PassportPage2PreviewPath = string.Empty;
            InsurancePreviewPath = string.Empty;
            WorkPermitPreviewPath = string.Empty;
            HasPassport = false;
            HasVisa = false;
            HasPassportPage2 = false;
            HasInsurance = false;
            HasPhoto = false;
            HasWorkPermit = false;
            PassportIsPdf = false;
            VisaIsPdf = false;
            PassportPage2IsPdf = false;
            InsuranceIsPdf = false;
            WorkPermitIsPdf = false;
            PassportPreviewState = DocPreviewState.Empty;
            VisaPreviewState = DocPreviewState.Empty;
            PassportPage2PreviewState = DocPreviewState.Empty;
            InsurancePreviewState = DocPreviewState.Empty;
            WorkPermitPreviewState = DocPreviewState.Empty;
            NotifyDocumentEditButtons();
        }

        private async Task RunAIValidationAsync()
        {
            try
            {
                var geminiService = _geminiApiService;
                if (geminiService == null || !geminiService.IsConfigured)
                {
                    AIValidationResult = Res("AIChatNoModel");
                    IsAIValidationOpen = true;
                    return;
                }

                IsAIValidating = true;
                AIValidationResult = Res("AIChatThinking");
                AIValidationItems.Clear();
                RaiseAIValidationCollectionsChanged();
                IsAIValidationOpen = true;

                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var passportData = await ScanDocumentAsync(geminiService, HasPassport, PassportFilePath, PassportIsPdf,
                    Data.EmployeeType == "eu_citizen" && Data.EuDocumentType == "id_card" ? "id_card" : "passport", cts.Token);
                var visaData = await ScanDocumentAsync(
                    geminiService,
                    HasSecondaryDocument,
                    SecondaryDocumentFilePath,
                    IsPdf(SecondaryDocumentFilePath),
                    SecondaryDocumentAIValidationKey,
                    cts.Token);
                var insuranceData = await ScanDocumentAsync(geminiService, HasInsurance, InsuranceFilePath, InsuranceIsPdf, "insurance", cts.Token);
                var permitData = await ScanDocumentAsync(geminiService, HasWorkPermit, WorkPermitFilePath, WorkPermitIsPdf, "permit", cts.Token);
                BuildAIValidationItems(passportData, visaData, insuranceData, permitData);

                var d = Data;
                var context = $@"Employee data to validate:
- Full Name: {d.FirstName} {d.LastName}
- Birth Date: {d.BirthDate}
- Employee Type: {d.EmployeeType}, EU document: {d.EuDocumentType} (visa = needs visa, eu_citizen = EU citizen, work_permit = needs work permit)
- Gender: {d.Gender}
- Personal number: {d.RodneCislo}
- Passport Number: {d.PassportNumber}, Authority: {d.PassportAuthority}, City: {d.PassportCity}, Country: {d.PassportCountry}, Citizenship: {d.Citizenship}, Issuing Country: {d.IssuingCountry}, Expiry: {d.PassportExpiry}
- Visa Number: {d.VisaNumber}, Authority: {d.VisaAuthority}, Type: {d.VisaType}, Start/Valid From: {d.VisaStartDate}, Expiry: {d.VisaExpiry}
- Insurance: {d.InsuranceCompanyShort}, Number: {d.InsuranceNumber}, Expiry: {d.InsuranceExpiry}
- Work Permit: Name={d.WorkPermitName}, Number={d.WorkPermitNumber}, Type={d.WorkPermitType}, Authority={d.WorkPermitAuthority}, Expiry={d.WorkPermitExpiry}
- Position (CZ-ISCO tag): {d.PositionTag}, Position Number: {d.PositionNumber}
- Work Address Tag: {d.WorkAddressTag}
- Local Address: {d.AddressLocal.Street} {d.AddressLocal.Number}, {d.AddressLocal.City}, {d.AddressLocal.Zip}
- Abroad Address: {d.AddressAbroad.Street} {d.AddressAbroad.Number}, {d.AddressAbroad.City}, {d.AddressAbroad.Zip}
- Monthly Salary Brutto: {d.MonthlySalaryBrutto} CZK, Hourly: {d.HourlySalary} CZK
- Contract Type: {d.ContractType}, Start: {d.StartDate}, End: {d.EndDate}
- Phone: {d.Phone}, Email: {d.Email}
- Has Passport file: {HasPassport}, Has Visa file: {HasVisa}, Has Insurance file: {HasInsurance}, Has Photo: {HasPhoto}, Has Work Permit file: {HasWorkPermit}
- Company: {_firmName}";

                var systemPrompt = @"You are an expert validator for a Czech employment agency (agentura práce). 
Validate the employee data and find errors, warnings, and missing fields.

Check:
1. Birth date — is the person at least 18? Is the format valid (dd.MM.yyyy)?
2. Passport — does the number format match the country? Is it expired or expiring soon?
3. Visa / Work Permit logic:
   - For 'visa' type: visa document MUST be present.
   - For 'work_permit' type: work permit document MUST be present.
   - For 'eu_citizen' type: neither visa nor work permit is required.
   - If WorkPermitName is 'Polska obcanka', 'Rumunska obcanka', 'Ceska obcanka', or 'Slovenska obcanka', that text is the name of the EU citizen identity card, not a work permit. Do not ask for a work permit file, number, or expiry. A Polish Dowód osobisty uses PESEL (11 digits) as the personal number, and the birth city, birth country, and issuing authority are on the back of the card. A Czech občanský průkaz uses rodné číslo (YYMMDD/XXX or YYMMDD/XXXX) and the issuing authority on the back; Trvalý pobyt above the home address on that back is the address heading. A Slovak občiansky preukaz uses the same rodné číslo on the front, and Trvalý pobyt above the address on the back is the address heading. A foreigner's Czech residence card with Druh pobytu still uses Trvalý pobyt or Přechodný pobyt as the permit name.
   - IMPORTANT: If EmployeeType='visa' and WorkPermitName='Dočasná ochrana' — this means the D-visa (D/DO/667 etc.) was issued BASED ON temporary protection (Dočasná ochrana). This is NOT a separate work permit! The 'Dočasná ochrana' is the legal basis for the visa, not an additional document. In this case:
     * Work Permit FILE is NOT required — do NOT flag 'Has Work Permit file: False' as an error
     * Work Permit Number/Expiry being empty is NORMAL — do NOT flag it
     * There is NO conflict between having a D-visa and 'Dočasná ochrana' — they go together
     * The visa itself already grants the right to work
   - Similarly, if WorkPermitName='Strpění' with a D/VS or D/SD visa, the same logic applies.
4. Insurance — is it present and not expired?
5. CZ-ISCO position code — does PositionTag look like a valid Czech job classification?
6. Addresses:
   - 'Local Address' is the employee's HOME address in their country of citizenship (e.g. Ukraine for Ukrainians). It can be in any country and any language — this is NORMAL.
   - 'Abroad Address' is where the employee LIVES while working abroad (usually Czech Republic, but can be any foreign country). Check if this address looks valid: city should exist, PSC (zip) should be 5 digits for Czech addresses, street name should be in Latin script.
   - Do NOT flag 'Abroad Address' as wrong just because it is a Czech address — that IS the expected behavior for foreign workers.
   - If an address has spelling errors in Latin transliteration, suggest the correct Latin spelling.
7. Salary — is it reasonable for Czech Republic (minimum wage ~18900 CZK/month brutto)?
8. Missing documents — photo, passport file, insurance file should exist
9. Phone/email format
10. Dates consistency (start date, contract sign date, expiry dates)

Respond in " + GetUILanguageName() + @". Use text markers for severity (NEVER use emoji — they won't render):
[!!!] Error (critical issue)
[!] Warning (should review)  
[OK] Field is fine

Format: one line per check. Be concise. At the end, give a summary score like 'Score: 8/10'.";

                var result = await geminiService.ChatAsync(context, systemPrompt, cts.Token);
                if (GeminiApiService.IsTimeoutResponse(result))
                {
                    AIValidationResult = Res("AIChatTimeout");
                    return;
                }

                if (GeminiApiService.IsNetworkErrorResponse(result))
                {
                    AIValidationResult = Res("AIChatNetworkError");
                    return;
                }

                AIValidationResult = result;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeeDetailsViewModel.RunAIValidation", ex);
                AIValidationResult = $"Error: {ex.Message}";
            }
            finally
            {
                IsAIValidating = false;
            }
        }

        private string GetUILanguageName()
        {
            var code = _appSettingsService.Settings.LanguageCode ?? "uk";
            return code switch
            {
                "en" => "English",
                "cs" => "Czech (čeština)",
                "ru" => "Russian",
                _ => "Ukrainian"
            };
        }

        private async Task<Dictionary<string, string>> ScanDocumentAsync(
            GeminiApiService geminiService,
            bool hasFile,
            string filePath,
            bool isPdf,
            string docKey,
            CancellationToken cancellationToken)
        {
            var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!hasFile || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return extracted;

            var prompt = AIScanPrompts.GetPrompt(docKey);
            var result = isPdf
                ? await geminiService.ChatWithFileAsync(filePath, prompt, ct: cancellationToken)
                : await geminiService.ChatWithImageAsync(filePath, prompt, ct: cancellationToken);

            if (GeminiApiService.IsFailureResponse(result))
                return extracted;

            var parsed = AIScanPrompts.ValidateAndCleanParsedFields(docKey, AIScanPrompts.ParseResponse(result));
            foreach (var kv in parsed)
                extracted[kv.Key] = kv.Value;

            return extracted;
        }

        private void BuildAIValidationItems(
            Dictionary<string, string> passportData,
            Dictionary<string, string> visaData,
            Dictionary<string, string> insuranceData,
            Dictionary<string, string> permitData)
        {
            var items = new List<AIFieldCheckItem>();
            BuildDocumentKindItems(items, IsEuIdCardEmployee ? "id_card" : "passport", passportData);
            BuildDocumentKindItems(items, SecondaryDocumentSourceDocumentKey, visaData);
            BuildDocumentKindItems(items, "insurance", insuranceData);
            BuildDocumentKindItems(items, "permit", permitData);
            BuildFieldComparisonItems(items, passportData, visaData, insuranceData, permitData);
            BuildOwnershipItems(items, visaData, insuranceData, permitData);
            BuildCrossDocumentItems(items, passportData, visaData, insuranceData, permitData);

            AIValidationItems = new ObservableCollection<AIFieldCheckItem>(items);
            RaiseAIValidationCollectionsChanged();
        }

        private void BuildDocumentKindItems(
            List<AIFieldCheckItem> items,
            string expectedDocKey,
            Dictionary<string, string> docData)
        {
            var kind = AIScanPrompts.GetDocumentKind(docData);
            if (string.IsNullOrWhiteSpace(kind) || AIScanPrompts.IsDocumentKindCompatible(expectedDocKey, docData))
                return;

            items.Add(new AIFieldCheckItem
            {
                FieldKey = $"_document_kind_{expectedDocKey}",
                FieldDisplayName = Res("AIValidationDocumentKindTitle") ?? "Document type",
                SourceDocument = expectedDocKey,
                SourceDocumentDisplay = GetSourceDocumentDisplayName(expectedDocKey),
                CurrentValue = GetSourceDocumentDisplayName(expectedDocKey),
                SuggestedValue = kind,
                Severity = "warning",
                Message = string.Format(
                    Res("AIValidationDocumentKindMismatchMessage") ?? "AI recognized a different document type: {0}",
                    kind),
                CanAutofill = false
            });
        }

        private void BuildFieldComparisonItems(
            List<AIFieldCheckItem> items,
            Dictionary<string, string> passportData,
            Dictionary<string, string> visaData,
            Dictionary<string, string> insuranceData,
            Dictionary<string, string> permitData)
        {
            bool PreferBack(string fieldKey)
            {
                // On the second page of a passport and on a residence card the Czech birth number is printed, in the passport it often is not.
                if (fieldKey == "RodneCislo" && !IsEuIdCardEmployee)
                    return !TryGetNonEmpty(passportData, fieldKey, out _) && TryGetNonEmpty(visaData, fieldKey, out _);

                if (!IsEuIdCardEmployee || !TryGetNonEmpty(visaData, fieldKey, out var backValue))
                    return false;

                if (fieldKey == "RodneCislo"
                    && TryGetNonEmpty(passportData, fieldKey, out _)
                    && !System.Text.RegularExpressions.Regex.IsMatch(
                        System.Text.RegularExpressions.Regex.Replace(backValue, @"\s+", string.Empty),
                        @"^\d{11}$"))
                    return false;

                return fieldKey is "PassportAuthority" or "PassportCity" or "PassportCountry" or "RodneCislo" or "WorkPermitName";
            }

            Dictionary<string, string> GetPassportFieldSource(string fieldKey)
            {
                return PreferBack(fieldKey) ? visaData : passportData;
            }

            string GetPassportFieldSourceKey(string fieldKey)
            {
                return PreferBack(fieldKey) ? SecondaryDocumentSourceDocumentKey : "passport";
            }

            CompareAIField(items, GetPassportFieldSource("PassportNumber"), "PassportNumber", Data.PassportNumber, Res("HistFieldPassportNum") ?? "Passport Number", GetPassportFieldSourceKey("PassportNumber"));
            CompareAIField(items, GetPassportFieldSource("PassportExpiry"), "PassportExpiry", Data.PassportExpiry, Res("HistFieldPassportExp") ?? "Passport Expiry", GetPassportFieldSourceKey("PassportExpiry"));
            CompareAIField(items, GetPassportFieldSource("PassportAuthority"), "PassportAuthority", Data.PassportAuthority, Res("HistFieldPassportAuthority") ?? "Passport Authority", GetPassportFieldSourceKey("PassportAuthority"));
            CompareAIField(items, GetPassportFieldSource("PassportCity"), "PassportCity", Data.PassportCity, Res("HistFieldPassportCity") ?? "Passport City", GetPassportFieldSourceKey("PassportCity"));
            CompareAIField(items, GetPassportFieldSource("PassportCountry"), "PassportCountry", Data.PassportCountry, Res("HistFieldPassportCountry") ?? "Passport Country", GetPassportFieldSourceKey("PassportCountry"));
            CompareAIField(items, passportData, "Citizenship", Data.Citizenship, Res("HistFieldCitizenship") ?? "Citizenship", "passport");
            CompareAIField(items, passportData, "IssuingCountry", Data.IssuingCountry, Res("HistFieldIssuingCountry") ?? "Issuing Country", "passport");
            CompareAIField(items, GetPassportFieldSource("RodneCislo"), "RodneCislo", Data.HasRodneCisloData ? Data.RodneCislo : string.Empty, Res("HistFieldRodneCislo") ?? "Personal identification number", GetPassportFieldSourceKey("RodneCislo"));
            CompareAIField(items, GetPassportFieldSource("WorkPermitName"), "WorkPermitName", Data.WorkPermitName, Res("HistFieldWorkPermitName") ?? "Document name", GetPassportFieldSourceKey("WorkPermitName"));
            CompareAIGender(items, passportData);

            CompareAIField(items, visaData, "VisaNumber", Data.VisaNumber, Res("HistFieldVisaNum") ?? "Visa Number", SecondaryDocumentSourceDocumentKey);
            if (ShowVisaDocumentCard)
                CompareAIField(items, visaData, "VisaStartDate", Data.VisaStartDate, Res("HistFieldVisaStartDate") ?? "Visa Start Date", SecondaryDocumentSourceDocumentKey);
            CompareAIField(items, visaData, "VisaExpiry", Data.VisaExpiry, Res("HistFieldVisaExp") ?? "Visa Expiry", SecondaryDocumentSourceDocumentKey);
            CompareAIField(items, visaData, "VisaAuthority", Data.VisaAuthority, Res("HistFieldVisaAuthority") ?? "Visa Authority", SecondaryDocumentSourceDocumentKey);
            if (!IsEuIdCardEmployee)
                CompareAIField(items, visaData, "VisaType", Data.VisaType, Res("HistFieldVisaType") ?? "Visa Type", SecondaryDocumentSourceDocumentKey);

            CompareAIField(items, insuranceData, "InsuranceCompanyShort", Data.InsuranceCompanyShort, Res("HistFieldInsCompany") ?? "Insurance Company", "insurance");
            CompareAIField(items, insuranceData, "InsuranceCompanyFull", Data.InsuranceCompanyFull, Res("HistFieldInsCompanyFull") ?? "Insurance Company Full", "insurance");
            CompareAIField(items, insuranceData, "InsuranceNumber", Data.InsuranceNumber, Res("HistFieldInsNum") ?? "Insurance Number", "insurance");
            CompareAIField(items, insuranceData, "InsuranceExpiry", Data.InsuranceExpiry, Res("HistFieldInsExp") ?? "Insurance Expiry", "insurance");

            CompareAIField(items, permitData, "WorkPermitNumber", Data.WorkPermitNumber, Res("DetWpNumber") ?? "Work Permit Number", "permit");
            CompareAIField(items, permitData, "WorkPermitExpiry", Data.WorkPermitExpiry, Res("DetWpExpiry") ?? "Work Permit Expiry", "permit");
            CompareAIField(items, permitData, "WorkPermitIssueDate", Data.WorkPermitIssueDate, Res("DetWpIssueDate") ?? "Work Permit Issue Date", "permit");
            CompareAIField(items, permitData, "WorkPermitAuthority", Data.WorkPermitAuthority, Res("DetWpAuthority") ?? "Work Permit Authority", "permit");
        }

        private void BuildOwnershipItems(
            List<AIFieldCheckItem> items,
            Dictionary<string, string> visaData,
            Dictionary<string, string> insuranceData,
            Dictionary<string, string> permitData)
        {
            CheckDocumentOwnership(items, SecondaryDocumentSourceDocumentKey, Res("AIValidationVisaOwnershipTitle") ?? "Visa ownership", visaData, allowBirthDateOnlyError: true);
            CheckDocumentOwnership(items, "insurance", Res("AIValidationInsuranceOwnershipTitle") ?? "Insurance ownership", insuranceData, allowBirthDateOnlyError: false);
            CheckDocumentOwnership(items, "permit", Res("AIValidationPermitOwnershipTitle") ?? "Work permit ownership", permitData, allowBirthDateOnlyError: true);
        }

        private void CheckDocumentOwnership(
            List<AIFieldCheckItem> items,
            string sourceDocument,
            string displayName,
            Dictionary<string, string> docData,
            bool allowBirthDateOnlyError)
        {
            if (docData.Count == 0)
                return;

            var details = new List<string>();
            var strongMismatches = 0;
            var hasBirthDateMismatch = false;
            var hasFirstName = TryGetNonEmpty(docData, "FirstName", out var firstName);
            var hasLastName = TryGetNonEmpty(docData, "LastName", out var lastName);
            var isSwappedNameMatch = hasFirstName
                && hasLastName
                && NamesMatch(firstName, Data.LastName)
                && NamesMatch(lastName, Data.FirstName);

            if (hasFirstName && !NamesMatch(firstName, Data.FirstName) && !isSwappedNameMatch)
            {
                strongMismatches++;
                details.Add($"FirstName: {firstName} vs {Data.FirstName}");
            }

            if (hasLastName && !NamesMatch(lastName, Data.LastName) && !isSwappedNameMatch)
            {
                strongMismatches++;
                details.Add($"LastName: {lastName} vs {Data.LastName}");
            }

            if (TryGetNonEmpty(docData, "BirthDate", out var birthDate) && !ValuesMatch("BirthDate", Data.BirthDate, birthDate))
            {
                hasBirthDateMismatch = true;
                details.Add($"BirthDate: {birthDate} vs {Data.BirthDate}");
            }

            var mismatchCount = strongMismatches + (hasBirthDateMismatch ? 1 : 0);
            if (mismatchCount == 0)
                return;

            var severity = mismatchCount >= 2 || (allowBirthDateOnlyError && strongMismatches >= 1 && hasBirthDateMismatch)
                ? "error"
                : "warning";

            if (!allowBirthDateOnlyError && strongMismatches == 0 && hasBirthDateMismatch)
                severity = "warning";

            items.Add(new AIFieldCheckItem
            {
                FieldKey = $"_ownership_{sourceDocument}",
                FieldDisplayName = displayName,
                SourceDocument = sourceDocument,
                SourceDocumentDisplay = GetSourceDocumentDisplayName(sourceDocument),
                Severity = severity,
                Message = string.Join("; ", details),
                CanAutofill = false
            });
        }

        private void BuildCrossDocumentItems(
            List<AIFieldCheckItem> items,
            Dictionary<string, string> passportData,
            Dictionary<string, string> visaData,
            Dictionary<string, string> insuranceData,
            Dictionary<string, string> permitData)
        {
            AddCrossDocumentMismatch(
                items,
                "PassportNumber",
                passportData,
                visaData,
                "_cross_visa_passport_number",
                Res("AIValidationCrossVisaPassportTitle") ?? "Visa vs passport",
                Res("AIValidationCrossPassportNumberMessage") ?? "Passport number on visa does not match passport");

            AddCrossDocumentMismatch(
                items,
                "BirthDate",
                passportData,
                insuranceData,
                "_cross_insurance_passport_birth",
                Res("AIValidationCrossInsurancePassportTitle") ?? "Insurance vs passport",
                Res("AIValidationCrossBirthDateMessage") ?? "Birth date on insurance does not match passport",
                severityOverride: "warning");

            AddCrossDocumentIdentityCheck(
                items,
                passportData,
                visaData,
                "passport",
                SecondaryDocumentSourceDocumentKey,
                Res("AIValidationCrossVisaPassportIdentityTitle") ?? "Visa identity vs passport");

            AddCrossDocumentIdentityCheck(
                items,
                passportData,
                insuranceData,
                "passport",
                "insurance",
                Res("AIValidationCrossInsurancePassportIdentityTitle") ?? "Insurance identity vs passport",
                birthDateSeverity: "warning");

            AddCrossDocumentIdentityCheck(
                items,
                passportData,
                permitData,
                "passport",
                "permit",
                Res("AIValidationCrossPermitPassportIdentityTitle") ?? "Work permit identity vs passport");
        }

        private void AddCrossDocumentMismatch(
            List<AIFieldCheckItem> items,
            string fieldKey,
            Dictionary<string, string> leftDoc,
            Dictionary<string, string> rightDoc,
            string itemKey,
            string displayName,
            string messagePrefix,
            string severityOverride = "error")
        {
            if (!TryGetNonEmpty(leftDoc, fieldKey, out var leftValue) || !TryGetNonEmpty(rightDoc, fieldKey, out var rightValue))
                return;

            if (LooksLikeVisaNumberUsedAsPassportNumber(fieldKey, rightDoc, rightValue))
                return;

            if (ValuesMatch(fieldKey, leftValue, rightValue))
                return;

            items.Add(new AIFieldCheckItem
            {
                FieldKey = itemKey,
                FieldDisplayName = displayName,
                SourceDocument = "cross-check",
                SourceDocumentDisplay = GetSourceDocumentDisplayName("cross-check"),
                CurrentValue = leftValue,
                SuggestedValue = rightValue,
                Severity = severityOverride,
                Message = $"{messagePrefix}: {leftValue} vs {rightValue}",
                CanAutofill = false
            });
        }

        private void AddCrossDocumentIdentityCheck(
            List<AIFieldCheckItem> items,
            Dictionary<string, string> leftDoc,
            Dictionary<string, string> rightDoc,
            string leftDocKey,
            string rightDocKey,
            string displayName,
            string birthDateSeverity = "error")
        {
            if (leftDoc.Count == 0 || rightDoc.Count == 0)
                return;

            var details = new List<string>();
            var mismatchCount = 0;
            var hasLeftFirstName = TryGetNonEmpty(leftDoc, "FirstName", out var leftFirstName);
            var hasRightFirstName = TryGetNonEmpty(rightDoc, "FirstName", out var rightFirstName);
            var hasLeftLastName = TryGetNonEmpty(leftDoc, "LastName", out var leftLastName);
            var hasRightLastName = TryGetNonEmpty(rightDoc, "LastName", out var rightLastName);
            var isSwappedNameMatch = hasLeftFirstName
                && hasRightFirstName
                && hasLeftLastName
                && hasRightLastName
                && NamesMatch(leftFirstName, rightLastName)
                && NamesMatch(leftLastName, rightFirstName);

            if (hasLeftFirstName
                && hasRightFirstName
                && !NamesMatch(leftFirstName, rightFirstName)
                && !isSwappedNameMatch)
            {
                mismatchCount++;
                details.Add($"FirstName: {leftFirstName} vs {rightFirstName}");
            }

            if (hasLeftLastName
                && hasRightLastName
                && !NamesMatch(leftLastName, rightLastName)
                && !isSwappedNameMatch)
            {
                mismatchCount++;
                details.Add($"LastName: {leftLastName} vs {rightLastName}");
            }

            var leftBirthDate = string.Empty;
            var rightBirthDate = string.Empty;
            var hasBirthDateMismatch = TryGetNonEmpty(leftDoc, "BirthDate", out leftBirthDate)
                && TryGetNonEmpty(rightDoc, "BirthDate", out rightBirthDate)
                && !ValuesMatch("BirthDate", leftBirthDate, rightBirthDate);

            if (hasBirthDateMismatch)
            {
                mismatchCount++;
                details.Add($"BirthDate: {leftBirthDate} vs {rightBirthDate}");
            }

            if (mismatchCount == 0)
                return;

            var severity = mismatchCount >= 2 ? "error" : hasBirthDateMismatch ? birthDateSeverity : "warning";
            items.Add(new AIFieldCheckItem
            {
                FieldKey = $"_cross_identity_{leftDocKey}_{rightDocKey}",
                FieldDisplayName = displayName,
                SourceDocument = "cross-check",
                SourceDocumentDisplay = GetSourceDocumentDisplayName("cross-check"),
                Severity = severity,
                Message = string.Format(Res("AIValidationCrossIdentityMessage") ?? "{0} has mismatched identity fields: {1}", displayName, string.Join("; ", details)),
                CanAutofill = false
            });
        }

        private void CompareAIField(
            List<AIFieldCheckItem> items,
            Dictionary<string, string> extracted,
            string fieldKey,
            string? currentValue,
            string displayName,
            string sourceDocument)
        {
            if (!TryGetSuggestedValue(extracted, fieldKey, out var suggestedValue))
                return;

            var current = currentValue?.Trim() ?? string.Empty;
            var suggested = suggestedValue?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(suggested))
                return;

            if (fieldKey == "RodneCislo" && EmployeeAiCheck.IsNumberOfAnotherCountry(current, suggested))
                return;

            if (IsUnreliableAiSuggestion(fieldKey, suggested, current, sourceDocument, extracted))
            {
                items.Add(new AIFieldCheckItem
                {
                    FieldKey = $"_suspicious_{fieldKey}",
                    FieldDisplayName = displayName,
                    SourceDocument = sourceDocument,
                    SourceDocumentDisplay = GetSourceDocumentDisplayName(sourceDocument),
                    CurrentValue = current,
                    SuggestedValue = suggested,
                    Severity = "warning",
                    Message = string.Format(Res("AIValidationSuspiciousReadMessage") ?? "AI may have read this value unreliably: {0}", suggested),
                    CanAutofill = false
                });
                return;
            }

            if (AIScanPrompts.IsLowConfidenceField(extracted, fieldKey))
            {
                items.Add(new AIFieldCheckItem
                {
                    FieldKey = $"_low_confidence_{fieldKey}",
                    FieldDisplayName = displayName,
                    SourceDocument = sourceDocument,
                    SourceDocumentDisplay = GetSourceDocumentDisplayName(sourceDocument),
                    CurrentValue = current,
                    SuggestedValue = suggested,
                    Severity = "warning",
                    Message = string.Format(Res("AIValidationLowConfidenceMessage") ?? "AI is not confident enough to autofill this value: {0}", suggested),
                    CanAutofill = false
                });
                return;
            }

            if (IsSuspiciousDocumentValue(fieldKey, suggested))
            {
                items.Add(new AIFieldCheckItem
                {
                    FieldKey = $"_suspicious_{fieldKey}",
                    FieldDisplayName = displayName,
                    SourceDocument = sourceDocument,
                    SourceDocumentDisplay = GetSourceDocumentDisplayName(sourceDocument),
                    CurrentValue = current,
                    SuggestedValue = suggested,
                    Severity = "warning",
                    Message = string.Format(Res("AIValidationSuspiciousReadMessage") ?? "AI may have read this value unreliably: {0}", suggested),
                    CanAutofill = false
                });
                return;
            }

            var item = new AIFieldCheckItem
            {
                FieldKey = fieldKey,
                FieldDisplayName = displayName,
                SourceDocument = sourceDocument,
                SourceDocumentDisplay = GetSourceDocumentDisplayName(sourceDocument),
                CurrentValue = current,
                SuggestedValue = suggested,
                CanAutofill = true
            };

            if (string.IsNullOrWhiteSpace(current))
            {
                item.Severity = "missing";
                item.Message = string.Format(Res("AIValidationMissingMessage") ?? "Empty in profile, found in document: {0}", suggested);
            }
            else if (!ValuesMatch(fieldKey, current, suggested))
            {
                item.Severity = "warning";
                item.Message = string.Format(Res("AIValidationMismatchMessage") ?? "Profile: {0} -> Document: {1}", current, suggested);
            }
            else
            {
                item.Severity = "ok";
                item.Message = Res("AIValidationMatchMessage") ?? "Matches document";
                item.CanAutofill = false;
            }

            items.Add(item);
        }

        private static bool TryGetSuggestedValue(Dictionary<string, string> extracted, string fieldKey, out string suggestedValue)
        {
            suggestedValue = string.Empty;

            if (extracted.TryGetValue(fieldKey, out var directValue) && !string.IsNullOrWhiteSpace(directValue))
            {
                suggestedValue = directValue;
                return true;
            }

            if (string.Equals(fieldKey, "InsuranceCompanyShort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "InsuranceCompanyFull", StringComparison.OrdinalIgnoreCase))
            {
                extracted.TryGetValue("InsuranceCompanyRaw", out var rawValue);
                extracted.TryGetValue("InsuranceCompanyCode", out var codeValue);
                extracted.TryGetValue("InsuranceCompanyShort", out var shortValue);
                extracted.TryGetValue("InsuranceCompanyFull", out var fullValue);
                var option = InsuranceCompanyNormalizer.Normalize(rawValue, codeValue, shortValue, fullValue);
                if (option != null)
                {
                    suggestedValue = string.Equals(fieldKey, "InsuranceCompanyFull", StringComparison.OrdinalIgnoreCase)
                        ? option.FullName
                        : option.ShortName;
                    return true;
                }
            }

            return false;
        }

        private static bool ValuesMatch(string fieldKey, string current, string suggested)
        {
            if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(suggested))
                return false;

            if (string.Equals(fieldKey, "FirstName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "LastName", StringComparison.OrdinalIgnoreCase))
            {
                return NamesMatch(current, suggested);
            }

            current = current.Trim();
            suggested = suggested.Trim();

            if (string.Equals(fieldKey, "InsuranceCompanyShort", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "InsuranceCompanyFull", StringComparison.OrdinalIgnoreCase))
            {
                var currentOption = InsuranceCompanyNormalizer.Normalize(current);
                var suggestedOption = InsuranceCompanyNormalizer.Normalize(suggested);
                if (currentOption != null && suggestedOption != null)
                    return string.Equals(currentOption.Code, suggestedOption.Code, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(fieldKey, "PassportCountry", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "Citizenship", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "IssuingCountry", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(NormalizeCountry(current), NormalizeCountry(suggested), StringComparison.OrdinalIgnoreCase);
            }

            if (IsDocumentNumberField(fieldKey))
            {
                return string.Equals(NormalizeDocumentNumber(current), NormalizeDocumentNumber(suggested), StringComparison.OrdinalIgnoreCase);
            }

            if (fieldKey.EndsWith("Expiry", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("IssueDate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "BirthDate", StringComparison.OrdinalIgnoreCase))
            {
                var currentDate = DateParsingHelper.TryParseDate(current);
                var suggestedDate = DateParsingHelper.TryParseDate(suggested);
                if (currentDate != null && suggestedDate != null)
                    return currentDate.Value.Date == suggestedDate.Value.Date;
            }

            if (fieldKey.EndsWith("Authority", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Length < 4 || suggested.Length < 4)
                    return string.Equals(current, suggested, StringComparison.OrdinalIgnoreCase);

                return current.Contains(suggested, StringComparison.OrdinalIgnoreCase)
                    || suggested.Contains(current, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(current, suggested, StringComparison.OrdinalIgnoreCase);
        }

        private void CompareAIGender(List<AIFieldCheckItem> items, Dictionary<string, string> passportData)
        {
            if (!TryGetNonEmpty(passportData, "Sex", out var sex))
                return;

            var gender = AIScanPrompts.NormalizeScanGender(sex);
            if (string.IsNullOrEmpty(gender))
                return;

            var genderData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Gender"] = gender
            };
            if (passportData.TryGetValue(AIScanPrompts.ConfidencePrefix + "Sex", out var confidence))
                genderData[AIScanPrompts.ConfidencePrefix + "Gender"] = confidence;
            CompareAIField(items, genderData, "Gender", Data.Gender, Res("WizGender") ?? "Gender", "passport");
        }

        private static bool TryGetNonEmpty(Dictionary<string, string> source, string key, out string value)
        {
            if (source.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                value = raw.Trim();
                return true;
            }

            value = string.Empty;
            return false;
        }

        private static bool NamesMatch(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return true;

            return string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeName(string value)
        {
            var normalized = value.Trim().ToUpperInvariant()
                .Replace('-', ' ')
                .Replace('’', '\'')
                .Replace('`', '\'')
                .Replace('´', '\'')
                .Replace('\u00A0', ' ');

            normalized = normalized
                .Replace('А', 'A')
                .Replace('В', 'B')
                .Replace('Е', 'E')
                .Replace('К', 'K')
                .Replace('М', 'M')
                .Replace('Н', 'H')
                .Replace('О', 'O')
                .Replace('Р', 'P')
                .Replace('С', 'C')
                .Replace('Т', 'T')
                .Replace('У', 'Y')
                .Replace('Х', 'X')
                .Replace('І', 'I')
                .Replace('Ї', 'I')
                .Replace('Ё', 'E');

            normalized = Regex.Replace(normalized, @"[^\p{L}\s']", string.Empty);
            return Regex.Replace(normalized, @"\s+", " ");
        }

        private static string NormalizeCountry(string value)
        {
            var normalized = Regex.Replace(value.Trim().ToUpperInvariant(), @"\s+", " ");
            return normalized switch
            {
                "UA" => "UKRAINE",
                "UKR" => "UKRAINE",
                "UKRAINA" => "UKRAINE",
                "UKRAJINA" => "UKRAINE",
                "UKRAINE" => "UKRAINE",
                "УКРАЇНА" => "UKRAINE",
                "УКРАИНА" => "UKRAINE",
                _ => normalized
            };
        }

        private static bool IsDocumentNumberField(string fieldKey)
        {
            return string.Equals(fieldKey, "PassportNumber", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "RodneCislo", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "VisaNumber", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "InsuranceNumber", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "WorkPermitNumber", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeDocumentNumber(string value)
        {
            var normalized = Regex.Replace(value.Trim().ToUpperInvariant(), @"[^A-Z0-9]+", string.Empty);
            return normalized;
        }

        private static bool IsSuspiciousDocumentValue(string fieldKey, string value)
        {
            if (!IsDocumentNumberField(fieldKey))
                return false;

            var normalized = NormalizeDocumentNumber(value);
            if (normalized.Length < 5)
                return true;

            if (!Regex.IsMatch(normalized, @"^[A-Z0-9]+$"))
                return true;

            if (string.Equals(fieldKey, "PassportNumber", StringComparison.OrdinalIgnoreCase) && normalized.Length is < 6 or > 12)
                return true;

            return false;
        }

        private static bool IsUnreliableAiSuggestion(
            string fieldKey,
            string suggested,
            string current,
            string sourceDocument,
            Dictionary<string, string> extracted)
        {
            if (AIScanPrompts.IsSuspiciousFieldValue(extracted, fieldKey, suggested, current))
                return true;

            if (LooksLikeVisaNumberUsedAsPassportNumber(fieldKey, extracted, suggested))
                return true;

            return false;
        }

        private static bool IsInvalidAiDateValue(string fieldKey, string suggested, string current)
        {
            if (!IsDateField(fieldKey) || string.IsNullOrWhiteSpace(suggested))
                return false;

            var suggestedDate = DateParsingHelper.TryParseDate(suggested);
            if (suggestedDate == null)
                return true;

            if (string.Equals(fieldKey, "BirthDate", StringComparison.OrdinalIgnoreCase))
                return suggestedDate.Value.Date > DateTime.Today || suggestedDate.Value.Year < 1900;

            if (fieldKey.EndsWith("Expiry", StringComparison.OrdinalIgnoreCase))
            {
                if (suggestedDate.Value.Year < 2000)
                    return true;

                var currentDate = DateParsingHelper.TryParseDate(current);
                if (currentDate != null && currentDate.Value.Date > DateTime.Today && suggestedDate.Value.Date < DateTime.Today)
                    return true;
            }

            return false;
        }

        private static bool IsDateField(string fieldKey)
        {
            return fieldKey.EndsWith("Expiry", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("IssueDate", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("StartDate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "BirthDate", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeVisaNumberUsedAsPassportNumber(
            string fieldKey,
            Dictionary<string, string> extracted,
            string suggested)
        {
            if (!string.Equals(fieldKey, "PassportNumber", StringComparison.OrdinalIgnoreCase))
                return false;

            var normalizedSuggested = NormalizeDocumentNumber(suggested);
            if (string.IsNullOrWhiteSpace(normalizedSuggested))
                return false;

            if (extracted.TryGetValue("VisaNumber", out var visaNumber)
                && string.Equals(normalizedSuggested, NormalizeDocumentNumber(visaNumber), StringComparison.OrdinalIgnoreCase))
                return true;

            return Regex.IsMatch(normalizedSuggested, @"^\d{9}$");
        }

        private string GetSourceDocumentDisplayName(string sourceDocument)
        {
            return sourceDocument switch
            {
                "passport" => Res("AIValidationSourcePassport") ?? "Passport",
                "visa" => Res("AIValidationSourceVisa") ?? "Visa",
                "passport2" => SecondaryDocumentDisplayName,
                "id_card_back" => SecondaryDocumentDisplayName,
                "insurance" => Res("AIValidationSourceInsurance") ?? "Insurance",
                "permit" => Res("AIValidationSourcePermit") ?? "Work permit",
                "cross-check" => Res("AIValidationSourceCrossCheck") ?? "Cross-check",
                _ => sourceDocument
            };
        }

        private async Task ApplyAISuggestionAsync(AIFieldCheckItem item)
        {
            if (item == null || !item.CanAutofill || item.IsApplied || IsReadOnlyMode)
                return;

            var oldData = _employeeService.LoadEmployeeData(_employeeFolder);
            if (oldData == null)
                return;

            switch (item.FieldKey)
            {
                case "PassportNumber": Data.PassportNumber = item.SuggestedValue; break;
                case "RodneCislo":
                    Data.RodneCislo = item.SuggestedValue;
                    Data.HasRodneCisloData = true;
                    NotifyRodneCisloStateChanged();
                    break;
                case "PassportExpiry": Data.PassportExpiry = item.SuggestedValue; break;
                case "PassportAuthority": Data.PassportAuthority = item.SuggestedValue; break;
                case "PassportCity": Data.PassportCity = item.SuggestedValue; break;
                case "PassportCountry": Data.PassportCountry = item.SuggestedValue; break;
                case "Citizenship": Data.Citizenship = item.SuggestedValue; break;
                case "IssuingCountry": Data.IssuingCountry = item.SuggestedValue; break;
                case "VisaNumber": Data.VisaNumber = item.SuggestedValue; break;
                case "VisaStartDate": Data.VisaStartDate = item.SuggestedValue; break;
                case "VisaExpiry": Data.VisaExpiry = item.SuggestedValue; break;
                case "VisaAuthority": Data.VisaAuthority = item.SuggestedValue; break;
                case "VisaType": Data.VisaType = item.SuggestedValue; break;
                case "InsuranceCompanyShort":
                case "InsuranceCompanyFull":
                    var insuranceOption = InsuranceCompanyNormalizer.Normalize(item.SuggestedValue);
                    if (insuranceOption != null)
                    {
                        Data.InsuranceCompanyShort = insuranceOption.ShortName;
                        Data.InsuranceCompanyFull = insuranceOption.FullName;
                        NormalizeInsuranceCompanyFields();
                    }
                    else
                    {
                        Data.InsuranceCompanyShort = item.SuggestedValue;
                        Data.InsuranceCompanyFull = string.Empty;
                    }
                    break;
                case "InsuranceNumber": Data.InsuranceNumber = item.SuggestedValue; break;
                case "InsuranceExpiry": Data.InsuranceExpiry = item.SuggestedValue; break;
                case "WorkPermitNumber": Data.WorkPermitNumber = item.SuggestedValue; break;
                case "WorkPermitExpiry": Data.WorkPermitExpiry = item.SuggestedValue; break;
                case "WorkPermitIssueDate": Data.WorkPermitIssueDate = item.SuggestedValue; break;
                case "WorkPermitAuthority": Data.WorkPermitAuthority = item.SuggestedValue; break;
                case "WorkPermitName": Data.WorkPermitName = item.SuggestedValue; break;
                case "Gender": Data.Gender = item.SuggestedValue; break;
                default: return;
            }

            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data, notifyUser: false))
            {
                StatusMessage = Res("MsgProfileSaveFail");
                return;
            }

            await _employeeService.RecordChanges(_employeeFolder, oldData, Data);
            LogProfileChanges(oldData, Data);
            item.IsApplied = true;
            item.CurrentValue = item.SuggestedValue;
            item.CanAutofill = false;
            item.Severity = "ok";
            item.Message = Res("AIValidationAppliedMessage") ?? "Applied";
            OnPropertyChanged(nameof(Data));
            OnPropertyChanged(nameof(IsGenderMale));
            OnPropertyChanged(nameof(IsGenderFemale));
            InvalidateDetailCaches();
            RaiseDataChanged();
            RaiseAIValidationCollectionsChanged();
        }

        private async Task ApplyAllAISuggestionsAsync()
        {
            foreach (var item in AIValidationItems.Where(i => i.CanAutofill && !i.IsApplied).ToList())
                await ApplyAISuggestionAsync(item);
        }

        private void RaiseAIValidationCollectionsChanged()
        {
            OnPropertyChanged(nameof(AIValidationItems));
            OnPropertyChanged(nameof(AIValidationAutofillItems));
            OnPropertyChanged(nameof(AIValidationErrorItems));
            OnPropertyChanged(nameof(AIValidationWarningItems));
            OnPropertyChanged(nameof(AIValidationAttentionItems));
            OnPropertyChanged(nameof(AIValidationOkItems));
            OnPropertyChanged(nameof(HasAIValidationItems));
            OnPropertyChanged(nameof(HasAIValidationAutofillItems));
            OnPropertyChanged(nameof(HasAIValidationErrorItems));
            OnPropertyChanged(nameof(HasAIValidationWarningItems));
            OnPropertyChanged(nameof(HasAIValidationAttentionItems));
            OnPropertyChanged(nameof(HasAIValidationOkItems));
        }

        // ExportProfilePdf moved to EmployeeDetailsViewModel.Documents.cs
        // LogProfileChanges moved to EmployeeDetailsViewModel.History.cs

        public void RefreshExpiryWarnings()
        {
            OnPropertyChanged(nameof(PassportExpiryWarning));
            OnPropertyChanged(nameof(VisaExpiryWarning));
            OnPropertyChanged(nameof(InsuranceExpiryWarning));
            OnPropertyChanged(nameof(WorkPermitExpiryWarning));
            OnPropertyChanged(nameof(HasAnyExpiryWarning));
            OnPropertyChanged(nameof(ShowSidebarInsights));
            OnPropertyChanged(nameof(ProfileCompletionPercent));
        }

        // ---- Custom Signed Documents methods ----

        private readonly HashSet<string> _expandedCustomDocPeriods = new(StringComparer.OrdinalIgnoreCase);

        private void LoadCustomDocuments()
        {
            Data.CustomDocuments ??= new List<CustomSignedDocument>();
            var fallbackFirm = EmployeeService.InferCustomDocumentFirm(Data, _firmName ?? string.Empty);
            EmployeeService.AssignMissingCustomDocumentFirms(Data, fallbackFirm);

            var all = Data.CustomDocuments;
            var isArchived = IsArchiveMode || Data.IsArchived;
            foreach (var doc in all)
            {
                doc.IsFinished = CustomDocumentValidity.IsFinished(doc, isArchived, Data.FirmHistory);
                doc.IsExpired = !doc.IsFinished && CustomDocumentValidity.IsExpired(doc, DateTime.Today);
                doc.CanReopen = doc.IsFinished && !isArchived;
                doc.CanFinish = !doc.IsFinished && !isArchived;
            }
            var visible = all.Where(d => !d.IsHidden).ToList();
            CustomDocuments = new ObservableCollection<CustomSignedDocument>(visible);
            HiddenCustomDocuments = new ObservableCollection<CustomSignedDocument>(
                all.Where(d => d.IsHidden));
            CustomDocumentSections = new ObservableCollection<CustomDocumentFirmSectionViewModel>(
                BuildCustomDocumentSections(visible));
            OnPropertyChanged(nameof(HiddenCustomDocsCount));
            OnPropertyChanged(nameof(HasHiddenDocs));
            MarkPackageDocumentsOver();
        }

        /// <summary>
        /// Shows in the package of the current firm that a signed document with the same name is over.
        /// The ticks are never changed: the person sets them anew after the new document is signed.
        /// </summary>
        private void MarkPackageDocumentsOver()
        {
            if (DocumentPackageSections?.FirstOrDefault(section => section.IsCurrent) is not { } package)
                return;

            var firm = _firmName?.Trim() ?? string.Empty;
            var ofThisWork = IsArchiveMode || Data.IsArchived
                ? []
                : SplitCustomDocuments(firm, isCurrent: true, (Data.CustomDocuments ?? [])
                        .Where(doc => string.Equals(CustomDocumentFirm(doc), firm, StringComparison.OrdinalIgnoreCase)))
                    .FirstOrDefault(period => period.IsOpen)?.Documents ?? [];
            foreach (var item in package.Items)
            {
                item.OverText = CustomDocumentValidity.OverWithoutNew(ofThisWork, item.Name) is not { } document
                    ? string.Empty
                    : CustomDocumentValidity.IsExpired(document, DateTime.Today)
                        ? string.Format(Res("DetCustomDocExpiredOnFmt"), document.ExpiryDate)
                        : Res("DetCustomDocClosed");
            }
        }

        private string CustomDocumentFirm(CustomSignedDocument doc) =>
            string.IsNullOrWhiteSpace(doc.FirmName) ? _firmName?.Trim() ?? string.Empty : doc.FirmName.Trim();

        private List<CustomDocumentFirmSectionViewModel> BuildCustomDocumentSections(
            IReadOnlyList<CustomSignedDocument> visible)
        {
            var currentFirm = _firmName?.Trim() ?? string.Empty;
            var groups = visible
                .GroupBy(CustomDocumentFirm, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sections = new List<CustomDocumentFirmSectionViewModel>();
            var currentGroup = groups.FirstOrDefault(g =>
                string.Equals(g.Key, currentFirm, StringComparison.OrdinalIgnoreCase));
            // After a return or a move there is nothing new yet: the frame of the current firm still comes first.
            if (currentGroup != null || (groups.Count > 0 && currentFirm.Length > 0))
                AddCustomDocumentPeriodSections(sections, currentFirm, isCurrent: true, currentGroup ?? Enumerable.Empty<CustomSignedDocument>());

            var historyOrder = (Data.FirmHistory ?? new List<FirmHistoryEntry>())
                .Select(entry => entry.FirmName?.Trim())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var otherKeys = groups
                .Select(g => g.Key)
                .Where(key => !string.Equals(key, currentFirm, StringComparison.OrdinalIgnoreCase))
                .OrderBy(key =>
                {
                    var index = historyOrder.FindIndex(h =>
                        string.Equals(h, key, StringComparison.OrdinalIgnoreCase));
                    return index >= 0 ? index : int.MaxValue;
                })
                .ThenBy(key => key, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            foreach (var key in otherKeys)
            {
                var group = groups.First(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase));
                AddCustomDocumentPeriodSections(sections, key, isCurrent: false, group);
            }

            return sections;
        }

        // Every work period has its own frame: the newest one is open, older ones of the same firm are folded.
        private void AddCustomDocumentPeriodSections(
            List<CustomDocumentFirmSectionViewModel> sections,
            string firmName,
            bool isCurrent,
            IEnumerable<CustomSignedDocument> documents)
        {
            var worksHere = isCurrent && !IsArchiveMode && !Data.IsArchived;
            var periods = SplitCustomDocuments(firmName, isCurrent, documents).ToList();
            if (worksHere && !periods.Any(period => period.IsOpen))
                periods.Insert(0, new CustomDocumentPeriodGroup(Data.StartDate ?? string.Empty, string.Empty, IsOpen: true, []));

            for (var index = 0; index < periods.Count; index++)
            {
                var period = periods[index];
                var key = $"{firmName}|{period.PeriodStart}|{period.PeriodEnd}";
                sections.Add(new CustomDocumentFirmSectionViewModel(
                    firmName,
                    worksHere && period.IsOpen,
                    period.Documents,
                    CustomDocumentRange(period, isCurrent),
                    isCollapsible: index > 0,
                    isExpanded: _expandedCustomDocPeriods.Contains(key),
                    onExpandedChanged: expanded =>
                    {
                        if (expanded)
                            _expandedCustomDocPeriods.Add(key);
                        else
                            _expandedCustomDocPeriods.Remove(key);
                    }));
            }
        }

        private IReadOnlyList<CustomDocumentPeriodGroup> SplitCustomDocuments(
            string firmName, bool isCurrent, IEnumerable<CustomSignedDocument> documents) =>
            CustomDocumentPeriods.Split(
                documents,
                firmName,
                Data.FirmHistory,
                hasOpenPeriod: isCurrent && !IsArchiveMode && !Data.IsArchived,
                Data.StartDate ?? string.Empty);

        private static string CustomDocumentRange(CustomDocumentPeriodGroup period, bool isCurrent)
        {
            // Another firm without dates in the history: the start of the present work does not belong to it.
            if (period.IsOpen)
                return !isCurrent || string.IsNullOrWhiteSpace(period.PeriodStart)
                    ? string.Empty
                    : string.Format(Res("DetCustomDocPeriodFrom"), period.PeriodStart);

            return string.Join(" – ", new[] { period.PeriodStart, period.PeriodEnd }
                .Where(date => !string.IsNullOrWhiteSpace(date)));
        }

        private void CloseCustomDocDialog()
        {
            _editingCustomDoc = null;
            OnPropertyChanged(nameof(IsEditingCustomDoc));
            OnPropertyChanged(nameof(CustomDocDialogTitle));
            AddCustomDocError = string.Empty;
            IsAddCustomDocOpen = false;
        }

        private void ToggleHideDoc(CustomSignedDocument doc, bool hide)
        {
            var previousHiddenState = doc.IsHidden;
            doc.IsHidden = hide;
            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
            {
                doc.IsHidden = previousHiddenState;
                StatusMessage = Res("MsgProfileSaveFail");
                return;
            }

            LoadCustomDocuments();
            if (hide)
                IsHiddenSectionVisible = true;
        }

        /// <summary>Finishes a document or makes it valid again. The file and the dates stay in both cases.</summary>
        private void SetCustomDocClosed(CustomSignedDocument doc, bool closed)
        {
            if (!PolicyService.EnsureWriteAllowed(closed ? "Завершити дійсність документа" : "Відновити дійсність документа"))
                return;

            var (previousClosed, previousSince) = (doc.IsClosed, doc.WatchedSince);
            doc.IsClosed = closed;
            if (!closed)
                doc.WatchedSince = DateTime.Today.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);
            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
            {
                (doc.IsClosed, doc.WatchedSince) = (previousClosed, previousSince);
                StatusMessage = Res("MsgProfileSaveFail");
                return;
            }

            LoadCustomDocuments();
            InvalidateDetailCaches();
            RaiseDataChanged();

            var expiryPart = string.IsNullOrWhiteSpace(doc.ExpiryDate) ? "" : $" ({doc.ExpiryDate})";
            _activityLogService.Log(closed ? "CustomDocValidityClosed" : "CustomDocValidityRestored", "Document", _firmName, FullName,
                $"{doc.Name}{expiryPart}", employeeFolder: _employeeFolder);
        }

        private void BrowseCustomDocFile()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Documents|*.jpg;*.jpeg;*.png;*.heic;*.pdf"
            };
            if (dialog.ShowDialog() == true)
                NewCustomDocFilePath = dialog.FileName;
        }

        private void ScanCustomDocFile()
        {
            var window = new DocumentScanWindow(_appSettingsService)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                    ?? Application.Current?.MainWindow
            };

            if (window.ShowDialog() == true && !string.IsNullOrWhiteSpace(window.ResultPath))
                NewCustomDocFilePath = window.ResultPath;
        }

        internal async Task ConfirmAddCustomDocAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Додати підписаний документ"))
                return;

            AddCustomDocError = string.Empty;

            if (string.IsNullOrWhiteSpace(NewCustomDocName))
            {
                AddCustomDocError = Res("MsgCustomDocNameRequired") ?? "Please enter a document name.";
                return;
            }

            if (string.IsNullOrWhiteSpace(NewCustomDocSignDate) ||
                !DateTime.TryParseExact(NewCustomDocSignDate, "dd.MM.yyyy",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
            {
                AddCustomDocError = Res("MsgCustomDocSignDateRequired") ?? "Please enter the sign date (dd.MM.yyyy).";
                return;
            }

            if (!string.IsNullOrWhiteSpace(NewCustomDocExpiryDate) &&
                !DateTime.TryParseExact(NewCustomDocExpiryDate, "dd.MM.yyyy",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
            {
                AddCustomDocError = Res("MsgCustomDocSignDateRequired") ?? "Invalid expiry date format (dd.MM.yyyy).";
                return;
            }

            if (_editingCustomDoc != null)
            {
                await SaveEditedCustomDocAsync(_editingCustomDoc);
                return;
            }

            if (string.IsNullOrWhiteSpace(NewCustomDocFilePath) || !File.Exists(NewCustomDocFilePath))
            {
                AddCustomDocError = Res("MsgCustomDocFileMissing") ?? "Please select a file.";
                return;
            }

            if (await MayAddCustomDocAsync() is { } reason)
            {
                AddCustomDocError = reason;
                return;
            }

            var safeDatePart = NewCustomDocSignDate.Replace(".", "-");
            var baseName = $"{Data.FirstName} {Data.LastName} - {NewCustomDocName.Trim()} - {safeDatePart}";
            var savedFileName = _employeeService.SaveCustomDocument(_employeeFolder, NewCustomDocFilePath, baseName);
            if (string.IsNullOrEmpty(savedFileName))
            {
                AddCustomDocError = Res("MsgSaveFail") ?? "Failed to save file.";
                return;
            }

            var doc = new CustomSignedDocument
            {
                Id = Guid.NewGuid().ToString(),
                Name = NewCustomDocName.Trim(),
                SignDate = NewCustomDocSignDate,
                ExpiryDate = NewCustomDocExpiryDate,
                FileName = savedFileName,
                FirmName = _firmName ?? string.Empty,
                WatchedSince = DateTime.Today.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture)
            };

            Data.CustomDocuments ??= new List<CustomSignedDocument>();
            Data.CustomDocuments.Add(doc);
            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
            {
                Data.CustomDocuments.Remove(doc);
                _employeeService.DeleteCustomDocFile(_employeeFolder, savedFileName);
                AddCustomDocError = Res("MsgProfileSaveFail") ?? "Failed to save profile.";
                return;
            }

            var expiryDate = string.IsNullOrEmpty(doc.ExpiryDate) ? null : doc.ExpiryDate;
            var histDesc = FormatCustomDocHistory(doc.Name, doc.SignDate, expiryDate);

            await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
            {
                EventType = "CustomDocumentAdded",
                Action = Res("HistoryActionDocAdd") ?? "Додано документ",
                Field = doc.Name,
                Description = histDesc
            });

            _activityLogService.Log("CustomDocAdded", "Document", _firmName ?? string.Empty, FullName,
                histDesc, employeeFolder: _employeeFolder);

            CloseCustomDocDialog();
            LoadCustomDocuments();
            StatusMessage = Res("MsgSaved") ?? "Saved.";
            InvalidateDetailCaches();
            RaiseDataChanged();
        }

        private async Task SaveEditedCustomDocAsync(CustomSignedDocument doc)
        {
            if (await WhyNotToWriteAsync() is { } reason)
            {
                AddCustomDocError = reason;
                return;
            }

            var previousName = doc.Name;
            var previousSign = doc.SignDate;
            var previousExpiry = doc.ExpiryDate;
            var previousFileName = doc.FileName;

            var newName = NewCustomDocName.Trim();
            var newSign = NewCustomDocSignDate;
            var newExpiry = NewCustomDocExpiryDate?.Trim() ?? string.Empty;
            var newBaseName = $"{Data.FirstName} {Data.LastName} - {newName} - {newSign.Replace(".", "-")}";

            var renamedFileName = previousFileName;
            var fileWasRenamed = false;
            var nameOrSignChanged = !string.Equals(newName, previousName, StringComparison.Ordinal)
                || !string.Equals(newSign, previousSign, StringComparison.Ordinal);
            if (nameOrSignChanged
                && !string.IsNullOrWhiteSpace(previousFileName)
                && !string.IsNullOrEmpty(_employeeService.GetCustomDocPath(_employeeFolder, previousFileName)))
            {
                renamedFileName = _employeeService.RenameCustomDocument(_employeeFolder, previousFileName, newBaseName);
                if (string.IsNullOrEmpty(renamedFileName))
                {
                    AddCustomDocError = Res("MsgSaveFail") ?? "Failed to save file.";
                    return;
                }

                fileWasRenamed = !string.Equals(renamedFileName, previousFileName, StringComparison.OrdinalIgnoreCase);
            }

            doc.Name = newName;
            doc.SignDate = newSign;
            doc.ExpiryDate = newExpiry;
            doc.FileName = renamedFileName;

            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
            {
                doc.Name = previousName;
                doc.SignDate = previousSign;
                doc.ExpiryDate = previousExpiry;
                doc.FileName = previousFileName;
                if (fileWasRenamed)
                    _employeeService.RestoreCustomDocumentFileName(_employeeFolder, renamedFileName, previousFileName);
                AddCustomDocError = Res("MsgProfileSaveFail") ?? "Failed to save profile.";
                return;
            }

            var expiryDate = string.IsNullOrEmpty(doc.ExpiryDate) ? null : doc.ExpiryDate;
            var histDesc = FormatCustomDocHistory(doc.Name, doc.SignDate, expiryDate);

            await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
            {
                EventType = "CustomDocumentUpdated",
                Action = Res("HistoryActionDocEdit") ?? "Змінено документ",
                Field = doc.Name,
                OldValue = previousName,
                NewValue = doc.Name,
                Description = histDesc
            });

            _activityLogService.Log("CustomDocUpdated", "Document", _firmName, FullName,
                histDesc, employeeFolder: _employeeFolder);

            CloseCustomDocDialog();
            LoadCustomDocuments();
            StatusMessage = Res("MsgSaved") ?? "Saved.";
            InvalidateDetailCaches();
            RaiseDataChanged();
        }

        private async Task DeleteCustomDocAsync(CustomSignedDocument doc)
        {
            if (!PolicyService.EnsureWriteAllowed("Видалити підписаний документ"))
                return;

            var docs = Data.CustomDocuments;
            if (docs == null)
                return;

            var removeIndex = docs.IndexOf(doc);
            docs.Remove(doc);
            if (!_employeeService.SaveEmployeeData(_employeeFolder, Data))
            {
                if (removeIndex >= 0 && removeIndex <= docs.Count)
                    docs.Insert(removeIndex, doc);
                else
                    docs.Add(doc);

                StatusMessage = Res("MsgProfileSaveFail");
                return;
            }

            _employeeService.DeleteCustomDocFile(_employeeFolder, doc.FileName);

            var histDesc = FormatCustomDocHistory(doc.Name, doc.SignDate, null);

            await _employeeService.AddHistoryEntry(_employeeFolder, Data.UniqueId, new EmployeeHistoryEntry
            {
                EventType = "CustomDocumentDeleted",
                Action = Res("HistoryActionDocDelete") ?? "Видалено документ",
                Field = doc.Name,
                Description = histDesc
            });

            _activityLogService.Log("CustomDocDeleted", "Document", _firmName, FullName,
                histDesc, employeeFolder: _employeeFolder);

            LoadCustomDocuments();
            InvalidateDetailCaches();
            RaiseDataChanged();
        }
    }
}
