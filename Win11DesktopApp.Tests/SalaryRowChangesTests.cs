using System.Collections.Generic;
using System.Linq;
using Win11DesktopApp.Models;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class SalaryRowChangesTests
    {
        private static SalaryEntry Row(string id, decimal hours = 100, decimal advance = 0, string savedAt = "1", string firm = "A")
        {
            var entry = new SalaryEntry
            {
                EmployeeId = id, FullName = "Person " + id, FirmName = firm, HoursWorked = hours, HourlyRate = 200,
                Advance = advance, UpdatedAt = savedAt
            };
            entry.RecalcNet();
            return entry;
        }

        private static string Key(SalaryEntry entry) => entry.EmployeeId + "|" + entry.FirmName;

        private static SalaryRowChanges Compare(IReadOnlyList<SalaryEntry> shown, IReadOnlyList<SalaryEntry> fresh)
            => SalaryRowChanges.Compare(shown, fresh, Key)!;

        [Fact]
        public void NothingDiffers_NothingChanges()
            => Assert.True(Compare(new[] { Row("1"), Row("2") }, new[] { Row("1"), Row("2") }).IsEmpty);

        [Fact]
        public void OnlyTheRowThatDiffersIsChanged()
        {
            var shown = new[] { Row("1"), Row("2"), Row("3") };
            var changes = Compare(shown, new[] { Row("1"), Row("2", hours: 120, savedAt: "2"), Row("3") });
            Assert.Same(shown[1], Assert.Single(changes.Changed).Shown);
            Assert.Empty(changes.Added);
            Assert.Empty(changes.Removed);
        }

        [Fact]
        public void AdvanceFromPhone_ChangesTheRowEvenWithTheSameMark()
        {
            var changes = Compare(new[] { Row("1") }, new[] { Row("1", advance: 5000) });
            var (shown, fresh) = Assert.Single(changes.Changed);
            Assert.False(SalaryRowChanges.LooksSame(shown, fresh));
            Assert.Equal(15000, fresh.NetSalary);
        }

        [Fact]
        public void SavedAgainWithTheSameValues_TakesTheMarkButHasNothingToShow()
        {
            var (shown, fresh) = Assert.Single(Compare(new[] { Row("1") }, new[] { Row("1", savedAt: "2") }).Changed);
            Assert.True(SalaryRowChanges.LooksSame(shown, fresh));
        }

        [Fact]
        public void NewAndRemovedPeople_AreSingleRows()
        {
            var changes = Compare(new[] { Row("1"), Row("2") }, new[] { Row("0"), Row("1"), Row("3") });
            Assert.Equal(new[] { ("0", (string?)null), ("3", "1|A") }, changes.Added.Select(added => (added.Fresh.EmployeeId, added.AfterKey)));
            Assert.Equal("2", Assert.Single(changes.Removed).EmployeeId);
            Assert.Empty(changes.Changed);
        }

        [Fact]
        public void SamePersonInTwoFirms_AreTwoRows()
        {
            var changes = Compare(new[] { Row("1"), Row("1", firm: "B") }, new[] { Row("1"), Row("1", hours: 5, firm: "B") });
            Assert.Equal("B", Assert.Single(changes.Changed).Shown.FirmName);
        }

        [Fact]
        public void OneKeyForTwoRows_IsNotGuessed()
            => Assert.Null(SalaryRowChanges.Compare(new[] { Row("1"), Row("1") }, new[] { Row("1") }, Key));

        [Fact]
        public void CustomValues_ZeroIsTheSameAsMissing()
        {
            var a = Row("1");
            var b = Row("1");
            b.CustomValues["x"] = 0;
            Assert.True(SalaryRowChanges.IsSame(a, b));
            b.CustomValues["x"] = 10;
            Assert.False(SalaryRowChanges.IsSame(a, b));
        }

        [Fact]
        public void ColumnsChanged_WhenRenamedOrReordered()
        {
            var one = new CustomSalaryField { Id = "1", Name = "Housing" };
            var two = new CustomSalaryField { Id = "2", Name = "Fine" };
            Assert.True(SalaryRowChanges.SameColumns(new[] { one, two }, new[] { new CustomSalaryField { Id = "1", Name = "Housing" }, two }));
            Assert.False(SalaryRowChanges.SameColumns(new[] { one, two }, new[] { two, one }));
            Assert.False(SalaryRowChanges.SameColumns(new[] { one }, new[] { new CustomSalaryField { Id = "1", Name = "Home" } }));
        }

        [Fact]
        public void Expenses_OnlyTheChangedOnesArePointedAt()
        {
            FirmExpense Expense(string id, decimal amount) => new() { Id = id, Name = "Rent", FirmName = "A", Amount = amount };
            var shown = new[] { Expense("1", 10), Expense("2", 20) };
            Assert.Null(SalaryRowChanges.CompareExpenses(shown, new[] { Expense("1", 10.00m), Expense("2", 20) }));
            Assert.Equal(new[] { "2" }, SalaryRowChanges.CompareExpenses(shown, new[] { Expense("1", 10), Expense("2", 25) })!);
            Assert.Empty(SalaryRowChanges.CompareExpenses(shown, new[] { Expense("1", 10) })!);
        }
    }
}
