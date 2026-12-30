using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    /// <summary>A start never makes a folder or a database by itself.</summary>
    [Collection(nameof(ServerWorkspaceCollection))]
    public sealed class DataFolderTests : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("data-folder").FullName;

        public void Dispose()
        {
            DataFolder.Opened = string.Empty;
            SqliteConnection.ClearAllPools();
            for (var i = 0; ; i++)
            {
                try
                {
                    Directory.Delete(_root, true);
                    return;
                }
                catch (IOException) when (i < 50)
                {
                    // A check that nobody waits for any more still reads the database.
                    System.Threading.Thread.Sleep(50);
                    SqliteConnection.ClearAllPools();
                }
            }
        }

        private AppSettingsService Settings(string folder = "")
        {
            var settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            settings.Settings.RootFolderPath = folder;
            return settings;
        }

        private string Place(string name) => Path.Combine(_root, name);
        private string Make(string name) => Directory.CreateDirectory(Place(name)).FullName;

        /// <summary>A folder with a firm and one person, as the program leaves it.</summary>
        private string Work(string name = "Work")
        {
            var folder = Make(name);
            var settings = Settings(folder);
            var core = new CoreDbService(new FolderService(settings));
            core.SaveDatabase(new DatabaseRoot { Companies = [new EmployerCompany { Name = "Alfa" }] });
            new LocalDbService(new FolderService(settings), new SalaryDbService(new FolderService(settings))).EnsureInitialized();
            new FolderService(settings).EnsureCompanyStructure("Alfa");
            return folder;
        }

        private static List<string> Everything(string folder) =>
            [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Where(file => !file.EndsWith("-shm") && !file.EndsWith("-wal")).Order()];

        private static string Core(string folder) => Path.Combine(folder, "SQLite", "core.db");

        [Fact]
        public void EveryFolder_IsUnderstood_AndNothingIsMadeInIt()
        {
            void Is(DataFolderState expected, string folder)
            {
                var before = Directory.Exists(folder) ? Everything(folder) : null;
                var check = DataFolder.Check(folder);
                Assert.True(expected == check.State, $"{Path.GetFileName(folder)}: {check}");
                Assert.Equal(before, Directory.Exists(folder) ? Everything(folder) : null);
            }

            Is(DataFolderState.NotChosen, string.Empty);
            Is(DataFolderState.Missing, Place("Gone"));
            Is(DataFolderState.Empty, Make("Empty"));
            File.WriteAllText(Path.Combine(Make("Photos"), "a.jpg"), "x");
            Is(DataFolderState.Empty, Place("Photos"));
            Is(DataFolderState.Ready, Work());

            var people = Work("People");
            Directory.Delete(Path.Combine(people, "SQLite"), true); // OneDrive has not brought the databases yet
            Is(DataFolderState.NoDatabase, people);

            var half = Work("Half");
            foreach (var file in Directory.GetFiles(Path.Combine(half, "SQLite"), "app.db*"))
                File.Delete(file);
            Is(DataFolderState.NoDatabase, half);

            var passport = Make("Passport");
            File.WriteAllText(FolderService.GetWorkspacePassportPath(passport), "{}");
            Is(DataFolderState.NoDatabase, passport);

            foreach (var (name, content) in new[] { ("Nothing", new byte[0]), ("Text", new byte[5000]) })
            {
                var damaged = Work(name);
                File.WriteAllBytes(Core(damaged), content);
                Is(DataFolderState.Damaged, damaged);
            }

            var torn = Work("Torn");
            foreach (var file in Directory.GetFiles(Path.Combine(torn, "SQLite"), "core.db-*"))
                File.Delete(file);
            var bytes = File.ReadAllBytes(Core(torn));
            Array.Fill(bytes, (byte)0x5A, 100, bytes.Length - 100);
            File.WriteAllBytes(Core(torn), bytes);
            Is(DataFolderState.Damaged, torn);

            var busy = Work("Busy");
            using (new FileStream(Core(busy), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Is(DataFolderState.Busy, busy);
            Is(DataFolderState.Ready, busy);
        }

        [Fact]
        public async Task FolderThatDoesNotAnswer_IsNotWaitedForToTheEnd() =>
            Assert.Equal(DataFolderState.Silent, (await DataFolder.CheckAsync(Work(), TimeSpan.Zero)).State);

        [Fact]
        public void NewDatabase_IsMadeOnlyAfterAYes()
        {
            var settings = Settings();
            var workspaces = new WorkspaceSwitchService(settings, new FolderService(settings), new NavigationService(new Nothing()), new CurrentProfileService());
            var asked = 0;
            var says = false;
            workspaces.ConfirmsNewDatabase = _ => { asked++; return says; };
            var empty = Make("Empty");

            Assert.False(workspaces.TryAddWorkspace(empty, allowCreatePassport: true).Success);
            Assert.False(workspaces.TryAddWorkspace(empty, allowCreatePassport: false).Success); // not the owner: not even asked
            Assert.Equal((1, 0), (asked, Everything(empty).Count));

            says = true;
            Assert.True(workspaces.TryAddWorkspace(empty, allowCreatePassport: true).Success);
            Assert.Equal((2, DataFolderState.Ready), (asked, DataFolder.Check(empty).State));

            // Data without a database is refused without a question, a ready folder is simply added.
            var people = Work("People");
            Directory.Delete(Path.Combine(people, "SQLite"), true);
            Assert.Equal("ConnectReasonNoDatabase", workspaces.TryAddWorkspace(people, allowCreatePassport: true).Message);
            Assert.False(Directory.Exists(Path.Combine(people, "SQLite")));
            Assert.True(workspaces.TryAddWorkspace(Work(), allowCreatePassport: true).Success);
            Assert.Equal(2, asked);
        }

        [Fact]
        public void FolderThatDisappears_IsNotMadeAgain()
        {
            var folder = Work();
            var folders = new FolderService(Settings(folder));
            var core = new CoreDbService(folders);
            Assert.Equal("Alfa", Assert.Single(core.LoadDatabase()!.Companies).Name);
            var salaries = new SalaryDbService(folders);
            DataFolder.Opened = folder;
            SqliteConnection.ClearAllPools();
            Directory.Move(folder, folder + " renamed");

            Assert.ThrowsAny<IOException>(() => core.SaveDatabase(new DatabaseRoot()));
            Assert.ThrowsAny<IOException>(() => salaries.ResolveMonthDbPath(2026, 12));
            Assert.ThrowsAny<IOException>(() => new CoreDbService(folders).EnsureInitialized());
            Assert.ThrowsAny<IOException>(() => LoggingService.Initialize(folder));
            folders.EnsureCompanyStructure("Alfa");
            Assert.False(Directory.Exists(folder));

            Directory.Move(folder + " renamed", folder); // it is back: everything goes on
            core.SaveDatabase(new DatabaseRoot { Companies = [new EmployerCompany { Name = "Beta" }] });
            Assert.Equal("Beta", Assert.Single(core.LoadDatabase()!.Companies).Name);

            // Only the database is gone: no empty one in its place.
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(Path.Combine(folder, "SQLite"), "core.db*"))
                File.Delete(file);
            Assert.Throws<FileNotFoundException>(() => core.LoadDatabase());
            Assert.False(File.Exists(Core(folder)));
            Directory.CreateDirectory(Place("Elsewhere")); // other places are not touched by it
        }

        [Fact]
        public async Task WithoutData_NothingHasAPlace_AndTheFolderIsTriedAgainNextTime()
        {
            var folder = Work();
            var settings = Settings(folder);
            settings.Settings.Workspaces = [new() { Path = folder }];
            settings.Settings.SelectedCompanyId = "alfa";
            await settings.SaveSettingsImmediate();
            settings = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            Assert.False(settings.HasNoData);

            settings.WorkWithoutData();
            await settings.SaveSettingsImmediate();
            var folders = new FolderService(settings);
            Assert.Equal((true, folder, string.Empty, string.Empty), (settings.HasNoData, settings.KnownFolder, folders.RootPath, folders.CoreDbPath));
            Assert.Null(new CoreDbService(folders).LoadDatabase());
            var navigation = new NavigationService(new Only(settings));
            navigation.NavigateTo<ActivityLogViewModel>();
            Assert.Null(navigation.CurrentView);

            var next = new AppSettingsService(Path.Combine(_root, "settings"), suppressStartupNotifications: true);
            Assert.Equal((false, folder, "alfa", string.Empty), (next.HasNoData, next.Settings.RootFolderPath, next.Settings.SelectedCompanyId, next.Settings.FolderBeforeServer));

            var other = Work("Other");
            next.UseFolderAtStartup(other);
            Assert.Equal((other, string.Empty), (next.Settings.RootFolderPath, next.Settings.SelectedCompanyId));
            next.UseServerAtStartup();
            Assert.Equal((true, string.Empty, other), (next.IsServerMode, next.Settings.RootFolderPath, next.Settings.FolderBeforeServer));
            next.WorkWithoutData(); // also from there the folder stays known
            Assert.Equal((true, other), (next.HasNoData, next.KnownFolder));
        }

        private static async Task RunAsync(System.Windows.Input.ICommand command, ServerAccountsViewModel window)
        {
            command.Execute(null);
            for (var i = 0; i < 300 && window.IsBusy; i++)
                await Task.Delay(20);
            // Without the thread of the windows the last words come a moment after IsBusy.
            for (var i = 0; i < 100 && window is { Error: "", IsNewFolder: false, Session: null }; i++)
                await Task.Delay(20);
        }

        [Fact]
        public async Task Window_SaysWhy_AndNeverChoosesByItself()
        {
            var folder = Place("Work");
            var settings = Settings(folder);
            string? picked = null;
            var says = false;
            var finished = 0;
            var window = new ServerAccountsViewModel(settings, problem: DataFolder.Check(folder), pickFolder: _ => picked, confirmsNewDatabase: _ => says);
            window.Finished += () => finished++;
            await window.StartAsync();
            Assert.True(window is { ShowsProblem: true, IsList: true, ShowsUseFolder: false, ShowsNoData: true }); // the list, also without accounts
            Assert.Contains(folder, window.Details);
            window.AddCommand.Execute(null);
            Assert.True(window is { IsNew: true, CanGoBack: true, ShowsProblem: false });
            window.BackCommand.Execute(null);

            await RunAsync(window.RetryFolderCommand, window);
            await RunAsync(window.OtherFolderCommand, window); // nothing was picked
            Assert.Equal((0, DataFolderState.Missing), (finished, window.Problem!.State));

            picked = Make("Empty");
            await RunAsync(window.OtherFolderCommand, window);
            Assert.Equal((0, "ConnectReasonEmpty", folder), (finished, window.Error, window.Problem.Folder));
            Assert.Empty(Everything(picked));
            says = true;
            await RunAsync(window.OtherFolderCommand, window);
            Assert.Equal((1, ServerAccountsChoice.Folder, picked), (finished, window.Choice, window.Folder));

            Work();
            await RunAsync(window.RetryFolderCommand, window);
            Assert.Equal((2, folder), (finished, window.Folder));
            window.NoDataCommand.Execute(null);
            Assert.Equal((3, ServerAccountsChoice.NoData), (finished, window.Choice));
        }

        [Fact]
        public async Task ServerWithoutFolders_GetsOneOnlyWhenTheOwnerNamesIt()
        {
            using var server = new ServerWorkspaceTests.FakeServer { Folders = new() };
            var settings = Settings();
            var window = new ServerAccountsViewModel(settings, isRunning: true);
            (window.Address, window.Login, window.Password) = (server.Address.ToString(), server.Login, server.Password);
            await RunAsync(window.ContinueCommand, window);
            Assert.True(window is { IsNewFolder: true, Session: null });
            Assert.Empty(server.Folders);

            window.NewFolder = "Agency";
            await RunAsync(window.CreateFolderCommand, window);
            Assert.Equal((string.Empty, "Agency"), (window.Error, Assert.Single(server.Folders).Value));
            Assert.Equal(ServerAccountsChoice.Account, window.Choice);
            window.Session!.Dispose();
            // The program is open: only the account is saved, the settings of this run stay.
            Assert.Equal((string.Empty, window.AccountId), (settings.Settings.ServerLogin, Assert.Single(settings.Settings.ServerAccounts).Id));
        }

        [Fact]
        public async Task SilentServer_CanBeTriedAgain()
        {
            var settings = Settings();
            var account = ServerAccounts.Add(settings.Settings);
            (account.Address, account.Login, account.EncryptedPassword) = ("http://127.0.0.1:9", "owner", LocalSecretProtection.Protect("x"));
            var window = new ServerAccountsViewModel(settings);
            window.OpenCommand.Execute(window.Accounts[0]);
            for (var i = 0; i < 600 && !window.CanRetryAccount; i++)
                await Task.Delay(20);
            Assert.True(window is { CanRetryAccount: true, IsList: true, Choice: ServerAccountsChoice.None });
            Assert.Contains("ServerErrorNo", window.Error);
            window.AddCommand.Execute(null);
            Assert.False(window.CanRetryAccount);
        }

        [Fact]
        public void StartThatDidNotFinish_IsKnownNextTime()
        {
            var mark = new StartMark(_root);
            Assert.False(mark.IsThere);
            mark.Set();
            Assert.True(new StartMark(_root).IsThere);
            mark.Remove();
            mark.Remove();
            Assert.False(mark.IsThere);
            new StartMark(Place("Gone")).Set(); // it must never stop a start

            Assert.Equal("--restart --no-data", Program.CreateRestartStartInfo("a.exe", withoutData: true).Arguments);
        }

        private sealed class Nothing : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }

        private sealed class Only(object service) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
        }
    }
}
