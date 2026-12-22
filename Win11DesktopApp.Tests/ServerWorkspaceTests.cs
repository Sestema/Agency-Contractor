using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml.Packaging;
using Npgsql;
using Win11DesktopApp.Services;
using Win11DesktopApp.ViewModels;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Win11DesktopApp.Tests
{
    // The connection is one for the whole program, so no other test may run at the same time.
    [CollectionDefinition("ServerWorkspace", DisableParallelization = true)]
    public class ServerWorkspaceCollection;

    [Collection("ServerWorkspace")]
    public sealed class ServerWorkspaceTests : IDisposable
    {
        private readonly FakeServer _server = new();

        public void Dispose()
        {
            ServerWorkspace.Close();
            _server.Dispose();
        }

        private async Task<ServerSession> OpenAsync()
        {
            var session = await ServerSession.OpenAsync(new AgencyServerClient(_server.Address), "owner", "x");
            ServerWorkspace.Open(session);
            return session;
        }

        [Fact]
        public async Task Folder_IsOpenedOnTheServer_NotCopied()
        {
            _server.Files["Firma/Працівники/Test One/Pas.pdf"] = [1];
            var session = await OpenAsync();
            var person = Path.Combine(session.Root, "Firma", "Працівники", "Test One");

            Assert.EndsWith(@"\dav\abc\Firma\Працівники\Test One", await session.ExplorerPathAsync(person));
            // This folder is made only with the first document.
            Assert.EndsWith(@"\dav\abc\Firma\Працівники\Test One", await session.ExplorerPathAsync(Path.Combine(person, "CustomDocs")));
            Assert.EndsWith(@"\dav\abc", await session.ExplorerPathAsync(session.Root));
            Assert.False(System.IO.Directory.Exists(ServerWorkspace.TempFolder));
        }

        [Theory]
        [InlineData("http://192.168.0.110:8088/", @"\\192.168.0.110@8088\dav\k\A b\c")]
        [InlineData("https://nas.example.com/", @"\\nas.example.com@SSL\dav\k\A b\c")]
        [InlineData("https://nas.example.com:8443/", @"\\nas.example.com@SSL@8443\dav\k\A b\c")]
        public void NetworkPath_IsTheOneWindowsUnderstands(string server, string expected) =>
            Assert.Equal(expected, ServerExplorer.NetworkPath(new Uri(server), "dav/k", "A b/c"));

        [Fact]
        public async Task FilesOfTheServer_AreReadLikeAFolder()
        {
            _server.Files["companies.json"] = "\uFEFF{\"a\":1}"u8.ToArray();
            _server.Files["Firma/Працівники/Test One/profile.json"] = "{}"u8.ToArray();
            _server.Files["Firma/Працівники/Test One/Pas.PDF"] = [1, 2, 3];
            var root = (await OpenAsync()).Root;
            var person = Path.Combine(root, "Firma", "Працівники", "Test One");

            Assert.Equal("Test server", Path.GetFileName(root));
            Assert.False(System.IO.Directory.Exists(root)); // nothing on this PC
            Assert.True(WorkspaceDirectory.Exists(root));
            Assert.True(WorkspaceDirectory.Exists(person + "\\"));
            Assert.False(WorkspaceDirectory.Exists(Path.Combine(root, "Other")));
            Assert.False(WorkspaceDirectory.Exists(root + " copy"));
            Assert.True(WorkspaceFile.Exists(Path.Combine(root, "FIRMA", "..", "Companies.json")));
            Assert.Equal("{\"a\":1}", WorkspaceFile.ReadAllText(Path.Combine(root, "companies.json")));
            Assert.Equal([1, 2, 3], WorkspaceFile.ReadAllBytes(Path.Combine(person, "pas.pdf")));
            Assert.Equal([Path.Combine(person, "Pas.PDF")], WorkspaceDirectory.GetFiles(person, "*.pdf"));
            Assert.Equal([Path.Combine(root, "Firma")], WorkspaceDirectory.GetDirectories(root));
            Assert.Equal(3, WorkspaceDirectory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            Assert.Equal(3, new WorkspaceFileInfo(Path.Combine(person, "Pas.PDF")).Length);
            Assert.Equal(FakeServer.Time, WorkspaceFile.GetLastWriteTimeUtc(Path.Combine(person, "Pas.PDF")));
            Assert.Throws<FileNotFoundException>(() => WorkspaceFile.ReadAllText(Path.Combine(root, "none.json")));
            Assert.Throws<DirectoryNotFoundException>(() => WorkspaceDirectory.GetFiles(Path.Combine(root, "none")));
        }

        [Fact]
        public async Task NothingOnTheServer_CanBeChanged()
        {
            _server.Files["a/x.json"] = "{}"u8.ToArray();
            var root = (await OpenAsync()).Root;
            var file = Path.Combine(root, "a", "x.json");
            var folder = Path.Combine(root, "a");
            var local = Path.GetTempFileName();
            try
            {
                Assert.True(PolicyService.IsReadOnlyMode);
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceFile.WriteAllText(file, "1"));
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceFile.Delete(file));
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceFile.Copy(local, file, true));
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceFile.Move(file, local, true));
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceDirectory.Delete(folder, true));
                Assert.Throws<ServerViewOnlyException>(() => WorkspaceDirectory.Move(folder, folder + "2"));
                Assert.Throws<ServerViewOnlyException>(() => new WorkspaceFileStream(file, FileMode.Create));
                Assert.ThrowsAny<IOException>(() => SafeFileService.WriteTextAtomic(file, "1"));
                WorkspaceDirectory.CreateDirectory(Path.Combine(root, "new"));
                Assert.False(WorkspaceDirectory.Exists(Path.Combine(root, "new")));
                Assert.Equal("{}", WorkspaceFile.ReadAllText(file));
                Assert.Empty(_server.Writes);

                WorkspaceFile.Copy(file, local, true); // taking a file from the server is allowed
                Assert.Equal("{}", System.IO.File.ReadAllText(local));
            }
            finally
            {
                System.IO.File.Delete(local);
            }
        }

        [Fact]
        public async Task ChangedFile_IsReadAnew_AndTemporaryCopiesDisappear()
        {
            _server.Files["a.json"] = "1"u8.ToArray();
            _server.Files["d/b.pdf"] = [1];
            var session = await OpenAsync();
            var json = Path.Combine(session.Root, "a.json");
            var pdf = Path.Combine(session.Root, "d", "b.pdf");
            var firstCopy = ServerWorkspace.LocalPath(pdf);
            Assert.Equal(firstCopy, ServerWorkspace.LocalPath(pdf));
            Assert.Throws<UnauthorizedAccessException>(() => System.IO.File.WriteAllText(firstCopy, "x"));
            Assert.Throws<FileNotFoundException>(() => ServerWorkspace.LocalPath(Path.Combine(session.Root, "d"))); // folders are never copied

            _server.Files["a.json"] = "22"u8.ToArray();
            _server.Files["d/b.pdf"] = [1, 2];
            Assert.True(await session.Files.RefreshAsync());
            Assert.False(await session.Files.RefreshAsync());

            Assert.Equal("22", WorkspaceFile.ReadAllText(json));
            Assert.Equal([1, 2], System.IO.File.ReadAllBytes(ServerWorkspace.LocalPath(pdf)));

            var temp = ServerWorkspace.TempFolder;
            Assert.True(System.IO.Directory.Exists(temp));
            ServerWorkspace.Close();
            Assert.False(System.IO.Directory.Exists(temp));
            Assert.Throws<IOException>(() => WorkspaceFile.Exists(json));
        }

        [Fact]
        public async Task Database_IsTheOneOfTheServer_AndOwnSettingsStay()
        {
            var settings = new AppSettingsService.AppSettings { PostgresHost = "my-pc", PostgresDatabase = "mine" };
            Assert.False(AppDataStorageFactory.IsPostgresEnabled(settings));

            await OpenAsync();
            Assert.True(AppDataStorageFactory.IsPostgresEnabled(settings));
            var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionFactory.BuildConnectionStringFromSettings(settings));
            Assert.Equal(("127.0.0.1", "agency_app", "agency_program"), (builder.Host, builder.Database, builder.Username));
            Assert.Equal("my-pc", settings.PostgresHost);

            // Bytes go through the web connection both ways, whole and in order.
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, builder.Port);
            var stream = tcp.GetStream();
            var sent = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray();
            var writing = stream.WriteAsync(sent).AsTask();
            var received = new byte[sent.Length];
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await stream.ReadExactlyAsync(received, limit.Token);
            await writing;
            Assert.Equal(sent, received);

            ServerWorkspace.Close();
            Assert.False(AppDataStorageFactory.IsPostgresEnabled(settings));
            Assert.Equal("my-pc", new NpgsqlConnectionStringBuilder(PostgresConnectionFactory.BuildConnectionStringFromSettings(settings)).Host);
        }

        [Fact]
        public async Task LostConnection_IsToldOnce_AndComesBack()
        {
            _server.Files["b.pdf"] = [1];
            var session = await OpenAsync();
            var problems = new ConcurrentQueue<string>();
            session.ProblemFound += problems.Enqueue;
            var file = Path.Combine(session.Root, "b.pdf");

            _server.SessionEnded = true;
            Assert.ThrowsAny<IOException>(() => WorkspaceFile.ReadAllBytes(file));
            Assert.ThrowsAny<IOException>(() => WorkspaceFile.ReadAllBytes(file));
            Assert.Equal(["ServerErrorSessionEnded"], problems);

            var viewModel = new ServerSignInViewModel(Settings(out var directory), session, problems.First(), new RelayCommand(_ => { }));
            var finished = false;
            viewModel.Finished += () => finished = true;
            Assert.True(viewModel.NeedsPassword);
            await viewModel.RetryQuietlyAsync();
            Assert.False(finished); // a password must be typed

            viewModel.Login = "owner";
            viewModel.Password = "x";
            viewModel.ContinueCommand.Execute(null);
            for (var i = 0; i < 200 && !finished; i++)
                await Task.Delay(20);
            Assert.True(finished);
            Assert.Equal(string.Empty, viewModel.Password);
            Assert.Equal([1], WorkspaceFile.ReadAllBytes(file));
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task WrongPassword_DoesNotOpenAnything()
        {
            var settings = Settings(out var directory);
            settings.Settings.ServerAddress = _server.Address.ToString();
            var viewModel = new ServerSignInViewModel(settings) { Login = "owner", Password = "wrong" };
            viewModel.ContinueCommand.Execute(null);
            for (var i = 0; i < 200 && viewModel.Error.Length == 0; i++)
                await Task.Delay(20);
            Assert.Equal("ServerErrorWrongPassword", viewModel.Error);
            Assert.Null(viewModel.Session);
            System.IO.Directory.Delete(directory, true);
        }

        private async Task<string> OpenWritableAsync()
        {
            _server.CanWrite = true;
            return (await OpenAsync()).Root;
        }

        private string? Text(string name) => _server.Files.TryGetValue(name, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

        [Fact]
        public async Task EveryWayOfWriting_ReachesTheServer_AndIsSeenAtOnce()
        {
            _server.Files["Firm/old.txt"] = "old"u8.ToArray();
            var root = await OpenWritableAsync();
            string At(string name) => Path.Combine(root, name);
            Assert.False(PolicyService.IsReadOnlyMode);

            WorkspaceFile.WriteAllText(At(@"Firm\a.txt"), "1");
            WorkspaceFile.AppendAllText(At(@"Firm\a.txt"), "2");
            Assert.Equal("12", Text("Firm/a.txt"));
            Assert.Equal("12", WorkspaceFile.ReadAllText(At(@"Firm\a.txt")));

            WorkspaceFile.Copy(At(@"Firm\a.txt"), At(@"Firm\b.txt"));
            Assert.ThrowsAny<IOException>(() => WorkspaceFile.Copy(At(@"Firm\a.txt"), At(@"Firm\b.txt")));
            WorkspaceFile.Move(At(@"Firm\b.txt"), At(@"Firm\c.txt"));
            Assert.False(WorkspaceFile.Exists(At(@"Firm\b.txt")));
            WorkspaceFile.Delete(At(@"Firm\c.txt"));
            WorkspaceFile.Delete(At(@"Firm\c.txt")); // deleting nothing is not an error
            Assert.Equal(["Firm/a.txt", "Firm/old.txt"], _server.Files.Keys.Order());

            // The name on the server keeps its letters, although Windows does not see the difference.
            WorkspaceFile.WriteAllText(At(@"FIRM\OLD.txt"), "new");
            Assert.Equal("new", Text("Firm/old.txt"));

            WorkspaceDirectory.CreateDirectory(At("Empty"));
            Assert.True(WorkspaceDirectory.Exists(At("Empty")));
            WorkspaceDirectory.Move(At("Firm"), At("Renamed"));
            Assert.False(WorkspaceDirectory.Exists(At("Firm")));
            Assert.Equal(2, WorkspaceDirectory.GetFiles(At("Renamed")).Length);
            WorkspaceDirectory.Delete(At("Renamed"), true);
            Assert.False(WorkspaceDirectory.Exists(At("Renamed")));
            Assert.Empty(_server.Files);

            // Files of the folder mode are not made on the server.
            WorkspaceDirectory.CreateDirectory(At(@"SQLite\Locks"));
            Assert.Empty(_server.Writes);

            var local = Path.GetTempFileName();
            System.IO.File.WriteAllText(local, "scan");
            WorkspaceFile.Move(local, At(@"New\scan.pdf"), true);
            Assert.Equal("scan", Text("New/scan.pdf"));
            Assert.False(System.IO.File.Exists(local));
        }

        [Fact]
        public async Task Streams_SaveOnce_WhenTheyAreClosed()
        {
            _server.Files["a.txt"] = "12345"u8.ToArray();
            var file = Path.Combine(await OpenWritableAsync(), "a.txt");

            using (var stream = new WorkspaceFileStream(file, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = 4;
                stream.WriteByte((byte)'!');
                Assert.Equal("12345", Text("a.txt"));
            }
            Assert.Equal("1234!", Text("a.txt"));

            await using (var stream = new WorkspaceFileStream(file, FileMode.Create))
                await stream.WriteAsync("new"u8.ToArray());
            Assert.Equal("new", Text("a.txt"));

            Assert.ThrowsAny<IOException>(() => new WorkspaceFileStream(file, FileMode.CreateNew));
            Assert.Throws<FileNotFoundException>(() => new WorkspaceFileStream(file + "x", FileMode.Open, FileAccess.ReadWrite));
            Assert.Equal("new", Text("a.txt"));

            var made = ServerWorkspace.MakeFile(file, temp =>
            {
                System.IO.File.WriteAllText(temp + ".pdf", "pdf");
                return temp + ".pdf";
            });
            Assert.Equal(file + ".pdf", made);
            Assert.Equal("pdf", Text("a.txt.pdf"));
        }

        [Fact]
        public async Task Documents_AreMadeOnTheServer_AndMadeAgainAfterAChangeInWord()
        {
            byte[] Word(string text)
            {
                using var stream = new System.IO.MemoryStream();
                using (var document = WordprocessingDocument.Create(stream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
                    document.AddMainDocumentPart().Document = new W.Document(new W.Body(new W.Paragraph(new W.Run(new W.Text(text)))));
                return stream.ToArray();
            }
            byte[] Excel(string text)
            {
                using var stream = new System.IO.MemoryStream();
                using var book = new ClosedXML.Excel.XLWorkbook();
                book.AddWorksheet("A").Cell(1, 1).Value = text;
                book.SaveAs(stream);
                return stream.ToArray();
            }
            string WordText(string name)
            {
                using var document = WordprocessingDocument.Open(new System.IO.MemoryStream(_server.Files[name]), false);
                return document.MainDocumentPart!.Document!.Body!.InnerText;
            }

            _server.Files["Firm/T/t.docx"] = Word("Name ${N}");
            _server.Files["Firm/T/t.xlsx"] = Excel("Name ${N}");
            _server.Files["Firm/T/t.pdf"] = "%PDF-1.4 test"u8.ToArray();
            _server.Files["Firm/P/passport.pdf"] = "scan"u8.ToArray();
            _server.Files["Firm/P/employee.json"] = "{}"u8.ToArray();
            var root = await OpenWritableAsync();
            var templates = Path.Combine(root, "Firm", "T");
            var person = Path.Combine(root, "Firm", "P");
            var tags = new Dictionary<string, string> { ["N"] = "Test" };
            var service = new DocumentGenerationService();

            service.GeneratePreparedDocx(templates, Path.Combine(templates, "t.docx"), Path.Combine(person, "a.docx"), tags);
            service.GenerateXlsx(Path.Combine(templates, "t.xlsx"), Path.Combine(person, "a.xlsx"), tags);
            service.GeneratePdf(Path.Combine(templates, "t.pdf"), Path.Combine(person, "a.pdf"), tags);
            Assert.Equal("Name Test", WordText("Firm/P/a.docx"));
            using (var book = new ClosedXML.Excel.XLWorkbook(new System.IO.MemoryStream(_server.Files["Firm/P/a.xlsx"])))
                Assert.Equal("Name Test", book.Worksheet(1).Cell(1, 1).GetString());
            Assert.Equal(_server.Files["Firm/T/t.pdf"], _server.Files["Firm/P/a.pdf"]);

            // Changed in Word on the server, which this program has not noticed yet. Making it again is no conflict.
            _server.Put("Firm/P/a.docx", Word("changed by hand"));
            tags["N"] = "Again";
            service.GeneratePreparedDocx(templates, Path.Combine(templates, "t.docx"), Path.Combine(person, "a.docx"), tags);
            Assert.Equal("Name Again", WordText("Firm/P/a.docx"));

            _server.Files["Firm/P/~$a.docx"] = [1];
            await ServerWorkspace.Files.RefreshAsync();
            var made = EmployeeDetailsViewModel.FindMadeDocuments(person, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Passport.pdf" });
            Assert.Equal(["a.docx", "a.pdf", "a.xlsx"], made.Select(document => document.Name).Order());

            // The button that saves to this PC.
            var pc = System.IO.Directory.CreateTempSubdirectory("server-workspace-").FullName;
            var copy = System.IO.Path.Combine(pc, "copy.docx");
            WorkspaceFile.Copy(made.First(document => document.Name == "a.docx").Path, copy, overwrite: true);
            Assert.Equal(_server.Files["Firm/P/a.docx"], System.IO.File.ReadAllBytes(copy));
            System.IO.File.WriteAllText(copy, "free to change"); // not read-only
            System.IO.Directory.Delete(pc, true);
            Assert.False(System.IO.Directory.Exists(ServerWorkspace.BasePath));
        }

        [Fact]
        public async Task Invoice_IsMadeOnTheServer()
        {
            PdfSharp.Fonts.GlobalFontSettings.UseWindowsFontsUnderWindows = true; // the program sets its own fonts at the start
            var root = await OpenWritableAsync();
            var settings = Settings(out var directory);
            settings.Settings.RootFolderPath = root;
            var storage = new Win11DesktopApp.Invoices.Services.InvoiceStorageService(new FolderService(settings), settings);
            var document = new Win11DesktopApp.Invoices.Models.InvoiceDocument { Number = "TEST-1" };

            var render = new Win11DesktopApp.Invoices.Services.InvoicePdfRenderService(storage, new Win11DesktopApp.Invoices.Services.InvoiceQrPaymentService());
            var path = render.RenderPdf(document);
            render.RenderPdf(document);

            Assert.True(ServerWorkspace.IsServerPath(path));
            Assert.StartsWith("%PDF", Encoding.ASCII.GetString(_server.Files[ServerWorkspace.ToStored(path).Replace('\\', '/')], 0, 4));
            Assert.False(System.IO.Directory.Exists(ServerWorkspace.BasePath));
            System.IO.Directory.Delete(directory, true);
        }

        private sealed class Card
        {
            public string Name { get; set; } = string.Empty;
        }

        [Fact]
        public async Task ChangeOfSomebodyElse_IsNeverOverwritten()
        {
            _server.Files["card.json"] = """{"Name":"first"}"""u8.ToArray();
            var session = (await OpenWritableAsync(), ServerWorkspace.Files);
            var file = Path.Combine(session.Item1, "card.json");
            var card = SafeFileService.ReadJson<Card>(file)!;

            _server.Put("card.json", """{"Name":"theirs"}"""u8.ToArray());
            await session.Files.RefreshAsync();
            _ = SafeFileService.ReadJson<Card>(file); // a list on the screen reads the new one; the open card is still old

            card.Name = "mine";
            Assert.Throws<ServerChangedException>(() => SafeFileService.WriteJsonAtomic(file, card));
            Assert.Contains("theirs", Text("card.json"));

            var fresh = SafeFileService.ReadJson<Card>(file)!;
            Assert.Equal("theirs", fresh.Name);
            fresh.Name = "mine";
            SafeFileService.WriteJsonAtomic(file, fresh);
            fresh.Name = "mine 2"; // the same open card saves again
            SafeFileService.WriteJsonAtomic(file, fresh);
            Assert.Contains("mine 2", Text("card.json"));

            // Two people make a file with the same name.
            _server.Files["new.json"] = "1"u8.ToArray();
            Assert.Throws<ServerChangedException>(() => WorkspaceFile.WriteAllText(Path.Combine(session.Item1, "new.json"), "2"));
            Assert.Equal("1", Text("new.json"));

            // The server saved it, but its answer was lost: the same content again is not a conflict.
            _server.Put("card.json", "same"u8.ToArray());
            WorkspaceFile.WriteAllText(file, "same");
        }

        [Fact]
        public void Firms_OfTwoPeople_AreJoined_AndTheSameFirmIsRefused()
        {
            static Win11DesktopApp.Models.EmployerCompany Firm(Guid id, string name) => new() { Id = id, Name = name };
            var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var before = new Dictionary<Guid, Win11DesktopApp.Models.EmployerCompany> { [a] = Firm(a, "A"), [b] = Firm(b, "B") };
            DatabaseRoot Now() => new() { Companies = [before[a], Firm(b, "B changed"), Firm(c, "C of others")] };

            var now = Now();
            PersistenceService.ApplyUnlessChanged(now, new PendingCoreDatabaseChange { UpsertCompanies = [Firm(a, "A mine")] }, before);
            Assert.Equal(["A mine", "B changed", "C of others"], now.Companies.Select(firm => firm.Name));

            Assert.Throws<ServerChangedException>(() => PersistenceService.ApplyUnlessChanged(Now(), new PendingCoreDatabaseChange { UpsertCompanies = [Firm(b, "B mine")] }, before));
            Assert.Throws<ServerChangedException>(() => PersistenceService.ApplyUnlessChanged(Now(), new PendingCoreDatabaseChange { DeletedCompanyIds = [b] }, before));
            Assert.Throws<ServerChangedException>(() => PersistenceService.ApplyUnlessChanged(Now(), new PendingCoreDatabaseChange { UpsertCompanies = [Firm(c, "C")] }, before));
        }

        [Fact]
        public async Task StoredPaths_AreTheSameForEveryUser()
        {
            var folder = @"C:\Data\Firm";
            Assert.Equal((folder, folder), (ServerWorkspace.ToStored(folder), ServerWorkspace.FromStored(folder)));
            var root = await OpenWritableAsync();
            var path = Path.Combine(root, "Firm", "Employees", "X");
            Assert.Equal(@"Firm\Employees\X", ServerWorkspace.ToStored(path));
            Assert.Equal(path, ServerWorkspace.FromStored(@"Firm\Employees\X"));
            Assert.Equal(folder, ServerWorkspace.FromStored(folder));
        }

        private static async Task ContinueAsync(ServerSignInViewModel viewModel)
        {
            var finished = false;
            viewModel.Finished += () => finished = true;
            viewModel.ContinueCommand.Execute(null);
            for (var i = 0; i < 200 && !finished && viewModel.Error.Length == 0; i++)
                await Task.Delay(20);
        }

        [Fact]
        public async Task LoginAndPassword_AreChangedInTheProgram()
        {
            var settings = Settings(out _);
            settings.Settings.ServerLogin = "owner";
            settings.Settings.EncryptedServerPassword = LocalSecretProtection.Protect("old password");
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "old password");

            async Task<bool> Try(string old, string first, string second, string? login = null)
            {
                var finished = false;
                var form = new ServerPasswordViewModel(settings, client) { OldPassword = old, NewPassword = first, Repeated = second };
                if (login != null)
                    form.Login = login;
                form.Finished += () => finished = true;
                form.SaveCommand.Execute(null);
                for (var i = 0; i < 300 && !finished && form.Error.Length == 0; i++)
                    await Task.Delay(10);
                Assert.NotEqual(finished, form.Error.Length > 0);
                return finished;
            }

            Assert.False(await Try("old password", "short", "short"));
            Assert.False(await Try("old password", "new password", "new passwort"));
            Assert.False(await Try("old password", "old password", "old password"));
            Assert.False(await Try("not the old", "new password", "new password"));
            Assert.Equal("old password", _server.Password);
            Assert.Equal("old password", LocalSecretProtection.Unprotect(settings.Settings.EncryptedServerPassword));

            Assert.True(await Try("old password", "new password", "new password"));
            Assert.Equal("new password", _server.Password);
            Assert.Equal("new password", LocalSecretProtection.Unprotect(settings.Settings.EncryptedServerPassword)); // it was remembered

            Assert.False(await Try("new password", "", "")); // nothing to change
            Assert.False(await Try("new password", "", "", "my login"));
            Assert.False(await Try("new password", "", "", "hr"));
            Assert.Equal(("owner", "owner"), (_server.Login, settings.Settings.ServerLogin));

            Assert.True(await Try("new password", "", "", " agency ")); // only the login
            Assert.Equal(("agency", "new password"), (_server.Login, _server.Password));
            Assert.Equal("agency", settings.Settings.ServerLogin);
            Assert.Equal("new password", LocalSecretProtection.Unprotect(settings.Settings.EncryptedServerPassword));

            settings.Settings.EncryptedServerPassword = string.Empty;
            Assert.True(await Try("new password", "third password", "third password"));
            Assert.Empty(settings.Settings.EncryptedServerPassword); // nobody asked to remember it
        }

        [Fact]
        public async Task RememberedPassword_LeavesOnlyTheButton()
        {
            var settings = Settings(out var directory);
            settings.Settings.ServerAddress = _server.Address.ToString();

            var first = new ServerSignInViewModel(settings) { Login = "owner", Password = "secret-1" };
            await ContinueAsync(first);
            first.Session!.Dispose();
            Assert.Equal(string.Empty, settings.Settings.EncryptedServerPassword); // nobody asked for it

            var second = new ServerSignInViewModel(settings) { Password = "secret-1", RememberPassword = true };
            await ContinueAsync(second);
            second.Session!.Dispose();
            Assert.NotEmpty(settings.Settings.EncryptedServerPassword);
            Assert.DoesNotContain("secret-1", settings.Settings.EncryptedServerPassword);

            var third = new ServerSignInViewModel(settings);
            Assert.True(third.RememberPassword);
            Assert.True(third.ContinueCommand.CanExecute(null));
            await ContinueAsync(third);
            Assert.NotNull(third.Session);
            third.Session.Dispose();

            new ServerSignInViewModel(settings).RememberPassword = false;
            Assert.Equal(string.Empty, settings.Settings.EncryptedServerPassword);

            // A wrong one is not kept, or the program would send it at every start.
            settings.Settings.EncryptedServerPassword = LocalSecretProtection.Protect("wrong");
            var fourth = new ServerSignInViewModel(settings);
            await ContinueAsync(fourth);
            Assert.Equal((string.Empty, string.Empty), (fourth.Password, settings.Settings.EncryptedServerPassword));
            System.IO.Directory.Delete(directory, true);
        }

        private static AppSettingsService Settings(out string directory)
        {
            directory = System.IO.Directory.CreateTempSubdirectory("server-workspace-").FullName;
            return new AppSettingsService(directory, suppressStartupNotifications: true);
        }

        internal sealed class FakeServer : IDisposable
        {
            public static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            private readonly HttpListener _listener = new();
            public string Login { get; private set; } = "owner";
            public string Password { get; private set; } = "old password";

            public FakeServer()
            {
                using (var free = new TcpListener(IPAddress.Loopback, 0))
                {
                    free.Start();
                    Address = new Uri($"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}/");
                }
                _listener.Prefixes.Add(Address.ToString());
                _listener.Start();
                _ = ListenAsync();
            }

            public Uri Address { get; }
            public ConcurrentDictionary<string, byte[]> Files { get; } = new();
            public ConcurrentQueue<string> Writes { get; } = new();
            public bool SessionEnded { get; set; }
            public bool CanWrite { get; set; }
            /// <summary>Open in Word: it cannot be saved.</summary>
            public string? Locked { get; set; }
            private readonly ConcurrentDictionary<string, DateTime> _times = new();
            private readonly ConcurrentDictionary<string, bool> _folders = new(); // made on their own
            public DateTime TimeOf(string name) => _times.GetValueOrDefault(name, Time);

            /// <summary>Somebody else saves the file.</summary>
            public void Put(string name, byte[] bytes)
            {
                Files[name] = bytes;
                _times[name] = _times.GetValueOrDefault(name, Time).AddSeconds(1);
            }

            private object EntryOf(string name) => new { p = name, s = (long)Files[name].Length, t = TimeOf(name).Ticks };

            private (int, object?) Change(HttpListenerRequest request, byte[] body)
            {
                if (request.HttpMethod == "PUT")
                {
                    var name = request.QueryString["path"]!;
                    var exists = Files.TryGetValue(name, out var old);
                    var expected = request.QueryString["expected"];
                    if (expected == "none" && exists)
                        return (412, null);
                    if (expected is not null and not "none" && (!exists || expected != $"{old!.Length}.{TimeOf(name).Ticks}"))
                        return (409, null);
                    if (name == Locked)
                        return (423, null);
                    Put(name, request.QueryString["append"] == "true" ? [.. old ?? [], .. body] : body);
                    if (request.QueryString["changed"] is { } ticks)
                        _times[name] = new DateTime(long.Parse(ticks), DateTimeKind.Utc);
                    return (200, EntryOf(name));
                }

                using var change = JsonDocument.Parse(body);
                var path = change.RootElement.GetProperty("path").GetString()!;
                var inside = Files.Keys.Where(key => key == path || key.StartsWith(path + "/")).ToList();
                switch (change.RootElement.GetProperty("action").GetString())
                {
                    case "folder":
                        _folders[path] = true;
                        return (200, new { p = path, s = -1L, t = Time.Ticks });
                    case "delete":
                        _folders.TryRemove(path, out _);
                        inside.ForEach(key => Files.TryRemove(key, out _));
                        return (204, null);
                    case var action:
                        var target = change.RootElement.GetProperty("target").GetString()!;
                        if (Files.ContainsKey(target) && !change.RootElement.GetProperty("overwrite").GetBoolean())
                            return (412, null);
                        foreach (var key in inside)
                        {
                            Put(target + key[path.Length..], Files[key]);
                            if (action == "move")
                                Files.TryRemove(key, out _);
                        }
                        return (200, Files.ContainsKey(target) ? EntryOf(target) : new { p = target, s = -1L, t = Time.Ticks });
                }
            }

            private async Task ListenAsync()
            {
                try
                {
                    while (true)
                        _ = AnswerAsync(await _listener.GetContextAsync());
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                }
            }

            private async Task AnswerAsync(HttpListenerContext context)
            {
                try
                {
                    var request = context.Request;
                    var path = request.Url!.AbsolutePath;
                    if (path == "/api/login")
                    {
                        using var reader = new StreamReader(request.InputStream);
                        if ((await reader.ReadToEndAsync()).Contains("wrong"))
                        {
                            Finish(context, 401, []);
                            return;
                        }
                        SessionEnded = false;
                        Finish(context, 204, []);
                    }
                    else if (SessionEnded)
                        Finish(context, 401, []);
                    else if (path == "/api/account")
                    {
                        using var reader = new StreamReader(request.InputStream);
                        var asked = JsonNode.Parse(await reader.ReadToEndAsync())!;
                        var isRight = (string?)asked["oldPassword"] == Password;
                        var isTaken = (string?)asked["newLogin"] == "hr";
                        if (isRight && !isTaken)
                        {
                            Login = (string)asked["newLogin"]!;
                            Password = (string?)asked["newPassword"] ?? Password;
                        }
                        Finish(context, !isRight ? 422 : isTaken ? 409 : 204, []);
                    }
                    else if (path == "/api/me")
                        Finish(context, 200, """{"login":"owner","role":"owner","canSeeDocuments":true,"canDownload":true,"canUpload":true,"canSeeSalaries":true,"isOwner":true}"""u8.ToArray());
                    else if (path == "/api/workspace")
                        Finish(context, 200, Encoding.UTF8.GetBytes("""{"name":"Test server","id":"server-1","canWrite":false,"db":{"database":"agency_app","user":"agency_program","password":"p"}}""".Replace("false", CanWrite ? "true" : "false")));
                    else if (path == "/api/workspace/tree")
                    {
                        var version = "v" + _folders.Count + string.Join("|", Files.OrderBy(f => f.Key).Select(f => f.Key + f.Value.Length + TimeOf(f.Key).Ticks));
                        if (request.QueryString["version"] == version)
                            Finish(context, 204, []);
                        else
                            Finish(context, 200, JsonSerializer.SerializeToUtf8Bytes(new { version, entries = Entries() }));
                    }
                    else if (path == "/api/workspace/hashes")
                    {
                        var names = await JsonSerializer.DeserializeAsync<List<string>>(request.InputStream);
                        Finish(context, 200, JsonSerializer.SerializeToUtf8Bytes(names!.Select(name => new
                        {
                            p = name, s = (long)Files[name].Length, t = TimeOf(name).Ticks,
                            h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Files[name])),
                        })));
                    }
                    else if (path == "/api/workspace/explorer")
                        Finish(context, 200, """{"path":"dav/abc"}"""u8.ToArray());
                    else if (path == "/api/workspace/change" || (path == "/api/workspace/file" && request.HttpMethod == "PUT"))
                    {
                        using var body = new MemoryStream();
                        await request.InputStream.CopyToAsync(body);
                        var (status, answer) = Change(request, body.ToArray());
                        Finish(context, status, answer == null ? [] : JsonSerializer.SerializeToUtf8Bytes(answer));
                    }
                    else if (path == "/api/workspace/file")
                    {
                        var found = Files.TryGetValue(request.QueryString["path"]!, out var bytes);
                        Finish(context, found ? 200 : 404, bytes ?? []);
                    }
                    else if (path == "/api/workspace/bundle")
                    {
                        var names = await JsonSerializer.DeserializeAsync<List<string>>(request.InputStream);
                        using var zipped = new MemoryStream();
                        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
                            foreach (var name in names!)
                                using (var entry = zip.CreateEntry(name).Open())
                                    entry.Write(Files[name]);
                        Finish(context, 200, zipped.ToArray());
                    }
                    else if (path == "/api/db")
                        await EchoAsync((await context.AcceptWebSocketAsync(null)).WebSocket);
                    else
                    {
                        if (path != "/api/logout")
                            Writes.Enqueue(path);
                        Finish(context, 204, []);
                    }
                }
                catch (Exception ex) when (ex is HttpListenerException or WebSocketException or ObjectDisposedException or IOException)
                {
                }
            }

            private List<object> Entries()
            {
                var folders = Files.Keys.SelectMany(name =>
                    name.Split('/').SkipLast(1).Select((_, i) => string.Join('/', name.Split('/').Take(i + 1)))).Union(_folders.Keys);
                return [.. folders.Select(p => (object)new { p, s = -1L, t = Time.Ticks }), .. Files.Select(f => new { p = f.Key, s = (long)f.Value.Length, t = TimeOf(f.Key).Ticks })];
            }

            private static async Task EchoAsync(WebSocket socket)
            {
                var buffer = new byte[4096];
                while (true)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(), default);
                    if (part.MessageType == WebSocketMessageType.Close)
                        return;
                    await socket.SendAsync(buffer.AsMemory(0, part.Count), WebSocketMessageType.Binary, true, default);
                }
            }

            private static void Finish(HttpListenerContext context, int status, byte[] body)
            {
                context.Response.StatusCode = status;
                if (body.Length > 0)
                {
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(body);
                }
                context.Response.Close();
            }

            public void Dispose() => _listener.Close();
        }
    }
}
