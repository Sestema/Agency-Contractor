using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// The first step of a transfer: the folder of the server and the one folder of this PC the user has linked with it.
    /// Without a link the program asks for a folder and never proposes one itself.
    /// </summary>
    public sealed class TransferFolderChoice : ViewModelBase
    {
        private readonly Func<CancellationToken, Task<TransferServerSide>> _readServer;
        private readonly Func<string?, string?> _pick;
        private readonly Func<string, bool> _isTaken;
        private readonly Action<string> _link;
        private TransferServerSide? _server;
        private TransferFolderCheck? _check;
        private string _typedName = string.Empty;

        /// <param name="folder">The linked folder; empty when there is none.</param>
        /// <param name="isTaken">Another folder of the server is linked with this folder of the PC.</param>
        /// <param name="link">Keeps the folder the user has chosen here.</param>
        public TransferFolderChoice(bool toServer, string serverName, string serverDetails, string folder,
            Func<CancellationToken, Task<TransferServerSide>> readServer, Func<string?, string?> pick, Func<string, bool> isTaken, Action<string> link)
        {
            ToServer = toServer;
            ServerName = serverName;
            ServerDetails = serverDetails;
            Folder = folder;
            _readServer = readServer;
            _pick = pick;
            _isTaken = isTaken;
            _link = link;
            PickCommand = new AsyncRelayCommand(_ => PickAsync(), _ => _server != null);
        }

        public ICommand PickCommand { get; }
        public string ServerName { get; }
        public string ServerDetails { get; }
        public bool ToServer { get; }
        public bool ToFolder => !ToServer;
        public string FolderHeader => Res(ToServer ? "TransferFrom" : "TransferTo");
        public string ServerHeader => Res(ToServer ? "TransferTo" : "TransferFrom");

        public string Folder { get; private set; }
        public bool HasFolder => Folder.Length > 0;
        public string FolderName => HasFolder ? NameOf(Folder) : Res("ServerFolderNoLink");
        public string PickText => Res(HasFolder ? "ServerFolderChangeLink" : "ServerFolderPickLink");
        internal static string NameOf(string path) => System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;

        internal TransferFolderCheck? Check => HasFolder ? _check : null;

        /// <summary>What will happen with the folder, or why it cannot be used.</summary>
        public string Explanation => Check is { } check ? Explain(check, Folder, ServerName) : string.Empty;
        internal static string Explain(TransferFolderCheck check, string folder, string serverName) =>
            string.Format(Res($"TransferFolder{check.State}Hint"), NameOf(folder), serverName);

        public bool IsGood => Check?.State is TransferFolderState.SameAgency or TransferFolderState.EmptyFolder;
        public bool IsDoubtful => Check?.State is TransferFolderState.Unknown or TransferFolderState.EmptyServer;
        public bool IsRefused => Check is { IsAllowed: false };
        public string PendingText => Check?.State is TransferFolderState.SameAgency or TransferFolderState.Unknown or TransferFolderState.EmptyServer
            ? Res("TransferNoPending") : string.Empty;
        public string LastText => Check is not { IsAllowed: true } check ? string.Empty
            : check.LastTransfer is { } last ? string.Format(Res("TransferLastFmt"), last)
            : check.State is TransferFolderState.SameAgency or TransferFolderState.Unknown ? Res("TransferNeverBefore") : string.Empty;

        public bool MustTypeName => Check?.State == TransferFolderState.Unknown;
        public string TypeNameText => string.Format(Res("ServerFolderTypeNameFmt"), FolderName);
        public string TypedName
        {
            get => _typedName;
            set
            {
                if (SetProperty(ref _typedName, value ?? string.Empty))
                    CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool CanCompare => Check is { IsAllowed: true }
            && (!MustTypeName || string.Equals(TypedName.Trim(), FolderName, StringComparison.OrdinalIgnoreCase));

        internal async Task LoadAsync(CancellationToken cancel)
        {
            _server = await _readServer(cancel);
            if (HasFolder)
                _check = await JudgeAsync(Folder);
            Notify();
        }

        /// <summary>The folder may have changed since it was chosen.</summary>
        internal async Task<bool> IsStillGoodAsync(CancellationToken cancel)
        {
            if (!CanCompare)
                return false;
            await LoadAsync(cancel);
            return CanCompare;
        }

        private Task<TransferFolderCheck> JudgeAsync(string folder)
        {
            var server = _server!;
            return _isTaken(folder) ? Task.FromResult(new TransferFolderCheck(TransferFolderState.Taken))
                : Task.Run(() => DataTransferFolder.Check(folder, ToServer, server));
        }

        internal async Task PickAsync()
        {
            if (_pick(HasFolder ? Folder : null) is not { } picked || AppSettingsService.NormalizeWorkspacePath(picked) is not { Length: > 0 } folder)
                return;
            _check = await JudgeAsync(folder);
            Folder = folder;
            TypedName = string.Empty;
            // An empty folder has nothing for the server, but it can be linked to be filled from it.
            var server = _server!;
            if (_check.State != TransferFolderState.Taken && (await Task.Run(() => DataTransferFolder.CheckLink(folder, server))).IsAllowed)
                _link(folder);
            Notify();
        }

        private void Notify()
        {
            foreach (var name in new[] { nameof(Folder), nameof(HasFolder), nameof(FolderName), nameof(PickText), nameof(Explanation), nameof(IsGood), nameof(IsDoubtful),
                nameof(IsRefused), nameof(PendingText), nameof(LastText), nameof(MustTypeName), nameof(TypeNameText), nameof(CanCompare) })
                OnPropertyChanged(name);
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
