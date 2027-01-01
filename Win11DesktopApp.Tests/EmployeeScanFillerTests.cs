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

        [Theory]
        [InlineData(8, "MV ČR PLZEŇ")]
        [InlineData(4, "MV ČR PLZEŇ")]
        [InlineData(2, "")]
        public void BackOfAnIdCard_SaysWhoIssuedIt_AlsoForTheSecondSide(int step, string expected)
        {
            var card = Fill("id_card_back", new() { ["PassportAuthority"] = "MV ČR PLZEŇ", ["CardKind"] = "czech_residence" }, step);

            Assert.Equal(("MV ČR PLZEŇ", expected), (card.PassportAuthority, card.VisaAuthority));
        }

        [Theory] // the issuer before, the one of the visa, the new one; the visa after it
        [InlineData("", "", "MV ČR PLZEŇ", "MV ČR PLZEŇ")]
        [InlineData("MV ČR BRNO", "MV ČR BRNO", "MV ČR PLZEŇ", "MV ČR PLZEŇ")]
        [InlineData("MV ČR BRNO", "OAMP Praha", "MV ČR PLZEŇ", "OAMP Praha")]
        [InlineData("MV ČR BRNO", "MV ČR BRNO", "", "MV ČR BRNO")]
        public void NewBackOfAnIdCard_KeepsAnotherIssuerOfAPerson(string was, string visa, string now, string expected)
        {
            var card = new EmployeeData { PassportAuthority = now, VisaAuthority = visa };

            Assert.Equal(visa != expected, EmployeeScanFiller.TakeIssuerOfBack(card, was));
            Assert.Equal(expected, card.VisaAuthority);
        }

        [Fact]
        public void EmptyAnswer_LeavesWhatIsThere()
        {
            var card = Fill("passport", new(), 2, new EmployeeData { FirstName = "Jan", PassportNumber = "1" });

            Assert.Equal(("Jan", "1"), (card.FirstName, card.PassportNumber));
        }
    }
}
