$ErrorActionPreference = 'Stop'
$repo = 'nickfizz0208/spotify-lyrics-overlay'
$version = (Get-Content -Raw VERSION).Trim()
$tag = "v$version"
$temp = Join-Path $env:RUNNER_TEMP ("overlay-live-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null

function Get-Package([string]$release) {
    $folder = Join-Path $temp $release
    New-Item -ItemType Directory -Path $folder | Out-Null
    $name = 'SpotifyLyricsOverlay-win-x64.zip'
    $zip = Join-Path $folder $name
    $hashPath = Join-Path $folder 'SHA256SUMS.txt'
    $url = "https://github.com/$repo/releases/download/$release"
    Invoke-WebRequest "$url/$name" -OutFile $zip -TimeoutSec 20
    Invoke-WebRequest "$url/SHA256SUMS.txt" -OutFile $hashPath -TimeoutSec 20
    $want = (Get-Content -Raw $hashPath).Trim() -split '\s+', 2
    if ($want.Count -ne 2 -or $want[1] -cne $name -or $want[0] -ne (Get-FileHash $zip -Algorithm SHA256).Hash) {
        throw "SHA-256 check failed for $release."
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $folder
    Join-Path $folder 'SpotifyLyricsOverlay.exe'
}

function Get-OverlayProcess {
    Get-Process -Name SpotifyLyricsOverlay -ErrorAction SilentlyContinue | Where-Object { $_.Path -ieq $target }
}

$settings = 'HKCU:\Software\SpotifyLyricsOverlay'
$startup = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$state = @{}
$target = Join-Path $temp 'SpotifyLyricsOverlay.exe'
try {
    $deadline = (Get-Date).AddMinutes(2)
    do {
        $latest = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest" -TimeoutSec 15
        if ($latest.tag_name -eq $tag) { break }
        Start-Sleep -Seconds 4
    } while ((Get-Date) -lt $deadline)
    if ($latest.tag_name -ne $tag -or $latest.prerelease -or $latest.draft) {
        throw "Expected published $tag. GitHub reports $($latest.tag_name)."
    }

    $published = Get-Package $tag
    $expectedHash = (Get-FileHash $published -Algorithm SHA256).Hash
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo /platform:x64 /codepage:65001 /warnaserror+ /out:dist\PublishedGlass.exe /r:System.Drawing.dll /r:System.Windows.Forms.dll tests\PublishedGlass.cs
    if ($LASTEXITCODE) { throw 'Published glass test compilation failed.' }
    & .\dist\PublishedGlass.exe $published
    if ($LASTEXITCODE) { throw 'Published settings verification failed.' }
    & .\dist\OverlayUpdateTests.exe --check-current
    if ($LASTEXITCODE) { throw "The current-version UI check failed." }

    foreach ($previous in @('v1.0.0', 'v1.1.0', 'v1.1.1', 'v1.1.2', 'v1.1.3', 'v1.1.4', 'v1.1.5', 'v1.1.6', 'v1.1.7', 'v1.1.8', 'v1.1.9', 'v1.1.10', 'v1.2.0', 'v1.9.3', 'v1.10.0')) {
        if ([version]($previous.Substring(1)) -ge [version]$version) { continue }
        $old = Get-Package $previous
        $stage = Join-Path $temp "probe-$previous"
        New-Item -ItemType Directory -Path $stage | Out-Null
        & .\dist\PublishedUpdateSmoke.exe --probe-old $old $tag $stage
        if ($previous -in @('v1.1.8', 'v1.1.9', 'v1.1.10', 'v1.2.0', 'v1.9.3', 'v1.10.0') -and $LASTEXITCODE -ne 0) { throw "The $previous client could not validate $tag." }
        if ($LASTEXITCODE -notin @(0, 2)) { throw "$previous probe failed unexpectedly." }
    }

    if (-not (Test-Path $settings)) { New-Item -Path $settings | Out-Null }
    $startupBackup = (Get-Item -LiteralPath $startup).GetValue('SpotifyLyricsOverlay')
    $saved = @{ AutoUpdate = 1; TextSize = 2; ShadowStyle = 1; Position = '20,40,600,330' }
    foreach ($key in $saved.Keys) {
        $state[$key] = (Get-Item -LiteralPath $settings).GetValue($key)
        Set-ItemProperty $settings -Name $key -Value $saved[$key]
    }

    Copy-Item -LiteralPath .\dist\PublishedUpdateSmoke.exe -Destination $target
    $report = Join-Path $temp 'smoke.txt'
    $client = Start-Process -FilePath $target -ArgumentList @($tag, ('"' + $report + '"')) -PassThru
    if (-not $client.WaitForExit(110000)) { $client.Kill(); throw "The old client never handed off." }
    if (Test-Path $report) { Get-Content -LiteralPath $report }
    if ($client.ExitCode) { throw "The one-click update did not start the worker." }
    $deadline = (Get-Date).AddSeconds(40)
    do {
        $running = Get-OverlayProcess
        if ($running -and (Get-FileHash $target -Algorithm SHA256).Hash -eq $expectedHash) { break }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    if (-not $running -or (Get-FileHash $target -Algorithm SHA256).Hash -ne $expectedHash) {
        throw "The candidate did not replace the old EXE and restart."
    }
    Write-Output "PASS clicked one-click update, downloaded the GitHub asset, replaced the installed EXE and restarted $tag."
    foreach ($key in $saved.Keys) {
        if ((Get-ItemPropertyValue $settings -Name $key) -ne $saved[$key]) { throw "Setting $key changed." }
    }
    Write-Output 'PASS saved window position, text size, shadow style and automatic update setting survived.'

    $command = Get-ItemPropertyValue $startup -Name SpotifyLyricsOverlay
    if ($command -cne ('"' + $target + '" --startup')) { throw 'Windows startup path changed.' }
    $updateGate = [Threading.Mutex]::new($false, 'Local\SpotifyLyricsOverlay.Update')
    try {
        if (-not $updateGate.WaitOne(15000)) { throw 'The update worker did not complete.' }
        $updateGate.ReleaseMutex()
    } finally { $updateGate.Dispose() }
    Write-Output 'PASS Windows startup registration still references the same EXE with --startup.'
    # The updater marks the candidate while it is checked; the verified new version
    # removes the mark before reporting healthy so Windows stops warning on each launch.
    $zone = Get-Content -LiteralPath $target -Stream Zone.Identifier -Raw -ErrorAction SilentlyContinue
    if ($zone -match '(?m)^ZoneId=3\s*$') { throw 'The verified update left the Windows download marker on the EXE.' }
    Write-Output 'PASS the verified update cleared the Windows download marker, so no security prompt on later launches.'

    $running | Stop-Process
    foreach ($process in $running) {
        if (-not $process.WaitForExit(10000)) { throw 'The isolated overlay did not close.' }
    }
    if ($command -notmatch '^"([^"]+)" (--startup)$') { throw 'Could not parse the registered startup command.' }
    $launch = [Diagnostics.ProcessStartInfo]::new($Matches[1], $Matches[2])
    # Validate the registered command with an isolated process. A hosted
    # runner has no user to respond to interactive shell security prompts.
    $launch.UseShellExecute = $false
    $launch.WorkingDirectory = $temp
    $loginCommand = [Diagnostics.Process]::Start($launch)
    Start-Sleep -Seconds 3
    if ($loginCommand.HasExited) {
        throw "The Windows startup command exited with $($loginCommand.ExitCode)."
    }
    if (-not (Get-OverlayProcess)) { throw 'The updated overlay was not found running.' }
    Write-Output 'PASS the registered startup command launched the updated overlay.'
} catch {
    Write-Output "Update verification error: $_"
    throw
} finally {
    Get-OverlayProcess | Stop-Process -ErrorAction SilentlyContinue
    if ($state.Count) {
        $prefs = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\SpotifyLyricsOverlay', $true)
        $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
        try {
            foreach ($key in $state.Keys) {
                if ($null -eq $state[$key]) { $prefs.DeleteValue($key, $false) }
                else { $prefs.SetValue($key, $state[$key]) }
            }
            if ($null -eq $startupBackup) { $run.DeleteValue('SpotifyLyricsOverlay', $false) }
            else { $run.SetValue('SpotifyLyricsOverlay', $startupBackup) }
        } finally {
            $prefs.Dispose()
            $run.Dispose()
        }
    }
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
