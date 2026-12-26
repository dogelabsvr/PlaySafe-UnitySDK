namespace _DL.PlaySafe
{
    internal sealed class CaptureReadiness
    {
        private double _nextAttempt;
        private bool _waiting;

        public bool CanAttempt(bool hasPermission, double now) => hasPermission && now >= _nextAttempt;

        // An external producer supplies samples directly, even when the
        // platform doesn't expose that input to Unity's device enumerator.
        public static bool TrySelectInput(bool external, System.Func<string[]> enumerate, out string device)
        {
            device = null;
            if (external) return true;
            var devices = enumerate();
            if (devices == null || devices.Length == 0) return false;
            device = devices[0];
            return true;
        }

        // Report the first failure of an outage and retry once per second.
        public bool RetryLater(double now)
        {
            _nextAttempt = now + 1;
            bool first = !_waiting;
            _waiting = true;
            return first;
        }

        public void Started()
        {
            _nextAttempt = 0;
            _waiting = false;
        }
    }
}
