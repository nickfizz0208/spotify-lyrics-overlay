# Spotify 歌詞浮窗

**Windows 10／11｜Spotify 桌面版｜免安裝**

### [⬇️ 下載 Windows 歌詞浮窗 ZIP](https://raw.githubusercontent.com/nickfizz0208/spotify-lyrics-overlay/main/downloads/Spotify-Lyrics-Transparent-Overlay.zip)

## 下載後怎麼開？

1. 在「下載」資料夾找到 `Spotify-Lyrics-Transparent-Overlay.zip`，按右鍵選「**解壓縮全部**」。
2. 開啟解壓後的資料夾，雙擊 **`SpotifyLyricsOverlay.exe`**。
3. 用 **Spotify 桌面版**播歌。找到同步歌詞後，字幕會自動出現，Spotify 可以留在背景。暫停時字幕會收起。

> 程式啟動後會待在 Windows 右下角通知區。找不到綠色字幕圖示時，可以點 **˄** 展開。

**下載頁出錯？** 用[備用 ZIP](https://github.com/nickfizz0208/spotify-lyrics-overlay/archive/refs/heads/main.zip)。解開後進入 `downloads` 資料夾，再解開裡面的 `Spotify-Lyrics-Transparent-Overlay.zip`，雙擊 `SpotifyLyricsOverlay.exe`。

## 常用操作

- **移動或縮放**：在字幕上按滑鼠中鍵，拖曳預覽框後按「套用」。位置和大小會記住。
- **顯示或隱藏**：按 `Ctrl + Alt + L`。字級、陰影和同步狀態在通知區綠色圖示的右鍵選單。
- **遊戲裡看不到**：將遊戲切換成無邊框視窗或視窗模式。
- **某首歌沒有歌詞**：在通知區右鍵查看同步狀態。若手上有這首歌的時間戳 `.lrc` 檔，可選「為目前歌曲匯入 LRC」。

<details>
<summary>功能、歌詞來源與原始碼建置</summary>

透明背景、白字黑影。播放歌詞時最多顯示三行，換句會滑動。前奏顯示歌名和歌手，長名稱會自動換行。續播時會從當前進度顯示歌詞。

程式透過 Windows 讀取 Spotify 的播放進度，並將目前歌曲的名稱、歌手，以及可用的專輯名稱與時長送至 LRCLIB 查詢同步歌詞。同步歌詞的覆蓋範圍依曲目而異。

在 Windows PowerShell 進入專案資料夾後執行：

```powershell
.\Build.ps1
```

輸出為 `dist\SpotifyLyricsOverlay.exe`。編譯使用 Windows 的 .NET Framework C# 編譯器與 Windows Runtime 參考資料。

</details>
