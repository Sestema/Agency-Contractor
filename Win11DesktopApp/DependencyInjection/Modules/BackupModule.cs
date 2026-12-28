using Microsoft.Extensions.DependencyInjection;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.DependencyInjection
{
    internal static class BackupModule
    {
        public static IServiceCollection AddBackup(this IServiceCollection services)
        {
            services.AddSingleton(sp => new DailySqliteBackupService(sp.GetRequiredService<FolderService>()));
            return services;
        }
    }
}
