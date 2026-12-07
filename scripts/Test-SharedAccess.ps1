param(
  [Parameter(Mandatory)][string]$InviteCode,
  [Parameter(Mandatory)][string]$DeviceId,
  [string]$Endpoint = 'https://transtools-kcto33.eastasia.cloudapp.azure.com'
)

$ErrorActionPreference = 'Stop'
$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$http = [System.Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(60)
$results = [System.Collections.Generic.List[object]]::new()

function Invoke-JsonRequest([string]$Method, [string]$Url, [string]$Bearer, $Payload)
{
  $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($Method), $Url)
  if ($Bearer) { $request.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Bearer) }
  if ($null -ne $Payload)
  {
    $request.Content = [System.Net.Http.StringContent]::new(($Payload | ConvertTo-Json -Depth 20 -Compress), [System.Text.Encoding]::UTF8, 'application/json')
  }
  try
  {
    $response = $http.SendAsync($request).GetAwaiter().GetResult()
    try
    {
      if (!$response.IsSuccessStatusCode) { throw "Request to $(([uri]$Url).Host) returned HTTP $([int]$response.StatusCode)." }
      return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    }
    finally { $response.Dispose() }
  }
  finally { $request.Dispose() }
}

function Test-Inference([string]$Name, [string]$Model, $Content)
{
  $timer = [System.Diagnostics.Stopwatch]::StartNew()
  $payload = @{
    model=$Model
    messages=@(@{role='user';content=$Content})
    max_tokens=32
    enable_thinking=$false
    stream=$true
  }
  if ($Model -like '*omni*') { $payload.modalities=@('text') }
  $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, ($configuration.lookup.endpoint.TrimEnd('/') + '/chat/completions'))
  $request.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $credentials.token)
  $request.Content = [System.Net.Http.StringContent]::new(($payload | ConvertTo-Json -Depth 20 -Compress), [System.Text.Encoding]::UTF8, 'application/json')
  try
  {
    $response = $http.SendAsync($request).GetAwaiter().GetResult()
    try
    {
      if (!$response.IsSuccessStatusCode) { throw "$Name returned HTTP $([int]$response.StatusCode)." }
      $answer = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
      $passed = $answer.Contains('data:') -and $answer.Contains('"choices"') -and $answer.Contains('"delta"')
      $results.Add([pscustomobject]@{ Check=$Name; Model=$Model; Passed=$passed; Milliseconds=$timer.ElapsedMilliseconds })
      if (!$passed) { throw "$Name returned no streamed choices." }
    }
    finally { $response.Dispose() }
  }
  finally { $request.Dispose() }
}

try
{
  $deviceToken = 'tt-device-' + [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_')
  $activation = Invoke-JsonRequest 'POST' "$Endpoint/v1/activate" '' @{
    invite_code=$InviteCode; device_id=$DeviceId; device_name='transtools automated verification'; device_token=$deviceToken
  }
  $configuration = $activation.configuration
  $credentials = Invoke-JsonRequest 'GET' "$Endpoint/v1/credentials" $deviceToken $null
  if ($credentials.token -notlike 'st-*') { throw 'The service did not issue a temporary Qwen token.' }
  $results.Add([pscustomobject]@{ Check='Activation and temporary credentials'; Passed=$true })

  Test-Inference 'Primary text inference' $configuration.lookup.model 'Reply only OK.'

  Add-Type -AssemblyName System.Drawing
  $bitmap = [System.Drawing.Bitmap]::new(256,96)
  $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
  $font = [System.Drawing.Font]::new('Arial',24)
  $imageStream = [System.IO.MemoryStream]::new()
  try
  {
    $graphics.Clear([System.Drawing.Color]::White)
    $graphics.DrawString('Test 123', $font, [System.Drawing.Brushes]::Black, [single]15, [single]25)
    $bitmap.Save($imageStream, [System.Drawing.Imaging.ImageFormat]::Png)
    $imageUrl = 'data:image/png;base64,' + [Convert]::ToBase64String($imageStream.ToArray())
  }
  finally { $imageStream.Dispose(); $font.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
  $visionModel = if ($configuration.lookup.quick_model) { $configuration.lookup.quick_model } else { $configuration.lookup.model }
  Test-Inference 'Screenshot inference' $visionModel @(@{type='text';text='Read the text in this test image.'}, @{type='image_url';image_url=@{url=$imageUrl}})

  $audioStream = [System.IO.MemoryStream]::new()
  $writer = [System.IO.BinaryWriter]::new($audioStream)
  try
  {
    $writer.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF'))
    $writer.Write([int]32036)
    $writer.Write([System.Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
    $writer.Write([int]16); $writer.Write([short]1); $writer.Write([short]1)
    $writer.Write([int]16000); $writer.Write([int]32000); $writer.Write([short]2); $writer.Write([short]16)
    $writer.Write([System.Text.Encoding]::ASCII.GetBytes('data')); $writer.Write([int]32000)
    $writer.Write([byte[]]::new(32000))
    $audioUrl = 'data:audio/wav;base64,' + [Convert]::ToBase64String($audioStream.ToArray())
  }
  finally { $writer.Dispose(); $audioStream.Dispose() }
  Test-Inference 'Voice and screenshot inference' $configuration.lookup.speech_model @(
    @{type='text';text='This is a capability test with silent audio. Reply only OK.'},
    @{type='image_url';image_url=@{url=$imageUrl}},
    @{type='input_audio';input_audio=@{data=$audioUrl;format='wav'}}
  )

  $translation = $configuration.translation
  $salt = [guid]::NewGuid().ToString('N')
  $timestamp = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds().ToString()
  $text = 'Hello'
  $rawSign = $translation.app_id + $text + $salt + $timestamp + $translation.app_secret
  $sign = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($rawSign))).ToLowerInvariant()
  $form = [System.Collections.Generic.Dictionary[string,string]]::new()
  foreach ($entry in @{q=$text;from='en';to='zh-CHS';appKey=$translation.app_id;salt=$salt;sign=$sign;signType='v3';curtime=$timestamp;strict='true';domain=$translation.domain}.GetEnumerator()) { $form.Add($entry.Key,$entry.Value) }
  $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, $translation.endpoint)
  $request.Content = [System.Net.Http.FormUrlEncodedContent]::new($form)
  try
  {
    $response = $http.SendAsync($request).GetAwaiter().GetResult()
    try
    {
      if (!$response.IsSuccessStatusCode) { throw "Youdao returned HTTP $([int]$response.StatusCode)." }
      $answer = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
      if ($answer.errorCode -ne '0' -or !$answer.translation) { throw "Youdao verification failed with code $($answer.errorCode)." }
      $results.Add([pscustomobject]@{ Check='Direct Youdao translation'; Passed=$true })
    }
    finally { $response.Dispose() }
  }
  finally { $request.Dispose() }

  [pscustomobject]@{ DeviceId=$DeviceId; Endpoint=$Endpoint; Results=$results.ToArray() }
}
finally
{
  $http.Dispose()
  $deviceToken=$null; $credentials=$null; $configuration=$null; $translation=$null; $rawSign=$null
}
