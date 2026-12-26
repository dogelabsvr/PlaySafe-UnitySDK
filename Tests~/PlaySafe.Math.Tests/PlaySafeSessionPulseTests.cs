using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace _DL.PlaySafe.Tests
{
    public class PlaySafeSessionPulseTests
    {
        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        public void MissingIdentitySkipsPulse(string id)
        {
            Assert.IsNull(PlaySafeSessionPulse.Serialize(id, "Tester"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        public void MissingNicknameOmitsOptionalKey(string name)
        {
            var body = JObject.Parse(Encoding.UTF8.GetString(PlaySafeSessionPulse.Serialize("test-id", name)));
            Assert.AreEqual("test-id", (string)body["playerUserId"]);
            Assert.IsFalse(body.ContainsKey("playerUsername"));
            Assert.AreEqual(1, body.Count);
        }

        [Test]
        public void NicknameSurvivesUtf8AndEscaping()
        {
            const string name = "雪 \"Tester\"";
            var body = JObject.Parse(Encoding.UTF8.GetString(PlaySafeSessionPulse.Serialize("test-id", name)));
            Assert.AreEqual("test-id", (string)body["playerUserId"]);
            Assert.AreEqual(name, (string)body["playerUsername"]);
            Assert.AreEqual(2, body.Count);
        }
    }
}
