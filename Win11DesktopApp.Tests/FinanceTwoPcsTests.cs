using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Win11DesktopApp.DependencyInjection;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    // The screen "Finance" of two PCs over the same data.
    [Collection("ServerWorkspace")]
    public class FinanceTwoPcsTests : IDisposable
    {
        private const string Firm = "Alfa";
        private static readonly string[] People = ["p1", "p2", "p3"];
        private readonly string _place = Directory.CreateTempSubdirectory("finance-two-pcs-").FullName;

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_place, true); } catch (IOException) { }
        }

        [Fact]
        public void TwoPayTheSamePerson_TheRecordOfTheFirstStays() => OnWindowThread(async () =>
        {
            var (a, b) = await OpenAsync();
            await a.PayAsync("p1");
            await b.PayAsync("p1"); // refused: the row is newer
            Assert.False(b.Row("p1").IsPaid);
            Assert.Equal(10000, a.PaidInHistory("p1"));

            await a.CallAsync("MarkAllPaidAsync");
            await b.CallAsync("MarkAllPaidAsync");
            Assert.All(People, id => Assert.Equal(10000, a.PaidInHistory(id)));

            // Refused without a record before: none is left behind.
            await a.LoadAsync();
            await a.PayAsync("p2", paid: false);
            await b.PayAsync("p2");
            Assert.Null(a.PaidInHistory("p2"));
        });

        [Fact]
        public void AdvanceAddedElsewhere_IsSeenBeforePaying() => OnWindowThread(async () =>
        {
            var (a, b) = await OpenAsync();
            a.Screen.ReadsAdvancesBeforePaying = true;
            b.AddAdvance("p1", 3000);

            await a.PayAsync("p1");
            Assert.Equal((false, 7000m), (a.Row("p1").IsPaid, a.Row("p1").NetSalary));
            Assert.Contains("p1", a.Screen.StatusMessage);
            Assert.Null(a.PaidInHistory("p1"));
            await a.PayAsync("p1");
            Assert.True(a.Row("p1").IsPaid);
            Assert.Equal(7000, a.PaidInHistory("p1"));

            b.AddAdvance("p3", 500);
            await a.CallAsync("MarkAllPaidAsync");
            Assert.False(a.Row("p2").IsPaid);
            await a.CallAsync("MarkAllPaidAsync");
            Assert.Equal([7000m, 10000m, 9500m], People.Select(id => a.PaidInHistory(id) ?? 0));
        });

        [Fact]
        public void PaidAtTheSameMoment_TheRecordFollowsTheSavedRow() => OnWindowThread(async () =>
        {
            var (a, b) = await OpenAsync();
            a.Screen.ReadsAdvancesBeforePaying = b.Screen.ReadsAdvancesBeforePaying = true;
            await a.PayAsync("p1");
            // The other one has read "no record yet", and has written its own over it before it was refused.
            a.WriteHistory("p1", 1);
            b.Settle("p1", previous: null, saved: false);
            Assert.Equal(10000, a.PaidInHistory("p1"));
            // Its clean-up has removed the record before the row was saved.
            a.Get<FinanceService>().TryRemoveSalaryHistoryRecord(a.FolderOf("p1"), 2026, 11, Firm);
            a.Settle("p1", previous: null, saved: true);
            Assert.Equal(10000, a.PaidInHistory("p1"));

            // Not paid in the month: no record stays, whoever wrote it.
            a.WriteHistory("p2", 1);
            a.Settle("p2", previous: null, saved: true);
            Assert.Null(a.PaidInHistory("p2"));
        });

        [Fact]
        public void AdvanceInTheMomentOfPaying_IsRefused() => OnWindowThread(async () =>
        {
            var (a, b) = await OpenAsync();
            a.Screen.ReadsAdvancesBeforePaying = b.Screen.ReadsAdvancesBeforePaying = true;

            // Added after the sums were read and before the row is written.
            var check = await (Task<(bool AsShown, Action? LastCheck)>)a.Call("AreAdvancesAsShownAsync", new[] { a.Row("p1") }, 2026, 11)!;
            Assert.True(check.AsShown);
            check.LastCheck!();
            b.AddAdvance("p1", 3000);
            Assert.Throws<AdvanceChangedElsewhereException>(check.LastCheck);
            a.Row("p1").HoursWorked = 51;
            Assert.False(await (Task<bool>)a.Call("SaveReportAsync", false, true, check.LastCheck)!);
            await b.LoadAsync();
            Assert.Equal(50, b.Row("p1").HoursWorked);

            // Paid elsewhere, and this screen does not show it yet.
            await b.PayAsync("p2");
            Assert.False(a.Row("p2").IsPaid);
            a.AddOnScreen("p2", 500);
            Assert.Empty(a.Get<FinanceService>().GetAdvancesForEmployeeMonth(a.FolderOf("p2"), "2026-11"));
            // Paid on the own screen too: as always.
            b.AddOnScreen("p2", 500);
            Assert.Single(a.Get<FinanceService>().GetAdvancesForEmployeeMonth(a.FolderOf("p2"), "2026-11"));
        });

        [Fact]
        public void ClosingTheProgram_AsksAboutTypedHours() => OnWindowThread(async () =>
        {
            var (a, b) = await OpenAsync();
            var (answer, asked, closed, told) = (CloseAnswer.Stay, 0, 0, string.Empty);
            var question = new CloseQuestion((_, canSave) => { Assert.True(canSave); asked++; return answer; }, reason => told = reason);
            bool MayClose() => question.MayClose(a.Screen, () => closed++);
            async Task SaveAsync()
            {
                answer = CloseAnswer.Save;
                Assert.False(MayClose());
                Assert.False(MayClose()); // the cross once more while it saves: no second question
                for (var i = 0; i < 500 && closed == 0 && told.Length == 0; i++)
                    await Task.Delay(10);
            }

            Assert.True(MayClose());
            Assert.True(question.MayClose(null, () => { }));
            b.AddAdvance("p3", 500);
            await a.LoadAsync(); // the row is counted anew, but nobody typed anything
            Assert.True(a.Screen.HasUnsavedSalaryChanges());
            Assert.True(MayClose());
            Assert.Equal(0, asked);

            a.Row("p1").HoursWorked = 60;
            Assert.False(MayClose());
            answer = CloseAnswer.Discard;
            Assert.True(MayClose());
            Assert.Equal((2, 0), (asked, closed));
            a.Row("p1").HoursWorked = 50; // as it was
            Assert.True(MayClose());
            Assert.Equal(2, asked);

            a.Row("p1").HoursWorked = 61;
            await SaveAsync();
            Assert.Equal((3, 1, string.Empty), (asked, closed, told));
            Assert.True(MayClose());
            Assert.Equal(3, asked);
            await b.LoadAsync();
            Assert.Equal(61, b.Row("p1").HoursWorked);

            // Somebody else was faster: the program stays open and says why.
            b.Row("p1").HoursWorked = 70;
            Assert.True(await (Task<bool>)b.Call("SaveReportAsync")!);
            a.Row("p1").HoursWorked = 62;
            closed = 0;
            await SaveAsync();
            Assert.Equal(0, closed);
            Assert.NotEmpty(told);
            await b.LoadAsync();
            Assert.Equal(70, b.Row("p1").HoursWorked);
        });

        [Fact]
        public void ClosingTheProgram_AsksAboutAnUnfinishedEmployee() => OnWindowThread(async () =>
        {
            var (a, _) = await OpenAsync();
            var page = a.Get<MainModuleViewModelFactory>().CreateEmployees(a.Get<CompanyService>().Companies.Single());
            var (answer, asked) = (CloseAnswer.Stay, 0);
            var question = new CloseQuestion((_, canSave) => { Assert.False(canSave); asked++; return answer; }, _ => { });
            bool MayClose() => question.MayClose(page, () => { });

            Assert.True(MayClose());
            page.AddEmployeeVm = a.Get<AddEmployeeWizardViewModelFactory>().Create(a.Get<CompanyService>().Companies.Single());
            page.IsAddEmployeeDialogOpen = true;
            Assert.True(MayClose());
            page.AddEmployeeVm.Data.FirstName = "Ivan";
            Assert.False(MayClose());
            answer = CloseAnswer.Discard;
            Assert.True(MayClose());
            Assert.Equal(2, asked);
            page.IsAddEmployeeDialogOpen = false;
            Assert.True(MayClose());
            Assert.Equal(2, asked);
        });

        private async Task<(Pc A, Pc B)> OpenAsync()
        {
            var root = Path.Combine(_place, "data");
            Directory.CreateDirectory(root);
            var a = new Pc(Path.Combine(_place, "a"), root);
            await a.Get<CompanyService>().AddCompanyAsync(new EmployerCompany { Name = Firm }, new AgencyCompany());
            foreach (var id in People)
            {
                Directory.CreateDirectory(a.FolderOf(id));
                Assert.True(a.Get<EmployeeService>().SaveEmployeeData(a.FolderOf(id),
                    new EmployeeData { UniqueId = id, FirstName = id, LastName = "Test", StartDate = "01.03.2026", HourlySalary = 200, Status = "Active" }, false));
                a.Get<EmployeeService>().SyncEmployeeIndexForFolder(a.FolderOf(id), Firm);
            }
            await a.LoadAsync();
            foreach (var id in People)
                a.Row(id).HoursWorked = 50;
            Assert.True(await (Task<bool>)a.Call("SaveReportAsync")!);
            await a.LoadAsync();
            var b = new Pc(Path.Combine(_place, "b"), root);
            await b.LoadAsync();
            return (a, b);
        }

        private static void OnWindowThread(Func<Task> test)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                async void Run()
                {
                    try { await test(); }
                    catch (Exception ex) { failure = ex; }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                }
                Run();
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        private sealed class Pc
        {
            private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            private readonly ServiceProvider _services;
            private readonly string _root;

            public Pc(string home, string root)
            {
                Directory.CreateDirectory(home);
                _root = root;
                var services = new ServiceCollection();
                services.AddApplicationServices();
                var settings = new AppSettingsService(home, suppressStartupNotifications: true);
                settings.Settings.RootFolderPath = root;
                services.Replace(ServiceDescriptor.Singleton(settings));
                _services = services.BuildServiceProvider();
                Screen = Get<FinanceModuleViewModelFactory>().CreateSalary();
            }

            public SalaryViewModel Screen { get; }
            public T Get<T>() where T : notnull => _services.GetRequiredService<T>();
            public string FolderOf(string id) => Path.Combine(_root, Firm, "Employees", id);
            public SalaryEntry Row(string id) => Screen.Entries.Single(entry => entry.EmployeeId == id);

            public object? Call(string name, params object[] args) =>
                typeof(SalaryViewModel).GetMethods(Hidden).Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(Screen, args);

            public Task CallAsync(string name, params object[] args) => (Task)Call(name, args)!;

            private void Set(string field, object value) => typeof(SalaryViewModel).GetField(field, Hidden)!.SetValue(Screen, value);

            public async Task LoadAsync()
            {
                // The screen loads the month of today by itself when it is made; that load must not get in the way of this one.
                for (var i = 0; i < 1000 && (Screen.IsLoading || !(bool)typeof(SalaryViewModel).GetField("_hasLoadedReport", Hidden)!.GetValue(Screen)!); i++)
                    await Task.Delay(20);
                Set("_selectedYear", 2026);
                Set("_selectedMonth", 11);
                Get<FinanceService>().InvalidatePaymentsCache();
                await CallAsync("LoadReportAsync");
            }

            public Task PayAsync(string id, bool paid = true)
            {
                Set("_suppressPaidAutoSave", true);
                Row(id).IsPaid = paid;
                Set("_suppressPaidAutoSave", false);
                return CallAsync("PersistPaidChangeAsync", Row(id));
            }

            public void AddAdvance(string id, decimal amount) => Get<FinanceService>().AddAdvance(new AdvancePayment
            {
                EmployeeFolder = FolderOf(id), EmployeeName = id, CompanyId = Firm, Amount = amount, Month = "2026-11", Date = new DateTime(2026, 11, 5)
            });

            public void AddOnScreen(string id, decimal amount)
            {
                Screen.SelectedEntry = Row(id);
                Screen.AdvanceAmount = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Screen.AdvanceDate = new DateTime(2026, 11, 5);
                Call("ConfirmAdvance");
            }

            public void WriteHistory(string id, decimal net) => Assert.True(Get<FinanceService>().TrySaveSalaryHistoryRecord(FolderOf(id),
                new SalaryHistoryRecord { Year = 2026, Month = 11, FirmName = Firm, FullName = id, NetSalary = net }));

            public void Settle(string id, SalaryHistoryRecord? previous, bool saved) =>
                Get<FinanceService>().SettlePaidHistory([(FolderOf(id), id, Firm, previous)], 2026, 11, [], saved);

            public decimal? PaidInHistory(string id) =>
                Get<FinanceService>().LoadSalaryHistory(FolderOf(id)).SingleOrDefault(record => record is { Year: 2026, Month: 11 })?.NetSalary;
        }
    }
}
