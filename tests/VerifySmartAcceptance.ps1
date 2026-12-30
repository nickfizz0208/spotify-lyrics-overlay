# Disposable Windows runner only. Never load settings or open windows on a local desktop.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_EVENT_NAME -ne 'pull_request' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Requires a hosted PR runner.'
}
$path = 'Software\SpotifyLyricsOverlay'
$run = 'Software\Microsoft\Windows\CurrentVersion\Run'
$hk = [Microsoft.Win32.Registry]::CurrentUser
if ((Test-Path "HKCU:\$path") -or $null -ne [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$run",'SpotifyLyricsOverlay',$null)) {
    throw 'Requires an empty runner profile.'
}
function Get-SettingsSnapshot {
    $key = $hk.OpenSubKey($path)
    try {
        foreach ($name in ($key.GetValueNames() | Sort-Object)) {
            if ($name -in 'SmartLanguage','QualitySelection') { continue }
            $data = $key.GetValue($name)
            if ($data -is [byte[]]) { $data = [Convert]::ToBase64String($data) }
            "$name|$($key.GetValueKind($name))|$data"
        }
    } finally { $key.Dispose() }
}

# Let the actual v1.11.0 constructor load these values and its serializer write its full preference set.
$old = [Reflection.Assembly]::LoadFile((Resolve-Path .\baseline\dist\SpotifyLyricsOverlay.exe).Path)
if ($old.GetName().Version.ToString() -ne '1.11.0.0') { throw 'Wrong baseline.' }
$key = $hk.CreateSubKey($path)
try {
    $values = @{ Romanize=1; Translation=1; LyricProvider=2; CleanMode=2; LyricRows=5; TextSize=2;
        ShadowStyle=2; AdaptiveGame=0; Position='30,40,540,220'; SourceOrder='2413'; FutureOption='preserve' }
    foreach ($name in $values.Keys) { $key.SetValue($name,$values[$name]) }
} finally { $key.Dispose() }
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$view = $old.GetType('Overlay').GetConstructors($flags)[0].Invoke([object[]]@([IntPtr]::Zero,[string[]]@(),$null))
try { $view.GetType().GetMethod('SaveAppearance',$flags).Invoke($view,$null) }
finally { $view.Dispose() }
$baseline = @(Get-SettingsSnapshot)
if ($baseline.Count -lt 30) { throw 'Incomplete baseline.' }

foreach ($mode in 'settings','restart','comparison','default','smart') {
    Write-Host "ACCEPT running $mode"
    & .\dist\OverlayUpdateTests.exe "--accept-$mode"
    if ($LASTEXITCODE) { throw "Failed acceptance mode $mode" }
    if ($mode -in 'settings','restart') {
        $current = @(Get-SettingsSnapshot)
        # The settings pass explicitly enables this new switch before restart.
        $expected = $baseline + 'DimOnHover|DWord|1'
        if (Compare-Object $expected $current -CaseSensitive) { throw 'A v1.11.0 preference changed.' }
        if ($null -ne [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$run",'SpotifyLyricsOverlay',$null)) {
            throw 'Startup should remain disabled.'
        }
        Write-Host "PASS v1.11.0 preserved $($baseline.Count) values including types, startup remains off ($mode)"
    }
}
Write-Host 'ACCEPT running v1.11.0 baseline'
$tests = [Reflection.Assembly]::LoadFile((Resolve-Path .\baseline\dist\OverlayUpdateTests.exe).Path)
$lyrics = $tests.GetType('SyncedLyrics')
$static = [Reflection.BindingFlags]'Static,NonPublic'
$lyrics.GetField('StoreRoot',$static).SetValue($null,(Join-Path $env:RUNNER_TEMP 'baseline-store'))
$tests.GetType('OverlayUpdateTests').GetMethod('MeasureSwitchLatency',$static).Invoke($null,$null)
Write-Host 'PASS v1.11.0 switch benchmark'
