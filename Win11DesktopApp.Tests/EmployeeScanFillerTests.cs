using System.Collections.Generic;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>The program and the server fill the card of an employee by the same rules.</summary>
    public class EmployeeScanFillerTests
    {
        private static EmployeeData Fill(string key, Dictionary<string, string> data, int? step = null, EmployeeData? card = null)
        {
            card ??= new EmployeeData();
            new EmployeeScanFiller(card, false).Apply(key, data, step);
            return card;
        }

        [Fact]
        public void Passport_FillsNameNumberAndCity()
        {
            var card = Fill("passport", new()
            {
                ["FirstName"] = "OLEKSANDR", ["LastName"] = "KOVALCHUK", ["PassportNumber"] = "FX123456", ["PassportCity"] = "ЛЬВІВСЬКА ОБЛ./UKR", ["Citizenship"] = "Ukraine",
            }, 2);

            Assert.Equal(("Oleksandr", "Kovalchuk", "FX123456", "Lviv"), (card.FirstName, card.LastName, card.PassportNumber, card.PassportCity));
        }

        [Theory]
        [InlineData("Všeobecná zdravotní pojišťovna České republiky")]
        [InlineData("VŠEOBECNÁ ZDRAVOTNÍ POJIŠŤOVNA ČESKÉ REPUBLIKY")]
        [InlineData("vzp")]
        public void Insurance_FindsTheCompany(string written)
        {
            var card = Fill("insurance", new() { ["InsuranceCompanyFull"] = written });

            Assert.Equal("VZP", card.InsuranceCompanyShort);
        }

        [Fact]
        public void EmptyAnswer_LeavesWhatIsThere()
        {
            var card = Fill("passport", new(), 2, new EmployeeData { FirstName = "Jan", PassportNumber = "1" });

            Assert.Equal(("Jan", "1"), (card.FirstName, card.PassportNumber));
        }
    }
}
