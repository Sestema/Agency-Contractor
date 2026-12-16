using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Views
{
    /// <summary>
    /// Small sample of the salary report in one style. It uses the colours of the real export; the names and sums are made up.
    /// </summary>
    public sealed class SalaryStylePreview : Border
    {
        private const string Ink = "#1F2933";
        private static readonly double[] Widths = { 24, 100, 62, 54, 54, 70, 62 };

        private readonly SalaryExportStyle _style;
        private readonly StackPanel _rows = new();

        public SalaryStylePreview(SalaryExportStyle style)
        {
            _style = style;
            Background = Brushes.White;
            Padding = new Thickness(8);
            Width = 446;
            Child = _rows;
            IsHitTestVisible = false;
            UseLayoutRounding = true;
            TextElement.SetFontFamily(this, new FontFamily("Segoe UI"));
            TextElement.SetFontSize(this, 11);
            Draw();
        }

        private void Draw()
        {
            var s = _style;
            _rows.Children.Add(new TextBlock
            {
                Text = s.IsClassic ? "10.2026" : "Výplaty 10.2026",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush(s.TitleText),
                Background = Brush(s.BandBack),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 0, 0, s.IsClassic ? 5 : 0)
            });
            if (!s.IsClassic)
            {
                _rows.Children.Add(new TextBlock
                {
                    Text = "Firma: 2  ·  3 os.",
                    Foreground = Brush(s.BandText),
                    Background = Brush(s.BandBack),
                    TextAlignment = TextAlignment.Center,
                    Padding = new Thickness(0, 0, 0, 3),
                    Margin = new Thickness(0, 0, 0, 5)
                });
            }

            var strong = s.StrongLines ? s.HeaderText : null;
            Row(s.HeaderBack, s.HeaderText, true, strong, strong, s.IsClassic ? "" : "Č.", "Jméno", "Hrubá", "Záloha", "+", "K výplatě", s.StatusAsText ? "Stav" : "✓");
            Firm("Firma Alfa s.r.o.", "59 480", 1, 2, ("Novák Petr", "37 125", "", "", "37 125", true), ("Malá Eva", "23 855", "2 000", "500", "22 355", false));
            Firm("Firma Beta a.s.", "31 860", 1, 1, ("Horák Ivan", "28 860", "", "3 000", "31 860", true));
            strong = s.StrongLines ? s.TotalText : null;
            Row(s.TotalBack, s.TotalText, true, strong, strong, "", "Celkem", "89 840", "2 000", "3 500", "91 340", "");

            // The ending: expenses, the grand total and the statistics.
            _rows.Children.Add(new Border { Height = 6 });
            Row(s.BlockBack, s.BlockText, true, null, s.Line, "", "Výdaje firmy", "", "", "", "12 000", "");
            strong = s.StrongLines ? s.TotalText : null;
            Row(s.IsClassic ? "#FFD966" : s.TotalBack, s.TotalText, true, strong, strong, "", "Výplaty + výdaje", "", "", "", "103 340", "");
            _rows.Children.Add(new Border { Height = 6 });
            Row(s.HeaderBack, s.HeaderText, true, strong, strong, "", "Firma", "Částka", "", "Hodiny", "", "");
            Row("#FFFFFF", Ink, false, null, s.Line, "", "Firma Alfa s.r.o.", "59 480", "", "370,0", "", "");
            Row("#FFFFFF", Ink, false, null, s.Line, "", "Firma Beta a.s.", "31 860", "", "222,0", "", "");
        }

        private void Firm(
            string name, string sum, int paid, int count,
            params (string Name, string Gross, string Advance, string Extra, string Net, bool Paid)[] people)
        {
            var s = _style;
            if (s.IsClassic)
            {
                _rows.Children.Add(new Border
                {
                    Background = Brush(s.BandBack),
                    BorderBrush = Brush(s.HeaderBack),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = name,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brush(s.BandText),
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                });
            }
            else
            {
                var caption = s.ShowFirmDetails ? $"{name} · {count} os. · vyplaceno {paid} z {count}" : $"{name} · {count} os.";
                var band = Row(s.BandBack, s.BandText, true, null, s.StrongLines ? s.BandText : s.Line,
                    "", "", "", "", "", "", "");
                var center = new TextBlock
                {
                    Text = caption,
                    Foreground = Brush(s.BandText),
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumnSpan(center, Widths.Length);
                band.Children.Add(center);
            }

            for (var i = 0; i < people.Length; i++)
            {
                var p = people[i];
                var zero = s.IsClassic ? "0,00" : "–";
                var back = s.IsClassic && p.Paid ? "#E8F5E9" : i % 2 == 1 ? s.AltRowBack : "#FFFFFF";
                var mark = s.StatusAsText ? (p.Paid ? "Vyplaceno" : "Čeká") : p.Paid ? "✓" : s.UnpaidBox ? "☐" : "";
                var row = Row(back, Ink, s.IsClassic, null, s.Line, s.IsClassic ? "" : (i + 1).ToString(), p.Name, p.Gross,
                    p.Advance.Length > 0 ? p.Advance : zero, p.Extra.Length > 0 ? p.Extra : zero, p.Net, mark);

                Cell(row, 1).FontWeight = FontWeights.SemiBold;
                if (p.Advance.Length > 0) Cell(row, 3).Foreground = Brush(s.AdvanceText);
                var net = Cell(row, 5);
                net.Foreground = Brush(s.NetText);
                net.FontWeight = FontWeights.SemiBold;
                if (s.NetBack.Length > 0) net.Background = Brush(s.NetBack);
                var paidCell = Cell(row, 6);
                paidCell.Foreground = Brush(s.PaidText);
                if (s.StatusAsText)
                {
                    paidCell.Background = Brush(p.Paid ? SalaryExportStyles.StatusPaidBack : SalaryExportStyles.StatusWaitingBack);
                    paidCell.Foreground = Brush(p.Paid ? SalaryExportStyles.StatusPaidText : SalaryExportStyles.StatusWaitingText);
                }
            }

            if (s.FirmTotalRow)
                Row(s.BlockBack, s.BlockText, true, null, s.Line, "", "Celkem za firmu",
                    count == 2 ? "60 980" : "28 860", count == 2 ? "2 000" : "–", count == 2 ? "500" : "3 000", sum, "");
        }

        private static TextBlock Cell(Grid row, int column) => (TextBlock)row.Children[column];

        private Grid Row(string back, string text, bool bold, string? topLine, string? bottomLine, params string[] cells)
        {
            var grid = new Grid();
            for (var i = 0; i < cells.Length; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Widths[i], GridUnitType.Star) });
                var cell = new TextBlock
                {
                    Text = cells[i],
                    Foreground = Brush(text),
                    FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                    Padding = new Thickness(4, 1.5, 4, 1.5),
                    TextAlignment = i == 1 ? TextAlignment.Left : i is 0 or 6 || _style.IsClassic ? TextAlignment.Center : TextAlignment.Right
                };
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }

            var line = bottomLine ?? topLine;
            _rows.Children.Add(new Border
            {
                Background = Brush(back),
                BorderBrush = line == null ? null : Brush(line),
                BorderThickness = new Thickness(0, topLine == null ? 0 : 1.5, 0, bottomLine == null ? 0 : topLine == null ? 0.7 : 1.5),
                Child = grid
            });
            return grid;
        }

        private static SolidColorBrush Brush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }
}
