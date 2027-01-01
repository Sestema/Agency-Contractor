using System.Collections.Generic;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public sealed class AIScanPromptsTests
    {
        [Theory]
        [InlineData("7105081280", "710508/1280")]
        [InlineData("710508 1280", "710508/1280")]
        [InlineData("710508/1280", "710508/1280")]
        [InlineData("7105081283", null)] // the check digit is wrong
        [InlineData("7113081280", null)] // there is no such month
        [InlineData("001521795", null)] // the number of a card
        [InlineData("20001009-08996", "20001009-08996")]
        [InlineData("81081509314", "81081509314")]
        public void BirthNumber_ShouldBeWrittenWithTheSlash(string printed, string? expected)
        {
            foreach (var docKey in new[] { "passport", "passport2", "visa", "visa2", "id_card", "id_card_back" })
            {
                var cleaned = AIScanPrompts.ValidateAndCleanParsedFields(docKey, new Dictionary<string, string> { ["RodneCislo"] = printed });
                Assert.Equal(expected, cleaned.GetValueOrDefault("RodneCislo"));
            }
        }

        [Theory]
        [InlineData("710508/1280", "08.05.1971", false)]
        [InlineData("710508/1280", "09.05.1971", true)]
        [InlineData("855602/1441", "02.06.1985", false)]
        [InlineData("20001009-08996", "01.01.1990", false)]
        [InlineData("710508/1280", "", false)]
        [InlineData("", "08.05.1971", false)]
        public void BirthNumber_ShouldBeComparedWithTheBirthDate(string number, string date, bool isOther) =>
            Assert.Equal(isOther, AIScanPrompts.IsOfAnotherBirthDate(number, date));

        [Theory]
        [InlineData("passport2")]
        [InlineData("visa")]
        [InlineData("visa2")]
        public void SecondPageAndVisa_ShouldFillTheBirthNumberOnlyWhenItIsEmpty(string docKey)
        {
            Assert.Contains("RodneCislo", AIScanPrompts.GetPrompt(docKey));
            var read = AIScanPrompts.ValidateAndCleanParsedFields(docKey, new Dictionary<string, string> { ["RodneCislo"] = "7105081280" });

            var empty = new Win11DesktopApp.EmployeeModels.EmployeeData();
            new EmployeeScanFiller(empty, false).Apply(docKey, read, 8);
            Assert.Equal("710508/1280", empty.RodneCislo);
            Assert.True(empty.HasRodneCisloData);

            var filled = new Win11DesktopApp.EmployeeModels.EmployeeData { RodneCislo = "881102/8963" };
            new EmployeeScanFiller(filled, false).Apply(docKey, read, 8);
            Assert.Equal("881102/8963", filled.RodneCislo);
        }

        [Theory]
        [InlineData("Hungarian", "Hungary")]
        [InlineData("SLOVAK", "Slovakia")]
        [InlineData("Ukrainian", "Ukraine")]
        [InlineData("Moldovan", "Moldova")]
        public void Citizenship_ShouldBeACountry(string read, string expected) =>
            Assert.Equal(expected, AIScanPrompts.ValidateAndCleanParsedFields("passport", new Dictionary<string, string> { ["Citizenship"] = read })["Citizenship"]);

        [Fact]
        public void IdCardBack_ShouldTakeTheIssueDateOfAResidenceCard()
        {
            Assert.Contains("VisaStartDate = the date on that same line DATUM VYDÁNÍ", AIScanPrompts.GetPrompt("id_card_back"));

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("id_card_back", new Dictionary<string, string>
            {
                [AIScanPrompts.DocumentKindKey] = "residence_permit",
                [AIScanPrompts.SourcePrefix + "VisaStartDate"] = "DATUM VYDÁNÍ - MÍSTO VYDÁNÍ",
                ["VisaStartDate"] = "03.08.2023"
            });

            Assert.Equal("03.08.2023", cleaned["VisaStartDate"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldRemoveVisaStartDate_WhenItMatchesBirthDate()
        {
            var parsed = new Dictionary<string, string>
            {
                ["BirthDate"] = "04.03.1996",
                ["VisaStartDate"] = "04.03.1996",
                ["VisaExpiry"] = "04.03.2027"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("visa", parsed);

            Assert.False(cleaned.ContainsKey("VisaStartDate"));
            Assert.Equal("04.03.2027", cleaned["VisaExpiry"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldRemoveVisaStartDate_WhenItIsAfterVisaExpiry()
        {
            var parsed = new Dictionary<string, string>
            {
                ["VisaStartDate"] = "10.05.2027",
                ["VisaExpiry"] = "09.05.2027"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("visa", parsed);

            Assert.False(cleaned.ContainsKey("VisaStartDate"));
            Assert.Equal("09.05.2027", cleaned["VisaExpiry"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldRemovePassportAuthority_WhenItIsCountryOrPassportNumber()
        {
            var countryAuthority = AIScanPrompts.ValidateAndCleanParsedFields("passport", new Dictionary<string, string>
            {
                ["PassportAuthority"] = "Ukraine",
                ["PassportNumber"] = "GB780524"
            });
            var numberAuthority = AIScanPrompts.ValidateAndCleanParsedFields("passport", new Dictionary<string, string>
            {
                ["PassportAuthority"] = "GB780524",
                ["PassportNumber"] = "GB780524"
            });

            Assert.False(countryAuthority.ContainsKey("PassportAuthority"));
            Assert.False(numberAuthority.ContainsKey("PassportAuthority"));
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldKeepFourDigitPassportAuthorityCode()
        {
            var parsed = new Dictionary<string, string>
            {
                ["PassportAuthority"] = "5142"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("passport", parsed);

            Assert.Equal("5142", cleaned["PassportAuthority"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldKeepRealAuthorityText()
        {
            var parsed = new Dictionary<string, string>
            {
                ["PassportAuthority"] = "MV ČR OAMP"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("id_card_back", parsed);

            Assert.Equal("MV ČR OAMP", cleaned["PassportAuthority"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldNormalizeKnownCountryCodes()
        {
            var parsed = new Dictionary<string, string>
            {
                ["PassportCountry"] = "UKR",
                ["IssuingCountry"] = "CZE",
                ["Citizenship"] = "ROU"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("passport", parsed);

            Assert.Equal("Ukraine", cleaned["PassportCountry"]);
            Assert.Equal("Czech Republic", cleaned["IssuingCountry"]);
            Assert.Equal("Romania", cleaned["Citizenship"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldKeepPolishPeselAndNationality()
        {
            var parsed = new Dictionary<string, string>
            {
                ["RodneCislo"] = "81081509314",
                ["Citizenship"] = "POLSKIE",
                ["IssuingCountry"] = "Rzeczpospolita Polska",
                ["PassportCity"] = "Bielsko-Biała",
                ["PassportAuthority"] = "BURMISTRZ M. I G. TWARDOGÓRA"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("id_card_back", parsed);

            Assert.Equal("81081509314", cleaned["RodneCislo"]);
            Assert.Equal("Poland", cleaned["Citizenship"]);
            Assert.Equal("Poland", cleaned["IssuingCountry"]);
            Assert.Equal("Bielsko-Biała", cleaned["PassportCity"]);
            Assert.Equal("BURMISTRZ M. I G. TWARDOGÓRA", cleaned["PassportAuthority"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldKeepNineDigitCzechCitizenIdNumber()
        {
            var parsed = new Dictionary<string, string>
            {
                ["CardKind"] = "ceska_obcanka",
                ["WorkPermitName"] = "Ceska obcanka",
                ["PassportNumber"] = "218096814"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("id_card", parsed);

            Assert.Equal("218096814", cleaned["PassportNumber"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldKeepNineDigitCzechResidenceCardNumber()
        {
            var parsed = new Dictionary<string, string>
            {
                ["CardKind"] = "czech_residence",
                ["WorkPermitName"] = "Trvalý pobyt",
                ["PassportNumber"] = "001237510",
                ["VisaNumber"] = "001237510",
                ["Citizenship"] = "Ukraine",
                ["IssuingCountry"] = "Czech Republic",
                ["PassportAuthority"] = "MV ČR PLZEŇ"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("id_card", parsed);

            Assert.Equal("001237510", cleaned["PassportNumber"]);
        }

        [Fact]
        public void ValidateAndCleanParsedFields_ShouldRemoveNineDigitNumberFromPassportScan()
        {
            var parsed = new Dictionary<string, string>
            {
                ["PassportNumber"] = "218096814"
            };

            var cleaned = AIScanPrompts.ValidateAndCleanParsedFields("passport", parsed);

            Assert.False(cleaned.ContainsKey("PassportNumber"));
        }

        [Fact]
        public void NormalizeScanGender_ShouldTreatPolishFemaleMarkAsFemale()
        {
            Assert.Equal("female", AIScanPrompts.NormalizeScanGender("K"));
            Assert.Equal("male", AIScanPrompts.NormalizeScanGender("M"));
        }
    }
}
