using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace ScreenTranslator.Services;

internal static class LookupMicrophone
{
  internal static async Task<byte[]?> RecordAsync(Task stop, Func<bool>? held, Action started, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    using var capture = new MediaCapture();
    using var buffer = new InMemoryRandomAccessStream();

    await capture.InitializeAsync(new MediaCaptureInitializationSettings
    {
      StreamingCaptureMode = StreamingCaptureMode.Audio,
      MediaCategory = MediaCategory.Speech,
    }).AsTask(ct);

    if (stop.IsCompleted || held?.Invoke() == false)
      return null;

    var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Low);
    await capture.StartRecordToStreamAsync(profile, buffer).AsTask(ct);
    try
    {
      started();
      var deadline = Environment.TickCount64 + 20_000;
      while (!ct.IsCancellationRequested && !stop.IsCompleted && held?.Invoke() != false && Environment.TickCount64 < deadline)
        await Task.WhenAny(stop, Task.Delay(35, ct));
    }
    finally
    {
      await capture.StopRecordAsync();
    }

    ct.ThrowIfCancellationRequested();
    if (buffer.Size < 256)
      return null;

    using var reader = new DataReader(buffer.GetInputStreamAt(0));
    var size = (uint)buffer.Size;
    var read = await reader.LoadAsync(size).AsTask(ct);
    if (read != size)
      return null;
    var wave = new byte[read];
    reader.ReadBytes(wave);
    return wave;
  }
}
