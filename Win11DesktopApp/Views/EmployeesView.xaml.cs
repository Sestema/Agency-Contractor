using System.ComponentModel;
using System.Windows;
using Win11DesktopApp.Helpers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class EmployeesView : UserControl
    {
        private const string EmployeeCardMoreMenuTag = "EmployeeCardMoreMenu";
        private Popup? _openEmployeeCardPopup;
        private bool _suppressNextTileCardOpen;
        private readonly DispatcherTimer _companyDropdownCloseTimer;
        private readonly List<(DataGridColumn Column, EventHandler Handler)> _tableWidthSubscriptions = new();
        private readonly HashSet<string> _userChangedTableColumns = new(StringComparer.OrdinalIgnoreCase);
        private DispatcherTimer? _tableWidthSaveTimer;
        private bool _tableWidthsReady;
        private bool _suppressTableWidthSave;

        public EmployeesView()
        {
            InitializeComponent();
            PreviewMouseLeftButtonDown += EmployeeView_PreviewMouseLeftButtonDown;
            PreviewKeyDown += EmployeesView_PreviewKeyDown;

            // Grace period so the dropdown survives the mouse crossing the small
            // gap between the company pill and the popup card below it.
            _companyDropdownCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _companyDropdownCloseTimer.Tick += (_, _) =>
            {
                _companyDropdownCloseTimer.Stop();
                if (DataContext is EmployeesViewModel vm)
                    vm.IsCompanyDropdownOpen = false;
            };
        }

        private void CompanyPill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _companyDropdownCloseTimer.Stop();
            if (DataContext is EmployeesViewModel vm && vm.ToggleCompanyDropdownCommand.CanExecute(null))
                vm.ToggleCompanyDropdownCommand.Execute(null);

            e.Handled = true;
        }

        private void SortMenuButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.ContextMenu == null)
                return;

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
            e.Handled = true;
        }

        private void CompanyDropdown_MouseEnter(object sender, MouseEventArgs e)
        {
            _companyDropdownCloseTimer.Stop();
        }

        private void CompanyDropdown_MouseLeave(object sender, MouseEventArgs e)
        {
            if (DataContext is EmployeesViewModel vm && vm.IsCompanyDropdownOpen)
            {
                _companyDropdownCloseTimer.Stop();
                _companyDropdownCloseTimer.Start();
            }
        }

        private void EmployeesView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape
                && DataContext is EmployeesViewModel escapeVm
                && escapeVm.IsDocumentPackageDialogOpen)
            {
                escapeVm.CloseDocumentPackageDialogCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape
                && DataContext is EmployeesViewModel { IsSelectionMode: true, IsEmployeeDetailsOpen: false,
                    IsBatchGenerateOpen: false, IsBatchAIValidationOpen: false, IsDocumentPackageDialogOpen: false } selecting
                && _openEmployeeCardPopup?.IsOpen != true)
            {
                selecting.DeselectAllCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                EmployeeSearchBox.Focus();
                EmployeeSearchBox.SelectAll();
                e.Handled = true;
            }
        }

        private void EmployeeTableGrid_Loaded(object sender, RoutedEventArgs e)
        {
            _suppressTableWidthSave = true;
            RestoreEmployeeTableWidths();
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                AttachEmployeeTableWidthListeners();
                _tableWidthsReady = true;
                _suppressTableWidthSave = false;
            }));
        }

        private void EmployeeTableGrid_Unloaded(object sender, RoutedEventArgs e)
        {
            DetachEmployeeTableWidthListeners();
            if (_tableWidthSaveTimer?.IsEnabled == true)
            {
                _tableWidthSaveTimer.Stop();
                if (_tableWidthsReady && !_suppressTableWidthSave)
                    SaveEmployeeTableWidths();
            }
            _tableWidthsReady = false;
        }

        // Star columns also change width when the window is resized. Only a width the user
        // set with the column gripper may be saved (a double click auto-sizes the column
        // just after a short drag, hence the grace period).
        private bool _isDraggingTableColumn;
        private DateTime _lastTableColumnDragUtc = DateTime.MinValue;

        private bool IsUserResizingTableColumn =>
            _isDraggingTableColumn || DateTime.UtcNow - _lastTableColumnDragUtc < TimeSpan.FromSeconds(1);

        private void OnTableColumnDragStarted(object sender, DragStartedEventArgs e)
        {
            if (IsTableColumnGripper(e.OriginalSource))
                _isDraggingTableColumn = true;
        }

        private void OnTableColumnDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (!_isDraggingTableColumn)
                return;

            _isDraggingTableColumn = false;
            _lastTableColumnDragUtc = DateTime.UtcNow;
        }

        private static bool IsTableColumnGripper(object source) =>
            source is Thumb { TemplatedParent: DataGridColumnHeader };

        // Proportions of the table columns, by SortMemberPath. The numbers come from the XAML
        // star widths, then from the widths the user has set.
        private readonly Dictionary<string, double> _tableColumnWeights = new(StringComparer.OrdinalIgnoreCase);

        private IEnumerable<DataGridColumn> AdaptiveTableColumns =>
            EmployeeTableGrid.Columns.Where(column => column.CanUserResize && !string.IsNullOrWhiteSpace(column.SortMemberPath));

        private void EmployeeTableGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged)
                ApplyEmployeeTableWidths();
        }

        private void ApplyEmployeeTableWidths()
        {
            var columns = AdaptiveTableColumns.ToList();
            foreach (var column in columns)
                _tableColumnWeights.TryAdd(column.SortMemberPath, column.Width.IsStar ? column.Width.Value : column.ActualWidth);

            var wasSuppressed = _suppressTableWidthSave;
            _suppressTableWidthSave = true;
            try
            {
                AdaptiveColumns.Fit(EmployeeTableGrid, columns, column => _tableColumnWeights[column.SortMemberPath]);
            }
            finally
            {
                _suppressTableWidthSave = wasSuppressed;
            }
        }

        private void AttachEmployeeTableWidthListeners()
        {
            DetachEmployeeTableWidthListeners();
            EmployeeTableGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnTableColumnDragStarted), handledEventsToo: true);
            EmployeeTableGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnTableColumnDragCompleted), handledEventsToo: true);
            var descriptor = DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn));
            if (descriptor == null)
                return;

            foreach (var column in EmployeeTableGrid.Columns)
            {
                EventHandler handler = OnEmployeeTableWidthChanged;
                descriptor.AddValueChanged(column, handler);
                _tableWidthSubscriptions.Add((column, handler));
            }
        }

        private void DetachEmployeeTableWidthListeners()
        {
            EmployeeTableGrid.RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnTableColumnDragStarted));
            EmployeeTableGrid.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnTableColumnDragCompleted));
            _isDraggingTableColumn = false;
            if (_tableWidthSubscriptions.Count == 0)
                return;

            var descriptor = DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn));
            if (descriptor != null)
            {
                foreach (var (column, handler) in _tableWidthSubscriptions)
                    descriptor.RemoveValueChanged(column, handler);
            }
            _tableWidthSubscriptions.Clear();
        }

        private void OnEmployeeTableWidthChanged(object? sender, EventArgs e)
        {
            if (_suppressTableWidthSave || !_tableWidthsReady || !IsUserResizingTableColumn)
                return;

            if (sender is DataGridColumn column && !string.IsNullOrWhiteSpace(column.SortMemberPath))
                _userChangedTableColumns.Add(column.SortMemberPath);

            _tableWidthSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _tableWidthSaveTimer.Tick -= SaveEmployeeTableWidthsTick;
            _tableWidthSaveTimer.Tick += SaveEmployeeTableWidthsTick;
            _tableWidthSaveTimer.Stop();
            _tableWidthSaveTimer.Start();
        }

        private void SaveEmployeeTableWidthsTick(object? sender, EventArgs e)
        {
            _tableWidthSaveTimer?.Stop();
            SaveEmployeeTableWidths();
        }

        private void SaveEmployeeTableWidths()
        {
            if (_suppressTableWidthSave || !_tableWidthsReady || _userChangedTableColumns.Count == 0)
                return;

            // Saved widths are used as proportions, so the whole set is stored together.
            foreach (var column in AdaptiveTableColumns)
            {
                if (column.ActualWidth >= 36 && !double.IsNaN(column.ActualWidth))
                    _tableColumnWeights[column.SortMemberPath] = Math.Round(column.ActualWidth, 1);
            }
            ApplyEmployeeTableWidths();

            if (DataContext is not EmployeesViewModel vm)
                return;

            var stored = new Dictionary<string, double>(vm.EmployeeTableColumnWidths, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, width) in _tableColumnWeights)
                stored[key] = width;

            vm.SaveEmployeeTableColumnWidths(stored);
        }

        private void RestoreEmployeeTableWidths()
        {
            if (DataContext is EmployeesViewModel vm)
            {
                foreach (var column in AdaptiveTableColumns)
                {
                    if (vm.EmployeeTableColumnWidths.TryGetValue(column.SortMemberPath, out var width)
                        && width >= 36 && width <= 2000)
                        _tableColumnWeights[column.SortMemberPath] = width;
                }
            }

            ApplyEmployeeTableWidths();
        }

        private void DataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is EmployeesViewModel { IsSelectionMode: true })
                return;

            if (sender is DataGrid dg && dg.SelectedItem is EmployeeModels.EmployeeSummary emp
                && DataContext is EmployeesViewModel vm && vm.OpenEmployeeCommand.CanExecute(emp))
            {
                vm.OpenEmployeeCommand.Execute(emp);
            }
        }

        /// <summary>
        /// The search stands in the middle of the window while both sides can be equally wide.
        /// In a narrow window that would leave no room for it, so the left side takes only what it needs.
        /// </summary>
        private void HeaderTopRow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            const double roomForSearch = 260;
            var fits = HeaderTopRow.ActualWidth >= HeaderActions.ActualWidth * 2 + roomForSearch;
            HeaderLeftColumn.SharedSizeGroup = fits ? "EmpHeaderSide" : null;
        }

        private void TilesItemsControl_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (DataContext is EmployeesViewModel vm && e.NewSize.Width > 0)
                vm.TilesAvailableWidth = e.NewSize.Width;
        }

        private void IconsItemsControl_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (DataContext is EmployeesViewModel vm && e.NewSize.Width > 0)
                vm.IconsAvailableWidth = e.NewSize.Width;
        }

        private void EmployeeSelectionCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (DataContext is EmployeesViewModel vm)
                vm.UpdateSelectedCount();

            e.Handled = true;
        }

        // The number of clicks is known only when the button goes down.
        private bool _isSecondClick;

        /// <summary>
        /// In the selection mode one click anywhere on a person chooses them. Two quick clicks
        /// leave the choice as it was and open the card, as changing several people at once needs it.
        /// </summary>
        private bool ClickInSelectionMode(EmployeeModels.EmployeeSummary employee)
        {
            if (DataContext is not EmployeesViewModel { IsSelectionMode: true } vm)
                return false;

            vm.ToggleEmployeeSelection(employee);
            if (_isSecondClick && vm.OpenEmployeeCommand.CanExecute(employee))
                vm.OpenEmployeeCommand.Execute(employee);
            return true;
        }

        private void EmployeeTableRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is DataGridRow { Item: EmployeeModels.EmployeeSummary employee }
                && FindParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) == null)
                ClickInSelectionMode(employee);
        }

        private void EmployeeTableRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // The table must not mark its own rows beside the chosen people.
            if (DataContext is EmployeesViewModel { IsSelectionMode: true }
                && FindParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) == null)
            {
                EmployeeTableGrid.UnselectAll();
                e.Handled = true;
            }
        }

        private void EmployeeView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _isSecondClick = e.ClickCount == 2;
            if (_openEmployeeCardPopup?.IsOpen != true)
                return;

            var source = e.OriginalSource as DependencyObject;
            if (IsInsideOpenPopup(source) || IsInsideTaggedElement(source, EmployeeCardMoreMenuTag))
                return;

            CloseEmployeeCardPopup(_openEmployeeCardPopup);
            _suppressNextTileCardOpen = true;
        }

        private void EmployeeTileCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_suppressNextTileCardOpen)
            {
                _suppressNextTileCardOpen = false;
                e.Handled = true;
                return;
            }

            if (sender is not FrameworkElement element)
                return;

            if (IsInsideTaggedElement(e.OriginalSource as DependencyObject, EmployeeCardMoreMenuTag)
                || FindParent<CheckBox>(e.OriginalSource as DependencyObject) != null
                || _openEmployeeCardPopup?.IsOpen == true)
                return;

            if (element.DataContext is EmployeeModels.EmployeeSummary chosen && ClickInSelectionMode(chosen))
            {
                e.Handled = true;
                return;
            }

            if (element.DataContext is EmployeeModels.EmployeeSummary emp
                && DataContext is EmployeesViewModel vm
                && vm.OpenEmployeeCommand.CanExecute(emp))
            {
                vm.OpenEmployeeCommand.Execute(emp);
                e.Handled = true;
            }
        }

        private void EmployeeCardMoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
                ToggleEmployeeCardPopup(btn);

            e.Handled = true;
        }

        private void EmployeeCardOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            ExecuteEmployeeCardAction(vm => vm.OpenEmployeeFolderCommand);
            e.Handled = true;
        }

        private void EmployeeDocumentButton_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            // The whole card chooses the person, so the click goes on to the card.
            if (DataContext is EmployeesViewModel { IsSelectionMode: true })
                return;

            if (sender is FrameworkElement element
                && element.DataContext is EmployeeModels.EmployeeSummary employee
                && element.Tag is string documentType
                && DataContext is EmployeesViewModel vm
                && vm.OpenEmployeeDocumentCommand.CanExecute(Tuple.Create(employee, documentType)))
            {
                vm.OpenEmployeeDocumentCommand.Execute(Tuple.Create(employee, documentType));
            }

            e.Handled = true;
        }

        private void EmployeeCardDelete_Click(object sender, RoutedEventArgs e)
        {
            ExecuteEmployeeCardAction(vm => vm.DeleteEmployeeCommand);
            e.Handled = true;
        }

        private void EmployeeCardContextOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            ExecuteEmployeeCardContextAction(sender, vm => vm.OpenEmployeeFolderCommand);
        }

        private void EmployeeCardContextDelete_Click(object sender, RoutedEventArgs e)
        {
            ExecuteEmployeeCardContextAction(sender, vm => vm.DeleteEmployeeCommand);
        }

        private void ExecuteEmployeeCardContextAction(object sender, System.Func<EmployeesViewModel, ICommand> commandSelector)
        {
            if (sender is not MenuItem menuItem
                || menuItem.DataContext is not EmployeeModels.EmployeeSummary employee
                || DataContext is not EmployeesViewModel vm)
                return;

            var command = commandSelector(vm);
            if (command.CanExecute(employee))
                command.Execute(employee);
        }

        private void ExecuteEmployeeCardAction(System.Func<EmployeesViewModel, ICommand> commandSelector)
        {
            if (DataContext is not EmployeesViewModel vm)
                return;

            var employee = _openEmployeeCardPopup?.DataContext as EmployeeModels.EmployeeSummary
                ?? (_openEmployeeCardPopup?.PlacementTarget as FrameworkElement)?.DataContext as EmployeeModels.EmployeeSummary;

            if (employee == null)
                return;

            var command = commandSelector(vm);
            if (command.CanExecute(employee))
                command.Execute(employee);

            CloseEmployeeCardPopup(_openEmployeeCardPopup);
        }

        private void ToggleEmployeeCardPopup(Button btn)
        {
            var popup = FindSiblingPopup(btn);
            if (popup == null)
                return;

            if (_openEmployeeCardPopup != null && !ReferenceEquals(_openEmployeeCardPopup, popup))
                _openEmployeeCardPopup.IsOpen = false;

            popup.PlacementTarget = btn;
            popup.DataContext = btn.DataContext;
            popup.IsOpen = !popup.IsOpen;
            _openEmployeeCardPopup = popup.IsOpen ? popup : null;
        }

        private void CloseEmployeeCardPopup(DependencyObject? source)
        {
            var popup = source as Popup ?? (source != null ? FindParent<Popup>(source) : null) ?? _openEmployeeCardPopup;
            if (popup == null)
                return;

            popup.IsOpen = false;
            if (ReferenceEquals(_openEmployeeCardPopup, popup))
                _openEmployeeCardPopup = null;
        }

        private bool IsInsideOpenPopup(DependencyObject? source)
        {
            if (_openEmployeeCardPopup?.Child is not DependencyObject popupRoot || source == null)
                return false;

            while (source != null)
            {
                if (ReferenceEquals(source, popupRoot))
                    return true;

                source = VisualTreeHelper.GetParent(source);
            }

            return false;
        }

        private static bool IsInsideTaggedElement(DependencyObject? source, string tag)
        {
            while (source != null)
            {
                if (source is FrameworkElement fe && Equals(fe.Tag, tag))
                    return true;

                source = VisualTreeHelper.GetParent(source);
            }

            return false;
        }

        private static Popup? FindSiblingPopup(Button button)
        {
            if (button.Parent is not Panel panel)
                return null;

            foreach (var child in panel.Children)
            {
                if (child is Popup popup)
                    return popup;
            }

            return null;
        }

        private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T match)
                    return match;

                // A piece of text (Run) is not in the visual tree.
                child = child is Visual ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);
            }

            return null;
        }
    }
}
