using System.Windows.Threading;

namespace ScreenTranslator.Services;

internal static class ClipboardThread
{
  private static readonly Lazy<Task<Dispatcher>> ClipboardDispatcher = new(CreateDispatcherAsync);

  internal static async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var dispatcher = await ClipboardDispatcher.Value.WaitAsync(ct).ConfigureAwait(false);
    var operation = dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct);
    // OLE calls can wait for another application even after cancellation. Stop
    // awaiting them without blocking the UI or running clipboard code on an MTA.
    return await operation.Task.WaitAsync(ct).ConfigureAwait(false);
  }

  private static Task<Dispatcher> CreateDispatcherAsync()
  {
    var completion = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      completion.SetResult(Dispatcher.CurrentDispatcher);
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
