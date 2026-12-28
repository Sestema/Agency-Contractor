using System;
using Npgsql;

namespace Win11DesktopApp.Services
{
    /// <summary>The only PostgreSQL is the one of the agency server. Without a server there is nothing to connect to.</summary>
    public static class PostgresConnectionFactory
    {
        public const int DefaultConnectionTimeoutSeconds = 10;
        public const int DefaultCommandTimeoutSeconds = 30;
        public const int SyncEventKeepAliveSeconds = 30;

        internal static string ConnectionString(int? keepAliveSeconds = null) =>
            (ServerWorkspace.Current ?? throw new InvalidOperationException("The program is not connected to the server."))
                .DatabaseConnectionString(DefaultConnectionTimeoutSeconds, DefaultCommandTimeoutSeconds, true, keepAliveSeconds);

        public static NpgsqlConnection OpenConnection(AppSettingsService _)
        {
            var connection = CreateConnection();
            connection.Open();
            return connection;
        }

        public static NpgsqlConnection CreateConnection(int? keepAliveSeconds = null) => new(ConnectionString(keepAliveSeconds));
    }
}
