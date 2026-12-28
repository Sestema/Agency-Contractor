using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.AppStartup.Steps
{
    /// <summary>With what the program works: the server, a folder, or without data. Before the other services are made.</summary>
    public sealed class ConnectStep : IStartupStep
    {
        public string Name => "connect";

        public async Task<StartupStepResult> RunAsync(StartupContext ctx, CancellationToken ct)
        {
            App.BuildServices();
            return await ctx.App.ConnectAsync()
                ? StartupStepResult.Continue
                : StartupStepResult.Stop;
        }
    }
}
