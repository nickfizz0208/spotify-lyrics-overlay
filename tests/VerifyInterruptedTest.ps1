# Only run on a fresh disposable runner. Never seed an existing profile.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_EVENT_NAME -ne 'pull_request') { throw 'Requires a hosted PR runner.' }

$dist = (Resolve-Path "$PSScriptRoot\..\dist").Path
$fixture = Join-Path $dist 'HealthyVersion.exe'
$prod = [Reflection.Assembly]::LoadFile("$dist\SpotifyLyricsOverlay.exe")
$test = [Reflection.Assembly]::LoadFile($fixture)
function Read-Constant($assembly, $type, $field) {
    $assembly.GetType($type, $true).GetField($field, 'Static,NonPublic').GetRawConstantValue()
}
$id = Read-Constant $test TestIdentity Id
if ($id -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid test identity.' }
$root = 'Software\SpotifyLyricsOverlay'
$run = 'Software\Microsoft\Windows\CurrentVersion\Run'
$value = 'SpotifyLyricsOverlay'
$tests = "$root.Tests"
$key = "$tests\$id"
$mutex = "Local\SpotifyLyricsOverlay.Tests.Instance.$id"
$expected = @{
    SettingsKey = @($root, $key)
    RunKey = @($run, "$key\Run")
    RunValue = @($value, $value)
    InstanceMutex = @('Local\SpotifyLyricsOverlay.Instance', $mutex)
    UpdateMutex = @('Local\SpotifyLyricsOverlay.Update', "Local\SpotifyLyricsOverlay.Tests.Update.$id")
}
foreach ($field in $expected.Keys) {
    if ((Read-Constant $prod UpdateWorker $field) -cne $expected[$field][0] -or
        (Read-Constant $test UpdateWorker $field) -cne $expected[$field][1]) { throw "Wrong identity for $field." }
}
if ($prod.GetType('TestIdentity') -or $prod.GetType('UpdateProcessFixture') -or
    $prod.GetType('OverlayUpdateTests')) { throw 'Test type in production.' }
Write-Host 'PASS production constants and types, isolated fixture identity'

$hk = [Microsoft.Win32.Registry]::CurrentUser
$data = Join-Path $env:LOCALAPPDATA $value
function Read-Names($path) {
    $k = $hk.OpenSubKey($path)
    if ($null -eq $k) { return '' }
    try { return (($k.GetSubKeyNames() | Sort-Object) -join '|') } finally { $k.Dispose() }
}
if ((Test-Path "HKCU:\$root") -or (Test-Path $data) -or (Read-Names $tests) -or
    $null -ne [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$run",$value,$null)) {
    throw 'Expected a clean runner. Refusing to touch existing data.'
}

# Only synthetic, non-executable sentinels on this single-job VM. No restoration of user values.
$runPath = "HKEY_CURRENT_USER\$run"
[Microsoft.Win32.Registry]::SetValue($runPath, $value, "missing-$([guid]::NewGuid()).exe")
[Microsoft.Win32.Registry]::SetValue("HKEY_CURRENT_USER\$root", 'Probe', [guid]::NewGuid().ToString())
[void][IO.Directory]::CreateDirectory($data)
[IO.File]::WriteAllBytes("$data\Offsets.txt", [guid]::NewGuid().ToByteArray())

function Get-Fingerprint {
    $state = @()
    foreach ($path in @($run,$root)) {
        $k = $hk.OpenSubKey($path)
        if (!$k) { throw 'Registry sentinel missing.' }
        try {
            $names = if ($path -eq $run) { $value } else { $k.GetValueNames() | Sort-Object }
            $state += $path
            foreach ($name in $names) {
                $state += @($name,$k.GetValueKind($name).ToString(),$k.GetValue($name))
            }
            if ($path -eq $root) { $state += Read-Names $root }
        } finally { $k.Dispose() }
    }
    foreach ($item in Get-ChildItem -LiteralPath $data -Force -Recurse | Sort-Object FullName) {
        $state += $item.FullName
        if (!$item.PSIsContainer) { $state += (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash }
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $state -Compress)))) }
    finally { $sha.Dispose() }
}

$before = Get-Fingerprint
$child = Start-Process -FilePath $fixture -ArgumentList '--hold-startup',$id -WindowStyle Hidden -PassThru
try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($child.HasExited -or $timer.ElapsedMilliseconds -gt 12000) { throw 'Fixture never became ready.' }
        Start-Sleep -Milliseconds 50
        $written = [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$key\Run",$value,$null)
    } until ($null -ne $written)
    if ($written -ne ('"' + $fixture + '" --startup') -or $child.MainModule.FileName -ne $fixture -or
        (Get-Fingerprint) -cne $before) { throw 'Unexpected state before interruption.' }
    $gate = [Threading.Mutex]::OpenExisting($mutex)
    try {
        if ($gate.WaitOne(0)) { throw 'Expected the fixture to own the test mutex.' }
        # Keep the original process handle. Never search by name or reopen a PID.
        $child.Kill()
        if (!$child.WaitForExit(5000)) { throw 'Fixture did not stop.' }
        try { [void]$gate.WaitOne(2000); throw 'Expected abandonment.' }
        catch [Threading.AbandonedMutexException] { $gate.ReleaseMutex() }
        Write-Host "PASS interrupted only isolated fixture PID $($child.Id), verified mutex abandonment"
    } finally { $gate.Dispose() }
    if ((Get-Fingerprint) -cne $before -or (Read-Names $tests) -cne $id -or
        (Read-Names $key) -cne 'Run' -or
        [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$key\Run",$value,$null) -cne $written) {
        throw 'Unexpected state after interruption.'
    }
    Write-Host 'PASS production Run, settings and data present with identical SHA-256 fingerprint before, during and after'
} finally {
    if ($child.HasExited) { $hk.DeleteSubKeyTree($key, $false) }
    $child.Dispose()
}
if ((Test-Path "HKCU:\$key") -or (Get-Fingerprint) -cne $before) { throw 'Cleanup mismatch.' }
Write-Host 'PASS only the test GUID subtree was removed'
