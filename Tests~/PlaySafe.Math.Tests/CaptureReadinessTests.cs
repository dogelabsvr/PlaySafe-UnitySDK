using NUnit.Framework;

namespace _DL.PlaySafe.Tests
{
    public class CaptureReadinessTests
    {
        [Test]
        public void LateGrantAndDeviceRecovery()
        {
            var gate = new CaptureReadiness();
            Assert.IsFalse(gate.CanAttempt(false, 0));
            Assert.IsTrue(gate.CanAttempt(true, 1));
            Assert.IsTrue(gate.RetryLater(1));
            Assert.IsFalse(gate.CanAttempt(true, 1.9));
            Assert.IsTrue(gate.CanAttempt(true, 2));
            Assert.IsFalse(gate.RetryLater(2));
            Assert.IsFalse(gate.CanAttempt(false, 3));
            Assert.IsTrue(gate.CanAttempt(true, 4));
            gate.Started();
            Assert.IsTrue(gate.CanAttempt(true, 4));
            Assert.IsTrue(gate.RetryLater(4));
        }
    }
}
