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
using Win11DesktopApp.Invoices.Models;
using Win11DesktopApp.Invoices.Services;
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
        public async Task Database_IsTheOneOfTheServer_AndNoneWithoutIt()
        {
            Assert.False(AppDataStorageFactory.IsPostgresEnabled);

            await OpenAsync();
            Assert.True(AppDataStorageFactory.IsPostgresEnabled);
            var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionFactory.ConnectionString());
            Assert.Equal(("127.0.0.1", "agency_app", "agency_program"), (builder.Host, builder.Database, builder.Username));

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
            Assert.False(AppDataStorageFactory.IsPostgresEnabled);
            Assert.Throws<InvalidOperationException>(() => PostgresConnectionFactory.ConnectionString());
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
            var viewModel = new ServerAccountsViewModel(settings) { Address = _server.Address.ToString(), Login = "owner", Password = "wrong" };
            viewModel.ContinueCommand.Execute(null);
            for (var i = 0; i < 200 && viewModel.Error.Length == 0; i++)
                await Task.Delay(20);
            Assert.Equal("ServerErrorWrongPassword", viewModel.Error);
            Assert.Null(viewModel.Session);
            Assert.Empty(settings.Settings.ServerAccounts);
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
        public async Task Invoice_ComesIntoTheList_AlsoWhenAnotherPcHasJustChangedIt()
        {
            var root = await OpenWritableAsync();
            var settings = Settings(out var directory);
            settings.Settings.RootFolderPath = root;
            InvoiceStorageService Pc() => new(new FolderService(settings), settings);
            InvoiceDocument Invoice(string id, string number) => new() { Id = id, Number = number, Type = InvoiceDocumentType.Invoice, IssueDate = new DateTime(2027, 1, 1) };
            static byte[] Json<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, InvoiceStorageService.JsonOptions);
            const string list = "Faktury/Data/index.json", numbers = "Faktury/Data/numbering.json";

            var storage = Pc();
            storage.SaveDocument(Invoice("a", "2027001"));
            storage.SaveDocument(Invoice("b", "2027002"));

            // This program does not know it yet: another PC has deleted "a" and made "theirs" with the next number.
            var theirs = storage.GetSummaries().Where(entry => entry.Id == "b").Append(new() { Id = "theirs", Number = "2027003", Type = InvoiceDocumentType.Invoice }).ToList();
            var counters = JsonSerializer.Deserialize<InvoiceNumberingSettings>(_server.Files[numbers], InvoiceStorageService.JsonOptions)!;
            counters.Sequences.Single().LastValue = 3;
            _server.Put(list, Json(theirs));
            _server.Put(numbers, Json(counters));

            var mine = Invoice("mine", "");
            mine.Number = storage.AssignNextInvoiceNumber(mine);
            Assert.Equal("2027004", mine.Number);
            storage.SaveDocument(mine);
            Assert.Equal(["b", "mine", "theirs"], storage.GetSummaries().Select(entry => entry.Id).Order());

            // The bin and the way back, each time after a change of somebody else.
            _server.Put(list, [.. _server.Files[list], (byte)' ']);
            Assert.True(storage.MoveToTrash("mine"));
            Assert.Equal(["b", "theirs"], storage.GetSummaries().Select(entry => entry.Id).Order());
            _server.Put(list, [.. _server.Files[list], (byte)' ']);
            Assert.True(storage.RestoreFromTrash("mine"));
            Assert.Equal(["b", "mine", "theirs"], storage.GetSummaries().Select(entry => entry.Id).Order());

            // The same invoice, changed by somebody else meanwhile, is still refused.
            var open = storage.LoadDocument("mine")!;
            var file = _server.Files.Keys.Single(key => key.StartsWith("Faktury/Documents/") && key.EndsWith("/mine.json"));
            _server.Put(file, Json(Invoice("mine", "changed by others")));
            Assert.Throws<ServerChangedException>(() => storage.SaveDocument(open));
            Assert.Contains("changed by others", Text(file));
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task CardOfSomebodyMovedMeanwhile_IsRefused_AndLeavesNoEmptyFolder()
        {
            var root = await OpenWritableAsync();
            var settings = Settings(out var directory);
            settings.Settings.RootFolderPath = root;
            var folders = new FolderService(settings);
            var employees = new EmployeeService(settings, new TagCatalogService(new DocumentLocalizationService()), folders, currentProfileService: new CurrentProfileService());
            var candidates = new CandidateService(folders);
            _server.Put("Firma/Test One/employee.json", """{"UniqueId":"1","FirstName":"Test","LastName":"One"}"""u8.ToArray());
            _server.Put("Candidates/Test Two/candidate.json", """{"FirstName":"Test"}"""u8.ToArray());
            await ServerWorkspace.Files.RefreshAsync();
            var (one, two) = (Path.Combine(root, "Firma", "Test One"), Path.Combine(root, "Candidates", "Test Two"));
            var employee = employees.LoadEmployeeData(one)!;
            var candidate = candidates.LoadData(two)!;
            Assert.True(employees.SaveEmployeeData(one, employee, false));
            Assert.True(candidates.SaveData(two, candidate));

            _server.Files.Clear(); // both are elsewhere now
            await ServerWorkspace.Files.RefreshAsync();
            Assert.False(employees.SaveEmployeeData(one, employee, false));
            Assert.False(candidates.SaveData(two, candidate));
            Assert.False(_server.HasFolder("Firma/Test One") || _server.HasFolder("Candidates/Test Two"));
            Assert.Empty(_server.Files);
            System.IO.Directory.Delete(directory, true);
        }

        [Theory]
        [InlineData(".jpg")]
        [InlineData(".png")] // a new name beside the old picture
        public async Task PictureOfACandidate_IsNotReplaced_WhenTheCardIsRefused(string extension)
        {
            var root = await OpenWritableAsync();
            var settings = Settings(out var directory);
            settings.Settings.RootFolderPath = root;
            var candidates = new CandidateService(new FolderService(settings));
            _server.Put("Candidates/Test/candidate.json", """{"FirstName":"Test","Files":{"Photo":"photo.jpg"}}"""u8.ToArray());
            _server.Put("Candidates/Test/photo.jpg", [1]);
            await ServerWorkspace.Files.RefreshAsync();
            var folder = Path.Combine(root, "Candidates", "Test");
            var picture = Path.Combine(directory, "new" + extension);
            System.IO.File.WriteAllBytes(picture, [2, 2]);
            var card = candidates.LoadData(folder)!;

            _server.Put("Candidates/Test/candidate.json", """{"FirstName":"Theirs","Files":{"Photo":"photo.jpg"}}"""u8.ToArray());
            Assert.False(candidates.ReplacePicture(folder, card, isPhoto: true, picture));
            Assert.NotNull(candidates.Refusal);
            Assert.Equal("photo.jpg", card.Files.Photo);
            Assert.Equal([1], _server.Files["Candidates/Test/photo.jpg"]);
            Assert.Equal(2, _server.Files.Count);
            Assert.Contains("Theirs", Text("Candidates/Test/candidate.json"));

            card = candidates.LoadData(folder)!;
            Assert.True(candidates.ReplacePicture(folder, card, isPhoto: true, picture));
            Assert.Null(candidates.Refusal);
            Assert.Equal("photo" + extension, card.Files.Photo);
            Assert.Equal([2, 2], _server.Files["Candidates/Test/photo" + extension]);
            System.IO.Directory.Delete(directory, true);
        }

        private async Task<(EmployeeDetailsViewModel Card, string Folder, string Trash)> OpenCardAsync()
        {
            var root = await OpenWritableAsync();
            var settings = Settings(out var directory);
            settings.Settings.RootFolderPath = root;
            var folders = new FolderService(settings);
            var (languages, profile, ai) = (new DocumentLocalizationService(), new CurrentProfileService(), new GeminiApiService());
            var tags = new TagCatalogService(languages);
            var employees = new EmployeeService(settings, tags, folders, currentProfileService: profile);
            var companies = new CompanyService(tags, settings, new PersistenceService(settings, folders), folders);
            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"111","AddressLocal":{"City":"Lviv"}}""");
            await ServerWorkspace.Files.RefreshAsync();
            var folder = Path.Combine(root, "Firma", "Employees", "Test One");
            var card = new EmployeeDetailsViewModel("Firma", folder, employees, employeeId: "u1", geminiApiService: ai,
                financeService: new FinanceService(folders, companyService: companies), appSettingsService: settings,
                activityLogService: new ActivityLogService(folders, currentProfileService: profile), companyService: companies,
                documentLocalizationService: languages, templateService: new TemplateService(settings, folders, tags),
                documentGenerationService: new DocumentGenerationService(), tagCatalogService: tags,
                aiWindowFactory: new AiWindowFactory(ai, employees), appStatisticsService: new AppStatisticsService(folders));
            return (card, folder, directory);
        }

        private void PutCard(string folder, string json) => _server.Put(folder + "/employee.json", Encoding.UTF8.GetBytes(json));

        private static async Task OthersSeenAsync(EmployeeDetailsViewModel card)
        {
            await ServerWorkspace.Files.RefreshAsync();
            card.LookForOthers();
        }

        [Fact]
        public async Task OpenCard_ShowsByItselfWhatSomebodyElseChanged()
        {
            var (card, folder, trash) = await OpenCardAsync();
            var shown = new List<string>();
            card.ShownAnew += fields => shown.AddRange(fields);
            card.TabIndex = 1;

            // Nothing new, and an own saving: the screen stays as it is.
            card.LookForOthers();
            card.Data.Phone = "112";
            card.SaveProfileCommand.Execute(null);
            await OthersSeenAsync(card);
            Assert.Empty(shown);
            Assert.Equal(CardNotice.None, card.Notice);
            Assert.Contains("112", Text("Firma/Employees/Test One/employee.json"));

            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"222","AddressLocal":{"City":"Kyiv"}}""");
            await OthersSeenAsync(card);
            Assert.Equal("222", card.Data.Phone);
            Assert.Contains("Data.Phone", shown);
            Assert.Contains("Data.AddressLocal.City", shown);
            Assert.DoesNotContain("Data.LastName", shown);
            Assert.Equal((CardNotice.None, 1), (card.Notice, card.TabIndex));

            // A window over the card: it waits.
            card.IsAddCustomDocOpen = true;
            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"333"}""");
            await OthersSeenAsync(card);
            Assert.Equal("222", card.Data.Phone);
            card.IsAddCustomDocOpen = false;
            card.LookForOthers();
            Assert.Equal("333", card.Data.Phone);
            System.IO.Directory.Delete(trash, true);
        }

        [Fact]
        public async Task WhatIsBeingTyped_StaysUntilTheNewCardIsAskedFor()
        {
            var (card, _, trash) = await OpenCardAsync();
            card.IsEditMode = true;
            card.Data.Phone = "mine";
            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"222"}""");
            await OthersSeenAsync(card);
            Assert.Equal((CardNotice.Changed, "mine", true), (card.Notice, card.Data.Phone, card.IsEditMode));

            card.SaveProfileCommand.Execute(null); // refused, theirs stays
            Assert.Contains("222", Text("Firma/Employees/Test One/employee.json"));

            card.CancelEditCommand.Execute(null);
            card.LookForOthers();
            Assert.Equal((CardNotice.None, "222", false), (card.Notice, card.Data.Phone, card.IsEditMode));
            System.IO.Directory.Delete(trash, true);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CardOfSomebodyInTheArchive_CanOnlyBeLookedAt_UntilThePersonIsBack(bool typing)
        {
            var (card, folder, trash) = await OpenCardAsync();
            var archive = ServerWorkspace.Files.FullPath(new ServerEntry(ArchiveName(folder), -1, default));
            var inArchive = ArchiveName(folder) + "/Test One";
            const string archived = """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"111","EndDate":"01.01.2027","IsArchived":true,"Status":"Dismissed"}""";

            // The PC of the owner marks the card first and then copies: nothing happens on the screen yet.
            PutCard("Firma/Employees/Test One", archived);
            await OthersSeenAsync(card);
            Assert.Equal((CardNotice.None, ""), (card.Notice, card.Data.EndDate ?? ""));

            card.IsEditMode = typing;
            _server.Files.TryRemove("Firma/Employees/Test One/employee.json", out _);
            PutCard(inArchive, archived);
            await OthersSeenAsync(card);
            Assert.Equal(CardNotice.Archived, card.Notice);
            Assert.Equal(!typing, card.IsReadOnlyMode);
            Assert.False(card.SaveProfileCommand.CanExecute(null));
            Assert.Equal(typing ? folder : Path.Combine(archive, "Test One"), card.EmployeeFolderPath);
            Assert.NotNull(typing ? await card.WhyNotToWriteAsync() : "");

            // Undone on the phone.
            _server.Files.TryRemove(inArchive + "/employee.json", out _);
            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"444"}""");
            card.IsEditMode = false;
            await OthersSeenAsync(card);
            Assert.Equal((CardNotice.None, "444", false, folder), (card.Notice, card.Data.Phone, card.IsReadOnlyMode, card.EmployeeFolderPath));
            System.IO.Directory.Delete(trash, true);

            static string ArchiveName(string folder) => Path.GetFileName(new FolderService(Root(folder)).GetArchiveFolder());
            static AppSettingsService Root(string folder)
            {
                var settings = Settings(out _);
                settings.Settings.RootFolderPath = Path.GetFullPath(Path.Combine(folder, "..", "..", ".."));
                return settings;
            }
        }

        [Fact]
        public async Task Document_IsNotWritten_ForSomebodyWhoIsGone_OrWithoutTheServer()
        {
            var (card, _, trash) = await OpenCardAsync();
            var file = Path.Combine(trash, "paper.pdf");
            System.IO.File.WriteAllText(file, "paper");
            async Task AddAsync(string name)
            {
                (card.IsAddCustomDocOpen, card.NewCustomDocName, card.NewCustomDocSignDate, card.NewCustomDocExpiryDate, card.NewCustomDocFilePath) = (true, name, "01.01.2027", "", file);
                await card.ConfirmAddCustomDocAsync();
            }

            // Somebody changed the phone number meanwhile: both stay.
            PutCard("Firma/Employees/Test One", """{"UniqueId":"u1","FirstName":"Test","LastName":"One","Phone":"222"}""");
            await AddAsync("First");
            Assert.Equal("", card.AddCustomDocError);
            var saved = Text("Firma/Employees/Test One/employee.json")!;
            Assert.Contains("222", saved);
            Assert.Contains("First", saved);
            Assert.Single(_server.Files.Keys, key => key.Contains("/CustomDocs/"));

            var before = _server.Files.Count;
            _server.Gateway = 502;
            await AddAsync("Second");
            _server.Gateway = 0;
            Assert.NotEqual("", card.AddCustomDocError);
            Assert.Equal(before, _server.Files.Count);

            _server.Files.Clear();
            await AddAsync("Third");
            Assert.NotEqual("", card.AddCustomDocError);
            Assert.Empty(_server.Files);
            Assert.Single(card.Data.CustomDocuments);
            System.IO.Directory.Delete(trash, true);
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

        private static async Task ContinueAsync(ServerAccountsViewModel viewModel)
        {
            var finished = false;
            viewModel.Finished += () => finished = true;
            viewModel.ContinueCommand.Execute(null);
            for (var i = 0; i < 200 && !finished && viewModel.Error.Length == 0; i++)
                await Task.Delay(20);
        }

        [Fact]
        public async Task AProgramThatIsTooOld_OnlyLooks_AndSaysWhy()
        {
            await OpenAsync();
            Assert.Equal(AppSettingsService.CurrentAppVersion, _server.LastVersion); // the server decides by it
            Assert.True(ServerWorkspace.IsViewOnly && ServerWorkspace.NeedsVersion == null); // an older server gives no reason
            ServerWorkspace.Close();

            _server.NeedsVersion = "9.9.9";
            _server.Files["Firma/a.json"] = [1];
            var session = await OpenAsync();
            Assert.Equal("9.9.9", ServerWorkspace.NeedsVersion);
            var file = Path.Combine(session.Root, "Firma", "a.json");
            Assert.Equal([1], WorkspaceFile.ReadAllBytes(file));
            Assert.Throws<ServerViewOnlyException>(() => WorkspaceFile.WriteAllText(file, "1"));
            Assert.Empty(_server.Writes);
            ServerWorkspace.Close();

            _server.NeedsVersion = "";
            _server.CanWrite = true;
            await OpenAsync();
            Assert.True(!ServerWorkspace.IsViewOnly && ServerWorkspace.NeedsVersion == null);
        }

        [Fact]
        public async Task OldPrograms_AreStoppedOnlyAfterAQuestion()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            var (answer, asked) = (false, 0);
            var form = new OldProgramsViewModel(() => client, _ => { asked++; return answer; });
            async Task Switch()
            {
                form.SwitchCommand.Execute(null);
                for (var i = 0; i < 300 && form.IsBusy; i++)
                    await Task.Delay(10);
                await Task.Delay(50);
                for (var i = 0; i < 300 && form.IsBusy; i++)
                    await Task.Delay(10);
            }

            await form.RefreshAsync(); // an older server
            Assert.True(!form.IsAvailable && form.Status == "" && !form.SwitchCommand.CanExecute(null));

            (_server.OldOnlyLook, _server.OldPcs) = (false, ["PC-1", "PC-2"]);
            await form.RefreshAsync();
            Assert.True(form.IsAvailable && !form.IsOn && form.HasOld);
            await Switch();
            Assert.True(asked == 1 && !form.IsOn && _server.OldOnlyLook == false); // "no"
            answer = true;
            await Switch();
            Assert.True(asked == 2 && form.IsOn && _server.OldOnlyLook == true);
            await Switch(); // off again: nobody loses anything
            Assert.True(asked == 2 && !form.IsOn && _server.OldOnlyLook == false);

            _server.OldPcs = [];
            await Switch();
            Assert.True(asked == 2 && form.IsOn && !form.HasOld); // nobody would be stopped
            Assert.False(new OldProgramsViewModel(() => null).IsAvailable);
        }

        [Fact]
        public async Task TheAiForThePhones_IsGivenAndTakenBack()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            var key = "a-test-key-of-the-right-length";
            var form = new PhoneAiViewModel(() => client, () => (key, "gemini-x"));

            async Task Do(System.Windows.Input.ICommand command)
            {
                command.Execute(null);
                for (var i = 0; i < 300 && form.IsBusy; i++)
                    await Task.Delay(10);
            }

            await form.RefreshAsync(); // an older server
            Assert.True(form.IsVisible && !form.CanGive && !form.IsOn && !form.IsError);

            _server.HasAi = true;
            await form.RefreshAsync();
            Assert.True(form.CanGive && !form.IsOn);

            await Do(form.GiveCommand);
            Assert.True(form.IsOn && !form.IsError);
            Assert.Equal((key, "gemini-x"), _server.Ai);

            await Do(form.RemoveCommand);
            Assert.True(!form.IsOn && !form.IsError);
            Assert.Null(_server.Ai);

            key = "bad";
            await Do(form.GiveCommand);
            Assert.True(form.IsError && !form.IsOn && !form.IsBusy);

            key = "";
            Assert.False(form.GiveCommand.CanExecute(null));
            Assert.False(new PhoneAiViewModel(() => null, () => ("k", "m")).IsVisible); // with a folder
        }

        private const string AiPerson = "\"person\":{\"id\":7,\"name\":\"Test\",\"rights\":[\"people.see\",\"ai\"],\"isLimited\":false,\"access\":\"A-ai\",\"hasAi\":true},";

        [Fact]
        public async Task APerson_AsksTheAiThroughTheServer_WithoutAKey()
        {
            var gemini = new GeminiApiService();
            await OpenAsync(); // the owner: as before
            Assert.False(gemini.IsConfigured);
            Assert.Equal(GeminiApiService.ApiKeyNotSetResponse, await gemini.ChatAsync("x"));
            ServerWorkspace.Close();

            _server.PersonJson = AiPerson.Replace(",\"hasAi\":true", ""); // the owner has given no key, or an older server
            await OpenAsync();
            Assert.False(gemini.IsConfigured);
            ServerWorkspace.Close();
            _server.PersonJson = AiPerson.Replace(",\"ai\"", ""); // no tick
            await OpenAsync();
            Assert.False(gemini.IsConfigured);
            ServerWorkspace.Close();

            _server.PersonJson = AiPerson;
            await OpenAsync();
            gemini.SetApiKey("an-old-key-of-this-pc"); // must not be used
            Assert.True(gemini.IsConfigured);
            static string Said(string part) => "{\"candidates\":[{\"content\":{\"parts\":[" + part + "]}}]}";
            _server.AiAnswer = (200, Said("{\"text\":\"Ahoj\"}"));
            Assert.Equal("Ahoj", await gemini.ChatAsync("Žluťoučký"));
            var asked = Assert.Single(_server.AiQuestions);
            Assert.Equal("", asked.Query);
            Assert.Equal("Žluťoučký", (string?)JsonNode.Parse(asked.Text)!["contents"]![0]!["parts"]![0]!["text"]);
            Assert.DoesNotContain("an-old-key", asked.Text);

            var rounds = 0; // the assistant with tools
            _server.AiAnswer = (200, Said("{\"functionCall\":{\"name\":\"look\",\"args\":{\"id\":1}}}"));
            var told = await gemini.ChatWithToolsAsync(null, "x", [new GeminiFunctionTool { Name = "look" }], (call, _) =>
            {
                rounds++;
                _server.AiAnswer = (200, Said("{\"text\":\"done\"}"));
                return Task.FromResult<object>(new { ok = call.Name });
            });
            Assert.Equal(("done", 1, 1), (told.Text, told.ToolCallsUsed, rounds));

            _server.AiQuestions.Clear();
            _server.AiAnswer = (200, Said("{\"inlineData\":{\"data\":\"AQID\"}}"));
            Assert.Equal([1, 2, 3], (await gemini.GenerateImageAsync("x")).Bytes!);
            Assert.Equal("?picture=true", Assert.Single(_server.AiQuestions).Query);
            _server.AiAnswer = (502, """{"problem":"AiNoImage"}""");
            Assert.Equal(GeminiImageResult.NoImageModel, (await gemini.GenerateImageAsync("x")).Error);
            _server.AiQuestions.Clear();
            _server.AiAnswer = (500, """{"problem":"AiRatio"}""");
            Assert.False((await gemini.GenerateImageAsync("x")).Ok);
            Assert.Equal(2, _server.AiQuestions.Count); // again, without the setting an older model does not know
            Assert.DoesNotContain("imageConfig", _server.AiQuestions[1].Text);

            foreach (var (status, text, key) in new[]
            {
                (502, """{"problem":"AiLimit"}""", "VacAiErrorQuota"), (502, """{"problem":"AiQuota"}""", "VacAiErrorQuota"), (500, """{"problem":"AiCredits"}""", "VacAiErrorCredits"),
                (500, """{"problem":"AiKey"}""", "VacAiErrorKey"), (502, "<html>", "VacAiErrorNetwork"), (524, "<html>", "VacAiErrorNetwork"), (403, "", "VacAiError"), (502, """{"problem":"AiFailed"}""", "VacAiError"),
            })
            {
                _server.AiAnswer = (status, text);
                var answer = await gemini.ChatAsync("x");
                Assert.True(GeminiApiService.IsFailureResponse(answer), answer);
                Assert.Equal(key, VacancyAiWriter.ErrorKey(answer));
            }
        }

        [Fact]
        public async Task TheKey_GoesToTheServer_WithTheRightToUseTheAi()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            _server.Phones = [];
            string? key = "a-test-key-of-the-right-length";
            var model = "gemini-x";
            var warned = new List<string>();
            async Task Add(string login, bool ai)
            {
                var list = (await client.GetPhonesAsync())!;
                var form = new PhonePersonViewModel(client, list with { Pcs = true }, (await client.GetPhoneFirmsAsync())!, "a", null, null, "", () => (key, model), warned.Add) { Name = "Test", Login = login, OnPc = true };
                form.Rights.SelectMany(group => group.Children).First(right => right.Id == "ai").IsChosen = ai;
                await form.SaveAsync();
                Assert.Equal(("", true), (form.Error, form.IsAccess));
            }

            await Add("older", true); // a server without the AI
            Assert.True(_server.Ai == null && warned.Count == 0);
            _server.HasAi = true;
            await Add("without", false);
            Assert.True(_server.Ai == null && warned.Count == 0);
            key = "";
            await Add("nokey", true);
            Assert.True(_server.Ai == null);
            Assert.Equal(["PhoneAiNoKey"], warned);
            key = "bad";
            await Add("badkey", true); // the person is there all the same
            Assert.Equal(["PhoneAiNoKey", "PhoneAiNotGiven"], warned);

            var settings = new PhoneAiViewModel(() => client, () => (key, model));
            key = "a-test-key-of-the-right-length";
            await settings.KeyChangedAsync(); // typed later: somebody waits for it
            Assert.Equal((key, model), _server.Ai);
            Assert.True(settings.IsOn);
            model = "gemini-y";
            await settings.KeyChangedAsync();
            Assert.Equal((key, "gemini-y"), _server.Ai);
            model = "gemini-z";
            await Add("another", true); // the server has one already
            Assert.Equal((key, "gemini-y"), _server.Ai);

            _server.Phones = [];
            _server.Ai = null;
            await settings.KeyChangedAsync(); // nobody needs it: the key stays on this PC
            Assert.Null(_server.Ai);
            await Add("given", true);
            Assert.Equal((key, "gemini-z"), _server.Ai);
            Assert.Equal(2, warned.Count);
        }

        [Fact]
        public async Task PeopleWithPhones_GetTheirOwnLoginRightsAndCode()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            var asked = new List<string>();
            PhonePersonViewModel? shown = null;
            var answer = true;
            IReadOnlyList<PhoneActionLine>? history = null;
            Action<PhonePersonViewModel> fill = _ => { };
            var phones = new ServerPhonesViewModel(() => client, () => "192.168.1.5:8088/", person =>
            {
                shown = person;
                fill(person);
                return true;
            }, text =>
            {
                asked.Add(text);
                return answer;
            }, (_, lines) => history = lines);

            async Task Do(System.Windows.Input.ICommand command, object? line = null)
            {
                command.Execute(line);
                for (var i = 0; i < 300 && phones.IsBusy; i++)
                    await Task.Delay(10);
                await Task.Delay(50); // the list is read again
            }

            await phones.RefreshAsync(); // an older server
            Assert.True(phones.IsVisible && !phones.IsAvailable && !phones.IsStatusError);
            Assert.False(phones.AddCommand.CanExecute(null));

            _server.Phones = [];
            await phones.RefreshAsync();
            Assert.True(phones.IsAvailable && phones.Lines.Count == 0);

            _server.HasPhoneFirms = false; // a server that has the people but not the firms
            await Do(phones.AddCommand);
            Assert.True(shown == null && phones.IsStatusError);
            _server.HasPhoneFirms = true;

            await Do(phones.AddCommand);
            Assert.True(shown!.IsNew && shown.IsForm && shown.Everything.IsChosen == true);
            string[] Rights() => [.. shown!.Rights.SelectMany(group => group.Children).Where(right => right.IsChosen == true).Select(right => right.Id)];
            string Role() => Assert.Single(shown!.Roles, role => role.IsChosen).Id;
            Assert.Equal(["people.see", "candidates.see", "candidates.add", "vacancies.see", "vacancies.add", "ai", "files.send"], Rights()); // no salaries by themselves
            Assert.Equal("recruiter", Role());

            async Task Mistake(string key)
            {
                await shown.SaveAsync();
                Assert.Equal(key, shown.Error);
                Assert.Empty(_server.Phones!);
            }
            PhoneTick Right(string id) => shown.Rights.SelectMany(group => group.Children).First(right => right.Id == id);
            await Mistake("PhonesNameNeeded");
            shown.Name = "Марія Ткаченко";
            Assert.Matches("^[a-z]+\\.[a-z]+$", shown.Login);
            shown.Login = "a b";
            await Mistake("ServerLoginBad");
            shown.Login = "maria";
            shown.Name = "Марія Т.";
            Assert.Equal("maria", shown.Login); // typed by hand: stays
            shown.Everything.IsChosen = false;
            await Mistake("PhonesFirmNeeded");
            var stavba = shown.Everything.Children[1];
            Assert.Equal(["One", "Two", "PhonesNoAgency"], stavba.Children.Select(agency => agency.Title));
            stavba.Children[0].IsChosen = true; // a whole agency
            stavba.Children[1].Children[0].IsChosen = true; // one of its two firms
            Assert.Equal((null, null, true, null, false), (shown.Everything.IsChosen, stavba.IsChosen, stavba.Children[0].IsChosen, stavba.Children[1].IsChosen, stavba.Children[2].IsChosen));
            foreach (var right in shown.Rights.SelectMany(group => group.Children))
                right.IsChosen = false;
            await Mistake("PhonesRightNeeded");
            Right("finance.rates").IsChosen = true;
            Assert.Equal(["finance.pay", "finance.rates"], Rights()); // the rates are inside the payouts
            Right("ai").IsChosen = true;
            await Mistake("PhonesAiNeeds");
            Right("people.replace").IsChosen = true;
            Assert.Equal(["people.see", "people.files", "people.replace", "finance.pay", "finance.rates", "ai"], Rights()); // whoever replaces a document sees it
            Right("people.files").IsChosen = false;
            Assert.Equal(["people.see", "finance.pay", "finance.rates", "ai"], Rights());
            Right("people.add").IsChosen = true;
            Assert.Equal(["people.see", "people.add", "finance.pay", "finance.rates", "ai"], Rights());
            Assert.Equal("own", Role());
            shown.Login = "taken";
            await Mistake("PhonesLoginTaken");
            shown.Login = "maria";
            await shown.SaveAsync();
            Assert.True(shown.IsAccess && shown.HasCode && shown.HasPassword && shown.Error.Length == 0);
            Assert.Equal(("maria", "made-password", "192.168.1.5:8088"), (shown.LoginText, shown.Password, shown.Address));
            Assert.NotNull(shown.Qr);
            var made = Assert.Single(_server.Phones!);
            Assert.Equal("""{"name":"Марія Т.","login":"maria","rights":["people.see","people.add","finance.pay","finance.rates","ai"],"lines":["line-2"],"limits":[{"line":"line-2","agencies":["One"],"firms":["f1","f2"]}],"onPhone":true,"onPc":false}""", made.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

            await phones.RefreshAsync();
            var line = Assert.Single(phones.Lines);
            Assert.Equal(("Марія Т.", "МТ", PhoneState.Waiting), (line.Title, line.Initials, line.State));
            Assert.Equal("PhonesPartFmt · PhonesRole_own", line.Details);
            await phones.RefreshAsync();
            Assert.Same(line, phones.Lines[0]); // nothing new: an open menu stays

            await Do(phones.CodeCommand, line);
            Assert.True(shown.HasCode && !shown.HasPassword && !shown.IsNew);
            answer = false;
            await Do(phones.PasswordCommand, line);
            await Do(phones.SwitchCommand, line);
            await Do(phones.DeleteCommand, line);
            Assert.Equal(["1/code"], _server.PhoneCalls); // nothing without a yes
            Assert.Equal(["PhonesPasswordAskFmt", "PhonesOffAskFmt", "PhonesDeleteAskFmt"], asked);
            answer = true;
            await Do(phones.PasswordCommand, line);
            Assert.True(shown.HasPassword && !shown.HasCode && shown.Qr == null);
            await Do(phones.HistoryCommand, line);
            Assert.Equal(("PhonesDid_phone-card", "Novák Jan · Stavba"), (history![0].Title, history[0].Details));

            fill = person =>
            {
                Assert.True(!person.IsNew && person.IsForm && person.Everything.Children[0].IsChosen == false && person.Everything.Children[1].IsChosen == null);
                Assert.Equal([true, null, false], person.Everything.Children[1].Children.Select(agency => agency.IsChosen));
                Assert.True(person.Everything.Children[1].Children[1].IsExpanded && !person.Everything.Children[1].Children[0].IsExpanded); // where only a part is ticked
            };
            await Do(phones.EditCommand, line);
            Assert.Equal(["people.see", "people.add", "finance.pay", "finance.rates", "ai"], Rights());
            shown.Roles.First(role => role.Id == "accountant").IsChosen = true;
            Assert.Equal(["people.see", "finance.pay", "finance.rates", "finance.costs"], Rights());
            Right("finance.pay").IsChosen = false; // and everything that needs it
            Assert.Equal(["people.see"], Rights());
            shown.Roles.First(role => role.Id == "viewer").IsChosen = true;
            shown.Everything.IsChosen = false; // a click on a dash ticks everything
            Assert.True(shown.Everything.IsChosen == true && shown.Everything.Leaves.All(leaf => leaf.IsChosen == true));
            var finished = false;
            shown.Finished += () => finished = true;
            await shown.SaveAsync();
            Assert.True(finished);
            await phones.RefreshAsync();
            Assert.Equal("PhonesAllFolders · PhonesRole_viewer", phones.Lines[0].Details);

            Assert.True(_server.Phones![0]["lines"] == null && _server.Phones[0]["limits"] == null);

            await Do(phones.SwitchCommand, phones.Lines[0]);
            await Do(phones.DeleteCommand, phones.Lines[0]);
            Assert.Equal(["1/code", "1/password", "1/off", "1"], _server.PhoneCalls);
            Assert.False(new ServerPhonesViewModel(() => null, () => "").IsVisible); // with a folder
        }

        [Fact]
        public async Task TheOwner_MayChooseThePasswordOfAPerson()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            _server.Phones = [];
            async Task<PhonePersonViewModel> NewAsync() => new(client, (await client.GetPhonesAsync())!, (await client.GetPhoneFirmsAsync())!, "a", null, null) { Name = "Olena", Login = "olena" };

            var old = await NewAsync(); // an older server would not listen, so it is not offered
            Assert.False(old.CanWritePassword);
            old.OwnPassword = "Zelena-Tráva 7";
            await old.SaveAsync();
            Assert.Equal("made-password", old.Password);
            Assert.False(_server.Phones[0].ContainsKey("password"));

            _server.HasPasswords = true;
            var form = await NewAsync();
            Assert.True(form.CanWritePassword);
            form.OwnPassword = "1234";
            await form.SaveAsync();
            Assert.True(form.IsForm && form.Error == "PhonesPasswordShort");
            form.OwnPassword = "Zelena-Tráva 7";
            Assert.Empty(form.Error);
            await form.SaveAsync();
            Assert.True(form.IsAccess && form.HasCode); // the QR code is there as before
            Assert.Equal("Zelena-Tráva 7", form.Password);
            var empty = await NewAsync();
            await empty.SaveAsync();
            Assert.Equal("made-password", empty.Password);
            Assert.False(_server.Phones[2].ContainsKey("password"));
            Assert.False(new PhonePersonViewModel(client, (await client.GetPhonesAsync())!, [], "a", (await client.GetPhonesAsync())!.People[0], null).CanWritePassword);

            PhonePersonViewModel? shown = null;
            Func<PhonePasswordViewModel, bool> answer = _ => false;
            var phones = new ServerPhonesViewModel(() => client, () => "a", person => (shown = person) != null, _ => throw new InvalidOperationException("asked in the old way"), askPassword: password => answer(password));
            await phones.RefreshAsync();
            async Task NewPassword(Func<PhonePasswordViewModel, bool> say)
            {
                answer = say;
                phones.PasswordCommand.Execute(phones.Lines[0]);
                for (var i = 0; i < 300 && phones.IsBusy; i++)
                    await Task.Delay(10);
            }
            await NewPassword(_ => false);
            Assert.True(shown == null && _server.PhoneCalls.Count == 0);
            await NewPassword(password => password.IsMade && password.Chosen == null);
            Assert.Equal("next", shown!.Password);
            await NewPassword(password =>
            {
                var isDone = false;
                password.Finished += () => isDone = true;
                password.IsOwn = true;
                password.Password = " olena123";
                password.Save();
                Assert.True(!isDone && password.Error == "PhonesPasswordSpaces");
                password.Password = "Modrá-Řeka";
                password.Save();
                return isDone;
            });
            Assert.Equal("Modrá-Řeka", shown.Password);
            Assert.Equal(["1/password", "1/password"], _server.PhoneCalls);
        }

        [Theory]
        [InlineData("1234567", "PhonesPasswordShort")]
        [InlineData("12345678", "PhonesPasswordSimple")]
        [InlineData("hgfedcba", "PhonesPasswordSimple")]
        [InlineData("11112222", "PhonesPasswordSimple")]
        [InlineData("Password", "PhonesPasswordSimple")]
        [InlineData("Maria.Nova", "PhonesPasswordLogin")]
        [InlineData("dobrý den", "")]
        [InlineData("kočka-27", "")]
        public void SimplePasswords_AreRefused(string password, string mistake) => Assert.Equal(mistake, PhonePasswordRule.FindMistake(password, "maria.nova "));

        [Fact]
        public async Task OnePerson_ComesFromThePhoneAndThePc()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            (_server.Phones, _server.HasPcs) = ([], true);
            async Task<PhonePersonViewModel> NewAsync() => new(client, (await client.GetPhonesAsync())!, (await client.GetPhoneFirmsAsync())!, "192.168.1.5:8088", null, null, "https://app.example.cz") { Name = "Olena" };
            string[] Rights(PhonePersonViewModel person) => [.. person.Rights.SelectMany(group => group.Children).Where(right => right.IsChosen == true).Select(right => right.Id)];

            var form = await NewAsync();
            Assert.True(form.HasDevices && form.OnPhone && !form.OnPc); // a PC only when the owner says so
            form.Roles.First(role => role.Id == "all").IsChosen = true;
            Assert.True(form.Roles.First(role => role.Id == "all").IsChosen && Rights(form).Contains("finance.change") && !Rights(form).Contains("delete"));
            form.OnPhone = false;
            await form.SaveAsync();
            Assert.Equal("PhonesDeviceNeeded", form.Error);
            form.OnPc = true;
            Assert.Equal("PhonesCreatePc", form.SaveText);
            await form.SaveAsync();
            Assert.True(form.IsAccess && form.HasPassword && !form.HasCode && form.ShowPcHint && form.ByHandTitle == "PhonesForPc");
            Assert.Contains("192.168.1.5:8088", form.PcText);
            Assert.Contains("https://app.example.cz", form.PcText);
            Assert.Contains("made-password", form.PcText);
            Assert.True((bool)_server.Phones![0]["onPc"]! && !(bool)_server.Phones[0]["onPhone"]!);

            var both = await NewAsync();
            both.OnPc = true;
            both.Roles.First(role => role.Id == "accountant").IsChosen = true;
            Assert.Contains("finance.change", Rights(both));
            both.Rights.SelectMany(group => group.Children).First(right => right.Id == "finance.rates").IsChosen = false;
            Assert.DoesNotContain("finance.change", Rights(both)); // nobody changes what they do not see
            await both.SaveAsync();
            Assert.True(both.HasCode && both.HasPassword && both.ByHandTitle == "PhonesByHandPc");

            // An older server refuses a right it does not know, so it is not shown.
            Assert.DoesNotContain(both.Rights.SelectMany(group => group.Children), right => right.Id == "finance.advance");
            Assert.DoesNotContain(both.Rights.SelectMany(group => group.Children), right => right.Id == "candidates.delete");
            _server.HasAdvances = _server.HasCandidateDeletes = true;
            var advances = await NewAsync();
            advances.Roles.First(role => role.Id == "all").IsChosen = true;
            Assert.DoesNotContain("finance.advance", Rights(advances)); // only when the owner ticks it
            Assert.DoesNotContain("candidates.delete", Rights(advances));
            advances.Roles.First(role => role.Id == "recruiter").IsChosen = true;
            advances.Rights.SelectMany(group => group.Children).First(right => right.Id == "finance.advance").IsChosen = true;
            Assert.Contains("finance.pay", Rights(advances)); // nobody adds to what they do not see
            Assert.DoesNotContain("finance.change", Rights(advances));
            advances.Rights.SelectMany(group => group.Children).First(right => right.Id == "candidates.see").IsChosen = false;
            advances.Rights.SelectMany(group => group.Children).First(right => right.Id == "candidates.delete").IsChosen = true;
            Assert.Contains("candidates.see", Rights(advances));

            var phones = new ServerPhonesViewModel(() => client, () => "");
            await phones.RefreshAsync();
            Assert.Equal([(false, true), (true, true)], phones.Lines.Select(line => (line.HasPhone, line.HasPc)));
            Assert.False(phones.Lines[0].CanHaveCode);
            Assert.Equal("OnlinePc · PhonesNever", phones.Lines[0].PcText);
        }

        [Fact]
        public async Task SharedLogin_OfAnOlderServer_IsShownOnlyWhileItWorks()
        {
            using var client = new AgencyServerClient(_server.Address);
            await client.LoginAsync("owner", "x");
            var shared = new JsonObject { ["name"] = "", ["login"] = "phone", ["rights"] = new JsonArray(), ["onPhone"] = true, ["onPc"] = false, ["isShared"] = true };
            _server.Phones = [new JsonObject { ["name"] = "Test One", ["rights"] = new JsonArray(), ["onPhone"] = true, ["onPc"] = false }, shared];
            var phones = new ServerPhonesViewModel(() => client, () => "");
            await phones.RefreshAsync();
            Assert.Equal(["Test One", "PhonesShared"], phones.Lines.Select(line => line.Title)); // it can still be switched off

            shared["isActive"] = false;
            await phones.RefreshAsync();
            Assert.Equal("Test One", Assert.Single(phones.Lines).Title);

            // A newer server says nothing about it at all.
            Assert.False(System.Text.Json.JsonSerializer.Deserialize<ServerPhonePerson>("""{"id":1,"name":"Test One"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!.IsShared);
        }

        [Fact]
        public void PhoneList_SaysWhoIsThereNow()
        {
            var now = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
            ServerPhonePerson Person(DateTime? seen, bool isOnline = false, bool isActive = true, DateTime? code = null) => new(1, "A", "a", false, isActive, [], null, "", seen, isOnline, 1, code);
            (string, PhoneState) State(ServerPhonePerson person) => ServerPhonesViewModel.StateOf(person, now);
            Assert.Equal(("PhonesOff", PhoneState.Off), State(Person(now, isOnline: true, isActive: false)));
            Assert.Equal(("PhonesOnline", PhoneState.Online), State(Person(now, isOnline: true, code: now.AddMinutes(5))));
            Assert.Equal(("PhonesWaitingFmt", PhoneState.Waiting), State(Person(null, code: now.AddMinutes(5))));
            Assert.Equal(("PhonesNever", PhoneState.Quiet), State(Person(null, code: now.AddMinutes(-1))));
            Assert.Equal(("PhonesMinutesFmt", PhoneState.Quiet), State(Person(now.AddMinutes(-59))));
            Assert.Equal(("PhonesHoursFmt", PhoneState.Quiet), State(Person(now.AddHours(-23))));
            Assert.StartsWith("03.01.2026", State(Person(now.AddDays(-2))).Item1);

            Assert.Equal("agencycontractor://join?s=192.168.1.5%3A8088&s=nas.ts.net%3A8088&c=abc", PhonePersonViewModel.QrText("abc", "192.168.1.5:8088", "nas.ts.net:8088"));
            Assert.Equal("agencycontractor://join?s=nas%3A1&c=abc", PhonePersonViewModel.QrText("abc", "nas:1", "NAS:1")); // the same address once
            Assert.Equal("agencycontractor://join?s=nas%3A1&c=abc", PhonePersonViewModel.QrText("abc", "nas:1", ""));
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

        [Theory]
        [InlineData("a", "b", ServerWay.Auto, "a b")]
        [InlineData("a", "b", ServerWay.Home, "a")]
        [InlineData("a", "b", ServerWay.Outside, "b")]
        [InlineData("a", "", ServerWay.Auto, "a")]
        [InlineData(" ", "b", ServerWay.Auto, "b")]
        [InlineData("a", "A", ServerWay.Auto, "a")]
        [InlineData("a", "", ServerWay.Outside, "")]
        public void TheWay_SaysWhichAddressesAreTried(string home, string outside, ServerWay way, string expected) =>
            Assert.Equal(expected, string.Join(" ", ServerAddresses.Of(home, outside, way)));

        /// <summary>An address where nothing listens.</summary>
        private static string Nowhere()
        {
            using var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            return $"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}";
        }

        [Fact]
        public async Task SignIn_TakesTheHome_AndOverTheInternetOnlyWhenTheHomeIsSilent()
        {
            using var other = new FakeServer();
            var settings = Settings(out var directory);
            async Task<Uri?> SignIn(string home, string outside, ServerWay way)
            {
                (settings.Settings.ServerAddress, settings.Settings.ServerOutsideAddress, settings.Settings.ServerWay, settings.Settings.ServerLogin) = (home, outside, way, "owner");
                settings.Settings.EncryptedServerPassword = string.Empty;
                var viewModel = new ServerAccountsViewModel(settings);
                viewModel.OpenCommand.Execute(viewModel.Accounts[0]);
                viewModel.Password = "x";
                await ContinueAsync(viewModel);
                using var session = viewModel.Session;
                return session?.Client.Address;
            }
            string here = _server.Address.ToString(), there = other.Address.ToString();

            Assert.Equal(_server.Address, await SignIn(here, there, ServerWay.Auto));
            Assert.Equal(other.Address, await SignIn(here, there, ServerWay.Outside));
            Assert.Equal(_server.Address, await SignIn(Nowhere(), here, ServerWay.Auto));
            Assert.Null(await SignIn(Nowhere(), here, ServerWay.Home));

            _server.IsStranger = true; // another network, and something else has the home address
            var before = _server.Logins;
            Assert.Equal(other.Address, await SignIn(here, there, ServerWay.Auto));
            Assert.Equal(before, _server.Logins); // it did not get the password
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task WrongPassword_IsNotTriedAtTheOtherAddress()
        {
            using var other = new FakeServer();
            var settings = Settings(out var directory);
            (settings.Settings.ServerAddress, settings.Settings.ServerOutsideAddress, settings.Settings.ServerLogin) = (_server.Address.ToString(), other.Address.ToString(), "owner");
            var viewModel = new ServerAccountsViewModel(settings);
            viewModel.OpenCommand.Execute(viewModel.Accounts[0]);
            viewModel.Password = "wrong";
            await ContinueAsync(viewModel);
            Assert.Equal(("ServerErrorWrongPassword", 0), (viewModel.Error, other.Logins));
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task SavedAddresses_AreCheckedAndForgetThePasswordOfAnotherServer()
        {
            var settings = Settings(out var directory);
            settings.Settings.ServerAddress = _server.Address.GetLeftPart(UriPartial.Authority);
            settings.Settings.EncryptedServerPassword = "kept";
            var viewModel = new DataSourceViewModel(settings, null!);
            Assert.False(viewModel.SaveAddressesCommand.CanExecute(null)); // nothing has changed

            viewModel.SetWayCommand.Execute("Home");
            await viewModel.SaveAddressesAsync();
            Assert.Equal((ServerWay.Home, "kept", "ServerWaySaved", false), (settings.Settings.ServerWay, settings.Settings.EncryptedServerPassword, viewModel.WayStatus, viewModel.IsWayStatusError));

            viewModel.OutsideAddress = "http://app.example.com";
            await viewModel.SaveAddressesAsync();
            Assert.Equal(("ServerErrorNeedsHttps", ""), (viewModel.WayStatus, settings.Settings.ServerOutsideAddress));

            viewModel.SetWayCommand.Execute("Auto");
            viewModel.OutsideAddress = Nowhere() + "/";
            await viewModel.SaveAddressesAsync();
            Assert.True(viewModel.IsWayStatusError); // saved, but it does not answer
            Assert.Equal((viewModel.OutsideAddress, string.Empty), (settings.Settings.ServerOutsideAddress, settings.Settings.EncryptedServerPassword));
            Assert.False(viewModel.OutsideAddress.EndsWith('/'));
            Assert.Equal((ServerWay.Auto, viewModel.OutsideAddress), new AppSettingsService(directory, suppressStartupNotifications: true).Settings is var saved ? (saved.ServerWay, saved.ServerOutsideAddress) : default);
            System.IO.Directory.Delete(directory, true);
        }

        [Theory]
        [InlineData(502, "ServerErrorNoConnection")]
        [InlineData(530, "ServerErrorNoConnection")]
        [InlineData(524, "ServerErrorSlow")]
        [InlineData(413, "ServerErrorTooBig")]
        public async Task WhatCloudflareAnswersInsteadOfTheServer_IsUnderstood(int status, string expected)
        {
            using var client = new AgencyServerClient(_server.Address);
            _server.Gateway = status;
            Assert.Equal(expected, (await Assert.ThrowsAsync<AgencyServerException>(() => client.LoginAsync("owner", "x"))).MessageKey);
            Assert.False(await client.IsThereAsync());
        }

        [Fact]
        public async Task TheSignInFromBefore_IsTheFirstAccount_AndIsStillChosen()
        {
            var settings = Settings(out var directory);
            (settings.Settings.ServerAddress, settings.Settings.ServerLogin, settings.Settings.ServerFolderId) = (_server.Address.ToString(), "owner", "f1");

            var first = new ServerAccountsViewModel(settings);
            Assert.True(first.IsList);
            first.OpenCommand.Execute(first.Accounts[0]);
            Assert.True(first is { IsSignIn: true, IsNew: false, CanGoBack: true }); // the password is missing
            first.RemembersPassword = false;
            first.Password = "secret-1";
            await ContinueAsync(first);
            first.Session!.Dispose();
            Assert.Equal((string.Empty, "f1"), (settings.Settings.EncryptedServerPassword, Assert.Single(settings.Settings.ServerAccounts).FolderId));

            var second = new ServerAccountsViewModel(settings);
            second.OpenCommand.Execute(second.Accounts[0]);
            second.Password = "secret-1";
            await ContinueAsync(second);
            second.Session!.Dispose();
            Assert.NotEmpty(settings.Settings.EncryptedServerPassword);
            Assert.DoesNotContain("secret-1", settings.Settings.EncryptedServerPassword);

            var usual = new ServerAccountsViewModel(settings);
            await usual.StartAsync();
            Assert.True(usual is { Session: null, IsList: true }); // also a single one: another can be added here

            var third = new ServerAccountsViewModel(settings, isRestart: true);
            await third.StartAsync();
            Assert.NotNull(third.Session);
            third.Session.Dispose();

            // A wrong one is not kept, or the program would send it at every start.
            settings.Settings.EncryptedServerPassword = LocalSecretProtection.Protect("wrong");
            var fourth = new ServerAccountsViewModel(settings, isRestart: true);
            await fourth.StartAsync();
            Assert.Equal((string.Empty, string.Empty, "ServerErrorWrongPassword", true), (fourth.Password, settings.Settings.EncryptedServerPassword, fourth.Error, fourth.IsSignIn));
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task Accounts_AreKeptApart_AndForgottenOneByOne()
        {
            using var other = new FakeServer();
            var settings = Settings(out var directory);
            var all = settings.Settings;
            async Task Add(string title, FakeServer server, string login)
            {
                var adding = new ServerAccountsViewModel(settings);
                adding.AddCommand.Execute(null);
                (adding.Title, adding.Address, adding.Login, adding.Password) = (title, server.Address.ToString(), login, "secret-" + title);
                await ContinueAsync(adding);
                Assert.Equal(string.Empty, adding.Error);
                adding.Session!.Dispose();
            }
            await Add("Work", _server, "owner");
            (all.ServerFolderId, all.ServerFolderName, all.SelectedCompanyId) = ("f1", "Agency", "firm");
            await Add("Test", other, "owner");
            Assert.Equal(["Work", "Test"], all.ServerAccounts.Select(account => account.Title));
            Assert.Equal(2, all.ServerAccounts.Select(account => account.Color).Distinct().Count());
            Assert.Equal((other.Address.GetLeftPart(UriPartial.Authority), string.Empty), (all.ServerAddress, all.SelectedCompanyId));
            Assert.Equal("f1", all.ServerAccounts[0].FolderId);
            Assert.Equal("secret-Work", LocalSecretProtection.Unprotect(all.ServerAccounts[0].EncryptedPassword));

            // The same login at the same server is the same account.
            await Add("Test 2", other, "OWNER");
            Assert.Equal(["Work", "Test 2"], all.ServerAccounts.Select(account => account.Title));

            // Two to choose from: nothing opens by itself, only after a restart of the program.
            var start = new ServerAccountsViewModel(settings);
            await start.StartAsync();
            Assert.True(start is { IsList: true, Session: null });
            var restart = new ServerAccountsViewModel(settings, isRestart: true);
            await restart.StartAsync();
            Assert.Equal(other.Address, restart.Session!.Client.Address);
            restart.Session.Dispose();

            // One chosen in the settings: only now the program belongs to it. Its folder is taken after the look of the other is put away.
            all.ServerFolderId = "t1";
            var chosen = new ServerAccountsViewModel(settings, isRestart: true, all.ServerAccounts[0].Id);
            all.ServerAccounts[0].EncryptedPassword = LocalSecretProtection.Protect("x");
            await chosen.StartAsync();
            Assert.Equal((_server.Address, all.ServerAccounts[0].Id, "f1"), (chosen.Session!.Client.Address, all.ServerAccountId, all.ServerAccounts[0].FolderId));
            Assert.Equal("t1", all.ServerAccounts[1].FolderId);
            chosen.Session.Dispose();
            ServerAccounts.Use(all, all.ServerAccounts[1]);

            start.EditCommand.Execute(start.Accounts[1]);
            start.Title = "Demo";
            start.ChooseColorCommand.Execute(start.Colors[4]);
            start.SaveCommand.Execute(null);
            Assert.Equal(("Demo · " + start.Accounts[1].Account.Host, ServerAccounts.Colors[4]), (start.Accounts[1].Place, start.Accounts[1].Color));

            start.EditCommand.Execute(start.Accounts[1]);
            start.Forget();
            Assert.Equal("Work", Assert.Single(all.ServerAccounts).Title);
            Assert.Equal((string.Empty, string.Empty, true), (all.ServerAddress, all.EncryptedServerPassword, start.IsList));
            start.EditCommand.Execute(start.Accounts[0]);
            start.Forget();
            Assert.True(start is { IsNew: true, CanGoBack: false });
            Assert.True(new ServerAccountsViewModel(settings).IsNew);
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public void ConnectingFromTheSettings_DoesNotOverwriteAnotherAccount()
        {
            var settings = Settings(out var directory);
            var all = settings.Settings;
            (all.ServerAddress, all.ServerLogin, all.ServerFolderId) = ("http://192.168.1.10:8088", "owner", "f1");
            var form = new DataSourceViewModel(settings, null!) { Address = "http://192.168.1.10:8089", Login = "owner", Password = "x" };
            var added = form.SaveAccount();
            Assert.Equal(["192.168.1.10", "192.168.1.10:8089"], ServerAccounts.All(all).Select(account => account.Host));
            Assert.Equal((string.Empty, "x"), (added.FolderId, LocalSecretProtection.Unprotect(added.EncryptedPassword)));
            Assert.Equal(("http://192.168.1.10:8088", "f1", all.ServerAccounts[0].Id), (all.ServerAddress, all.ServerFolderId, all.ServerAccountId)); // the open one goes on

            (form.Address, form.Password) = ("http://192.168.1.10:8088", "new");
            Assert.Same(all.ServerAccounts[0], form.SaveAccount());
            Assert.Equal((2, "f1", "new"), (ServerAccounts.All(all).Count, all.ServerFolderId, LocalSecretProtection.Unprotect(all.EncryptedServerPassword)));

            Assert.True(ServerAccounts.KeepFace(all, "Test Person", "fox"));
            Assert.False(ServerAccounts.KeepFace(all, "Test Person", "fox"));
            Assert.Equal("Test Person", all.ServerAccounts[0].Name);
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public async Task SavedAccounts_StandInTheSettings_AlsoWithAFolder()
        {
            using var other = new FakeServer();
            var settings = Settings(out var directory);
            var all = settings.Settings;
            var empty = new DataSourceViewModel(settings, null!);
            Assert.False(empty.ShowServerForm); // the folder is chosen
            empty.ChooseServerCommand.Execute(null);
            Assert.True(empty is { ShowServerForm: true, ShowAddresses: true, ShowAccounts: false });

            ServerAccount Add(string title, Uri address, string password)
            {
                var account = ServerAccounts.Add(all);
                (account.Title, account.Address, account.Login, account.EncryptedPassword) = (title, address.ToString(), "owner", LocalSecretProtection.Protect(password));
                return account;
            }
            var work = Add("Work", _server.Address, "x");
            var test = Add("Test", other.Address, "wrong");
            ServerAccounts.Use(all, work);

            var card = new DataSourceViewModel(settings, null!);
            card.ChooseServerCommand.Execute(null);
            Assert.True(card is { ShowAccounts: true, ShowServerForm: false, ShowAddresses: false, CanAddAccount: true });
            Assert.Equal(["owner · Work", "owner · Test"], card.Accounts.Select(row => row.Heading));
            Assert.DoesNotContain(card.Accounts, row => row.IsHere); // the program works with the folder

            Assert.True(await card.CanOpenAsync(work));
            Assert.Equal(string.Empty, card.Status);
            Assert.False(await card.CanOpenAsync(test));
            Assert.True(card is { ShowServerForm: true, Status: "ServerErrorWrongPassword", Password: "", Login: "owner", FormTitle: "owner · Test" });
            Assert.True(card.Accounts[1].NeedsPassword); // not sent again and again
            var logins = other.Logins;
            Assert.False(await card.CanOpenAsync(test));
            Assert.Equal((logins, other.Address.ToString()), (other.Logins, card.Address));
            Assert.Equal((work.Id, work.Address, false), (all.ServerAccountId, all.ServerAddress, all.UseServer)); // nothing was switched

            card.AddAccountCommand.Execute(null);
            Assert.True(card is { ShowServerForm: true, ShowAddresses: true, ShowSaveAddresses: false, CanAddAccount: false, Address: "", Login: "" });
            card.CancelAddingCommand.Execute(null);
            Assert.Equal((false, work.Address, "owner"), (card.ShowServerForm, card.Address, card.Login));

            work.Address = all.ServerAddress = Nowhere();
            Assert.False(await card.CanOpenAsync(work));
            Assert.True(card is { ShowServerForm: false, IsStatusError: true });
            Assert.False(card.Accounts[0].NeedsPassword); // no connection says nothing about the password

            settings.Settings.UseServer = true;
            await settings.SaveSettingsImmediate();
            var there = new DataSourceViewModel(new AppSettingsService(directory, suppressStartupNotifications: true), null!);
            Assert.Equal([true, false], there.Accounts.Select(row => row.IsHere));
            Assert.True(there is { ShowAccounts: true, ShowAddresses: true, ShowSaveAddresses: true, ShowServerForm: false });
            System.IO.Directory.Delete(directory, true);
        }

        [Fact]
        public void ChosenAccount_SurvivesTheRestart()
        {
            var start = Program.CreateRestartStartInfo("app.exe", "abc").Arguments.Split(' ');
            Assert.Equal((Program.RestartArgument, "abc"), (start[0], Program.AccountOf(start)));
            Assert.Equal(string.Empty, Program.AccountOf([Program.CreateRestartStartInfo("app.exe").Arguments]));
        }

        private static AppSettingsService Settings(out string directory)
        {
            directory = System.IO.Directory.CreateTempSubdirectory("server-workspace-").FullName;
            return new AppSettingsService(directory, suppressStartupNotifications: true);
        }

        private Task<ServerSession> OpenFolderAsync(string id, string name)
        {
            _server.Folders ??= new(new Dictionary<string, string> { ["f1"] = "Agency", ["f2"] = "Stavba" });
            return ServerSession.OpenAsync(new AgencyServerClient(_server.Address), "owner", "x", id, name);
        }

        [Theory]
        [InlineData("", "", "f1", null)] // the first time
        [InlineData("f2", "Stavba", "f2", null)]
        [InlineData("f2", "old name", "f2", null)] // renamed by somebody
        [InlineData("gone", "stavba", "f2", null)] // cleared: the same name, another number
        [InlineData("gone", "Deleted", "f1", "Deleted")] // told to the user
        public async Task Folder_IsFoundAgain(string id, string name, string expected, string? missing)
        {
            using var session = await OpenFolderAsync(id, name);
            Assert.Equal(expected, session.FolderId);
            Assert.Equal(expected == "f1" ? "Agency" : "Stavba", session.FolderName);
            Assert.Equal(missing, session.MissingFolder);
            Assert.True(await session.Files.RefreshAsync() || session.HasFolders); // the number is in every request, otherwise 410
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(3, false)] // only another time zone
        [InlineData(24 * 129, true)] // a PC that is still in August
        [InlineData(-24 * 2, true)]
        public async Task WrongDateOnThePc_IsFound(int hoursAhead, bool isWrong)
        {
            using var session = await ServerSession.OpenAsync(new AgencyServerClient(_server.Address) { Now = () => DateTimeOffset.UtcNow.AddHours(-hoursAhead) }, "owner", "x");
            Assert.Equal(isWrong, session.WrongClock != null);
            if (isWrong)
                Assert.InRange(session.WrongClock!.Value.TotalHours, hoursAhead - 0.1, hoursAhead + 0.1);
        }

        [Fact]
        public async Task OlderServer_StillWorks_WithItsOneFolder()
        {
            using var session = await ServerSession.OpenAsync(new AgencyServerClient(_server.Address), "owner", "x", "f2", "Stavba");
            Assert.False(session.HasFolders);
            Assert.Equal("Test server", session.FolderName);
            Assert.Null(session.MissingFolder);
        }

        [Fact]
        public async Task ProgramWithAGoneFolder_IsStopped_NotMovedToAnother()
        {
            using var session = await OpenFolderAsync("f2", "Stavba");
            _server.Folders!.TryRemove("f2", out _);
            var problem = await Assert.ThrowsAsync<AgencyServerException>(() => session.ReconnectAsync("owner", "x"));
            Assert.Equal("ServerFolderGone", problem.MessageKey);
            Assert.ThrowsAny<Exception>(() => session.Files.Write(Path.Combine(session.Root, "a.json"), [1]));
        }

        [Fact]
        public async Task HomeMenu_ShowsOnlyServerFolders_WithTheServer_AndOnlyPcFolders_WithoutIt()
        {
            var directory = System.IO.Directory.CreateTempSubdirectory("server-folders-").FullName;
            try
            {
                var onPc = System.IO.Directory.CreateDirectory(Path.Combine(directory, "OnPc")).FullName;
                var settings = new AppSettingsService(directory, suppressStartupNotifications: true);
                settings.Settings.RootFolderPath = onPc;
                settings.Settings.Workspaces = [new() { Path = onPc }];
                await settings.SaveSettingsImmediate();
                Assert.Equal(["OnPc"], Switch(settings).GetWorkspaces().Select(item => item.DisplayName));

                settings.Settings.UseServer = true;
                await settings.SaveSettingsImmediate();
                settings = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.Empty(Switch(settings).GetWorkspaces()); // not signed in yet
                var session = await OpenFolderAsync("f1", "Agency");
                ServerWorkspace.Open(session);
                settings.UseServerFolder(session.Root, "", "");
                settings.Settings.ServerFolderId = "f1";
                var service = Switch(settings);
                var items = service.GetWorkspaces().OrderBy(item => item.DisplayName).ToList();
                Assert.Equal(["Agency", "Stavba"], items.Select(item => item.DisplayName));
                Assert.True(items[0].IsActive);
                Assert.Equal("Agency", service.CurrentDisplayName);
                Assert.False(service.CanSwitchTo(items[0].FolderPath, out _));
                Assert.True(service.CanSwitchTo(items[1].FolderPath, out _));

                service.WritePendingSwitch(items[1].FolderPath);
                await settings.SaveSettingsImmediate();
                var next = new AppSettingsService(directory, suppressStartupNotifications: true);
                Assert.True(next.IsServerMode); // the server is not disconnected
                Assert.Equal(("f2", "Stavba", onPc), (next.Settings.ServerFolderId, next.Settings.ServerFolderName, next.Settings.FolderBeforeServer));
                Assert.Equal(onPc, Assert.Single(next.Settings.Workspaces).Path); // the folders of the PC are only hidden
            }
            finally
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }

            static WorkspaceSwitchService Switch(AppSettingsService settings)
            {
                var service = (WorkspaceSwitchService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorkspaceSwitchService));
                typeof(WorkspaceSwitchService).GetField("_appSettingsService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(service, settings);
                return service;
            }
        }

        [Fact]
        public async Task Folders_AreMade_Renamed_Deleted_AndBroughtBack()
        {
            var directory = System.IO.Directory.CreateTempSubdirectory("server-folders-").FullName;
            try
            {
                var settings = new AppSettingsService(directory, suppressStartupNotifications: true);
                ServerWorkspace.Open(await OpenFolderAsync("f1", "Agency"));
                string name = "", password = "", error = "";
                var folders = new ServerFoldersViewModel(settings, null!, dialog =>
                {
                    dialog.Name = name;
                    dialog.Password = password;
                    if (!dialog.CanSave)
                        return false;
                    var done = false;
                    dialog.Finished += () => done = true;
                    Task.Run(dialog.SaveAsync).Wait();
                    error = dialog.Error;
                    return done;
                });
                Assert.Equal(2, folders.Folders.Count);
                Assert.False(folders.HasTrash);

                name = "Agency";
                folders.CreateCommand.Execute(null);
                Assert.Equal("ServerFolderTaken", error);
                name = "Нова";
                folders.CreateCommand.Execute(null);
                Assert.Equal("Нова", _server.Folders!["new"]);

                name = "Головна";
                folders.RenameCommand.Execute(folders.Folders.First(line => line.Id == "f1"));
                Assert.Equal("Головна", _server.Folders["f1"]);
                Assert.Equal("Головна", settings.Settings.ServerFolderName); // it is the open one

                var stavba = new ServerFolderLine("f2", "Stavba", "", false);
                (name, password) = ("Stavb", _server.Password);
                folders.DeleteCommand.Execute(stavba); // another name: the button does nothing
                (name, password) = ("stavba", "");
                folders.DeleteCommand.Execute(stavba);
                Assert.True(_server.Folders.ContainsKey("f2"));
                password = "guess";
                folders.DeleteCommand.Execute(stavba);
                Assert.Equal("ServerFolderWrongPassword", error);
                (password, _server.WorksThere) = (_server.Password, "PC-2");
                folders.DeleteCommand.Execute(stavba);
                Assert.Equal("ServerFolderInUseFmt", error);
                Assert.True(_server.Folders.ContainsKey("f2"));
                _server.WorksThere = null;
                folders.DeleteCommand.Execute(stavba);
                Assert.False(_server.Folders.ContainsKey("f2"));

                await ServerWorkspace.Current!.RefreshFoldersAsync();
                folders = new ServerFoldersViewModel(settings, null!); // a test has no window thread, so the first one still refreshes itself
                Assert.Equal("f2", Assert.Single(folders.Trash).Id);
                folders.RestoreCommand.Execute(folders.Trash[0]);
                for (var i = 0; i < 100 && !_server.Folders.ContainsKey("f2"); i++)
                    await Task.Delay(20);
                Assert.Equal("Stavba", _server.Folders["f2"]);
            }
            finally
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task Backups_AreShownForTheOpenFolder_AndOneIsRestoredWithThePassword()
        {
            ServerWorkspace.Open(await OpenFolderAsync("f1", "Agency"));
            string password = "guess", error = "", reopened = "";
            ServerFolderDialogViewModel? asked = null;
            var backups = new ServerBackupsViewModel(dialog =>
            {
                asked = dialog;
                Assert.False(dialog.CanSave); // not without the password
                dialog.Password = password;
                Assert.True(dialog.CanSave);
                var done = false;
                dialog.Finished += () => done = true;
                Task.Run(dialog.SaveAsync).Wait();
                error = dialog.Error;
                return done;
            }, id =>
            {
                reopened = id;
                return Task.CompletedTask;
            });
            var isClosed = false;
            backups.Reopening += () => isClosed = true;
            await backups.RefreshAsync();
            Assert.False(backups.IsAvailable); // an older server

            for (var day = 1; day <= 5; day++)
                _server.Backups.Insert(0, $"2026-01-0{day}");
            await backups.RefreshAsync();
            Assert.True(backups.IsAvailable);
            Assert.Equal("f1", _server.LastFolder);
            Assert.Equal(5, backups.Lines.Count);

            await backups.MakeAsync();
            Assert.False(backups.IsStatusError);
            Assert.Equal("by-hand", backups.Lines[0].Backup.Id);

            var line = backups.Lines.First(item => item.Backup.Id == "2026-01-02");
            await backups.RestoreAsync(line);
            Assert.Equal(("ServerFolderWrongPassword", ""), (error, reopened));
            (password, _server.WorksThere) = (_server.Password, "PC-2");
            await backups.RestoreAsync(line);
            Assert.Equal(("ServerFolderInUseFmt", ""), (error, reopened));
            _server.WorksThere = null;
            _server.Backups.Remove("2026-01-02");
            await backups.RestoreAsync(line);
            Assert.Equal("ServerBackupNotFound", error);
            await backups.RestoreAsync(backups.Lines.First(item => item.Backup.Id == "2026-01-03"));
            Assert.Equal(("", "f1<2026-01-03"), (error, reopened));
            Assert.True(isClosed);
            Assert.True(asked!.IsDanger);
            Assert.False(asked.NeedsName);
        }

        [Fact]
        public void Backups_SayWhenSomethingIsWrong()
        {
            var now = new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
            ServerBackupList List(int people, ServerBackupProblem? problem, params DateTime[] at) =>
                new(people > 0 ? 1 : 0, people, problem, [.. at.Select(time => new ServerBackup("x", time, false, 1, 1, 1))]);
            Assert.Equal(("ServerBackupsNone", false), ServerBackupsViewModel.StateOf(List(1, null), now));
            Assert.Equal(("ServerBackupLastFmt", false), ServerBackupsViewModel.StateOf(List(1, null, now.AddHours(-9)), now));
            Assert.Equal(("ServerBackupOldFmt", true), ServerBackupsViewModel.StateOf(List(1, null, now.AddDays(-3)), now));
            Assert.Equal(("ServerBackupLastFmt", false), ServerBackupsViewModel.StateOf(List(0, null, now.AddDays(-3)), now)); // empty folder
            Assert.Equal(("ServerBackupProblemSpaceFmt", true), ServerBackupsViewModel.StateOf(List(1, new(now, "space"), now), now));
        }

        [Fact]
        public async Task CopyToAFolder_AsksWhere_AndTellsHowItEnded()
        {
            ServerWorkspace.Open(await OpenFolderAsync("f1", "Agency"));
            string? place = null;
            var asked = new List<string>();
            Func<Task<ServerFolderCopyResult>> answer = () => Task.FromResult(new ServerFolderCopyResult("copy", []));
            var backups = new ServerBackupsViewModel(_ => false, _ => Task.CompletedTask, pickPlace: () => place, copy: (_, to, _, _) =>
            {
                asked.Add(to);
                return answer();
            });
            Assert.True(backups.CanCopy);
            await backups.CopyAsync();
            Assert.Empty(asked); // changed their mind
            Assert.Equal("", backups.Status);

            place = "D:\\Copies";
            await backups.CopyAsync();
            Assert.Equal((1, "ServerCopyDoneFmt", false, false), (asked.Count, backups.Status, backups.IsStatusError, backups.IsBusy));
            answer = () => Task.FromResult(new ServerFolderCopyResult("copy", ["a.pdf"]));
            await backups.CopyAsync();
            Assert.Equal(("ServerCopyPartFmt", true), (backups.Status, backups.IsStatusError));
            answer = () => throw new DataTransferException("ServerCopyNoSpace");
            await backups.CopyAsync();
            Assert.Equal(("ServerCopyFailed ServerCopyNoSpace", true, false), (backups.Status, backups.IsStatusError, backups.IsCopying));
            answer = () => throw new OperationCanceledException();
            await backups.CopyAsync();
            Assert.Equal(("TransferCancelled", false, false), (backups.Status, backups.IsStatusError, backups.IsBusy));
        }

        [Fact]
        public async Task ServerFolder_IsLinkedWithTheFolderTheUserChooses()
        {
            var directory = System.IO.Directory.CreateTempSubdirectory("server-links-").FullName;
            try
            {
                var settings = new AppSettingsService(System.IO.Path.Combine(directory, "settings"), suppressStartupNotifications: true);
                ServerWorkspace.Open(await OpenFolderAsync("f1", "Agency"));
                _server.Files[".agency-workspace.json"] = Encoding.UTF8.GetBytes("{\"workspace_id\":\"one\"}");
                _server.Files["Firma/A/employee.json"] = [1];
                string Make(string name, string id)
                {
                    var folder = System.IO.Path.Combine(directory, name);
                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(folder, "SQLite"));
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "SQLite", "core.db"), "x");
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, ".agency-workspace.json"), $"{{\"workspace_id\":\"{id}\"}}");
                    return folder;
                }
                string mine = Make("Mine", "one"), foreign = Make("Foreign", "two"), copy = Make("Copy", "one");
                string? picked = null;
                var folders = new ServerFoldersViewModel(settings, null!, dialog =>
                {
                    (dialog.Name, dialog.Password) = ("Agency", _server.Password);
                    Task.Run(dialog.SaveAsync).Wait();
                    return true;
                }, _ => picked);
                ServerFolderLine Line(string id) => folders.Folders.First(line => line.Id == id);
                Assert.All(folders.Folders, line => Assert.False(line.IsLinked));

                await folders.LinkAsync(Line("f1")); // nothing was chosen
                picked = foreign;
                await folders.LinkAsync(Line("f1"));
                Assert.Equal((false, true), (Line("f1").IsLinked, folders.IsStatusError));
                picked = mine;
                await folders.LinkAsync(Line("f1"));
                Assert.Equal((mine, false), (Line("f1").Linked, folders.IsStatusError));

                await folders.LinkAsync(Line("f2")); // one folder of the PC for one folder of the server
                Assert.False(Line("f2").IsLinked);
                Assert.True(folders.IsStatusError);
                picked = copy;
                await folders.LinkAsync(Line("f2"));
                Assert.Equal(copy, Line("f2").Linked);
                Assert.Equal("f2", _server.LastFolder); // it was asked about that folder, not the open one

                await settings.SaveSettingsImmediate(); // otherwise it is written a moment later
                var again = new AppSettingsService(System.IO.Path.Combine(directory, "settings"), suppressStartupNotifications: true);
                Assert.Equal(mine, again.Settings.LinkedFolders["f1"]);
                folders.UnlinkCommand.Execute(Line("f2"));
                Assert.False(Line("f2").IsLinked);
                Assert.True(System.IO.File.Exists(System.IO.Path.Combine(copy, "SQLite", "core.db")));
            }
            finally
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }

        internal sealed class FakeServer : IDisposable
        {
            public static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            private readonly HttpListener _listener = new();
            public string Login { get; private set; } = "owner";
            /// <summary>The folder of the last question about the workspace.</summary>
            public string? LastFolder { get; private set; }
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
            /// <summary>Not our server.</summary>
            public bool IsStranger { get; set; }
            /// <summary>Something on the way answers instead of the server.</summary>
            public int Gateway { get; set; }
            public int Logins;
            public bool CanWrite { get; set; }
            /// <summary>Open in Word: it cannot be saved.</summary>
            public string? Locked { get; set; }
            private readonly ConcurrentDictionary<string, DateTime> _times = new();
            private readonly ConcurrentDictionary<string, bool> _folders = new(); // made on their own
            /// <summary>Somebody asked for this folder itself, without a file.</summary>
            public bool HasFolder(string path) => _folders.ContainsKey(path);
            public DateTime TimeOf(string name) => _times.GetValueOrDefault(name, Time);

            /// <summary>Somebody else saves the file.</summary>
            public void Put(string name, byte[] bytes)
            {
                Files[name] = bytes;
                _times[name] = _times.GetValueOrDefault(name, Time).AddSeconds(1);
            }

            /// <summary>Number and name. Null: an older server, which has only one folder.</summary>
            public ConcurrentDictionary<string, string>? Folders { get; set; }
            public ConcurrentDictionary<string, string> Trash { get; } = new();
            public string? WorksThere { get; set; }

            /// <summary>The newest first. Without any the server is an older one.</summary>
            public bool HasAi;
            /// <summary>Null: an older server.</summary>
            public bool? OldOnlyLook;
            public List<string> OldPcs = [];
            public string NeedsVersion = "", LastVersion = "";
            /// <summary>The person part of the workspace; empty for the owner.</summary>
            public string PersonJson = "";
            public (int Status, string Text) AiAnswer = (200, "{}");
            public List<(string Query, string Text)> AiQuestions { get; } = [];
            public (string Key, string Model)? Ai;
            public List<string> Backups { get; } = [];

            private (int, object?) Backup(string method, string path, string body)
            {
                if (Backups.Count == 0)
                    return (404, null);
                if (method == "GET")
                    return (200, new { firms = 1, people = 2, problem = (object?)null, backups = Backups.Select(id => new { id, at = Time, byHand = id == "by-hand", firms = 1, people = 2, bytes = 5_000_000L }) });
                if (!path.EndsWith("/restore"))
                {
                    Backups.Insert(0, "by-hand");
                    return (200, new { id = "by-hand" });
                }
                var asked = JsonNode.Parse(body)!;
                if ((string?)asked["password"] != Password)
                    return (422, null);
                if (WorksThere != null)
                    return (409, new { people = new[] { WorksThere } });
                return Backups.Contains((string)asked["id"]!) ? (200, new { id = $"{LastFolder}<{asked["id"]}" }) : (404, null);
            }

            private (int, object?) Folder(string method, string path, string body)
            {
                if (Folders is not { } folders)
                    return (404, null);
                if (method == "GET")
                    return (200, new
                    {
                        folders = folders.Select(f => new { id = f.Key, name = f.Value, firms = 1, people = 2, isFirst = f.Key == "f1", users = WorksThere == null ? [] : new[] { WorksThere } }),
                        trash = Trash.Select(f => new { id = f.Key, name = f.Value, firms = 1, people = 2, deletedAt = Time, untilAt = Time.AddDays(30) }),
                    });
                var asked = JsonNode.Parse(body)!;
                var name = (string?)asked["name"];
                var parts = path.Split('/');
                if (parts.Length == 3)
                {
                    if (folders.Values.Contains(name))
                        return (412, null);
                    folders["new"] = name!;
                    return (200, new { id = "new" });
                }
                var id = parts[3];
                if (parts[4] is "clear" or "delete" && (string?)asked["password"] != Password)
                    return (422, null);
                if (parts[4] is "clear" or "delete" && WorksThere != null)
                    return (409, new { people = new[] { WorksThere } });
                switch (parts[4])
                {
                    case "rename":
                        folders[id] = name!;
                        return (200, new { id });
                    case "clear":
                        folders.TryRemove(id, out var old);
                        Trash[id] = old!;
                        folders[id + "-2"] = old!;
                        return (200, new { id = id + "-2" });
                    case "delete":
                        folders.TryRemove(id, out var gone);
                        Trash[id] = gone!;
                        return (200, new { id });
                    default:
                        Trash.TryRemove(id, out var back);
                        folders[id] = back!;
                        return (200, new { id });
                }
            }

            /// <summary>What the program sent for each person; null: an older server.</summary>
            public List<JsonObject>? Phones { get; set; }
            public List<string> PhoneCalls { get; } = [];
            public bool HasPhoneFirms { get; set; } = true;
            public bool HasPcs { get; set; }
            public bool HasAdvances { get; set; }
            public bool HasCandidateDeletes { get; set; }
            public bool HasPasswords;

            private (int, object?) Phone(string method, string path, string body)
            {
                if (Phones is not { } people)
                    return (404, null);
                var until = DateTime.UtcNow.AddMinutes(10);
                if (method == "GET" && path.Length == 0)
                    return (200, new
                    {
                        people = people.Select((person, i) => new
                        {
                            id = i + 1, name = (string)person["name"]!, login = (string?)person["login"] ?? "maria", isShared = (bool?)person["isShared"] ?? false, isActive = (bool?)person["isActive"] ?? true, rights = person["rights"], lines = person["lines"], limits = person["limits"], onPhone = person["onPhone"], onPc = person["onPc"],
                            device = "", lastSeen = (DateTime?)null, isOnline = false, phones = 0, codeUntil = until.AddSeconds(-30),
                        }),
                        folders = new[] { new { line = "line-1", name = "Agency" }, new { line = "line-2", name = "Stavba" } }, outside = "", now = DateTime.UtcNow, pcs = HasPcs, advances = HasAdvances, candidateDeletes = HasCandidateDeletes, passwords = HasPasswords,
                    });
                if (path == "firms")
                    return !HasPhoneFirms ? (404, null) : (200, new object[]
                    {
                        new { line = "line-1", firms = Array.Empty<object>() },
                        new { line = "line-2", firms = new[]
                        {
                            new { id = "f4", name = "Zeta", agency = "", isHidden = false }, new { id = "f3", name = "Gama", agency = "Two", isHidden = true },
                            new { id = "f2", name = "Beta", agency = "two", isHidden = false }, new { id = "f1", name = "Alfa", agency = "One", isHidden = false },
                        } },
                    });
                if (path.EndsWith("/history"))
                    return (200, new[] { new { at = until, action = "phone-card", folder = "Stavba", what = "Novák Jan", file = "" } });
                var asked = body.Length > 0 ? JsonNode.Parse(body)!.AsObject() : null;
                if (path.Length == 0)
                {
                    if ((string)asked!["login"]! == "taken")
                        return (409, null);
                    people.Add(asked);
                    return (200, new { id = people.Count, login = (string)asked["login"]!, password = (string?)asked["password"] ?? "made-password", code = (bool)asked["onPhone"]! ? "made-code" : null, codeUntil = until });
                }
                if (asked != null && !path.EndsWith("/password"))
                {
                    people[int.Parse(path) - 1] = asked;
                    return (204, null);
                }
                PhoneCalls.Add(path);
                return path.EndsWith("/code") ? (200, new { id = 1, login = "maria", password = (string?)null, code = (string?)"other", codeUntil = (DateTime?)until })
                    : path.EndsWith("/password") ? (200, new { id = 1, login = "maria", password = (string?)asked?["password"] ?? "next", code = (string?)null, codeUntil = (DateTime?)null }) : (204, null);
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
                    if (Gateway != 0)
                        Finish(context, Gateway, "<html>"u8.ToArray());
                    else if (path == "/api/health")
                        Finish(context, 200, IsStranger ? "<html>router</html>"u8.ToArray() : """{"status":"ok"}"""u8.ToArray());
                    else if (path == "/api/login")
                    {
                        Interlocked.Increment(ref Logins);
                        LastVersion = request.Headers["X-Version"] ?? "";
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
                    else if (path == "/api/ai/ask")
                    {
                        using var reader = new StreamReader(request.InputStream);
                        AiQuestions.Add((request.Url!.Query, await reader.ReadToEndAsync()));
                        Finish(context, AiAnswer.Status, Encoding.UTF8.GetBytes(AiAnswer.Text));
                    }
                    else if (path == "/api/old-programs" && OldOnlyLook == null)
                        Finish(context, 404, []);
                    else if (path == "/api/old-programs")
                    {
                        using var reader = new StreamReader(request.InputStream);
                        if (request.HttpMethod == "POST")
                            OldOnlyLook = (bool)JsonNode.Parse(await reader.ReadToEndAsync())!["isOn"]!;
                        Finish(context, 200, JsonSerializer.SerializeToUtf8Bytes(new { isOn = OldOnlyLook, needed = "0.2.34", days = 30, pcs = OldPcs.Select(name => new { name, version = "0.2.33", seenAt = DateTime.UtcNow }) }));
                    }
                    else if (path == "/api/ai" && !HasAi)
                        Finish(context, 404, []);
                    else if (path == "/api/ai")
                    {
                        using var reader = new StreamReader(request.InputStream);
                        var asked = request.HttpMethod == "POST" ? JsonNode.Parse(await reader.ReadToEndAsync())! : null;
                        if ((string?)asked?["key"] is "bad")
                        {
                            Finish(context, 400, []);
                            return;
                        }
                        Ai = asked != null ? ((string)asked["key"]!, (string)asked["model"]!) : request.HttpMethod == "DELETE" ? null : Ai;
                        Finish(context, 200, JsonSerializer.SerializeToUtf8Bytes(new { isOn = Ai != null, texts = 1, pictures = 2, textsADay = 100, picturesADay = 20, documents = 3, documentsADay = 200 }));
                    }
                    else if (path.StartsWith("/api/phones"))
                    {
                        using var reader = new StreamReader(request.InputStream);
                        var (status, answer) = Phone(request.HttpMethod, path["/api/phones".Length..].TrimStart('/'), await reader.ReadToEndAsync());
                        Finish(context, status, answer == null ? [] : JsonSerializer.SerializeToUtf8Bytes(answer));
                    }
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
                    else if (path.StartsWith("/api/folders"))
                    {
                        using var reader = new StreamReader(request.InputStream);
                        var (status, answer) = Folder(request.HttpMethod, path, await reader.ReadToEndAsync());
                        Finish(context, status, answer == null ? [] : JsonSerializer.SerializeToUtf8Bytes(answer));
                    }
                    else if (Folders is { } known && !known.ContainsKey(request.Headers["X-Folder"] ?? ""))
                        Finish(context, 410, []);
                    else if (path == "/api/workspace" && (LastFolder = request.Headers["X-Folder"]) != "?")
                        Finish(context, 200, Encoding.UTF8.GetBytes("""{"name":"Test server","id":"server-1","canWrite":false,"db":{"database":"agency_app","user":"agency_program","password":"p"}}""".Replace("false", CanWrite ? "true" : "false").Replace("\"db\":", PersonJson + (NeedsVersion.Length > 0 ? $"\"needsVersion\":\"{NeedsVersion}\"," : "") + "\"db\":")));
                    else if (path.StartsWith("/api/workspace/backups"))
                    {
                        LastFolder = request.Headers["X-Folder"];
                        using var reader = new StreamReader(request.InputStream);
                        var (status, answer) = Backup(request.HttpMethod, path, await reader.ReadToEndAsync());
                        Finish(context, status, answer == null ? [] : JsonSerializer.SerializeToUtf8Bytes(answer));
                    }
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
