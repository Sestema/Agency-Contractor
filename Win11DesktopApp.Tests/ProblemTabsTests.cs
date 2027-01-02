using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class ProblemTabsTests
    {
        private static DocumentExpiryInfo Doc(string name, int days, bool signed = false) => new()
        {
            DocumentTypeDisplay = name, DaysRemaining = days, IsSigned = signed, Severity = days < 0 ? "Expired" : days < 7 ? "Critical" : "Warning"
        };

        private static EmployeeProblemGroup Person(string name, string firm, params DocumentExpiryInfo[] docs) => new()
        {
            EmployeeName = name, EmployeeFolder = name, FirmName = firm, Issues = new ObservableCollection<DocumentExpiryInfo>(docs.OrderBy(d => d.DaysRemaining))
        };

        private static readonly EmployeeProblemGroup[] People =
        [
            Person("Anna", "A", Doc("Contract", -50, true), Doc("Visa", 20)),
            Person("Borys", "B", Doc("Passport", -10), Doc("Insurance", 3)),
            Person("Cyril", "A", Doc("Check-up", 12, true)),
        ];

        [Theory]
        [InlineData("All", "", "")]
        [InlineData("Expired", "", "")]
        [InlineData("Warning", "", "")]
        [InlineData("Ignored", "", "")]
        [InlineData("All", "A", "")]
        [InlineData("All", "", "anna")]
        [InlineData("Expired", "B", "borys")]
        public void TheTwoTabsTogetherHoldEverything(string filter, string firm, string search)
        {
            var all = ProblemsViewModel.FilterGroups(People, null, filter, firm, search).SelectMany(p => p.Issues).ToList();
            var main = ProblemsViewModel.FilterGroups(People, false, filter, firm, search).SelectMany(p => p.Issues).ToList();
            var signed = ProblemsViewModel.FilterGroups(People, true, filter, firm, search).SelectMany(p => p.Issues).ToList();

            Assert.NotEmpty(all);
            Assert.All(main, d => Assert.False(d.IsSigned));
            Assert.All(signed, d => Assert.True(d.IsSigned));
            Assert.Equal(all.Count, main.Count + signed.Count);
            Assert.Equal(all.ToHashSet(), main.Concat(signed).ToHashSet());
        }

        [Fact]
        public void TheMostUrgentOfTheTabStandsFirst()
        {
            // Anna's contract is the oldest of all, but it does not belong to the first tab.
            Assert.Equal(["Borys", "Anna"], ProblemsViewModel.FilterGroups(People, false, "All", "", "").Select(p => p.Source.EmployeeName));
            Assert.Equal(["Anna", "Cyril"], ProblemsViewModel.FilterGroups(People, true, "All", "", "").Select(p => p.Source.EmployeeName));
        }

        [Theory]
        [InlineData("Паспорт", false, "p.jpg")]
        [InlineData("Віза", false, "v.jpg")]
        [InlineData("Віза", true, "p2.jpg")]
        [InlineData("Страховка", false, "i.pdf")]
        [InlineData("Дозвіл на роботу", false, "w.pdf")]
        public void AMainDocumentOpensItsOwnFile(string type, bool page2, string file)
        {
            var data = new EmployeeData { Files = new EmployeeFiles { Passport = "p.jpg", PassportPage2 = "p2.jpg", Visa = "v.jpg", Insurance = "i.pdf", WorkPermit = "w.pdf" } };
            var info = new DocumentExpiryInfo { EmployeeFolder = "X", DocumentType = type, IsPassportPage2 = page2 };
            Assert.Equal(Path.Combine("X", file), ProblemsViewModel.FileOf(info, data));
            Assert.Equal("", ProblemsViewModel.FileOf(info, new EmployeeData()));
            Assert.Equal("", ProblemsViewModel.FileOf(info, null));
        }

        [Fact]
        public void ASignedDocumentOpensByItsNumber_AlsoWhenTheNameIsThatOfAMainOne()
        {
            var old = new CustomSignedDocument { Name = "Віза", ExpiryDate = "01.01.2027", FileName = "old.pdf" };
            var other = new CustomSignedDocument { Name = "Віза", ExpiryDate = "01.01.2027", FileName = "other.pdf" };
            var data = new EmployeeData { CustomDocuments = [old, other], Files = new EmployeeFiles { Visa = "v.jpg" } };
            var info = new DocumentExpiryInfo { EmployeeFolder = "X", DocumentType = "Віза", ExpiryDateStr = "01.01.2027", IsSigned = true, CustomDocumentId = other.Id };
            Assert.Equal(Path.Combine("X", "CustomDocs", "other.pdf"), ProblemsViewModel.FileOf(info, data));
            other.FileName = "";
            Assert.Equal("", ProblemsViewModel.FileOf(info, data));
        }

        [Fact]
        public void APersonIsCountedByTheirOwnDocuments()
        {
            Assert.Equal((1, 1), (People[0].ExpiredCount, People[0].WarningCount));
            Assert.Equal((2, 0), (People[1].ExpiredCount, People[1].WarningCount));
        }
    }
}
