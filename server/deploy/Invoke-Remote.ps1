function Invoke-TranstoolsRemote
{
  param(
    [Parameter(Mandatory)][string]$Target,
    [Parameter(Mandatory)][string]$Command,
    [Parameter(Mandatory)][AllowEmptyString()][string]$InputText
  )

  $start = [System.Diagnostics.ProcessStartInfo]::new('ssh.exe')
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $start.RedirectStandardInput = $true
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  $start.StandardInputEncoding = [System.Text.UTF8Encoding]::new($false)
  foreach ($argument in @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=8', '-o', 'StrictHostKeyChecking=yes', '-o', 'UpdateHostKeys=no', $Target, $Command))
  {
    $start.ArgumentList.Add($argument)
  }
  $process = [System.Diagnostics.Process]::new()
  $process.StartInfo = $start
  try
  {
    [void]$process.Start()
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.StandardInput.Write($InputText.Replace("`r`n", "`n") + "`n")
    $process.StandardInput.Close()
    $process.WaitForExit()
    $output = $stdout.GetAwaiter().GetResult()
    $errorOutput = $stderr.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0)
    {
      throw "Remote command failed ($($process.ExitCode)): $errorOutput$output"
    }
    if ($errorOutput) { Write-Information $errorOutput -InformationAction Continue }
    return $output
  }
  finally
  {
    $process.Dispose()
  }
}
