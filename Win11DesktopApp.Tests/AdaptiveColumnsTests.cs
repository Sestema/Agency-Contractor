using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Win11DesktopApp.Helpers;
using Xunit;

namespace Win11DesktopApp.Tests;

public class AdaptiveColumnsTests
{
    [Fact]
    public void Columns_FollowGridWidth_KeepMinimums_AndScrollOnlyWhenTheyDoNotFit()
    {
        RunSta(() =>
        {
            var grid = new DataGrid { AutoGenerateColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column, BorderThickness = new Thickness(0) };
            foreach (var (weight, min) in new[] { (100, 80), (200, 80), (100, 90) })
                grid.Columns.Add(new DataGridTextColumn { Width = new DataGridLength(weight, DataGridLengthUnitType.Star), MinWidth = min });
            grid.Columns.Add(new DataGridTextColumn { Width = 100, MinWidth = 100, CanUserResize = false });
            AdaptiveColumns.SetEnabled(grid, true);

            // An invisible popup-style host: the grid gets a real layout without showing a window.
            using var host = new HwndSource(new HwndSourceParameters("AdaptiveColumnsTests", 900, 200) { WindowStyle = unchecked((int)0x80000000) });
            host.RootVisual = grid;

            void Resize(double width)
            {
                grid.Width = width;
                for (var i = 0; i < 4; i++)
                {
                    grid.UpdateLayout();
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
                }
            }

            foreach (var width in new[] { 900d, 420d, 700d, 900d })
            {
                Resize(width);
                Assert.InRange(grid.Columns.Sum(column => column.ActualWidth), width - 8, width);
                Assert.All(grid.Columns, column => Assert.True(column.ActualWidth >= column.MinWidth - 0.5));
                Assert.Equal(100, grid.Columns[3].ActualWidth, 1);
                Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetHorizontalScrollBarVisibility(grid));
            }

            Assert.Equal(2, grid.Columns[1].ActualWidth / grid.Columns[0].ActualWidth, 1);

            Resize(300);
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(grid));
            Assert.All(grid.Columns, column => Assert.True(column.ActualWidth >= column.MinWidth - 0.5));
        });
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
            throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
