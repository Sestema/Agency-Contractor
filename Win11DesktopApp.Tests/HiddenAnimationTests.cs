using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Win11DesktopApp.Tests
{
    public class HiddenAnimationTests
    {
        // "Loaded" also comes for an unseen element, and an endless animation started by it never stops:
        // the page then keeps the PC busy. Start it with a trigger on IsVisible and stop it on the way out.
        [Fact]
        public void EndlessAnimations_AreNotStartedByLoaded()
        {
            var app = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "Win11DesktopApp");
            var files = Directory.GetFiles(Path.Combine(app, "Views"), "*.xaml")
                .Concat(Directory.GetFiles(Path.Combine(app, "Resources"), "*.xaml"))
                .Append(Path.Combine(app, "App.xaml"))
                .Where(file => Path.GetFileName(file) != "SplashWindow.xaml"); // seen as long as it lives

            var wrong = files.Where(file => Regex.Matches(File.ReadAllText(file), @"<EventTrigger\b.*?</EventTrigger>", RegexOptions.Singleline)
                .Any(trigger => trigger.Value.Contains("RepeatBehavior=\"Forever\"", StringComparison.Ordinal)));

            Assert.Empty(wrong.Select(Path.GetFileName));
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
