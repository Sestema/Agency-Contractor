using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class ServerModeTests
    {
        [Theory]
        [InlineData("http://192.168.0.110:8088", "http://192.168.0.110:8088/")]
        [InlineData(" 192.168.0.110:8088 ", "http://192.168.0.110:8088/")]
        [InlineData("http://localhost:8088/login?x=1", "http://localhost:8088/")]
        [InlineData("synology:8088", "http://synology:8088/")]
        [InlineData("agency.example.com", "https://agency.example.com/")]
        [InlineData("https://agency.example.com:444/", "https://agency.example.com:444/")]
        public void Address_IsAccepted(string typed, string expected)
        {
            Assert.True(AgencyServerClient.TryParseAddress(typed, out var address, out _));
            Assert.Equal(expected, address!.ToString());
        }

        [Theory]
        [InlineData("", "ServerErrorAddress")]
        [InlineData("ftp://192.168.0.110", "ServerErrorAddress")]
        [InlineData("http://user:secret@192.168.0.110", "ServerErrorAddress")]
        [InlineData("http://agency.example.com", "ServerErrorNeedsHttps")]
        [InlineData("http://172.32.0.1", "ServerErrorNeedsHttps")]
        [InlineData("http://8.8.8.8:8088", "ServerErrorNeedsHttps")]
        public void Address_IsRefused(string typed, string expectedError)
        {
            Assert.False(AgencyServerClient.TryParseAddress(typed, out var address, out var error));
            Assert.Null(address);
            Assert.Equal(expectedError, error);
        }

        [Fact]
        public async Task ChoosingTheServer_DisconnectsTheFolder_AndGoingBackRestoresIt()
        {
            var directory = Directory.CreateTempSubdirectory("server-mode-").FullName;
            var workspace = Directory.CreateDirectory(Path.Combine(directory, "Firm")).FullName;
            try
            {
                var folderRun = new AppSettingsService(directory, suppressStartupNotifications: true);
                folderRun.Settings.RootFolderPath = workspace;
                folderRun.Settings.SalaryDisplayCurrency = "EUR";
                folderRun.Settings.UseServer = true;
                Assert.False(folderRun.IsServerMode); // only after a restart
                await folderRun.SaveSettingsImmediate();

                var serverRun = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.True(serverRun.IsServerMode);
                Assert.Equal(string.Empty, serverRun.Settings.RootFolderPath);
                Assert.Equal(workspace, serverRun.Settings.FolderBeforeServer);

                var secondServerRun = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.Equal(workspace, secondServerRun.Settings.FolderBeforeServer);
                secondServerRun.Settings.UseServer = false;
                await secondServerRun.SaveSettingsImmediate();

                var backAgain = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.False(backAgain.IsServerMode);
                Assert.Equal(workspace, backAgain.Settings.RootFolderPath);
                Assert.Equal(string.Empty, backAgain.Settings.FolderBeforeServer);
                Assert.Equal("EUR", backAgain.Settings.SalaryDisplayCurrency);
                Assert.Empty(Directory.GetFileSystemEntries(workspace));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task EachServerFolder_KeepsItsOwnCurrency_AlsoAfterSwitchingBetweenThem()
        {
            var directory = Directory.CreateTempSubdirectory("server-mode-").FullName;
            try
            {
                var run = new AppSettingsService(directory, suppressStartupNotifications: true);
                run.Settings.UseServer = true;
                await run.SaveSettingsImmediate();
                run = SignIn("a");
                Assert.Equal("CZK", run.Settings.SalaryDisplayCurrency);
                run.Settings.SalaryDisplayCurrency = "EUR";
                run.Settings.SalaryHoursCustomPrecision = true;

                await SwitchTo("b");
                Assert.Equal(("CZK", false), (run.Settings.SalaryDisplayCurrency, run.Settings.SalaryHoursCustomPrecision));
                run.Settings.SalaryDisplayCurrency = "PLN";
                await SwitchTo("a");
                Assert.Equal(("EUR", true), (run.Settings.SalaryDisplayCurrency, run.Settings.SalaryHoursCustomPrecision));
                await SwitchTo("b");
                Assert.Equal("PLN", run.Settings.SalaryDisplayCurrency);

                await run.SaveSettingsImmediate(); // an ordinary restart
                run = SignIn("b");
                Assert.Equal("PLN", run.Settings.SalaryDisplayCurrency);

                run.MoveToServerFolder("c"); // restored from a copy, so it has a new number
                await run.SaveSettingsImmediate();
                run = SignIn("c");
                Assert.Equal("PLN", run.Settings.SalaryDisplayCurrency);

                await run.SaveSettingsImmediate(); // "c" is gone, so the sign-in opened another one
                run = SignIn("a");
                Assert.Equal("EUR", run.Settings.SalaryDisplayCurrency);
                await run.SaveSettingsImmediate();
                Assert.Equal("EUR", SignIn("a").Settings.SalaryDisplayCurrency);

                AppSettingsService SignIn(string id)
                {
                    var started = new AppSettingsService(directory, suppressStartupNotifications: true);
                    started.UseServerFolder(Path.Combine(ServerWorkspace.BasePath, "Folder " + id), id, "Folder " + id);
                    return started;
                }

                // As WorkspaceSwitchService.WritePendingSwitch does it; the old program saves once more when it closes.
                async Task SwitchTo(string id)
                {
                    run.BeginWorkspaceHandoff();
                    run.Settings.ServerFolderId = id;
                    await run.SaveSettingsImmediate();
                    var old = run;
                    run = SignIn(id);
                    await old.SaveSettingsImmediate();
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, "ServerErrorSessionEnded")]
        [InlineData(HttpStatusCode.Forbidden, "ServerErrorOwnerOnly")]
        [InlineData(HttpStatusCode.NotFound, "ServerErrorNotFound")]
        [InlineData(HttpStatusCode.ServiceUnavailable, "ServerErrorNoData")]
        [InlineData(HttpStatusCode.InternalServerError, "ServerErrorOther")]
        [InlineData(HttpStatusCode.Redirect, "ServerErrorOther")]
        public async Task FailedAnswer_BecomesClearMessage(HttpStatusCode status, string expected)
        {
            using var client = Client(_ => new HttpResponseMessage(status));
            var error = await Assert.ThrowsAsync<AgencyServerException>(() => client.GetWorkspaceAsync());
            Assert.Equal(expected, error.MessageKey);
        }

        [Fact]
        public async Task WrongPassword_OtherProgram_AndNoConnection_AreTold_Apart()
        {
            using var wrong = Client(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            Assert.Equal("ServerErrorWrongPassword", (await Assert.ThrowsAsync<AgencyServerException>(() => wrong.LoginAsync("a", "b"))).MessageKey);

            using var other = Client(_ => Answer("<html></html>"));
            Assert.Equal("ServerErrorNotOurServer", (await Assert.ThrowsAsync<AgencyServerException>(() => other.LoginAsync("a", "b"))).MessageKey);

            using var broken = Client(_ => throw new HttpRequestException("no network"));
            Assert.Equal("ServerErrorNoConnection", (await Assert.ThrowsAsync<AgencyServerException>(() => broken.LoginAsync("a", "b"))).MessageKey);
        }

        [Fact]
        public void NamesInTheAddress_AreEscaped()
        {
            string? asked = null;
            using var client = Client(request =>
            {
                asked = request.RequestUri!.PathAndQuery;
                return Answer("x");
            });

            client.GetWorkspaceFile("Firma/CustomDocs/Věc & x.pdf");

            Assert.Equal("/api/workspace/file?path=Firma%2FCustomDocs%2FV%C4%9Bc%20%26%20x.pdf", asked);
        }

        [Fact]
        public async Task ServerPath_IsNeverRememberedAsTheFolder()
        {
            var directory = Directory.CreateTempSubdirectory("server-mode-").FullName;
            var workspace = Directory.CreateDirectory(Path.Combine(directory, "Firm")).FullName;
            try
            {
                var run = new AppSettingsService(directory, suppressStartupNotifications: true);
                run.Settings.RootFolderPath = workspace;
                run.Settings.ShowStatPaid = true;
                run.Settings.UseServer = true;
                await run.SaveSettingsImmediate();

                run = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.True(run.Settings.ShowStatPaid); // looks the same as with the folder
                run.UseServerFolder(Path.Combine(ServerWorkspace.BasePath, "Test"), "", "Test");
                await run.SaveSettingsImmediate();

                run = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.Equal(string.Empty, run.Settings.RootFolderPath);
                Assert.Equal(workspace, run.Settings.FolderBeforeServer);

                run.LeaveServerAtStartup();
                Assert.False(run.IsServerMode);
                Assert.True(run.Settings.UseServer); // only this run: the next start asks again
                Assert.Equal(workspace, run.Settings.RootFolderPath);
                Assert.True(run.Settings.ShowStatPaid);

                run.UseServerFolder(Path.Combine(ServerWorkspace.BasePath, "Test"), "", "Test");
                run.Settings.UseServer = true;
                run.Settings.PendingWorkspacePath = workspace; // the user picks a folder from the list
                await run.SaveSettingsImmediate();
                run = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.False(run.IsServerMode);
                Assert.Equal(workspace, run.Settings.RootFolderPath);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task News_AskOnlyForWhatIsNew_AndSayWhoWorksHere()
        {
            HttpRequestMessage? asked = null;
            using var client = Client(request =>
            {
                asked = request;
                return Answer("""{"last":7,"online":[{"key":"phone/2","name":"Olena","pc":"","isPhone":true}],"actions":[{"at":"2026-12-24T10:00:00Z","who":"Olena","action":"phone-archive","folder":"Agency","what":"Novak Jan","file":""}]}""");
            });

            var news = await client.GetNewsAsync(null, "Іван Новак", CancellationToken.None);
            Assert.Equal("/api/news", asked!.RequestUri!.PathAndQuery);
            Assert.Equal("Іван Новак", Uri.UnescapeDataString(string.Concat(asked.Headers.GetValues("X-Person"))));
            Assert.Equal((7, "Olena", "Novak Jan"), (news!.Last, news.Online[0].Name, news.Actions[0].What));

            await client.GetNewsAsync(7, string.Empty, CancellationToken.None);
            Assert.Equal("/api/news?after=7", asked.RequestUri!.PathAndQuery);
            Assert.False(asked.Headers.Contains("X-Person"));

            using var old = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.Null(await old.GetNewsAsync(null, string.Empty, CancellationToken.None));
        }

        [Fact]
        public void News_TellOnce_AndNotAgainForAPhoneThatOnlySlept()
        {
            var reader = new ServerNewsReader();
            var time = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
            ServerNewsPerson olena = new("phone/2", "Olena", "", true), pc = new("pc/office", "", "OFFICE", false);

            Assert.Empty(Read(0, 5, [olena], Did("phone-archive"))); // they were there before this program
            Assert.Empty(Read(15, 5, [olena]));
            Assert.Equal("NewsOnlineTitle", Assert.Single(Read(30, 5, [olena, pc])).Title);
            Assert.Empty(Read(45, 5, [pc]));
            Assert.Empty(Read(60, 5, [olena, pc])); // it only slept
            for (var second = 75; second < 800; second += 15)
                Assert.Empty(Read(second, 5, [pc]));
            Assert.Single(Read(800, 5, [olena, pc]));
            Assert.Empty(Read(10_000, 5, [olena, pc, new("phone/3", "Petr", "", true)])); // this PC slept itself

            var messages = Read(10_015, 9, [], Did("phone-edit-employee"), Did("phone-new-employee"), Did("phone-new-employee", "Stavba"));
            Assert.Equal(2, messages.Count); // the new one of the open folder comes from the database
            Assert.All(messages, message => Assert.Equal("NewsPhoneTitle", message.Title));
            Assert.EndsWith(": Novak Jan", messages[0].Text);
            Assert.EndsWith(": Novak Jan (Stavba)", messages[1].Text);
            Assert.Equal(9, reader.Last);

            System.Collections.Generic.IReadOnlyList<ServerNewsMessage> Read(int second, long last, ServerNewsPerson[] online, params ServerNewsAction[] actions) =>
                reader.Read(new ServerNews(last, [.. online], [.. actions]), "Agency", time.AddSeconds(second));
            ServerNewsAction Did(string action, string folder = "Agency") => new(time, "Olena", action, folder, "Novak Jan", "");
        }

        [Fact]
        public void Online_ShowsPhonesAndPcs_AndTellsOnlyWhenSomethingChanged()
        {
            var service = new ServerNewsService(null!, null!);
            var changes = 0;
            service.PropertyChanged += (_, _) => changes++;
            Assert.False(service.HasOnline);

            ServerNewsPerson[] people = [new("pc/office", "", "OFFICE", false), new("pc/home", "Petr", "HOME", false), new("phone/2", "Olena", "", true)];
            service.SetOnline(people);
            service.SetOnline(people);

            Assert.True(service.HasOnline);
            Assert.Equal(1, changes);
            Assert.Equal(["OFFICE", "Petr", "Olena"], service.Online.Select(someone => someone.Title));
            Assert.Equal([new OnlineDevice("OnlinePc", false), new("OnlinePcFmt", false), new("OnlinePhone", true)], service.Online.Select(someone => Assert.Single(someone.Devices)));
            service.SetOnline([.. people, new("phone/4", "Ivan", "", true)]);
            Assert.Equal(2, changes);
            service.SetOnline([]);
            Assert.False(service.HasOnline);
            Assert.Equal(3, changes);
        }

        [Fact]
        public void Online_CountsPeople_NotTheirDevices()
        {
            var service = new ServerNewsService(null!, null!);
            service.SetOnline([new("phone/2", "Olena", "", true, 2), new("pc/home/2", "Olena", "HOME", false, 2), new("phone/3", "Petr", "", true, 3), new("pc/office", "", "OFFICE", false)]);
            Assert.Equal(["Olena", "Petr", "OFFICE"], service.Online.Select(someone => someone.Title));
            // Every device has its own line, the PC first.
            Assert.Equal([new OnlineDevice("OnlinePcFmt", false), new("OnlinePhone", true)], service.Online[0].Devices);
            Assert.Equal(new OnlineDevice("OnlinePhone", true), Assert.Single(service.Online[1].Devices));

            var changes = 0;
            service.PropertyChanged += (_, _) => changes++;
            service.SetOnline([new("phone/2", "Olena", "", true, 2), new("phone/3", "Petr", "", true, 3), new("pc/office", "", "OFFICE", false)]);
            Assert.Equal(1, changes); // she closed only the PC
            Assert.Equal(new OnlineDevice("OnlinePhone", true), Assert.Single(service.Online[0].Devices));
        }

        [Fact]
        public async Task LoginOnlyForThePhone_IsToldApartFromAWrongPassword()
        {
            using var phoneOnly = Client(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
            Assert.Equal("ServerErrorNotOnPc", (await Assert.ThrowsAsync<AgencyServerException>(() => phoneOnly.LoginAsync("a", "b"))).MessageKey);
        }

        [Fact]
        public async Task Workspace_SaysWhoTheProgramWorksFor()
        {
            using var person = Client(_ => Answer("""{"name":"A","id":"x","canWrite":true,"person":{"id":5,"name":"Olena","rights":["people.see"],"isLimited":true,"access":"AB"},"db":{"database":"d","user":"u","password":"p","channel":"agency_1"}}"""));
            var info = await person.GetWorkspaceAsync();
            Assert.True(info.Person is { Id: 5, Name: "Olena", IsLimited: true, Access: "AB" } && info.Person.Rights.Single() == "people.see" && info.Db.Channel == "agency_1");
            using var older = Client(_ => Answer("""{"name":"A","canWrite":true,"db":{"database":"d","user":"u","password":"p"}}"""));
            Assert.True(await older.GetWorkspaceAsync() is { Person: null, Db.Channel: null });
        }

        [Fact]
        public void EveryCheckedAction_HasItsRight_OrStaysWithTheOwner()
        {
            string[] owner = ["Видалити фірму", "Змінити порядок фірм", "Зберегти фірму", "Додати фірму", "HistCleanupTitle", "CompanyDialogTitleAdd", "CompanyDialogTitleEdit", "FirmMoveTitle"];
            var source = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "Win11DesktopApp");
            var names = new[] { "ViewModels", "Views", "Invoices" }.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(source, folder), "*.cs", SearchOption.AllDirectories))
                .SelectMany(file => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"Ensure(?:Write|Exports)Allowed\((?:\w+ \? ""([^""]+)"" : )?(?:Res\(|L\()?""([^""]+)"""))
                .SelectMany(match => new[] { match.Groups[1].Value, match.Groups[2].Value }).Where(name => name.Length > 0).Distinct().ToList();
            Assert.True(names.Count > 60);
            Assert.Equal(owner.Order(), names.Where(name => ServerPerson.NeededFor(name) == null).Order());
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

        [Fact]
        public void Person_MayDoOnlyWhatIsTicked()
        {
            var viewer = Person(ServerPerson.People, ServerPerson.Documents);
            Assert.True(viewer.Sees("employees") && viewer.Sees("invoices") && viewer.Sees("templates") && !viewer.Sees("finances") && !viewer.Sees("candidates") && !viewer.Sees("recentlydeleted"));
            Assert.False(viewer.MayDo("Редагувати профіль працівника"));
            Assert.True(Person(ServerPerson.People, ServerPerson.ReplaceDocuments).MayDo("Оновити документ працівника"));
            Assert.False(Person(ServerPerson.EditPeople, ServerPerson.Documents).MayDo("Генерація документа")); // the rate is in the contract
            Assert.True(Person(ServerPerson.EditPeople, ServerPerson.Documents, ServerPerson.Rates).MayDo("Генерація документа"));
            Assert.False(Person(ServerPerson.Pay).Sees("finances"));
            Assert.True(Person(ServerPerson.Pay, ServerPerson.Rates).Sees("finances"));
            Assert.False(Person(ServerPerson.Pay, ServerPerson.Rates).MayDo("додати аванс"));
            Assert.True(Person(ServerPerson.ChangeTemplates).MayDo("зберегти Excel-шаблон"));
            var all = Person([.. PhonePersonViewModel.AllRights]);
            Assert.False(all.MayDo("Видалити фірму") || all.MayDo("something new"));
            Assert.True(all.MayDo("Löschen", key => key == "VacDelete" ? "Löschen" : key)); // the text of the chosen language

            static ServerPerson Person(params string[] rights) => new(1, "A", rights, false, "");
        }

        private static HttpResponseMessage Answer(string text) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

        /// <summary>The server is away for the first <paramref name="breaks"/> questions.</summary>
        private static (AgencyServerClient Client, Func<int> Asked) Breaking(int breaks, HttpStatusCode? says = null)
        {
            var asked = 0;
            return (new AgencyServerClient(new Uri("http://localhost:8088/"), new StubHandler(_ => ++asked > breaks ? Answer("{\"status\":\"ok\"}")
                : says is { } status ? new HttpResponseMessage(status) : throw new HttpRequestException("gone"))) { Pauses = [TimeSpan.Zero, TimeSpan.Zero] }, () => asked);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(504)]
        [InlineData(530)]
        public async Task ShortBreak_IsNotSeen_WhenReading(int? status)
        {
            var (files, filesAsked) = Breaking(2, (HttpStatusCode?)status);
            Assert.NotEmpty(files.GetWorkspaceFile("a.txt"));
            var (lists, listsAsked) = Breaking(2, (HttpStatusCode?)status);
            Assert.NotNull(await lists.GetAiAsync());
            Assert.Equal((3, 3), (filesAsked(), listsAsked()));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(504)]
        public async Task Change_IsNeverSentTwice(int? status)
        {
            var (client, asked) = Breaking(1, (HttpStatusCode?)status);
            Assert.Equal("ServerErrorNoConnection", (await Assert.ThrowsAsync<AgencyServerException>(() => client.GiveAiAsync("k", "m"))).MessageKey);
            Assert.Equal(1, asked());
        }

        [Fact]
        public async Task ServerThatStaysAway_IsAskedOnce_UntilItAnswers()
        {
            var (client, asked) = Breaking(4);
            await Assert.ThrowsAsync<AgencyServerException>(() => client.GetAiAsync());
            Assert.Equal(3, asked());
            Assert.Throws<AgencyServerException>(() => client.GetWorkspaceFile("a.txt"));
            Assert.Equal(4, asked());
            Assert.NotEmpty(client.GetWorkspaceFile("a.txt")); // it is back
        }

        [Fact]
        public async Task RefusalOfTheServer_IsNotAskedAgain()
        {
            var (client, asked) = Breaking(9, HttpStatusCode.Forbidden);
            Assert.Equal("ServerErrorNoRight", Assert.Throws<AgencyServerException>(() => client.GetWorkspaceFile("a.txt")).MessageKey);
            Assert.Equal("ServerErrorNoRight", (await Assert.ThrowsAsync<AgencyServerException>(() => client.GetAiAsync())).MessageKey);
            Assert.Equal(2, asked());
        }

        [Fact]
        public async Task SignIn_ComesThroughAShortBreak()
        {
            var asked = new List<string>();
            using var client = new AgencyServerClient(new Uri("http://localhost:8088/"), new StubHandler(request =>
            {
                asked.Add(request.RequestUri!.AbsolutePath);
                return asked.Count == 1 ? throw new HttpRequestException("gone") : Answer("{}");
            })) { Pauses = [TimeSpan.Zero, TimeSpan.Zero] };
            await client.LoginAsync("a", "b");
            Assert.Equal(["/api/login", "/api/login", "/api/me"], asked);
        }

        private static AgencyServerClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
            new(new Uri("http://localhost:8088/"), new StubHandler(answer));

        private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(answer(request));
        }
    }
}
