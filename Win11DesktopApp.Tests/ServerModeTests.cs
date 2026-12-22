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
                run.UseServerRoot(Path.Combine(ServerWorkspace.BasePath, "Test"));
                await run.SaveSettingsImmediate();

                run = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.Equal(string.Empty, run.Settings.RootFolderPath);
                Assert.Equal(workspace, run.Settings.FolderBeforeServer);

                run.LeaveServerAtStartup();
                Assert.False(run.IsServerMode);
                Assert.True(run.Settings.UseServer); // only this run: the next start asks again
                Assert.Equal(workspace, run.Settings.RootFolderPath);
                Assert.True(run.Settings.ShowStatPaid);

                run.UseServerRoot(Path.Combine(ServerWorkspace.BasePath, "Test"));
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

        private static HttpResponseMessage Answer(string text) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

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
