using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <param name="Who">The login, the device and the version.</param>
    public sealed record ServerErrorLine(ServerKnownError Error, string Title, string Who, string At, string Times)
    {
        public bool IsPhone => Error.IsPhone;
        public bool IsNew => Error.IsNew;
        public string Text => Error.Text;
    }

    /// <summary>What went wrong in the programs of all people, phones and PCs. Only for the owner; the server throws every line away after some days.</summary>
    public sealed class ServerErrorsViewModel : ViewModelBase
    {
        private readonly Func<AgencyServerClient?> _client;
        private readonly Func<bool> _confirm;
        private readonly Action<string> _copy;
        private readonly Action<ServerErrorsViewModel> _show;
        private int _days = 7;
        private bool _isBusy;
        private string _status = string.Empty;
        private bool _isStatusError;

        public ServerErrorsViewModel(Func<AgencyServerClient?> client, Func<bool>? confirm = null, Action<string>? copy = null, Action<ServerErrorsViewModel>? show = null)
        {
            _client = client;
            _confirm = confirm ?? (() => AppMessageBox.Show(Res("ErrorsClearText"), Res("ErrorsClearTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);
            _copy = copy ?? Clipboard.SetText;
            _show = show ?? (errors => new Views.ServerErrorsWindow(errors) { Owner = Application.Current?.MainWindow }.ShowDialog());
            OpenCommand = new AsyncRelayCommand(_ => OpenAsync(), _ => !_isBusy);
            CopyCommand = new RelayCommand(_ => Copy(), _ => HasLines);
            ClearCommand = new AsyncRelayCommand(_ => ClearAsync(), _ => !_isBusy && HasLines);
        }

        public ICommand OpenCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand ClearCommand { get; }

        /// <summary>False with an older server.</summary>
        public bool IsAvailable { get; private set; }
        public IReadOnlyList<ServerErrorLine> Lines { get; private set; } = [];
        public bool HasLines => Lines.Count > 0;
        public string Note { get; private set; } = string.Empty;
        public bool HasNew => Lines.Any(line => line.IsNew);
        public string NewText => string.Format(Res("ErrorsNewFmt"), Lines.Count(line => line.IsNew));
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }

        /// <summary>When the settings open; without connection the page itself says it.</summary>
        public async Task RefreshAsync()
        {
            try
            {
                await LoadAsync();
            }
            catch (AgencyServerException)
            {
            }
        }

        private async Task LoadAsync()
        {
            var list = ServerWorkspace.Person == null && _client() is { } server ? await server.GetErrorsAsync() : null;
            IsAvailable = list != null;
            _days = list?.Days ?? _days;
            Fill([.. (list?.Errors ?? []).Select(ToLine)]);
        }

        private void Fill(IReadOnlyList<ServerErrorLine> lines)
        {
            Lines = lines;
            Note = string.Format(Res("ErrorsNoteFmt"), _days);
            foreach (var name in new[] { nameof(IsAvailable), nameof(Lines), nameof(HasLines), nameof(Note), nameof(HasNew), nameof(NewText) })
                OnPropertyChanged(name);
            CommandManager.InvalidateRequerySuggested();
        }

        internal async Task OpenAsync()
        {
            SetStatus(string.Empty, false);
            await TryAsync(async server =>
            {
                await LoadAsync();
                if (Lines.Where(line => line.IsNew).Select(line => line.Error.Id).ToList() is { Count: > 0 } fresh)
                    await server.SeeErrorsAsync(fresh);
            });
            _show(this);
            // The dots of the new ones are there as long as the window is.
            Fill([.. Lines.Select(line => line with { Error = line.Error with { IsNew = false } })]);
        }

        internal Task ClearAsync() => _confirm() ? TryAsync(async server =>
        {
            await server.ClearErrorsAsync();
            Fill([]);
            SetStatus(string.Empty, false);
        }) : Task.CompletedTask;

        private async Task TryAsync(Func<AgencyServerClient, Task> what)
        {
            if (_client() is not { } server)
                return;
            _isBusy = true;
            try
            {
                await what(server);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                _isBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void Copy()
        {
            try
            {
                _copy(ReportOf(Lines));
                SetStatus(Res("DlgCopied"), false);
            }
            catch (System.Runtime.InteropServices.ExternalException) // another program holds the clipboard
            {
                SetStatus(Res("ErrorsNotCopied"), true);
            }
        }

        /// <summary>For somebody who repairs the program: everything that is known, in plain words of the code. The same as from the phone.</summary>
        internal static string ReportOf(IEnumerable<ServerErrorLine> lines) => string.Join("\r\n\r\n", lines.Select(line => line.Error).Select(error => string.Join("\r\n", new[]
        {
            TimeOf(error.LastAt) + (error.Count > 1 ? $" (x{error.Count}, {TimeOf(error.FirstAt)})" : string.Empty),
            (error.IsPhone ? "iPhone" : "PC") + " | " + string.Join(" | ", new[] { error.Device, error.System, error.Version, error.Login }.Where(part => part.Length > 0)),
            $"{error.Place}: {error.Text}",
            error.Trace.ReplaceLineEndings("\r\n"),
        }.Where(part => part.Length > 0))));

        internal static ServerErrorLine ToLine(ServerKnownError error) => new(error, PlaceOf(error),
            string.Join(" · ", new[] { error.Login, error.Device, error.Version }.Where(part => part.Length > 0)), TimeOf(error.LastAt), error.Count > 1 ? $"×{error.Count}" : string.Empty);

        private static string TimeOf(DateTime at) => at.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

        /// <summary>The screen of a phone in the words of the program; of a PC it is a part of the code.</summary>
        private static string PlaceOf(ServerKnownError error) => !error.IsPhone ? error.Place : error.Place switch
        {
            "menu" => Res("InvoicesSectionHome"),
            "finance" or "newAdvance" => Res("FinTabFinances"),
            "people" or "card" or "editPerson" or "newEmployee" => Res("BtnEmployees"),
            "archive" or "archivePerson" or "restorePerson" => Res("BtnArchive"),
            "problems" => Res("BtnProblems"),
            "candidates" or "newCandidate" or "editCandidate" => Res("BtnCandidates"),
            "vacancies" or "vacancy" or "newVacancy" or "editVacancy" or "advert" or "picture" => Res("BtnVacancies"),
            "settings" or "icon" => Res("SettingsTitle"),
            _ => error.Place,
        };

        private void SetStatus(string text, bool isError)
        {
            IsStatusError = isError;
            Status = text;
        }
    }
}
