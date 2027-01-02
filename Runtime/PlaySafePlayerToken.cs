using System;
using System.Text;
using Newtonsoft.Json.Linq;

namespace _DL.PlaySafe
{
    /// <summary>
    /// Holds the player token the game's own backend signed, and decides when to ask for the next one.
    /// Times are seconds on a clock that only moves forward, so a wrong device date cannot break the refresh.
    /// Kept free of UnityEngine so it can be unit-tested. Main thread only.
    /// </summary>
    internal sealed class PlaySafePlayerToken
    {
        internal const string HeaderName = "X-PlaySafe-Player-Token";
        internal const double RetryDelaySeconds = 30;
        private const double RefreshMarginSeconds = 60;
        private const double MaxLifetimeSeconds = 3600;

        private double _refreshAt;
        private double _earliestRetryAt;
        private bool _isFetching;
        // Bumped by Clear, so a token fetched for the previous player is dropped when it arrives late.
        private int _generation;

        internal string Value { get; private set; }

        internal bool ShouldFetch(double now) => !_isFetching && now >= _refreshAt;

        internal int BeginFetch()
        {
            _isFetching = true;
            return _generation;
        }

        /// <summary>Stores the fetched token. False keeps the old one and tries again after a delay.</summary>
        internal bool CompleteFetch(int generation, string token, double now, DateTimeOffset deviceTime)
        {
            if (generation != _generation)
                return false;

            _isFetching = false;
            _earliestRetryAt = now + RetryDelaySeconds;
            token = token?.Trim();

            if (!TryReadLifetime(token, deviceTime, out double lifetime))
            {
                _refreshAt = _earliestRetryAt;
                return false;
            }

            Value = token;
            double untilRefresh = Math.Max(lifetime - RefreshMarginSeconds, lifetime / 2);
            _refreshAt = now + Math.Max(RetryDelaySeconds, untilRefresh);
            return true;
        }

        /// <summary>The server refused this token, for example because it expired while the device slept.</summary>
        internal void OnRefused(string refusedToken, double now)
        {
            // A reply to a request sent with an older token says nothing about the current one.
            if (refusedToken == null || refusedToken != Value)
                return;

            Value = null;
            // The delay keeps a wrong secret from asking the game's backend for a token on every request.
            _refreshAt = Math.Max(now, _earliestRetryAt);
        }

        internal void Clear()
        {
            _generation++;
            _isFetching = false;
            _refreshAt = 0;
            Value = null;
        }

        // Only reads the times; the signature is PlaySafe's to check.
        private static bool TryReadLifetime(string token, DateTimeOffset deviceTime, out double lifetime)
        {
            lifetime = 0;
            string[] parts = token?.Split('.');
            if (parts == null || parts.Length != 3)
                return false;

            try
            {
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                JObject claims = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));

                double? expiresAt = claims.Value<double?>("exp");
                if (expiresAt == null)
                    return false;

                // iat comes from the same clock as exp; the device's own date is only the fallback.
                double issuedAt = claims.Value<double?>("iat") ?? deviceTime.ToUnixTimeSeconds();
                lifetime = Math.Min(MaxLifetimeSeconds, Math.Max(0, expiresAt.Value - issuedAt));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
