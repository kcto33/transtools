using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;

namespace ScreenTranslator.Interop;

internal sealed class AutomationComScope : IDisposable
{
  private readonly List<object> _references = [];

  [return: NotNullIfNotNull(nameof(value))]
  internal T? Track<T>(T? value) where T : class
  {
    if (value is not null)
      _references.Add(value);
    return value;
  }

  public void Dispose()
  {
    for (var index = _references.Count - 1; index >= 0; index--)
    {
      try
      {
        if (Marshal.IsComObject(_references[index]))
          Marshal.ReleaseComObject(_references[index]);
      }
      catch (InvalidComObjectException)
      {
        // A provider can invalidate a COM proxy when its window closes.
      }
    }
  }
}
