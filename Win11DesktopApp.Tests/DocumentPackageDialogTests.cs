using System.Linq;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Tests
{
    public class DocumentPackageDialogTests
    {
        private static DocumentPackageStatRow Row(string name, bool complete, string id = "", string folder = "") =>
            new() { DisplayName = name, IsComplete = complete, UniqueId = id, EmployeeFolder = folder };

        [Theory]
        [InlineData(true, true, true, true, "DetPackageStatusAllDone")]
        [InlineData(true, true, true, false, "DetPackageStatusNoScan")]
        [InlineData(true, true, false, true, "DetPackageStatusNoOriginal")]
        [InlineData(true, true, false, false, "DetPackageStatusMissing")]
        [InlineData(true, false, true, false, "DetPackageStatusPresent")]
        [InlineData(true, false, false, true, "DetPackageStatusMissing")]
        [InlineData(false, true, false, true, "DetPackageStatusScanned")]
        [InlineData(false, true, true, false, "DetPackageStatusNoScan")]
        public void StateOfADocument_CountsOnlyWhatTheFirmAsksFor(bool needsOriginal, bool needsScan, bool original, bool scan, string key) =>
            Assert.Equal(key, DocumentPackageDocStatusItem.StateKey(needsOriginal, needsScan, original, scan));

        [Fact]
        public void PeopleWhoMissSomething_ComeFirst_ThenByName()
        {
            var rows = DocumentPackageStatRow.InOrder(new[] { Row("Anna", true), Row("Petr", false), Row("Boris", false), Row("Zora", true) });

            Assert.Equal(new[] { "Boris", "Petr", "Anna", "Zora" }, rows.Select(r => r.DisplayName));
        }

        [Fact]
        public void ChosenPerson_StaysChosen_WhenTheListIsReadAgain()
        {
            var rows = new[] { Row("Anna", false, "1", "a"), Row("Petr", true, "2", "p"), Row("Old", true, "", "o") };

            Assert.Same(rows[1], DocumentPackageStatRow.Same(rows, Row("Petr", false, "2", "moved")));
            Assert.Same(rows[2], DocumentPackageStatRow.Same(rows, Row("Old", false, "", "O")));
            Assert.Same(rows[0], DocumentPackageStatRow.Same(rows, Row("Gone", false, "9", "x")));
            Assert.Same(rows[0], DocumentPackageStatRow.Same(rows, null));
            Assert.Null(DocumentPackageStatRow.Same(System.Array.Empty<DocumentPackageStatRow>(), rows[0]));
        }
    }
}
