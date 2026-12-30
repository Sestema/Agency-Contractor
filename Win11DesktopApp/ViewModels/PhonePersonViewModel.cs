using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>A ready set of rights. Without a right of its own: "my own", whatever is ticked.</summary>
    public sealed class PhoneRole(string id, string[]? rights, string title, Action<PhoneRole> choose) : ViewModelBase
    {
        private bool _isChosen;

        public string Id { get; } = id;
        public string[]? Rights { get; } = rights;
        public string Title { get; } = title;
        public bool IsChosen
        {
            get => _isChosen;
            set => choose(this);
        }

        internal void Show(bool isChosen)
        {
            _isChosen = isChosen;
            OnPropertyChanged(nameof(IsChosen)); // the button has already moved on by itself
        }
    }

    /// <summary>One window in two steps: what the person may open, then how to get in (the QR code, or the login with the password).</summary>
    public sealed partial class PhonePersonViewModel : ViewModelBase
    {
        // The same words on the server (PhonePeople).
        public const string People = "people.see", Documents = "people.files", AddPeople = "people.add", EditPeople = "people.edit", ReplaceDocuments = "people.replace", Archive = "people.archive", Pay = "finance.pay", Rates = "finance.rates", Costs = "finance.costs",
            Candidates = "candidates.see", AddCandidates = "candidates.add", Vacancies = "vacancies.see", AddVacancies = "vacancies.add", UseAi = "ai", Send = "files.send",
            ChangePay = ServerPerson.ChangePay, ChangeInvoices = ServerPerson.ChangeInvoices, ChangeTemplates = ServerPerson.ChangeTemplates, Delete = ServerPerson.Delete, AddAdvances = ServerPerson.AddAdvances, DeleteCandidates = ServerPerson.DeleteCandidates, SeeErrors = ServerPerson.SeeErrors, AllTasks = ServerPerson.AllTasks;
        /// <summary>Of these the phone has nothing.</summary>
        private static readonly string[] OnlyOnPc = [ChangePay, ChangeInvoices, ChangeTemplates, Delete];
        private static readonly (string Name, string[] Rights)[] Groups =
        [
            ("people", [People, Documents, AddPeople, EditPeople, ReplaceDocuments, Archive]), ("finance", [Pay, Rates, Costs, AddAdvances, ChangePay]), ("candidates", [Candidates, AddCandidates, DeleteCandidates]), ("vacancies", [Vacancies, AddVacancies]), ("other", [UseAi, Send, AllTasks, SeeErrors, ChangeInvoices, ChangeTemplates, Delete]),
        ];
        public static readonly string[] AllRights = [.. Groups.SelectMany(group => group.Rights)];
        private const string OwnRole = "own", UsualRole = "recruiter"; // a new person sees no salaries until the owner says so
        private static readonly (string Name, string[] Rights)[] KnownRoles =
        [
            // To delete, to add advances from a phone and to see the errors of the programs are always ticks of their own.
            ("all", [.. AllRights.Where(right => right is not (Delete or DeleteCandidates or AddAdvances or SeeErrors or AllTasks))]), (UsualRole, [People, Candidates, AddCandidates, Vacancies, AddVacancies, UseAi, Send]), ("accountant", [People, Pay, Rates, Costs, ChangePay]), ("viewer", [People, Documents, Candidates, Vacancies]),
        ];

        /// <param name="onPc">Without a PC the rights that only a PC has do not make another role.</param>
        internal static string RoleOf(IEnumerable<string> rights, bool onPc = true)
        {
            var own = Of(rights);
            return KnownRoles.FirstOrDefault(role => Of(role.Rights).SetEquals(own)).Name ?? OwnRole;

            HashSet<string> Of(IEnumerable<string> all) => [.. onPc ? all : all.Except(OnlyOnPc)];
        }

        private readonly AgencyServerClient _client;
        private readonly string _address;
        private readonly int _id;
        private readonly Func<(string? Key, string Model)>? _ai;
        private readonly Action<string> _warn;
        private string _name;
        private string _login = string.Empty;
        private bool _isLoginTyped;
        private string _error = string.Empty;
        private bool _isBusy;
        private ServerPhoneAccess? _access;
        private string _outside;

        public PhonePersonViewModel(AgencyServerClient client, ServerPhoneList list, IReadOnlyList<ServerPhoneFirms> firms, string address, ServerPhonePerson? person, ServerPhoneAccess? access, string outside = "",
            Func<(string? Key, string Model)>? ai = null, Action<string>? warn = null)
        {
            _ai = ai;
            _warn = warn ?? ToastService.Instance.Warning;
            _client = client;
            _address = address.Trim().TrimEnd('/');
            _outside = list.Outside.Length > 0 ? list.Outside : outside.Trim().TrimEnd('/');
            if (_address.Length == 0)
                _address = _outside; // this PC knows the server only over the internet
            _access = access;
            _id = person?.Id ?? 0;
            _name = person?.Name ?? string.Empty;
            _login = person?.Login ?? string.Empty;
            HasDevices = list.Pcs;
            CanWritePassword = list.Passwords && IsNew;
            _onPhone = person?.OnPhone ?? true;
            _onPc = person?.OnPc ?? false;
            Rights = [.. Groups.Select(group => new PhoneTick(group.Name, Res("PhonesGroup_" + group.Name), Changed, firstIsNeeded: group.Name != "other",
                children: [.. group.Rights.Where(right => (HasDevices || !OnlyOnPc.Contains(right)) && (list.Advances || right != AddAdvances) && (list.CandidateDeletes || right != DeleteCandidates) && (list.Errors || right != SeeErrors) && (list.Tasks || right != AllTasks)).Select(right => new PhoneTick(right, Res("PhonesRight_" + right), Changed, person?.Rights.Contains(right) == true,
                    needs: right == ReplaceDocuments ? Documents : right == ChangePay ? Rates : null))]))];
            Roles = [.. KnownRoles.Append((OwnRole, null!)).Select(role => new PhoneRole(role.Item1, role.Item2, Res("PhonesRole_" + role.Item1), Choose))];
            if (person == null)
                Choose(Roles.First(role => role.Id == UsualRole));
            Everything = new PhoneTick("", Res("PhonesAllFolders"), Changed, isChosen: person == null || person.Lines == null, children: [.. list.Folders.Select(folder => ToTick(folder, firms, person))]) { IsExpanded = true };
            Changed();
            SaveCommand = new AsyncRelayCommand(_ => SaveAsync(), _ => !IsBusy);
        }

        public ICommand SaveCommand { get; }
        /// <summary>The changes of a known person are saved; a new one goes on to the QR code instead.</summary>
        public event Action? Finished;

        [GeneratedRegex(@"^[\p{L}\p{N}._@-]{3,40}\z")]
        private static partial Regex LoginRule(); // the same on the server

        public IReadOnlyList<PhoneRole> Roles { get; }
        public IReadOnlyList<PhoneTick> Rights { get; }
        /// <summary>All the folders, in them the agencies, in them the firms. A ticked folder or agency is also open for the firms that come later.</summary>
        public PhoneTick Everything { get; }
        public string Summary { get; private set; } = string.Empty;

        /// <summary>False with an older server, which knows only phones.</summary>
        public bool HasDevices { get; }
        private bool _onPhone, _onPc;
        /// <summary>From where the person may come in. The login, the password and the rights are the same on both.</summary>
        public bool OnPhone { get => _onPhone; set { if (SetProperty(ref _onPhone, value)) DevicesChanged(); } }
        public bool OnPc { get => _onPc; set { if (SetProperty(ref _onPc, value)) DevicesChanged(); } }

        private void DevicesChanged()
        {
            Changed();
            OnPropertyChanged(nameof(SaveText));
        }

        private PhoneTick ToTick(ServerPhoneFolder folder, IReadOnlyList<ServerPhoneFirms> all, ServerPhonePerson? person)
        {
            var isOpen = person == null || person.Lines == null || person.Lines.Contains(folder.Line);
            var limit = isOpen ? person?.Limits?.FirstOrDefault(limit => limit.Line == folder.Line) : null;
            var agencies = (all.FirstOrDefault(item => item.Line == folder.Line)?.Firms ?? []).GroupBy(firm => firm.Agency, StringComparer.OrdinalIgnoreCase)
                .OrderBy(agency => agency.Key.Length == 0).ThenBy(agency => agency.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(agency =>
                {
                    var isWhole = isOpen && (limit == null || limit.Agencies.Contains(agency.Key, StringComparer.OrdinalIgnoreCase));
                    PhoneTick[] firms = [.. agency.OrderBy(firm => firm.Name, StringComparer.CurrentCultureIgnoreCase).Select(firm => new PhoneTick(firm.Id, firm.Name, Changed,
                        isWhole || limit?.Firms.Contains(firm.Id, StringComparer.OrdinalIgnoreCase) == true, note: firm.IsHidden ? Res("PhonesHiddenFirm") : string.Empty))];
                    var tick = new PhoneTick(agency.Key, agency.Key.Length > 0 ? agency.Key : Res("PhonesNoAgency"), Changed, children: firms, note: string.Format(Res("PhonesFirmsFmt"), firms.Length));
                    tick.IsExpanded = tick.IsChosen == null;
                    return tick;
                }).ToArray();
            return new PhoneTick(folder.Line, folder.Name, Changed, isOpen && limit == null, agencies, agencies.Length == 0 ? Res("PhonesNoFirms") : string.Empty) { IsExpanded = true };
        }

        private void Choose(PhoneRole role)
        {
            if (role.Rights is { } rights)
                foreach (var group in Rights)
                    group.Choose(rights.Contains);
            Changed();
        }

        public bool IsNew => _id == 0;
        public bool IsForm => _access == null;
        public bool IsAccess => !IsForm;
        public string Title => IsForm ? Res(IsNew ? "PhonesNewTitle" : "PhonesEditTitle") : Name.Length > 0 ? Name : Res("PhonesShared");
        public string SaveText => Res(!IsNew ? "PhonesSave" : OnPhone ? "PhonesCreate" : "PhonesCreatePc");

        public string Name
        {
            get => _name;
            set
            {
                if (!SetProperty(ref _name, value ?? string.Empty) || !IsNew || _isLoginTyped)
                    return;
                _login = LoginFor(_name);
                OnPropertyChanged(nameof(Login));
            }
        }

        public string Login
        {
            get => _login;
            set
            {
                _isLoginTyped = !string.IsNullOrWhiteSpace(value);
                SetProperty(ref _login, value ?? string.Empty);
            }
        }

        /// <summary>For a new person, when the server takes it. A known one gets a new password from the list.</summary>
        public bool CanWritePassword { get; }
        private string _ownPassword = string.Empty;
        /// <summary>Empty: the server makes one.</summary>
        public string OwnPassword { get => _ownPassword; set { if (SetProperty(ref _ownPassword, value ?? string.Empty)) Error = string.Empty; } }

        internal static string LoginFor(string name)
        {
            var words = LatinAddress.ToLatin(name).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => string.Concat(word.Where(char.IsAsciiLetterOrDigit)));
            var login = string.Join('.', words.Where(word => word.Length > 0));
            return login.Length > 40 ? login[..40] : login;
        }

        public string Error { get => _error; private set => SetProperty(ref _error, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        private void Changed()
        {
            Error = string.Empty;
            if (Roles == null || Everything == null) // still being made
                return;
            var chosen = ChosenRights();
            var now = RoleOf(chosen, OnPc);
            foreach (var role in Roles)
                role.Show(role.Id == now);
            var firms = Everything.Children.SelectMany(folder => folder.Children).SelectMany(agency => agency.Children).ToList();
            Summary = string.Format(Res("PhonesSummaryFmt"), firms.Count(firm => firm.IsChosen == true), firms.Count, chosen.Length, Rights.Sum(group => group.Children.Count));
            OnPropertyChanged(nameof(Summary));
        }

        private string[] ChosenRights() => [.. Rights.SelectMany(group => group.Children).Where(right => right.IsChosen == true).Select(right => right.Id)];

        private (string[]? Lines, ServerPhoneLimit[]? Limits) ChosenFirms()
        {
            if (Everything.IsChosen == true)
                return (null, null);
            var open = Everything.Children.Where(folder => folder.IsChosen != false).ToList();
            // The firms of a whole agency are named too: they stay open when the agency gets another name.
            ServerPhoneLimit[] limits = [.. open.Where(folder => folder.IsChosen == null).Select(folder => new ServerPhoneLimit(folder.Id,
                [.. folder.Children.Where(agency => agency.IsChosen == true).Select(agency => agency.Id)], [.. folder.Leaves.Where(firm => firm.IsChosen == true).Select(firm => firm.Id)]))];
            return ([.. open.Select(folder => folder.Id)], limits.Length > 0 ? limits : null);
        }

        private string FindMistake()
        {
            var rights = ChosenRights();
            return string.IsNullOrWhiteSpace(Name) ? "PhonesNameNeeded"
                : IsNew && !LoginRule().IsMatch(Login.Trim()) ? "ServerLoginBad"
                : CanWritePassword && OwnPassword.Length > 0 && PhonePasswordRule.FindMistake(OwnPassword, Login) is { Length: > 0 } mistake ? mistake
                : !OnPhone && !OnPc ? "PhonesDeviceNeeded"
                : !rights.Any(right => right is People or Pay or Candidates or Vacancies) ? "PhonesRightNeeded"
                : rights.Contains(UseAi) && !OnPc && !rights.Any(right => right is AddPeople or ReplaceDocuments or AddCandidates or AddVacancies) ? "PhonesAiNeeds"
                : Everything.IsChosen == false ? "PhonesFirmNeeded"
                : string.Empty;
        }

        /// <summary>Whoever opens the AI for somebody also gives the key for it: it goes to the server, which never gives it back.</summary>
        private async Task GiveAiAsync(string[] rights)
        {
            if (_ai == null || !rights.Contains(UseAi))
                return;
            try
            {
                if (await _client.GetAiAsync() is not { IsOn: false })
                    return; // already there, or an older server without it
                var (key, model) = _ai();
                if (string.IsNullOrWhiteSpace(key))
                    _warn(Res("PhoneAiNoKey"));
                else
                    await _client.GiveAiAsync(key, model);
            }
            catch (AgencyServerException ex) // the person is saved all the same
            {
                LoggingService.LogWarning("PhonePersonViewModel.GiveAi", ex.MessageKey);
                _warn(Res("PhoneAiNotGiven"));
            }
        }

        internal async Task SaveAsync()
        {
            var mistake = FindMistake();
            Error = mistake.Length > 0 ? Res(mistake) : string.Empty;
            if (mistake.Length > 0)
                return;
            IsBusy = true;
            try
            {
                var rights = ChosenRights();
                var (lines, limits) = ChosenFirms();
                if (!IsNew)
                {
                    await _client.ChangePhoneAsync(_id, Name.Trim(), rights, lines, limits, OnPhone, OnPc);
                    await GiveAiAsync(rights);
                    Finished?.Invoke();
                    return;
                }
                _access = await _client.AddPhoneAsync(Name.Trim(), Login.Trim(), rights, lines, limits, OnPhone, OnPc, CanWritePassword && OwnPassword.Length > 0 ? OwnPassword : null);
                await GiveAiAsync(rights);
                foreach (var name in new[] { nameof(IsForm), nameof(IsAccess), nameof(Title), nameof(LoginText), nameof(Password), nameof(HasPassword), nameof(HasCode), nameof(Qr), nameof(CodeHint), nameof(ByHandTitle), nameof(ShowPcHint) })
                    OnPropertyChanged(name);
            }
            catch (AgencyServerException ex)
            {
                Error = Res(ex.MessageKey == "ServerErrorChanged" ? "PhonesLoginTaken" : ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        // ---- The second step ----

        public string LoginText => _access?.Login ?? string.Empty;
        public string Password => _access?.Password ?? string.Empty;
        public bool HasPassword => Password.Length > 0;
        public bool HasCode => !string.IsNullOrEmpty(_access?.Code);
        public string ByHandTitle => Res(!OnPc ? "PhonesByHand" : HasCode ? "PhonesByHandPc" : "PhonesForPc");
        public bool ShowPcHint => HasPassword && OnPc;
        /// <summary>Everything to type on the PC.</summary>
        internal string PcText => string.Join(Environment.NewLine, new[] { _address, Outside }.Where(address => address.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(address => $"{Res("DataSourceAddress")}: {address}").Append($"{Res("DataSourceLogin")}: {LoginText}").Append($"{Res("DataSourcePassword")}: {Password}"));
        public string CodeHint => _access?.CodeUntil is { } until ? string.Format(Res("PhonesCodeHintFmt"), until.ToLocalTime()) : string.Empty;
        public string Address => _address;
        public ImageSource? Qr => HasCode ? QrImage.Make(QrText(_access!.Code!, _address, Outside)) : null;

        /// <summary>The phone tries the addresses one after another. Neither the login nor the password is inside.</summary>
        internal static string QrText(string code, params string[] addresses) =>
            "agencycontractor://join?" + string.Concat(addresses.Where(address => address.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(address => $"s={Uri.EscapeDataString(address)}&")) + "c=" + code;

        /// <summary>The address over the internet. One for all the phones, so the server keeps it.</summary>
        public string Outside
        {
            get => _outside;
            set
            {
                if (SetProperty(ref _outside, (value ?? string.Empty).Trim().TrimEnd('/')))
                    _ = SaveOutsideAsync(_outside);
            }
        }

        private async Task SaveOutsideAsync(string address)
        {
            try
            {
                await _client.SavePhoneOutsideAsync(address);
                Error = string.Empty;
                OnPropertyChanged(nameof(Qr));
            }
            catch (AgencyServerException ex)
            {
                Error = Res(ex.MessageKey == "ServerErrorBadName" ? "PhonesOutsideBad" : ex.MessageKey);
            }
        }
    }
}
