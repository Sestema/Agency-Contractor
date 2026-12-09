using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class VacancyTests
    {
        private static readonly DateTime Created = new(2026, 11, 10);

        private static VacancyEmployee Man(string id, int day) => new(id, "Man " + id, "male", new DateTime(2026, 11, day));
        private static VacancyEmployee Woman(string id, int day) => new(id, "Woman " + id, "female", new DateTime(2026, 11, day));

        [Fact]
        public void NewEmployeesAfterCreation_AreCountedByGender()
        {
            var vacancy = new Vacancy { Id = "a", FirmName = "DCK", Men = 2, Women = 1, CreatedAt = Created };
            var employees = new[] { Man("1", 5), Man("2", 10), Man("3", 12), Man("4", 13), Woman("5", 11) };

            var progress = VacancyMatcher.Compute(new[] { vacancy }, employees)["a"];

            Assert.Equal(3, progress.FoundCount);
            Assert.Equal(2, progress.MenFound);
            Assert.Equal(1, progress.WomenFound);
            Assert.DoesNotContain(progress.Found, p => p.EmployeeId == "1"); // started before the position existed
            Assert.DoesNotContain(progress.Found, p => p.EmployeeId == "4"); // no free place for a man any more
        }

        [Fact]
        public void TwoPositionsOfOneFirm_OldestFilledFirst_ExcludedAndClosedRespected()
        {
            var older = new Vacancy { Id = "old", Men = 1, CreatedAt = Created };
            var newer = new Vacancy { Id = "new", Men = 2, CreatedAt = Created.AddDays(1), ExcludedEmployeeIds = new List<string> { "3" } };
            var closed = new Vacancy { Id = "closed", Anyone = 5, CreatedAt = Created.AddDays(-5), ClosedAt = Created.AddDays(-1) };
            var employees = new[] { Man("1", 11), Man("2", 12), Man("3", 13), Man("4", 14) };

            var result = VacancyMatcher.Compute(new[] { newer, older, closed }, employees);

            Assert.Equal(new[] { "1" }, result["old"].Found.Select(p => p.EmployeeId));
            Assert.Equal(new[] { "2", "4" }, result["new"].Found.Select(p => p.EmployeeId));
            Assert.Empty(result["closed"].Found);
        }

        [Fact]
        public void ManualPeopleAndCouples()
        {
            var vacancy = new Vacancy
            {
                Id = "c", Couples = 1, Anyone = 1, CreatedAt = Created,
                ManualFound = new List<VacancyManualPerson>
                {
                    new() { Id = "m1", Name = "Olena", Gender = "female" },
                    new() { Id = "m2", EmployeeId = "9", Name = "old name" }
                }
            };
            var employees = new[] { Man("9", 1), Man("7", 20), Man("8", 21) };

            var progress = VacancyMatcher.Compute(new[] { vacancy }, employees)["c"];

            Assert.Equal(3, progress.FoundCount);
            Assert.Equal(1, progress.CouplesWomenFound);
            Assert.Equal(1, progress.CouplesMenFound);
            Assert.Equal("Man 9", progress.Found.Single(p => p.ManualId == "m2").Name);
            Assert.Equal(1, progress.AnyoneFound);
            Assert.Equal(3, vacancy.TotalNeeded); // one couple = 2 people + 1 anyone
        }

        [Fact]
        public void Service_SavesEachPositionAsOwnFile_DeleteMovesToDeleted()
        {
            var root = Path.Combine(Path.GetTempPath(), "vac-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new VacancyService(() => root);
                var a = new Vacancy { FirmName = "DCK", Men = 2 };
                var b = new Vacancy { FirmName = "AGRO", Women = 1 };
                service.Save(a);
                service.Save(b);
                service.SaveFirmNote("DCK s.r.o. / Praha", "contact: Jan");
                service.SavePageSettings(new VacancyPageSettings { ContactPhone = "+420 1" });

                Assert.Equal(2, service.GetAll().Count);
                Assert.Equal("contact: Jan", service.GetFirmNote("DCK s.r.o. / Praha"));
                Assert.Equal("+420 1", service.GetPageSettings().ContactPhone);

                service.Delete(a.Id);
                Assert.Equal(new[] { b.Id }, service.GetAll().Select(v => v.Id));
                Assert.Single(Directory.GetFiles(Path.Combine(service.Folder, "_deleted")));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Pdf_PosterAndList_AreCreated()
        {
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
            var folder = Path.Combine(Path.GetTempPath(), "vac-pdf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var item = new VacancyPdfItem
                {
                    Position = "Склад", City = "Březnice", Pay = "145 Kč/год", NeededFrom = "01.12.2026",
                    Description = "Комплектація", Conditions = new[] { "житло", "транспорт" }, Men = 4, Women = 2, Couples = 1
                };
                var contact = new VacancyPageSettings { ContactPhone = "+420 777 000 000", AgencyName = "Agency" };
                var poster = Path.Combine(folder, "poster.pdf");
                var list = Path.Combine(folder, "list.pdf");

                VacancyPdfExportService.GeneratePoster(poster, item, contact, new VacancyPdfLabels());
                VacancyPdfExportService.GenerateList(list, new[] { item, item }, contact, new VacancyPdfLabels(), "листопад 2026");

                Assert.True(new FileInfo(poster).Length > 1000);
                Assert.True(new FileInfo(list).Length > 1000);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }
        [Fact]
        public void Editor_OffersFirmPositions_AndFillsEmptyPay()
        {
            var positions = new Dictionary<string, IReadOnlyList<Win11DesktopApp.ViewModels.VacancyEditorViewModel.FirmPosition>>
            {
                ["DCK"] = new[] { new Win11DesktopApp.ViewModels.VacancyEditorViewModel.FirmPosition("Skladník", 145m) },
                ["AGRO"] = new[]
                {
                    new Win11DesktopApp.ViewModels.VacancyEditorViewModel.FirmPosition("Pole", 0m),
                    new Win11DesktopApp.ViewModels.VacancyEditorViewModel.FirmPosition("Balení", 130m)
                }
            };
            var editor = new Win11DesktopApp.ViewModels.VacancyEditorViewModel(null, new[] { "AGRO", "DCK" }, positions);

            editor.FirmName = "AGRO";
            Assert.Equal(new[] { "Pole", "Balení" }, editor.PositionChoices);
            Assert.Equal(string.Empty, editor.Position ?? string.Empty);

            editor.FirmName = "DCK";
            Assert.Equal("Skladník", editor.Position); // the only position is picked by itself
            Assert.Contains("145", editor.Pay);
        }
        [Fact]
        public void AiRequest_HasNoFirmNameOrNotes()
        {
            var vacancy = new Vacancy
            {
                FirmName = "LESS & TIMBER, a.s.", Notes = "secret: pays late", Position = "Montáž", City = "Sušice",
                Men = 3, Pay = "200 Kč/год", Conditions = "житло безкоштовне", NeededFrom = "2026-12-01"
            };

            var request = VacancyAiWriter.BuildRequest(vacancy, "робота на монтажі", "+420 777", "Viber");

            Assert.DoesNotContain("TIMBER", request);
            Assert.DoesNotContain("secret", request);
            Assert.Contains("3 men", request);
            Assert.Contains("01.12.2026", request);
            Assert.Contains("робота на монтажі", request);
            Assert.Contains("+420 777 (Viber)", request);
        }

        [Fact]
        public void PdfAbout_DescriptionFirstThenConditions()
        {
            Assert.Equal("Пилорама.", VacancyPdfExportService.AboutText(new VacancyPdfItem { Description = " Пилорама. ", Conditions = new[] { "житло" } }));
            Assert.Equal("житло · 3 зміни", VacancyPdfExportService.AboutText(new VacancyPdfItem { Conditions = new[] { "житло", " ", "3 зміни" } }));
        }

        [Theory]
        [InlineData("{\"description\":\"Монтаж.\",\"ad\":\"🔨 Шукаємо\\n✔ житло\"}", "Монтаж.", "🔨 Шукаємо\n✔ житло")]
        [InlineData("```json\n{\"description\":\"A\",\"ad\":\"B\"}\n```", "A", "B")]
        [InlineData("Just a plain post", "", "Just a plain post")]
        public void AiAnswer_IsParsed(string answer, string description, string ad)
        {
            var result = VacancyAiWriter.ParseAnswer(answer);
            Assert.Equal(description, result.Description);
            Assert.Equal(ad, result.Ad);
        }

        [Fact]
        public void AiRequest_HasHousingAndLanguage_AndSkipsEmptyFields()
        {
            var vacancy = new Vacancy { Position = "Třídič odpadů", Pay = "165 Kč/год", Housing = VacancyHousing.Paid, HousingPrice = "3000 Kč" };

            var request = VacancyAiWriter.BuildRequest(vacancy, "", "", "", "Ukrainian");

            Assert.Contains("Output language: Ukrainian", request);
            Assert.Contains("Housing: provided, the worker pays 3000 Kč", request);
            Assert.DoesNotContain("People needed", request);
            Assert.DoesNotContain("City", request);
            Assert.Contains("Housing: free of charge", VacancyAiWriter.BuildRequest(new Vacancy { Housing = VacancyHousing.Free }, "", "", "", "Czech"));
            Assert.DoesNotContain("Housing", VacancyAiWriter.BuildRequest(new Vacancy(), "", "", "", "Czech"));
        }

        [Fact]
        public void AdLanguage_IsChosenPerPosition_AndRepeatedWithCzechRules()
        {
            var request = VacancyAiWriter.BuildRequest(new Vacancy { Position = "Obsluha", Pay = "200 Kč/h", AdLanguage = "cs" }, "шукаємо людей", "", "");
            Assert.Contains("Output language: Czech", request);
            Assert.Contains("ONLY in Czech", request);
            Assert.Contains("Kč/hod", VacancyAiWriter.SystemPrompt);
            Assert.Contains("never convert", VacancyAiWriter.SystemPrompt);
            Assert.Contains("never translated", VacancyAiWriter.SystemPrompt);

            Assert.Equal("ru", VacancyAdLanguage.Resolve("ru", new System.Globalization.CultureInfo("uk-UA")));
            Assert.Equal("uk", VacancyAdLanguage.Resolve("", new System.Globalization.CultureInfo("uk-UA")));
            Assert.Equal("uk", VacancyAdLanguage.Resolve("pl", new System.Globalization.CultureInfo("de-DE")));
        }

        [Fact]
        public void WrongLanguage_IsNoticed()
        {
            Assert.True(VacancyAiWriter.IsWrongLanguage(new VacancyAiResult("Работа на складе, нужны рабочие.", "Зарплата 200 Kč/час, общежитие есть", ""), "uk"));
            Assert.False(VacancyAiWriter.IsWrongLanguage(new VacancyAiResult("Робота на складі в Jihlava.", "✔ 200 Kč/год", ""), "uk"));
            Assert.True(VacancyAiWriter.IsWrongLanguage(new VacancyAiResult("Робота на складі, потрібні працівники. Житло є.", "", ""), "ru"));
            Assert.True(VacancyAiWriter.IsWrongLanguage(new VacancyAiResult("Робота на складі, потрібні працівники.", "", ""), "cs"));
            Assert.False(VacancyAiWriter.IsWrongLanguage(new VacancyAiResult("Práce ve skladu v Jihlavě.", "✔ 200 Kč/hod", ""), "cs"));
        }

        [Fact]
        public void Editor_KeepsTheAdLanguage()
        {
            var editor = new Win11DesktopApp.ViewModels.VacancyEditorViewModel(new Vacancy { FirmName = "AGRO", Men = 1, AdLanguage = "ru" }, new[] { "AGRO" });
            Assert.Equal("ru", editor.AdLanguage);
            Assert.Equal(4, editor.AdLanguages.Count);
            editor.AdLanguage = "cs";
            var saved = new Vacancy();
            Assert.True(editor.TryApply(saved));
            Assert.Equal("cs", saved.AdLanguage);
        }

        [Theory]
        [InlineData("uk-UA", "Ukrainian")]
        [InlineData("ru-RU", "Russian")]
        [InlineData("cs-CZ", "Czech")]
        [InlineData("en-US", "English")]
        public void AiLanguage_FollowsInterface(string culture, string expected)
            => Assert.Equal(expected, VacancyAiWriter.LanguageName(new System.Globalization.CultureInfo(culture)));

        [Theory]
        [InlineData("{\"conditions\":\"Житло 3000 Kč/міс\\n- До роботи 10 хвилин\",\"description\":\"A\",\"ad\":\"B\"}", "Житло 3000 Kč/міс\nДо роботи 10 хвилин")]
        [InlineData("{\"conditions\":[\"✔ 2 зміни\",\" \",\"6 днів\"],\"ad\":\"B\"}", "2 зміни\n6 днів")]
        [InlineData("{\"description\":\"A\",\"ad\":\"B\"}", "")]
        public void AiAnswer_ReadsTidiedConditions(string answer, string conditions)
            => Assert.Equal(conditions, VacancyAiWriter.ParseAnswer(answer).Conditions);

        [Fact]
        public void Editor_KeepsHousing_AndDropsPriceWhenNotPaid()
        {
            var editor = new Win11DesktopApp.ViewModels.VacancyEditorViewModel(null, new[] { "AGRO" })
            {
                FirmName = "AGRO", Men = "2", Housing = VacancyHousing.Paid, HousingPrice = " 3000 Kč "
            };
            var target = new Vacancy();
            Assert.True(editor.TryApply(target));
            Assert.Equal(VacancyHousing.Paid, target.Housing);
            Assert.Equal("3000 Kč", target.HousingPrice);

            editor.Housing = VacancyHousing.Free;
            Assert.True(editor.TryApply(target));
            Assert.Equal(VacancyHousing.Free, target.Housing);
            Assert.Equal(string.Empty, target.HousingPrice);
        }

        [Fact]
        public void Editor_NotesAreFolded_UnlessSomethingIsWritten()
        {
            Assert.False(new Win11DesktopApp.ViewModels.VacancyEditorViewModel(new Vacancy { FirmName = "AGRO" }, new[] { "AGRO" }).AreNotesOpen);
            Assert.True(new Win11DesktopApp.ViewModels.VacancyEditorViewModel(new Vacancy { FirmName = "AGRO", Notes = "дзвонити" }, new[] { "AGRO" }).AreNotesOpen);
            Assert.True(new Win11DesktopApp.ViewModels.VacancyEditorViewModel(new Vacancy { FirmName = "AGRO" }, new[] { "AGRO" }, firmNoteReader: _ => "платить пізно").AreNotesOpen);
        }

        [Fact]
        public void BackgroundPrompt_AsksForNoText_AndHasNoFirmOrNotes()
        {
            var prompt = VacancyAiWriter.BuildBackgroundPrompt(new Vacancy { FirmName = "SECRET FIRM", Notes = "pays late", Position = "Obsluha VZV", Pay = "200 Kč" });
            Assert.Contains("Obsluha VZV", prompt);
            Assert.Contains("NO text", prompt);
            Assert.DoesNotContain("SECRET", prompt);
            Assert.DoesNotContain("pays late", prompt);
            Assert.DoesNotContain("200 Kč", prompt);
        }

        [Fact]
        public void BackgroundPrompt_AlwaysHasPeople_AndTheChosenLook()
        {
            var design = new AdPictureDesign(AdPictureLayout.Side, AdPictureDesign.Palettes[3], AdPictureDesign.Styles[2], AdPictureDesign.Lights[1], "");
            var prompt = VacancyAiWriter.BuildBackgroundPrompt(new Vacancy { Position = "Balení" }, design);
            Assert.Contains("people", prompt);
            Assert.Contains("smiling", prompt);
            Assert.Contains(AdPictureDesign.Palettes[3].Words, prompt);
            Assert.Contains(AdPictureDesign.Styles[2].Prompt, prompt);
            Assert.Contains("left 45%", prompt);
            Assert.Contains("NO text", prompt);
        }

        [Fact]
        public void PictureDesign_ChangesEveryTime_AndKnowsUrgent()
        {
            var rng = new Random(1);
            var previous = AdPictureDesign.Random(rng, "");
            for (var i = 0; i < 20; i++)
            {
                var next = AdPictureDesign.Random(rng, "", previous);
                Assert.NotEqual(previous.Layout, next.Layout);
                Assert.NotEqual(previous.Palette.Name, next.Palette.Name);
                previous = next;
            }
            var today = new DateTime(2026, 12, 9);
            Assert.True(AdPictureDesign.IsUrgent("2026-12-15", today));
            Assert.True(AdPictureDesign.IsUrgent("2026-12-01", today));
            Assert.False(AdPictureDesign.IsUrgent("2027-01-10", today));
            Assert.False(AdPictureDesign.IsUrgent("", today));
            Assert.Equal("URGENTNĚ", AdPictureDesign.UrgentWord("cs"));
        }

        [Fact]
        public void PictureComposer_SplitsPay_AndDrawsEveryLayout()
        {
            var (pay, points) = AdPictureComposer.SplitPay(new[] { "Житло безкоштовне", "200 Kč/год", "2 зміни" });
            Assert.Equal("200 Kč/год", pay);
            Assert.Equal(new[] { "Житло безкоштовне", "2 зміни" }, points);

            var background = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
            var text = VacancyAiWriter.ParseAdForPicture("Склад, Jihlava\n✔ 200 Kč/год\n✔ Житло\n📞 +420 777 123 456");
            foreach (var layout in Enum.GetValues<AdPictureLayout>())
            {
                var png = AdPictureComposer.Compose(background, text, new AdPictureDesign(layout, AdPictureDesign.Palettes[0], AdPictureDesign.Styles[0], "", "ТЕРМІНОВО"));
                Assert.Equal(1080, AgencyStampService.PngSize(png).Width);
            }
        }

        [Fact]
        public void Contact_HasUpToThreePhones_AllOnThePicture()
        {
            var contact = new VacancyPageSettings { ContactPhone = " +420 608 820 740 ", ContactPhone2 = "", ContactPhone3 = "+420 777 123 456", ContactNote = "Viber" };
            Assert.Equal(new[] { "+420 608 820 740", "+420 777 123 456" }, contact.Phones());
            Assert.Equal("+420 608 820 740 (Viber)\n+420 777 123 456", contact.PicturePhones());
            Assert.Empty(new VacancyPageSettings().Phones());
            Assert.Equal(string.Empty, new VacancyPageSettings().PicturePhones());
        }

        [Fact]
        public void ListCard_TakesShiftsFromConditions_AndShortensTheDescription()
        {
            var item = new VacancyPdfItem
            {
                Housing = "Житло: 3000 Kč",
                Conditions = new[] { "Житло: 3000 Kč", "2 зміни по 12 годин.", "6 днів на тиждень", "До роботи 10 хвилин", "Robota: 3 směny" }
            };
            Assert.Equal("2 зміни по 12 годин, 6 днів на тиждень, Robota: 3 směny", VacancyPdfExportService.ShiftText(item));
            Assert.Equal(string.Empty, VacancyPdfExportService.ShiftText(new VacancyPdfItem { Conditions = new[] { "Житло безкоштовне" } }));

            Assert.Equal("Коротко.", VacancyPdfExportService.ShortText(" Коротко. ", 170));
            var longText = "Перше речення про роботу на складі. " + new string('а', 200);
            Assert.Equal("Перше речення про роботу на складі.", VacancyPdfExportService.ShortText(longText, 170));
        }

        [Fact]
        public void AdPictureText_TakesOnlyTheAdvert()
        {
            var ad = "🏭 Робота на складі, Jihlava\n✔ 200 Kč/год\n✔ Житло безкоштовне\n✔ 2 зміни\n✔ З 01.12\n✔ Чоловіки\nДовге речення про роботу, яке не потрапляє на картинку бо це не пункт.\n📞 +420 777 123 456 (Viber)";
            var text = VacancyAiWriter.ParseAdForPicture(ad);
            Assert.Equal("Робота на складі, Jihlava", text.Headline);
            Assert.Equal(new[] { "200 Kč/год", "Житло безкоштовне", "2 зміни", "З 01.12" }, text.Lines);
            Assert.Equal("+420 777 123 456 (Viber)", text.Phone);

            var plain = VacancyAiWriter.ParseAdForPicture("Шукаємо 3 будь-хто на Монтаж\n💰 180 Kč/h\n📅 з 01.12.2026\n📞 +420 777");
            Assert.Equal(new[] { "180 Kč/h", "з 01.12.2026" }, plain.Lines);
            Assert.Equal("+420 777", plain.Phone);
        }

        [Fact]
        public void ImageModel_IsAGeminiDrawingModel_FlashFirst()
        {
            var json = "{\"models\":[" +
                "{\"name\":\"models/gemini-2.5-flash\",\"supportedGenerationMethods\":[\"generateContent\"]}," +
                "{\"name\":\"models/imagen-4.0-generate-001\",\"supportedGenerationMethods\":[\"predict\"]}," +
                "{\"name\":\"models/gemini-3-pro-image-preview\",\"supportedGenerationMethods\":[\"generateContent\"]}," +
                "{\"name\":\"models/gemini-2.5-flash-image\",\"supportedGenerationMethods\":[\"generateContent\",\"countTokens\"]}]}";
            Assert.Equal("gemini-2.5-flash-image", GeminiApiService.PickImageModel(json));
            Assert.Null(GeminiApiService.PickImageModel("{\"models\":[{\"name\":\"models/gemini-2.5-flash\",\"supportedGenerationMethods\":[\"generateContent\"]}]}"));
            Assert.Null(GeminiApiService.PickImageModel("not json"));
        }

        [Fact]
        public void ImageAnswer_IsRead()
        {
            var json = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Here\"},{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"AQID\"}}]}}]}";
            Assert.Equal(new byte[] { 1, 2, 3 }, GeminiApiService.ExtractImage(json));
            Assert.Null(GeminiApiService.ExtractImage("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"no picture\"}]}}]}"));
        }

        [Fact]
        public void Image_IsSavedAndDeletedWithThePosition()
        {
            var root = Path.Combine(Path.GetTempPath(), "vac-img-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new VacancyService(() => root);
                var vacancy = new Vacancy { FirmName = "AGRO", Men = 1 };
                service.Save(vacancy);
                service.SaveImage(vacancy.Id, new byte[] { 1, 2 });
                Assert.True(File.Exists(service.ImagePath(vacancy.Id)));

                service.SaveImage(vacancy.Id, new byte[] { 3 });
                Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(service.ImagePath(vacancy.Id)));

                service.Delete(vacancy.Id);
                Assert.False(File.Exists(service.ImagePath(vacancy.Id)));
                Assert.Single(Directory.GetFiles(Path.Combine(root, "Vacancies", "_deleted"), "*.png"));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }
}
