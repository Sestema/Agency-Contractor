using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public class MainWindowViewModel : ViewModelBase
    {
        private readonly NavigationService _navigationService;

        public ViewModelBase? CurrentView => _navigationService.CurrentView;

        public void OpenMainPage() => _navigationService.NavigateTo<MainViewModel>();

        /// <summary>The strip over every page.</summary>
        public bool HasNoData { get; }
        public ICommand ConnectCommand { get; }

        public MainWindowViewModel(NavigationService navigationService, AppSettingsService settingsService)
        {
            _navigationService = navigationService;
            HasNoData = settingsService.HasNoData;
            ConnectCommand = new AsyncRelayCommand(async _ => await ((App)System.Windows.Application.Current).AskForConnectionAsync(await DataFolder.CheckAsync(settingsService.KnownFolder)));
            _navigationService.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(NavigationService.CurrentView))
                {
                    OnPropertyChanged(nameof(CurrentView));
                }
            };
        }
    }
}
