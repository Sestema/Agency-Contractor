using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Which folder of this PC the user has linked with a folder of the server. Data goes only between these two.
    /// Every PC has its own links, because the folders lie in different places.
    /// </summary>
    internal sealed class ServerFolderLinks(AppSettingsService settings)
    {
        private Dictionary<string, string> Links => settings.Settings.LinkedFolders ??= new();

        /// <summary>An older server has one folder without a number.</summary>
        public static string KeyOf(ServerSession session) => session.HasFolders ? session.FolderId : session.ServerId;

        public string Of(string serverFolder) => Links.GetValueOrDefault(serverFolder) ?? string.Empty;

        public void Set(string serverFolder, string folder)
        {
            Links[serverFolder] = folder;
            settings.SaveSettings();
        }

        public void Remove(string serverFolder)
        {
            if (Links.Remove(serverFolder))
                settings.SaveSettings();
        }

        /// <summary>The other folder of the server that is linked with it. One that is no longer on the server does not count.</summary>
        public ServerFolder? OtherOwner(string folder, string serverFolder, ServerSession session) =>
            session.Folders.FirstOrDefault(other => other.Id != serverFolder && Of(other.Id) is { Length: > 0 } linked && AppSettingsService.PathsEqual(linked, folder));
    }
}
