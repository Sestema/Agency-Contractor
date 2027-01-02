using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Win11DesktopApp.Helpers;

namespace Win11DesktopApp.Tests
{
    public class FitBoxTests
    {
        [Theory]
        [InlineData(1920, 1000, 1120, 760, false)]   // a large window: the usual size, nothing more
        [InlineData(1366, 650, 1120, 650, false)]    // low: only the height gives way
        [InlineData(710, 440, 710, 440, true)]       // narrow as well: columns go under each other
        [InlineData(double.PositiveInfinity, double.PositiveInfinity, 1120, 760, false)]
        public void Box_KeepsItsUsualSize_AndShrinksOnlyWhenThereIsLessRoom(double w, double h, double width, double height, bool narrow) => OnSta(() =>
        {
            var inside = new Border();
            var box = new FitBox { UsualWidth = 1120, UsualHeight = 760, NarrowBelow = 900, Child = inside };

            box.Measure(new Size(w, h));
            box.Arrange(new Rect(box.DesiredSize));

            Assert.Equal(new Size(width, height), box.DesiredSize);
            Assert.Equal(new Size(width, height), inside.RenderSize);
            Assert.Equal(narrow, box.IsNarrow);
        });

        [Theory]
        [InlineData("EmployeeDetailsView.xaml")]
        [InlineData("AddEmployeeWizardView.xaml")]
        [InlineData("AddCompanyView.xaml")]
        public void LargeDialogs_StandInABoxThatFitsTheWindow(string view)
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder != null && !Directory.Exists(Path.Combine(folder.FullName, "Win11DesktopApp", "Views")))
                folder = folder.Parent;

            Assert.Contains("<h:FitBox ", File.ReadAllText(Path.Combine(folder!.FullName, "Win11DesktopApp", "Views", view)));
        }

        private static void OnSta(Action test)
        {
            Exception? error = null;
            var thread = new Thread(() => { try { test(); } catch (Exception ex) { error = ex; } });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}
