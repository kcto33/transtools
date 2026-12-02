using System.Diagnostics;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace ScreenTranslator.Services;

internal static class LookupMicrophone
{
  private static readonly TimeSpan RecordingLimit = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan MinimumRecording = TimeSpan.FromMilliseconds(120);

  internal static async Task<byte[]?> RecordAsync(
    Task<bool> release, Action started, Action limitReached, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (release.IsCompleted)
      return null;

    using var buffer = new InMemoryRandomAccessStream();
    bool? send = null;
    TimeSpan duration;
    using (var capture = new MediaCapture())
    {
      await capture.InitializeAsync(new MediaCaptureInitializationSettings
      {
        StreamingCaptureMode = StreamingCaptureMode.Audio,
        MediaCategory = MediaCategory.Speech,
      }).AsTask(ct);

      ct.ThrowIfCancellationRequested();
      if (release.IsCompleted)
        return null;

      var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Low);
      await capture.StartRecordToStreamAsync(profile, buffer).AsTask(ct);
      var startTime = Stopwatch.GetTimestamp();
      try
      {
        ct.ThrowIfCancellationRequested();
        if (release.IsCompleted)
          return null;

        started();
        try
        {
          send = await release.WaitAsync(RecordingLimit, ct);
        }
        catch (TimeoutException)
        {
          // Finalize the audio at the recording limit and hold it until the user releases.
        }
        duration = Stopwatch.GetElapsedTime(startTime);
      }
      finally
      {
        await capture.StopRecordAsync();
      }
    }

    ct.ThrowIfCancellationRequested();
    if (duration < MinimumRecording || buffer.Size < 256)
      return null;

    if (!(send ?? await WaitForReleaseAfterLimitAsync(release, limitReached, ct)))
      return null;

    ct.ThrowIfCancellationRequested();
    using var reader = new DataReader(buffer.GetInputStreamAt(0));
    var size = (uint)buffer.Size;
    var read = await reader.LoadAsync(size).AsTask(ct);
    if (read != size)
      return null;
    var wave = new byte[read];
    reader.ReadBytes(wave);
    return wave;
  }

  internal static Task<bool> WaitForReleaseAfterLimitAsync(Task<bool> release, Action limitReached, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!release.IsCompleted)
      limitReached();
    return release.WaitAsync(ct);
  }
}
