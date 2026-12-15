using System;
using System.Linq;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class GlobalSearchTests
    {
        private sealed class FakePage
        {
            public bool IsCompanySortMenuOpen { get; set; }
            public bool IsDrawerOpen { get; set; }
            public bool IsLoading { get; set; }
            public bool IsEmployeeDetailsOpen { get; set; }
        }

        [Fact]
        public void FindVacancies_ByJobTownOrFirm_OpenFirst()
        {
            var now = new DateTime(2026, 12, 15);
            var all = new[]
            {
                new Vacancy { Id = "closed", Position = "Sklad", City = "Jihlava", FirmName = "A", Status = VacancyStatus.Closed, CreatedAt = now },
                new Vacancy { Id = "old", Position = "Пакування", City = "Jihlava", FirmName = "B", CreatedAt = now.AddDays(-5) },
                new Vacancy { Id = "new", Position = "Зварник", City = "Brno", FirmName = "Jihlava Steel", CreatedAt = now },
                new Vacancy { Id = "other", Position = "Водій", City = "Praha", FirmName = "C", CreatedAt = now }
            };

            Assert.Equal(new[] { "new", "old", "closed" }, GlobalSearchHelper.FindVacancies(all, " jihlava ", 8).Select(v => v.Id));
            Assert.Equal("old", Assert.Single(GlobalSearchHelper.FindVacancies(all, "пакув", 8)).Id);
            Assert.Equal(2, GlobalSearchHelper.FindVacancies(all, "jihlava", 2).Count);
            Assert.Empty(GlobalSearchHelper.FindVacancies(all, "  ", 8));
        }

        [Fact]
        public void CtrlK_DoesNotLeaveAnOpenWindowOrAnUnknownPage()
        {
            Assert.False(GlobalSearchHelper.HasOpenWindow(new FakePage { IsCompanySortMenuOpen = true, IsDrawerOpen = true, IsLoading = true }));
            Assert.True(GlobalSearchHelper.HasOpenWindow(new FakePage { IsEmployeeDetailsOpen = true }));
            Assert.False(GlobalSearchHelper.CanLeave(new FakePage()));
            Assert.False(GlobalSearchHelper.CanLeave(null));
        }
    }
}
