#if PHOTON_VOICE_DEFINED || PLAYSAFE_TEST_PHOTON_API
using System;
using Photon.Voice;

// Android AudioRecord supplies signed PCM16. Convert a copy only for
// PlaySafe. Keep the encoder buffer intact and the scratch space per voice,
// since the previous voice may still be finishing on another thread.
internal sealed class PhotonShortPlaySafeProcessor : IProcessor<short>
{
    private readonly IProcessor<float> sink;
    private float[] scratch = Array.Empty<float>();

    internal PhotonShortPlaySafeProcessor(IProcessor<float> sink) => this.sink = sink;

    public short[] Process(short[] samples)
    {
        if (samples == null || samples.Length == 0) return samples;
        if (scratch.Length != samples.Length) scratch = new float[samples.Length];
        Photon.Voice.AudioUtil.Convert(samples, scratch, samples.Length);
        sink.Process(scratch);
        return samples;
    }

    // The shared sink belongs to the manager, not to the individual voice.
    public void Dispose() { }
}
#endif
