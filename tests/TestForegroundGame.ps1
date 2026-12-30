$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot)
try {
    . .\Build.ps1
    $fixture = New-Item -ItemType Directory -Path ("dist\" + [Guid]::NewGuid().ToString("N"))
    $exe = Join-Path $fixture.FullName 'NBA2K27.exe'
    & $compiler $options /target:exe "/out:$exe" $references $testRefs $sources /main:ForegroundGameTests tests\ForegroundGameTests.cs
    if ($LASTEXITCODE) { throw 'Game test compilation failed' }
    & $exe
    if ($LASTEXITCODE) { throw 'Game tests failed' }
} finally { Pop-Location }
