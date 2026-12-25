// The native libraries of Normcore and Photon Voice contain libopus and export its C API. On Android and macOS, clips
// are encoded with the one the game has: no garbage and less CPU than the managed port. Other platforms keep the managed
// encoder: iOS links statically, and Normcore's Windows library exports no opus functions.
#if (PLAYSAFE_NORMCORE || PHOTON_VOICE_DEFINED) && ((UNITY_ANDROID && !UNITY_EDITOR) || UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR))
#define PLAYSAFE_NATIVE_OPUS
#endif

using System;
#if PLAYSAFE_NATIVE_OPUS
using System.Runtime.InteropServices;
#endif

namespace _DL.PlaySafe
{
#if PLAYSAFE_NATIVE_OPUS
    internal sealed class PlaySafeNativeOpus : PlaySafeOpusEncoder.IFrameEncoder, IDisposable
    {
#if PLAYSAFE_NORMCORE
        private const string Library = "RealtimeClient";
#else
        private const string Library = "opus_egpv"; // Photon Voice
#endif

        // opus_defines.h
        private const int SetMaxBandwidth = 4004, SetBitrate = 4002, SetComplexity = 4010, ResetState = 4028;

        private IntPtr _encoder;

        private PlaySafeNativeOpus(IntPtr encoder)
        {
            _encoder = encoder;
        }

        ~PlaySafeNativeOpus() => Dispose();

        public void Dispose()
        {
            IntPtr encoder = _encoder;
            _encoder = IntPtr.Zero;
            if (encoder != IntPtr.Zero)
                opus_encoder_destroy(encoder);
            GC.SuppressFinalize(this);
        }

        /// <summary>Throws when the library or one of its functions is missing, or refuses a setting.</summary>
        internal static PlaySafeOpusEncoder.IFrameEncoder Create(int sampleRate, PlaySafeOpusEncoder.Profile profile, int complexity)
        {
            IntPtr handle = opus_encoder_create(sampleRate, 1, (int)profile.Application, out int error);
            if (error != 0 || handle == IntPtr.Zero)
                throw new InvalidOperationException($"opus_encoder_create failed ({error})");

            var encoder = new PlaySafeNativeOpus(handle);
            encoder.Control(SetBitrate, profile.Bitrate);
            encoder.Control(SetComplexity, complexity);
            if (profile.MaxBandwidth.HasValue)
                encoder.Control(SetMaxBandwidth, (int)profile.MaxBandwidth.Value);
            return encoder;
        }

        // Keeps the settings made in Create.
        public void Reset() => Control(ResetState, 0);

        public int Encode(float[] samples, int offset, int frameSize, byte[] packet)
        {
            int length = opus_encode_float(_encoder, ref samples[offset], frameSize, ref packet[0], packet.Length);
            GC.KeepAlive(this);
            if (length <= 0)
                throw new InvalidOperationException($"opus_encode_float failed ({length})");
            return length;
        }

        private void Control(int request, int value)
        {
            var v = (IntPtr)value;
            int result = opus_encoder_ctl(_encoder, request, v, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, v);
            GC.KeepAlive(this);
            if (result != 0)
                throw new InvalidOperationException($"opus_encoder_ctl({request}, {value}) failed ({result})");
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr opus_encoder_create(int sampleRate, int channels, int application, out int error);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int opus_encode_float(IntPtr encoder, ref float pcm, int frameSize, ref byte packet, int maxBytes);

        // opus_encoder_ctl is variadic. Android reads the value as the third argument, in a register. Apple arm64 reads
        // variadic arguments from the stack, which the ninth argument is the first to use. Passing it as both suits both.
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int opus_encoder_ctl(IntPtr encoder, int request, IntPtr value,
            IntPtr pad4, IntPtr pad5, IntPtr pad6, IntPtr pad7, IntPtr pad8, IntPtr stackValue);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void opus_encoder_destroy(IntPtr encoder);
    }
#else
    internal static class PlaySafeNativeOpus
    {
        internal static PlaySafeOpusEncoder.IFrameEncoder Create(int sampleRate, PlaySafeOpusEncoder.Profile profile, int complexity)
            => null;
    }
#endif
}
