using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Converters;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>What somebody else did with the person of the open card.</summary>
    public enum CardNotice { None, Changed, Archived, Moved }

    // Only with the server: another PC or a phone changes the person whose card is open here.
    public partial class EmployeeDetailsViewModel
    {
        private static readonly TimeSpan OthersInterval = TimeSpan.FromSeconds(2); // looks only into the list in the memory
        private string _home = string.Empty; // where the card was opened
        private CardNotice _notice;

        /// <summary>The names of the fields that are new on the screen, as in a binding: "Data.Phone".</summary>
        public event Action<IReadOnlySet<string>>? ShownAnew;

        public CardNotice Notice
        {
            get => _notice;
            private set
            {
                if (!SetProperty(ref _notice, value))
                    return;
                foreach (var name in new[] { nameof(HasNotice), nameof(NoticeTitle), nameof(NoticeText), nameof(NoticeButton), nameof(IsGone), nameof(ShowArchiveModeChip), nameof(HeaderSubtitle) })
                    OnPropertyChanged(name);
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool HasNotice => Notice != CardNotice.None;
        /// <summary>The person is no longer where the card was opened: nothing can be saved here.</summary>
        public bool IsGone => Notice is CardNotice.Archived or CardNotice.Moved;
        public string NoticeTitle => Notice switch
        {
            CardNotice.Changed => Res("CardNoticeChanged"),
            CardNotice.Archived => Res("CardNoticeArchived"),
            CardNotice.Moved => Res("CardNoticeMoved"),
            _ => string.Empty
        };
        public string NoticeText => Notice switch
        {
            CardNotice.Changed => Res("CardNoticeChangedText"),
            CardNotice.None => string.Empty,
            _ => Res("CardNoticeGoneText")
        };
        public string NoticeButton => Notice == CardNotice.Changed ? Res("CardNoticeShow") : Res("CardNoticeClose");
        public ICommand NoticeCommand => _noticeCommand ??= new RelayCommand(_ => AnswerNotice());
        private ICommand? _noticeCommand;

        private bool IsEditing => IsEditMode || IsProfileNoteEditing || IsDocumentPackageEditing || IsDocumentProfileEditorOpen;

        private bool HasOpenDialog => IsAddCustomDocOpen || IsExtendDialogOpen || IsArchiveDialogOpen || IsDeleteEmployeeDialogOpen
            || IsGenerateDialogOpen || IsAIValidationOpen || ComponentDispatcher.IsThreadModal;

        private void StartWatchingOthers()
        {
            _home = _employeeFolder;
            if (IsReadOnlyMode || _profileUnavailable || !ServerWorkspace.IsServerPath(_home) || Application.Current == null)
                return;
            // A card that nobody cleaned up must not live on because of the timer.
            var card = new WeakReference<EmployeeDetailsViewModel>(this);
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = OthersInterval };
            timer.Tick += (_, _) =>
            {
                if (!card.TryGetTarget(out var open) || open._isCleanedUp)
                    timer.Stop();
                else
                    open.LookForOthers();
            };
            timer.Start();
        }

        private static ServerEntry? CardOnServer(string folder) =>
            ServerWorkspace.Current?.Files.FindFile(Path.Combine(folder, "employee.json"));

        private bool IsShown(ServerEntry card) =>
            SafeFileService.VersionOf(Data) is not { } shown || (shown.Size, shown.ChangedUtc) == (card.Size, card.ChangedUtc);

        /// <summary>Compares the open card with the list of the server, which comes every 10 seconds.</summary>
        internal void LookForOthers()
        {
            if (_isCleanedUp || _profileUnavailable || ServerWorkspace.Current == null || IsBusy || HasOpenDialog || (IsReadOnlyMode && !IsGone))
                return;
            try
            {
                if (CardOnServer(_home) is not { } card)
                {
                    LeaveHome();
                    return;
                }
                if (!IsGone && IsShown(card) && Notice == CardNotice.None)
                    return;
                if (_employeeService.LoadEmployeeData(_home) is not { } fresh)
                    return;
                // Another PC is just moving the person: first it marks the card, then the folder goes.
                if (fresh.IsArchived && !IsArchiveMode)
                    return;
                if (IsGone) // taken back
                {
                    _employeeFolder = _home;
                    Notice = CardNotice.None;
                    if (!IsEditing)
                        IsReadOnlyMode = false;
                }
                if (IsEditing)
                {
                    Notice = IsShown(card) ? CardNotice.None : CardNotice.Changed;
                    return;
                }
                ShowAnew(fresh);
                RaiseDataChanged();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AgencyServerException)
            {
                LoggingService.LogWarning("EmployeeDetailsViewModel.LookForOthers", ex.Message);
            }
        }

        private void LeaveHome()
        {
            if (IsGone && (IsReadOnlyMode || IsEditing))
                return;
            var archived = IsArchiveMode ? null : FindInArchive();
            Notice = archived != null ? CardNotice.Archived : CardNotice.Moved;
            if (IsEditing) // what was typed stays to be copied; it cannot be saved
                return;
            IsReadOnlyMode = true;
            if (archived != null && _employeeService.LoadEmployeeData(archived) is { } card)
            {
                _employeeFolder = archived; // the papers are there now
                ShowAnew(card);
            }
            RaiseDataChanged(requiresListReload: true);
        }

        private string? FindInArchive() => _employeeService.FindInArchive(_home, Data.UniqueId);

        private void AnswerNotice()
        {
            if (Notice != CardNotice.Changed)
            {
                RaiseRequestClose();
                return;
            }
            if (AppMessageBox.Show(Res("CardNoticeShowAsk"), Res("CardNoticeChanged"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            StopEditing();
            LookForOthers();
        }

        private void StopEditing()
        {
            if (IsDocumentPackageEditing)
                CancelDocumentPackageEdit();
            IsProfileNoteEditing = false;
            IsDocumentProfileEditorOpen = false;
            IsEditMode = false;
        }

        /// <summary>The same screen with the newer card: the tab and the place on it stay.</summary>
        private void ShowAnew(EmployeeData card)
        {
            var before = FieldsOf(Data);
            Data = card;
            Data.ProfileNote ??= string.Empty;
            ProfileNoteDraft = Data.ProfileNote;
            Data.Status = StatusHelper.Normalize(Data.Status);
            NormalizeInsuranceCompanyFields();
            NormalizeEducationFields();
            NormalizeDocumentProfileFields();
            RecomputeFirmEndDate();
            OnPropertyChanged(nameof(Data));
            OnPropertyChanged(nameof(FullName));
            OnPropertyChanged(nameof(IsGenderMale));
            OnPropertyChanged(nameof(IsGenderFemale));
            NotifyBankAccountStateChanged();
            NotifyRodneCisloStateChanged();
            NotifyProfileNoteUi();
            TryAutofillBankName(Data.BankAccountNumber);
            SyncSelectedWorkAddressFromData(allowOrphan: false);
            _isInitializingSelectedPosition = true; // a list made anew must not empty the position of the card
            try { LoadCompanyPositions(); }
            finally { _isInitializingSelectedPosition = false; }
            RefreshDocuments();
            LoadDocumentPackage();
            LoadCustomDocuments();
            RefreshExpiryWarnings();
            InvalidateDetailCaches();
            if (TabIndex == 2)
                EnsureHistoryLoaded();
            else if (TabIndex == 3)
                EnsureSalaryHistoryLoaded();
            if (!IsGone)
                Notice = CardNotice.None;

            var after = FieldsOf(Data);
            var changed = after.Where(field => before.GetValueOrDefault(field.Key) != field.Value).Select(field => field.Key)
                .Concat(before.Keys.Where(key => !after.ContainsKey(key))).ToHashSet();
            if (changed.Count > 0)
                ShownAnew?.Invoke(changed);
        }

        /// <summary>Each field with its value; of a list only the whole.</summary>
        internal static Dictionary<string, string> FieldsOf(EmployeeData data)
        {
            var fields = new Dictionary<string, string>();
            Add("Data", JsonSerializer.SerializeToNode(data));
            return fields;

            void Add(string path, JsonNode? node)
            {
                if (node is JsonObject group)
                    foreach (var (name, value) in group)
                        Add($"{path}.{name}", value);
                else if (node?.ToJsonString() is { Length: > 2 } text) // not null, "" or []
                    fields[path] = text;
            }
        }

        /// <summary>A new document has nothing to do with what somebody else changed in the card: then the newer card is taken first.</summary>
        private async Task<string?> MayAddCustomDocAsync()
        {
            SetBusyState(true, Res("DashLoading"));
            try
            {
                var reason = await WhyNotToWriteAsync();
                if (reason == null || IsEditing || await WhyNotToWriteAsync(alsoOld: true) != null || _employeeService.LoadEmployeeData(_employeeFolder) is not { } fresh)
                    return reason;
                ShowAnew(fresh);
                return null;
            }
            finally
            {
                SetBusyState(false);
            }
        }

        /// <summary>
        /// Asked right before a file is written beside the card. Null: it may be written. Otherwise what to tell, and nothing is written:
        /// a file in a folder that is gone would make the folder again.
        /// </summary>
        /// <param name="alsoOld">The card itself is not saved afterwards, so a change of somebody else in it does not matter.</param>
        internal async Task<string?> WhyNotToWriteAsync(bool alsoOld = false)
        {
            if (ServerWorkspace.Current is not { } session || !ServerWorkspace.IsServerPath(_employeeFolder))
                return null;
            try
            {
                await session.Files.RefreshAsync();
            }
            catch (AgencyServerException ex)
            {
                return Res(ex.MessageKey);
            }
            if (CardOnServer(_employeeFolder) is not { } card)
                return Res(!IsArchiveMode && FindInArchive() != null ? "CardNoticeArchived" : "CardNoticeMoved");
            if (IsShown(card) || alsoOld && _employeeService.LoadEmployeeData(_employeeFolder) is { } fresh && fresh.IsArchived == Data.IsArchived)
                return null;
            return Res("ServerCardChanged");
        }
    }
}
