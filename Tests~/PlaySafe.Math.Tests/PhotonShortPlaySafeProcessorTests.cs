#if PLAYSAFE_TEST_PHOTON_API
using NUnit.Framework;
using Photon.Voice;

namespace _DL.PlaySafe.Tests
{
    public class PhotonShortPlaySafeProcessorTests
    {
        private sealed class Sink : IProcessor<float>
        {
            public float[] Last;
            public int Calls;
            public float[] Process(float[] frame)
            {
                Calls++;
                Last = frame;
                return frame;
            }
            public void Dispose() => Assert.Fail("The voice must not dispose the shared processor.");
        }

        [Test]
        public void ConvertsACopyAndPreservesTheEncodedFrame()
        {
            var sink = new Sink();
            var processor = new PhotonShortPlaySafeProcessor(sink);
            short[] samples = { -32767, 0, 32767 };
            Assert.AreSame(samples, processor.Process(samples));
            CollectionAssert.AreEqual(new[] { -1f, 0f, 1f }, sink.Last);
            CollectionAssert.AreEqual(new short[] { -32767, 0, 32767 }, samples);
            var first = sink.Last;
            processor.Process(samples);
            Assert.AreSame(first, sink.Last);
            processor.Process(new short[0]);
            processor.Process(null);
            Assert.AreEqual(2, sink.Calls);
        }

        [Test]
        public void ReplacementVoiceOwnsItsBufferEvenWhenTheOldVoiceIsStillFinishing()
        {
            var sink = new Sink();
            var old = new PhotonShortPlaySafeProcessor(sink);
            var next = new PhotonShortPlaySafeProcessor(sink);
            old.Process(new short[] { 0, 1 });
            var first = sink.Last;
            next.Process(new short[] { 2, 3 });
            Assert.AreNotSame(first, sink.Last);
            old.Dispose();
            next.Process(new short[] { 32767 });
            CollectionAssert.AreEqual(new[] { 1f }, sink.Last);
        }
    }
}
#endif
