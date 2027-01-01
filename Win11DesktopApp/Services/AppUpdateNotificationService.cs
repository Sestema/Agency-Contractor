using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Velopack;

namespace Win11DesktopApp.Services;

public sealed class AppUpdateNotificationService : INotifyPropertyChanged
{
    private const string ReleaseNotesFileName = "release-notes.uk.json";
    private static readonly TimeSpan
        FirstCheck = TimeSpan.FromSeconds(4),
        NextCheck = TimeSpan.FromHours(4),
        CheckAfterFailure = TimeSpan.FromMinutes(15);
    private readonly AppNotificationService _notificationService;
    private string? _lastAvailableVersionNotified;

    public AppUpdateNotificationService(AppNotificationService notificationService)
    {
        _notificationService = notificationService;
        UpdateService.Checked += Take;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void NotifyInstalledUpdate(string? fromVersion)
    {
        var currentVersion = AppSettingsService.CurrentAppVersion;
        var notes = GetReleaseNotes(currentVersion);
        var versionText = string.IsNullOrWhiteSpace(fromVersion)
            ? $"Встановлено версію v{currentVersion}."
            : $"Оновлено з v{fromVersion} до v{currentVersion}.";
        var message = BuildMessage(versionText, notes);

        _notificationService.Success("Програму оновлено", message, showToast: true);
    }

    /// <summary>The newer version that waits, null when there is none.</summary>
    public UpdateInfo? Available { get; private set; }

    public bool HasUpdate => Available != null;

    public string AvailableVersion => Available?.TargetFullRelease.Version?.ToString() ?? string.Empty;

    /// <summary>Checks soon after the start and then again and again: many leave the program open all day.</summary>
    public async Task WatchForUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FirstCheck, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var isChecked = await CheckAsync().ConfigureAwait(false);
                await Task.Delay(isChecked ? NextCheck : CheckAfterFailure, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<bool> CheckAsync()
    {
        try
        {
            await UpdateService.CheckForUpdatesAsync(PolicyService.CurrentPolicy.UpdateChannel).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // Without internet: UpdateService has written it to the log.
            return false;
        }
    }

    // Also after a check by hand in the settings.
    internal void Take(UpdateInfo? update)
    {
        Available = update;
        foreach (var name in new[] { nameof(Available), nameof(HasUpdate), nameof(AvailableVersion) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        var version = AvailableVersion;
        if (version.Length == 0 || string.Equals(_lastAvailableVersionNotified, version, StringComparison.OrdinalIgnoreCase))
            return;

        _lastAvailableVersionNotified = version;
        _notificationService.Info(
            ServerWorkspace.Text("UpdateAvailable"),
            string.Format(ServerWorkspace.Text("UpdateNewsFmt"), version, AppSettingsService.CurrentAppVersion),
            showToast: false);
    }

    private static IReadOnlyList<string> GetReleaseNotes(string version)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Resources", "ReleaseNotes", ReleaseNotesFileName);
            if (!File.Exists(path))
                return Array.Empty<string>();

            var json = File.ReadAllText(path);
            var notes = JsonSerializer.Deserialize<Dictionary<string, string[]>>(json);
            if (notes == null)
                return Array.Empty<string>();

            return notes.TryGetValue(NormalizeVersion(version), out var currentNotes)
                ? currentNotes.Where(note => !string.IsNullOrWhiteSpace(note)).ToArray()
                : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("AppUpdateNotificationService.GetReleaseNotes", ex.Message);
            return Array.Empty<string>();
        }
    }

    private static string BuildMessage(string lead, IReadOnlyList<string> notes)
    {
        if (notes.Count == 0)
            return lead;

        return $"{lead}\nЩо нового:\n- {string.Join("\n- ", notes)}";
    }

    private static string NormalizeVersion(string version)
    {
        var normalized = version.Trim();
        return normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? normalized[1..]
            : normalized;
    }
}
