using System;
using Concentus.Structs;
using NUnit.Framework;

namespace _DL.PlaySafe.Tests
{
    [NonParallelizable]
    public class PlaySafeNativeOpusTests
    {
        private static float[] Speechlike(double seconds, int sampleRate)
        {
            var random = new Random(1);
            var samples = new float[(int)(seconds * sampleRate)];
            double phase = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                double t = i / (double)sampleRate, value = 0;
                phase += 2 * Math.PI * (120 + 30 * Math.Sin(3 * t)) / sampleRate;
                for (int harmonic = 1; harmonic < 14; harmonic++)
                    value += Math.Sin(phase * harmonic) / harmonic;
                samples[i] = (float)(0.15 * Math.Max(0, Math.Sin(15.7 * t)) * value + 0.004 * (random.NextDouble() - 0.5));
            }
            return samples;
        }

        private sealed class FailingEncoder : PlaySafeOpusEncoder.IFrameEncoder, IDisposable
        {
            internal int FramesLeft;
            internal bool Disposed;
            public void Reset() { }
            public void Dispose() => Disposed = true;

            public int Encode(float[] samples, int offset, int frameSize, byte[] packet)
            {
                if (FramesLeft-- <= 0) throw new InvalidOperationException("native failed");
                packet[0] = 0;
                return 1;
            }
        }

        [SetUp]
        [TearDown]
        public void ResetEncoders()
        {
            // One failing call drops every cached encoder.
            PlaySafeOpusEncoder.NativeFactory = (_, _) => throw new InvalidOperationException("reset");
            PlaySafeOpusEncoder.Transcription.EncoderRate = PlaySafeOpusEncoder.VoiceAnalysis.EncoderRate = 0;
            PlaySafeOpusEncoder.Encode(new float[960], 960, 48000);
            PlaySafeOpusEncoder.Transcription.EncoderRate = PlaySafeOpusEncoder.VoiceAnalysis.EncoderRate = 0;
            PlaySafeOpusEncoder.NativeFactory = PlaySafeOpusEncoder.CreateNative;
        }

        [TestCase(0)]
        [TestCase(7)]
        public void Encode_WhenTheNativeEncoderFails_SendsTheWholeClipThroughTheManagedOne(int framesBeforeFailure)
        {
            float[] samples = Speechlike(1.01, 48000);
            PlaySafeOpusEncoder.NativeFactory = null;
            byte[] managed = PlaySafeOpusEncoder.Encode(samples, samples.Length, 48000).blob;

            var failing = new FailingEncoder { FramesLeft = framesBeforeFailure };
            int made = 0;
            PlaySafeOpusEncoder.Transcription.EncoderRate = 0;
            PlaySafeOpusEncoder.NativeFactory = (_, _) => { made++; return failing; };
            byte[] first = PlaySafeOpusEncoder.Encode(samples, samples.Length, 48000).blob;
            byte[] second = PlaySafeOpusEncoder.Encode(samples, samples.Length, 48000).blob;

            Assert.AreEqual(managed, first);
            Assert.AreEqual(managed, second);
            Assert.AreEqual(1, made, "a failed native encoder must not be tried again");
            Assert.IsTrue(failing.Disposed);
            Assert.AreEqual("native failed", PlaySafeOpusEncoder.NativeFailure);
        }

        [Test]
        public void DownmixToMono_ReadsOnlyTheFilledPartOfALongerBuffer()
        {
            float[] mono = PlaySafeOpusEncoder.DownmixToMono(new[] { 1f, 0f, 0.5f, -0.5f, 9f, 9f }, 4, 2, out int count);
            Assert.AreEqual(new[] { 0.5f, 0f }, mono);
            Assert.AreEqual(2, count);

            float[] samples = { 0.1f, 0.2f, 9f };
            Assert.AreSame(samples, PlaySafeOpusEncoder.DownmixToMono(samples, 2, 1, out count));
            Assert.AreEqual(2, count);
        }

#if PLAYSAFE_NORMCORE || PHOTON_VOICE_DEFINED
        [OneTimeSetUp]
        public void FindNativeLibrary()
        {
            var assembly = typeof(PlaySafeNativeOpusTests).Assembly;
            // Library name to path, from the test project's properties.
            var paths = new System.Collections.Generic.Dictionary<string, string>();
            foreach (System.Reflection.AssemblyMetadataAttribute data in
                     assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
                paths[data.Key] = data.Value;
            try
            {
                System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(assembly, (name, _, _) =>
                    paths.TryGetValue(name, out string path) ? System.Runtime.InteropServices.NativeLibrary.Load(path) : IntPtr.Zero);
            }
            catch (InvalidOperationException) { } // Already set.
        }

        private static byte[] EncodeWith(bool native, float[] samples, int sampleRate, PlaySafeOpusEncoder.Profile profile)
        {
            profile.EncoderRate = 0;
            PlaySafeOpusEncoder.NativeFactory = native ? PlaySafeOpusEncoder.CreateNative : null;
            var (blob, packetCount) = PlaySafeOpusEncoder.Encode(samples, samples.Length, sampleRate, profile);
            Assert.AreEqual((samples.Length + 959) / 960, packetCount);
            if (native) Assert.IsNotNull(PlaySafeOpusEncoder.NativeFactory, PlaySafeOpusEncoder.NativeFailure);
            return blob;
        }

        // Always at 48 kHz: the managed decoder garbles 24 kHz output of the two-layer packets both encoders make.
        private const int DecodeRate = 48000;

        private static float[] Decode(byte[] blob)
        {
#pragma warning disable CS0618
            var decoder = new OpusDecoder(DecodeRate, 1);
#pragma warning restore CS0618
            var pcm = new float[blob.Length * 2880];
            int written = 0;
            for (int offset = 0; offset < blob.Length;)
            {
                int length = (blob[offset] << 8) | blob[offset + 1];
                written += decoder.Decode(new ReadOnlySpan<byte>(blob, offset + 2, length), new Span<float>(pcm, written, 5760), 5760, false);
                offset += 2 + length;
            }
            Array.Resize(ref pcm, written);
            return pcm;
        }

        // Loudness per 20 ms, compared at the best small delay: Opus keeps no waveform, so samples are not comparable.
        private static double EnvelopeCorrelation(float[] a, int rateA, float[] b)
        {
            int blockA = rateA / 50, block = DecodeRate / 50, count = Math.Min(a.Length / blockA, b.Length / block) - 1;
            double best = -1;
            for (int delay = 0; delay < block; delay += block / 16)
            {
                double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
                for (int i = 0; i < count; i++)
                {
                    double ea = 0, eb = 0;
                    for (int j = 0; j < blockA; j++)
                        ea += a[i * blockA + j] * a[i * blockA + j];
                    for (int j = 0; j < block; j++)
                        eb += b[i * block + j + delay] * b[i * block + j + delay];
                    ea = Math.Sqrt(ea / blockA); eb = Math.Sqrt(eb / block);
                    sa += ea; sb += eb; saa += ea * ea; sbb += eb * eb; sab += ea * eb;
                }
                best = Math.Max(best, (count * sab - sa * sb) / Math.Sqrt((count * saa - sa * sa) * (count * sbb - sb * sb)));
            }
            return best;
        }

        [TestCase(16000)]
        [TestCase(24000)]
        [TestCase(48000)]
        public void NativeEncoder_MakesTheSameKindOfClipAsTheManagedOne(int sampleRate)
        {
            foreach (var profile in new[] { PlaySafeOpusEncoder.Transcription, PlaySafeOpusEncoder.VoiceAnalysis })
            {
                float[] samples = Speechlike(4.01, sampleRate);
                byte[] managed = EncodeWith(false, samples, sampleRate, profile);
                byte[] native = EncodeWith(true, samples, sampleRate, profile);

                float[] managedPcm = Decode(managed), nativePcm = Decode(native);
                Assert.AreEqual(managedPcm.Length, nativePcm.Length);
                double managedFit = EnvelopeCorrelation(samples, sampleRate, managedPcm);
                double nativeFit = EnvelopeCorrelation(samples, sampleRate, nativePcm);
                TestContext.WriteLine($"{sampleRate} Hz {profile.Application}: {managed.Length} -> {native.Length} B, fit {managedFit:F4} -> {nativeFit:F4}, " +
                                      $"config {managed[2] >> 3} -> {native[2] >> 3}");
                Assert.Greater(nativeFit, 0.98);
                Assert.Greater(nativeFit, managedFit - 0.01);
                // The bitrate reached the encoder: the variadic call passed its value.
                Assert.That(native.Length, Is.InRange(managed.Length * 0.7, managed.Length * 1.3));
            }
        }

        [Test]
        public void NativeEncoder_RepeatsAClipExactly_AndAllocatesOnlyTheResult()
        {
            float[] samples = Speechlike(10, 48000);
            byte[] first = EncodeWith(true, samples, 48000, PlaySafeOpusEncoder.Transcription);
            long before = GC.GetAllocatedBytesForCurrentThread();
            byte[] second = PlaySafeOpusEncoder.Encode(samples, samples.Length, 48000).blob;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(first, second, "the previous clip must not affect the next");
            Assert.Less(allocated, second.Length + 1024);
        }
#endif
    }
}
