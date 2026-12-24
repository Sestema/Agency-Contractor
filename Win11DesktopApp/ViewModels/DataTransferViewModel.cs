using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>The window that brings data from the folder to the server or back: compare, answer, move.</summary>
    public sealed class DataTransferViewModel : ViewModelBase
    {
        private readonly Func<string, DataTransferService> _makeService;
        private readonly Action<string> _remember;
        private DataTransferService? _service;
        private string _routeText = string.Empty;
        private readonly Func<IReadOnlyList<string>> _otherPeople;
        private readonly CancellationTokenSource _stop = new();
        private TransferPlan? _plan;
        private DataTransferStep _step = DataTransferStep.Working;
        private bool _isChosen;
        private string _progressText = string.Empty;
        private double _progressValue;
        private bool _isProgressUnknown = true;
        private string _message = string.Empty;
        private string _warning = string.Empty;
        private bool _isMoving;

        /// <param name="remember">Gets the folder after a transfer.</param>
        public DataTransferViewModel(TransferFolderChoice choice, Func<string, DataTransferService> makeService, Action<string> remember, Func<IReadOnlyList<string>>? otherPeople = null)
        {
            Choice = choice;
            _makeService = makeService;
            _remember = remember;
            _otherPeople = otherPeople ?? (() => []);
            ToServer = choice.ToServer;
            Title = Res(ToServer ? "TransferToServer" : "TransferToFolder");
            CompareCommand = new AsyncRelayCommand(_ => _isChosen ? CompareAsync() : StartAsync(), _ => !IsWorking && (!IsChoosing || Choice.CanCompare));
            BackCommand = new RelayCommand(_ => Back(), _ => CanGoBack);
            MoveCommand = new AsyncRelayCommand(_ => MoveAsync(), _ => CanMove);
            KeepAllCommand = new RelayCommand(keep => { foreach (var leftover in Leftovers) leftover.Choice = keep as string == "keep"; }, _ => Step == DataTransferStep.Ready);
            TakeAllCommand = new RelayCommand(which => TakeAll(which as string), _ => Step == DataTransferStep.Ready);
        }

        public string Title { get; }
        public TransferFolderChoice Choice { get; }
        public string RouteText { get => _routeText; private set => SetProperty(ref _routeText, value); }
        public bool ToServer { get; }
        public ICommand CompareCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand MoveCommand { get; }
        public ICommand TakeAllCommand { get; }
        public ICommand KeepAllCommand { get; }

        public DataTransferStep Step
        {
            get => _step;
            private set
            {
                if (!SetProperty(ref _step, value))
                    return;
                foreach (var name in new[] { nameof(IsWorking), nameof(IsChoosing), nameof(IsResult), nameof(CanGoBack), nameof(IsReady), nameof(IsDone), nameof(IsFailed), nameof(NeedsRestart), nameof(CanMove) })
                    OnPropertyChanged(name);
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool IsWorking => Step == DataTransferStep.Working;
        public bool IsChoosing => Step == DataTransferStep.Choosing;
        public bool IsResult => !IsWorking && !IsChoosing;
        public bool CanGoBack => Step is DataTransferStep.Ready or DataTransferStep.Failed && _isChosen && !_serverChanged;
        public bool IsReady => Step == DataTransferStep.Ready;
        public bool IsDone => Step == DataTransferStep.Done;
        public bool IsFailed => Step == DataTransferStep.Failed;

        /// <summary>The program still shows the lists it has read before the transfer.</summary>
        public bool NeedsRestart => _serverChanged && !IsWorking;
        private bool _serverChanged;

        /// <summary>While data is being moved the window stays open.</summary>
        public bool IsMoving { get => _isMoving; private set => SetProperty(ref _isMoving, value); }

        public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
        public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
        public bool IsProgressUnknown { get => _isProgressUnknown; private set => SetProperty(ref _isProgressUnknown, value); }
        public string Message { get => _message; private set => SetProperty(ref _message, value); }
        public string Warning { get => _warning; private set => SetProperty(ref _warning, value); }

        public IReadOnlyList<TransferCount> Counts { get; private set; } = [];
        public IReadOnlyList<TransferConflict> Conflicts { get; private set; } = [];
        public IReadOnlyList<LeftoverChoice> Leftovers { get; private set; } = [];
        public IReadOnlyList<TransferLine> Lines { get; private set; } = [];
        public bool HasConflicts => Conflicts.Count > 0;
        public bool HasLeftovers => Leftovers.Count > 0;
        public string LeftoverText => string.Format(Res("TransferLeftoversFmt"), Leftovers.Count(item => item.Choice != null), Leftovers.Count);
        public bool HasLines => Lines.Count > 0;
        public string ConflictText => string.Format(Res("TransferConflictsFmt"), Conflicts.Count(item => item.Choice != null), Conflicts.Count);
        public bool CanMove => IsReady && _plan is { IsDecided: true } plan && (plan.Items.Any(item => item.IsApplied || item.Change is TransferChange.Conflict or TransferChange.Leftover) || plan.Moves.Any(move => move.IsAsked));

        public void Cancel() => _stop.Cancel();

        /// <summary>Checks the linked folder; without one the user chooses it.</summary>
        public Task StartAsync() => RunAsync(async progress =>
        {
            progress.Report(new("TransferStepFolders", 0, 0));
            await Choice.LoadAsync(_stop.Token);
            _isChosen = true;
            Step = DataTransferStep.Choosing;
        });

        private void Back()
        {
            Message = Warning = RouteText = string.Empty;
            Step = DataTransferStep.Choosing;
        }

        public async Task CompareAsync()
        {
            await RunAsync(async progress =>
            {
                progress.Report(new("TransferStepFolders", 0, 0));
                if (!await Choice.IsStillGoodAsync(_stop.Token))
                {
                    Step = DataTransferStep.Choosing;
                    return;
                }
                var folder = Choice.Folder;
                RouteText = ToServer ? $"{folder}  →  {Choice.ServerName}" : $"{Choice.ServerName}  →  {folder}";
                _service = _makeService(folder);
                var others = await Task.Run(OtherPeople);
                Show(await _service.CompareAsync(progress, _stop.Token));
                Warning = others.Count > 0 ? string.Format(Res("TransferOthersFmt"), string.Join(", ", others)) : string.Empty;
                Message = _plan!.Items.Any(item => item.Change != TransferChange.Stays && item.Kind != TransferKind.Folder) ? string.Empty : Res("TransferNothing");
                Step = DataTransferStep.Ready;
            });
        }

        private IReadOnlyList<string> OtherPeople()
        {
            try
            {
                return _otherPeople();
            }
            catch (DbException ex)
            {
                LoggingService.LogWarning("DataTransfer.OtherPeople", ex.Message); // only a hint
                return [];
            }
        }

        private async Task MoveAsync()
        {
            var plan = _plan!;
            IsMoving = true;
            _serverChanged |= ToServer || plan.Items.Any(item => item.IsRemovedFromSource);
            await RunAsync(async progress =>
            {
                var result = await _service!.ApplyAsync(plan, progress, _stop.Token);
                _remember(Choice.Folder);
                Counts = [];
                Conflicts = [];
                Leftovers = [];
                Lines = [.. result.Failed.Select(item => new TransferLine(Res("TransferFailed"), item.Label, Res(item.Reason)))];
                NotifyLists();
                Warning = result.Failed.Count > 0 ? string.Format(Res("TransferSomeFailedFmt"), result.Failed.Count) : string.Empty;
                var different = result.After.Items.Count(item => item.Kind != TransferKind.Folder);
                Message = string.Format(Res("TransferDoneFmt"), result.Files, result.Records)
                    + (result.Removed > 0 ? " " + string.Format(Res("TransferRemovedFmt"), result.Removed) : string.Empty)
                    + "\n" + (different == 0 ? Res("TransferAllEqual") : result.Failed.Count == 0 ? string.Format(Res("TransferStayedFmt"), different) : string.Empty)
                    + "\n" + string.Format(Res("TransferBackupFmt"), result.BackupFolder);
                Step = DataTransferStep.Done;
            });
            IsMoving = false;
            OnPropertyChanged(nameof(NeedsRestart));
        }

        private async Task RunAsync(Func<IProgress<DataTransferProgress>, Task> work)
        {
            Step = DataTransferStep.Working;
            Message = Warning = string.Empty;
            try
            {
                await work(new Progress<DataTransferProgress>(ShowProgress));
            }
            catch (OperationCanceledException)
            {
                Fail("TransferCancelled");
            }
            catch (DataTransferException ex)
            {
                LoggingService.LogWarning("DataTransfer", ex.Message + " " + ex.InnerException?.Message);
                Fail(ex.Message);
            }
            catch (AgencyServerException ex)
            {
                Fail(ex.MessageKey);
            }
            catch (Exception ex) when (ex is DbException or System.IO.IOException or UnauthorizedAccessException or AggregateException)
            {
                LoggingService.LogError("DataTransfer", ex);
                Fail(ex is AggregateException { InnerException: DataTransferException inner } ? inner.Message : "TransferErrorOther");
            }
        }

        private void Fail(string key)
        {
            Message = Res(key) + (IsMoving ? "\n" + Res("TransferTryAgain") : string.Empty);
            Step = DataTransferStep.Failed;
        }

        private void ShowProgress(DataTransferProgress progress)
        {
            IsProgressUnknown = progress.Total == 0;
            ProgressValue = progress.Total == 0 ? 0 : 100.0 * progress.Done / progress.Total;
            ProgressText = progress.Total == 0 ? Res(progress.StepKey) : $"{Res(progress.StepKey)}  {progress.Done} / {progress.Total}";
        }

        private void Show(TransferPlan plan)
        {
            _plan = plan;
            Counts =
            [
                Row("TransferFiles", files: true),
                Row("TransferRecords", files: false),
            ];
            var together = plan.Moves.SelectMany(move => move.Items).ToHashSet();
            Conflicts = [.. plan.Moves.Where(move => move.IsAsked).Select(move => new TransferConflict(move, ToServer, ConflictAnswered)),
                .. plan.Conflicts.Where(item => !together.Contains(item)).Select(item => new TransferConflict(item, ToServer, ConflictAnswered))];
            Leftovers = [.. plan.LeftoverGroups.Select(group => new LeftoverChoice(group, ToServer, ConflictAnswered))];
            Lines = [.. plan.Moves.Where(move => !move.IsAsked).OrderBy(move => !move.IsMovedInSource).Select(move => new TransferLine(
                    Res(move.IsMovedInSource ? "TransferMovedPerson" : ToServer ? "TransferStaysServer" : "TransferStaysFolder"),
                    move.IsMovedInSource ? $"{move.Name}: {TransferConflict.PlaceOf(move.TargetFolder)} → {TransferConflict.PlaceOf(move.SourceFolder)}"
                        : $"{move.Name}: {TransferConflict.PlaceOf(move.TargetFolder)}",
                    Res("TransferKindPerson"))),
                .. plan.Items.Where(item => !together.Contains(item) && item.Kind != TransferKind.Folder && item.Change is not (TransferChange.Conflict or TransferChange.Leftover))
                .OrderBy(item => item.Change switch { TransferChange.Deleted => 0, TransferChange.Changed => 1, TransferChange.New => 2, _ => 3 })
                .GroupBy(item => MonthOf(item) is { } month ? (item.Change, Month: ((int, int)?)month, Key: string.Empty) : (item.Change, Month: null, Key: item.Key))
                .SelectMany(LinesOf)];
            NotifyLists();

            TransferCount Row(string key, bool files) => new(Res(key), plan.Count(TransferChange.New, files), plan.Count(TransferChange.Changed, files),
                plan.Count(TransferChange.Deleted, files), plan.Count(TransferChange.Stays, files));
        }

        private static (int Year, int Month)? MonthOf(TransferItem item) =>
            item.Key.StartsWith("r:salary_entries:", StringComparison.Ordinal) ? ((item.Source ?? item.Target)!.Data as TransferRow)?.Month : null;

        // A whole month of salaries is one line, a few people are named.
        private IEnumerable<TransferLine> LinesOf(IGrouping<(TransferChange Change, (int Year, int Month)? Month, string Key), TransferItem> group)
        {
            var what = Res(group.Key.Change switch
            {
                TransferChange.New => "TransferNew",
                TransferChange.Changed => "TransferChanged",
                TransferChange.Deleted => "TransferDeleted",
                _ => ToServer ? "TransferStaysServer" : "TransferStaysFolder",
            });
            return group.Key.Month is { } month && group.Count() > 10
                ? [new TransferLine(what, string.Format(Res("TransferSalariesFmt"), $"{month.Month:D2}.{month.Year}", group.Count()), KindText(group.First()))]
                : group.Select(item => new TransferLine(what, item.Label, KindText(item)));
        }

        internal static string KindText(TransferItem item) =>
            Res(item.Kind == TransferKind.Firm ? "TransferKindFirm" : item.Kind == TransferKind.Record && item.Key.StartsWith("r:", StringComparison.Ordinal)
                ? "TransferKind_" + item.Key.Split(':')[1] : "TransferKindFile");

        private void NotifyLists()
        {
            foreach (var name in new[] { nameof(Counts), nameof(Conflicts), nameof(Lines), nameof(Leftovers), nameof(HasLeftovers), nameof(LeftoverText), nameof(HasConflicts), nameof(HasLines), nameof(ConflictText), nameof(CanMove) })
                OnPropertyChanged(name);
        }

        private void ConflictAnswered()
        {
            OnPropertyChanged(nameof(ConflictText));
            OnPropertyChanged(nameof(LeftoverText));
            OnPropertyChanged(nameof(CanMove));
            CommandManager.InvalidateRequerySuggested();
        }

        private void TakeAll(string? which)
        {
            foreach (var conflict in Conflicts)
                conflict.Choice = which switch
                {
                    "folder" => true,
                    "server" => false,
                    _ => conflict.IsFolderNewer ?? conflict.Choice, // without two dates the user has to look
                };
        }
    }

    public enum DataTransferStep { Working, Choosing, Ready, Done, Failed }

    public sealed record TransferCount(string Name, int New, int Changed, int Deleted, int Stays);
    public sealed record TransferLine(string What, string Label, string Kind);

    /// <summary>Changed on both sides: one thing, or a whole person. <see cref="Choice"/>: true for the folder, false for the server.</summary>
    public sealed class TransferConflict : ViewModelBase
    {
        private readonly bool _toServer;
        private readonly Action _answered;
        private readonly Func<bool?> _get;
        private readonly Action<bool?> _set;
        private readonly DateTime? _folderTime;
        private readonly DateTime? _serverTime;

        public TransferConflict(TransferItem item, bool toServer, Action answered)
            : this(toServer, answered, () => item.TakeSource, value => item.TakeSource = value, item.Source?.ChangedUtc, item.Target?.ChangedUtc)
        {
            Label = item.Label;
            Kind = DataTransferViewModel.KindText(item);
            FolderText = TextOf(toServer ? item.Source : item.Target);
            ServerText = TextOf(toServer ? item.Target : item.Source);
        }

        public TransferConflict(TransferMove move, bool toServer, Action answered)
            : this(toServer, answered, () => move.TakeSource, value => move.TakeSource = value, move.SourceChangedUtc, move.TargetChangedUtc)
        {
            Label = move.Name;
            Kind = Res("TransferPersonInTwoPlaces");
            FolderText = Text(toServer ? move.SourceFolder : move.TargetFolder, _folderTime);
            ServerText = Text(toServer ? move.TargetFolder : move.SourceFolder, _serverTime);

            static string Text(string folder, DateTime? time) => PlaceOf(folder) + (time is { } utc ? $" · {utc.ToLocalTime():dd.MM.yyyy HH:mm}" : string.Empty);
        }

        private TransferConflict(bool toServer, Action answered, Func<bool?> get, Action<bool?> set, DateTime? source, DateTime? target)
        {
            _toServer = toServer;
            _answered = answered;
            (_get, _set) = (get, set);
            (_folderTime, _serverTime) = toServer ? (source, target) : (target, source);
        }

        /// <summary>The firm, or the archive.</summary>
        internal static string PlaceOf(string folder) => folder.Split('/')[0];

        public string Label { get; }
        public string Kind { get; }
        public string FolderText { get; }
        public string ServerText { get; }
        public bool? IsFolderNewer => _folderTime is { } here && _serverTime is { } there && here != there ? here > there : null;

        public bool? Choice
        {
            get => _get() is { } source ? source == _toServer : null;
            set
            {
                if (value == Choice)
                    return;
                _set(value == null ? null : value == _toServer);
                foreach (var name in new[] { nameof(Choice), nameof(IsFolder), nameof(IsServer) })
                    OnPropertyChanged(name);
                _answered();
            }
        }

        public bool IsFolder { get => Choice == true; set { if (value) Choice = true; } }
        public bool IsServer { get => Choice == false; set { if (value) Choice = false; } }

        private static string TextOf(TransferSide? side) =>
            side == null ? Res("TransferGone") : side.ChangedUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? Res("TransferNoDate");
    }

    /// <summary>Only on one side, and nobody knows why. <see cref="Choice"/>: true to keep, false to remove.</summary>
    public sealed class LeftoverChoice(TransferLeftover group, bool toServer, Action answered) : ViewModelBase
    {
        public string Label => group.Path;
        public string Details => string.Join(" · ", new[]
        {
            Res(group.InSource == toServer ? "TransferOnlyFolder" : "TransferOnlyServer"),
            group.IsFolder ? string.Format(Res("TransferFileCountFmt"), group.Items.Count) : string.Empty,
            group.OnlyHere > 0 ? string.Format(Res("TransferOnlyHereFmt"), group.OnlyHere) : string.Empty,
        }.Where(text => text.Length > 0));
        public string MovedText => group.MovedTo == null ? string.Empty : string.Format(Res("TransferMovedFmt"), group.MovedTo);

        public bool? Choice
        {
            get => group.Keep;
            set
            {
                if (value == group.Keep)
                    return;
                group.Keep = value;
                foreach (var name in new[] { nameof(Choice), nameof(IsKept), nameof(IsRemoved) })
                    OnPropertyChanged(name);
                answered();
            }
        }

        public bool IsKept { get => Choice == true; set { if (value) Choice = true; } }
        public bool IsRemoved { get => Choice == false; set { if (value) Choice = false; } }
    }
}
