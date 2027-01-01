using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Win11DesktopApp.Controls;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Services
{
    public sealed record ServerNewsMessage(string Title, string Text, ToastSeverity Severity, string Icon = "");

    /// <summary>A phone or a PC that is open now.</summary>
    public sealed record OnlineDevice(string Text, bool IsPhone);

    /// <summary>Someone who works with the server now, with all the devices of this person.</summary>
    public sealed record OnlinePerson(string Title, IReadOnlyList<OnlineDevice> Devices, string Icon = "")
    {
        /// <summary>A person with an own login is there once, also when the phone and the PC are both open. The PCs stand first.</summary>
        internal static IEnumerable<OnlinePerson> FromAll(IEnumerable<ServerNewsPerson> all) => all
            .GroupBy(someone => someone.Person == 0 ? someone.Key : $"person/{someone.Person}")
            .Select(same => From([.. same]));

        private static OnlinePerson From(ServerNewsPerson[] same) =>
            new(TitleOf(same[0]), [.. same.Select(DeviceOf).Distinct().OrderBy(device => device.IsPhone)], same[0].Icon);

        // The PCs of the owner share one login: there the name is there only when a person is chosen in the program.
        private static string TitleOf(ServerNewsPerson someone) =>
            someone.IsPhone ? ServerNewsReader.NameOf(someone.Name) : someone.Name.Length > 0 ? someone.Name : someone.Pc;

        private static OnlineDevice DeviceOf(ServerNewsPerson someone) => new(
            someone.IsPhone ? ServerNewsReader.Res("OnlinePhone")
            : someone.Name.Length > 0 ? string.Format(ServerNewsReader.Res("OnlinePcFmt"), someone.Pc)
            : ServerNewsReader.Res("OnlinePc"), someone.IsPhone);

        // A list is compared by what is in it: an answer with the same people changes nothing.
        public bool Equals(OnlinePerson? other) =>
            other != null && Title == other.Title && Icon == other.Icon && Devices.SequenceEqual(other.Devices);

        public override int GetHashCode() => HashCode.Combine(Title, Icon, Devices.Count);
    }

    /// <summary>
    /// With the server: tells who came online (a PC or a phone) and what was changed from a phone.
    /// Does nothing while the program works with a folder.
    /// </summary>
    public sealed class ServerNewsService : INotifyPropertyChanged, IDisposable
    {
        private readonly AppNotificationService notifications;
        private readonly CurrentProfileService profiles;
        private readonly ServerTasksService? tasks;

        public ServerNewsService(AppNotificationService notifications, CurrentProfileService profiles, ServerTasksService? tasks = null)
        {
            this.tasks = tasks;
            if (tasks != null)
                tasks.Said += (task, line) => notifications.Info(string.Format(ServerNewsReader.Res("TkTalkNewsFmt"), Short(task.Text, 60)), $"{line.Name}: {Short(line.Text, 160)}");
            this.notifications = notifications;
            this.profiles = profiles;
            ChooseIconCommand = new AsyncRelayCommand(icon => ChooseIconAsync(icon as string ?? string.Empty));
        }

        private static string Short(string text, int most)
        {
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= most ? text : string.Concat(text.AsSpan(0, most).TrimEnd(), "…");
        }

        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15), OnlineIsOld = TimeSpan.FromMinutes(1);
        // After a night without internet there can be many: the rest is only under the bell.
        private const int MostToasts = 3;
        // More icons and names do not fit into the button.
        private const int MostInButton = 2;
        private CancellationTokenSource? _stop;
        private DateTime _onlineAt;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The others, without this PC. Empty with a folder.</summary>
        public IReadOnlyList<OnlinePerson> Online { get; private set; } = [];

        public bool HasOnline => Online.Count > 0;

        public string OnlineCount => string.Format(ServerNewsReader.Res("OnlineCountFmt"), Online.Count);

        /// <summary>The ones whose icons and names are in the button.</summary>
        public IReadOnlyList<OnlinePerson> FirstOnline => [.. Online.Take(MostInButton)];

        public string OnlineNames => string.Join(", ", FirstOnline.Select(person => person.Title));

        public bool HasMoreOnline => Online.Count > MostInButton;

        public string MoreOnline => $"+{Online.Count - MostInButton}";

        // ---- The own icon ----

        /// <summary>What this person has chosen; empty: nothing. Null: with a folder, or the server is older.</summary>
        public string? MyIcon { get; private set; }

        public bool HasIcons => MyIcon != null;

        public bool HasMyIcon => ProfileIcons.IsKnown(MyIcon);

        public string MyName { get; private set; } = string.Empty;

        public string IconProblem { get; private set; } = string.Empty;

        public ICommand ChooseIconCommand { get; }

        internal void SetIcon(string? icon, string name, string problem = "")
        {
            if (icon == MyIcon && name == MyName && problem == IconProblem)
                return;
            (MyIcon, MyName, IconProblem) = (icon, name, problem);
            foreach (var changed in new[] { nameof(MyIcon), nameof(HasIcons), nameof(HasMyIcon), nameof(MyName), nameof(IconProblem) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(changed));
        }

        private async Task ChooseIconAsync(string icon)
        {
            if (ServerWorkspace.Current is not { } current || icon == MyIcon)
                return;
            var before = MyIcon;
            SetIcon(icon, MyName); // at once: the server is asked meanwhile
            try
            {
                await current.Client.SaveIconAsync(icon);
            }
            catch (AgencyServerException ex)
            {
                SetIcon(before, MyName, ServerNewsReader.Res(ex.MessageKey));
            }
        }

        internal void SetOnline(IEnumerable<ServerNewsPerson> people)
        {
            List<OnlinePerson> online = [.. OnlinePerson.FromAll(people)];
            _onlineAt = DateTime.UtcNow;
            if (online.SequenceEqual(Online))
                return; // an open list must not blink
            Online = online;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        public void Start()
        {
            if (_stop != null || !ServerWorkspace.IsActive)
                return;
            _stop = new CancellationTokenSource();
            var cancel = _stop.Token;
            _ = Task.Run(() => WatchAsync(cancel));
        }

        private async Task WatchAsync(CancellationToken cancel)
        {
            ServerSession? session = null;
            var reader = new ServerNewsReader();
            try
            {
                while (true)
                {
                    if (ServerWorkspace.Current is { } current)
                    {
                        if (!ReferenceEquals(session, current))
                        {
                            (session, reader) = (current, new ServerNewsReader());
                            SetOnline([]);
                            SetIcon(null, string.Empty);
                        }
                        try
                        {
                            var who = profiles.CurrentProfile is { } profile ? $"{profile.FirstName} {profile.LastName}".Trim() : string.Empty;
                            var icon = MyIcon;
                            if (await current.Client.GetNewsAsync(reader.Last, who, cancel).ConfigureAwait(false) is not { } news)
                                return; // an older server
                            SetOnline(news.Online);
                            // One that was chosen while the answer was on its way is the newer one.
                            if (icon == MyIcon)
                                SetIcon(news.Icon, current.Person?.Name ?? who, IconProblem);
                            if (current.Person is { } person && news.Access is { Length: > 0 } access && access != person.Access)
                            {
                                await current.RenewPersonAsync(cancel).ConfigureAwait(false);
                                notifications.Info(ServerNewsReader.Res("ServerAccessChangedTitle"), ServerNewsReader.Res("ServerAccessChanged"), true);
                            }
                            Show(reader.Read(news, current.FolderName, DateTime.UtcNow));
                            if (tasks != null && current.HasTasks)
                                await tasks.NoticeAsync(news.Tasks, cancel).ConfigureAwait(false);
                        }
                        catch (AgencyServerException ex) when (ex.MessageKey == "ServerErrorNoRight")
                        {
                            return;
                        }
                        catch (AgencyServerException)
                        {
                            // No connection: the program says it itself. Next time again, nothing is lost.
                            if (DateTime.UtcNow - _onlineAt > OnlineIsOld)
                                SetOnline([]);
                        }
                    }
                    await Task.Delay(Interval, cancel).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ServerNewsService", ex);
            }
        }

        private void Show(IReadOnlyList<ServerNewsMessage> messages)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                var (title, text, severity, icon) = messages[i];
                if (severity == ToastSeverity.Success)
                    notifications.Success(title, text, i < MostToasts, ProfileIcons.IsKnown(icon) ? icon : string.Empty);
                else
                    notifications.Info(title, text, i < MostToasts);
            }
        }

        public void Stop()
        {
            _stop?.Cancel();
            _stop?.Dispose();
            _stop = null;
        }

        public void Dispose() => Stop();
    }

    /// <summary>What of an answer of the server is new for this program.</summary>
    internal sealed class ServerNewsReader
    {
        // A phone goes to sleep and wakes up all day long, and a PC can lose the internet for a minute.
        private static readonly TimeSpan Away = TimeSpan.FromMinutes(10), Gap = TimeSpan.FromMinutes(2);
        private readonly Dictionary<string, DateTime> _seen = [];
        private DateTime? _readAt;

        /// <summary>Null before the first answer.</summary>
        public long? Last { get; private set; }

        public IReadOnlyList<ServerNewsMessage> Read(ServerNews news, string openFolder, DateTime now)
        {
            var messages = new List<ServerNewsMessage>();
            // At the start, and when this PC itself was away, they are not the ones who came.
            var isWatching = _readAt is { } before && now - before <= Gap;
            foreach (var someone in news.Online)
            {
                if (isWatching && (!_seen.TryGetValue(someone.Key, out var seen) || now - seen > Away))
                    messages.Add(new ServerNewsMessage(Res("NewsOnlineTitle"), OnlineText(someone), ToastSeverity.Success, someone.Icon));
                _seen[someone.Key] = now;
            }
            if (Last != null)
                messages.AddRange(news.Actions
                    // This one comes from the database already, together with the refreshing of the list (SyncEventService).
                    .Where(action => action.Action != "phone-new-employee" || action.Folder != openFolder)
                    .Select(action => new ServerNewsMessage(Res("NewsPhoneTitle"), ActionText(action, openFolder), ToastSeverity.Info)));
            Last = news.Last;
            _readAt = now;
            return messages;
        }

        private static string OnlineText(ServerNewsPerson someone) => someone.IsPhone
            ? string.Format(Res("NewsOnlinePhoneFmt"), NameOf(someone.Name))
            : someone.Name.Length > 0 ? string.Format(Res("NewsOnlinePersonFmt"), someone.Name, someone.Pc) : string.Format(Res("NewsOnlinePcFmt"), someone.Pc);

        private static string ActionText(ServerNewsAction action, string openFolder)
        {
            var what = string.Join(", ", new[] { action.What, action.File }.Where(part => part.Length > 0));
            var text = string.Format(Res("NewsPhoneFmt"), NameOf(action.Who), Res("PhonesDid_" + action.Action));
            if (what.Length > 0)
                text += ": " + what;
            return action.Folder == openFolder ? text : $"{text} ({action.Folder})";
        }

        // The login that all phones shared before has no name.
        internal static string NameOf(string name) => name.Length > 0 ? name : Res("PhonesShared");

        internal static string Res(string key) => ServerWorkspace.Text(key);
    }
}
