#if PHOTON_VOICE_DEFINED
using System;
using System.Threading;
using _DL.PlaySafe;
using Photon.Voice;

public class PhotonPlaySafeProcessor : IProcessor<float>
{
  public PlaySafeManager playSafeManager;

  private long _processCallCount;
  private long _totalSamplesSeen;
  private long _nonSilentSampleCount;
  private const float DiagnosticSilenceThreshold = 0.02f;

  public struct Stats
  {
    public long ProcessCallCount;
    public long TotalSamplesSeen;
    public long NonSilentSampleCount;
  }

  public void ResetStats()
  {
    Interlocked.Exchange(ref _processCallCount, 0);
    Interlocked.Exchange(ref _totalSamplesSeen, 0);
    Interlocked.Exchange(ref _nonSilentSampleCount, 0);
  }

  public Stats GetStatsSnapshot()
  {
    return new Stats
    {
      ProcessCallCount = Interlocked.Read(ref _processCallCount),
      TotalSamplesSeen = Interlocked.Read(ref _totalSamplesSeen),
      NonSilentSampleCount = Interlocked.Read(ref _nonSilentSampleCount),
    };
  }

  public float[] Process (float[] buf)
  {
    Interlocked.Increment(ref _processCallCount);
    if (buf != null && buf.Length > 0)
    {
      Interlocked.Add(ref _totalSamplesSeen, buf.Length);
      long nonSilent = 0;
      for (int i = 0; i < buf.Length; i++)
      {
        if (Math.Abs(buf[i]) > DiagnosticSilenceThreshold) nonSilent++;
      }
      if (nonSilent > 0) Interlocked.Add(ref _nonSilentSampleCount, nonSilent);
    }

    // A voice can outlive the manager during a scene change. Never
    // replace or shorten the frame that Photon will encode.
    if (playSafeManager && buf != null) playSafeManager.AppendToBuffer(buf);

    return buf;
  }

  // Photon disposes processors with every LocalVoice (leaving a room, runner teardown, recorder
  // restart), but this one is shared and re-attached to each new voice. It owns nothing: the
  // manager's buffer outlives voices so a window that spans a teardown can still be sent.
  public void Dispose ()
  {
  }
}
#endif
