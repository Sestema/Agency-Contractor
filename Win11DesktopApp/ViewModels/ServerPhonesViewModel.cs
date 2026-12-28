using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public enum PhoneState { Quiet, Online, Waiting, Off }

    public sealed record PhoneLine(ServerPhonePerson Person, string Title, string Initials, string Details, string StateText, PhoneState State, string PcText = "", PhoneState PcState = PhoneState.Quiet)
    {
        public bool HasPhone => Person.OnPhone;
        public bool HasPc => Person.OnPc;
        /// <summary>A phone that may come in gets a code.</summary>
        public bool CanHaveCode => IsActive && HasPhone;
        public bool IsPerson => !Person.IsShared;
        public bool IsActive => Person.IsActive;
        public bool IsOff => !Person.IsActive;
    }

    public sealed record PhoneActionLine(string At, string Title, string Details);

    /// <summary>
    /// Settings → Servers: who works from a phone. The owner makes a login for each person, chooses what it opens, sees who is
    /// there now, and can switch one phone off without touching the others.
    /// </summary>
    public sealed class ServerPhonesViewModel : ViewModelBase
    {
        private readonly Func<AgencyServerClient?> _client;
        private readonly Func<string> _address;
        private readonly Func<(string? Key, string Model)>? _ai;
        private readonly Func<string> _outside;
        private readonly Func<PhonePersonViewModel, bool> _show;
        private readonly Func<string, bool> _confirm;
        private readonly Action<string, IReadOnlyList<PhoneActionLine>> _showHistory;
        private readonly Func<PhonePasswordViewModel, bool> _askPassword;
        private ServerPhoneList? _list;
        private string _status = string.Empty;
        private bool _isStatusError;
        private bool _isBusy;
        private bool _isRefreshing;

        /// <param name="address">Where this PC finds the server; it goes into the QR code.</param>
        /// <param name="ai">The key and the model of this PC, for the people who may use the AI.</param>
        /// <param name="outside">The same over the internet, for a server that has not been told it yet.</param>
        public ServerPhonesViewModel(Func<AgencyServerClient?> client, Func<string> address, Func<PhonePersonViewModel, bool>? show = null, Func<string, bool>? confirm = null,
            Action<string, IReadOnlyList<PhoneActionLine>>? showHistory = null, Func<string>? outside = null, Func<(string? Key, string Model)>? ai = null, Func<PhonePasswordViewModel, bool>? askPassword = null)
        {
            _client = client;
            _ai = ai;
            _address = address;
            _outside = outside ?? (() => string.Empty);
            _show = show ?? (person => new Views.PhonePersonWindow(person) { Owner = Application.Current?.MainWindow }.ShowDialog() == true);
            _confirm = confirm ?? (text => AppMessageBox.Show(text, Res("PhonesTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);
            _showHistory = showHistory ?? ((title, lines) => new Views.PhoneHistoryWindow(title, lines) { Owner = Application.Current?.MainWindow }.ShowDialog());

            _askPassword = askPassword ?? (password => new Views.PhonePasswordWindow(password) { Owner = Application.Current?.MainWindow }.ShowDialog() == true);

            AddCommand = new AsyncRelayCommand(_ => OpenAsync(null, null), _ => !IsBusy && IsAvailable);
            EditCommand = Command(line => OpenAsync(line.Person, null));
            CodeCommand = Command(line => AccessAsync(line, (server, id) => server.NewPhoneCodeAsync(id)));
            PasswordCommand = Command(NewPasswordAsync);
            HistoryCommand = Command(line => RunAsync(async server =>
            {
                var actions = await server.GetPhoneHistoryAsync(line.Person.Id);
                _showHistory(string.Format(Res("PhonesHistoryTitleFmt"), line.Title), [.. actions.Select(ToLine)]);
            }));
            SwitchCommand = Command(line => line.IsOff || _confirm(string.Format(Res(line.Person.IsShared ? "PhonesOffSharedAsk" : "PhonesOffAskFmt"), line.Title))
                ? RunAsync(server => server.SwitchPhoneAsync(line.Person.Id, line.IsOff)) : Task.CompletedTask);
            DeleteCommand = Command(line => _confirm(string.Format(Res("PhonesDeleteAskFmt"), line.Title)) ? RunAsync(server => server.DeletePhoneAsync(line.Person.Id)) : Task.CompletedTask);

            ICommand Command(Func<PhoneLine, Task> run) => new AsyncRelayCommand(line => line is PhoneLine phone ? run(phone) : Task.CompletedTask, _ => !IsBusy);
        }

        public ICommand AddCommand { get; }
        public ICommand EditCommand { get; }
        public ICommand CodeCommand { get; }
        public ICommand PasswordCommand { get; }
        public ICommand HistoryCommand { get; }
        public ICommand SwitchCommand { get; }
        public ICommand DeleteCommand { get; }

        public ObservableCollection<PhoneLine> Lines { get; } = [];
        public bool IsVisible => _client() != null;
        /// <summary>False with an older server.</summary>
        public bool IsAvailable => _list != null;
        public string Summary { get; private set; } = string.Empty;
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        /// <summary>Also every few seconds while the list is on the screen.</summary>
        public async Task RefreshAsync()
        {
            if (_client() is not { } server || IsBusy || _isRefreshing)
                return;
            _isRefreshing = true;
            try
            {
                Fill(await server.GetPhonesAsync());
                if (IsStatusError)
                    SetStatus(string.Empty, false);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        private void Fill(ServerPhoneList? list)
        {
            _list = list;
            // An older server still has the one login for all phones. Switched off it is of no use to anybody; while it works, it can be switched off here.
            var people = (list?.People ?? []).Where(person => !person.IsShared || person.IsActive).ToList();
            var lines = people.Select(person => ToLine(person, list!)).ToList();
            // An open menu belongs to its row, so a row that is the same stays.
            if (Lines.Count != lines.Count)
            {
                Lines.Clear();
                lines.ForEach(Lines.Add);
            }
            else
                for (var i = 0; i < lines.Count; i++)
                    if (!IsSame(Lines[i], lines[i]))
                        Lines[i] = lines[i];
            Summary = list == null ? Res("PhonesOldServer") : string.Format(Res("PhonesOnlineFmt"), people.Count(person => person.IsOnline || person.IsPcOnline), people.Count);
            OnPropertyChanged(nameof(Summary));
            OnPropertyChanged(nameof(IsAvailable));
            CommandManager.InvalidateRequerySuggested();

            static bool IsSame(PhoneLine old, PhoneLine now) =>
                (old.Person.Id, old.Title, old.Details, old.StateText, old.State, old.PcText, old.PcState, old.HasPhone, old.HasPc) == (now.Person.Id, now.Title, now.Details, now.StateText, now.State, now.PcText, now.PcState, now.HasPhone, now.HasPc)
                && old.Person.Rights.SequenceEqual(now.Person.Rights) && (old.Person.Lines ?? ["*"]).SequenceEqual(now.Person.Lines ?? ["*"])
                && System.Text.Json.JsonSerializer.Serialize(old.Person.Limits) == System.Text.Json.JsonSerializer.Serialize(now.Person.Limits);
        }

        internal static PhoneLine ToLine(ServerPhonePerson person, ServerPhoneList list)
        {
            var title = person.IsShared ? Res("PhonesShared") : person.Name;
            var (text, state) = StateOf(person, list.Now);
            var (pcText, pcState) = StateOf(person.IsActive, person.IsPcOnline, null, person.PcSeen, list.Now);
            if (list.Pcs) // each device says its own
                (text, pcText) = ($"{Res("OnlinePhone")} · {text}", $"{(person.Pc is { Length: > 0 } pc ? string.Format(Res("OnlinePcFmt"), pc) : Res("OnlinePc"))} · {pcText}");
            var what = $"{FoldersText(person, list.Folders)} · {Res("PhonesRole_" + PhonePersonViewModel.RoleOf(person.Rights, person.OnPc))}";
            var details = person.IsShared ? string.Format(Res("PhonesSharedHintFmt"), person.Login) : person.Device.Length > 0 ? $"{person.Device} · {what}" : what;
            var initials = string.Concat(title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(word => char.ToUpper(word[0])));
            return new PhoneLine(person, title, initials, details, text, state, pcText, pcState);
        }

        private static string FoldersText(ServerPhonePerson person, List<ServerPhoneFolder> folders)
        {
            if (person.Lines == null)
                return Res("PhonesAllFolders");
            var names = folders.Where(folder => person.Lines.Contains(folder.Line))
                .Select(folder => person.Limits?.Any(limit => limit.Line == folder.Line) == true ? string.Format(Res("PhonesPartFmt"), folder.Name) : folder.Name).ToList();
            return names.Count > 0 ? string.Join(", ", names) : Res("PhonesNoFolders");
        }

        internal static (string Text, PhoneState State) StateOf(ServerPhonePerson person, DateTime now) => StateOf(person.IsActive, person.IsOnline, person.CodeUntil, person.LastSeen, now);

        private static (string Text, PhoneState State) StateOf(bool isActive, bool isOnline, DateTime? codeUntil, DateTime? lastSeen, DateTime now)
        {
            if (!isActive)
                return (Res("PhonesOff"), PhoneState.Off);
            if (isOnline)
                return (Res("PhonesOnline"), PhoneState.Online);
            if (codeUntil is { } until && until > now)
                return (string.Format(Res("PhonesWaitingFmt"), Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes))), PhoneState.Waiting);
            if (lastSeen is not { } seen)
                return (Res("PhonesNever"), PhoneState.Quiet);
            var ago = now - seen;
            return (ago.TotalMinutes < 60 ? string.Format(Res("PhonesMinutesFmt"), Math.Max(1, (int)ago.TotalMinutes))
                : ago.TotalHours < 24 ? string.Format(Res("PhonesHoursFmt"), (int)ago.TotalHours)
                : seen.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), PhoneState.Quiet);
        }

        private static PhoneActionLine ToLine(ServerPhoneAction action) => new(action.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), Res("PhonesDid_" + action.Action),
            string.Join(" · ", new[] { action.What, action.File, action.Folder }.Where(part => part.Length > 0)));

        private Task NewPasswordAsync(PhoneLine line)
        {
            string? own = null;
            if (_list?.Passwords == true)
            {
                var password = new PhonePasswordViewModel(line.Title, line.Person.Login);
                if (!_askPassword(password))
                    return Task.CompletedTask;
                own = password.Chosen;
            }
            else if (!_confirm(string.Format(Res("PhonesPasswordAskFmt"), line.Title))) // an older server makes it only by itself
                return Task.CompletedTask;
            return AccessAsync(line, (server, id) => server.NewPhonePasswordAsync(id, own));
        }

        private Task AccessAsync(PhoneLine line, Func<AgencyServerClient, int, Task<ServerPhoneAccess>> ask) => RunAsync(async server =>
            OpenWindow(server, line.Person, await ask(server, line.Person.Id), []));

        private Task OpenAsync(ServerPhonePerson? person, ServerPhoneAccess? access) => RunAsync(async server =>
        {
            if (await server.GetPhoneFirmsAsync() is { } firms)
                OpenWindow(server, person, access, firms);
            else
                SetStatus(Res("PhonesNoLimits"), true);
        });

        private void OpenWindow(AgencyServerClient server, ServerPhonePerson? person, ServerPhoneAccess? access, IReadOnlyList<ServerPhoneFirms> firms)
        {
            if (_list is { } list)
                _show(new PhonePersonViewModel(server, list, firms, _address(), person, access, _outside(), _ai));
        }

        private async Task RunAsync(Func<AgencyServerClient, Task> run)
        {
            if (_client() is not { } server || IsBusy)
                return;
            IsBusy = true;
            SetStatus(string.Empty, false);
            try
            {
                await run(server);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
            if (!IsStatusError)
                await RefreshAsync();
        }

        private void SetStatus(string text, bool isError)
        {
            IsStatusError = isError;
            Status = text;
        }
    }
}
