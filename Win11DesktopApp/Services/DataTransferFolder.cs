using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    public enum TransferFolderState
    {
        SameAgency,
        /// <summary>Nothing is in the folder of this PC: it gets a whole copy.</summary>
        EmptyFolder,
        /// <summary>Nobody is in the folder of the server yet: it gets a whole copy.</summary>
        EmptyServer,
        /// <summary>One side does not say whose data it has: the user has to be sure.</summary>
        Unknown,
        OtherAgency,
        /// <summary>There are files, but not of this program.</summary>
        NotOurs,
        /// <summary>It lies inside a folder with data of the program.</summary>
        InsideAnother,
        NoData,
        Pending,
        Missing,
        /// <summary>Another folder of the server is linked with it.</summary>
        Taken,
    }

    /// <param name="LastTransfer">Between this folder and this folder of the server.</param>
    public sealed record TransferFolderCheck(TransferFolderState State, DateTime? LastTransfer = null)
    {
        public bool IsAllowed => State <= TransferFolderState.Unknown;
    }

    /// <summary>What has to be known about the open folder of the server to judge a folder of this PC.</summary>
    /// <param name="AgencyId">Null when the server has no passport yet.</param>
    public sealed record TransferServerSide(string ServerId, string? AgencyId, bool HasPeople)
    {
        /// <param name="folderId">Another folder of the server than the open one.</param>
        internal static async Task<TransferServerSide> ReadAsync(ServerSession session, CancellationToken cancel = default, string? folderId = null)
        {
            var tree = await session.Client.GetTreeAsync(string.Empty, cancel, folderId).ConfigureAwait(false) ?? throw new AgencyServerException("ServerErrorNotOurServer");
            var id = tree.Entries.Any(entry => entry.P == FolderService.WorkspacePassportFileName)
                ? DataTransferFolder.AgencyIn(await Task.Run(() => session.Client.GetWorkspaceFile(FolderService.WorkspacePassportFileName, folderId), cancel).ConfigureAwait(false))
                : null;
            var serverId = folderId == null ? session.ServerId : (await session.Client.GetWorkspaceAsync(cancel, folderId).ConfigureAwait(false)).Id ?? string.Empty;
            return new TransferServerSide(serverId, id, DataTransferFolder.HasPeople(tree.Entries.Select(entry => entry.P)));
        }
    }

    /// <summary>Judges a folder of this PC before anything is compared. It only reads.</summary>
    public static class DataTransferFolder
    {
        internal static string MemoryFile(string folder, string serverId) => IO.Path.Combine(folder, "SQLite", $"server-transfer-{serverId}.json.gz");

        internal static bool HasData(string folder) => IO.File.Exists(IO.Path.Combine(folder, "SQLite", "core.db"));

        internal static bool HasPending(string folder)
        {
            var pending = IO.Path.Combine(folder, "SQLite", "PendingChanges");
            return IO.Directory.Exists(pending) && IO.Directory.EnumerateFiles(pending, "*.json", IO.SearchOption.AllDirectories).Any();
        }

        internal static bool HasPeople(IEnumerable<string> paths) => paths.Any(path => path.EndsWith("/employee.json", StringComparison.OrdinalIgnoreCase));

        public static TransferFolderCheck Check(string folder, bool toServer, TransferServerSide server)
        {
            try
            {
                return Judge(folder, toServer, server);
            }
            catch (Exception ex) when (ex is IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                LoggingService.LogWarning("DataTransferFolder.Check", ex.Message);
                return new(TransferFolderState.Missing);
            }
        }

        /// <summary>A link serves both ways, so it is enough when data can go one of them.</summary>
        public static TransferFolderCheck CheckLink(string folder, TransferServerSide server) =>
            Check(folder, toServer: false, server) is { IsAllowed: false } refused
                ? Check(folder, toServer: true, server) is { IsAllowed: true } allowed ? allowed : refused
                : Check(folder, toServer: false, server);

        private static TransferFolderCheck Judge(string folder, bool toServer, TransferServerSide server)
        {
            if (ServerWorkspace.IsServerPath(folder) || !IO.Directory.Exists(folder))
                return new(TransferFolderState.Missing);
            if (IO.Directory.GetParent(folder.TrimEnd('\\', '/')) == null || folder.TrimEnd('\\', '/').EndsWith(':'))
                return new(TransferFolderState.NotOurs); // a whole disk

            if (!HasData(folder))
            {
                if (toServer)
                    return new(TransferFolderState.NoData);
                for (var parent = IO.Directory.GetParent(folder); parent != null; parent = parent.Parent)
                    if (HasData(parent.FullName))
                        return new(TransferFolderState.InsideAnother);
                return new(IO.Directory.EnumerateFileSystemEntries(folder).All(path => IO.Path.GetFileName(path).ToLowerInvariant() is "desktop.ini" or "thumbs.db")
                    ? TransferFolderState.EmptyFolder
                    : TransferFolderState.NotOurs);
            }

            if (HasPending(folder))
                return new(TransferFolderState.Pending);
            var memory = new IO.FileInfo(MemoryFile(folder, server.ServerId));
            DateTime? last = memory.Exists ? memory.LastWriteTime : null;
            var passport = IO.Path.Combine(folder, FolderService.WorkspacePassportFileName);
            var here = IO.File.Exists(passport) ? AgencyIn(IO.File.ReadAllBytes(passport)) : null;
            if (toServer && last == null && !server.HasPeople)
                return new(TransferFolderState.EmptyServer);
            return new(here == null || server.AgencyId == null ? TransferFolderState.Unknown
                : string.Equals(here, server.AgencyId, StringComparison.OrdinalIgnoreCase) ? TransferFolderState.SameAgency
                : TransferFolderState.OtherAgency, last);
        }

        internal static string? AgencyIn(byte[] passport)
        {
            try
            {
                return JsonNode.Parse(new IO.MemoryStream(passport))?["workspace_id"]?.ToString() is { Length: > 0 } id ? id : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
