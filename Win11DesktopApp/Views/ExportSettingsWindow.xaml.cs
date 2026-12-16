using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Views
{
    public partial class ExportSettingsWindow : Window
    {
        private readonly AppSettingsService _appSettingsService;
        private readonly ObservableCollection<ExportColumnItem> _columns;
        private readonly ToolTip _largePreview = new() { Placement = PlacementMode.Bottom, VerticalOffset = 6 };
        private SalaryExportStyle _selectedStyle = SalaryExportStyles.All[0];

        public ExportSettingsWindow(AppSettingsService appSettingsService, ObservableCollection<ExportColumnItem> columns)
        {
            _appSettingsService = appSettingsService ?? throw new ArgumentNullException(nameof(appSettingsService));
            _columns = columns ?? throw new ArgumentNullException(nameof(columns));
            InitializeComponent();

            // On a small screen the window shrinks to fit; the content then scrolls.
            var screen = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, screen.Width);
            Width = Math.Min(Width, screen.Width - 20);
            Height = Math.Min(Height, screen.Height - 20);

            HideZeroPayoutBox.IsChecked = _appSettingsService.Settings.SalaryExportHideZeroPayout;
            FontSizeSlider.Value = SalaryExportFontScale.Clamp(_appSettingsService.Settings.SalaryExportFontStep);
            UpdateFontSizeLabel();
            ExportColumnsList.ItemsSource = _columns;
            BuildStyleCards();
            Deactivated += (_, _) => _largePreview.IsOpen = false;
            Closing += (_, _) => SaveSettings();
            Closed += (_, _) => _largePreview.IsOpen = false;
        }

        private void BuildStyleCards()
        {
            _selectedStyle = SalaryExportStyles.Get(_appSettingsService.Settings.SalaryExportStyle);
            foreach (var style in SalaryExportStyles.All)
            {
                var card = new RadioButton
                {
                    Style = (Style)FindResource("StyleCard"),
                    GroupName = "SalaryExportStyle",
                    Content = new Viewbox { Child = new SalaryStylePreview(style), Stretch = Stretch.Uniform },
                    IsChecked = style == _selectedStyle
                };
                card.SetResourceReference(TagProperty, style.NameKey);
                card.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, style.NameKey);
                card.Checked += (_, _) =>
                {
                    _selectedStyle = style;
                    ApplyToSettings();
                };
                var preview = new SalaryStylePreview(style);
                card.MouseEnter += (_, _) => ShowLargePreview(card, preview);
                card.MouseLeave += (_, _) => _largePreview.IsOpen = false;
                StyleCards.Children.Add(card);
            }
        }

        // Opened by hand, not as the ToolTip of a card: Windows keeps such a tooltip while the mouse moves towards it,
        // so on the way to the next card the preview of the previous one stayed on the screen.
        private void ShowLargePreview(RadioButton card, SalaryStylePreview preview)
        {
            _largePreview.IsOpen = false;
            _largePreview.Content = preview;
            _largePreview.PlacementTarget = card;
            _largePreview.IsOpen = true;
        }

        private void HideZeroPayout_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            ApplyToSettings();
        }

        private void FontSizeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || FontSizeSlider == null) return;
            ApplyToSettings();
            UpdateFontSizeLabel();
        }

        private void SaveSettings()
        {
            try
            {
                ApplyToSettings();
                _ = _appSettingsService.SaveSettingsImmediate();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ExportSettingsWindow.SaveSettings", ex);
            }
        }

        private void ApplyToSettings()
        {
            var settings = _appSettingsService.Settings;
            settings.SalaryExportHideZeroPayout = HideZeroPayoutBox?.IsChecked == true;
            settings.SalaryExportFontStep = SalaryExportFontScale.Clamp((int)Math.Round(FontSizeSlider?.Value ?? settings.SalaryExportFontStep));
            settings.SalaryExportStyle = _selectedStyle.Key;
            settings.SalaryExportHiddenColumns = _columns
                .Where(c => !c.IsRequired && !c.IsSelected)
                .Select(c => c.Key)
                .ToList();
        }

        private void UpdateFontSizeLabel()
        {
            if (FontSizeValueText == null || FontSizeSlider == null) return;
            FontSizeValueText.Text = SalaryExportFontScale.Clamp((int)Math.Round(FontSizeSlider.Value)).ToString();
        }
    }
}
