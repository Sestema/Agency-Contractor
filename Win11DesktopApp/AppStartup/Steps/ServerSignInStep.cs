using System.Threading;
using System.Threading.Tasks;

namespace Win11DesktopApp.AppStartup.Steps
{
    public sealed class ServerSignInStep : IStartupStep
    {
        public string Name => "server";

        public async Task<StartupStepResult> RunAsync(StartupContext ctx, CancellationToken ct)
        {
            App.BuildServices();
            return !App.IsServerMode || await ctx.App.SignInToServerAsync()
                ? StartupStepResult.Continue
                : StartupStepResult.Stop;
        }
    }
}
