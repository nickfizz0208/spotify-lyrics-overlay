param([switch]$LibraryOnly, [switch]$ProfilesOnly, [switch]$HoverOnly, [switch]$VisibilityOnly, [switch]$CoverOnly, [switch]$SpectrumOnly, [switch]$PaletteOnly)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot)
try {
    . .\Build.ps1
    $id = [Guid]::NewGuid().ToString("N")
    $fixture = New-Item -ItemType Directory -Path "dist\$id"
    $exe = Join-Path $fixture.FullName 'CardGameTests.exe'
    $identity = Join-Path $fixture.FullName 'TestIdentity.cs'
    'internal static class TestIdentity { internal const string Id = "' + $id + '"; }' | Set-Content $identity -Encoding ASCII
    & $compiler $options /define:ISOLATED_TESTS /target:exe "/out:$exe" $references $testRefs $sources $icon $identity /main:CardGameTests tests\CardGameTests.cs
    if ($LASTEXITCODE) { throw 'Card test compilation failed' }
    if ($LibraryOnly) { & $exe library }
    elseif ($ProfilesOnly) { & $exe profiles }
    elseif ($HoverOnly) { & $exe hover }
    elseif ($PaletteOnly) { & $exe palette }
    elseif ($SpectrumOnly) { & $exe spectrum }
    elseif ($CoverOnly) { & $exe cover }
    elseif ($VisibilityOnly) { & $exe visibility }
    else { & $exe }
    if ($LASTEXITCODE) { throw 'Card game test failed' }
} finally { Pop-Location }
