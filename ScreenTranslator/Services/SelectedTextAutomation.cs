using System.Runtime.InteropServices;
using System.Text;
using ScreenTranslator.Interop;
using Uia = Interop.UIAutomationClient;

namespace ScreenTranslator.Services;

internal static class SelectedTextAutomation
{
  private static readonly SemaphoreSlim ReadGate = new(1, 1);

  internal static async Task<string?> ReadAsync(IntPtr window, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (window == IntPtr.Zero || !await ReadGate.WaitAsync(0, ct).ConfigureAwait(false))
      return null;

    // UIA providers can block inside another application. Never run them on the WPF thread,
    // and keep just one worker in flight if a provider ignores cancellation.
    var read = Task.Run(() =>
    {
      try
      {
        return ReadWindowSelection(window, ct);
      }
      catch (Exception ex) when (ex is OperationCanceledException or
        InvalidOperationException or COMException or UnauthorizedAccessException)
      {
        return null;
      }
      finally
      {
        ReadGate.Release();
      }
    });
    return await read.WaitAsync(ct).ConfigureAwait(false);
  }

  private static string? ReadWindowSelection(IntPtr window, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    // Use the native UIA3 COM API: the legacy managed TextPatternRange wrapper can
    // crash in RawTextRange_GetText on Windows 11, including for ordinary text boxes.
    using var scope = new AutomationComScope();
    var automation = scope.Track<Uia.IUIAutomation>(new Uia.CUIAutomation8());
    var timeouts = (Uia.IUIAutomation2)automation;
    timeouts.ConnectionTimeout = 200;
    timeouts.TransactionTimeout = 200;
    var walker = scope.Track(automation.RawViewWalker);
    var root = scope.Track(automation.ElementFromHandle(window));
    if (root is null)
      return null;
    var focused = scope.Track(automation.GetFocusedElement());
    if (focused is not null && IsWithinWindow(focused, window, walker, scope, ct))
    {
      var element = focused;
      for (var depth = 0; element is not null && depth < 32; depth++)
      {
        ct.ThrowIfCancellationRequested();
        if (element.CurrentIsPassword != 0)
          return null;
        var text = ReadSelection(element, ct);
        if (!string.IsNullOrEmpty(text))
          return text;
        // Do not substitute an old page selection for a focused address bar or text input.
        if (depth == 0 && element.CurrentControlType == Uia.UIA_ControlTypeIds.UIA_EditControlTypeId)
          return text;
        if (element.CurrentNativeWindowHandle == window)
          break;
        element = scope.Track(walker.GetParentElement(element));
      }
    }

    ct.ThrowIfCancellationRequested();
    // Chromium can report focus on a container while its selected range belongs to the web document.
    var documentType = scope.Track(automation.CreatePropertyCondition(Uia.UIA_PropertyIds.UIA_ControlTypePropertyId,
      Uia.UIA_ControlTypeIds.UIA_DocumentControlTypeId));
    var textAvailable = scope.Track(automation.CreatePropertyCondition(Uia.UIA_PropertyIds.UIA_IsTextPatternAvailablePropertyId, true));
    var visible = scope.Track(automation.CreatePropertyCondition(Uia.UIA_PropertyIds.UIA_IsOffscreenPropertyId, false));
    var textDocument = scope.Track(automation.CreateAndCondition(documentType, textAvailable));
    var condition = scope.Track(automation.CreateAndCondition(textDocument, visible));
    var document = scope.Track(root.FindFirst(Uia.TreeScope.TreeScope_Descendants, condition));
    return document is null ? ReadSelection(root, ct) : ReadSelection(document, ct);
  }

  private static bool IsWithinWindow(Uia.IUIAutomationElement element, IntPtr window,
    Uia.IUIAutomationTreeWalker walker, AutomationComScope scope, CancellationToken ct)
  {
    for (var depth = 0; element is not null && depth < 64; depth++)
    {
      ct.ThrowIfCancellationRequested();
      if (element.CurrentNativeWindowHandle == window)
        return true;
      element = scope.Track(walker.GetParentElement(element));
    }
    return false;
  }

  // Return empty for a confirmed empty range, and null when selection reading is unavailable.
  internal static string? ReadSelection(Uia.IUIAutomationElement element, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (element.CurrentIsPassword != 0)
      return null;

    using var scope = new AutomationComScope();
    Uia.IUIAutomationTextPattern? pattern;
    try
    {
      pattern = element.GetCurrentPattern(Uia.UIA_PatternIds.UIA_TextPatternId) as Uia.IUIAutomationTextPattern;
    }
    catch (COMException)
    {
      return null;
    }
    if (pattern is null)
      return null;
    scope.Track(pattern);
    var ranges = scope.Track(pattern.GetSelection());

    var selected = new StringBuilder();
    for (var index = 0; index < ranges.Length; index++)
    {
      ct.ThrowIfCancellationRequested();
      var remaining = 32768 - selected.Length;
      if (remaining <= 0)
        break;
      var range = scope.Track(ranges.GetElement(index));
      var text = range.GetText(remaining);
      if (!string.IsNullOrWhiteSpace(text))
      {
        if (selected.Length > 0)
          selected.AppendLine();
        selected.Append(text);
      }
    }
    return selected.ToString().Trim();
  }
}
