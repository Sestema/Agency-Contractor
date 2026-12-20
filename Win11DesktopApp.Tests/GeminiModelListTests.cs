using Win11DesktopApp.Services;
using Xunit;

namespace Win11DesktopApp.Tests
{
    public class GeminiModelListTests
    {
        [Fact]
        public void List_HasNewModels_AndNoShutDownOne()
        {
            Assert.Contains("gemini-4-neon", GeminiApiService.AvailableModels);
            Assert.Contains("gemini-3.8-flash", GeminiApiService.AvailableModels);
            Assert.DoesNotContain("gemini-2.0-flash", GeminiApiService.AvailableModels);
        }

        [Fact]
        public void SavedShutDownModel_MovesTo38Flash_OthersStay()
        {
            Assert.Equal("gemini-3.8-flash", GeminiApiService.NormalizeModel("gemini-2.0-flash"));
            Assert.Equal("gemini-2.5-pro", GeminiApiService.NormalizeModel("gemini-2.5-pro"));
            var service = new GeminiApiService();
            service.SetModel("gemini-2.0-flash");
            Assert.Equal("gemini-3.8-flash", service.CurrentModel);
        }
    }
}
