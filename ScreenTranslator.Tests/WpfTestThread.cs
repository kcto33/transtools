using System.Windows;
using System.Windows.Threading;

namespace ScreenTranslator.Tests;

internal static class WpfTestThread
{
  private static readonly Lazy<Dispatcher> UiDispatcher = new(CreateDispatcher);

  internal static void Run(Action action)
  {
    UiDispatcher.Value.InvokeAsync(action).Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
  }

  private static Dispatcher CreateDispatcher()
  {
    var completion = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      // Application resources belong to this thread. Keep its dispatcher alive
      // for all window tests rather than leaving Application on a finished STA.
      _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
      completion.SetResult(Dispatcher.CurrentDispatcher);
      Dispatcher.Run();
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
  }
}
