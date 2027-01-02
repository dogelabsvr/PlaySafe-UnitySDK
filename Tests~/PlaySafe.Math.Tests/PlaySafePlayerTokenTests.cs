using System;
using System.Text;
using NUnit.Framework;
using _DL.PlaySafe;

namespace _DL.PlaySafe.Tests
{
    public class PlaySafePlayerTokenTests
    {
        private static readonly DateTimeOffset DeviceTime = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private static string Token(string claims)
        {
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"e30.{payload}.sig";
        }

        private static PlaySafePlayerToken Holding(string token, double now)
        {
            var playerToken = new PlaySafePlayerToken();
            Assert.IsTrue(playerToken.CompleteFetch(playerToken.BeginFetch(), token, now, DeviceTime));
            return playerToken;
        }

        [Test]
        public void AToken_IsRefreshedAMinuteBeforeItExpires()
        {
            var playerToken = Holding(Token("{\"iat\":1800000000,\"exp\":1800000900}"), now: 100);

            Assert.IsFalse(playerToken.ShouldFetch(100 + 839));
            Assert.IsTrue(playerToken.ShouldFetch(100 + 840));
        }

        [TestCase("{\"iat\":1700000000,\"exp\":1700000900}", 840, TestName = "AWrongDeviceDate_DoesNotMatterWithIat")]
        [TestCase("{\"exp\":1800000900}", 840, TestName = "WithoutIat_TheDeviceDateIsUsed")]
        [TestCase("{\"iat\":1800000000,\"exp\":1900000000}", 3540, TestName = "ALifetimeIsNeverTrustedPastAnHour")]
        [TestCase("{\"iat\":1800000000,\"exp\":1800000090}", 45, TestName = "AShortToken_IsRefreshedHalfwayThrough")]
        [TestCase("{\"iat\":1800000000,\"exp\":1800000000}", 30, TestName = "AnExpiredToken_IsNotRefetchedEveryFrame")]
        public void RefreshTime(string claims, double refreshAfter)
        {
            var playerToken = Holding(Token(claims), now: 0);

            Assert.IsFalse(playerToken.ShouldFetch(refreshAfter - 1));
            Assert.IsTrue(playerToken.ShouldFetch(refreshAfter));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not-a-jwt")]
        [TestCase("a.b.c")]
        [TestCase("e30.e30.sig")]
        public void AnUnusableReply_KeepsTheOldToken_AndRetriesAfterADelay(string reply)
        {
            string good = Token("{\"iat\":1800000000,\"exp\":1800000900}");
            var playerToken = Holding(good, now: 0);

            Assert.IsFalse(playerToken.CompleteFetch(playerToken.BeginFetch(), reply, 840, DeviceTime));

            Assert.AreEqual(good, playerToken.Value);
            Assert.IsFalse(playerToken.ShouldFetch(840 + 29));
            Assert.IsTrue(playerToken.ShouldFetch(840 + 30));
        }

        [Test]
        public void OnlyOneFetchRunsAtATime()
        {
            var playerToken = new PlaySafePlayerToken();
            Assert.IsTrue(playerToken.ShouldFetch(0));

            playerToken.BeginFetch();

            Assert.IsFalse(playerToken.ShouldFetch(1000));
        }

        [Test]
        public void ATokenFetchedForThePreviousPlayer_IsDropped()
        {
            var playerToken = new PlaySafePlayerToken();
            int previousPlayer = playerToken.BeginFetch();
            playerToken.Clear();

            Assert.IsFalse(playerToken.CompleteFetch(previousPlayer, Token("{\"exp\":1800000900}"), 0, DeviceTime));
            Assert.IsNull(playerToken.Value);
        }

        [Test]
        public void ARefusedToken_IsReplaced_ButALateReplyToAnOlderOneIsIgnored()
        {
            string current = Token("{\"iat\":1800000000,\"exp\":1800000900}");
            var playerToken = Holding(current, now: 0);

            playerToken.OnRefused("older", 10);
            playerToken.OnRefused(null, 10);
            Assert.AreEqual(current, playerToken.Value);
            Assert.IsFalse(playerToken.ShouldFetch(10));

            playerToken.OnRefused(current, 100);
            Assert.IsNull(playerToken.Value);
            Assert.IsTrue(playerToken.ShouldFetch(100));
        }

        [Test]
        public void ATokenRefusedRightAway_IsNotRefetchedOnEveryRequest()
        {
            string token = Token("{\"iat\":1800000000,\"exp\":1800000900}");
            var playerToken = Holding(token, now: 0);

            playerToken.OnRefused(token, 1);

            Assert.IsFalse(playerToken.ShouldFetch(29));
            Assert.IsTrue(playerToken.ShouldFetch(30));
        }
    }
}
