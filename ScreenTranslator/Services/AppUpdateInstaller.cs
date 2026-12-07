using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace ScreenTranslator.Services;

internal static class AppUpdateInstaller
{
  private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{35E7E01E-E816-4A0D-8A36-7D6E7078F85A}_is1";

  internal static ProcessStartInfo CreateStartInfo(
    string installerPath, int parentId, string readyEvent, string settingsPath,
    string? installDirectory = null, bool? allUsers = null)
  {
    var start = new ProcessStartInfo(installerPath) { UseShellExecute = true };
    start.ArgumentList.Add("/SP-");
    start.ArgumentList.Add("/SILENT");
    start.ArgumentList.Add("/NORESTART");
    start.ArgumentList.Add("/NORESTARTAPPLICATIONS");
    start.ArgumentList.Add("/LOG");
    start.ArgumentList.Add("/UPDATE=1");
    start.ArgumentList.Add("/UPDATEPID=" + parentId.ToString(CultureInfo.InvariantCulture));
    start.ArgumentList.Add("/UPDATEREADY=" + readyEvent);
    start.ArgumentList.Add("/UPDATESETTINGS=" + Path.GetFullPath(settingsPath));
    if (installDirectory is not null)
      start.ArgumentList.Add("/DIR=" + Path.GetFullPath(installDirectory));
    if (allUsers is not null)
      start.ArgumentList.Add(allUsers.Value ? "/ALLUSERS" : "/CURRENTUSER");
    return start;
  }

  internal static (string? Directory, bool? AllUsers) FindCurrentInstallation()
  {
    var executableDirectory = Path.GetDirectoryName(Environment.ProcessPath);
    if (executableDirectory is null)
      return (null, null);

    foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
    {
      try
      {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(UninstallKey);
        if (key?.GetValue("InstallLocation") is string directory &&
            string.Equals(Path.GetFullPath(directory).TrimEnd('\\'),
              Path.GetFullPath(executableDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
          return (executableDirectory, hive == RegistryHive.LocalMachine);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
      {
        // Inno Setup can still reuse the previous installation when this lookup is unavailable.
      }
    }

    // A portable/development copy must never be silently overwritten. Setup chooses its installed location.
    return (null, null);
  }

  internal static void Launch(ProcessStartInfo start)
  {
    using var process = Process.Start(start) ?? throw new IOException("The update installer could not be started.");
  }
}
