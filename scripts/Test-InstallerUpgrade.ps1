param(
  [Parameter(Mandatory = $true)]
  [string]$InstallerPath,
  [Parameter(Mandatory = $true)]
  [string]$ExpectedExecutable,
  [Parameter(Mandatory = $true)]
  [string]$Version,
  [string]$PreviousTag = 'v1.0.10'
)

$ErrorActionPreference = 'Stop'

# This test installs and runs application packages only on a disposable hosted Actions runner.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')
{
  throw 'Installer upgrade validation requires a disposable GitHub-hosted runner.'
}

$repositoryRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$validationRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot ('artifacts\installer-validation\' + [Guid]::NewGuid().ToString('N'))))
if (-not $validationRoot.StartsWith($repositoryRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $validationRoot))
{
  throw 'Validation requires a new directory inside the checkout.'
}

$uninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{35E7E01E-E816-4A0D-8A36-7D6E7078F85A}_is1'
foreach ($hive in @([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryHive]::LocalMachine))
{
  $registryRoot = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, [Microsoft.Win32.RegistryView]::Registry64)
  try
  {
    $installed = $registryRoot.OpenSubKey($uninstallKey)
    if ($null -ne $installed)
    {
      $installed.Dispose()
      throw 'This runner already contains a transtools installation; refusing to replace it.'
    }
  }
  finally { $registryRoot.Dispose() }
}

New-Item -ItemType Directory -Path $validationRoot | Out-Null
$installDirectory = Join-Path $validationRoot 'Installed app'
$profileDirectory = Join-Path $validationRoot '配置 profile'
$notesDirectory = Join-Path $profileDirectory 'notes'
New-Item -ItemType Directory -Path $notesDirectory | Out-Null
$settingsPath = Join-Path $profileDirectory 'settings.json'
$notePath = Join-Path $notesDirectory 'preserved-note.rtf'
[IO.File]::WriteAllText($notePath, '{\rtf1\ansi Existing note must survive an upgrade.}')

Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
$protectedValue = [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect(
  [Guid]::NewGuid().ToByteArray(), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser))
$profile = @{
  Language = 'en'
  Hotkey = 'Ctrl+Alt+Shift+F13'
  PasteHistoryHotkey = 'Ctrl+Alt+Shift+F14'
  ScreenshotHotkey = 'Ctrl+Alt+Shift+F15'
  FloatingNoteHotkey = 'Ctrl+Alt+Shift+F16'
  CheckForUpdatesAutomatically = $false
  ClipboardHistoryMaxItems = 7
  DefaultTo = 'ja'
  ActiveProviderId = 'mock'
  Providers = @{ youdao = @{ AppId = 'preserved-app-id'; AppSecretProtected = $protectedValue } }
  Bubble = @{ BackgroundColor = '#010203'; FontSize = 17 }
  FloatingNotes = @{ SaveDirectory = $notesDirectory; LastLeft = 64; LastTop = 64 }
  Lookup = @{ Hotkey = 'Ctrl+Alt+Shift+F17'; VoiceHotkey = 'Ctrl+Alt+Shift+F18'; KeyProtected = $protectedValue }
}
[IO.File]::WriteAllText($settingsPath, ($profile | ConvertTo-Json -Depth 8))
$profileHash = (Get-FileHash -LiteralPath $settingsPath -Algorithm SHA256).Hash
$noteHash = (Get-FileHash -LiteralPath $notePath -Algorithm SHA256).Hash

$releaseHeaders = @{ 'User-Agent' = 'transtools-installer-validation' }
if ($env:GH_TOKEN) { $releaseHeaders.Authorization = 'Bearer ' + $env:GH_TOKEN }
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/kcto33/transtools/releases/tags/$PreviousTag" -Headers $releaseHeaders
$previousVersion = $PreviousTag.TrimStart('v')
$oldAsset = @($release.assets | Where-Object { $_.name -eq "transtools-$previousVersion-setup.exe" })
if ($oldAsset.Count -ne 1 -or $oldAsset[0].digest -notmatch '^sha256:[a-fA-F0-9]{64}$')
{
  throw 'The previous release must contain exactly one installer with a SHA-256 digest.'
}
$oldInstaller = Join-Path $validationRoot 'previous-setup.exe'
Invoke-WebRequest -Uri $oldAsset[0].browser_download_url -OutFile $oldInstaller
if ((Get-FileHash -LiteralPath $oldInstaller -Algorithm SHA256).Hash -ne $oldAsset[0].digest.Substring(7))
{
  throw 'The previous installer failed SHA-256 verification.'
}

$initial = Start-Process -FilePath $oldInstaller -ArgumentList @(
  '/SP-', '/VERYSILENT', '/NORESTART', '/CURRENTUSER', '/NOICONS',
  ('/DIR="' + $installDirectory + '"'), ('/LOG="' + (Join-Path $validationRoot 'initial-install.log') + '"')
) -PassThru -WindowStyle Hidden
if (-not $initial.WaitForExit(180000) -or $initial.ExitCode -ne 0)
{
  throw 'Installing the previous release failed.'
}
$targetExecutable = Join-Path $installDirectory 'transtools.exe'
if (([version](Get-Item -LiteralPath $targetExecutable).VersionInfo.FileVersion).ToString(3) -ne ([version]$previousVersion).ToString(3))
{
  throw 'The previous application version was not installed correctly.'
}
$oldHash = (Get-FileHash -LiteralPath $targetExecutable -Algorithm SHA256).Hash

# A controlled parent waits for the ready handshake, just as the app does before Shutdown().
# No process is force-terminated and no directories or existing installations are cleaned up.
$parentStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
$parentStart.UseShellExecute = $false
$parentStart.CreateNoWindow = $true
$parentStart.RedirectStandardInput = $true
$parentStart.ArgumentList.Add('-NoProfile')
$parentStart.ArgumentList.Add('-NonInteractive')
$parentStart.ArgumentList.Add('-Command')
$parentStart.ArgumentList.Add('[Console]::ReadLine() | Out-Null')
$updateParent = [Diagnostics.Process]::Start($parentStart)
$readyName = 'Local\transtools-update-ready-' + [Guid]::NewGuid().ToString('N')
$ready = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $readyName)
try
{
  $upgrade = Start-Process -FilePath ([IO.Path]::GetFullPath($InstallerPath)) -ArgumentList @(
    '/SP-', '/SILENT', '/NORESTART', '/NORESTARTAPPLICATIONS', '/CURRENTUSER', '/NOICONS', '/UPDATE=1',
    ('/UPDATEPID=' + $updateParent.Id), ('/UPDATEREADY=' + $readyName),
    ('/UPDATESETTINGS="' + $settingsPath + '"'), ('/DIR="' + $installDirectory + '"'),
    ('/LOG="' + (Join-Path $validationRoot 'upgrade.log') + '"')
  ) -PassThru -WindowStyle Hidden
  if (-not $ready.WaitOne([TimeSpan]::FromSeconds(90))) { throw 'The installer did not signal readiness.' }
  if ($updateParent.HasExited) { throw 'The installer did not wait for its update parent.' }
  if ((Get-FileHash -LiteralPath $targetExecutable -Algorithm SHA256).Hash -ne $oldHash)
  {
    throw 'Application files changed before the update parent exited.'
  }
  $updateParent.StandardInput.WriteLine('continue')
  if (-not $updateParent.WaitForExit(15000)) { throw 'The update parent failed to exit gracefully.' }
  if (-not $upgrade.WaitForExit(180000) -or $upgrade.ExitCode -ne 0) { throw 'The in-app installer upgrade failed.' }
}
finally
{
  if (-not $updateParent.HasExited) { $updateParent.StandardInput.Close() }
  $updateParent.Dispose()
  $ready.Dispose()
}

$expectedHash = (Get-FileHash -LiteralPath $ExpectedExecutable -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $targetExecutable -Algorithm SHA256).Hash -ne $expectedHash)
{
  throw 'The installed application does not match the packaged executable.'
}
if (([version](Get-Item -LiteralPath $targetExecutable).VersionInfo.FileVersion).ToString(3) -ne ([version]$Version).ToString(3))
{
  throw 'The installed application has an unexpected version.'
}

$restarted = $null
$restartDeadline = [DateTime]::UtcNow.AddSeconds(30)
do
{
  $restarted = Get-CimInstance Win32_Process -Filter "Name = 'transtools.exe'" |
    Where-Object { $_.ExecutablePath -eq $targetExecutable -and $_.CommandLine -and $_.CommandLine.Contains($settingsPath) } |
    Select-Object -First 1
  if (-not $restarted) { Start-Sleep -Milliseconds 250 }
}
while (-not $restarted -and [DateTime]::UtcNow -lt $restartDeadline)
if (-not $restarted) { throw 'The updated application did not restart with the original settings profile.' }
Start-Sleep -Seconds 3
if (-not (Get-Process -Id $restarted.ProcessId -ErrorAction SilentlyContinue))
{
  throw 'The restarted application exited unexpectedly.'
}
if ((Get-FileHash -LiteralPath $settingsPath -Algorithm SHA256).Hash -ne $profileHash -or
    (Get-FileHash -LiteralPath $notePath -Algorithm SHA256).Hash -ne $noteHash)
{
  throw 'The upgrade changed the original configuration or note contents.'
}

$report = @{
  previous_version = $previousVersion
  version = $Version
  installer_compiled = $true
  parent_wait_verified = $true
  executable_sha256 = $expectedHash.ToLowerInvariant()
  settings_preserved = $true
  credentials_preserved = $true
  note_preserved = $true
  restart_with_original_profile = $true
}
[IO.File]::WriteAllText((Join-Path $validationRoot 'validation.json'), ($report | ConvertTo-Json))
Write-Output ('Installer upgrade validated: ' + $previousVersion + ' -> ' + $Version)
