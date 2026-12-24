using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    public sealed record ServerNewsMessage(string Title, string Text, ToastSeverity Severity);

    /// <summary>Someone who works with the server now: a person with a phone, or another PC.</summary>
    public sealed record OnlinePerson(string Title, string Place, bool IsPhone)
    {
        /// <summary>One line for a person with an own login, also when the phone and the PC are both there.</summary>
        internal static IEnumerable<OnlinePerson> FromAll(IEnumerable<ServerNewsPerson> all) => all
            .GroupBy(someone => someone.Person == 0 ? someone.Key : $"person/{someone.Person}")
            .Select(same => same.Select(From).ToList())
            .Select(devices => devices[0] with { Place = string.Join(" · ", devices.Select(device => device.Place).Distinct()), IsPhone = devices.All(device => device.IsPhone) });

        internal static OnlinePerson From(ServerNewsPerson someone) => someone switch
        {
            { IsPhone: true } => new(ServerNewsReader.NameOf(someone.Name), ServerNewsReader.Res("OnlinePhone"), true),
            // The PCs of the owner share one login: there the name is there only when a person is chosen in the program.
            { Name.Length: > 0 } => new(someone.Name, string.Format(ServerNewsReader.Res("OnlinePcFmt"), someone.Pc), false),
            _ => new(someone.Pc, ServerNewsReader.Res("OnlinePc"), false),
        };
    }

    /// <summary>
    /// With the server: tells who came online (a PC or a phone) and what was changed from a phone.
    /// Does nothing while the program works with a folder.
    /// </summary>
    public sealed class ServerNewsService(AppNotificationService notifications, CurrentProfileService profiles) : INotifyPropertyChanged, IDisposable
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15), OnlineIsOld = TimeSpan.FromMinutes(1);
        // After a night without internet there can be many: the rest is only under the bell.
        private const int MostToasts = 3;
        private CancellationTokenSource? _stop;
        private DateTime _onlineAt;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>The others, without this PC. Empty with a folder.</summary>
        public IReadOnlyList<OnlinePerson> Online { get; private set; } = [];

        public bool HasOnline => Online.Count > 0;

        public string OnlineCount => string.Format(ServerNewsReader.Res("OnlineCountFmt"), Online.Count);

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
                        }
                        try
                        {
                            var who = profiles.CurrentProfile is { } profile ? $"{profile.FirstName} {profile.LastName}".Trim() : string.Empty;
                            if (await current.Client.GetNewsAsync(reader.Last, who, cancel).ConfigureAwait(false) is not { } news)
                                return; // an older server
                            SetOnline(news.Online);
                            if (current.Person is { } person && news.Access is { Length: > 0 } access && access != person.Access)
                            {
                                await current.RenewPersonAsync(cancel).ConfigureAwait(false);
                                notifications.Info(ServerNewsReader.Res("ServerAccessChangedTitle"), ServerNewsReader.Res("ServerAccessChanged"), true);
                            }
                            Show(reader.Read(news, current.FolderName, DateTime.UtcNow));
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
                var (title, text, severity) = messages[i];
                if (severity == ToastSeverity.Success)
                    notifications.Success(title, text, i < MostToasts);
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
                    messages.Add(new ServerNewsMessage(Res("NewsOnlineTitle"), OnlineText(someone), ToastSeverity.Success));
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
