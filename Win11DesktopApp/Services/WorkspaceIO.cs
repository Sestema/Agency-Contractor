using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <summary>The server refused a change on purpose, so trying again by itself makes no sense.</summary>
    public abstract class ServerRefusedException(string messageKey, Exception? inner = null) : IOException(ServerWorkspace.Text(messageKey), inner);

    /// <summary>Thrown on any attempt to change server files while the server is view-only.</summary>
    public sealed class ServerViewOnlyException() : ServerRefusedException(ServerWorkspace.NeedsVersion != null ? "ServerOldProgramError" : "ServerViewOnlyError");

    /// <summary>Somebody else saved the file after this program had read it. Nothing was overwritten.</summary>
    public sealed class ServerChangedException(Exception? inner = null) : ServerRefusedException("ServerErrorChanged", inner);

    /// <summary>The owner has not opened this to the person who is signed in.</summary>
    public sealed class ServerNoRightException(Exception? inner = null) : ServerRefusedException("ServerErrorNoRight", inner);

    /// <summary>Stands in for <see cref="IO.File"/> in the whole program, see GlobalUsings.cs.</summary>
    public static class WorkspaceFile
    {
        private static readonly DateTime NoTime = DateTime.FromFileTimeUtc(0);

        public static bool Exists(string? path) =>
            ServerWorkspace.IsServerPath(path) ? ServerWorkspace.Files.FindFile(path!) != null : IO.File.Exists(path);

        public static byte[] ReadAllBytes(string path) =>
            ServerWorkspace.IsServerPath(path) ? ServerWorkspace.Files.Read(path) : IO.File.ReadAllBytes(path);

        public static Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancel = default) =>
            ServerWorkspace.IsServerPath(path) ? Task.Run(() => ServerWorkspace.Files.Read(path), cancel) : IO.File.ReadAllBytesAsync(path, cancel);

        public static string ReadAllText(string path) => ReadAllText(path, Encoding.UTF8);

        public static string ReadAllText(string path, Encoding encoding)
        {
            if (!ServerWorkspace.IsServerPath(path))
                return IO.File.ReadAllText(path, encoding);
            using var reader = new StreamReader(new MemoryStream(ServerWorkspace.Files.Read(path)), encoding, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        public static string[] ReadAllLines(string path, Encoding? encoding = null)
        {
            if (!ServerWorkspace.IsServerPath(path))
                return IO.File.ReadAllLines(path, encoding ?? Encoding.UTF8);
            using var reader = new StringReader(ReadAllText(path, encoding ?? Encoding.UTF8));
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            return [.. lines];
        }

        public static IO.FileStream OpenRead(string path) => new WorkspaceFileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        public static IO.FileStream Create(string path) => new WorkspaceFileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        public static IO.FileStream Open(string path, FileMode mode, FileAccess access, FileShare share = FileShare.None) => new WorkspaceFileStream(path, mode, access, share);

        public static void WriteAllText(string path, string? text) => WriteAllText(path, text, NoMark);

        public static void WriteAllText(string path, string? text, Encoding encoding)
        {
            if (ServerWorkspace.IsServerPath(path))
                ServerWorkspace.Files.Write(path, Encode(text, encoding));
            else
                IO.File.WriteAllText(path, text, encoding);
        }

        public static void WriteAllBytes(string path, byte[] bytes)
        {
            if (ServerWorkspace.IsServerPath(path))
                ServerWorkspace.Files.Write(path, bytes);
            else
                IO.File.WriteAllBytes(path, bytes);
        }

        public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancel = default) =>
            ServerWorkspace.IsServerPath(path) ? Task.Run(() => ServerWorkspace.Files.Write(path, bytes), cancel) : IO.File.WriteAllBytesAsync(path, bytes, cancel);

        public static void AppendAllText(string path, string? text) => AppendAllText(path, text, NoMark);

        public static void AppendAllText(string path, string? text, Encoding encoding)
        {
            if (ServerWorkspace.IsServerPath(path))
                ServerWorkspace.Files.Append(path, Exists(path) ? encoding.GetBytes(text ?? string.Empty) : Encode(text, encoding));
            else
                IO.File.AppendAllText(path, text, encoding);
        }

        public static Task AppendAllTextAsync(string path, string? text, Encoding encoding, CancellationToken cancel = default) =>
            ServerWorkspace.IsServerPath(path) ? Task.Run(() => AppendAllText(path, text, encoding), cancel) : IO.File.AppendAllTextAsync(path, text, encoding, cancel);

        private static readonly Encoding NoMark = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>The same bytes that System.IO writes, with the mark of the encoding at the start.</summary>
        internal static byte[] Encode(string? text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text ?? string.Empty)];

        public static void Copy(string source, string target) => Copy(source, target, overwrite: false);

        public static void Copy(string source, string target, bool overwrite)
        {
            switch (ServerWorkspace.IsServerPath(source), ServerWorkspace.IsServerPath(target))
            {
                case (false, false):
                    IO.File.Copy(source, target, overwrite);
                    break;
                case (true, true):
                    ServerWorkspace.Files.Copy(source, target, overwrite);
                    break;
                case (false, true):
                    ServerWorkspace.Files.Write(target, IO.File.ReadAllBytes(source), mustBeNew: !overwrite);
                    break;
                case (true, false):
                    var bytes = ServerWorkspace.Files.Read(source);
                    using (var stream = new IO.FileStream(target, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write))
                        stream.Write(bytes);
                    break;
            }
        }

        public static void Move(string source, string target) => Move(source, target, overwrite: false);

        public static void Move(string source, string target, bool overwrite)
        {
            var isServer = ServerWorkspace.IsServerPath(source);
            if (isServer != ServerWorkspace.IsServerPath(target))
            {
                if (isServer && ServerWorkspace.IsViewOnly)
                    throw new ServerViewOnlyException();
                Copy(source, target, overwrite);
                Delete(source);
            }
            else if (isServer)
                ServerWorkspace.Files.Move(source, target, overwrite);
            else
                IO.File.Move(source, target, overwrite);
        }

        public static void Replace(string source, string target, string? backup, bool ignoreMetadataErrors = false)
        {
            if (!ServerWorkspace.IsServerPath(source) && !ServerWorkspace.IsServerPath(target))
            {
                IO.File.Replace(source, target, backup, ignoreMetadataErrors);
                return;
            }
            if (backup != null)
                Copy(target, backup, overwrite: true);
            Move(source, target, overwrite: true);
        }

        public static void Delete(string path)
        {
            if (!ServerWorkspace.IsServerPath(path))
                IO.File.Delete(path);
            else if (Exists(path)) // like System.IO: deleting nothing is not an error
                Remove(path, recursive: false);
        }

        internal static void Remove(string path, bool recursive)
        {
            if (ServerWorkspace.IsViewOnly)
                throw new ServerViewOnlyException();
            ServerWorkspace.Files.Delete(path, recursive);
        }

        public static FileAttributes GetAttributes(string path)
        {
            if (!ServerWorkspace.IsServerPath(path))
                return IO.File.GetAttributes(path);
            if (Exists(path))
                return FileAttributes.Normal;
            return WorkspaceDirectory.Exists(path) ? FileAttributes.Directory : throw new FileNotFoundException(null, path);
        }

        public static void SetAttributes(string path, FileAttributes attributes)
        {
            if (!ServerWorkspace.IsServerPath(path)) // the server has no Windows attributes
                IO.File.SetAttributes(path, attributes);
        }

        public static DateTime GetLastWriteTimeUtc(string path) =>
            ServerWorkspace.IsServerPath(path) ? ServerWorkspace.Files.Find(path)?.ChangedUtc ?? NoTime : IO.File.GetLastWriteTimeUtc(path);

        public static DateTime GetLastWriteTime(string path) =>
            ServerWorkspace.IsServerPath(path) ? GetLastWriteTimeUtc(path).ToLocalTime() : IO.File.GetLastWriteTime(path);

        public static DateTime GetCreationTimeUtc(string path) =>
            ServerWorkspace.IsServerPath(path) ? GetLastWriteTimeUtc(path) : IO.File.GetCreationTimeUtc(path);
    }

    /// <summary>Stands in for <see cref="IO.Directory"/> in the whole program, see GlobalUsings.cs.</summary>
    public static class WorkspaceDirectory
    {
        public static bool Exists(string? path) =>
            ServerWorkspace.IsServerPath(path) ? ServerWorkspace.Files.FindFolder(path!) != null : IO.Directory.Exists(path);

        /// <summary>
        /// On a view-only server a missing folder is simply not made: many screens prepare folders before they
        /// only read, and a file still cannot be written there.
        /// </summary>
        public static DirectoryInfo CreateDirectory(string path)
        {
            if (!ServerWorkspace.IsServerPath(path))
            {
                DataFolder.RefuseWhenGone(path);
                return IO.Directory.CreateDirectory(path);
            }
            if (!ServerWorkspace.IsViewOnly)
                ServerWorkspace.Files.CreateFolder(path);
            return new DirectoryInfo(path);
        }

        public static DirectoryInfo CreateTempSubdirectory(string? prefix = null) => IO.Directory.CreateTempSubdirectory(prefix);
        public static DirectoryInfo? GetParent(string path) => IO.Directory.GetParent(path);
        public static string GetCurrentDirectory() => IO.Directory.GetCurrentDirectory();

        public static string[] GetFiles(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly) =>
            [.. EnumerateFiles(path, pattern, option)];

        public static string[] GetDirectories(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly) =>
            [.. EnumerateDirectories(path, pattern, option)];

        public static IEnumerable<string> EnumerateFiles(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly) =>
            ServerWorkspace.IsServerPath(path)
                ? ServerWorkspace.Files.List(path, pattern, option).Where(entry => !entry.IsFolder).Select(ServerWorkspace.Files.FullPath)
                : IO.Directory.EnumerateFiles(path, pattern, option);

        public static IEnumerable<string> EnumerateDirectories(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly) =>
            ServerWorkspace.IsServerPath(path)
                ? ServerWorkspace.Files.List(path, pattern, option).Where(entry => entry.IsFolder).Select(ServerWorkspace.Files.FullPath)
                : IO.Directory.EnumerateDirectories(path, pattern, option);

        public static IEnumerable<string> EnumerateFileSystemEntries(string path, string pattern = "*", SearchOption option = SearchOption.TopDirectoryOnly) =>
            ServerWorkspace.IsServerPath(path)
                ? ServerWorkspace.Files.List(path, pattern, option).Select(ServerWorkspace.Files.FullPath)
                : IO.Directory.EnumerateFileSystemEntries(path, pattern, option);

        public static void Move(string source, string target)
        {
            if (!ServerWorkspace.IsServerPath(source) && !ServerWorkspace.IsServerPath(target))
                IO.Directory.Move(source, target);
            else if (!Exists(source))
                throw new DirectoryNotFoundException(source);
            else if (ServerWorkspace.IsServerPath(source) && ServerWorkspace.IsServerPath(target))
                ServerWorkspace.Files.Move(source, target, overwrite: false);
            else
                throw new IOException("A folder cannot be moved between this PC and the server."); // like between two disks
        }

        public static void Delete(string path) => Delete(path, recursive: false);

        public static void Delete(string path, bool recursive)
        {
            if (!ServerWorkspace.IsServerPath(path))
                IO.Directory.Delete(path, recursive);
            else if (!Exists(path))
                throw new DirectoryNotFoundException(path);
            else
                WorkspaceFile.Remove(path, recursive);
        }

        public static DateTime GetLastWriteTimeUtc(string path) =>
            ServerWorkspace.IsServerPath(path) ? WorkspaceFile.GetLastWriteTimeUtc(path) : IO.Directory.GetLastWriteTimeUtc(path);

        public static DateTime GetLastWriteTime(string path) =>
            ServerWorkspace.IsServerPath(path) ? WorkspaceFile.GetLastWriteTime(path) : IO.Directory.GetLastWriteTime(path);
    }

    /// <summary>Stands in for <see cref="IO.FileInfo"/>, which cannot be inherited.</summary>
    public sealed class WorkspaceFileInfo(string path)
    {
        private readonly IO.FileInfo _local = new(path);
        private readonly bool _isServer = ServerWorkspace.IsServerPath(path);

        public string Name => _local.Name;
        public string FullName => _local.FullName;
        public string Extension => _local.Extension;
        public bool Exists => _isServer ? WorkspaceFile.Exists(path) : _local.Exists;
        public long Length => _isServer
            ? (ServerWorkspace.Files.FindFile(path) ?? throw new FileNotFoundException(null, path)).Size
            : _local.Length;
        public DateTime LastWriteTime => _isServer ? WorkspaceFile.GetLastWriteTime(path) : _local.LastWriteTime;
        public DateTime LastWriteTimeUtc => _isServer ? WorkspaceFile.GetLastWriteTimeUtc(path) : _local.LastWriteTimeUtc;
    }

    /// <summary>
    /// Stands in for <see cref="IO.FileStream"/>. A server file is read through a temporary copy. A changed one is
    /// a file of this PC until it is closed, and closing saves it to the server.
    /// </summary>
    public sealed class WorkspaceFileStream : IO.FileStream
    {
        private const int DefaultBuffer = 4096;
        private readonly string _localPath;
        private string? _serverPath; // null: nothing to save

        public WorkspaceFileStream(string path, FileMode mode)
            : this(path, mode, mode == FileMode.Append ? FileAccess.Write : FileAccess.ReadWrite, FileShare.Read) { }

        public WorkspaceFileStream(string path, FileMode mode, FileAccess access)
            : this(path, mode, access, FileShare.Read) { }

        public WorkspaceFileStream(string path, FileMode mode, FileAccess access, FileShare share)
            : this(path, mode, access, share, DefaultBuffer, FileOptions.None) { }

        public WorkspaceFileStream(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
            : this(Prepare(path, mode, access), access, share, bufferSize, options) { }

        private WorkspaceFileStream((string Local, string? Server, FileMode Mode) file, FileAccess access, FileShare share, int bufferSize, FileOptions options)
            : base(file.Local, file.Mode, access, share, bufferSize, options)
        {
            _localPath = file.Local;
            _serverPath = file.Server;
        }

        private static (string, string?, FileMode) Prepare(string path, FileMode mode, FileAccess access)
        {
            if (!ServerWorkspace.IsServerPath(path))
                return (path, null, mode);
            if (mode == FileMode.Open && access == FileAccess.Read)
                return (ServerWorkspace.LocalPath(path), null, mode);

            if (ServerWorkspace.IsViewOnly)
                throw new ServerViewOnlyException();
            if (mode is FileMode.Open or FileMode.Truncate && !WorkspaceFile.Exists(path))
                throw new FileNotFoundException(null, path);
            if (mode == FileMode.CreateNew)
                ServerWorkspace.Files.Write(path, [], mustBeNew: true); // from now on nobody else can create it
            var isNew = mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate;
            return (ServerWorkspace.Files.EditableCopy(path, isNew), path, isNew ? FileMode.Create : mode);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                Upload();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            await Task.Run(Upload).ConfigureAwait(false);
        }

        private void Upload()
        {
            if (Interlocked.Exchange(ref _serverPath, null) is not { } target)
                return;
            ServerWorkspace.Files.Write(target, IO.File.ReadAllBytes(_localPath));
            IO.Directory.Delete(IO.Path.GetDirectoryName(_localPath)!, recursive: true);
        }
    }
}
