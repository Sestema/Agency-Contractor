using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Tests
{
    public class ServerTasksTests
    {
        private static readonly DateTime Now = new(2026, 12, 27);

        private static TeamTask Of(string id, string due = "", bool important = false, bool all = false, int[]? to = null, int by = 1, string firm = "", string person = "", DateTime? done = null, DateTime? at = null, bool canDelete = true) =>
            new(id, id, firm, person.Length > 0 ? "p" : "", person, due, important, all, [.. all ? [] : to ?? [1]], [.. (all ? [] : to ?? [1]).Select(it => "N" + it)], by, "N" + by, at ?? new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc), done, done == null ? "" : "N1", canDelete);

        private static TaskBook Book(params TeamTask[] tasks) => new(1, false, ["Alfa s.r.o.", "Beta a.s."], [new(1, "Ірина", "fox", []), new(2, "Олена", "", ["Beta a.s."]), new(3, "", "", [], IsOwner: true)], [.. tasks]);

        private static string Ids(IEnumerable<TeamTask> tasks) => string.Join(",", tasks.Select(task => task.Id));

        [Fact]
        public void Days_OnlyADaySetByHandCanBeLate()
        {
            var noon = DateTime.SpecifyKind(Now.AddHours(12), DateTimeKind.Local).ToUniversalTime();
            var parts = TaskRules.Parts([Of("plain", at: new DateTime(2020, 1, 1)), Of("late", "2026-12-26"), Of("older", "2026-11-30"), Of("today", "2026-12-27", important: true), Of("week", "2027-01-03"), Of("later", "2027-01-04"),
                Of("done", done: noon), Of("before", "2026-12-01", done: noon.AddDays(-3))], Now);
            Assert.Equal(["Late:older,late", "Today:today,plain", "Soon:week", "Later:later", "DoneToday:done", "DoneBefore:before"], parts.Select(part => $"{part.Part}:{Ids(part.Tasks)}"));
            Assert.Equal([new DateTime(2026, 12, 28), new DateTime(2027, 1, 4)], new[] { TaskRules.NextMonday(Now), TaskRules.NextMonday(Now.AddDays(1)) });
        }

        [Fact]
        public void Filters_MineGivenAll_AndAFirmWithTheOnesAboutNoFirm()
        {
            var book = Book(Of("own"), Of("both", to: [1, 2]), Of("hers", to: [2]), Of("everybody", all: true, by: 2), Of("strange", to: [3], by: 2, firm: "Alfa s.r.o."), Of("alfa", firm: "Alfa_s.r.o"), Of("beta", firm: "Beta a.s."));
            Assert.Equal("own,both,everybody,alfa,beta", Ids(TaskRules.For(book, TaskFilter.Mine)));
            Assert.Equal("both,hers", Ids(TaskRules.For(book, TaskFilter.Given)));
            Assert.Equal("own,both,everybody,alfa", Ids(TaskRules.For(book, TaskFilter.Mine, "Alfa s.r.o.")));
            Assert.Equal(7, TaskRules.For(book, TaskFilter.All).Count());
            Assert.Equal(5, TaskRules.CountOpen(book));
            Assert.Equal(2, TaskRules.CountOpen(Book(Of("tomorrow", "2026-12-28"), Of("later", "2027-03-01", firm: "Beta a.s."), Of("done", done: Now), Of("hers", to: [2]))));
            Assert.Equal(0, TaskRules.CountOpen(null));
        }

        [Theory]
        [InlineData("Jan Novák", "nov", true)]
        [InlineData("Марія Бондар", "бон мар", true)]
        [InlineData("Марія Бондар", "ндар", false)]
        public void Search_BeginsAWord(string name, string search, bool found) => Assert.Equal(found, TaskRules.Begins(name, search));

        [Fact]
        public void People_NeverNobody_AndNotWhoDoesNotSeeTheFirm()
        {
            var people = new TaskPeople(Book(), "", false, [1]);
            TaskMate Mate(int id) => people.Mates.First(mate => mate.Id == id);
            people.ToggleCommand.Execute(Mate(1));
            Assert.Equal([1], people.Chosen); // the last one stays
            people.ToggleCommand.Execute(Mate(2));
            Assert.Equal([1, 2], people.Chosen);
            people.SetFirm("Beta a.s.");
            Assert.Equal([1], people.Chosen);
            people.ToggleCommand.Execute(Mate(2));
            Assert.Equal([1], people.Chosen);
            people.ToggleCommand.Execute(Mate(0));
            Assert.True(people.ForAll);
            Assert.Empty(people.Chosen);
            people.ToggleCommand.Execute(Mate(0));
            Assert.Equal([1], people.Chosen);
            Assert.Equal(ServerWorkspace.Text("SettingsUsersRoleOwner"), Mate(3).Name);
        }

        [Fact]
        public void List_TouchesOnlyWhatIsDifferent()
        {
            TaskRow Row(string id, bool important = false) { var task = Of(id, important: important); return new TaskRow(task, Book(task), Now); }
            var shown = new ObservableCollection<object> { new TaskHeader(TaskPart.Today, "T", 3, false), Row("a"), Row("b"), Row("c") };
            var (a, c) = (shown[1], shown[3]);
            var events = 0;
            shown.CollectionChanged += (_, _) => events++;
            TasksViewModel.Sync(shown, [new TaskHeader(TaskPart.Today, "T", 3, false), Row("a"), Row("b"), Row("c")]);
            Assert.Equal(0, events);
            TasksViewModel.Sync(shown, [new TaskHeader(TaskPart.Today, "T", 3, false), Row("c"), Row("a"), Row("d", true)]);
            Assert.Equal(["c", "a", "d"], shown.OfType<TaskRow>().Select(row => row.Text));
            Assert.Same(c, shown[1]);
            Assert.Same(a, shown[2]);
            Assert.Equal(3, events);
        }

        [Fact]
        public async Task News_ReadTheTasksOnlyAfterAChange_AndAgainAfterAFailure()
        {
            var server = new Fake(Book(Of("a")));
            using var client = server.Client();
            var service = new ServerTasksService(() => client);
            await service.NoticeAsync(null); // an older server
            Assert.Null(service.Book);
            await service.NoticeAsync("1");
            await service.NoticeAsync("1");
            Assert.Equal(1, server.Reads);
            server.Fails = HttpStatusCode.InternalServerError;
            await Assert.ThrowsAsync<AgencyServerException>(() => service.NoticeAsync("2"));
            server.Fails = null;
            await service.NoticeAsync("2");
            Assert.Equal("a", Ids(service.Book!.Tasks));
            var reads = server.Reads;
            await service.NoticeAsync("2");
            Assert.Equal(reads, server.Reads);
        }

        [Fact]
        public async Task Page_ShowsTheDays_ChangesAndDeletes()
        {
            var today = ServerWorkspace.Today;
            var server = new Fake(Book(Of("late", TaskRules.KeyOf(today.AddDays(-1)), important: true), Of("plain", person: "Мельник Іван", firm: "Beta a.s."), Of("other", to: [2]), Of("old", done: DateTime.UtcNow.AddDays(-4)), Of("theirs", by: 2, canDelete: false)));
            using var client = server.Client();
            var service = new ServerTasksService(() => client);
            var page = new TasksViewModel(service, _ => [], () => { });
            Assert.True(page.IsLoading);
            await page.LoadAsync();
            Assert.Equal(["Late", "late", "Today", "plain", "theirs", "DoneBefore"], page.Items.Select(item => item is TaskHeader header ? header.Part.ToString() : ((TaskRow)item).Text));
            Assert.Equal("late", page.Chosen!.Text);
            Assert.True(page.Chosen.IsLate);
            page.Selected = page.Items[0]; // a header is no task
            Assert.Equal("late", page.Chosen.Text);
            page.FoldCommand.Execute(null);
            Assert.Equal("old", ((TaskRow)page.Items[^1]).Text);
            page.Search = "мельн";
            Assert.Equal("plain", Assert.Single(page.Items.OfType<TaskRow>()).Text);
            page.Search = "";
            page.FilterCommand.Execute("Given");
            Assert.Equal("other", Assert.Single(page.Items.OfType<TaskRow>()).Text);
            page.FilterCommand.Execute("Mine");

            page.Selected = page.Items.OfType<TaskRow>().First(row => row.Text == "late");
            page.TomorrowCommand.Execute(null);
            await Until(() => server.Sent.Count == 1);
            Assert.Equal(("late", TaskRules.KeyOf(today.AddDays(1))), (server.Sent[0].Path, server.Sent[0].Body.GetProperty("due").GetString()));
            Assert.Equal(JsonValueKind.Null, server.Sent[0].Body.TryGetProperty("done", out var done) ? done.ValueKind : JsonValueKind.Null);
            page.DeleteCommand.Execute(page.Items.OfType<TaskRow>().First(row => row.Text == "theirs")); // given by somebody else
            page.DeleteCommand.Execute(page.Items.OfType<TaskRow>().First(row => row.Text == "plain"));
            await Until(() => page.HasUndo);
            page.UndoCommand.Execute(null);
            await Until(() => server.Sent.Count == 3);
            Assert.Equal(["late", "plain/delete", "undo/key"], server.Sent.Select(it => it.Path));
            Assert.False(page.HasUndo);
            page.Cleanup();
        }

        private static TaskLine Said(long n, string text, bool mine = false) => new(n, mine ? 1 : 2, mine ? "Ірина Коваль" : "Олена Бойко", "say", text, mine, mine);

        private static TeamTask With(TeamTask task, int fresh, params TaskLine[] talk) => task with { Talk = [.. talk], Fresh = fresh };

        [Fact]
        public void Feed_HasTheTaskItself_AndTheEndThatWasNotWrittenDown()
        {
            var at = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var done = new DateTime(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc);
            Assert.Equal("added,say,done", string.Join(",", TaskRules.Feed(With(Of("a", done: done), 0, Said(at, "x"))).Select(line => line.Kind)));
            Assert.Equal("added,say,done", string.Join(",", TaskRules.Feed(With(Of("a", done: done), 0, Said(at, "x"), new(at + 1, 1, "A", "done", ""))).Select(line => line.Kind)));
            Assert.Equal("added", string.Join(",", TaskRules.Feed(Of("a")).Select(line => line.Kind)));
        }

        [Fact]
        public async Task Talk_TellsOnlyWhatIsNewSinceTheProgramIsOpen_AndReadsItOnce()
        {
            var server = new Fake(Book(With(Of("a"), 1, Said(10, "old")), Of("b")) with { CanSay = true });
            using var client = server.Client();
            var service = new ServerTasksService(() => client);
            var told = new List<string>();
            service.Said += (task, line) => told.Add($"{task.Id} {line.Text}");
            await service.LoadAsync();
            Assert.Empty(told); // written while the program was closed
            server.Book = Book(With(Of("a"), 2, Said(10, "old"), Said(11, "new"), Said(12, "own", mine: true)), With(Of("b"), 1, Said(5, "first")), With(Of("c"), 1, Said(6, "handed over"))) with { CanSay = true };
            await service.NoticeAsync("2");
            await service.NoticeAsync("2");
            await service.LoadAsync();
            Assert.Equal(["a new", "b first"], told);

            await service.ReadTalkAsync(service.Book!.Tasks[0]);
            await service.ReadTalkAsync(service.Book!.Tasks[0]);
            Assert.Equal(0, service.Book.Tasks[0].Fresh);
            var sent = Assert.Single(server.Sent);
            Assert.Equal(("a/seen", 12), (sent.Path, sent.Body.GetProperty("n").GetInt32()));
        }

        [Fact]
        public async Task Talk_TheWordsWaitWithTheirTask_AndAreSentOnce()
        {
            var server = new Fake(Book(With(Of("a"), 0, Said(10, "Дякую", mine: true)), Of("b"), Of("done", done: DateTime.UtcNow)) with { CanSay = true });
            using var client = server.Client();
            var page = new TasksViewModel(new ServerTasksService(() => client), _ => [], () => { });
            await page.LoadAsync();
            TaskRow Row(string id) => page.Items.OfType<TaskRow>().First(row => row.Text == id);
            Assert.Equal(("1", true, true), (Row("a").TalkText, Row("a").LastWord.EndsWith(": Дякую"), Row("a").CanWrite));
            Assert.Equal((false, true), (Row("done").CanWrite, Row("done").IsClosed));
            page.Chosen = Row("a");
            page.Word = "   ";
            page.SayCommand.Execute(null);
            page.Word = " Буду о другій ";
            page.Chosen = Row("b");
            Assert.Equal("", page.Word);
            page.Chosen = Row("a");
            server.Fails = HttpStatusCode.ServiceUnavailable;
            page.SayCommand.Execute(null);
            await Until(() => server.Sent.Count == 1);
            await Task.Delay(50);
            Assert.Equal(" Буду о другій ", page.Word);
            server.Fails = null;
            page.SayCommand.Execute(null);
            await Until(() => page.Word.Length == 0);
            Assert.Equal(["a/say", "a/say"], server.Sent.Select(it => it.Path));
            Assert.Single(server.Sent.Select(it => it.Body.GetProperty("id").GetString()).Distinct());
            Assert.Equal("Буду о другій", server.Sent[1].Body.GetProperty("text").GetString());
            page.UnsayCommand.Execute(Row("a").Talk.First(said => said.IsEvent)); // stays
            page.UnsayCommand.Execute(Row("a").Talk.First(said => said.CanDelete));
            await Until(() => server.Sent.Count == 3);
            Assert.Equal("a/unsay", server.Sent[2].Path);
            page.Cleanup();
        }

        [Fact]
        public async Task Correction_StaysOpenUntilItIsSaved_AndNeverGoesOverSomebodyElse()
        {
            var server = new Fake(Book(Of("a") with { Edits = [new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 2, "Olena")] }, Of("theirs", by: 2, canDelete: false), Of("done", done: DateTime.UtcNow)) with { CanCorrect = true });
            using var client = server.Client();
            var page = new TasksViewModel(new ServerTasksService(() => client), _ => [], () => { });
            await page.LoadAsync();
            TaskRow Row(string id) => page.Items.OfType<TaskRow>().First(row => row.Task.Id == id);
            Assert.Equal((true, false, false), (Row("a").CanCorrect, Row("theirs").CanCorrect, Row("done").CanCorrect));
            Assert.Equal(["added", "text"], Row("a").Talk.Select(said => said.Line.Kind));
            page.CorrectCommand.Execute(Row("theirs"));
            Assert.False(page.IsCorrecting);
            page.CorrectCommand.Execute(Row("a"));
            Assert.Equal(("a", false), (page.Correction, page.CanSaveCorrection));
            page.Correction = "  ";
            Assert.False(page.CanSaveCorrection);
            page.Correction = " mine ";
            server.Book = Book(Of("a") with { Text = "theirs now" }) with { CanCorrect = true };
            server.Fails = HttpStatusCode.Conflict;
            server.FailsOnlyChanges = true;
            page.CorrectNowCommand.Execute(null);
            await Until(() => page.HasCorrectionProblem);
            Assert.Equal((" mine ", true), (page.Correction, page.CanSaveCorrection));
            server.Fails = null;
            page.CorrectNowCommand.Execute(null);
            await Until(() => !page.IsCorrecting);
            Assert.Equal([("mine", "a"), ("mine", "theirs now")], server.Sent.Select(it => (it.Body.GetProperty("text").GetString()!, it.Body.GetProperty("textWas").GetString()!)));
            server.Book = Book(Of("a"));
            await page.LoadAsync();
            Assert.False(Row("a").CanCorrect); // an older server
            page.Cleanup();
        }

        [Fact]
        public async Task NewTask_IsAddedOnce_WhenTheAnswerWasLost()
        {
            var server = new Fake(Book());
            using var client = server.Client();
            var service = new ServerTasksService(() => client);
            await service.LoadAsync();
            var isClosed = false;
            var form = new NewTaskViewModel(service, service.Book!, "", _ => [new("Beta a.s.", "7", "Novák Petr")], () => isClosed = true);
            form.Text = "  ";
            Assert.False(form.CanAdd);
            form.Text = " Забрати візу ";
            form.OpenFirmsCommand.Execute(null);
            await Until(() => { form.ChoiceSearch = ""; form.ChoiceSearch = "nov"; return form.Choices.Any(choice => choice.IsWorker); });
            form.ChooseCommand.Execute(form.Choices[0]); // a header
            Assert.False(form.HasFirm);
            form.ChooseCommand.Execute(form.Choices.First(choice => choice.IsWorker));
            Assert.Equal(("Beta a.s.", "Novák Petr", false), (form.Firm, form.Worker, form.IsChoicePanelOpen));

            server.Fails = HttpStatusCode.ServiceUnavailable;
            await form.AddAsync();
            Assert.True(form.Problem.Length > 0 && form.CanAdd && !isClosed);
            server.Fails = null;
            await form.AddAsync();
            Assert.True(isClosed);
            var (first, second) = (server.Sent[0].Body, server.Sent[1].Body);
            Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
            Assert.Equal(("Забрати візу", "7", 1), (second.GetProperty("text").GetString(), second.GetProperty("personId").GetString(), second.GetProperty("people")[0].GetInt32()));
        }

        [Fact]
        public void Tile_KeepsItsPlace_WhenOthersAreMovedInFolderMode()
        {
            Assert.Equal(["b", "tasks", "a"], HomeCardOrder.Keep(["a", "tasks", "b"], ["b", "a"]));
            Assert.Equal(["a", "tasks"], HomeCardOrder.Keep(["b", "c", "d", "tasks"], ["a"]));
            Assert.Equal(["b", "a"], HomeCardOrder.Keep(["a", "b"], ["b", "a"]));
            Assert.Equal(["a"], HomeCardOrder.Keep(null, ["a"]));
            Assert.False(ServerTasksService.IsThere); // no server, no tile
        }

        [Fact]
        public void Texts_AreThereInAllLanguages()
        {
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var texts = new[] { "uk", "cs", "en", "ru" }.Select(language => XDocument.Load(Path.Combine(Root(), "Win11DesktopApp", "Resources", "Languages", $"Strings.{language}.xaml")).Root!.Elements()
                .Where(text => (string?)text.Attribute(x + "Key") is { } key && (key.StartsWith("Tk", StringComparison.Ordinal) || key == "BtnTasks")).ToDictionary(text => (string)text.Attribute(x + "Key")!, text => text.Value)).ToList();
            var used = Directory.GetFiles(Path.Combine(Root(), "Win11DesktopApp"), "*Task*", SearchOption.AllDirectories).Where(file => file.EndsWith(".xaml", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal))
                .Where(file => !file.Contains(@"\obj\") && !file.Contains(@"\bin\"))
                .SelectMany(file => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"[""\s](Tk[A-Z]\w*)[""}]").Select(match => match.Groups[1].Value)).Where(key => key != "TkPart_").Distinct().ToList();
            Assert.NotEmpty(used);
            foreach (var language in texts)
            {
                Assert.Equal(texts[0].Keys.Order(), language.Keys.Order());
                Assert.Empty(used.Except(language.Keys));
                Assert.All(texts[0], text => Assert.Equal(text.Value.Count(letter => letter == '{'), language[text.Key].Count(letter => letter == '{')));
            }
        }

        private static string Root()
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (!Directory.Exists(Path.Combine(folder!.FullName, "Win11DesktopApp", "Resources")))
                folder = folder.Parent;
            return folder.FullName;
        }

        private static async Task Until(Func<bool> isSo)
        {
            for (var i = 0; i < 200 && !isSo(); i++)
                await Task.Delay(20);
            Assert.True(isSo());
        }

        private sealed class Fake(TaskBook book) : HttpMessageHandler
        {
            public TaskBook Book = book;
            private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
            public int Reads;
            public HttpStatusCode? Fails;
            public bool FailsOnlyChanges;
            public List<(string Path, JsonElement Body)> Sent { get; } = [];
            public AgencyServerClient Client() => new(new Uri("http://server.test"), this);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                if (request.Method == HttpMethod.Get)
                    Interlocked.Increment(ref Reads);
                else
                    Sent.Add((request.RequestUri!.AbsolutePath.Replace("/api/tasks", "").TrimStart('/'), request.Content == null ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancel)).RootElement));
                var answer = request.Method == HttpMethod.Get ? JsonSerializer.Serialize(Book, Json) : """{"id":"x","undo":"key"}""";
                return new HttpResponseMessage(FailsOnlyChanges && request.Method == HttpMethod.Get ? HttpStatusCode.OK : Fails ?? HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
        }
    }
}
