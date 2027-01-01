using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    /// <summary>Settings: moves a whole firm from another workspace folder into the current one.</summary>
    public partial class FirmTransferWindow : Window
    {
        private sealed class Decision
        {
            public FirmTransferPerson Person { get; init; } = new();
            public string Name => Person.Source.FullName;
            public string Reason { get; init; } = string.Empty;
            public bool IsIncluded { get => Person.IsIncluded; set => Person.IsIncluded = value; }
        }

        private readonly FirmTransferService _service;
        private readonly IReadOnlyList<WorkspaceItem> _workspaces;
        private readonly string _targetName;
        private readonly string _currencySymbol;

        private List<EmployerCompany> _firms = new();
        private FirmTransferPlan? _plan;
        private int _reading;
        private bool _isMoving;

        public FirmTransferWindow(FirmTransferService service, string targetRoot, string currencySymbol)
        {
            InitializeComponent();
            _service = service;
            _currencySymbol = currencySymbol;
            _workspaces = service.GetSources();
            _targetName = AppSettingsService.SafeWorkspaceDisplayName(targetRoot);
            TargetText.Text = string.Format(L("FirmMoveHintFmt"), _targetName);
            WorkspaceBox.ItemsSource = _workspaces.Select(workspace => workspace.DisplayName).ToList();
            ShowMessage(L(_workspaces.Count > 0 ? "FirmMovePick" : "WizImportNoFolders"));
            if (_workspaces.Count == 1)
                WorkspaceBox.SelectedIndex = 0;
        }

        private async void WorkspaceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (WorkspaceBox.SelectedIndex < 0)
                return;
            var root = _workspaces[WorkspaceBox.SelectedIndex].FolderPath;
            FirmBox.ItemsSource = null;
            var firms = await ReadAsync(() => FirmTransferService.ReadFirms(root));
            if (firms == null)
                return;

            _firms = firms;
            FirmBox.ItemsSource = firms.Select(firm => firm.Name).ToList();
            ShowMessage(L(firms.Count > 0 ? "FirmMovePick" : "FirmMoveNoFirms"));
        }

        private async void FirmBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FirmBox.SelectedIndex < 0 || WorkspaceBox.SelectedIndex < 0)
                return;
            var root = _workspaces[WorkspaceBox.SelectedIndex].FolderPath;
            var id = _firms[FirmBox.SelectedIndex].Id;
            var plan = await ReadAsync(() => _service.ReadPlan(root, id));
            if (plan != null)
                ShowPlan(plan);
        }

        /// <summary>Reads in the background. Returns null when it failed or something else was picked meanwhile.</summary>
        private async Task<T?> ReadAsync<T>(Func<T> read) where T : class
        {
            var current = ++_reading;
            _plan = null;
            MoveButton.IsEnabled = false;
            ShowMessage(L("FirmMoveReading"));
            try
            {
                var result = await Task.Run(read);
                return current == _reading ? result : null;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("FirmTransferWindow.Read", ex.ToString());
                if (current == _reading)
                    ShowMessage(ex.Message);
                return null;
            }
        }

        private void ShowMessage(string text)
        {
            Message.Text = text;
            Message.Visibility = Visibility.Visible;
            Preview.Visibility = Visibility.Collapsed;
        }

        private void ShowPlan(FirmTransferPlan plan)
        {
            _plan = plan;
            Message.Visibility = Visibility.Collapsed;
            Preview.Visibility = Visibility.Visible;
            Preview.ScrollToTop();

            var decisions = plan.People.Where(person => person.NeedsDecision)
                .Select(person => new Decision { Person = person, Reason = BuildReason(person) }).ToList();
            DecisionsList.ItemsSource = decisions;
            DecisionsPanel.Visibility = decisions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var notes = new List<string>();
            if (plan.Problem.Length > 0)
                notes.Add(plan.Problem);
            if (plan.NotDownloadedCount > 0)
                notes.Add(string.Format(L("FirmMoveDownloadFmt"), plan.NotDownloadedCount));
            notes.Add(L("FirmMoveCloseOthers"));
            NotesText.Text = string.Join(Environment.NewLine, notes.Select(note => "• " + note));
            NotesBox.Visibility = Visibility.Visible;

            MoveButton.IsEnabled = plan.Problem.Length == 0;
            UpdateTotals();
        }

        private static string BuildReason(FirmTransferPerson person)
        {
            var parts = new List<string>();
            if (person.IsFormer)
                parts.Add(string.Format(L("FirmMoveFormerFmt"), person.Source.FirmName));
            if (person.AlreadyInFirm.Length > 0)
                parts.Add(string.Format(L("FirmMoveDuplicateFmt"), person.AlreadyInFirm));
            return string.Join(" ", parts);
        }

        private void Decision_Click(object sender, RoutedEventArgs e) => UpdateTotals();

        private void UpdateTotals()
        {
            if (_plan == null)
                return;
            var people = _plan.People.Where(person => person.IsIncluded).ToList();
            SummaryText.Text = string.Join(Environment.NewLine,
                string.Format(L("FirmMoveActiveFmt"), people.Count(person => !person.GoesToArchive)),
                string.Format(L("FirmMoveArchivedFmt"), people.Count(person => person.GoesToArchive)),
                string.Format(L("FirmMoveTemplatesFmt"), _plan.TemplateCount));

            var months = _plan.GetMonths();
            MonthsPanel.Visibility = months.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MonthsList.ItemsSource = months.Select(month => new
            {
                Month = $"{month.Month:D2}.{month.Year}",
                People = string.Format(L("FirmMovePeopleCountFmt"), month.People),
                Hours = string.Format(L("FirmMoveHoursFmt"), SalaryViewModel.FormatHours(month.Hours)),
                Net = SalaryViewModel.FormatMoneyWhole(month.Net) + " " + _currencySymbol
            }).ToList();
        }

        private async void Move_Click(object sender, RoutedEventArgs e)
        {
            if (_plan is not { } plan || _isMoving || !PolicyService.EnsureWriteAllowed(L("FirmMoveTitle")))
                return;
            if (AppMessageBox.Show(this, string.Format(L("FirmMoveConfirmFmt"), plan.Company.Name, _targetName), L("FirmMoveTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            SetMoving(true);
            try
            {
                var result = await _service.MoveAsync(plan, new Progress<string>(text => { if (_isMoving) ShowMessage(text); }));
                SetMoving(false);
                _plan = null;
                MoveButton.Visibility = Visibility.Collapsed;
                Pickers.IsEnabled = false;
                CloseButton.Content = L("DetBtnClose");
                ShowMessage(string.Join(Environment.NewLine + Environment.NewLine,
                    result.Warnings.Prepend(string.Format(L("FirmMoveDoneFmt"), plan.Company.Name, result.People, result.Months))));
            }
            catch (Exception ex)
            {
                SetMoving(false);
                MoveButton.IsEnabled = false;
                ShowMessage(string.Format(L("FirmMoveFailedFmt"), ex.Message));
            }
        }

        private void SetMoving(bool moving)
        {
            _isMoving = moving;
            Pickers.IsEnabled = !moving;
            CloseButton.IsEnabled = !moving;
            MoveButton.IsEnabled = !moving;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            e.Cancel = _isMoving; // half a firm must not stay behind
            base.OnClosing(e);
        }

        private static string L(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }
}
