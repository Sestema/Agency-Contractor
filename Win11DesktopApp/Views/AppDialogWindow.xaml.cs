using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Win11DesktopApp.Views
{
    /// <summary>
    /// Themed message window used by <see cref="AppMessageBox"/>. It only shows
    /// what it is given and returns the same results as the Windows message box.
    /// </summary>
    public partial class AppDialogWindow : Window
    {
        private readonly MessageBoxButton _buttons;
        private MessageBoxResult _result;

        public MessageBoxResult Result => _result;

        public AppDialogWindow(string message, string caption, MessageBoxButton buttons,
            MessageBoxImage image, MessageBoxResult defaultResult)
        {
            InitializeComponent();
            _buttons = buttons;
            _result = CancelResult(buttons);

            Title = string.IsNullOrWhiteSpace(caption) ? " " : caption;
            TitleText.Text = caption ?? string.Empty;
            TitleText.Visibility = string.IsNullOrWhiteSpace(caption) ? Visibility.Collapsed : Visibility.Visible;
            MessageText.Text = message ?? string.Empty;

            ApplyIcon(image);
            ApplyButtons(buttons, image, defaultResult);

            CopyButton.Visibility = image == MessageBoxImage.Error ? Visibility.Visible : Visibility.Collapsed;

            PreviewKeyDown += OnPreviewKeyDown;
            Loaded += (_, _) =>
            {
                var focus = SecondaryButton.IsDefault ? SecondaryButton : PrimaryButton;
                focus.Focus();
            };
        }

        /// <summary>Before the program closes: «Save and close», «Close without saving», «Stay». Without saving: only the last two.</summary>
        public static AppDialogWindow AskBeforeClosing(string message, string caption, bool canSave)
        {
            var dialog = new AppDialogWindow(message, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            dialog._result = MessageBoxResult.Cancel;
            dialog._isCloseQuestion = true;
            dialog.PrimaryButton.SetResourceReference(ContentProperty, canSave ? "CloseSave" : "CloseStay");
            dialog._primaryResult = canSave ? MessageBoxResult.Yes : MessageBoxResult.Cancel;
            dialog.ThirdButton.SetResourceReference(ContentProperty, "CloseDiscard");
            dialog.ThirdButton.Visibility = Visibility.Visible;
            dialog.SecondaryButton.SetResourceReference(ContentProperty, "CloseStay");
            dialog.SecondaryButton.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
            return dialog;
        }

        private bool _isCloseQuestion;
        private MessageBoxResult? _primaryResult;

        private MessageBoxResult Cancelled => _isCloseQuestion ? MessageBoxResult.Cancel : CancelResult(_buttons);

        private void Third_Click(object sender, RoutedEventArgs e)
        {
            _result = MessageBoxResult.No;
            Close();
        }

        private void ApplyIcon(MessageBoxImage image)
        {
            string glyph, bgKey, fgKey;
            switch (image)
            {
                case MessageBoxImage.Error:
                    glyph = "\uEA39"; bgKey = "ErrorChipBackgroundBrush"; fgKey = "ErrorChipForegroundBrush"; break;
                case MessageBoxImage.Warning:
                    glyph = "\uE7BA"; bgKey = "WarningChipBackgroundBrush"; fgKey = "WarningChipForegroundBrush"; break;
                case MessageBoxImage.Question:
                    glyph = "\uE9CE"; bgKey = "AccentLightBrush"; fgKey = "AccentDarkBrush"; break;
                case MessageBoxImage.Information:
                    glyph = "\uE946"; bgKey = "InfoChipBackgroundBrush"; fgKey = "InfoChipForegroundBrush"; break;
                default:
                    IconBadge.Visibility = Visibility.Collapsed;
                    return;
            }
            IconGlyph.Text = glyph;
            IconBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, bgKey);
            IconGlyph.SetResourceReference(TextElement_Foreground, fgKey);
        }

        private static readonly DependencyProperty TextElement_Foreground = System.Windows.Controls.TextBlock.ForegroundProperty;

        private void ApplyButtons(MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            switch (buttons)
            {
                case MessageBoxButton.YesNo:
                    PrimaryButton.SetResourceReference(ContentProperty, "DlgYes");
                    SecondaryButton.SetResourceReference(ContentProperty, "DlgNo");
                    SecondaryButton.Visibility = Visibility.Visible;
                    break;
                case MessageBoxButton.OKCancel:
                    PrimaryButton.SetResourceReference(ContentProperty, "DlgOk");
                    SecondaryButton.SetResourceReference(ContentProperty, "BtnCancel");
                    SecondaryButton.Visibility = Visibility.Visible;
                    break;
                default:
                    PrimaryButton.SetResourceReference(ContentProperty, "DlgOk");
                    break;
            }

            // A yes/no question shown as a warning is a destructive confirmation:
            // the "yes" button turns red so it is not pressed by habit.
            if (buttons == MessageBoxButton.YesNo && image == MessageBoxImage.Warning)
            {
                PrimaryButton.SetResourceReference(BackgroundProperty, "ErrorBrush");
                PrimaryButton.Foreground = Brushes.White;
            }

            bool secondaryDefault = SecondaryButton.Visibility == Visibility.Visible &&
                (defaultResult == MessageBoxResult.No || defaultResult == MessageBoxResult.Cancel);
            SecondaryButton.IsDefault = secondaryDefault;
            PrimaryButton.IsDefault = !secondaryDefault;
        }

        private static MessageBoxResult CancelResult(MessageBoxButton buttons) => buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK,
        };

        private void Primary_Click(object sender, RoutedEventArgs e)
        {
            _result = _primaryResult ?? (_buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK);
            Close();
        }

        private void Secondary_Click(object sender, RoutedEventArgs e)
        {
            _result = Cancelled;
            Close();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                _result = Cancelled;
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && !MessageText.IsKeyboardFocusWithin)
            {
                CopyText();
                e.Handled = true;
            }
        }

        private void Copy_Click(object sender, RoutedEventArgs e) => CopyText();

        private void CopyText()
        {
            try
            {
                var text = string.IsNullOrWhiteSpace(TitleText.Text)
                    ? MessageText.Text
                    : TitleText.Text + Environment.NewLine + MessageText.Text;
                Clipboard.SetText(text);
                CopyLabel.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "DlgCopied");
            }
            catch
            {
                // The clipboard can be held by another program; copying is optional.
            }
        }

        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.TextBox) return;
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }
}
