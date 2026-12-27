using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.Services
{
    /// <summary>One saved sign-in: a person on a server.</summary>
    public sealed class ServerAccount
    {
        public string Id { get; set; } = string.Empty;
        /// <summary>Given by the user, as "Test". May be empty.</summary>
        public string Title { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public string OutsideAddress { get; set; } = string.Empty;
        public ServerWay Way { get; set; } = ServerWay.Auto;
        public string Login { get; set; } = string.Empty;
        /// <summary>Kept until the user leaves the account. Only this Windows user on this PC can decrypt it.</summary>
        public string EncryptedPassword { get; set; } = string.Empty;
        public string FolderId { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;
        /// <summary>As the server called the person the last time.</summary>
        public string Name { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;

        private IEnumerable<string> Places => new[] { Address, OutsideAddress }.Where(place => place.Length > 0).Select(place => place.TrimEnd('/'));

        public bool IsAt(string address) => address.Length > 0 && Places.Contains(address.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

        public bool IsSame(string address, string outside, string login) =>
            string.Equals(Login.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase) && (IsAt(address) || IsAt(outside));

        /// <summary>Where it is, without what is the same for everybody.</summary>
        public string Host
        {
            get
            {
                var place = Address.Length > 0 ? Address : OutsideAddress;
                if (!Uri.TryCreate(place, UriKind.Absolute, out var uri))
                    return place;
                return uri.IsDefaultPort || uri.Port == 8088 ? uri.Host : $"{uri.Host}:{uri.Port}";
            }
        }
    }

    /// <summary>
    /// The saved sign-ins of this PC. The open one also stands in the server settings the whole program reads
    /// (ServerAddress, ServerLogin…); <see cref="Keep"/> brings what was changed there back into the list.
    /// </summary>
    public static class ServerAccounts
    {
        /// <summary>The same as on the phone: they keep the servers apart.</summary>
        public static IReadOnlyList<string> Colors { get; } = ["#12A08F", "#E0912B", "#7C6BE0", "#3B82E0", "#D6558B", "#5C9E3A"];

        public static IReadOnlyList<ServerAccount> All(AppSettingsService.AppSettings settings)
        {
            Keep(settings);
            return settings.ServerAccounts;
        }

        /// <summary>The one of the last time; null when there is none.</summary>
        public static ServerAccount? Current(AppSettingsService.AppSettings settings) =>
            All(settings).FirstOrDefault(account => account.Id == settings.ServerAccountId);

        /// <summary>The sign-in from before the accounts becomes the first one here.</summary>
        private static void Keep(AppSettingsService.AppSettings settings)
        {
            settings.ServerAccounts ??= [];
            if (string.IsNullOrWhiteSpace(settings.ServerLogin) || (settings.ServerAddress + settings.ServerOutsideAddress).Trim().Length == 0)
                return;
            var account = settings.ServerAccounts.Find(one => one.Id == settings.ServerAccountId)
                ?? settings.ServerAccounts.Find(one => one.IsSame(settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerLogin))
                ?? Add(settings);
            settings.ServerAccountId = account.Id;
            (account.Address, account.OutsideAddress, account.Way) = (settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay);
            (account.Login, account.EncryptedPassword) = (settings.ServerLogin, settings.EncryptedServerPassword);
            (account.FolderId, account.FolderName) = (settings.ServerFolderId, settings.ServerFolderName);
        }

        public static ServerAccount Add(AppSettingsService.AppSettings settings)
        {
            var accounts = settings.ServerAccounts;
            var account = new ServerAccount
            {
                Id = Guid.NewGuid().ToString("N"),
                Color = Colors.FirstOrDefault(color => accounts.All(one => one.Color != color)) ?? Colors[accounts.Count % Colors.Count],
            };
            accounts.Add(account);
            return account;
        }

        /// <summary>
        /// The program works with this one from now on. The number of its folder is taken later, by
        /// <see cref="AppSettingsService.UseServerFolder"/>: the look of the folder before must be put away first.
        /// </summary>
        public static void Use(AppSettingsService.AppSettings settings, ServerAccount account)
        {
            if (settings.ServerAccountId != account.Id)
            {
                Keep(settings);
                WorkspaceSwitchService.ForgetFolderChoices(settings);
            }
            settings.ServerAccountId = account.Id;
            (settings.ServerAddress, settings.ServerOutsideAddress, settings.ServerWay) = (account.Address, account.OutsideAddress, account.Way);
            (settings.ServerLogin, settings.EncryptedServerPassword) = (account.Login, account.EncryptedPassword);
        }

        /// <summary>The next start asks for the password.</summary>
        public static void ForgetPassword(AppSettingsService.AppSettings settings, ServerAccount account)
        {
            account.EncryptedPassword = string.Empty;
            if (settings.ServerAccountId == account.Id)
                settings.EncryptedServerPassword = string.Empty;
        }

        public static void Remove(AppSettingsService.AppSettings settings, ServerAccount account)
        {
            settings.ServerAccounts.Remove(account);
            if (settings.ServerAccountId != account.Id)
                return;
            // Otherwise it would come back by itself. The number of the folder stays: the look of the program is still kept under it.
            settings.ServerAccountId = settings.ServerAddress = settings.ServerOutsideAddress = settings.ServerLogin = settings.EncryptedServerPassword = string.Empty;
            settings.ServerWay = ServerWay.Auto;
        }

        /// <summary>For the list at the next start. True when something is new.</summary>
        public static bool KeepFace(AppSettingsService.AppSettings settings, string name, string icon)
        {
            if (Current(settings) is not { } account || (account.Name, account.Icon) == (name, icon))
                return false;
            (account.Name, account.Icon) = (name, icon);
            return true;
        }
    }
}
