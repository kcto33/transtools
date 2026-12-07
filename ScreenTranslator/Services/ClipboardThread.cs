using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ScreenTranslator.Interop;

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
