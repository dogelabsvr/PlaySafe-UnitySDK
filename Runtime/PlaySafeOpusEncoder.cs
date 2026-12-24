using System;
using System.IO;
using Concentus;
using Concentus.Enums;
using Concentus.Structs;

namespace _DL.PlaySafe
{
    // Encodes with native libopus where PlaySafeNativeOpus has one, else with Concentus, which allocates about
    // 56 MB for each 10 s clip.
    //
    // Concentus is a pure-managed C# port of libopus. Per the maintainer it runs at ~40-50% of
    // native libopus speed, and per a documented Android case OpusEncoder.Encode for a 10s
    // buffer can take ~2 seconds. That is the freeze: SILK + CELT analysis runs entirely in
    // managed code on whichever thread calls Encode. Three knobs to make this not freeze
    // Unity's main thread:
    //   1. Cache the encoder. The constructor allocates SILK/CELT state + internal resamplers
    //      and was being paid on every recording window.
    //   2. Drop complexity from the default 10 to 5 (Xiph's mobile-VOIP recommendation). Lower
    //      complexity skips iterations of the noise-shaped quantizer and pitch search.
    //   3. Run Encode on a thread-pool worker (PlaySafeManager does Task.Run on the buffer it
    //      took). The Unity coroutine polls IsCompleted with `yield return null`, so the main
    //      thread keeps ticking frames at full rate even while the encoder is mid-buffer.
    internal static class PlaySafeOpusEncoder
    {
        private const int Channels = 1;
        private const int FrameSize = 960;       // 60 ms @ 16 kHz, 40 ms @ 24 kHz, 20 ms @ 48 kHz
        private const int Complexity = 5;        // Default is 10. Xiph recommends 3-6 on mobile.
        private const int MaxPacketSize = 4000;  // per Opus spec

        /// <summary>How a clip is encoded. Each profile keeps its own cached encoder (used under _encoderLock).</summary>
        internal sealed class Profile
        {
            internal readonly OpusApplication Application;
            internal readonly int Bitrate;
            internal readonly OpusBandwidth? MaxBandwidth;
            internal IFrameEncoder Encoder;
            internal int EncoderRate;

            internal Profile(OpusApplication application, int bitrate, OpusBandwidth? maxBandwidth = null)
            {
                Application = application;
                Bitrate = bitrate;
                MaxBandwidth = maxBandwidth;
            }
        }

        // Moderation clips are transcribed, and Opus's speech mode at a low bitrate is enough for that.
        internal static readonly Profile Transcription = new Profile(OpusApplication.OPUS_APPLICATION_VOIP, 24000);

        // Speaker age clips are scored by a voice classifier. The speech mode reshapes the voice enough to lower a child's
        // score (0.92 as WAV, 0.79 through it, on a test clip); this mode at 64 kbit/s scored within 0.02 of WAV.
        // Wideband because the classifier hears nothing above 8 kHz.
        internal static readonly Profile VoiceAnalysis =
            new Profile(OpusApplication.OPUS_APPLICATION_AUDIO, 64000, OpusBandwidth.OPUS_BANDWIDTH_WIDEBAND);

        /// <summary>One mono encoder with a profile's settings applied.</summary>
        internal interface IFrameEncoder
        {
            /// <summary>Forgets the previous clip and keeps the settings.</summary>
            void Reset();

            /// <summary>Encodes samples[offset .. offset + frameSize) and returns the packet's length.</summary>
            int Encode(float[] samples, int offset, int frameSize, byte[] packet);
        }

        // Tests replace it. Returns null where there is no native encoder; set to null once it has failed.
        internal static Func<int, Profile, IFrameEncoder> NativeFactory = CreateNative;

        internal static IFrameEncoder CreateNative(int sampleRate, Profile profile)
            => PlaySafeNativeOpus.Create(sampleRate, profile, Complexity);

        /// <summary>Why the native encoder was given up, or null.</summary>
        internal static string NativeFailure { get; private set; }

        private static readonly object _encoderLock = new object();

        // Reused under _encoderLock. Reuse means nothing here allocates per encode apart from the
        // final `output.ToArray()` copy that gets handed to UnityWebRequest.
        private static readonly byte[] _packetBuf = new byte[MaxPacketSize];
        private static readonly MemoryStream _outputStream = new MemoryStream(64 * 1024);
        private static readonly float[] _tailFrame = new float[FrameSize];

        // Concentus accepts 8/12/16/24/48 kHz, but FrameSize=960 is only a valid Opus frame at these three.
        internal static bool IsSupportedSampleRate(int sampleRate)
        {
            return sampleRate == 16000 || sampleRate == 24000 || sampleRate == 48000;
        }

        // The encoder is mono-only: average interleaved channels so they aren't encoded as if they were mono.
        internal static float[] DownmixToMono(float[] samples, int channels)
            => DownmixToMono(samples, samples.Length, channels, out _);

        /// <summary>As above for the first <paramref name="sampleCount"/> values of a longer buffer.</summary>
        internal static float[] DownmixToMono(float[] samples, int sampleCount, int channels, out int monoCount)
        {
            monoCount = sampleCount;
            if (channels <= 1)
                return samples;

            monoCount = sampleCount / channels;
            float[] mono = new float[monoCount];
            for (int i = 0; i < mono.Length; i++)
            {
                float sum = 0f;
                int baseIdx = i * channels;
                for (int c = 0; c < channels; c++)
                {
                    sum += samples[baseIdx + c];
                }
                mono[i] = sum / channels;
            }
            return mono;
        }

        private static IFrameEncoder GetEncoder(int sampleRate, Profile profile)
        {
            if (profile.Encoder != null && profile.EncoderRate == sampleRate)
            {
                profile.Encoder.Reset();
                return profile.Encoder;
            }

            (profile.Encoder as IDisposable)?.Dispose();
            profile.Encoder = null;
            profile.Encoder = NativeFactory?.Invoke(sampleRate, profile) ?? new ManagedEncoder(sampleRate, profile);
            profile.EncoderRate = sampleRate;
            return profile.Encoder;
        }

        private sealed class ManagedEncoder : IFrameEncoder
        {
            private readonly OpusEncoder _encoder;
            private readonly Profile _profile;

            internal ManagedEncoder(int sampleRate, Profile profile)
            {
                _encoder = new OpusEncoder(sampleRate, Channels, profile.Application);
                _profile = profile;
                ApplySettings();
            }

            public void Reset()
            {
                _encoder.ResetState();
                ApplySettings();
            }

            // libopus's OPUS_RESET_STATE preserves user CTL params (they live before
            // OPUS_ENCODER_RESET_START in the struct), but Concentus is a port — re-applying
            // the settings unconditionally is two property writes and removes the dependency
            // on that detail. Without this, a deviating ResetState would silently fall back
            // to default complexity (10) and undo the main per-frame optimization.
            private void ApplySettings()
            {
                _encoder.Bitrate = _profile.Bitrate;
                _encoder.Complexity = Complexity;
                if (_profile.MaxBandwidth.HasValue)
                    _encoder.MaxBandwidth = _profile.MaxBandwidth.Value;
            }

            public int Encode(float[] samples, int offset, int frameSize, byte[] packet)
                => _encoder.Encode(new ReadOnlySpan<float>(samples, offset, frameSize), frameSize,
                    new Span<byte>(packet), packet.Length);
        }

        /// <summary>
        /// Synchronous encode. Holds an internal lock so concurrent calls serialize. Safe to call
        /// from any thread (no Unity API access, no I/O). Call it off the main thread
        /// to avoid blocking the frame.
        /// </summary>
        internal static (byte[] blob, int packetCount) Encode(float[] samples, int sampleCount, int sampleRate, Profile profile = null)
        {
            lock (_encoderLock)
            {
                profile ??= Transcription;
                if (NativeFactory != null)
                {
                    try
                    {
                        return EncodeLocked(samples, sampleCount, GetEncoder(sampleRate, profile));
                    }
                    catch (Exception e)
                    {
                        // A missing library or function, or a refused call. The managed encoder takes this clip and
                        // every later one. Encoders already made for the other profile go too.
                        NativeFailure = e.Message;
                        NativeFactory = null;
                        DropEncoder(Transcription);
                        DropEncoder(VoiceAnalysis);
                    }
                }
                return EncodeLocked(samples, sampleCount, GetEncoder(sampleRate, profile));
            }
        }

        private static void DropEncoder(Profile profile)
        {
            (profile.Encoder as IDisposable)?.Dispose();
            profile.Encoder = null;
        }

        private static (byte[] blob, int packetCount) EncodeLocked(float[] samples, int sampleCount, IFrameEncoder encoder)
        {
            _outputStream.SetLength(0);
            _outputStream.Position = 0;

            int packetCount = 0;
            int fullFrames = sampleCount / FrameSize;

            // Full frames slice straight out of the source buffer — no per-frame Array.Copy.
            for (int i = 0; i < fullFrames; i++)
            {
                int encoded = encoder.Encode(samples, i * FrameSize, FrameSize, _packetBuf);

                _outputStream.WriteByte((byte)(encoded >> 8));
                _outputStream.WriteByte((byte)(encoded & 0xFF));
                _outputStream.Write(_packetBuf, 0, encoded);
                packetCount++;
            }

            // One tail frame, zero-padded to FrameSize. Only run if there's a remainder.
            int tailLen = sampleCount - fullFrames * FrameSize;
            if (tailLen > 0)
            {
                Array.Copy(samples, fullFrames * FrameSize, _tailFrame, 0, tailLen);
                Array.Clear(_tailFrame, tailLen, FrameSize - tailLen);

                int encoded = encoder.Encode(_tailFrame, 0, FrameSize, _packetBuf);

                _outputStream.WriteByte((byte)(encoded >> 8));
                _outputStream.WriteByte((byte)(encoded & 0xFF));
                _outputStream.Write(_packetBuf, 0, encoded);
                packetCount++;
            }

            return (_outputStream.ToArray(), packetCount);
        }
    }
}
