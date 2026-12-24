using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <summary>One file or folder of the server; <see cref="Path"/> is relative, with "/" between names.</summary>
    public sealed record ServerEntry(string Path, long Size, DateTime ChangedUtc)
    {
        public bool IsFolder => Size < 0;
        public string Name => Path[(Path.LastIndexOf('/') + 1)..];
        public string Folder => Path.Contains('/') ? Path[..Path.LastIndexOf('/')] : string.Empty;
    }

    /// <summary>
    /// The list of server files and their contents. The list and the small text files are kept only in memory
    /// and are used only while size and time still match the server, so an old copy can never replace new data.
    /// </summary>
    public sealed class ServerFiles
    {
        private const int MaxSmallFile = 256 * 1024;
        private const int BundleSize = 400;

        private sealed record Snapshot(string Version, Dictionary<string, ServerEntry> Entries, ILookup<string, ServerEntry> ByFolder);

        private readonly AgencyServerClient _client;
        private readonly string _root;
        private readonly string _tempFolder;
        private readonly Action<AgencyServerException> _onFailure;
        private readonly ConcurrentDictionary<string, (ServerEntry Entry, byte[] Bytes)> _small = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, object> _copyLocks = new(StringComparer.OrdinalIgnoreCase);
        // The version of each file whose content the program has seen, so saving never hides a change of somebody else.
        private readonly ConcurrentDictionary<string, ServerEntry> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _refresh = new(1);
        private readonly object _changeLock = new();
        private int _changes;
        private volatile Snapshot _snapshot = Build(string.Empty, []);

        public ServerFiles(AgencyServerClient client, string root, string tempFolder, Action<AgencyServerException> onFailure)
        {
            _client = client;
            _root = root;
            _tempFolder = tempFolder;
            _onFailure = onFailure;
        }

        /// <summary>Asks for the list again. Returns true when something changed on the server.</summary>
        public async Task<bool> RefreshAsync(CancellationToken cancel = default)
        {
            await _refresh.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                // While the program itself saves, a list on its way may already be old: ask again.
                for (var i = 0; i < 5; i++)
                {
                    var changes = Volatile.Read(ref _changes);
                    if (await TryRefreshAsync(changes, cancel).ConfigureAwait(false) is { } hasNew)
                        return hasNew;
                }
                return false;
            }
            finally
            {
                _refresh.Release();
            }
        }

        private async Task<bool?> TryRefreshAsync(int changes, CancellationToken cancel)
        {
            if (await _client.GetTreeAsync(_snapshot.Version, cancel).ConfigureAwait(false) is not { } tree)
                return false;

            var next = Build(tree.Version, tree.Entries.Select(e => new ServerEntry(e.P, e.S, new DateTime(e.T, DateTimeKind.Utc))));
            var wanted = next.Entries.Values
                .Where(entry => IsSmallText(entry) && !(_small.TryGetValue(entry.Path, out var kept) && kept.Entry == entry))
                .ToList();
            foreach (var part in wanted.Chunk(BundleSize))
                foreach (var (path, bytes) in await _client.GetBundleAsync(part.Select(entry => entry.Path), cancel).ConfigureAwait(false))
                    // A file saved between the list and this answer has another size or time in the next list.
                    if (next.Entries.TryGetValue(path, out var entry) && bytes.Length == entry.Size)
                        _small[path] = (entry, bytes);

            lock (_changeLock)
            {
                if (_changes != changes)
                    return null;
                _snapshot = next;
            }
            foreach (var path in _small.Keys.Where(path => !_snapshot.Entries.ContainsKey(path)))
                _small.TryRemove(path, out _);
            return true;
        }

        // The program sees its own change at once, before the next list comes.
        private void Apply(Action<Dictionary<string, ServerEntry>> change)
        {
            lock (_changeLock)
            {
                var entries = new Dictionary<string, ServerEntry>(_snapshot.Entries, StringComparer.OrdinalIgnoreCase);
                change(entries);
                _changes++;
                _snapshot = Build(string.Empty, entries.Values);
            }
        }

        private static ServerEntry Put(Dictionary<string, ServerEntry> entries, ServerTreeEntry saved)
        {
            var entry = new ServerEntry(saved.P, saved.S, new DateTime(saved.T, DateTimeKind.Utc));
            for (var folder = entry.Folder; folder.Length > 0 && !entries.ContainsKey(folder); folder = new ServerEntry(folder, -1, default).Folder)
                entries[folder] = new ServerEntry(folder, -1, entry.ChangedUtc);
            return entries[entry.Path] = entry;
        }

        private static void Take(Dictionary<string, ServerEntry> entries, string path)
        {
            entries.Remove(path);
            foreach (var child in entries.Keys.Where(key => key.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)).ToList())
                entries.Remove(child);
        }

        // ---- Changes. The rest of the program expects the same exceptions as from a folder. ----

        internal bool IsAt(ServerEntry entry, string path) => string.Equals(entry.Path, Relative(path), StringComparison.OrdinalIgnoreCase);

        /// <summary>The version of the content that was read last.</summary>
        public ServerEntry? SeenVersion(string path) => _seen.GetValueOrDefault(Relative(path));

        /// <summary>
        /// <paramref name="known"/>: the version the new content is based on; by default the one read last.
        /// <paramref name="replace"/>: the content is made anew and based on no version; the server keeps the old one in its history.
        /// </summary>
        public ServerEntry Write(string path, byte[] bytes, ServerEntry? known = null, bool mustBeNew = false, bool replace = false)
        {
            var relative = PlaceFor(path);
            var entry = known ?? _seen.GetValueOrDefault(relative) ?? _snapshot.Entries.GetValueOrDefault(relative);
            var expected = mustBeNew || entry == null ? "none" : $"{entry.Size}.{entry.ChangedUtc.Ticks}";
            ServerTreeEntry saved;
            try
            {
                saved = Do(() => _client.SaveFile(relative, bytes, replace ? null : expected), path);
            }
            catch (IOException ex) when (!mustBeNew && ex.InnerException is AgencyServerException { MessageKey: "ServerErrorChanged" or "ServerErrorExists" })
            {
                _seen.TryRemove(relative, out _);
                _small.TryRemove(relative, out _);
                // The answer to an earlier try may have been lost on the way: then the server already has this content.
                if (Current(relative) is not { } current || !bytes.AsSpan().SequenceEqual(current.Bytes))
                    throw new ServerChangedException(ex);
                _seen[relative] = current.Entry;
                return current.Entry;
            }

            ServerEntry result = null!;
            Apply(entries => result = Put(entries, saved));
            _seen[result.Path] = result;
            if (IsSmallText(result))
                _small[result.Path] = (result, [.. bytes]);
            return result;
        }

        private (ServerEntry Entry, byte[] Bytes)? Current(string relative)
        {
            try
            {
                Task.Run(() => RefreshAsync()).GetAwaiter().GetResult();
                return _snapshot.Entries.TryGetValue(relative, out var entry) && !entry.IsFolder ? (entry, _client.GetWorkspaceFile(entry.Path)) : null;
            }
            catch (AgencyServerException ex)
            {
                _onFailure(ex);
                return null;
            }
        }

        public void Append(string path, byte[] bytes)
        {
            var saved = Do(() => _client.AppendFile(PlaceFor(path), bytes), path);
            Apply(entries => Put(entries, saved));
        }

        public void CreateFolder(string path)
        {
            if (FindFolder(path) != null || HiddenTops.Contains(Relative(path).Split('/')[0], StringComparer.OrdinalIgnoreCase))
                return;
            var saved = Do(() => _client.CreateFolder(PlaceFor(path)), path);
            Apply(entries => Put(entries, saved));
        }

        // The databases of the folder mode and what belongs to them. The server hides these, and nothing here needs them.
        private static readonly string[] HiddenTops = ["SQLite", "Backup", "backups", "logs"];

        public void Move(string source, string target, bool overwrite)
        {
            var from = Find(source)?.Path ?? throw new FileNotFoundException(null, source);
            var saved = Do(() => _client.Move(from, PlaceFor(target), overwrite), source);
            Apply(entries =>
            {
                var children = entries.Values.Where(entry => entry.Path.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)).ToList();
                Take(entries, from);
                Take(entries, saved.P);
                Put(entries, saved);
                foreach (var child in children)
                    entries[saved.P + child.Path[from.Length..]] = child with { Path = saved.P + child.Path[from.Length..] };
            });
            Forget(from);
            Forget(saved.P);
        }

        public void Copy(string source, string target, bool overwrite)
        {
            var from = FindFile(source)?.Path ?? throw new FileNotFoundException(null, source);
            var saved = Do(() => _client.Copy(from, PlaceFor(target), overwrite), source);
            Apply(entries => Put(entries, saved));
            Forget(saved.P);
        }

        public void Delete(string path, bool recursive)
        {
            var relative = Find(path)?.Path ?? throw new FileNotFoundException(null, path);
            Do(() => { _client.Delete(relative, recursive); return true; }, path);
            Apply(entries => Take(entries, relative));
            Forget(relative);
        }

        private void Forget(string path)
        {
            foreach (var known in _seen.Keys.Where(key => key.Equals(path, StringComparison.OrdinalIgnoreCase) || key.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))
                _seen.TryRemove(known, out _);
            _small.TryRemove(path, out _);
        }

        // The names as they are on the server, where "Firma" and "firma" are different.
        private string PlaceFor(string path)
        {
            if (ServerWorkspace.IsViewOnly)
                throw new ServerViewOnlyException();
            var relative = Relative(path);
            if (relative is "" or "?")
                throw new ServerNoRightException();
            for (var known = relative; ; known = known[..known.LastIndexOf('/')])
            {
                if (_snapshot.Entries.TryGetValue(known, out var entry))
                    return entry.Path + relative[known.Length..];
                if (!known.Contains('/'))
                    return relative;
            }
        }

        private static bool IsSmallText(ServerEntry entry) =>
            entry.Size is >= 0 and <= MaxSmallFile
            && (entry.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || entry.Path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));

        private static Snapshot Build(string version, IEnumerable<ServerEntry> entries)
        {
            var all = new Dictionary<string, ServerEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                all[entry.Path] = entry;
            return new Snapshot(version, all, all.Values
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToLookup(entry => entry.Folder, StringComparer.OrdinalIgnoreCase));
        }

        private string Relative(string path)
        {
            var full = IO.Path.GetFullPath(path);
            // A folder next to the workspace is not on the server.
            return full.Length > _root.Length && full[_root.Length] == '\\' && full.StartsWith(_root, StringComparison.OrdinalIgnoreCase)
                ? full[(_root.Length + 1)..].Replace('\\', '/').Trim('/')
                : string.Equals(full, _root, StringComparison.OrdinalIgnoreCase) ? string.Empty : "?";
        }

        public string FullPath(ServerEntry entry) => IO.Path.Combine(_root, entry.Path.Replace('/', '\\'));

        public ServerEntry? Find(string path)
        {
            var relative = Relative(path);
            return relative.Length == 0
                ? new ServerEntry(string.Empty, -1, DateTime.UtcNow)
                : _snapshot.Entries.GetValueOrDefault(relative);
        }

        public ServerEntry? FindFile(string path) => Find(path) is { IsFolder: false } file ? file : null;
        public ServerEntry? FindFolder(string path) => Find(path) is { IsFolder: true } folder ? folder : null;

        public List<ServerEntry> List(string path, string pattern, SearchOption option)
        {
            var folder = FindFolder(path) ?? throw new DirectoryNotFoundException(path);
            var expression = FileSystemName.TranslateWin32Expression(pattern);
            var snapshot = _snapshot;
            var found = new List<ServerEntry>();
            Add(folder.Path);
            return found;

            void Add(string parent)
            {
                foreach (var entry in snapshot.ByFolder[parent])
                {
                    if (FileSystemName.MatchesWin32Expression(expression, entry.Name))
                        found.Add(entry);
                    if (entry.IsFolder && option == SearchOption.AllDirectories)
                        Add(entry.Path);
                }
            }
        }

        /// <summary>A copy of the bytes: the caller may change them.</summary>
        public byte[] Read(string path)
        {
            var entry = FindFile(path) ?? throw new FileNotFoundException(null, path);
            _seen[entry.Path] = entry; // if it has just changed, saving is refused, which is right
            if (_small.TryGetValue(entry.Path, out var kept) && kept.Entry == entry)
                return [.. kept.Bytes];
            return Do(() => _client.GetWorkspaceFile(entry.Path), path);
        }

        public byte[] Thumbnail(string path, int width)
        {
            var entry = FindFile(path) ?? throw new FileNotFoundException(null, path);
            return Do(() => _client.GetThumbnail(entry.Path, width), path);
        }

        /// <summary>
        /// A read-only copy for parts that can work only with a real file: Word, PDF, Excel. It is taken anew when
        /// the server file changes, and the whole temporary folder is deleted when the program closes.
        /// </summary>
        public string LocalCopy(string path)
        {
            var entry = FindFile(path) ?? throw new FileNotFoundException(null, path);
            var copy = IO.Path.Combine(_tempFolder, KeyOf($"{entry.Path}|{entry.Size}|{entry.ChangedUtc.Ticks}"), entry.Name);
            lock (_copyLocks.GetOrAdd(copy, _ => new object()))
                if (!IO.File.Exists(copy))
                    Save(copy, Read(path));
            return copy;
        }

        /// <summary>A new file of this PC that can be changed, with the present content if there is one. See <see cref="ServerWorkspace.MakeFile"/>.</summary>
        internal string EditableCopy(string path, bool empty)
        {
            var folder = IO.Path.Combine(_tempFolder, "edit", Guid.NewGuid().ToString("N")[..12]);
            IO.Directory.CreateDirectory(folder);
            var copy = IO.Path.Combine(folder, IO.Path.GetFileName(path));
            if (!empty && FindFile(path) != null)
                IO.File.WriteAllBytes(copy, Read(path));
            return copy;
        }

        /// <summary>Path on the server of the file or folder, or of the nearest folder above that exists ("" is the whole workspace).</summary>
        public string NearestPlace(string path)
        {
            if (FindFile(path) is { } file)
                return file.Path;
            for (var folder = Relative(path); ; folder = folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : string.Empty)
                if (folder.Length == 0 || _snapshot.Entries.TryGetValue(folder, out var entry) && entry.IsFolder)
                    return folder;
        }

        private static void Save(string target, byte[] bytes)
        {
            IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(target)!);
            var part = target + ".part";
            IO.File.WriteAllBytes(part, bytes);
            IO.File.SetAttributes(part, FileAttributes.ReadOnly); // so changes are not made to a copy by mistake
            IO.File.Move(part, target);
        }

        internal static void DeleteFolder(string folder)
        {
            foreach (var file in IO.Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                IO.File.SetAttributes(file, FileAttributes.Normal);
            IO.Directory.Delete(folder, recursive: true);
        }

        private static string KeyOf(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);

        private T Do<T>(Func<T> call, string path)
        {
            try
            {
                return call();
            }
            catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNotFound")
            {
                throw new FileNotFoundException(null, path, ex);
            }
            catch (AgencyServerException ex)
            {
                _onFailure(ex);
                throw ex.MessageKey == "ServerErrorNoRight" ? new ServerNoRightException(ex) : new IOException(ServerWorkspace.Text(ex.MessageKey), ex);
            }
        }
    }
}
