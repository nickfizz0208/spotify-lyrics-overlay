param([ValidateSet('Backup','Restore')] [string]$Action='Backup',
      [string]$Path = "$HOME\SpotifyLyricsOverlay.settings.json")
$ErrorActionPreference = 'Stop'
if (Get-Process SpotifyLyricsOverlay -ErrorAction SilentlyContinue) { throw 'Exit the overlay first.' }
$key = 'HKCU:\Software\SpotifyLyricsOverlay'
$names = 'LyricRows','KaraokeMode','LyricAlignment','Romanize','TextSize','ShadowStyle','TextColor','CaptionStroke','CaptionBackground','CaptionRounded','TextOpacity','BackgroundOpacity','LyricProvider','SourceOrder','Presentation','Position','CaptionBack','CaptionOutline','CustomText'
function Save-OverlaySettings([string]$file) {
    $values = Get-ItemProperty -LiteralPath $key
    $out = @{Format=1}
    foreach ($n in $names) { if ($null -ne $values.$n) { $out[$n]=$values.$n } }
    $out | ConvertTo-Json | Out-File -LiteralPath $file -Encoding utf8 -NoClobber
}
if ($Action -eq 'Backup') { Save-OverlaySettings $Path; return }
$data = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
if ($data.Format -ne 1) { throw 'Unknown format' }
$validated = @{}
foreach ($n in $names) {
    if ($null -eq $data.$n) { continue }
    if ($n -eq 'Presentation') {
        if ($data.$n.Count -gt 10) { throw 'Invalid presentation' }
        $validated[$n] = [byte[]]$data.$n
    } elseif ($n -in 'SourceOrder','Position','CaptionBack','CaptionOutline','CustomText') {
        if ([string]$data.$n -notmatch '^[a-zA-Z0-9#,. -]{1,128}$') { throw "Invalid $n" }
        $validated[$n] = [string]$data.$n
    } else { $validated[$n] = [int]$data.$n }
}
if (Test-Path $key) { Save-OverlaySettings "$Path.before-$(Get-Date -Format yyyyMMddHHmmss).json" }
else { New-Item -Path $key | Out-Null }
foreach ($n in $validated.Keys) { Set-ItemProperty -LiteralPath $key -Name $n -Value $validated[$n] }
