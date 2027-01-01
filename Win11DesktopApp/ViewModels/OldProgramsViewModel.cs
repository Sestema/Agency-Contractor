using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// Settings → Servers: whether programs that are too old may change the data. An older one does not know the newer fields and loses them
    /// when it saves. Only the owner sees it.
    /// </summary>
    public sealed class OldProgramsViewModel : ViewModelBase
    {
        private readonly Func<AgencyServerClient?> _client;
        private readonly Func<string, bool> _confirm;
        private ServerOldPrograms? _state;
        private string _status = string.Empty;
        private bool _isBusy;

        public OldProgramsViewModel(Func<AgencyServerClient?> client, Func<string, bool>? confirm = null)
        {
            _client = client;
            _confirm = confirm ?? (text => AppMessageBox.Show(text, Res("OldProgramsTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes);
            SwitchCommand = new AsyncRelayCommand(_ => SwitchAsync(), _ => !IsBusy && IsAvailable);
        }

        public ICommand SwitchCommand { get; }
        /// <summary>False with an older server.</summary>
        public bool IsAvailable => _state != null;
        public bool IsOn => _state?.IsOn == true;
        public bool HasOld => _state?.Pcs.Count > 0;
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }
        /// <summary>What did not work.</summary>
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public string Hint => string.Format(Res("OldProgramsHintFmt"), _state?.Needed);
        public string PcsText => _state is not { } state ? string.Empty
            : HasOld ? string.Format(Res("OldProgramsPcsFmt"), Names(state)) : string.Format(Res("OldProgramsNoneFmt"), state.Days, state.Needed);

        private static string Names(ServerOldPrograms state) =>
            string.Join(", ", state.Pcs.Select(pc => pc.Version.Length > 0 ? $"{pc.Name} ({pc.Version})" : pc.Name));

        public Task RefreshAsync() => RunAsync(server => server.GetOldProgramsAsync());

        private async Task SwitchAsync()
        {
            var turnOn = !IsOn;
            // Who would be stopped is asked anew: the list on the screen may be an hour old.
            if (turnOn)
            {
                await RefreshAsync();
                if (Status.Length > 0 || _state is not { } state || HasOld && !_confirm(string.Format(Res("OldProgramsAskFmt"), Names(state))))
                {
                    Tell();
                    return;
                }
            }
            await RunAsync(async server => await server.SetOldProgramsAsync(turnOn));
        }

        private async Task RunAsync(Func<AgencyServerClient, Task<ServerOldPrograms?>> ask)
        {
            if (ServerWorkspace.Person != null || _client() is not { } server || IsBusy)
                return;
            IsBusy = true;
            try
            {
                _state = await ask(server);
                Status = string.Empty;
            }
            catch (AgencyServerException ex)
            {
                Status = Res(ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                Tell();
            }
        }

        // Also when nothing has changed: a touch has already turned the tick on the screen.
        private void Tell()
        {
            foreach (var name in new[] { nameof(IsAvailable), nameof(IsOn), nameof(HasOld), nameof(Hint), nameof(PcsText) })
                OnPropertyChanged(name);
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
