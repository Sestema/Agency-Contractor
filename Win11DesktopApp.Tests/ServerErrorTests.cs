using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Tests
{
    public class ServerErrorTests
    {
        private static readonly TimeSpan Never = TimeSpan.FromHours(1);

        [Fact]
        public async Task Error_GoesToTheServer_WithoutItsMessage()
        {
            var sent = new List<string>();
            using var client = Client(request => Remember(request, sent));
            var sender = new ServerErrorSender(() => client, Never);
            sender.Take("ReportViewModel.LoadReportData (Novák s.r.o.)", Thrown(() => throw new InvalidOperationException("Oksana 12345", new IOException(@"C:\Olena\pas.pdf"))));
            sender.Take("Texts.Only", null);
            await sender.SendAsync();

            var all = JsonDocument.Parse(Assert.Single(sent)).RootElement.EnumerateArray().ToList();
            Assert.Equal("ReportViewModel.LoadReportData", all[0].GetProperty("place").GetString());
            Assert.Equal("InvalidOperationException (0x80131509) < IOException (0x80131620)", all[0].GetProperty("text").GetString());
            Assert.Contains("ServerErrorTests", all[0].GetProperty("trace").GetString());
            Assert.StartsWith("Windows 10.", all[0].GetProperty("system").GetString());
            Assert.Equal(("Texts.Only", "Error"), (all[1].GetProperty("place").GetString(), all[1].GetProperty("text").GetString()));
            foreach (var secret in new[] { "Oksana", "12345", "Olena", "pdf", "Nov" })
                Assert.DoesNotContain(secret, sent[0]);
            await sender.SendAsync();
            Assert.Single(sent); // nothing is sent twice
        }

        [Fact]
        public async Task SameError_IsOneWithACount_AndTheSameExceptionCountsOnce()
        {
            var sent = new List<string>();
            using var client = Client(request => Remember(request, sent));
            var sender = new ServerErrorSender(() => client, Never);
            for (var i = 0; i < 3; i++)
            {
                var error = new InvalidOperationException("number " + i);
                sender.Take("A.B", error);
                sender.Take("ErrorHandler", error);
            }
            for (var i = 0; i < 50; i++)
                sender.Take("Many" + i, new InvalidOperationException());
            await sender.SendAsync();
            var all = JsonDocument.Parse(sent[0]).RootElement;
            Assert.Equal((ServerErrorSender.Most, 3), (all.GetArrayLength(), all[0].GetProperty("count").GetInt32()));
        }

        [Fact]
        public async Task WithAFolder_AndWithoutInternet_NothingIsWritten()
        {
            new ServerErrorSender(() => null, Never).Take("A.B", new IOException());
            Assert.True(ServerErrorSender.IsOrdinary(new IOException("x", new AgencyServerException("ServerErrorNoConnection"))));
            Assert.True(ServerErrorSender.IsOrdinary(new TaskCanceledException()));
            Assert.True(ServerErrorSender.IsOrdinary(new AgencyServerException(AgencyServerException.LoginNeededKey)));
            Assert.False(ServerErrorSender.IsOrdinary(new AgencyServerException("ServerErrorOther")));

            var asked = 0;
            using var client = Client(_ => { asked++; return Answer("{}"); });
            var sender = new ServerErrorSender(() => client, Never);
            sender.Take("A.B", new HttpRequestException());
            await sender.SendAsync();
            Assert.Equal(0, asked);
        }

        [Fact]
        public async Task WithoutConnection_ItWaits_AndAnOlderServerIsLeftAlone()
        {
            var status = HttpStatusCode.BadGateway;
            var asked = 0;
            using var client = Client(_ => { asked++; return new HttpResponseMessage(status) { Content = new StringContent("{}") }; });
            var sender = new ServerErrorSender(() => client, Never);
            sender.Take("A.B", new IOException());
            await sender.SendAsync();
            status = HttpStatusCode.NotFound;
            await sender.SendAsync(); // the same one again
            Assert.Equal(2, asked);
            sender.Take("A.C", new IOException());
            await sender.SendAsync();
            Assert.Equal(2, asked);
        }

        [Fact]
        public async Task Error_IsSentByItself()
        {
            var sent = new TaskCompletionSource();
            using var client = Client(_ => { sent.TrySetResult(); return Answer("{}"); });
            new ServerErrorSender(() => client, TimeSpan.FromMilliseconds(10)).Take("A.B", new IOException());
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public void Trace_HasTheMethods_AlsoOfAsyncOnes()
        {
            var trace = ServerErrorSender.TraceOf(Thrown(() => FailLaterAsync().GetAwaiter().GetResult()));
            Assert.Contains("Win11DesktopApp.Tests.ServerErrorTests.FailLaterAsync", trace.Split('\n'));
            Assert.DoesNotContain("MoveNext", trace);
        }

        private const string List = """
            {"days":7,"now":"2026-12-26T10:00:00Z","errors":[
            {"id":5,"isPhone":true,"login":"iryna","device":"iPhone 17 Pro","system":"iOS 27.1","version":"0.5.1","place":"finance","text":"TypeError","trace":"a\nb","count":14,"firstAt":"2026-12-25T10:00:00Z","lastAt":"2026-12-26T09:00:00Z","isNew":true},
            {"id":4,"isPhone":false,"login":"admin","device":"PC-1","system":"","version":"0.2.31","place":"A.B","text":"IOException","trace":"","count":1,"firstAt":"2026-12-24T10:00:00Z","lastAt":"2026-12-24T10:00:00Z","isNew":false}]}
            """;

        [Fact]
        public async Task List_IsShown_MarkedAsSeen_CopiedAndCleared()
        {
            var asked = new List<string>();
            string copied = "";
            ServerErrorLine[] shown = [];
            using var client = Client(request =>
            {
                asked.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {request.Content?.ReadAsStringAsync().Result}".Trim());
                return Answer(request.Method == HttpMethod.Get ? List : "{}");
            });
            var mayClear = false;
            var errors = new ServerErrorsViewModel(() => client, () => mayClear, text => copied = text, it => shown = [.. it.Lines]);
            Assert.False(errors.IsAvailable);
            await errors.RefreshAsync();
            Assert.True(errors.IsAvailable && errors.HasNew);

            await errors.OpenAsync();
            Assert.Equal("POST /api/errors/seen [5]", asked[^1]);
            Assert.Equal(("×14", "iryna · iPhone 17 Pro · 0.5.1", true), (shown[0].Times, shown[0].Who, shown[0].IsNew));
            Assert.Equal(("A.B", ""), (shown[1].Title, shown[1].Times));
            Assert.False(errors.HasNew);

            errors.CopyCommand.Execute(null);
            Assert.Contains("iPhone | iPhone 17 Pro | iOS 27.1 | 0.5.1 | iryna\r\nfinance: TypeError\r\na\r\nb\r\n\r\n", copied);
            await errors.ClearAsync();
            Assert.True(errors.HasLines); // changed their mind
            mayClear = true;
            await errors.ClearAsync();
            Assert.Equal(("POST /api/errors/clear", false), (asked[^1], errors.HasLines));
        }

        [Fact]
        public async Task OlderServer_HasNoList()
        {
            using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
            var errors = new ServerErrorsViewModel(() => client);
            await errors.RefreshAsync();
            Assert.False(errors.IsAvailable);
        }

        [Fact]
        public void Right_IsATickOfItsOwn_AndOnlyWithAServerThatKnowsIt()
        {
            using var client = Client(_ => Answer("{}"));
            foreach (var knows in new[] { false, true })
            {
                var person = new PhonePersonViewModel(client, new ServerPhoneList([], [], "", DateTime.UtcNow, Pcs: true, Errors: knows), [], "http://server.test", null, null);
                person.Roles.First(role => role.Id == "all").IsChosen = true;
                var tick = person.Rights.SelectMany(group => group.Children).FirstOrDefault(it => it.Id == ServerPerson.SeeErrors);
                Assert.Equal(knows ? false : null, tick?.IsChosen);
            }
        }

        private static async Task FailLaterAsync()
        {
            await Task.Yield();
            throw new IOException();
        }

        private static Exception Thrown(Action what) => Record.Exception(what)!;

        private static HttpResponseMessage Remember(HttpRequestMessage request, List<string> sent)
        {
            sent.Add(request.Content!.ReadAsStringAsync().Result);
            return Answer("{}");
        }

        private static HttpResponseMessage Answer(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

        private static AgencyServerClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer) => new(new Uri("http://server.test"), new Handler(answer));

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(answer(request));
        }
    }
}
