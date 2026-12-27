using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// With the server: what goes into the log of this PC as an error is also told to the server, so that the owner learns of it. Only the kind of the
    /// failure and the place in the code are sent, never the message: a message can have a name or a file of an employee in it. Does nothing with a folder.
    /// </summary>
    internal sealed partial class ServerErrorSender(Func<AgencyServerClient?> client, TimeSpan? soon = null, TimeSpan? later = null)
    {
        internal const int Most = 20; // so many the server takes at once
        private const int MostLines = 25, MostCauses = 5;
        private readonly TimeSpan _soon = soon ?? TimeSpan.FromSeconds(3), _later = later ?? TimeSpan.FromMinutes(1);
        private readonly object _lock = new();
        private readonly ConditionalWeakTable<Exception, object> _known = [];
        private readonly SemaphoreSlim _oneAtATime = new(1, 1);
        private List<Waiting> _waiting = [];
        private AgencyServerClient? _refused;
        private bool _isPlanned;

        private sealed record Waiting(string Place, string Text, string Trace)
        {
            public int Count { get; set; } = 1;
            public long At { get; set; } = Environment.TickCount64;
        }

        public static ServerErrorSender Instance { get; } = new(() => ServerWorkspace.Current?.Client);

        /// <param name="error">Null: only a text was written, and it stays on this PC.</param>
        public void Take(string source, Exception? error)
        {
            if (client() is not { } server || ReferenceEquals(server, _refused) || (error != null && (IsOrdinary(error) || !_known.TryAdd(error, error))))
                return;
            var one = new Waiting(PlaceOf(source), error == null ? "Error" : TextOf(error), error == null ? string.Empty : TraceOf(error));
            lock (_lock)
            {
                if (_waiting.Find(it => (it.Place, it.Text, it.Trace) == (one.Place, one.Text, one.Trace)) is { } same)
                    (same.Count, same.At) = (same.Count + 1, one.At);
                else if (_waiting.Count < Most)
                    _waiting.Add(one);
                if (_isPlanned)
                    return;
                _isPlanned = true;
            }
            _ = SendSoonAsync();
        }

        private async Task SendSoonAsync()
        {
            var wait = _soon;
            while (true)
            {
                await Task.Delay(wait).ConfigureAwait(false);
                await SendAsync().ConfigureAwait(false);
                lock (_lock)
                {
                    _isPlanned = _waiting.Count > 0;
                    if (!_isPlanned)
                        return;
                }
                wait = _later;
            }
        }

        /// <summary>The program is closing or has failed: what waits goes now, but nobody waits long for it.</summary>
        public void SendNow(TimeSpan longest)
        {
            lock (_lock)
                if (_waiting.Count == 0)
                    return;
            Task.Run(SendAsync).Wait(longest);
        }

        internal async Task SendAsync()
        {
            await _oneAtATime.WaitAsync().ConfigureAwait(false);
            List<Waiting> sent;
            lock (_lock)
                (sent, _waiting) = (_waiting, []);
            try
            {
                if (sent.Count == 0 || client() is not { } server)
                    return; // not with the server any more
                var now = Environment.TickCount64;
                try
                {
                    await server.SendErrorsAsync([.. sent.Select(it => new ServerSentError(it.Place, it.Text, it.Trace, AppSettingsService.CurrentAppVersion, $"Windows {Environment.OSVersion.Version.ToString(3)}", it.Count, (now - it.At) / 1000))]).ConfigureAwait(false);
                }
                catch (AgencyServerException ex) when (ex.MessageKey is "ServerErrorNotFound" or "ServerErrorNoRight")
                {
                    _refused = server; // an older server
                }
                catch (AgencyServerException ex) when (IsNoConnection(ex) || ex.MessageKey is "ServerErrorSlow" or "ServerErrorNoData" or "ServerErrorTooManyTries")
                {
                    lock (_lock)
                        _waiting = [.. sent.Concat(_waiting).Take(Most)];
                }
            }
            catch (Exception ex)
            {
                // Not as an error: it would come back here.
                LoggingService.LogWarning("ServerErrorSender", ex.Message);
            }
            finally
            {
                _oneAtATime.Release();
            }
        }

        private static bool IsNoConnection(AgencyServerException ex) => ex.IsLoginNeeded || ex.MessageKey == "ServerErrorNoConnection";

        /// <summary>Without internet everything fails, and the program says it itself. That is not an error of the program.</summary>
        internal static bool IsOrdinary(Exception error) => CausesOf(error).Any(cause => cause is OperationCanceledException or HttpRequestException or SocketException || (cause is AgencyServerException server && IsNoConnection(server)));

        private static IEnumerable<Exception> CausesOf(Exception error)
        {
            var count = 0;
            for (var cause = error; cause != null && count < MostCauses; cause = cause.InnerException, count++)
                yield return cause;
        }

        /// <summary>Some sources have the name of a firm behind them.</summary>
        internal static string PlaceOf(string source) => CodeWord().Match(source).Value is { Length: > 0 } word ? word : "Program";

        /// <summary>The names of the exceptions with their numbers, the cause at the end.</summary>
        internal static string TextOf(Exception error) => string.Join(" < ", CausesOf(error).Select(cause => $"{cause.GetType().Name} ({CodeOf(cause)})"));

        private static string CodeOf(Exception cause) => cause switch
        {
            AgencyServerException server => server.MessageKey,
            SqliteException sqlite => $"SQLite {sqlite.SqliteExtendedErrorCode}",
            DbException { SqlState: { Length: > 0 } state } => $"SQL {state}",
            _ => $"0x{cause.HResult:X8}",
        };

        /// <summary>The methods, those of the cause first.</summary>
        internal static string TraceOf(Exception error) => string.Join('\n', CausesOf(error).Reverse()
            .SelectMany(cause => new StackTrace(cause, false).GetFrames()).Select(frame => MethodOf(frame.GetMethod())).Where(method => method.Length > 0).Distinct().Take(MostLines));

        private static string MethodOf(System.Reflection.MethodBase? method)
        {
            if (method?.DeclaringType?.FullName is not { } type || type.StartsWith("System.Runtime.", StringComparison.Ordinal))
                return string.Empty;
            // An async method is a class of its own with one method MoveNext.
            var name = AsyncName().Match(type) is { Success: true } inner ? type[..inner.Index] + "." + inner.Groups[1].Value : type + "." + method.Name;
            return GenericPart().Replace(name, string.Empty);
        }

        [GeneratedRegex(@"^[A-Za-z0-9_.]+")]
        private static partial Regex CodeWord();
        [GeneratedRegex(@"\+<(\w+)>")]
        private static partial Regex AsyncName();
        [GeneratedRegex(@"\[\[.*\]\]")]
        private static partial Regex GenericPart();
    }
}
