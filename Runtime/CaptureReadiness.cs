namespace _DL.PlaySafe
{
    internal sealed class CaptureReadiness
    {
        private double _nextAttempt;
        private bool _waiting;

        public bool CanAttempt(bool hasPermission, double now) => hasPermission && now >= _nextAttempt;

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
