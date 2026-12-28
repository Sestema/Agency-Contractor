using System;
using Microsoft.Extensions.DependencyInjection;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Services
{
    public class NavigationService : ViewModelBase
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly AppSettingsService? _settings;
        private ViewModelBase? _currentView;

        public NavigationService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _settings = serviceProvider.GetService<AppSettingsService>();
        }

        public ViewModelBase? CurrentView
        {
            get => _currentView;
            set
            {
                _currentView = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Without a folder or a server there is nothing to show and nowhere to save.</summary>
        private bool IsClosed(Type page) => _settings is { HasNoData: true } && page != typeof(MainViewModel) && page != typeof(SettingsViewModel);

        public void NavigateTo(ViewModelBase viewModel)
        {
            if (IsClosed(viewModel.GetType()))
                return;

            if (_currentView is ICleanable cleanable)
                cleanable.Cleanup();

            CurrentView = viewModel;
        }

        public void NavigateTo<TViewModel>() where TViewModel : ViewModelBase
        {
            if (IsClosed(typeof(TViewModel)))
                return;
            var viewModel = _serviceProvider.GetRequiredService<TViewModel>();
            NavigateTo(viewModel);
        }
    }
}
