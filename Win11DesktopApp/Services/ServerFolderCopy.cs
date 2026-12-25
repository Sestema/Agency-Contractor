using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <param name="Failed">Files and records the copy does not have.</param>
    public sealed record ServerFolderCopyResult(string Folder, IReadOnlyList<string> Failed);

    /// <summary>
    /// A whole copy of the open folder of the server on this PC, only when the user asks for it: the files and the SQLite
    /// databases, so the program can work with it as with any folder. Every copy is a new folder, nothing is replaced,
    /// and the server is only read.
    /// </summary>
    public sealed class ServerFolderCopy(ServerSession session, AppSettingsService settings, Func<DbConnection>? connectToServer = null)
    {
        private const int Rounds = 3;
        /// <summary>It lies in the copy until everything is there. The ending keeps it out of the comparison.</summary>
        internal const string UnfinishedMark = "КОПІЯ НЕ ЗАВЕРШЕНА.tmp";

        /// <param name="place">The folder the user chose: the copy becomes a new folder in it.</param>
        public async Task<ServerFolderCopyResult> MakeAsync(string place, IProgress<DataTransferProgress>? progress = null, CancellationToken cancel = default)
        {
            place = IO.Path.GetFullPath(place);
            CheckPlace(place);
            progress?.Report(new("TransferStepFiles", 0, 0));
            await CheckSpaceAsync(place, cancel).ConfigureAwait(false);

            var folder = NewFolder(place, session.FolderName, DateTime.Now);
            var mark = IO.Path.Combine(folder, UnfinishedMark);
            try
            {
                IO.Directory.CreateDirectory(folder);
                IO.File.WriteAllText(mark, string.Empty);
                var failed = await FillAsync(folder, progress, cancel).ConfigureAwait(false);
                IO.File.Delete(mark);
                return new ServerFolderCopyResult(folder, failed);
            }
            catch
            {
                Remove(folder);
                throw;
            }
        }

        private async Task<IReadOnlyList<string>> FillAsync(string folder, IProgress<DataTransferProgress>? progress, CancellationToken cancel)
        {
            for (var round = 1; ; round++)
            {
                var transfer = new DataTransferService(session, settings, folder, toServer: false, connectToServer);
                try
                {
                    var plan = await transfer.CompareAsync(progress, cancel).ConfigureAwait(false);
                    FollowTheServer(plan);
                    var result = await transfer.ApplyAsync(plan, progress, cancel).ConfigureAwait(false);
                    if (result.Failed.Count == 0 || round == Rounds)
                        return [.. result.Failed.Select(item => item.Label)];
                }
                catch (DataTransferException ex) when (ex.Message == "TransferErrorChanged" && round < Rounds)
                {
                    LoggingService.LogInfo("ServerFolderCopy", "Changed on the server meanwhile, once more"); // others may go on working
                }
            }
        }

        /// <summary>Nobody works in the copy, so there is nothing to ask: it becomes what the server is.</summary>
        internal static void FollowTheServer(TransferPlan plan)
        {
            foreach (var item in plan.Items)
            {
                item.TakeSource = true;
                item.Keep = item.Source != null; // never false for something of the server: that would remove it there
            }
        }

        private static void CheckPlace(string place)
        {
            if (ServerWorkspace.IsServerPath(place) || !IO.Directory.Exists(place))
                throw new DataTransferException("ServerCopyNoPlace");
            for (var folder = new IO.DirectoryInfo(place); folder != null; folder = folder.Parent)
                if (DataTransferFolder.HasData(folder.FullName))
                    throw new DataTransferException("ServerCopyInsideAnother");
        }

        private async Task CheckSpaceAsync(string place, CancellationToken cancel)
        {
            var tree = await session.Client.GetTreeAsync(string.Empty, cancel).ConfigureAwait(false) ?? throw new AgencyServerException("ServerErrorNotOurServer");
            var needed = tree.Entries.Where(entry => entry.S > 0).Sum(entry => entry.S);
            long free;
            try
            {
                free = new IO.DriveInfo(place).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is ArgumentException or IO.IOException or UnauthorizedAccessException)
            {
                return; // a folder of the network does not say it
            }
            if (free < needed + needed / 10 + (100L << 20)) // the databases come on top
                throw new DataTransferException("ServerCopyNoSpace");
        }

        internal static string NewFolder(string place, string name, DateTime now)
        {
            var clean = string.Concat(name.Select(letter => IO.Path.GetInvalidFileNameChars().Contains(letter) ? '_' : letter)).Trim(' ', '.');
            var path = IO.Path.Combine(place, $"{(clean.Length > 0 ? clean : "Agency")} {now:yyyy-MM-dd HH-mm}");
            var free = path;
            for (var number = 2; IO.Directory.Exists(free) || IO.File.Exists(free); number++)
                free = $"{path} ({number})";
            return free;
        }

        /// <summary>Only the folder made here a moment ago. What cannot be removed keeps its mark.</summary>
        private static void Remove(string folder)
        {
            try
            {
                foreach (var part in IO.Directory.Exists(folder) ? IO.Directory.GetDirectories(folder) : [])
                    IO.Directory.Delete(part, recursive: true);
                if (IO.Directory.Exists(folder))
                    IO.Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException)
            {
                LoggingService.LogWarning("ServerFolderCopy.Remove", ex.Message);
            }
        }
    }
}
