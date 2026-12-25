using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    public sealed record ServerBackupLine(ServerBackup Backup, string Title, string Details);

    /// <summary>
    /// The window with the copies of the open folder; Settings → Servers shows only the last one. The server makes one every night and keeps five. Copies of
    /// the other folders are never shown here.
    /// </summary>
    public sealed class ServerBackupsViewModel : ViewModelBase
    {
        private readonly Func<ServerFolderDialogViewModel, bool> _show;
        private readonly Func<string, Task> _reopen;
        private ServerBackupList? _list;
        private bool _isBusy;
        private string _status = string.Empty;
        private bool _isStatusError;

        private readonly Func<string?> _pickPlace;
        private readonly CopyToFolder? _copy;
        private CancellationTokenSource? _stopCopy;

        internal delegate Task<ServerFolderCopyResult> CopyToFolder(ServerSession session, string place, IProgress<DataTransferProgress> progress, CancellationToken cancel);

        /// <param name="reopen">Gets the new number of the folder and starts the program with it.</param>
        /// <param name="pickPlace">Asks where on this PC a copy should go; null when the user has changed their mind.</param>
        internal ServerBackupsViewModel(Func<ServerFolderDialogViewModel, bool> show, Func<string, Task> reopen, Action<ServerBackupsViewModel>? open = null,
            Func<string?>? pickPlace = null, CopyToFolder? copy = null)
        {
            _pickPlace = pickPlace ?? (() => null);
            _copy = copy;
            CopyCommand = new AsyncRelayCommand(_ => CopyAsync(), _ => !IsBusy);
            StopCopyCommand = new RelayCommand(_ => _stopCopy?.Cancel(), _ => IsCopying);
            _show = show;
            _reopen = reopen;
            MakeCommand = new AsyncRelayCommand(_ => MakeAsync(), _ => !IsBusy);
            RestoreCommand = new AsyncRelayCommand(line => RestoreAsync((ServerBackupLine)line!), _ => !IsBusy);
            OpenCommand = new RelayCommand(_ =>
            {
                if (!IsBusy)
                    SetStatus(string.Empty, false);
                (open ?? (backups => new Views.ServerBackupsWindow(backups) { Owner = Application.Current?.MainWindow }.ShowDialog()))(this);
            });
        }

        public ICommand MakeCommand { get; }
        public ICommand RestoreCommand { get; }
        /// <summary>A copy on this PC with which the program can work without the server.</summary>
        public ICommand CopyCommand { get; }
        public ICommand StopCopyCommand { get; }
        public bool IsCopying { get; private set; }
        /// <summary>It has the data of all firms and salaries, so it is only for the owner.</summary>
        public bool CanCopy => _copy != null && ServerWorkspace.Person == null;
        public ICommand OpenCommand { get; }
        /// <summary>The program starts again now, so the window is not needed.</summary>
        public event Action? Reopening;

        public ObservableCollection<ServerBackupLine> Lines { get; } = [];

        /// <summary>False with an older server that makes no copies.</summary>
        public bool IsAvailable => _list != null;
        public string Title => string.Format(Res("ServerBackupsTitleFmt"), ServerWorkspace.Current?.FolderName);
        public string Last { get; private set; } = string.Empty;
        public bool IsLastBad { get; private set; }

        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        /// <summary>Throws <see cref="AgencyServerException"/>.</summary>
        public async Task RefreshAsync()
        {
            _list = ServerWorkspace.Current is { HasFolders: true } session ? await session.Client.GetBackupsAsync() : null;
            Fill();
        }

        private void Fill()
        {
            Lines.Clear();
            foreach (var backup in _list?.Backups ?? [])
                Lines.Add(new ServerBackupLine(backup, TitleOf(backup), DetailsOf(backup)));
            (Last, IsLastBad) = _list == null ? (string.Empty, false) : StateOf(_list, DateTime.UtcNow);
            foreach (var name in new[] { nameof(IsAvailable), nameof(CanCopy), nameof(Title), nameof(Last), nameof(IsLastBad) })
                OnPropertyChanged(name);
        }

        internal static (string Text, bool IsBad) StateOf(ServerBackupList list, DateTime nowUtc)
        {
            if (list.Problem is { } problem)
                return (string.Format(Res(problem.Reason == "space" ? "ServerBackupProblemSpaceFmt" : "ServerBackupProblemFmt"), problem.At.ToLocalTime()), true);
            if (list.Backups.Count == 0)
                return (Res("ServerBackupsNone"), false);
            var last = list.Backups[0];
            // An empty folder gets no copies, so its old ones are not a problem.
            var isOld = nowUtc - last.At > TimeSpan.FromDays(2) && list.Firms + list.People > 0;
            return (string.Format(Res(isOld ? "ServerBackupOldFmt" : "ServerBackupLastFmt"), last.At.ToLocalTime()), isOld);
        }

        private static string TitleOf(ServerBackup backup)
        {
            var at = backup.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
            return backup.ByHand ? $"{at} · {Res("ServerBackupByHand")}" : at;
        }

        private static string DetailsOf(ServerBackup backup) =>
            WorkspaceSwitchService.FolderDetails(backup.Firms, backup.People) + " · " + SizeOf(backup.Bytes);

        internal static string SizeOf(long bytes) => bytes >= 1L << 30
            ? string.Format(Res("ServerBackupGbFmt"), bytes / (double)(1L << 30))
            : string.Format(Res("ServerBackupMbFmt"), Math.Ceiling(bytes / (double)(1L << 20)));

        internal async Task MakeAsync()
        {
            if (ServerWorkspace.Current is not { } session)
                return;
            IsBusy = true;
            SetStatus(Res("ServerBackupMaking"), false);
            try
            {
                await session.Client.MakeBackupAsync();
                await RefreshAsync();
                SetStatus(Res("ServerBackupMade"), false);
            }
            catch (AgencyServerException ex)
            {
                SetStatus(Res(ex.MessageKey), true);
            }
            finally
            {
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        internal async Task CopyAsync()
        {
            if (ServerWorkspace.Current is not { } session || _copy == null || _pickPlace() is not { } place)
                return;
            using var stop = _stopCopy = new CancellationTokenSource();
            SetCopying(true);
            SetStatus(Res("TransferStepFiles"), false);
            try
            {
                var progress = new Progress<DataTransferProgress>(step =>
                {
                    if (IsCopying && !stop.IsCancellationRequested)
                        SetStatus(step.Total == 0 ? Res(step.StepKey) : $"{Res(step.StepKey)}  {step.Done} / {step.Total}", false);
                });
                var result = await Task.Run(() => _copy(session, place, progress, stop.Token));
                SetCopying(false); // a late step must not cover the result
                if (result.Failed.Count == 0)
                    SetStatus(string.Format(Res("ServerCopyDoneFmt"), result.Folder), false);
                else
                    SetStatus(string.Format(Res("ServerCopyPartFmt"), result.Failed.Count, string.Join(", ", result.Failed.Take(3)), result.Folder), true);
            }
            catch (OperationCanceledException)
            {
                SetCopying(false);
                SetStatus(Res("TransferCancelled"), false);
            }
            catch (Exception ex) when (ex is DataTransferException or AgencyServerException or DbException or IOException or UnauthorizedAccessException or AggregateException)
            {
                SetCopying(false);
                var cause = ex is AggregateException { InnerException: { } inner } ? inner : ex;
                LoggingService.LogError("ServerBackups.Copy", cause);
                SetStatus(Res("ServerCopyFailed") + " " + Res(cause switch
                {
                    DataTransferException transfer => transfer.Message,
                    AgencyServerException server => server.MessageKey,
                    _ => "TransferErrorOther",
                }), true);
            }
            finally
            {
                _stopCopy = null;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void SetCopying(bool isCopying)
        {
            IsBusy = IsCopying = isCopying;
            OnPropertyChanged(nameof(IsCopying));
            CommandManager.InvalidateRequerySuggested();
        }

        internal async Task RestoreAsync(ServerBackupLine line)
        {
            if (ServerWorkspace.Current is not { } session || _list is not { } list)
                return;
            SetStatus(string.Empty, false);
            var hint = string.Format(Res("ServerBackupRestoreHintFmt"), line.Title, line.Details,
                WorkspaceSwitchService.FolderDetails(list.Firms, list.People), line.Backup.At.ToLocalTime());
            var dialog = new ServerFolderDialogViewModel(ServerFolderDialogKind.RestoreBackup, session.FolderName,
                (_, password) => session.Client.RestoreBackupAsync(line.Backup.Id, password), hint);
            if (!_show(dialog) || dialog.ResultId.Length == 0)
                return;
            Reopening?.Invoke();
            await _reopen(dialog.ResultId);
        }

        private void SetStatus(string text, bool isError)
        {
            IsStatusError = isError;
            Status = text;
        }
    }
}
