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

    public void NotifyInstalledUpdate(string? fromVersion, string? language)
    {
        var version = AppSettingsService.CurrentAppVersion;
        var lead = string.IsNullOrWhiteSpace(fromVersion)
            ? string.Format(ServerWorkspace.Text("UpdateInstalledFmt"), version)
            : string.Format(ServerWorkspace.Text("UpdateInstalledFromFmt"), fromVersion, version);
        var folder = Path.Combine(AppContext.BaseDirectory, "Resources", "ReleaseNotes");
        var notes = ReadInstalledNotes(folder, version, language);
        var message = notes.Count == 0 ? lead : $"{lead}\n{ServerWorkspace.Text("UpdateInstalledNews")}\n- {string.Join("\n- ", notes)}";
        _notificationService.Success(ServerWorkspace.Text("UpdateInstalledTitle"), message, showToast: true);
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

    /// <summary>What is new in this version in this language, or in Ukrainian when it was not written in this one.</summary>
    internal static IReadOnlyList<string> ReadInstalledNotes(string folder, string version, string? language)
    {
        version = version.Trim().TrimStart('v', 'V');
        foreach (var name in new[] { language, "uk" })
        {
            try
            {
                var path = Path.Combine(folder, $"release-notes.{name}.json");
                if (File.Exists(path)
                    && JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path))?.GetValueOrDefault(version) is { } notes
                    && notes.Where(note => !string.IsNullOrWhiteSpace(note)).ToArray() is { Length: > 0 } written)
                    return written;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AppUpdateNotificationService.ReadInstalledNotes", ex.Message);
            }
        }
        return [];
    }
}
