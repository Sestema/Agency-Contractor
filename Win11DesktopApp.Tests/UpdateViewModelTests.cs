using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Velopack;
using Win11DesktopApp.ViewModels;
using Xunit;

namespace Win11DesktopApp.Tests;

public class UpdateViewModelTests
{
    private static VelopackAsset Release(string version, string notes) => new() { Version = SemanticVersion.Parse(version), NotesMarkdown = notes };

    private static string[] TextsOf(UpdateInfo update, string language) =>
        [.. UpdateViewModel.NotesOf(update, language).Select(line => string.Concat(line.Parts.Select(part => part.Text)))];

    [Fact]
    public void Whoever_skipped_a_version_reads_its_news_too()
    {
        var update = new UpdateInfo(
            Release("0.2.36", "- newest"), false, Release("0.2.34", "- old"),
            [Release("0.2.35", "# Agency Contractor 0.2.35 — x\n- middle"), Release("0.2.36", "- newest")]);

        var texts = TextsOf(update, "uk");

        Assert.Equal(["newest", "middle"], [texts[0], texts[2]]);
        Assert.EndsWith("0.2.35", texts[1]);
        Assert.Equal(3, texts.Length);
    }

    [Fact]
    public async Task A_failure_is_told_and_it_can_be_tried_again()
    {
        var tries = 0;
        var model = new UpdateViewModel("0.2.35", "0.2.34", [], (_, _) => { tries++; return Task.FromResult<string?>("no internet"); });

        for (var i = 1; i <= 2; i++)
        {
            Assert.True(model.InstallCommand.CanExecute(null));
            model.InstallCommand.Execute(null);
            await Task.Yield();
            Assert.Equal(i, tries);
            Assert.True(model.IsError);
            Assert.False(model.IsInstalling);
            Assert.Contains("no internet", model.Status);
        }
    }

    [Fact]
    public async Task Closing_the_window_stops_the_download()
    {
        var token = CancellationToken.None;
        var done = new TaskCompletionSource<string?>();
        var model = new UpdateViewModel("0.2.35", "0.2.34", [], (_, stop) => { token = stop; return done.Task; });

        model.InstallCommand.Execute(null);
        Assert.True(model.IsInstalling);
        Assert.False(model.InstallCommand.CanExecute(null));
        Assert.False(token.IsCancellationRequested);

        model.Stop();
        Assert.True(token.IsCancellationRequested);
        done.SetResult(null);
        await Task.Delay(50);
        Assert.False(model.IsError);
        Assert.Equal(string.Empty, model.Status);
    }
}
