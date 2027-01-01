using System;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace Win11DesktopApp.Services
{
    public static class UpdateService
    {
        private const string RepoUrl = "https://github.com/Sestema/Agency-Contractor";

        private static UpdateManager? _mgr;
        private static string _managerChannel = "stable";

        /// <summary>What a check found, null when this is the newest version. Comes from any thread.</summary>
        public static event Action<UpdateInfo?>? Checked;

        public static UpdateManager GetManager(string? channel = null)
        {
            var effectiveChannel = string.IsNullOrWhiteSpace(channel)
                ? "stable"
                : channel;
            var prerelease = string.Equals(effectiveChannel, "beta", StringComparison.OrdinalIgnoreCase);

            if (_mgr == null || !string.Equals(_managerChannel, effectiveChannel, StringComparison.OrdinalIgnoreCase))
            {
                _managerChannel = effectiveChannel;
                _mgr = new UpdateManager(new GithubSource(RepoUrl, accessToken: null, prerelease: prerelease));
            }

            return _mgr;
        }

        public static async Task<UpdateInfo?> CheckForUpdatesAsync(string? channel = null)
        {
            // Non-installed (dev) builds cannot check for updates; skip quietly to avoid noisy warnings.
            if (!IsInstalled)
                return null;

            try
            {
                var mgr = GetManager(channel);
                var result = await mgr.CheckForUpdatesAsync();
                if (result != null) LoggingService.LogInfo("UpdateService", $"Update available: {result.TargetFullRelease.Version}");
                Checked?.Invoke(result);
                return result;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("UpdateService.CheckForUpdates", ex.Message);
                throw;
            }
        }

        public static async Task<string?> DownloadAndApplyAsync(UpdateInfo updateInfo, Action<int>? progressCallback = null, string? channel = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var mgr = GetManager(channel);
                await mgr.DownloadUpdatesAsync(updateInfo, progressCallback, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                mgr.ApplyUpdatesAndRestart(updateInfo);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("UpdateService.DownloadAndApply", ex.Message);
                return ex.Message;
            }
        }

        public static bool IsInstalled
        {
            get
            {
                try { return GetManager().IsInstalled; }
                catch (Exception ex) { LoggingService.LogWarning("UpdateService.IsInstalled", ex.Message); return false; }
            }
        }
    }
}
