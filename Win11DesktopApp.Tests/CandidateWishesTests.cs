using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Data;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class CandidateWishesTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "candidate-wishes-" + Guid.NewGuid().ToString("N"));
        private readonly CandidateService _service;
        private static readonly Dictionary<string, IReadOnlyList<string>> Firms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Beta a.s."] = ["Řidič"], ["Alfa s.r.o."] = ["Svářeč", "Balič"], ["Gama"] = [],
        };

        public CandidateWishesTests()
        {
            Directory.CreateDirectory(Path.Combine(_root, "data"));
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = Path.Combine(_root, "data");
            _service = new CandidateService(new FolderService(settings));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private string Picture(string content, string extension = ".jpg")
        {
            var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + extension);
            File.WriteAllText(path, content);
            return path;
        }

        private static CandidateData Person() => new() { FirstName = "Jan", LastName = "Novák" };

        private static string[] FilesIn(string folder) => Directory.GetFiles(folder).Select(file => Path.GetFileName(file)!)
            .Where(name => !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();

        [Fact]
        public void PapersStayInTheFolderOfTheCandidate()
        {
            var data = Person();
            data.DesiredFirm = "Alfa s.r.o.";
            data.AvailableFrom = "11.01.2027";
            var folder = _service.SaveNewCandidate(data, null, null, new Dictionary<string, string> { ["PassportPage2"] = Picture("side"), ["Visa"] = Picture("visa", ".PNG") });

            Assert.Equal(["passport_page2.jpg", "visa.png"], FilesIn(folder));
            var saved = _service.LoadData(folder)!;
            Assert.Equal(("Alfa s.r.o.", "11.01.2027", "passport_page2.jpg", "visa.png"), (saved.DesiredFirm, saved.AvailableFrom, saved.Files.PassportPage2, saved.Files.Visa));
            var row = Assert.Single(_service.GetAll());
            Assert.Equal(("Alfa s.r.o.", "11.01.2027"), (row.DesiredFirm, row.AvailableFrom));

            // The other side instead of this one, another visa of another type, and an insurance.
            Assert.True(_service.SaveData(folder, saved, new Dictionary<string, string> { ["PassportPage2"] = "", ["IdCardPage2"] = Picture("card"), ["Visa"] = Picture("new visa"), ["Insurance"] = Picture("insurance") }));
            Assert.Equal(["idcard_page2.jpg", "insurance.jpg", "visa.jpg"], FilesIn(folder));
            Assert.Equal("new visa", File.ReadAllText(Path.Combine(folder, "visa.jpg")));
            Assert.Equal("", _service.LoadData(folder)!.Files.PassportPage2);
        }

        [Fact]
        public void NothingIsLostWhenAPictureCannotBeCopied()
        {
            var folder = _service.SaveNewCandidate(Person(), null, null, new Dictionary<string, string> { ["Visa"] = Picture("visa") });
            var data = _service.LoadData(folder)!;

            Assert.False(_service.SaveData(folder, data, new Dictionary<string, string> { ["Visa"] = "", ["Insurance"] = Path.Combine(_root, "missing.jpg") }));

            Assert.Equal(("visa.jpg", ""), (data.Files.Visa, data.Files.Insurance));
            Assert.Equal(["visa.jpg"], FilesIn(folder));
            Assert.Equal("visa.jpg", _service.LoadData(folder)!.Files.Visa);
        }

        [Fact]
        public void WhatANewerVersionWroteIsKept()
        {
            var data = JsonSerializer.Deserialize<CandidateData>("""{"FirstName":"Jan","Later":{"a":1},"Files":{"Photo":"photo.jpg","Contract":"c.pdf"}}""")!;
            Assert.Equal(("", ""), (data.DesiredFirm, data.Files.Visa));

            var written = JsonSerializer.Serialize(data);

            Assert.Contains("\"Later\":{\"a\":1}", written);
            Assert.Contains("\"Contract\":\"c.pdf\"", written);
        }

        [Fact]
        public void ThePositionComesFromTheFirm()
        {
            var data = Person();
            var wishes = new CandidateWishes(data, Firms, ["Kuchař"]) { Position = "Vlastní práce" };
            Assert.Equal(["Alfa s.r.o.", "Beta a.s.", "Gama"], wishes.Firms.Skip(1));
            Assert.Equal(["Kuchař"], wishes.Positions);
            Assert.Equal(wishes.Firms[0], wishes.Firm);

            wishes.Firm = "Beta a.s.";
            Assert.Equal(("Beta a.s.", "Řidič"), (data.DesiredFirm, data.DesiredPosition)); // the only one
            wishes.Firm = "Alfa s.r.o.";
            Assert.Equal("", data.DesiredPosition); // that firm has no such one
            Assert.Equal(["Svářeč", "Balič"], wishes.Positions);
            wishes.Position = "Něco jiného";
            Assert.Equal("Něco jiného", data.DesiredPosition); // by hand
            wishes.Firm = "Gama";
            Assert.Equal("Něco jiného", data.DesiredPosition); // its card says nothing
            wishes.Firm = wishes.Firms[0];
            Assert.Equal(("", "Něco jiného"), (data.DesiredFirm, data.DesiredPosition));

            wishes.AvailableFrom = new DateTime(2027, 1, 11);
            Assert.Equal(("11.01.2027", true), (data.AvailableFrom, wishes.HasDate));
            wishes.ClearDateCommand.Execute(null);
            Assert.Equal(("", false), (data.AvailableFrom, wishes.HasDate));
        }

        [Fact]
        public void AFirmThatIsHiddenNowIsNotLost()
        {
            var data = Person();
            data.DesiredFirm = "Old s.r.o.";
            data.DesiredPosition = "Svářeč";
            var wishes = new CandidateWishes(data, Firms, []);
            Assert.Equal(("Old s.r.o.", "Svářeč"), (wishes.Firm, wishes.Position));
            Assert.Contains("Old s.r.o.", wishes.Firms);
        }

        [Fact]
        public void TheLineInTheList()
        {
            var today = new DateTime(2027, 1, 11, 15, 0, 0);
            Assert.Equal("", CandidateWishes.Summary("", "", today));
            Assert.Equal("Alfa", CandidateWishes.Summary(" Alfa ", "31.02.2027", today));
            Assert.StartsWith("Alfa · ", CandidateWishes.Summary("Alfa", "12.01.2027", today));
            Assert.Equal(CandidateWishes.Summary("", "01.01.2020", today), CandidateWishes.Summary("", "11.01.2027", today));
            Assert.NotEqual(CandidateWishes.Summary("", "12.01.2027", today), CandidateWishes.Summary("", "11.01.2027", today));
        }

        [Fact]
        public void ASecondSideIsOnlyOne()
        {
            var folder = _service.SaveNewCandidate(Person(), null, null, new Dictionary<string, string> { ["PassportPage2"] = Picture("side"), ["Visa"] = Picture("visa") });
            var data = _service.LoadData(folder)!;
            string? picked = null, edited = null;
            var papers = new CandidatePapers(data.Files, folder, _ => picked, _ => edited);
            string[] Shown() => papers.Items.Select(paper => paper.Kind).ToArray();
            string[] Left() => papers.Choices.Select(choice => choice.Kind).ToArray();

            Assert.Equal(["PassportPage2", "Visa"], Shown());
            Assert.Equal(["Insurance"], Left());
            Assert.Empty(papers.Changes());

            papers.AddCommand.Execute("IdCardPage2"); // not offered
            papers.AddCommand.Execute("Insurance"); // nothing was chosen
            papers.EditCommand.Execute(papers.Items[1]); // closed without a change
            Assert.Empty(papers.Changes());

            papers.RemoveCommand.Execute(papers.Items[0]);
            Assert.Equal(["PassportPage2", "IdCardPage2", "Insurance"], Left());
            picked = Picture("card");
            edited = Picture("cut card");
            papers.AddCommand.Execute("IdCardPage2");
            Assert.Equal(["IdCardPage2", "Visa"], Shown());
            Assert.Equal(["Insurance"], Left());
            Assert.Equal(new Dictionary<string, string> { ["PassportPage2"] = "", ["IdCardPage2"] = edited }, papers.Changes());

            Assert.Equal(["passport_page2.jpg", "visa.jpg"], FilesIn(folder)); // only with the button of the window
            Assert.True(_service.SaveData(folder, data, papers.Changes()));
            Assert.Equal(["idcard_page2.jpg", "visa.jpg"], FilesIn(folder));
            Assert.Equal("cut card", File.ReadAllText(Path.Combine(folder, "idcard_page2.jpg")));
        }

        [Fact]
        public void TheBoxOfThePositionsKeepsItsText()
        {
            Exception? problem = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var data = Person();
                    data.DesiredFirm = "Alfa s.r.o.";
                    data.DesiredPosition = "Balič";
                    var wishes = new CandidateWishes(data, Firms, ["Kuchař"]);
                    var box = new ComboBox { IsEditable = true, DataContext = wishes };
                    box.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(wishes.Positions)));
                    box.SetBinding(ComboBox.TextProperty, new Binding(nameof(wishes.Position)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
                    Assert.Equal("Balič", box.Text);
                    wishes.Firm = wishes.Firms[0];
                    Assert.Equal(("Balič", "Balič"), (data.DesiredPosition, box.Text));
                    wishes.Firm = "Beta a.s.";
                    Assert.Equal(("Řidič", "Řidič"), (data.DesiredPosition, box.Text));
                    wishes.Firm = "Alfa s.r.o.";
                    Assert.Equal(("", ""), (data.DesiredPosition, box.Text));
                    box.Text = "Svářeč";
                    Assert.Equal("Svářeč", data.DesiredPosition);
                }
                catch (Exception ex) { problem = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            Assert.Null(problem);
        }
    }
}
