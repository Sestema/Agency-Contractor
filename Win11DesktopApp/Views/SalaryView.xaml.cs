using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class SalaryView : UserControl
    {
        private const int FixedBeforeCount = 5;
        private int _dynamicColumnCount = 0;

        // Live column-width persistence: subscribe to DataGridColumn.WidthProperty so
        // resize is persisted immediately (no reliance on Unloaded, which does not
        // fire when the user closes the window via X).
        private readonly List<(DataGridColumn Column, EventHandler Handler)> _columnWidthSubscriptions = new();
        private DispatcherTimer? _saveWidthsTimer;
        private bool _suppressWidthSave;
        private bool _columnWidthsReady;
        private int _widthRestoreGeneration;
        private bool _columnRebuildQueued;
        private readonly HashSet<string> _userChangedColumnKeys = new(StringComparer.OrdinalIgnoreCase);

        public SalaryView()
        {
            InitializeComponent();
            Language = XmlLanguage.GetLanguage(Thread.CurrentThread.CurrentUICulture.IetfLanguageTag);
            // The column header marks the gripper drag as handled, so listen with handledEventsToo.
            SalaryGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(SalaryGrid_ColumnResizeStarted), true);
            SalaryGrid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(SalaryGrid_ColumnResizeDelta), true);
            SalaryGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(SalaryGrid_ColumnResizeCompleted), true);
            // A Border's rounded corners don't clip its content, so clip the grid to the same rounded shape:
            // the dark header then gets rounded left and right ends like the card around it.
            SalaryGrid.SizeChanged += (_, _) => ClipSalaryGridCorners();
            DataGridBorder.SizeChanged += (_, _) => ClipSalaryGridCorners();
            SalaryGrid.LayoutUpdated += (_, _) => ClipSalaryGridCornersIfMoved();
            DataContextChanged += OnDataContextChanged;
            Loaded += SalaryView_Loaded;
            PreviewMouseDown += SalaryView_PreviewMouseDown;
            PreviewKeyDown += SalaryView_PreviewKeyDown;
        }

        private void SalaryView_Loaded(object sender, RoutedEventArgs e)
        {
            RestoreSidebarWidth();
            RestoreSidebarRowRatio();
        }

        private void SalaryView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && DataContext is SalaryViewModel { IsMonthPickerOpen: true } pickerVm)
            {
                pickerVm.IsMonthPickerOpen = false;
                e.Handled = true;
                return;
            }

            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CommitPendingGridEdits();
            }

            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
        }

        private void CommitGridEdits_BeforeAction(object sender, MouseButtonEventArgs e)
        {
            CommitPendingGridEdits();
        }

        internal void CommitPendingGridEdits()
        {
            if (SalaryGrid == null)
                return;

            SalaryGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            SalaryGrid.CommitEdit(DataGridEditingUnit.Row, true);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            SearchClearBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SalaryView_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!AdvancePopup.IsOpen) return;

            var popupChild = AdvancePopup.Child as FrameworkElement;
            if (popupChild != null)
            {
                var pos = e.GetPosition(popupChild);
                if (pos.X >= 0 && pos.Y >= 0 && pos.X <= popupChild.ActualWidth && pos.Y <= popupChild.ActualHeight)
                    return;
            }

            AdvancePopup.IsOpen = false;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.OldValue is SalaryViewModel oldVm)
            {
                oldVm.CustomFieldsChanged -= ScheduleRebuildDynamicColumns;
                oldVm.DataLoaded -= OnViewModelDataLoaded;
                oldVm.RowsRefreshed -= PointAtRows;
                oldVm.ExpensesRefreshed -= PointAtExpenses;
                oldVm.PropertyChanged -= OnVmPropertyChanged;
                foreach (var entry in oldVm.Entries)
                    entry.PropertyChanged -= OnEntryPropertyChanged;
                oldVm.Entries.CollectionChanged -= OnEntriesCollectionChanged;
                oldVm.ExpenseAmountFocusRequested -= FocusNewExpenseAmount;
            }

            if (e.NewValue is SalaryViewModel vm)
            {
                vm.CustomFieldsChanged += ScheduleRebuildDynamicColumns;
                vm.DataLoaded += OnViewModelDataLoaded;
                vm.RowsRefreshed += PointAtRows;
                vm.ExpensesRefreshed += PointAtExpenses;
                vm.PropertyChanged += OnVmPropertyChanged;
                RebuildDynamicColumns();
                foreach (var entry in vm.Entries)
                    entry.PropertyChanged += OnEntryPropertyChanged;
                vm.Entries.CollectionChanged += OnEntriesCollectionChanged;
                vm.ExpenseAmountFocusRequested += FocusNewExpenseAmount;
            }
        }

        // ===== Firm expenses: keyboard flow name -> amount -> Enter =====

        private void FocusNewExpenseAmount()
        {
            NewExpenseAmountBox.Focus();
            NewExpenseAmountBox.SelectAll();
        }

        private void NewExpenseName_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            if (e.Key == Key.Down && vm.IsExpenseSuggestionsOpen && ExpenseSuggestionList.Items.Count > 0)
            {
                ExpenseSuggestionList.SelectedIndex = 0;
                (ExpenseSuggestionList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                vm.IsExpenseSuggestionsOpen = false;
                FocusNewExpenseAmount();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && vm.IsExpenseSuggestionsOpen)
            {
                vm.IsExpenseSuggestionsOpen = false;
                e.Handled = true;
            }
        }

        private void NewExpenseAmount_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || DataContext is not SalaryViewModel vm)
                return;

            e.Handled = true;
            if (vm.AddNewExpenseCommand.CanExecute(null))
            {
                vm.AddNewExpenseCommand.Execute(null);
                NewExpenseNameBox.Focus();
            }
        }

        private void ExpenseSuggestionList_KeyDown(object sender, KeyEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            if (e.Key == Key.Enter && ExpenseSuggestionList.SelectedItem is ExpenseSuggestion suggestion)
            {
                vm.PickExpenseSuggestionCommand.Execute(suggestion);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                vm.IsExpenseSuggestionsOpen = false;
                NewExpenseNameBox.Focus();
                e.Handled = true;
            }
        }

        private void ExpenseSuggestionList_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var item = ItemsControl.ContainerFromElement(ExpenseSuggestionList, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (item?.DataContext is ExpenseSuggestion suggestion)
                vm.PickExpenseSuggestionCommand.Execute(suggestion);
        }

        private void ExpenseEditName_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is TextBox box && box.IsVisible)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    box.Focus();
                    box.SelectAll();
                }, DispatcherPriority.Input);
            }
        }

        private int _lastNavDir = 0;

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is not SalaryViewModel vm) return;

            // Show overlay immediately when loading starts, reset DataGrid position.
            // Also hide it when loading is cancelled or skipped before DataLoaded fires.
            if (e.PropertyName == nameof(SalaryViewModel.IsLoading))
            {
                if (vm.IsLoading)
                {
                    LoadingOverlay.BeginAnimation(UIElement.OpacityProperty, null);
                    LoadingOverlay.Opacity = 1;
                    DataGridSlide.BeginAnimation(TranslateTransform.YProperty, null);
                    DataGridSlide.Y = -30;
                }
                else
                {
                    var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                    LoadingOverlay.BeginAnimation(
                        UIElement.OpacityProperty,
                        new DoubleAnimation(LoadingOverlay.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(180)))
                        {
                            EasingFunction = fadeEase
                        });
                }

                return;
            }

            if (e.PropertyName != nameof(SalaryViewModel.MonthDisplay)) return;

            int dir = vm.NavigationDirection;
            if (dir == 0) return;

            _lastNavDir = dir;
            double outX = dir * -90;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            // Slide-out of old month label
            var xOut = new DoubleAnimation(0, outX, new Duration(TimeSpan.FromMilliseconds(140)))
            {
                EasingFunction = ease
            };
            var opOut = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(120)));

            MonthSlide.BeginAnimation(TranslateTransform.XProperty, xOut);
            MonthLabel.BeginAnimation(UIElement.OpacityProperty, opOut);
        }

        private void OnEntriesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
                foreach (SalaryEntry entry in e.OldItems)
                    entry.PropertyChanged -= OnEntryPropertyChanged;
            if (e.NewItems != null)
                foreach (SalaryEntry entry in e.NewItems)
                    entry.PropertyChanged += OnEntryPropertyChanged;
        }

        private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SalaryEntry.IsPaid) && DataContext is SalaryViewModel vm)
                vm.OnEntryPaidChanged(sender as SalaryEntry);
        }

        private void SalaryGrid_BeginningEdit(object sender, DataGridBeginningEditEventArgs e)
        {
            if (e.Row?.Item is not SalaryEntry entry)
                return;

            if (DataContext is not SalaryViewModel vm || !vm.CanEditSalaryEntry(entry))
            {
                e.Cancel = true;
                Keyboard.ClearFocus();
                return;
            }

            // Gross is editable only for fixed monthly pay (rate = 0).
            if (e.Column is DataGridTemplateColumn { SortMemberPath: "GrossSalary" }
                && !entry.CanEditGrossSalary)
            {
                e.Cancel = true;
                Keyboard.ClearFocus();
                return;
            }

            vm.BeginSalaryEntryEdit(entry);
        }

        private void SalaryGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            if (e.EditAction == DataGridEditAction.Cancel)
            {
                vm.EndSalaryEntryEdit(e.Row?.Item as SalaryEntry);
                return;
            }

            // Keep editing lock until the row edit fully commits (PropertyChanged may lag).
            // RowEditEnding clears the key.
        }

        private void SalaryGrid_RowEditEnding(object sender, DataGridRowEditEndingEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var entry = e.Row?.Item as SalaryEntry;
            if (e.EditAction == DataGridEditAction.Cancel)
            {
                vm.EndSalaryEntryEdit(entry);
                return;
            }

            // RowEditEnding fires before the row commit finishes. Clear the editing lock
            // only after bindings have committed cell values into the model (ContextIdle
            // is later than Background, so sync flush cannot race the WPF commit).
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (DataContext is SalaryViewModel currentVm)
                    currentVm.EndSalaryEntryEdit(entry);
            }));
        }

        /// <summary>
        /// Coalesce column rebuilds onto Loaded so we never mutate columns mid-Arrange
        /// (WPF DataGridCellsPanel.ArrangeOverride IndexOutOfRange).
        /// </summary>
        private void ScheduleRebuildDynamicColumns()
        {
            if (_columnRebuildQueued)
                return;

            _columnRebuildQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _columnRebuildQueued = false;
                RebuildDynamicColumns();
            });
        }

        private void RebuildDynamicColumns()
        {
            if (DataContext is not SalaryViewModel vm) return;

            // Rebuilding columns invalidates subscriptions. Also suppress spurious
            // width-changed notifications from the remove/add churn below.
            // Do not clear ItemsSource here — with grouping it leaves the grid half-empty.
            _suppressWidthSave = true;
            _columnWidthsReady = false;
            var restoreGeneration = ++_widthRestoreGeneration;
            _userChangedColumnKeys.Clear();
            DetachColumnWidthListeners();

            for (int i = 0; i < _dynamicColumnCount; i++)
            {
                if (SalaryGrid.Columns.Count > FixedBeforeCount)
                    SalaryGrid.Columns.RemoveAt(FixedBeforeCount);
            }
            _dynamicColumnCount = 0;

            var fields = vm.ActiveCustomFields.ToList();
            int insertIdx = FixedBeforeCount;

            var operationColors = new Dictionary<FieldOperation, string>
            {
                { FieldOperation.Add, "SuccessTextBrush" },
                { FieldOperation.Subtract, "ErrorTextBrush" },
                { FieldOperation.Multiply, "AccentDarkBrush" },
                { FieldOperation.Divide, "WarningTextBrush" }
            };

            foreach (var field in fields)
            {
                string prefix = field.Operation switch
                {
                    FieldOperation.Add => "+",
                    FieldOperation.Subtract => "−",
                    FieldOperation.Multiply => "×",
                    FieldOperation.Divide => "÷",
                    _ => ""
                };

                string brushKey = operationColors.TryGetValue(field.Operation, out var c) ? c : "SecondaryForegroundBrush";
                var brush = Application.Current.TryFindResource(brushKey) as Brush ?? Brushes.Gray;

                var col = new DataGridTextColumn
                {
                    Binding = new Binding($"[{field.Id}]")
                    {
                        StringFormat = "{0:N0}",
                        Mode = BindingMode.TwoWay,
                        UpdateSourceTrigger = UpdateSourceTrigger.LostFocus
                    },
                    Width = new DataGridLength(80),
                    SortMemberPath = field.Id,
                    Header = CreateCustomColumnHeader(field, prefix, brush)
                };

                var secondaryBrush = Application.Current.TryFindResource("SecondaryForegroundBrush") as Brush ?? Brushes.Gray;

                var elemStyle = new Style(typeof(TextBlock));
                elemStyle.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center));
                elemStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
                elemStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, brush));

                var zeroTrigger = new DataTrigger { Binding = new Binding($"[{field.Id}]"), Value = 0m };
                zeroTrigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, secondaryBrush));
                zeroTrigger.Setters.Add(new Setter(TextBlock.OpacityProperty, 0.5));
                elemStyle.Triggers.Add(zeroTrigger);

                col.ElementStyle = elemStyle;

                var editingStyle = new Style(typeof(TextBox));
                editingStyle.Setters.Add(new Setter(TextBox.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
                editingStyle.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center));
                col.EditingElementStyle = editingStyle;

                SalaryGrid.Columns.Insert(insertIdx, col);
                insertIdx++;
                _dynamicColumnCount++;
            }

            // Restore first, then attach listeners only after layout has settled.
            // Attaching earlier lets XAML default pixel widths flush into settings.
            if (SalaryGrid.IsLoaded)
            {
                RestoreColumnWidths();
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (restoreGeneration != _widthRestoreGeneration)
                        return;

                    AttachColumnWidthListeners();
                    _columnWidthsReady = true;
                    _suppressWidthSave = false;
                }));
                return;
            }

            _columnWidthsReady = false;
            _suppressWidthSave = false;
        }

        private static FrameworkElement CreateCustomColumnHeader(CustomSalaryField field, string prefix, Brush brush)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Tag = field.Id
            };

            if (!string.IsNullOrEmpty(prefix))
            {
                // Small coloured badge: green "+" adds to the pay, red "−" takes from it.
                // Rounded square (not a circle): fixed size with a small corner radius.
                panel.Children.Add(new Border
                {
                    Background = brush,
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = prefix,
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.Bold,
                        FontSize = 13,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, -2, 0, 0)
                    }
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = field.Name,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (field.IsQrTransfer)
            {
                var hint = Application.Current.TryFindResource("FinQrColumnHint") as string
                    ?? "Right-click for bank QR";
                panel.ToolTip = hint;
                panel.Children.Add(new TextBlock
                {
                    Text = "\uED14",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 11,
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Application.Current.TryFindResource("AccentBrush") as Brush ?? brush,
                    ToolTip = hint
                });
            }

            return panel;
        }

        private Rect _lastGridClipRect = Rect.Empty;

        /// <summary>
        /// Clips the grid to the visible inside of the rounded card. The grid can be laid out wider than the card
        /// (wide columns), so the clip uses the card's inner box, not the grid's own size; otherwise the right
        /// end of the dark header would stay square.
        /// </summary>
        private void ClipSalaryGridCorners()
        {
            const double radius = 11; // card radius 12 minus its 1px border
            var border = DataGridBorder.BorderThickness;
            var innerWidth = DataGridBorder.ActualWidth - border.Left - border.Right;
            var innerHeight = DataGridBorder.ActualHeight - border.Top - border.Bottom;
            if (innerWidth <= 0 || innerHeight <= 0 || !SalaryGrid.IsVisible)
                return;

            Point origin;
            try
            {
                origin = DataGridBorder.TranslatePoint(new Point(border.Left, border.Top), SalaryGrid);
            }
            catch (InvalidOperationException)
            {
                return;
            }

            var rect = new Rect(origin.X, origin.Y, innerWidth, innerHeight);
            if (rect == _lastGridClipRect)
                return;

            _lastGridClipRect = rect;
            var clip = new RectangleGeometry(rect, radius, radius);
            clip.Freeze();
            SalaryGrid.Clip = clip;
        }

        private void ClipSalaryGridCornersIfMoved()
        {
            if (DataGridBorder.ActualWidth > 0)
                ClipSalaryGridCorners();
        }

        // ===== Column resize guide: a blue line through the whole table while dragging a column border =====

        private void SalaryGrid_ColumnResizeStarted(object sender, DragStartedEventArgs e)
        {
            if (e.OriginalSource is Thumb { Name: "PART_RightHeaderGripper" } thumb)
                MoveColumnResizeGuide(thumb);
        }

        private void SalaryGrid_ColumnResizeDelta(object sender, DragDeltaEventArgs e)
        {
            if (e.OriginalSource is Thumb { Name: "PART_RightHeaderGripper" } thumb)
                Dispatcher.BeginInvoke(DispatcherPriority.Render, () => MoveColumnResizeGuide(thumb));
        }

        private void SalaryGrid_ColumnResizeCompleted(object sender, DragCompletedEventArgs e)
        {
            ColumnResizeGuide.Visibility = Visibility.Collapsed;
        }

        private void MoveColumnResizeGuide(Thumb thumb)
        {
            if (!thumb.IsVisible || !ColumnResizeGuideLayer.IsVisible)
                return;

            try
            {
                var x = thumb.TransformToAncestor(ColumnResizeGuideLayer).Transform(new Point(thumb.ActualWidth / 2, 0)).X;
                Canvas.SetLeft(ColumnResizeGuide, x - ColumnResizeGuide.Width / 2);
                Canvas.SetTop(ColumnResizeGuide, 0);
                ColumnResizeGuide.Height = ColumnResizeGuideLayer.ActualHeight;
                ColumnResizeGuide.Visibility = Visibility.Visible;
            }
            catch (InvalidOperationException)
            {
                // The header is not under this layer (e.g. during a rebuild); just skip the guide.
                ColumnResizeGuide.Visibility = Visibility.Collapsed;
            }
        }

        private void SalaryGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var cell = FindParent<DataGridCell>(e.OriginalSource as DependencyObject);
            if (cell?.Column?.Header is not FrameworkElement header || header.Tag is not string fieldId)
                return;

            var field = vm.ActiveCustomFields.FirstOrDefault(f => f.Id == fieldId);
            if (field == null || !field.IsQrTransfer)
                return;

            var entry = cell.DataContext as SalaryEntry ?? SalaryGrid.SelectedItem as SalaryEntry;
            if (entry == null)
                return;

            e.Handled = true;
            vm.ShowQrForEntry(entry, field);
        }

        private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T match)
                    return match;
                child = VisualTreeHelper.GetParent(child);
            }

            return null;
        }

        private void SalaryGrid_Loaded(object sender, RoutedEventArgs e)
        {
            // Rebuild will now also Restore + Attach (since grid is loaded).
            RebuildDynamicColumns();
        }

        private void SalaryGrid_Unloaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is SalaryViewModel vm)
                vm.EndSalaryEntryEdit(null);

            DetachColumnWidthListeners();
            // Flush a user resize that is still in the debounce window. Skip when
            // restore has not finished — that would persist XAML defaults.
            if (_saveWidthsTimer?.IsEnabled == true)
            {
                _saveWidthsTimer.Stop();
                if (_columnWidthsReady && !_suppressWidthSave)
                    SaveColumnWidths();
            }
        }

        private void AttachColumnWidthListeners()
        {
            DetachColumnWidthListeners();

            var descriptor = DependencyPropertyDescriptor.FromProperty(
                DataGridColumn.WidthProperty, typeof(DataGridColumn));
            if (descriptor == null) return;

            foreach (var column in SalaryGrid.Columns)
            {
                EventHandler handler = OnColumnWidthChanged;
                descriptor.AddValueChanged(column, handler);
                _columnWidthSubscriptions.Add((column, handler));
            }
        }

        private void DetachColumnWidthListeners()
        {
            if (_columnWidthSubscriptions.Count == 0) return;

            var descriptor = DependencyPropertyDescriptor.FromProperty(
                DataGridColumn.WidthProperty, typeof(DataGridColumn));
            if (descriptor != null)
            {
                foreach (var (col, h) in _columnWidthSubscriptions)
                    descriptor.RemoveValueChanged(col, h);
            }
            _columnWidthSubscriptions.Clear();
        }

        private void OnColumnWidthChanged(object? sender, EventArgs e)
        {
            if (_suppressWidthSave || !_columnWidthsReady) return;

            if (sender is DataGridColumn column)
            {
                var key = GetColumnKey(column);
                if (!string.IsNullOrWhiteSpace(key) && TryGetPersistedColumnWidth(column, out _))
                    _userChangedColumnKeys.Add(key);
            }

            // Debounce rapid drag updates so we don't hammer the settings file.
            if (_saveWidthsTimer == null)
            {
                _saveWidthsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                _saveWidthsTimer.Tick += (_, _) =>
                {
                    _saveWidthsTimer!.Stop();
                    SaveColumnWidths();
                };
            }
            _saveWidthsTimer.Stop();
            _saveWidthsTimer.Start();
        }

        private void SaveColumnWidths()
        {
            if (_suppressWidthSave || !_columnWidthsReady) return;
            if (_userChangedColumnKeys.Count == 0) return;
            if (DataContext is not SalaryViewModel vm) return;

            var measured = new List<(string Key, double Width)>();
            foreach (var column in SalaryGrid.Columns)
            {
                var key = GetColumnKey(column);
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                if (!TryGetPersistedColumnWidth(column, out var width))
                    continue;

                measured.Add((key, width));
            }

            if (measured.Count == 0)
                return;

            var svc = vm.AppSettingsService;
            var merged = SalaryColumnWidthLayout.MergeUserChanges(
                svc.Settings.SalaryColumnWidthByKey,
                measured,
                _userChangedColumnKeys);
            if (SameWidthMap(svc.Settings.SalaryColumnWidthByKey, merged))
                return;

            svc.Settings.SalaryColumnWidthByKey = merged;
            svc.SaveSettings();
        }

        private void RestoreColumnWidths()
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var widths = SalaryColumnWidthLayout.ResolveStore(
                vm.AppSettingsService.Settings.SalaryColumnWidthByKey,
                vm.AppSettingsService.Settings.SalaryColumnWidths);
            if (widths.Count == 0)
                return;

            foreach (var column in SalaryGrid.Columns)
            {
                var key = GetColumnKey(column);
                if (string.IsNullOrWhiteSpace(key) || !widths.TryGetValue(key, out var width))
                    continue;
                if (!SalaryColumnWidthLayout.CanPersistWidth(width))
                    continue;

                column.Width = new DataGridLength(width);
            }
        }

        private static bool TryGetPersistedColumnWidth(DataGridColumn column, out double width)
        {
            var unit = column.Width.UnitType switch
            {
                DataGridLengthUnitType.Pixel => SalaryColumnWidthLayout.WidthUnit.Pixel,
                DataGridLengthUnitType.Star => SalaryColumnWidthLayout.WidthUnit.Star,
                _ => SalaryColumnWidthLayout.WidthUnit.Other
            };

            return SalaryColumnWidthLayout.TryMeasurePersistedWidth(
                unit,
                column.Width.Value,
                column.ActualWidth,
                column.Width.DisplayValue,
                out width);
        }

        private static bool SameWidthMap(
            IReadOnlyDictionary<string, double>? left,
            IReadOnlyDictionary<string, double>? right)
        {
            var a = SalaryColumnWidthLayout.Sanitize(left);
            var b = SalaryColumnWidthLayout.Sanitize(right);
            if (a.Count != b.Count)
                return false;

            foreach (var pair in a)
            {
                if (!b.TryGetValue(pair.Key, out var width) || Math.Abs(width - pair.Value) > 0.5)
                    return false;
            }

            return true;
        }

        private static string? GetColumnKey(DataGridColumn column)
        {
            if (!string.IsNullOrWhiteSpace(column.SortMemberPath))
                return column.SortMemberPath;

            if (column.Header is FrameworkElement header
                && header.Tag is string tag
                && !string.IsNullOrWhiteSpace(tag))
            {
                return tag;
            }

            return null;
        }

        private void RestoreSidebarRowRatio()
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var settings = vm.AppSettingsService.Settings;

            var ratio = settings.SalarySidebarTopRatio;
            if (ratio <= 0.1 || ratio >= 20)
                return;

            SidebarTopRow.Height = new GridLength(ratio, GridUnitType.Star);
            SidebarExpensesRow.Height = new GridLength(1.0, GridUnitType.Star);
        }

        private void RestoreSidebarWidth()
        {
            if (DataContext is not SalaryViewModel vm)
                return;

            var settings = vm.AppSettingsService.Settings;

            var width = settings.SalarySidebarWidth;
            if (width < 210 || width > 420)
                return;

            SidebarColumn.Width = new GridLength(width, GridUnitType.Pixel);
        }

        private void SidebarRowSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (SidebarTopRow.ActualHeight <= 1 || SidebarExpensesRow.ActualHeight <= 1)
                return;

            var ratio = SidebarTopRow.ActualHeight / SidebarExpensesRow.ActualHeight;
            if (ratio <= 0.1 || ratio >= 20)
                return;

            if (DataContext is not SalaryViewModel vm)
                return;

            var settings = vm.AppSettingsService.Settings;

            settings.SalarySidebarTopRatio = ratio;
            vm.AppSettingsService.SaveSettings();
        }

        private void SidebarColumnSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (SidebarColumn.ActualWidth <= 1)
                return;

            var width = SidebarColumn.ActualWidth;
            if (width < 210 || width > 420)
                return;

            if (DataContext is not SalaryViewModel vm)
                return;

            var settings = vm.AppSettingsService.Settings;

            settings.SalarySidebarWidth = width;
            vm.AppSettingsService.SaveSettings();
        }

        // ===== Somebody else has changed something: a light on it for a moment =====

        private void PointAtRows(IReadOnlyCollection<SalaryEntry> entries)
        {
            var changed = entries.ToHashSet();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                PointAt<DataGridRow>(SalaryGrid, row => row.Item is SalaryEntry entry && changed.Contains(entry), 0)));
        }

        private void PointAtExpenses(IReadOnlyCollection<string> ids)
        {
            var changed = ids.ToHashSet();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                PointAt<Border>(ExpenseList, border => border.Name == "Row" && border.DataContext is ExpenseRow row && changed.Contains(row.Id), 6)));
        }

        private static void PointAt<T>(DependencyObject parent, Func<T, bool> isChanged, double radius) where T : FrameworkElement
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is not T element)
                    PointAt(child, isChanged, radius);
                else if (element.IsVisible && isChanged(element))
                    ChangeGlow.Show(element, radius);
                else
                    PointAt(child, isChanged, radius);
            }
        }

        private void OnViewModelDataLoaded()
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                RebuildDynamicColumns();
                SalaryGrid.UpdateLayout();
                if (SalaryGrid.Items.Count > 0)
                    SalaryGrid.Items.Refresh();

                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

                // Fade out the loading overlay
                var overlayFade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(280)))
                {
                    EasingFunction = ease
                };
                LoadingOverlay.BeginAnimation(UIElement.OpacityProperty, overlayFade);

                // DataGrid slides in from above (Y: -30 → 0), GPU-accelerated via BitmapCache
                var slideEase = new QuarticEase { EasingMode = EasingMode.EaseOut };
                DataGridSlide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(-30, 0, new Duration(TimeSpan.FromMilliseconds(380)))
                        { EasingFunction = slideEase });

                // Slide-in the month label after loading
                if (_lastNavDir != 0)
                {
                    double inX = _lastNavDir * 80;
                    MonthSlide.X = inX;
                    var xIn = new DoubleAnimation(inX, 0, new Duration(TimeSpan.FromMilliseconds(300)))
                    {
                        EasingFunction = ease
                    };
                    var opIn = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(250)))
                    {
                        EasingFunction = ease
                    };
                    MonthSlide.BeginAnimation(TranslateTransform.XProperty, xIn);
                    MonthLabel.BeginAnimation(UIElement.OpacityProperty, opIn);
                    _lastNavDir = 0;
                }
                else
                {
                    // Initial load — ensure month label is fully visible
                    MonthLabel.BeginAnimation(UIElement.OpacityProperty, null);
                    MonthLabel.Opacity = 1;
                }
            }));
        }

        private void DataGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is DataGrid dg)
            {
                var sv = FindVisualChild<ScrollViewer>(dg);
                if (sv == null) return;

                if (Keyboard.Modifiers == ModifierKeys.Shift)
                    sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 3.0);
                else
                    sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta / 3.0);

                e.Handled = true;
            }
        }

        private void AdvancePopupClose_Click(object sender, RoutedEventArgs e)
        {
            AdvancePopup.IsOpen = false;
        }

        private static string L(string key)
        {
            return Application.Current.TryFindResource(key) as string ?? key;
        }

        private void AdvanceCell_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Border border) return;
            if (border.Tag is not SalaryEntry entry) return;
            if (DataContext is not SalaryViewModel vm) return;

            var canEditAdvances = entry.CanEditSalary;
            var advances = vm.GetAdvancesForEmployeeFirm(entry.EmployeeFolder, entry.FirmName);
            var debtItems = vm.GetDebtInfoForEmployeeFirm(entry.EmployeeFolder, entry.FirmName);

            AdvancePopupTitle.Text = entry.FullName;
            AdvancePopupList.Children.Clear();

            bool hasContent = false;

            if (debtItems.Count > 0)
            {
                hasContent = true;
                foreach (var debt in debtItems)
                {
                    var errorLight = Application.Current.TryFindResource("ErrorLightBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xFF, 0xEB, 0xEE));
                    var errorBrush = Application.Current.TryFindResource("ErrorTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));

                    var debtBorder = new Border
                    {
                        Background = errorLight,
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(8, 4, 8, 4),
                        Margin = new Thickness(0, 0, 0, 4)
                    };

                    var debtPanel = new StackPanel { Orientation = Orientation.Horizontal };

                    var icon = new TextBlock
                    {
                        Text = "\uE783",
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 11,
                        Foreground = errorBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    debtPanel.Children.Add(icon);

                    var label = new TextBlock
                    {
                        Text = string.Format(L("FinDebtFromMonth"), debt.FromMonthLabel),
                        FontSize = 11,
                        Foreground = errorBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    debtPanel.Children.Add(label);

                    var amountTb = new TextBlock
                    {
                        Text = $"{debt.Amount:N0}{vm.CurrencySuffix}",
                        FontSize = 11,
                        FontWeight = FontWeights.Bold,
                        Foreground = errorBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    debtPanel.Children.Add(amountTb);

                    debtBorder.Child = debtPanel;
                    AdvancePopupList.Children.Add(debtBorder);
                }
            }

            if (advances.Count > 0)
            {
                hasContent = true;
                foreach (var adv in advances)
                {
                    var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var secondaryFg = Application.Current.TryFindResource("SecondaryForegroundBrush") as Brush ?? Brushes.Gray;
                    var warningFg = Application.Current.TryFindResource("WarningTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00));

                    var dateTb = new TextBlock
                    {
                        Text = adv.Date.ToString("dd.MM.yy"),
                        FontSize = 11,
                        Foreground = secondaryFg,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    };
                    Grid.SetColumn(dateTb, 0);
                    row.Children.Add(dateTb);

                    var noteTb = new TextBlock
                    {
                        Text = adv.Note ?? "",
                        FontSize = 11,
                        Foreground = secondaryFg,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    };
                    Grid.SetColumn(noteTb, 1);
                    row.Children.Add(noteTb);

                    var amountTb = new TextBlock
                    {
                        Text = $"{adv.Amount:N0}{vm.CurrencySuffix}",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = warningFg,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    Grid.SetColumn(amountTb, 2);
                    row.Children.Add(amountTb);

                    if (canEditAdvances)
                    {
                        var errorFg = Application.Current.TryFindResource("ErrorTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xCC, 0x44, 0x44));
                        var deleteBtn = new Button
                        {
                            Content = new TextBlock
                            {
                                Text = "\uE74D",
                                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                FontSize = 11,
                                Foreground = errorFg
                            },
                            Background = System.Windows.Media.Brushes.Transparent,
                            BorderThickness = new Thickness(0),
                            Cursor = Cursors.Hand,
                            Padding = new Thickness(2),
                            Tag = adv.Id,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        var advAmount = adv.Amount;
                        var advEmpName = entry.FullName;
                        var advFirmName = entry.FirmName;
                        deleteBtn.Click += (s, args) =>
                        {
                            if (s is Button btn && btn.Tag is string advId)
                            {
                                vm.DeleteAdvance(advId, advEmpName, advFirmName, advAmount);
                                AdvancePopup.IsOpen = false;
                            }
                        };
                        Grid.SetColumn(deleteBtn, 3);
                        row.Children.Add(deleteBtn);
                    }

                    AdvancePopupList.Children.Add(row);
                    if (adv.AddedBy.Length > 0)
                    {
                        row.Margin = new Thickness(0);
                        AdvancePopupList.Children.Add(new TextBlock
                        {
                            Text = string.Format(L(adv.IsFromPhone ? "FinAdvanceByPhoneFmt" : "FinAdvanceByPcFmt"), adv.AddedBy),
                            FontSize = 11,
                            Foreground = secondaryFg,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Margin = new Thickness(0, 0, 0, 6)
                        });
                    }
                }
            }

            AdvancePopupEmpty.Visibility = hasContent ? Visibility.Collapsed : Visibility.Visible;

            AdvancePopup.PlacementTarget = border;
            AdvancePopup.IsOpen = true;
            e.Handled = true;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) return t;
                var found = FindVisualChild<T>(child);
                if (found != null) return found;
            }
            return null;
        }
    }
}
