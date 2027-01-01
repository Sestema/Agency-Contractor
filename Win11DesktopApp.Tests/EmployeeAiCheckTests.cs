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

        [Theory]
        [InlineData("", "900512/0017", AiCheckKind.Empty)]
        [InlineData("9005120017", "900512/0017", AiCheckKind.Same)]
        [InlineData("900512/0018", "900512/0017", AiCheckKind.Different)]
        [InlineData("20001009-08996", "900512/0017", null)] // the number of the own country stays
        public void Compare_ShouldKnowTheBirthNumberOfTheSecondPage(string current, string read, AiCheckKind? expected)
        {
            var card = Card();
            (card.EmployeeType, card.EuDocumentType, card.RodneCislo, card.HasRodneCisloData) = ("eu_citizen", "passport", current, current.Length > 0);
            Assert.Equal(expected, KindOf("visa", card, "RodneCislo", ("RodneCislo", read)));
        }

        [Fact]
        public void Compare_ShouldReadTheGenderFromTheLetter()
        {
            Assert.Equal(AiCheckKind.Different, KindOf("passport", Card(), "Gender", ("Sex", "F")));
            Assert.Equal(AiCheckKind.Unsure, KindOf("passport", Card(), "Gender", ("Sex", "F"), (AIScanPrompts.ConfidencePrefix + "Sex", "0.3")));
            Assert.Null(KindOf("passport", Card(), "Gender", ("Sex", "?")));
        }

        [Theory]
        [InlineData("Ukraina", "Ukraine", AiCheckKind.Same)]
        [InlineData("UKR", "Ukraine", AiCheckKind.Same)]
        [InlineData("Ukrajina", "Ukraine", AiCheckKind.Same)]
        [InlineData("Україна", "Ukraine", AiCheckKind.Same)]
        [InlineData("Česká republika", "Czech Republic", AiCheckKind.Same)]
        [InlineData("Slovensko", "Slovakia", AiCheckKind.Same)]
        [InlineData("Maďarsko", "Hungary", AiCheckKind.Same)]
        [InlineData("Slovakia", "Ukraine", AiCheckKind.Different)]
        [InlineData("Georgia", "Ukraine", AiCheckKind.Different)]
        [InlineData("Georgia", "Armenia", AiCheckKind.Different)] // two that are not known are not the same
        public void ValuesMatch_ShouldKnowACountryByItsOtherNames(string current, string read, AiCheckKind expected)
        {
            foreach (var field in new[] { "PassportCountry", "Citizenship", "IssuingCountry" })
                Assert.Equal(expected == AiCheckKind.Same, EmployeeAiCheck.ValuesMatch(field, current, read));
            Assert.Equal(current == read, EmployeeAiCheck.ValuesMatch("PassportCity", current, read)); // a town is not a country
        }

        [Theory] // the card has the hooks and the AI has left them out: the card is right
        [InlineData("MV ČR OAMP", "MV CR OAMP", AiCheckKind.Same)]
        [InlineData("MV CR OAMP", "MV ČR OAMP", AiCheckKind.Letters)]
        [InlineData("MV ČR OAMP", "MV SR OAMP", AiCheckKind.Different)]
        public void Compare_ShouldNotMindHooksThatOnlyTheCardHas(string current, string read, AiCheckKind expected)
        {
            var card = Card();
            card.VisaAuthority = current;
            Assert.Equal(expected, KindOf("visa", card, "VisaAuthority", ("VisaAuthority", read)));
        }

        [Fact]
        public void Decompose_ShouldDoTheSameWithoutTheTablesOfWindows()
        {
            for (var letter = '\u00C0'; letter < '\u0460'; letter++)
            {
                // Only letters with one mark over or under them; the server has to know every one of Czech, Slovak, Polish, Hungarian, Romanian and Ukrainian.
                var text = letter.ToString();
                if (!"ÁČĎÉĚÍŇÓŘŠŤÚŮÝŽáčďéěíňóřšťúůýžÄÔĹĽŔäôĺľŕĄĆĘŃŚŹŻąćęńśźżŐŰÖÜőűöüĂÂÎŞŢăâîşţЇЙїйЁёÇçÑñÀÈà".Contains(letter))
                    continue;
                Assert.Equal(Bare(EmployeeAiCheck.Decompose(text, true)), Bare(EmployeeAiCheck.Decompose(text, false)));
                Assert.Equal(1, Bare(EmployeeAiCheck.Decompose(text, false)).Length);
                Assert.Equal(2, EmployeeAiCheck.Decompose(text, false).Length);
            }

            static string Bare(string text) => string.Concat(text.Where(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark));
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
            Assert.Equal(("passport2", "b.jpg"), (EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.FileOf("visa", card)));
            card.VisaDocType = "id_card";
            card.Files.Visa = "c.jpg";
            Assert.Equal(("visa2", "c.jpg"), (EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.FileOf("visa", card)));
            (card.EmployeeType, card.EuDocumentType) = ("eu_citizen", "id_card");
            Assert.Equal(("id_card", "id_card_back"), (EmployeeAiCheck.PromptKeyOf("passport", card), EmployeeAiCheck.PromptKeyOf("visa", card)));
            Assert.Contains("WorkPermitName", EmployeeAiCheck.FieldsOf("visa", card));
        }

        [Theory] // the kind of the documents, the kind of the employee, the files; what is read, with which prompt, and as what the card shows it
        [InlineData("passport_page2_insurance", "eu_citizen", "", "page2.jpg", "page2.jpg", "passport2", "PassportPage2")]
        [InlineData("passport_page2_insurance", "eu_citizen", "old.jpg", "page2.jpg", "page2.jpg", "passport2", "PassportPage2")]
        [InlineData("", "eu_citizen", "old.jpg", "page2.jpg", "page2.jpg", "passport2", "PassportPage2")]
        [InlineData("", "passport_only", "kept.jpg", "", "kept.jpg", "passport2", "PassportPage2")]
        [InlineData("passport_visa_insurance", "visa", "visa.jpg", "", "visa.jpg", "visa", "Visa")]
        [InlineData("passport_visa_insurance", "visa", "visa.jpg", "page2.jpg", "visa.jpg", "visa", "Visa")]
        [InlineData("", "work_permit", "visa.jpg", "page2.jpg", "visa.jpg", "visa", "Visa")]
        public void SecondPageOfAPassport_ShouldNotBeReadAsAVisa(string profile, string type, string visa, string page2, string file, string prompt, string shown)
        {
            var card = Card();
            (card.DocumentProfileType, card.EmployeeType, card.Files.Visa, card.Files.PassportPage2) = (profile, type, visa, page2);
            Assert.Equal((file, prompt, shown), (EmployeeAiCheck.FileOf("visa", card), EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.ShownVisaKind(card)));
            string[] own = ["WorkPermitName", "PassportCity", "PassportCountry"];
            Assert.Equal(shown == "PassportPage2" ? own : [], EmployeeAiCheck.FieldsOf("visa", card).Intersect(own));
            Assert.Superset(new HashSet<string> { "VisaNumber", "VisaStartDate", "VisaExpiry", "VisaAuthority" }, EmployeeAiCheck.FieldsOf("visa", card).ToHashSet());
        }

        [Fact]
        public void BackOfAnIdCard_ShouldBeReadAsBefore()
        {
            var card = Card();
            (card.DocumentProfileType, card.EmployeeType, card.EuDocumentType) = ("eu_id_card_page2_insurance", "eu_citizen", "id_card");
            (card.Files.Visa, card.Files.PassportPage2) = ("old.jpg", "back.jpg");
            Assert.Equal(("back.jpg", "id_card_back", "PassportPage2"), (EmployeeAiCheck.FileOf("visa", card), EmployeeAiCheck.PromptKeyOf("visa", card), EmployeeAiCheck.ShownVisaKind(card)));
            Assert.Equal(EmployeeAiCheck.FieldsOf("visa", card).Length, EmployeeAiCheck.FieldsOf("visa", card).Distinct().Count());
        }

        [Theory]
        [InlineData("", true)]
        [InlineData("MV ČR OAMP", false)]
        public void BackOfAnIdCard_ShouldOfferItsIssuer_WhereItIsMissing(string visaIssuer, bool isOffered)
        {
            var card = Card();
            (card.EmployeeType, card.EuDocumentType, card.PassportAuthority, card.VisaAuthority) = ("eu_citizen", "id_card", "MV ČR PLZEŇ", visaIssuer);
            var found = EmployeeAiCheck.Compare("visa", card, new Dictionary<string, string> { ["PassportAuthority"] = "MV ČR PLZEŇ" }).Where(item => item.Field == "VisaAuthority").ToList();
            Assert.Equal(isOffered ? [new AiCheckItem(AiCheckKind.Empty, "VisaAuthority", "", "MV ČR PLZEŇ")] : [], found);
        }

        [Theory]
        [InlineData("passport", "Přechodný pobyt", true)]
        [InlineData("passport", "", false)]
        [InlineData("residence_permit", "", true)]
        [InlineData("insurance_card", "Přechodný pobyt", false)]
        public void SecondPage_MayBeCalledAPassport_OnlyWithAStatusOfResidence(string kind, string status, bool expected) =>
            Assert.Equal(expected, AIScanPrompts.IsDocumentKindCompatible("passport2", AIScanPrompts.ParseResponse($$"""{"document_kind":"{{kind}}","WorkPermitName":"{{status}}"}""")));

        [Theory]
        [InlineData("LastName", " NOVÁK-SVOBODA ", "Novák-Svoboda")]
        [InlineData("VisaExpiry", "2027-01-05", "05.01.2027")]
        [InlineData("VisaNumber", " ab 12 ", "ab 12")]
        public void ToSave_ShouldGiveTheValueOfTheCard(string field, string value, string expected) => Assert.Equal(expected, EmployeeAiCheck.ToSave(field, value));
    }
}
