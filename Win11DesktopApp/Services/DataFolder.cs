using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Data.Sqlite;
using Win11DesktopApp.Helpers;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    public enum DataFolderState
    {
        Ready,
        NotChosen,
        /// <summary>The folder is not there: renamed, a disk that is not connected, OneDrive that is not signed in.</summary>
        Missing,
        /// <summary>No answer in time, or the user did not want to wait for it.</summary>
        Silent,
        /// <summary>Nothing of the program in it. Only here a new database may be made, and only when the user says so.</summary>
        Empty,
        /// <summary>Data of the program but no database: OneDrive may still be loading. A new one would hide the old one.</summary>
        NoDatabase,
        Damaged,
        Busy,
        /// <summary>Not checked: the last start never got as far as the main window.</summary>
        LastStartFailed,
    }

    /// <param name="Details">For somebody who can help; not translated.</param>
    public sealed record DataFolderCheck(DataFolderState State, string Folder, string Details = "")
    {
        public bool IsReady => State == DataFolderState.Ready;
        public string Name => AppSettingsService.SafeWorkspaceDisplayName(Folder);
        public string Reason => string.Format(DataFolder.Res("ConnectReason" + State), Name);
    }

    /// <summary>
    /// Looks whether a folder of this PC can be worked with, without making anything in it. The program itself never makes
    /// a new folder or database in place of one that has disappeared: it would look as if all the data were gone.
    /// </summary>
    public static class DataFolder
    {
        internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(25);
        private static string _opened = string.Empty;

        /// <summary>The folder this run works with; nothing is made inside when it has disappeared. Empty: with the server or without data.</summary>
        internal static string Opened { get => _opened; set => _opened = AppSettingsService.NormalizeWorkspacePath(value); }

        public static bool IsThere(string folder) => IO.Directory.Exists(folder);

        /// <summary>Before any folder is made on this PC.</summary>
        internal static void RefuseWhenGone(string path)
        {
            var opened = _opened;
            if (opened.Length == 0 || IO.Directory.Exists(opened))
                return;
            var full = AppSettingsService.NormalizeWorkspacePath(path);
            if (full.StartsWith(opened, StringComparison.OrdinalIgnoreCase) && (full.Length == opened.Length || full[opened.Length] is '\\' or '/'))
                throw new IO.DirectoryNotFoundException(string.Format(Res("ConnectReasonMissing"), AppSettingsService.SafeWorkspaceDisplayName(opened)));
        }

        /// <summary>Not on the thread of the windows: a network folder that is switched off holds it for a long time.</summary>
        public static async Task<DataFolderCheck> CheckAsync(string folder, TimeSpan? patience = null)
        {
            var check = Task.Run(() => Check(folder));
            return await Task.WhenAny(check, Task.Delay(patience ?? Patience)) == check ? await check : new DataFolderCheck(DataFolderState.Silent, folder);
        }

        public static DataFolderCheck Check(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return new(DataFolderState.NotChosen, string.Empty);
            try
            {
                if (!IO.Directory.Exists(folder))
                    return new(DataFolderState.Missing, folder, folder);
                var databases = IO.Path.Combine(folder, "SQLite");
                var main = IO.Path.Combine(databases, "core.db");
                if (!IO.File.Exists(main))
                    return new(HasTraces(folder) ? DataFolderState.NoDatabase : DataFolderState.Empty, folder, main);
                if (Read(folder, main, "SELECT length(payload_json) FROM app_database WHERE id = 1", out var saved) is { } problem)
                    return problem;
                var second = IO.Path.Combine(databases, "app.db");
                if (IO.File.Exists(second))
                    return Read(folder, second, "SELECT count(*) FROM sqlite_master", out _) ?? new(DataFolderState.Ready, folder);
                // Salaries' history and the log are in the second one; every start of the program makes it.
                return new(saved > 0 && HasPeople(folder) ? DataFolderState.NoDatabase : DataFolderState.Ready, folder, second);
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException)
            {
                return new(DataFolderState.Busy, folder, ex.Message);
            }
        }

        /// <summary>Null when it can be read.</summary>
        private static DataFolderCheck? Read(string folder, string file, string question, out long answer)
        {
            answer = 0;
            var name = IO.Path.GetFileName(file);
            using (var stream = new IO.FileStream(file, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.ReadWrite | IO.FileShare.Delete))
            {
                var start = new byte[16];
                if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length || !start.AsSpan().SequenceEqual("SQLite format 3\0"u8))
                    return new(DataFolderState.Damaged, folder, $"{name}: {stream.Length} B, not a database");
            }
            try
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5 }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = question;
                answer = command.ExecuteScalar() is long number ? number : 0;
                return null;
            }
            catch (SqliteException ex)
            {
                return ex.SqliteErrorCode switch
                {
                    8 => null, // left open by a program that was switched off: an ordinary opening repairs it
                    1 or 11 or 26 => new(DataFolderState.Damaged, folder, $"{name}: {ex.Message}"),
                    _ => new(DataFolderState.Busy, folder, $"{name}: {ex.Message}"),
                };
            }
        }

        private static bool HasTraces(string folder) =>
            IO.File.Exists(FolderService.GetWorkspacePassportPath(folder)) || IO.Directory.Exists(IO.Path.Combine(folder, "SQLite")) || HasPeople(folder);

        /// <summary>A folder of a firm with its people.</summary>
        private static bool HasPeople(string folder)
        {
            IEnumerable<string> names = FolderNames.AllEmployeesFolderNames;
            return IO.Directory.EnumerateDirectories(folder).Any(firm => names.Any(name => IO.Directory.Exists(IO.Path.Combine(firm, name))));
        }

        /// <summary>A new, empty database, after the user has said yes.</summary>
        public static void Create(AppSettingsService settings, string folder) =>
            new CoreDbService(new FolderService(settings, folder)).EnsureInitialized();

        /// <summary>The user has chosen this folder: the same rules everywhere.</summary>
        /// <param name="confirms">Asks whether to make a new database; null when this person may not.</param>
        /// <returns>The folder can be opened. Otherwise <paramref name="check"/> says why; still Empty: the user said no.</returns>
        public static bool TryAccept(AppSettingsService settings, string folder, Func<DataFolderCheck, bool>? confirms, out DataFolderCheck check)
        {
            check = Check(folder);
            if (check.State != DataFolderState.Empty || confirms?.Invoke(check) != true)
                return check.IsReady;
            try
            {
                Create(settings, folder);
                check = Check(folder);
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or SqliteException)
            {
                check = new(DataFolderState.Busy, folder, ex.Message);
            }
            return check.IsReady;
        }

        internal static bool AskToCreate(DataFolderCheck check) =>
            AppMessageBox.Show(string.Format(Res("ConnectCreateAsk"), check.Name), Res("ConnectCreateTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        internal static string Res(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }

    /// <summary>
    /// A note on this PC that a start has begun, taken away when the main window is there. Found at the next start, the
    /// program asks at once where to work instead of trying the same again.
    /// </summary>
    internal sealed class StartMark(string directory)
    {
        private readonly string _file = IO.Path.Combine(directory, "start-not-finished");

        public bool IsThere => IO.File.Exists(_file);

        public void Set() => Quietly(() => IO.File.WriteAllText(_file, string.Empty));

        public void Remove() => Quietly(() => IO.File.Delete(_file));

        private static void Quietly(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException)
            {
                LoggingService.LogWarning("StartMark", ex.Message);
            }
        }
    }
}
