[CmdletBinding()]
param(
    [switch]$Preview,
    [switch]$BlurLab,
    [switch]$Test,
    [switch]$WindowsIntegration,
    [switch]$Package,
    [switch]$PublishedSmoke,
    [string]$AuthenticodeCertificateThumbprint
)

$ErrorActionPreference = 'Stop'
if ($WindowsIntegration -and !$Test) { throw '-WindowsIntegration requires -Test.' }
if ($WindowsIntegration -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
    throw 'Use a disposable GitHub-hosted Windows runner for desktop integration.'
}
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$facadeRoot = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime'
$facade = Get-ChildItem -LiteralPath $facadeRoot -Filter System.Runtime.dll -Recurse |
    Where-Object DirectoryName -like '*v4.0_4.0.0.0__*' | Select-Object -First 1
$eventRoot = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime.InteropServices.WindowsRuntime'
$eventFacade = Get-ChildItem -LiteralPath $eventRoot -Filter System.Runtime.InteropServices.WindowsRuntime.dll -Recurse |
    Where-Object DirectoryName -like '*v4.0_4.0.0.0__*' | Select-Object -First 1
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$references = @(
    "/r:$framework\WPF\UIAutomationClient.dll"
    "/r:$framework\WPF\UIAutomationTypes.dll"
    "/r:$framework\WPF\WindowsBase.dll"
    "/r:$($facade.FullName)"
    "/r:$($eventFacade.FullName)"
    "/r:$framework\System.Runtime.WindowsRuntime.dll"
    '/r:System.Web.Extensions.dll'
    '/r:System.Security.dll'
    '/r:System.Web.dll'
    '/r:System.IO.Compression.dll'
)
$references += 'Foundation','Graphics','Media','Storage','UI','System','Globalization' | ForEach-Object { "/r:$metadata\Windows.$_.winmd" }
if (!(Test-Path -LiteralPath $compiler) -or !$facade -or !$eventFacade) {
    throw 'Windows .NET Framework compiler and reference assemblies are required.'
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $version = (Get-Content -Raw -LiteralPath VERSION).Trim()
    if ($version -cnotmatch '\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z' -or
        ($version.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
        throw 'VERSION must contain a stable SemVer with three numbers in the range 0 to 65534.'
    }

    New-Item -Path 'dist' -ItemType Directory -Force | Out-Null
    $assemblyInfo = 'dist\AssemblyInfo.cs'
    @"
using System.Reflection;
[assembly: AssemblyTitle("Spotify Lyrics Overlay")]
[assembly: AssemblyProduct("Spotify Lyrics Overlay")]
[assembly: AssemblyVersion("$version.0")]
[assembly: AssemblyFileVersion("$version.0")]
[assembly: AssemblyInformationalVersion("$version")]
"@ | Set-Content -LiteralPath $assemblyInfo -Encoding UTF8

    $core = @('src\WindowsHttp.cs', 'src\ReleaseUpdates.cs', 'src\UpdateWorker.cs', $assemblyInfo)
    $sources = $core + @(
        'src\SpotifyLyricsOverlay.cs'
        'src\LyricsFrame.cs'
        'src\CaptionStyle.cs'
        'src\LyricQuality.cs'
        'src\PlaybackTools.cs'
        'src\SongTools.cs'
        'src\QueuePreload.cs'
        'src\SpotifyQueueApi.cs'
        'src\PlayingCard.cs'
        'src\CardSpectrum.cs'
        'src\OverlayOptions.cs'
        'src\GameLoad.cs'
        'src\InkDialog.cs'
        'src\SyncedLyrics.cs'
        'src\MediaSessions.cs'
        'src\LineWrap.cs'
        'src\LyricCredits.cs'
        'src\LyricStore.cs'
        'src\WordTiming.cs'
        'src\KaraokeMask.cs'
        'src\LyricSources.cs'
        'src\LyricTranslation.cs'
        'src\Romanization.cs'
        'src\JapaneseAnalyzer.cs'
        'src\SpotifyTimeline.cs'
        'src\PlacementGuide.cs'
        'src\PlacementArtwork.cs'
        'src\UpdateUi.cs'
        'src\TrayMenu.cs'
        'src\HelpUi.cs'
        'src\Shortcuts.cs'
        'src\SearchUi.cs'
        'src\SettingsUi.cs'
        'src\SettingsGlass.cs'
        'src\BlurEffect.cs'
        'src\SettingsBlur.cs'
    )
    $icon = @(
        '/win32icon:src\SpotifyLyricsOverlay.ico'
        '/resource:src\SpotifyLyricsOverlay.ico,SpotifyLyricsOverlay.ico'
        '/resource:src\JapaneseReadings.txt,JapaneseReadings.txt'
        '/resource:src\Ipadic.gz,Ipadic.gz'
        '/resource:src\Ipadic.NOTICE.txt,Ipadic.NOTICE.txt'
        '/resource:src\JapaneseReadings.NOTICE.txt,JapaneseReadings.NOTICE.txt'
        '/resource:src\Melos.NOTICE.txt,Melos.NOTICE.txt'
    )
    $options = @('/nologo', '/unsafe', '/platform:x64', '/optimize+', '/warnaserror+', '/codepage:65001')
    $exe = 'dist\SpotifyLyricsOverlay.exe'
    & $compiler $options /target:winexe "/out:$exe" $references $icon $sources
    if ($LASTEXITCODE) { throw "C# compilation failed with exit code $LASTEXITCODE." }

    if ($BlurLab -or ($Test -and $env:GITHUB_EVENT_NAME -eq 'pull_request')) {
        $lab = 'dist\BlurLab.exe'
        & $compiler $options /target:exe "/out:$lab" $references $sources $icon /main:BlurLab 'prototype\BlurLab.cs'
        if ($LASTEXITCODE) { throw 'Blur lab compilation failed' }
        if ($WindowsIntegration) {
            & $lab --measure
            if ($LASTEXITCODE) { throw 'Blur lab execution failed' }
        }
    }

    if ($AuthenticodeCertificateThumbprint) {
        $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$AuthenticodeCertificateThumbprint"
        $signing = @{ FilePath = $exe; Certificate = $certificate; HashAlgorithm = 'SHA256'; TimestampServer = 'http://timestamp.digicert.com' }
        $signature = Set-AuthenticodeSignature @signing
        if ($signature.Status -ne 'Valid') { throw "Authenticode signing failed: $($signature.Status)." }
    }

    $testRefs = @('/r:System.Drawing.dll', '/r:System.Windows.Forms.dll')
    $testSources = @('tests\OverlayUpdateTests.cs', 'tests\LyricOptionTests.cs', 'tests\PlacementTests.cs', 'tests\KaraokeTests.cs', 'tests\WrapAndPlayerTests.cs')
    if ($Test) {
        $testExe = 'dist\OverlayUpdateTests.exe'
        $testOptions = @()
        if (!$WindowsIntegration) {
            # Compile one identity into the runner and every child, never the distributable.
            $identity = 'dist\TestIdentity.cs'
            'internal static class TestIdentity { internal const string Id = "' + [Guid]::NewGuid().ToString('N') + '"; }' |
                Set-Content -LiteralPath $identity -Encoding ASCII
            $testOptions = @('/define:ISOLATED_TESTS', $identity)
        }
        & $compiler $options /target:exe "/out:$testExe" $references $testRefs $sources $icon /main:OverlayUpdateTests $testSources $testOptions
        if ($LASTEXITCODE) { throw "Test compilation failed with exit code $LASTEXITCODE." }
        $oldVersionInfo = 'dist\PreviousVersion.cs'
        (Get-Content -Raw -LiteralPath $assemblyInfo).Replace('"' + $version, '"0.0.0') |
            Set-Content -LiteralPath $oldVersionInfo -Encoding UTF8
        $fixture = @('src\WindowsHttp.cs', 'src\ReleaseUpdates.cs', 'src\UpdateWorker.cs', 'tests\UpdateProcessFixture.cs')
        & $compiler $options /target:exe /out:dist\PreviousVersion.exe $references $fixture $oldVersionInfo $testOptions
        if ($LASTEXITCODE) { throw "Previous version fixture compilation failed: $LASTEXITCODE." }
        & $compiler $options /target:exe /out:dist\UnhealthyVersion.exe $references $fixture $assemblyInfo $testOptions
        if ($LASTEXITCODE) { throw "Unhealthy version fixture compilation failed: $LASTEXITCODE." }
        $candidate = $exe
        if (!$WindowsIntegration) {
            $candidate = 'dist\HealthyVersion.exe'
            & $compiler $options /define:HEALTHY_FIXTURE /target:exe "/out:$candidate" $references $fixture $assemblyInfo $testOptions
            if ($LASTEXITCODE) { throw 'Healthy fixture compilation failed.' }
        }
        $testArgs = $candidate,'dist\PreviousVersion.exe','dist\UnhealthyVersion.exe' | ForEach-Object {
            '"' + (Resolve-Path -LiteralPath $_).Path + '"'
        }
        $testLog = 'dist\update-tests.log'
        $testErrors = 'dist\update-errors.log'
        $testProcess = Start-Process -FilePath (Resolve-Path -LiteralPath $testExe).Path -ArgumentList $testArgs -PassThru -NoNewWindow -RedirectStandardOutput $testLog -RedirectStandardError $testErrors
        $finished = $testProcess.WaitForExit(150000)
        if (!$finished) { $testProcess.Kill() }
        Get-Content -Encoding UTF8 -LiteralPath $testLog,$testErrors
        if (!$finished) { throw 'Updater tests timed out.' }
        if (!(Select-String -Quiet -Path $testLog -Pattern '^Assertions: [1-9][0-9]*$')) { throw 'Tests did not reach the assertion summary.' }
        if ($testProcess.ExitCode) { throw "Updater tests failed with exit code $($testProcess.ExitCode)." }
    }

    if ($PublishedSmoke) {
        $smokeInfo = 'dist\SmokeBaseline.cs'
        (Get-Content -Raw -LiteralPath $assemblyInfo).Replace('"' + $version, '"0.0.0') |
            Set-Content -LiteralPath $smokeInfo -Encoding UTF8
        $smokeSources = $sources | Where-Object { $_ -ne $assemblyInfo }
        & $compiler $options /target:exe /out:dist\PublishedUpdateSmoke.exe $references $testRefs $smokeSources $smokeInfo /main:PublishedUpdateSmoke 'tests\PublishedUpdateSmoke.cs'
        if ($LASTEXITCODE) { throw "Smoke test compilation failed: $LASTEXITCODE." }
        if (-not $Test) {
            $acceptance = @()
            if ($env:RUNNER_ENVIRONMENT -eq 'github-hosted' -and $env:GITHUB_EVENT_NAME -eq 'pull_request') {
                $acceptance = @('/define:HOSTED_ACCEPTANCE','tests\Acceptance.cs')
            }
            & $compiler $options /target:exe /out:dist\OverlayUpdateTests.exe $references $testRefs $sources $icon /main:OverlayUpdateTests $testSources $acceptance
            if ($LASTEXITCODE) { throw "Update test compilation failed: $LASTEXITCODE." }
        }
    }

    if ($Preview -or $env:GITHUB_EVENT_NAME -eq 'pull_request') {
        $previewInfo = 'dist\PreviewInfo.cs'
        $previewExe = 'dist\preview\SpotifyLyricsOverlay.exe'
        New-Item -ItemType Directory -Force -Path 'dist\preview' | Out-Null
        (Get-Content -Raw -LiteralPath $assemblyInfo).Replace('AssemblyInformationalVersion("' + $version + '")',
            'AssemblyInformationalVersion("' + $version + '-preview")') |
            Set-Content -LiteralPath $previewInfo -Encoding UTF8
        $previewSources = $sources | Where-Object { $_ -ne $assemblyInfo }
        & $compiler $options /target:winexe "/out:$previewExe" $references $icon $previewSources $previewInfo
        if ($LASTEXITCODE) { throw "Preview compilation failed: $LASTEXITCODE." }
        if ((Get-Item $previewExe).VersionInfo.ProductVersion -cne "$version-preview") { throw 'Missing preview identity.' }
        if ($WindowsIntegration) {
            & $compiler $options /target:exe /out:dist\PreviewFixture.exe $references $fixture $previewInfo
            if ($LASTEXITCODE) { throw 'Preview fixture compilation failed.' }
            & $testExe --check-preview $previewExe $exe dist\PreviewFixture.exe
            if ($LASTEXITCODE) { throw 'Preview upgrade validation failed.' }
        }
    }

    if ($Package) {
        # Verify the actual distribution executable without running or locking it.
        $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path $exe).Path))
        $notice = $assembly.GetManifestResourceStream('Melos.NOTICE.txt')
        if (!$notice) { throw 'Missing Melos MIT notice.' }
        try {
            $expected = (Get-FileHash -LiteralPath 'src\Melos.NOTICE.txt' -Algorithm SHA256).Hash
            if ((Get-FileHash -InputStream $notice -Algorithm SHA256).Hash -cne $expected) {
                throw 'Embedded Melos MIT notice differs from source.'
            }
            Write-Host "Melos MIT notice verified: $expected"
        } finally { $notice.Dispose() }
        $zip = 'dist\SpotifyLyricsOverlay-win-x64.zip'
        Compress-Archive -LiteralPath $exe -DestinationPath $zip -CompressionLevel Optimal -Force
        $checksum = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        "$checksum  SpotifyLyricsOverlay-win-x64.zip" |
            Set-Content -LiteralPath 'dist\SHA256SUMS.txt' -Encoding ASCII
        Get-Item -LiteralPath $zip,'dist\SHA256SUMS.txt'
    }
    Get-Item -LiteralPath $exe
} finally { Pop-Location }
