using System.Globalization;
using System.Windows;
using Win11DesktopApp.Converters;

namespace Win11DesktopApp.Tests
{
    public class EmployeeTileTests
    {
        [Theory]
        [InlineData("Active", Visibility.Collapsed)]
        [InlineData("Активний", Visibility.Collapsed)]
        [InlineData("", Visibility.Collapsed)]
        [InlineData(null, Visibility.Collapsed)]
        [InlineData("OnLeave", Visibility.Visible)]
        [InlineData("Na dovolené", Visibility.Visible)]
        [InlineData("AwaitingDocs", Visibility.Visible)]
        [InlineData("Dismissed", Visibility.Visible)]
        public void Status_IsShownOnlyWhenNotActive(string? status, Visibility expected) =>
            Assert.Equal(expected, new StatusNoticeVisibilityConverter().Convert(status!, typeof(Visibility), null!, CultureInfo.InvariantCulture));
    }
}
