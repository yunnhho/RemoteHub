using System;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class HelperOptionsTests
    {
        private static readonly string[] Relay =
        {
            "--relay", "--server", "https://hub.example:8443", "--pin", "AB12", "--session", "s-1",
            "--token", "tok", "--monitor", "1", "--mode", "view", "--admin", "kim",
        };

        [Fact]
        public void ParsesRelayArguments()
        {
            var o = HelperOptions.Parse(Relay);
            Assert.Equal(HelperMode.Relay, o.Mode);
            Assert.Equal(new Uri("https://hub.example:8443"), o.Server);
            Assert.Equal("AB12", o.Pin);
            Assert.Equal("s-1", o.SessionId);
            Assert.Equal("tok", o.Token);
            Assert.Equal(1, o.Monitor);
            Assert.False(o.Control);
            Assert.Equal("kim", o.Admin);
            Assert.Null(o.Proxy);
        }

        [Fact]
        public void Token_ComesFromTheEnvironment_WhenNotOnTheCommandLine()
        {
            var args = new[] { "--relay", "--server", "https://h", "--session", "s", "--mode", "view" };
            Assert.Equal("envtok", HelperOptions.Parse(args, " envtok ").Token);
            Assert.Throws<ArgumentException>(() => HelperOptions.Parse(args, null));
            Assert.Equal("tok", HelperOptions.Parse(Relay, "envtok").Token); // explicit --token (debugging) wins
        }

        [Fact]
        public void RelayUriUsesWssAndEscapesSessionId()
        {
            var o = HelperOptions.Parse(Relay);
            Assert.Equal("wss://hub.example:8443/ws/relay?session_id=s-1", o.RelayUri.AbsoluteUri);
            Assert.Equal("ws://h/base/ws/relay?session_id=a%20b",
                HelperOptions.BuildRelayUri(new Uri("http://h/base/"), "a b").AbsoluteUri);
        }

        [Fact]
        public void ParsesThumbnailArgumentsWithProxy()
        {
            var o = HelperOptions.Parse(new[]
            {
                "--thumbnails", "--server", "https://h", "--pin", "P", "--token", "t", "--request", "r9",
                "--max-width", "200", "--proxy", "http://proxy:3128",
            });
            Assert.Equal(HelperMode.Thumbnails, o.Mode);
            Assert.Equal("r9", o.RequestId);
            Assert.Equal(200, o.MaxWidth);
            Assert.Equal(new Uri("http://proxy:3128"), o.Proxy);
            Assert.Equal("https://h/api/agent/thumbnails", o.ThumbnailUri.AbsoluteUri);
        }

        [Fact]
        public void ThumbnailMaxWidthDefaultsTo320()
        {
            var o = HelperOptions.Parse(new[] { "--thumbnails", "--server", "https://h", "--token", "t", "--request", "r" });
            Assert.Equal(320, o.MaxWidth);
        }

        [Fact]
        public void ParsesBench()
        {
            Assert.Equal(HelperMode.Bench, HelperOptions.Parse(new[] { "--bench" }).Mode);
            Assert.Equal(3, HelperOptions.Parse(new[] { "--bench", "--seconds", "3" }).BenchSeconds);
        }

        [Fact]
        public void BannerTextShowsAdminAndMode()
        {
            Assert.Equal("원격 접속 중 – kim (보기)", HelperOptions.Parse(Relay).BannerText);
            var control = (string[])Relay.Clone();
            control[12] = "control";
            Assert.Equal("원격 접속 중 – kim (제어)", HelperOptions.Parse(control).BannerText);
        }

        [Theory]
        [InlineData("")]
        [InlineData("--relay")]
        [InlineData("--relay --server ftp://x --session s --token t --mode control")]
        [InlineData("--relay --server http://x --session s --token t --mode control")]
        [InlineData("--thumbnails --server http://x --token t --request r")]
        [InlineData("--relay --server https://x --session s --token t --mode admin")]
        [InlineData("--relay --server https://x --session s --token t --mode view --monitor -1")]
        [InlineData("--relay --server https://x --session s --token t --mode view --monitor x")]
        [InlineData("--relay --server")]
        [InlineData("--relay --bogus 1")]
        [InlineData("--thumbnails --server https://x --token t")]
        [InlineData("--thumbnails --server https://x --token t --request r --max-width 0")]
        public void RejectsInvalidArguments(string commandLine)
        {
            var args = commandLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Throws<ArgumentException>(() => HelperOptions.Parse(args));
        }
    }
}
