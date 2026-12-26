using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;

namespace _DL.PlaySafe
{
    internal static class PlaySafeSessionPulse
    {
        // PlaySafe's optional username accepts strings or an absent key. JSON null is rejected.
        internal static byte[] Serialize(string userId, string username)
        {
            if (string.IsNullOrWhiteSpace(userId)) return null;
            var body = new Dictionary<string, string> { ["playerUserId"] = userId };
            if (!string.IsNullOrWhiteSpace(username)) body["playerUsername"] = username;
            return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body));
        }
    }
}
