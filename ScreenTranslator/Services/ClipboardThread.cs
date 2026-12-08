using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using WpfClipboard = System.Windows.Clipboard;

namespace ScreenTranslator.Services;

internal static class ClipboardThread
{
  private sealed record WorkerContext(Dispatcher Dispatcher, IntPtr OwnerHwnd);

  private static readonly Lazy<Task<WorkerContext>> Worker = new(CreateWorkerAsync);

  internal static async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var context = await Worker.Value.WaitAsync(ct).ConfigureAwait(false);
    var operation = context.Dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct);
    // OLE calls can wait for another application even after cancellation. Stop
    // awaiting them without blocking the UI or running clipboard code on an MTA.
    return await operation.Task.WaitAsync(ct).ConfigureAwait(false);
  }

  /// <summary>
  /// Writes Unicode text to the Windows clipboard on the dedicated clipboard STA thread
  /// using direct Win32 APIs (fast, non-blocking for UI thread and low-level mouse hooks).
  /// </summary>
  internal static async Task<bool> TrySetTextAsync(string text, CancellationToken ct = default)
  {
    if (string.IsNullOrEmpty(text))
      return false;

    var context = await Worker.Value.WaitAsync(ct).ConfigureAwait(false);
    for (var attempt = 0; attempt < 8; attempt++)
    {
      ct.ThrowIfCancellationRequested();
      var ok = await context.Dispatcher
        .InvokeAsync(() => TrySetUnicodeTextWin32(context.OwnerHwnd, text), DispatcherPriority.Normal, ct)
        .Task.WaitAsync(ct).ConfigureAwait(false);
      if (ok)
        return true;

      await Task.Delay(15 * (attempt + 1), ct).ConfigureAwait(false);
    }

    return false;
  }

  /// <summary>
  /// Reads Unicode text from the Windows clipboard on the dedicated clipboard STA thread.
  /// </summary>
  internal static async Task<string?> TryGetTextAsync(CancellationToken ct = default)
  {
    var context = await Worker.Value.WaitAsync(ct).ConfigureAwait(false);
    for (var attempt = 0; attempt < 4; attempt++)
    {
      ct.ThrowIfCancellationRequested();
      var (opened, text) = await context.Dispatcher
        .InvokeAsync(() => TryGetUnicodeTextWin32(context.OwnerHwnd), DispatcherPriority.Normal, ct)
        .Task.WaitAsync(ct).ConfigureAwait(false);
      if (opened)
        return text;

      await Task.Delay(20 * (attempt + 1), ct).ConfigureAwait(false);
    }

    return null;
  }

  /// <summary>
  /// Reads an image from the Windows clipboard on the dedicated STA thread and encodes it as PNG.
  /// </summary>
  internal static async Task<(byte[] PngBytes, int Width, int Height)?> TryGetImagePngAsync(
    int maxEdgePx = 4096,
    int maxBytes = 12 * 1024 * 1024,
    CancellationToken ct = default)
  {
    var context = await Worker.Value.WaitAsync(ct).ConfigureAwait(false);
    for (var attempt = 0; attempt < 4; attempt++)
    {
      ct.ThrowIfCancellationRequested();
      try
      {
        var image = await context.Dispatcher
          .InvokeAsync(() =>
          {
            if (!WpfClipboard.ContainsImage())
              return null;

            var bmp = WpfClipboard.GetImage();
            if (bmp is null || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0 ||
                bmp.PixelWidth > maxEdgePx || bmp.PixelHeight > maxEdgePx)
              return null;

            if (!bmp.IsFrozen)
              bmp.Freeze();
            return bmp;
          }, DispatcherPriority.Normal, ct)
          .Task.WaitAsync(ct).ConfigureAwait(false);

        if (image is null)
          return null;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        if (stream.Length == 0 || stream.Length > maxBytes)
          return null;

        return (stream.ToArray(), image.PixelWidth, image.PixelHeight);
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch (Exception ex) when (ex is COMException or ExternalException)
      {
        await Task.Delay(20 * (attempt + 1), ct).ConfigureAwait(false);
      }
      catch
      {
        return null;
      }
    }

    return null;
  }

  /// <summary>
  /// Writes a PNG-encoded image to the Windows clipboard on the dedicated STA thread.
  /// </summary>
  internal static async Task<bool> TrySetImagePngAsync(byte[] pngBytes, CancellationToken ct = default)
  {
    if (pngBytes is null || pngBytes.Length == 0)
      return false;

    BitmapImage bitmap;
    try
    {
      bitmap = new BitmapImage();
      using var stream = new MemoryStream(pngBytes, writable: false);
      bitmap.BeginInit();
      bitmap.CacheOption = BitmapCacheOption.OnLoad;
      bitmap.StreamSource = stream;
      bitmap.EndInit();
      bitmap.Freeze();
    }
    catch
    {
      return false;
    }

    var context = await Worker.Value.WaitAsync(ct).ConfigureAwait(false);
    for (var attempt = 0; attempt < 6; attempt++)
    {
      ct.ThrowIfCancellationRequested();
      try
      {
        await context.Dispatcher
          .InvokeAsync(() => WpfClipboard.SetImage(bitmap), DispatcherPriority.Normal, ct)
          .Task.WaitAsync(ct).ConfigureAwait(false);
        return true;
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch (Exception ex) when (ex is COMException or ExternalException)
      {
        await Task.Delay(20 * (attempt + 1), ct).ConfigureAwait(false);
      }
      catch
      {
        return false;
      }
    }

    return false;
  }

  private static bool TrySetUnicodeTextWin32(IntPtr ownerHwnd, string text)
  {
    if (!NativeMethods.OpenClipboard(ownerHwnd))
      return false;

    IntPtr hGlobal = IntPtr.Zero;
    try
    {
      if (!NativeMethods.EmptyClipboard())
        return false;

      var charCount = text.Length + 1;
      var byteCount = (nuint)(charCount * sizeof(char));
      hGlobal = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, byteCount);
      if (hGlobal == IntPtr.Zero)
        return false;

      var ptr = NativeMethods.GlobalLock(hGlobal);
      if (ptr == IntPtr.Zero)
        return false;

      try
      {
        Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
        Marshal.WriteInt16(ptr, text.Length * sizeof(char), 0);
      }
      finally
      {
        NativeMethods.GlobalUnlock(hGlobal);
      }

      if (NativeMethods.SetClipboardData(NativeMethods.CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
        return false;

      // Ownership of hGlobal transferred to Windows upon SetClipboardData success.
      hGlobal = IntPtr.Zero;
      return true;
    }
    finally
    {
      if (hGlobal != IntPtr.Zero)
        NativeMethods.GlobalFree(hGlobal);
      NativeMethods.CloseClipboard();
    }
  }

  private static (bool Opened, string? Text) TryGetUnicodeTextWin32(IntPtr ownerHwnd)
  {
    if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_UNICODETEXT))
      return (true, null);

    if (!NativeMethods.OpenClipboard(ownerHwnd))
      return (false, null);

    try
    {
      var handle = NativeMethods.GetClipboardData(NativeMethods.CF_UNICODETEXT);
      if (handle == IntPtr.Zero)
        return (true, null);

      var ptr = NativeMethods.GlobalLock(handle);
      if (ptr == IntPtr.Zero)
        return (true, null);

      try
      {
        return (true, Marshal.PtrToStringUni(ptr));
      }
      finally
      {
        NativeMethods.GlobalUnlock(handle);
      }
    }
    finally
    {
      NativeMethods.CloseClipboard();
    }
  }

  private static Task<WorkerContext> CreateWorkerAsync()
  {
    var completion = new TaskCompletionSource<WorkerContext>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      var ownerParams = new HwndSourceParameters("transtools.ClipboardOwner")
      {
        Width = 0,
        Height = 0,
        ParentWindow = NativeMethods.HWND_MESSAGE,
        WindowStyle = 0,
      };
      using var ownerSource = new HwndSource(ownerParams);
      completion.SetResult(new WorkerContext(Dispatcher.CurrentDispatcher, ownerSource.Handle));
      Dispatcher.Run();
    })
    {
      IsBackground = true,
      Name = "transtools.Clipboard",
    };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task;
  }
}
