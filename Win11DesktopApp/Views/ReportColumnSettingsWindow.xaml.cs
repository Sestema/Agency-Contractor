using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Views
{
    public class ReportColumnDisplayItem : INotifyPropertyChanged
    {
        private bool _isVisible;

        public string Key { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public bool CanToggle { get; init; } = true;
        public double Width { get; set; }

        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                var target = CanToggle ? value : true;
                if (_isVisible == target)
                    return;

                _isVisible = target;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>Report, employee list: which columns are shown. Their order is changed in the table itself.</summary>
    public partial class ReportColumnSettingsWindow : Window
    {
        private static readonly (string TitleKey, string[] Columns)[] Groups =
        {
            ("ReportColumnsGroupPerson", new[] { "name", "phone", "birthDate", "gender", "citizenship", "rodneCislo", "birthCity", "birthCountry", "highestEducation" }),
            ("ReportColumnsGroupDocuments", new[] { "type", "documentType", "passportExpiry", "visaExpiry", "insuranceExpiry", "passportNumber", "passportIssuedBy", "visaNumber", "visaStartDate", "visaAuthority" }),
            ("ReportColumnsGroupWork", new[] { "startDate", "endDate", "position", "positionCode", "agency", "workAddress" }),
            ("ReportColumnsGroupAddressBank", new[] { "addressCz", "addressAbroad", "bankAccount", "bankName" })
        };

        private readonly ReportColumnLayoutService _reportColumnLayoutService;

        /// <summary>In the order of the table.</summary>
        private List<ReportColumnDisplayItem> _items = new();

        public ReportColumnSettingsWindow(ReportColumnLayoutService reportColumnLayoutService)
        {
            _reportColumnLayoutService = reportColumnLayoutService ?? throw new ArgumentNullException(nameof(reportColumnLayoutService));
            InitializeComponent();
            ShowColumns(_reportColumnLayoutService.GetEffectiveEmployeeColumns());
        }

        private void ShowColumns(IEnumerable<AppSettingsService.ReportColumnSetting> columns)
        {
            _items = columns.Select(col => new ReportColumnDisplayItem
            {
                Key = col.Key,
                DisplayName = L(_reportColumnLayoutService.GetEmployeeColumnHeaderResourceKey(col.Key)),
                CanToggle = !string.Equals(col.Key, "name", StringComparison.OrdinalIgnoreCase),
                IsVisible = col.IsVisible,
                Width = col.Width
            }).ToList();

            GroupsList.ItemsSource = Groups.Select(group => new
            {
                Title = L(group.TitleKey),
                Columns = group.Columns.Select(key => _items.First(item => item.Key == key)).ToList()
            }).ToList();
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
            => ShowColumns(_reportColumnLayoutService.GetDefaultEmployeeColumns());

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            _reportColumnLayoutService.SaveEmployeeColumnLayout(_items.Select((item, index) => new AppSettingsService.ReportColumnSetting
            {
                Key = item.Key,
                IsVisible = item.IsVisible,
                DisplayIndex = index,
                Width = item.Width
            }));
            DialogResult = true;
        }

        private static string L(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }
}
