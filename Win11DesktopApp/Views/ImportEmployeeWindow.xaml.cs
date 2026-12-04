using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Views
{
    /// <summary>Picks an archived person from another workspace folder for the "add employee" wizard.</summary>
    public partial class ImportEmployeeWindow : Window
    {
        private sealed record Row(OtherWorkspacePerson Person, string Details, string SearchText)
        {
            public override string ToString() => Person.FullName; // read aloud by screen readers
        }

        private readonly IReadOnlyList<WorkspaceItem> _workspaces;

        private List<Row> _rows = new();
        private int _unreadable;
        private bool _isLoading;
        private CancellationTokenSource? _loading;

        public OtherWorkspacePerson? SelectedPerson { get; private set; }

        public ImportEmployeeWindow(IReadOnlyList<WorkspaceItem> workspaces)
        {
            InitializeComponent();
            _workspaces = workspaces;
            Closed += (_, _) => _loading?.Cancel();
            WorkspaceBox.ItemsSource = workspaces.Select(workspace => workspace.DisplayName).ToList();
            if (workspaces.Count > 0)
                WorkspaceBox.SelectedIndex = 0;
            else
                ListMessage.Text = L("WizImportNoFolders");
            Loaded += (_, _) => SearchBox.Focus();
        }

        private WorkspaceItem? SelectedWorkspace =>
            WorkspaceBox.SelectedIndex >= 0 ? _workspaces[WorkspaceBox.SelectedIndex] : null;

        private async void WorkspaceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedWorkspace is not { } workspace)
                return;

            _loading?.Cancel();
            var loading = _loading = new CancellationTokenSource();
            _rows = new List<Row>();
            _unreadable = 0;
            _isLoading = true;
            PeopleList.ItemsSource = null;
            ListMessage.Text = L("WizImportLoading");

            try
            {
                var people = await Task.Run(() => OtherWorkspaceEmployeeService.ReadPeople(workspace.FolderPath, loading.Token), loading.Token);
                if (loading.IsCancellationRequested)
                    return;

                _isLoading = false;
                _unreadable = people.UnreadableCount;
                _rows = people.People.Select(BuildRow).ToList();
                ApplyFilter();
            }
            catch (OperationCanceledException)
            {
                // another folder was picked or the window was closed
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ImportEmployeeWindow.Load", ex.Message);
                if (loading.IsCancellationRequested)
                    return;
                _isLoading = false;
                ListMessage.Text = L("WorkspaceUnavailableMissingFolder");
            }
        }

        private static Row BuildRow(OtherWorkspacePerson person)
        {
            var details = string.Join(" · ", new[] { person.FirmName, person.Data.BirthDate }.Where(part => !string.IsNullOrWhiteSpace(part)));
            return new Row(
                person,
                details,
                $"{person.FullName} {person.Data.LastName} {person.Data.FirstName} {person.FirmName} {person.Data.PassportNumber}");
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

        private void ApplyFilter()
        {
            if (_isLoading || SelectedWorkspace == null)
                return;

            var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var shown = _rows
                .Where(row => words.All(word => row.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
                .ToList();
            PeopleList.ItemsSource = shown;
            ListMessage.Text = shown.Count > 0 ? string.Empty : L("WizImportNobody");
            UpdateNotes();
        }

        private void PeopleList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateNotes();

        private void UpdateNotes()
        {
            var person = (PeopleList.SelectedItem as Row)?.Person;
            TakeButton.IsEnabled = person != null;

            var notes = new List<string>();
            if (person != null)
                notes.AddRange(BuildNotes(person));
            if (_unreadable > 0)
                notes.Add(string.Format(L("WizImportUnreadableFmt"), _unreadable));

            NotesText.Text = string.Join(Environment.NewLine, notes.Select(note => "• " + note));
            NotesBox.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static IEnumerable<string> BuildNotes(OtherWorkspacePerson person)
        {
            var data = person.Data;
            var expired = new[]
                {
                    (Label: L("CropPassport"), Date: data.PassportExpiry),
                    (Label: L("CropVisa"), Date: data.VisaExpiry),
                    (Label: L("CropInsurance"), Date: data.InsuranceExpiry)
                }
                .Where(item => DateParsingHelper.GetSeverity(item.Date ?? string.Empty) == "Expired")
                .Select(item => item.Label)
                .ToList();
            if (expired.Count > 0)
                yield return string.Format(L("WizImportExpiredFmt"), string.Join(", ", expired));

            if (data.EmployeeType == "work_permit" || !string.IsNullOrWhiteSpace(data.WorkPermitNumber) || !string.IsNullOrWhiteSpace(data.Files?.WorkPermit))
                yield return L("WizImportCheckPermit");
        }

        private void PeopleList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(PeopleList, (DependencyObject)e.OriginalSource) is ListBoxItem)
                Take();
        }

        private void Take_Click(object sender, RoutedEventArgs e) => Take();

        private void Take()
        {
            if (PeopleList.SelectedItem is not Row row)
                return;
            SelectedPerson = row.Person;
            DialogResult = true;
        }

        private static string L(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }
}
