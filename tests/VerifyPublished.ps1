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
    & .\dist\OverlayUpdateTests.exe --check-current
    if ($LASTEXITCODE) { throw "The current-version UI check failed." }

    foreach ($previous in @('v1.0.0', 'v1.1.0', 'v1.1.1')) {
        if ([version]($previous.Substring(1)) -ge [version]$version) { continue }
        $old = Get-Package $previous
        $stage = Join-Path $temp "probe-$previous"
        New-Item -ItemType Directory -Path $stage | Out-Null
        & .\dist\PublishedUpdateSmoke.exe --probe-old $old $tag $stage
        if ($LASTEXITCODE -notin @(0, 2)) { throw "$previous probe failed unexpectedly." }
    }

    if (-not (Test-Path $settings)) { New-Item -Path $settings | Out-Null }
    $startupBackup = Get-ItemPropertyValue -Path $startup -Name SpotifyLyricsOverlay -ErrorAction SilentlyContinue
    $saved = @{ AutoUpdate = 1; TextSize = 2; ShadowStyle = 1; Position = '20,40,600,330' }
    foreach ($key in $saved.Keys) {
        $state[$key] = Get-ItemPropertyValue $settings -Name $key -ErrorAction SilentlyContinue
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
    $running | Stop-Process
    foreach ($process in $running) {
        if (-not $process.WaitForExit(10000)) { throw 'The isolated overlay did not close.' }
    }
    Start-Sleep -Seconds 2
    $loginCommand = Start-Process -FilePath $target -ArgumentList '--startup' -PassThru
    Start-Sleep -Seconds 2
    if ($loginCommand.HasExited) { throw 'The Windows startup command did not keep the overlay running.' }
    Write-Output 'PASS Windows startup registration survived and its command launched the updated overlay.'
} finally {
    Get-OverlayProcess | Stop-Process -ErrorAction SilentlyContinue
    foreach ($key in $state.Keys) {
        if ($null -eq $state[$key]) { Remove-ItemProperty $settings -Name $key -ErrorAction SilentlyContinue }
        else { Set-ItemProperty $settings -Name $key -Value $state[$key] }
    }
    if ($state.Count) {
        if ($null -eq $startupBackup) { Remove-ItemProperty $startup -Name SpotifyLyricsOverlay -ErrorAction SilentlyContinue }
        else { Set-ItemProperty $startup -Name SpotifyLyricsOverlay -Value $startupBackup }
    }
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
