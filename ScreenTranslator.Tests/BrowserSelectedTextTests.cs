using System.Diagnostics;
using System.IO;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class HostedBrowserTheoryAttribute : TheoryAttribute
{
  public HostedBrowserTheoryAttribute()
  {
    if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
      Skip = "Real browser selection is tested on disposable GitHub-hosted Windows runners.";
  }
}

[Collection("Text selection automation")]
public sealed class BrowserSelectedTextTests
{
  [HostedBrowserTheory]
  [InlineData("chrome", "Google\\Chrome\\Application\\chrome.exe")]
  [InlineData("edge", "Microsoft\\Edge\\Application\\msedge.exe")]
  public async Task NativeBrowserSelection_ReturnsTheHighlightedTextWithoutCopyingTheWholePage(string browser, string relativePath)
  {
    var executable = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
      .Select(folder => Path.Combine(Environment.GetFolderPath(folder), relativePath)).FirstOrDefault(File.Exists);
    Assert.True(executable is not null, $"{browser} is required on the hosted Windows image.");
    var root = AppUpdateServiceTests.CreateTestDirectory();
    var readyTitle = "transtools-selection-ready-" + Guid.NewGuid().ToString("N");
    var document = Path.Combine(root, "selected-text.html");
    await File.WriteAllTextAsync(document, $$"""
      <!doctype html><meta charset="utf-8"><p tabindex="0">prefix 大语言模型 suffix</p>
      <script>
      window.addEventListener('load', () => {
        const p = document.querySelector('p'); p.focus();
        const r = document.createRange(); r.setStart(p.firstChild, 7); r.setEnd(p.firstChild, 12);
        const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
        document.title = '{{readyTitle}}';
      });
      </script>
      """);
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var argument in new[]
    {
      "--user-data-dir=" + Path.Combine(root, "browser-profile"), "--no-first-run", "--no-default-browser-check",
      "--disable-background-networking", "--disable-background-mode", "--disable-extensions", "--disable-gpu", "--window-size=900,600",
      new Uri(document).AbsoluteUri,
    }) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Browser did not start.");
    try
    {
      var deadline = DateTime.UtcNow.AddSeconds(20);
      while (!process.HasExited && DateTime.UtcNow < deadline)
      {
        process.Refresh();
        if (process.MainWindowHandle != IntPtr.Zero && process.MainWindowTitle.Contains(readyTitle, StringComparison.Ordinal))
          break;
        await Task.Delay(100);
      }
      Assert.False(process.HasExited);
      Assert.Contains(readyTitle, process.MainWindowTitle);

      string? selected = null;
      while (DateTime.UtcNow < deadline && selected is null)
      {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { selected = await SelectedTextAutomation.ReadAsync(process.MainWindowHandle, timeout.Token); }
        catch (OperationCanceledException) { }
        if (selected is null) await Task.Delay(100);
      }
      Assert.Equal("大语言模型", selected);
    }
    finally
    {
      if (!process.HasExited)
      {
        process.CloseMainWindow();
        await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
      }
    }
  }
}
