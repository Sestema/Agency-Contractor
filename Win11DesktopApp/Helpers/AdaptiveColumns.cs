using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Makes the columns of a DataGrid follow its width. Set AdaptiveColumns.Enabled="True" and give
    /// the columns star widths (their proportions) and a MinWidth. Columns with CanUserResize="False"
    /// keep their own width.
    /// </summary>
    public static class AdaptiveColumns
    {
        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(AdaptiveColumns), new PropertyMetadata(false, OnEnabledChanged));

        public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);
        public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

        // Proportion of a column: first from the XAML star width, then from a width the user has dragged.
        private static readonly DependencyProperty WeightProperty = DependencyProperty.RegisterAttached(
            "Weight", typeof(double), typeof(AdaptiveColumns), new PropertyMetadata(0d));

        private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not DataGrid grid) return;

            grid.SizeChanged -= OnSizeChanged;
            grid.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDragCompleted));

            if (e.NewValue is true)
            {
                grid.SizeChanged += OnSizeChanged;
                grid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDragCompleted), handledEventsToo: true);
            }
        }

        private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged)
                FitToWeights((DataGrid)sender);
        }

        private static void OnDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (e.OriginalSource is not Thumb { TemplatedParent: DataGridColumnHeader }) return;

            // Wait until the grid has laid the new widths out.
            var grid = (DataGrid)sender;
            grid.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                foreach (var column in ResizableColumns(grid))
                    column.SetValue(WeightProperty, column.ActualWidth);
                FitToWeights(grid);
            });
        }

        private static List<DataGridColumn> ResizableColumns(DataGrid grid) =>
            grid.Columns.Where(column => column.CanUserResize).ToList();

        private static void FitToWeights(DataGrid grid)
        {
            var columns = ResizableColumns(grid);
            foreach (var column in columns)
            {
                if ((double)column.GetValue(WeightProperty) <= 0)
                    column.SetValue(WeightProperty, column.Width.IsStar ? column.Width.Value : column.ActualWidth);
            }

            Fit(grid, columns, column => (double)column.GetValue(WeightProperty));
        }

        /// <summary>
        /// Shares the grid width between the columns by their weights, no column below its minimum.
        /// The result is set back as star widths, so WPF only stretches it to the exact size: left
        /// alone, its own star layout overflows when some columns reach their minimum. A horizontal
        /// scrollbar appears only when even the minimum widths do not fit.
        /// </summary>
        public static void Fit(DataGrid grid, IReadOnlyList<DataGridColumn> columns, Func<DataGridColumn, double> weight)
        {
            if (grid.ActualWidth <= 0)
                return;

            var available = grid.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4
                - grid.Columns.Except(columns).Sum(column => column.Width.DisplayValue);
            var fits = available >= columns.Sum(column => column.MinWidth);

            // Columns whose share is below the minimum get the minimum; the rest share what is left.
            var open = new List<DataGridColumn>(columns);
            var share = 0d;
            while (fits && open.Count > 0)
            {
                var left = available - columns.Except(open).Sum(column => column.MinWidth);
                share = left / open.Sum(weight);
                if (open.RemoveAll(column => weight(column) * share < column.MinWidth) == 0)
                    break;
            }

            foreach (var column in columns)
            {
                var width = fits && open.Contains(column) ? weight(column) * share : column.MinWidth;
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Star);
            }

            ScrollViewer.SetHorizontalScrollBarVisibility(
                grid, fits ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        }
    }
}
