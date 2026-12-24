using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Win11DesktopApp.Services
{
    /// <summary>Which of the two addresses of the same server this PC uses.</summary>
    public enum ServerWay
    {
        /// <summary>The home network when the server answers there, otherwise over the internet.</summary>
        Auto,
        Home,
        Outside,
    }

    /// <summary>
    /// The same server at home and over the internet. The way is chosen only when somebody signs in,
    /// so an open form never changes the connection under the hands.
    /// </summary>
    public static class ServerAddresses
    {
        /// <summary>What may be tried, in this order.</summary>
        public static IReadOnlyList<string> Of(string home, string outside, ServerWay way)
        {
            var all = way switch
            {
                ServerWay.Home => new[] { home },
                ServerWay.Outside => [outside],
                _ => [home, outside],
            };
            return [.. all.Select(address => address.Trim()).Where(address => address.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        public static IReadOnlyList<string> Of(AppSettingsService.AppSettings settings) =>
            Of(settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay);

        /// <summary>The address to sign in at. The login and the password are not sent while looking for it.</summary>
        public static async Task<Uri> FindAsync(IReadOnlyList<string> addresses, Func<Uri, AgencyServerClient>? createClient = null)
        {
            if (addresses.Count == 0)
                throw new AgencyServerException("ServerErrorAddress");
            var places = addresses.Select(Parse).ToList();
            foreach (var place in places.SkipLast(1))
            {
                // In another network something else may answer at the home address, so it is asked who it is first.
                if (await AnswersAsync(place, createClient).ConfigureAwait(false))
                    return place;
            }
            return places[^1]; // the sign-in there says what is wrong
        }

        public static async Task<bool> AnswersAsync(Uri address, Func<Uri, AgencyServerClient>? createClient = null)
        {
            using var client = createClient?.Invoke(address) ?? new AgencyServerClient(address);
            return await client.IsThereAsync().ConfigureAwait(false);
        }

        public static Uri Parse(string text) =>
            AgencyServerClient.TryParseAddress(text, out var address, out var errorKey) ? address! : throw new AgencyServerException(errorKey);

        /// <summary>As it is saved: with http or https and without the slash. An empty one stays empty.</summary>
        public static string Normalize(string text) =>
            string.IsNullOrWhiteSpace(text) ? string.Empty : Parse(text).GetLeftPart(UriPartial.Authority);
    }
}
