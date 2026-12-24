using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// Gives the Gemini key of this PC to the agency server, so that the people of the owner can use the AI on their phones and PCs. They never get the key
    /// itself, and the server never gives it back.
    /// </summary>
    public sealed class PhoneAiViewModel : ViewModelBase
    {
        private readonly Func<AgencyServerClient?> _client;
        private readonly Func<(string? Key, string Model)> _ai;
        private ServerAiState? _state;
        private string _status = string.Empty;
        private bool _isError;
        private bool _isBusy;

        public PhoneAiViewModel(Func<AgencyServerClient?> client, Func<(string? Key, string Model)> ai)
        {
            _client = client;
            _ai = ai;
            GiveCommand = new AsyncRelayCommand(_ => RunAsync(async server =>
            {
                var (key, model) = _ai();
                return await server.GiveAiAsync(key!, model);
            }), _ => !IsBusy && !string.IsNullOrWhiteSpace(_ai().Key));
            RemoveCommand = new AsyncRelayCommand(_ => RunAsync(async server => await server.RemoveAiAsync()), _ => !IsBusy);
        }

        public ICommand GiveCommand { get; }
        public ICommand RemoveCommand { get; }

        public bool IsVisible => ServerWorkspace.Person == null && _client() != null;
        public bool IsOn => _state?.IsOn == true;
        public bool CanGive => _state != null;
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsError { get => _isError; private set => SetProperty(ref _isError, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        public Task RefreshAsync() => RunAsync(server => server.GetAiAsync());

        /// <summary>
        /// Another key or model on this PC. The people have to work with the same one, also those who got the tick when there was no key yet.
        /// </summary>
        public async Task KeyChangedAsync()
        {
            while (IsBusy)
                await Task.Delay(100);
            if (!IsVisible || _ai() is not { Key: { Length: > 0 } key, Model: var model })
                return;
            await RunAsync(async server =>
            {
                if (await server.GetAiAsync() is not { } state)
                    return null;
                var isNeeded = state.IsOn || (await server.GetPhonesAsync())?.People.Exists(person => !person.IsShared && Array.IndexOf(person.Rights, ServerPerson.UseAi) >= 0) == true;
                return isNeeded ? await server.GiveAiAsync(key, model) : state;
            });
        }

        private async Task RunAsync(Func<AgencyServerClient, Task<ServerAiState?>> ask)
        {
            if (_client() is not { } server || IsBusy)
                return;
            IsBusy = true;
            try
            {
                _state = await ask(server);
                IsError = false;
                Status = _state switch
                {
                    null => Res("PhoneAiOldServer"),
                    { IsOn: true } on => string.Format(Res("PhoneAiOnFmt"), on.Texts, on.TextsADay, on.Pictures, on.PicturesADay, on.Documents, on.DocumentsADay, on.Computers),
                    _ => Res("PhoneAiOff"),
                };
            }
            catch (AgencyServerException ex)
            {
                IsError = true;
                Status = Res(ex.MessageKey == "ServerErrorBadName" ? "PhoneAiBadKey" : ex.MessageKey);
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(IsOn));
                OnPropertyChanged(nameof(CanGive));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
}
