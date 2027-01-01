using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Views
{
    public partial class UpdateWindow : Window
    {
        public UpdateWindow(UpdateViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
            foreach (var line in viewModel.Notes)
                NotesPanel.Children.Add(Show(line, NotesPanel.Children.Count == 0));
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Close();
            };
            Closed += (_, _) => viewModel.Stop();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private static UIElement Show(ReleaseNoteLine line, bool isFirst)
        {
            var (size, space) = line.Kind switch
            {
                ReleaseNoteKind.Title => ("FS15", 18),
                ReleaseNoteKind.Heading => ("FS14", 16),
                ReleaseNoteKind.Bullet => ("FS13", 5),
                _ => ("FS13", 8)
            };
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            text.SetResourceReference(TextBlock.FontSizeProperty, size);
            text.SetResourceReference(TextBlock.ForegroundProperty, "ForegroundBrush");
            if (line.Kind is ReleaseNoteKind.Title or ReleaseNoteKind.Heading)
                text.FontWeight = FontWeights.SemiBold;
            foreach (var part in line.Parts)
                text.Inlines.Add(part.IsBold ? new Run(part.Text) { FontWeight = FontWeights.SemiBold } : new Run(part.Text));

            var margin = new Thickness(0, isFirst ? 0 : space, 0, 0);
            if (line.Kind != ReleaseNoteKind.Bullet)
            {
                text.Margin = margin;
                return text;
            }

            var dot = new TextBlock { Text = "•", Width = 16 };
            dot.SetResourceReference(TextBlock.FontSizeProperty, size);
            dot.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            DockPanel.SetDock(dot, Dock.Left);
            var row = new DockPanel { Margin = margin };
            row.Children.Add(dot);
            row.Children.Add(text);
            return row;
        }
    }
}
