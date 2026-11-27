# Spotify 歌詞浮窗

[直接下載 Windows 版 ZIP](https://raw.githubusercontent.com/nickfizz0208/spotify-lyrics-overlay/main/downloads/Spotify-Lyrics-Transparent-Overlay.zip)

若直接下載失敗，可[下載完整專案 ZIP](https://codeload.github.com/nickfizz0208/spotify-lyrics-overlay/zip/refs/heads/main)。解壓縮後，到 `downloads` 資料夾開啟 `Spotify-Lyrics-Transparent-Overlay.zip`。

在 Spotify 聽歌時，把同步歌詞顯示在桌面或遊戲上方。適用於 Windows 10／11 的 Spotify 桌面應用程式。

## 開始使用

1. 下載 ZIP 並解壓縮，開啟 `SpotifyLyricsOverlay.exe`。
2. 在 Spotify 播歌。找到這首歌的時間戳歌詞後，浮窗會自動顯示，Spotify 可以留在背景。
3. 在歌詞上按滑鼠中鍵，拖曳預覽框移動或縮放。按「套用」會記住位置和大小。
4. 按 `Ctrl + Alt + L` 顯示或隱藏。字級、陰影和同步狀態都在通知區的右鍵選單。

## 顯示方式

- 透明背景、白字黑影。播放歌詞時最多顯示三行，換句時會滑動。
- 前奏顯示歌名和歌手，長歌名與多人合作名單會各自換行。
- 暫停播放時收起字幕，繼續播放時從當前進度顯示。
- 遊戲請使用無邊框視窗或視窗模式。
- 若找不到某首歌，可在播放時從通知區選「為目前歌曲匯入 LRC」，選擇含時間戳的 `.lrc`。同一首歌會記住匯入結果。

程式透過 Windows 讀取 Spotify 的播放進度，並將目前歌曲的名稱、歌手，以及可用的專輯名稱與時長送至 LRCLIB 查詢同步歌詞。同步歌詞的覆蓋範圍依曲目而異。

## 從原始碼建置

在 Windows PowerShell 進入專案資料夾，執行：

```powershell
.\Build.ps1
```

輸出為 `dist\SpotifyLyricsOverlay.exe`。編譯使用 Windows 的 .NET Framework C# 編譯器與 Windows Runtime 參考資料。

