using System;
using System.Collections.Generic;
using System.Linq;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public sealed class EmployeeAiCheckTests
    {
        private static EmployeeData Card() => new()
        {
            FirstName = "Oleh", LastName = "Koval", BirthDate = "12.05.1990", Gender = "male", EmployeeType = "visa", VisaDocType = "visa_sticker",
            PassportNumber = "FA 123456", PassportExpiry = "17.06.2032", Citizenship = "Ukraine", RodneCislo = "900512/0017"
        };

        private static AiCheckKind? KindOf(string type, EmployeeData card, string field, params (string Name, string Value)[] read) =>
            EmployeeAiCheck.Compare(type, card, read.ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase)).SingleOrDefault(item => item.Field == field)?.Kind;

        [Theory]
        [InlineData("PassportNumber", "FA123456", AiCheckKind.Same)]
        [InlineData("PassportNumber", "FA123457", AiCheckKind.Different)]
        [InlineData("PassportExpiry", "2032-06-17", AiCheckKind.Same)]
        [InlineData("PassportCity", "Kyiv", AiCheckKind.Empty)]
        [InlineData("RodneCislo", "900512/0017", AiCheckKind.Empty)] // the card says that it has none
        [InlineData("Citizenship", "Ukrainé", AiCheckKind.Letters)]
        [InlineData("FirstName", "OLEH", AiCheckKind.Same)]
        [InlineData("LastName", "Kovál", AiCheckKind.Letters)]
        [InlineData("LastName", "Kovar", AiCheckKind.Similar)]
        [InlineData("LastName", "Shevchenko", AiCheckKind.Different)]
        [InlineData("BirthDate", "12.05.1991", AiCheckKind.Different)]
        public void Compare_ShouldSayHowTheDocumentDiffers(string field, string value, AiCheckKind expected) =>
            Assert.Equal(expected, KindOf("passport", Card(), field, (field, value)));

        [Fact]
        public void Compare_ShouldReadTheGenderFromTheLetter()
        {
            Assert.Equal(AiCheckKind.Different, KindOf("passport", Card(), "Gender", ("Sex", "F")));
            Assert.Equal(AiCheckKind.Unsure, KindOf("passport", Card(), "Gender", ("Sex", "F"), (AIScanPrompts.ConfidencePrefix + "Sex", "0.3")));
            Assert.Null(KindOf("passport", Card(), "Gender", ("Sex", "?")));
        }

        [Fact]
        public void Compare_ShouldNotMindSwappedNames() =>
            Assert.Empty(EmployeeAiCheck.Compare("insurance", Card(), new Dictionary<string, string> { ["FirstName"] = "Koval", ["LastName"] = "Oleh" }));

        [Fact]
        public void Files_And_Prompts_ShouldFollowTheKindOfTheDocuments()
        {
            var card = Card();
            card.Files.Passport = "a.jpg";
            card.Files.PassportPage2 = "b.jpg";
            Assert.Equal(("passport", "a.jpg"), (EmployeeAiCheck.PromptKeyOf("passport", card), EmployeeAiCheck.FileOf("passport", card)));
            Assert.Equal(("visa", "b.jpg"), (EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.FileOf("visa", card)));
            card.VisaDocType = "id_card";
            card.Files.Visa = "c.jpg";
            Assert.Equal(("visa2", "c.jpg"), (EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.FileOf("visa", card)));
            (card.EmployeeType, card.EuDocumentType) = ("eu_citizen", "id_card");
            Assert.Equal(("id_card", "id_card_back"), (EmployeeAiCheck.PromptKeyOf("passport", card), EmployeeAiCheck.PromptKeyOf("visa", card)));
            Assert.Contains("WorkPermitName", EmployeeAiCheck.FieldsOf("visa", card));
        }

        [Theory]
        [InlineData("LastName", " NOVÁK-SVOBODA ", "Novák-Svoboda")]
        [InlineData("VisaExpiry", "2027-01-05", "05.01.2027")]
        [InlineData("VisaNumber", " ab 12 ", "ab 12")]
        public void ToSave_ShouldGiveTheValueOfTheCard(string field, string value, string expected) => Assert.Equal(expected, EmployeeAiCheck.ToSave(field, value));
    }
}
