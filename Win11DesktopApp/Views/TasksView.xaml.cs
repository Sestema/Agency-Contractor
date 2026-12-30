using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class TasksView : UserControl
    {
        public TasksView()
        {
            InitializeComponent();
            Loaded += async (_, _) =>
            {
                Watch(Window.GetWindow(this));
                if (Page is { } page)
                    await page.LoadAsync();
            };
            Unloaded += (_, _) => Watch(null);
            IsVisibleChanged += (_, _) => TellWatched();
            DataContextChanged += (_, e) =>
            {
                if (e.OldValue is INotifyPropertyChanged before)
                    before.PropertyChanged -= Page_PropertyChanged;
                if (e.NewValue is INotifyPropertyChanged page)
                    page.PropertyChanged += Page_PropertyChanged;
            };
        }

        // ---- The talk: only what is in front of somebody was read, and its end is what they want to see ----

        private Window? _window;
        private (string? Task, long Last) _talk;

        private void Watch(Window? window)
        {
            if (_window != null)
            {
                _window.Activated -= Window_ActiveChanged;
                _window.Deactivated -= Window_ActiveChanged;
            }
            _window = window;
            if (window != null)
            {
                window.Activated += Window_ActiveChanged;
                window.Deactivated += Window_ActiveChanged;
            }
            TellWatched();
        }

        private void Window_ActiveChanged(object? sender, System.EventArgs e) => TellWatched();

        private void TellWatched()
        {
            if (Page is { } page)
                page.IsWatched = _window is { IsActive: true } && IsVisible;
        }

        private void Page_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(TasksViewModel.Chosen) || Page?.Chosen is not { } row)
                return;
            var talk = (row.Task.Id, row.Talk[^1].Line.N);
            if (talk == _talk)
                return;
            _talk = talk;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, TalkScroll.ScrollToEnd);
        }

        // Enter sends, Shift+Enter begins a new line.
        private void WordBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None)
                return;
            Page?.SayCommand.Execute(null);
            e.Handled = true;
        }

        private TasksViewModel? Page => DataContext as TasksViewModel;

        private void NewWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => NewText.Focus());
        }

        private void Correction_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { CorrectionText.Focus(); CorrectionText.CaretIndex = CorrectionText.Text.Length; });
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (Page is not { } page)
                return;
            if (e.Key == Key.Escape && (page.IsNewOpen || page.IsHandOverOpen || page.IsCorrecting))
            {
                (page.IsNewOpen ? page.New!.CloseCommand : page.IsCorrecting ? page.CloseCorrectionCommand : page.CloseHandOverCommand).Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && page.IsCorrecting)
            {
                page.CorrectNowCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && page.New is { CanAdd: true } form)
            {
                form.AddCommand.Execute(null);
                e.Handled = true;
            }
        }

        // The calendar keeps the mouse after a click; without this the next click anywhere is lost.
        private void Calendar_SelectedDatesChanged(object sender, SelectionChangedEventArgs e) => Mouse.Capture(null);

        // ---- The list of firms and people ----

        private void ChoicePopup_Opened(object? sender, System.EventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ChoiceBox.Focus());

        private void ChoiceList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is TaskChoice choice)
                Page?.New?.ChooseCommand.Execute(choice);
        }

        // From the search field: down goes into the list, Enter takes the first one.
        private void Choice_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Page?.New is not { } form)
                return;
            if (e.Key == Key.Escape)
                form.IsChoicePanelOpen = false;
            else if (e.Key == Key.Enter && (ChoiceList.SelectedItem as TaskChoice ?? form.Choices.FirstOrDefault(choice => !choice.IsHeader)) is { } chosen)
                form.ChooseCommand.Execute(chosen);
            else if (e.Key == Key.Down && ChoiceBox.IsKeyboardFocused && form.Choices.FirstOrDefault(choice => !choice.IsHeader) is { } first)
            {
                ChoiceList.SelectedItem = first;
                (ChoiceList.ItemContainerGenerator.ContainerFromItem(first) as ListBoxItem)?.Focus();
            }
            else
                return;
            e.Handled = true;
        }
    }
}
