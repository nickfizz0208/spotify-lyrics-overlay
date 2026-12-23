# Spotify 歌詞浮窗

**Windows 10／11（x64）｜Spotify 桌面版｜免安裝**

### [⬇️ 下載最新 Windows 版](https://github.com/nickfizz0208/spotify-lyrics-overlay/releases/latest/download/SpotifyLyricsOverlay-win-x64.zip)

[查看 GitHub Releases 和校驗碼](https://github.com/nickfizz0208/spotify-lyrics-overlay/releases) · [原本的下載入口（舊版 ZIP）](https://raw.githubusercontent.com/nickfizz0208/spotify-lyrics-overlay/main/downloads/Spotify-Lyrics-Transparent-Overlay.zip)

## 第一次使用

1. 下載 Windows 版 ZIP，在檔案上按右鍵選「**解壓縮全部**」。解壓到自己可以寫入的固定資料夾，例如「文件」內的 `SpotifyLyricsOverlay`。
2. 從解壓後的資料夾雙擊 **`SpotifyLyricsOverlay.exe`**。程式會待在 Windows 右下角通知區，可點 **˄** 找到綠色圖示。
3. 用 **Spotify 桌面版**播放歌曲。找到同步歌詞後，字幕會自動出現，Spotify 可以留在背景。暫停時字幕會淡出。

舊版使用者可以關閉浮窗，從 Releases 下載最新版並解壓到原本的資料夾。換版後可在通知區右鍵選單的「結束」旁確認版本，之前的字幕位置、字級、陰影和匯入的 LRC 會沿用。

## 更新與開機啟動

在通知區的綠色圖示上按右鍵。上方兩行顯示歌名、歌詞同步狀態和歌手。遇到長歌名或狀態說明，將滑鼠停在上方即可查看完整內容。

- **檢查更新**可立即查詢 GitHub 正式版本。偵測到新版後，同一列會改為「立即更新」並標示版本號。點選可先看更新內容。「設定 → 關於」可查看目前版本及發布頁。
- **設定 → 自動檢查更新**預設開啟，在程式啟動時及其後每六小時檢查。全螢幕使用期間會延後通知，點擊通知才會開啟更新視窗。
- 在更新視窗按 **立即更新** 後，視窗會收起並送出 Windows 下載通知。點通知或右鍵選單的下載進度即可回看。關閉進度視窗時下載仍會繼續，驗證通過後浮窗會自動重新啟動，失敗時會顯示原因。**稍後提醒**會延後同版本的提醒，**略過此版本**會停用該版本的自動提醒。手動檢查仍可查看最新版本。
- **設定 → 開機自動啟動**預設關閉，開啟後每次登入 Windows 會在背景執行，只有一個浮窗執行個體。同一位置的程式更新會保留啟動路徑。若自行移動 EXE，從新位置開啟並重新勾選。

一鍵更新需要可寫入且支援 Windows 下載安全標記的本機 NTFS 資料夾。未設定程式碼簽章的公開版本會以 GitHub 來源和 SHA-256 驗證，Windows 仍可依安全設定顯示警告或封鎖啟動。若更新後的新程式無法啟動，更新程式會嘗試回復並重開舊版。若 Windows 持續鎖定檔案或更新時突然斷電，舊檔可能留在程式旁以 `.SpotifyLyricsOverlay-update-` 開頭的資料夾內，檔名為 `previous.exe`。

## 歌詞與快捷鍵

- **移動或縮放**可從「浮窗控制 → 移動／調整大小」開啟，或在字幕上按滑鼠中鍵，拖曳預覽框後按「套用」。
- **顯示或隱藏**可從「浮窗控制」選擇，或按 `Ctrl + Alt + L`。字級與陰影可在「設定」中調整。
- **遊戲顯示**建議使用無邊框視窗或視窗模式。
- **匯入 LRC**可從通知區選「浮窗控制 → 為目前歌曲匯入 LRC」，選取含時間戳的歌詞檔。

透明浮窗以白字黑影呈現歌詞，最多三行並滑動換句。前奏淡入歌名和歌手，長名稱會換行。間奏、暫停和歌曲結束時淡出，下一句開始時重新淡入。Windows 提供 Spotify 播放進度，程式以歌曲名稱、歌手、可用的專輯及時長向 LRCLIB 查詢同步歌詞，所以 Spotify 內建歌詞與浮窗可能收錄不同的歌曲。

遇到歌手名稱有不同寫法時，程式會以已知的別名查詢。例如「魚韻」會比對「サカナクション」和「Sakanaction」。其他歌手若一般查詢沒有結果，會用歌名和專輯補查。推測跨語言歌手名時，須有相同歌名和專輯、時長相差一秒以內，且只有一組符合的歌手資料。

字幕位置、字級、陰影與更新偏好存於 `HKCU\Software\SpotifyLyricsOverlay`，匯入的 LRC 位於 `%LOCALAPPDATA%\SpotifyLyricsOverlay\Lyrics`。登入啟動使用目前使用者的 Windows 啟動設定。

## 換歌後沒看到字幕

在右下角的綠色圖示上按右鍵，可以查看歌詞狀態，也可以點「**重新同步歌詞**」。這個指令會重新連接 Spotify、顯示浮窗並重畫字幕，保留已載入的歌詞、匯入檔和顯示設定。

- **等待新曲的播放進度**時，Windows 可能還在回報上一首歌的秒數。持續兩秒仍收到相同舊資料時，浮窗會從偵測到換歌的時間暫估進度。收到有效的播放進度後會自動校正。
- **間奏中**會顯示距離下一句的大約秒數。暫停及尾奏時，字幕會依原本的設定淡出。
- **找不到同步歌詞**時，一分鐘後會重試。可以提前點重新同步，或匯入該曲的 LRC。歌詞服務限制查詢時仍可使用本機 LRC。

## 建置與正式發布

在 Windows PowerShell 中執行下列指令。需要 Windows 的 .NET Framework 編譯器和 Windows Runtime 參考資料。

```powershell
.\Build.ps1 -Test -Package
```

一般測試以固定資料驗證歌手別名、曲長和字幕顯示。需要連線比對 LRCLIB 時，可在建置後另執行 `.\dist\OverlayUpdateTests.exe --check-catalog`，使用魚韻的五首歌曲檢查時間軸，並在第 9、15 秒驗證《忘れられないの》的浮窗顯示。

建置產生 `dist\SpotifyLyricsOverlay.exe`、`dist\SpotifyLyricsOverlay-win-x64.zip`、`dist\SHA256SUMS.txt`。EXE 的檔案與組件版本來自 `VERSION`。有可信的程式碼簽章憑證時，可用 `-AuthenticodeCertificateThumbprint` 在打包前簽署。已有簽章的版本只接受相同簽章憑證的自動更新。更換憑證時，使用者需先手動安裝可信的新版本。

發布新版本的步驟如下。

1. 將 `VERSION` 改成新的 `主版.次版.修補版`，例如 `1.0.1`。在 [更新日誌](CHANGELOG.md) 新增對應的 `## v1.0.1` 小節，提交到 `main`。
2. 到 [GitHub Actions](https://github.com/nickfizz0208/spotify-lyrics-overlay/actions)，選 **Windows 建置與發布 → Run workflow**，選 `main` 並填入 `1.0.1`。
3. Windows runner 會建置、測試及打包。發布工作會建立草稿、重新下載並核對附件，最後將它發布成正式版本。完成後，在 [Releases](https://github.com/nickfizz0208/spotify-lyrics-overlay/releases) 確認 ZIP、校驗碼及更新日誌。

也可以在 `main` 提交以 `Release v1.0.1` 為標題的版本提交。標題版本必須與 `VERSION` 一致。一般提交、PR 或手動執行但未填版本時，只會跑建置、測試與打包。若發布在驗證途中失敗，先在 GitHub 檢查同版本的草稿與附件。刪除失敗草稿後，可從同一提交重跑工作流程。
