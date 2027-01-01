using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Win11DesktopApp.Controls;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Tests
{
    public class ProfileIconTests
    {
        [Fact]
        public void Icons_AreForty_AndTheirWordsAreFitForTheServer()
        {
            Assert.Equal(40, ProfileIcons.Names.Distinct().Count());
            Assert.All(ProfileIcons.Names, name => Assert.Matches(new Regex("^[a-z]{2,20}$"), name));
            Assert.True(ProfileIcons.IsKnown("fox"));
            Assert.False(ProfileIcons.IsKnown("unicorn"));
            Assert.False(ProfileIcons.IsKnown(""));
            Assert.False(ProfileIcons.IsKnown(null));
        }

        [Fact]
        public void Avatar_ShowsTheIcon_OrTheFirstLetter() => OnSta(() =>
        {
            var avatar = new ProfileAvatar { Person = " оксана" };
            Assert.Equal((false, "О"), (avatar.HasPicture, avatar.ShownLetters));
            avatar.Icon = "unicorn"; // of a newer program
            Assert.False(avatar.HasPicture);
            avatar.Letters = "ОК";
            Assert.Equal("ОК", avatar.ShownLetters);
        });

        [Fact]
        public void Online_HasTheIconsAndNames_TwoInTheButtonAndTheRestAsANumber()
        {
            var service = new ServerNewsService(null!, null!);
            service.SetOnline([Person(1, "fox")]);
            Assert.Equal(("P1", false), (service.OnlineNames, service.HasMoreOnline));
            service.SetOnline([Person(1, "fox"), Person(2, "")]);
            Assert.Equal(["fox", ""], service.FirstOnline.Select(person => person.Icon));
            Assert.Equal(("P1, P2", false), (service.OnlineNames, service.HasMoreOnline));

            var changes = 0;
            service.PropertyChanged += (_, _) => changes++;
            service.SetOnline([Person(1, "cat"), Person(2, "")]);
            Assert.Equal(1, changes); // somebody chose another one
            service.SetOnline([.. Enumerable.Range(1, 7).Select(number => Person(number, "fox"))]);
            Assert.Equal((2, "P1, P2", true, "+5"), (service.FirstOnline.Count, service.OnlineNames, service.HasMoreOnline, service.MoreOnline));

            static ServerNewsPerson Person(int number, string icon) => new($"phone/{number}", $"P{number}", "", true, number, icon);
        }

        [Fact]
        public void OwnIcon_IsThereOnlyWithAServerThatKeepsIt()
        {
            var service = new ServerNewsService(null!, null!);
            Assert.False(service.HasIcons);
            service.SetIcon("", "Olena");
            Assert.Equal((true, false, "Olena"), (service.HasIcons, service.HasMyIcon, service.MyName));
            service.SetIcon("fox", "Olena");
            Assert.True(service.HasMyIcon);
            service.SetIcon(null, "");
            Assert.False(service.HasIcons);
        }

        [Fact]
        public async Task Server_TellsTheIcons_AndIsToldWhoChose()
        {
            HttpRequestMessage? asked = null;
            var sent = "";
            using var client = new AgencyServerClient(new Uri("http://server.test"), new Handler(request =>
            {
                asked = request;
                sent = request.Content?.ReadAsStringAsync().Result ?? "";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(request.Method == HttpMethod.Post ? """{"icon":"owl"}""" : """{"last":3,"icon":"fox","online":[{"key":"phone/2","name":"Olena","pc":"","isPhone":true,"person":2,"icon":"cat"},{"key":"pc/a","name":"","pc":"A","isPhone":false}],"actions":[]}""", System.Text.Encoding.UTF8, "application/json"),
                };
            }));
            var news = await client.GetNewsAsync(null, "Іван", CancellationToken.None);
            Assert.Equal(("fox", "cat", ""), (news!.Icon, news.Online[0].Icon, news.Online[1].Icon));

            await client.SaveIconAsync("owl");
            Assert.Equal("/api/icon", asked!.RequestUri!.AbsolutePath);
            Assert.Equal(Uri.EscapeDataString("Іван"), asked.Headers.GetValues("X-Person").Single());
            Assert.Equal("owl", JsonDocument.Parse(sent).RootElement.GetProperty("icon").GetString());
        }

        [Fact]
        public void Newcomer_ComesWithTheIcon()
        {
            var reader = new ServerNewsReader();
            var time = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
            reader.Read(new ServerNews(1, [], []), "Agency", time);
            var message = Assert.Single(reader.Read(new ServerNews(1, [new("phone/2", "Olena", "", true, 2, "fox")], []), "Agency", time.AddSeconds(15)));
            Assert.Equal("fox", message.Icon);
        }

        private static void OnSta(Action test)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try { test(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
                throw new Xunit.Sdk.XunitException(failure.ToString());
        }

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(answer(request));
        }
    }
}
