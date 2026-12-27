using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Win11DesktopApp.Models;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Services
{
    /// <summary>Rules of the global search (Ctrl+K on any page).</summary>
    public static class GlobalSearchHelper
    {
        /// <summary>Pages that only show lists: leaving them loses nothing. Editors are not here on purpose.</summary>
        private static readonly HashSet<Type> SafePages = new()
        {
            typeof(MainViewModel), typeof(DashboardViewModel), typeof(ProblemsViewModel), typeof(ReportViewModel),
            typeof(ActivityLogViewModel), typeof(NewsViewModel), typeof(ArchiveViewModel), typeof(CandidatesViewModel),
            typeof(VacanciesViewModel), typeof(TemplatesViewModel), typeof(RecentlyDeletedViewModel), typeof(TasksViewModel)
        };

        // «Is…Open» flags of menus and side panels; the others are windows with possibly unsaved data.
        private static readonly string[] HarmlessFlags = { "Menu", "Panel", "Drawer", "Search", "Switcher", "Notification" };

        /// <summary>False in editors and while a window (employee card, position form…) is open on the page.</summary>
        public static bool CanLeave(object? page)
            => page != null && SafePages.Contains(page.GetType()) && !HasOpenWindow(page);

        internal static bool HasOpenWindow(object page)
            => page.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType == typeof(bool) && p.CanRead && p.GetIndexParameters().Length == 0
                            && p.Name.StartsWith("Is", StringComparison.Ordinal) && p.Name.EndsWith("Open", StringComparison.Ordinal)
                            && !HarmlessFlags.Any(word => p.Name.Contains(word, StringComparison.Ordinal)))
                .Any(p => p.GetValue(page) is true);

        /// <summary>Positions whose job, town or firm contains the text; open ones first, then the newest.</summary>
        public static List<Vacancy> FindVacancies(IEnumerable<Vacancy> vacancies, string query, int max)
        {
            var q = (query ?? string.Empty).Trim();
            if (q.Length == 0)
                return new List<Vacancy>();
            bool Has(string? text) => text?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
            return vacancies
                .Where(v => Has(v.Position) || Has(v.City) || Has(v.FirmName))
                .OrderBy(v => v.Status == VacancyStatus.Closed)
                .ThenByDescending(v => v.CreatedAt)
                .Take(max)
                .ToList();
        }
    }
}
