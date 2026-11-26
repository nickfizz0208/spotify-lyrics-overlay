$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$facadeRoot = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime'
$facade = Get-ChildItem -LiteralPath $facadeRoot -Filter System.Runtime.dll -Recurse |
    Where-Object DirectoryName -like '*v4.0_4.0.0.0__*' | Select-Object -First 1
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$references = @(
    "/r:$($facade.FullName)"
    "/r:$framework\System.Runtime.WindowsRuntime.dll"
    '/r:System.Web.Extensions.dll'
)
$references += 'Foundation','Graphics','Media' | ForEach-Object { "/r:$metadata\Windows.$_.winmd" }
if (!(Test-Path -LiteralPath $compiler) -or !$facade) {
    throw 'Windows .NET Framework compiler and reference assemblies are required.'
}

Push-Location -LiteralPath $PSScriptRoot
try {
    New-Item -Path 'dist' -ItemType Directory -Force | Out-Null
    $sources = @(
        'src\SpotifyLyricsOverlay.cs'
        'src\LyricsFrame.cs'
        'src\SyncedLyrics.cs'
        'src\PlacementGuide.cs'
    )
    $icon = @(
        '/win32icon:src\SpotifyLyricsOverlay.ico'
        '/resource:src\SpotifyLyricsOverlay.ico,SpotifyLyricsOverlay.ico'
    )
    & $compiler /nologo /unsafe /optimize+ /warnaserror+ /target:winexe /out:dist\SpotifyLyricsOverlay.exe $references $icon $sources
    if ($LASTEXITCODE) { throw "C# compilation failed with exit code $LASTEXITCODE." }
    Get-Item -LiteralPath 'dist\SpotifyLyricsOverlay.exe'
} finally { Pop-Location }

