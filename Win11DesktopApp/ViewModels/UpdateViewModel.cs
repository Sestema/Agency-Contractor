using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Velopack;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>The newer version: its number, what is new in it and the button that installs it.</summary>
    public sealed class UpdateViewModel : ViewModelBase
    {
        private readonly Func<Action<int>, CancellationToken, Task<string?>> _install;
        private readonly CancellationTokenSource _stop = new();
        private bool _isInstalling, _isError;
        private int _progress;
        private string _status = string.Empty;

        public UpdateViewModel(UpdateInfo update, string currentVersion, string? language)
            : this(
                update.TargetFullRelease.Version?.ToString() ?? string.Empty,
                currentVersion,
                NotesOf(update, language),
                (progress, stop) => UpdateService.DownloadAndApplyAsync(update, progress, PolicyService.CurrentPolicy.UpdateChannel, stop))
        {
        }

        internal UpdateViewModel(
            string version,
            string currentVersion,
            IReadOnlyList<ReleaseNoteLine> notes,
            Func<Action<int>, CancellationToken, Task<string?>> install)
        {
            Title = string.Format(Res("UpdateTitleFmt"), version);
            Current = string.Format(Res("UpdateCurrentFmt"), currentVersion);
            Notes = notes;
            _install = install;
            InstallCommand = new AsyncRelayCommand(_ => InstallAsync(), _ => !IsInstalling);
        }

        public string Title { get; }
        public string Current { get; }
        public IReadOnlyList<ReleaseNoteLine> Notes { get; }
        public bool HasNotes => Notes.Count > 0;
        public ICommand InstallCommand { get; }

        public bool IsInstalling
        {
            get => _isInstalling;
            private set => SetProperty(ref _isInstalling, value);
        }

        public int Progress
        {
            get => _progress;
            private set => SetProperty(ref _progress, value);
        }

        public string Status
        {
            get => _status;
            private set => SetProperty(ref _status, value);
        }

        public bool IsError
        {
            get => _isError;
            private set => SetProperty(ref _isError, value);
        }

        /// <summary>The window is closed: what is being downloaded stops, so that the program does not restart later by itself.</summary>
        public void Stop() => _stop.Cancel();

        private async Task InstallAsync()
        {
            IsError = false;
            IsInstalling = true;
            Show(0);
            // The program ends here when it goes well.
            var problem = await _install(
                percent => Application.Current?.Dispatcher.BeginInvoke(() => Show(percent)), _stop.Token);
            IsInstalling = false;
            IsError = !string.IsNullOrWhiteSpace(problem);
            Status = IsError ? $"{Res("UpdateError")}: {problem}" : string.Empty;
        }

        private void Show(int percent)
        {
            if (!IsInstalling)
                return;
            Progress = percent;
            Status = percent >= 100 ? Res("UpdateRestarting") : $"{Res("UpdateDownloading")} {percent}%";
        }

        // Whoever skipped some versions also reads what came in them.
        internal static IReadOnlyList<ReleaseNoteLine> NotesOf(UpdateInfo update, string? language)
        {
            var target = update.TargetFullRelease;
            var lines = new List<ReleaseNoteLine>(ReleaseNotesText.Read(target.NotesMarkdown, language));
            var skipped = (update.DeltasToTarget ?? [])
                .Where(release => release.Version != null && target.Version != null && release.Version < target.Version)
                .OrderByDescending(release => release.Version);
            foreach (var release in skipped)
            {
                var notes = ReleaseNotesText.Read(release.NotesMarkdown, language);
                if (notes.Count == 0)
                    continue;
                lines.Add(new ReleaseNoteLine(ReleaseNoteKind.Title, [new ReleaseNotePart($"{Res("UpdateAlsoIn")} {release.Version}", true)]));
                lines.AddRange(notes.Where(line => line.Kind != ReleaseNoteKind.Title));
            }

            return lines;
        }
    }
}
