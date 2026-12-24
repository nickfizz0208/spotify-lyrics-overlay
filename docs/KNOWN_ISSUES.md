# 已知問題與限制

本頁以 [v1.3.0](https://github.com/nickfizz0208/spotify-lyrics-overlay/releases/tag/v1.3.0) 為基準。先看通知區的歌名、歌手、狀態及「結束」旁的版本，再依下表定位。操作說明見 [README](../README.md)，回歸步驟見 [TESTING.md](TESTING.md)。

## 目前狀態

目前沒有已確認且仍待修復的缺陷列在本頁。下列項目分為已知限制、預期行為及待確認情境。追蹤中的新回報請另查 [GitHub Issues](https://github.com/nickfizz0208/spotify-lyrics-overlay/issues)。

| 畫面或通知區狀態 | 先檢查什麼 | 建議處理 |
|---|---|---|
| 等待 Spotify 或 YouTube Music 播放 | 播放器是否有可讀的曲名和歌手。瀏覽器分頁需開啟「讀取瀏覽器播放」 | 確認播放來源，再選「重新同步歌詞」 |
| 暫時無法讀取播放器 | Windows 媒體工作階段是否可存取 | 等待重連。若只有測試工具報錯，依下方環境檢查分開判讀 |
| 等待新曲的播放進度／暫用估計進度 | 是否剛切歌、秒數是否仍像上一首 | 觀察位置是否自動校正，持續異常時記錄時間順序 |
| 找不到同步歌詞／限制查詢 | 手選來源、曲庫、限流及網路狀態 | 等待重試、手動切回自動或匯入本機 LRC |
| 間奏中／已到歌曲尾段 | 下一句時間、明確空白、曲長 | 對照播放位置。若仍在唱就消失，記錄前後時間戳 |
| 同步中但畫面看不見 | 浮窗是否隱藏、位置、顯示模式及繪製狀態 | 重新同步並顯示，再檢查位置與尺寸。遊戲可改用無邊框視窗測試 |
| 只有原文或部分缺譯 | 翻譯模式、歌詞來源、個別時間戳 | 見 L03。保留原文是可接受的降級行為 |

## 已知限制與預期行為

### L01　曲目和播放位置可能不同步

**條件與影響。** 切歌時，Windows 可能先送出新歌名，位置或長度仍屬於上一首。也可能先收到歸零後的時間。短暫等待期間不應顯示上一首字幕。

**處理。** 疑似舊資料持續約兩秒才開始暫估。此時曲長未知，收到有效進度後應自動校正。若有效資料已恢復但仍卡住，才進一步檢查校正及回寫流程。記錄相對時間、是否暫停、是否曾拖曳，以及是否快速切歌。

依據見 [SpotifyTimeline.cs](../src/SpotifyTimeline.cs) 與 [時間回歸案例](../tests/OverlayUpdateTests.cs)。

### L02　外部曲庫及錄音版本不一定相同

**條件與影響。** 浮窗取得的同步歌詞可能與 Spotify 內建歌詞不同。外部服務也可能受地區、內容收錄、介面異動或網路限制影響。手選服務查無資料時，不會改查別家。有效本機 LRC 會優先於手選結果。

**處理。** 先確認通知區實際來源、錄音版本及曲長。查無歌詞通常在一分鐘後重試，也可以重新同步。服務限流時等待冷卻，或選用符合該曲的本機檔。無法穩定重現的線上結果需與固定資料測試分列。

依據見 [來源選擇](../src/LyricSources.cs)、[快取與匯入](../src/SyncedLyrics.cs) 及 [PR #3](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/3)。

### L03　譯文可能缺行

**條件與影響。** 部分來源沒有同步中文，或譯文時間與原文差距過大。線上翻譯也可能逾時、合併多行或漏掉回應。程式會保留原文，避免後續字句全部錯位。

**處理。** 確認使用「僅現成譯文」或已同意的「含線上翻譯」。匯入的本機 LRC 不送交翻譯。若同一時間的譯文反覆出現在錯誤行，使用合成文字與相同時間結構重現，不要附上使用者檔案。

依據見 [LyricTranslation.cs](../src/LyricTranslation.cs) 及 [CheckLanguageBatches](../tests/LyricOptionTests.cs)。

### L04　逐句估算無法反映每個字的實際唱法

**條件與影響。** 沒有有效逐字資料時，高亮由句長估算，拖音、停頓及語速變化可能與亮度進度不同。無可用時長或原文截斷時，可能整句顯示白字。只有間隔而沒有空白標記的段落，也需要推估間奏。

**處理。** 用具有已知字詞時間的增強型 LRC 與純逐句版本分別確認。若有逐字時間，檢查資料是否符合文字、時間及順序條件。判斷偏移時至少記錄兩個時間點。靜態截圖無法判定唱到哪一字，也無法區分逐字資料與估算。

依據見 [WordTiming.cs](../src/WordTiming.cs)、[KaraokeMask.cs](../src/KaraokeMask.cs) 及 [PR #4](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/4)。

### L05　本機檔案大小、格式與曲目識別有限制

**條件與影響。** 匯入檔大於 512 KiB、沒有可用的時間戳文字、無法讀取，或選檔期間曲目已變更，都可能造成匯入失敗。匯入紀錄由曲目資料與曲長識別，名稱看似相同的錄音不一定共用。

**處理。** 先保留原始檔，在測試用副本確認編碼、檔案大小及時間標記。確認仍在同一首歌後再匯入。避免為排查而刪除整個歌詞資料夾。

依據見 [Import、ReadLrcFile、LocalPath 及 Parse](../src/SyncedLyrics.cs)。

### L06　更新通知、檔案替換及回復受 Windows 環境影響

**條件與影響。** 全螢幕期間自動通知會延後，Windows 也可能沒有顯示通知。關閉進度視窗後下載仍會繼續。一鍵更新需要可寫入且支援下載安全標記的本機 NTFS 目錄。檔案鎖定、簽章不符或突然中斷可能阻止更新及回復。

**處理。** 先查看通知區更新項目、執行版本與錯誤說明。確認下載或更新程序是否仍在進行。若程式旁有以 `.SpotifyLyricsOverlay-update-` 開頭的資料夾，應先保留可能存在的 `previous.exe`。不要直接刪除備份、關閉校驗或略過 Windows 安全機制。必要時依 [README 的手動更新方式](../README.md) 處理。移動 EXE 後，從新位置重新設定登入啟動。

依據見 [UpdateUi.cs](../src/UpdateUi.cs)、[ReleaseUpdates.cs](../src/ReleaseUpdates.cs) 及 [UpdateWorker.cs](../src/UpdateWorker.cs)。

### L07　YouTube Music 及瀏覽器播放的辨識有限

**條件與影響。** Windows 媒體工作階段只提供播放程式的識別碼，不提供網址。YouTube Music PWA 以工作階段識別碼中的 `_crx_cinhimbnkk` 辨識（Windows 11 的 Chrome 實測為 `Chrome._crx_cinhimbnkkghhklpknlkffjgod`，與瀏覽器分頁的 `Chrome` 分開回報），電腦版以識別碼中的 `youtube-music`、`th-ch.` 等字樣辨識。同一個瀏覽器的所有分頁只回報一個工作階段，無法分辨是 YouTube Music、一般 YouTube 影片或其他網站，後開始播放的分頁會取代前一個。「讀取瀏覽器播放」預設開啟，一般影片可能被誤當成歌曲，不需要時可在設定關閉。播放中的 App 優先於分頁。Firefox 的識別碼依安裝而不同，可能無法辨識。

**處理。** 影片標題只清理明顯的「Official」、「MV」、「Lyrics」、「- YouTube」及「- Topic」等字樣。「歌手 - 歌名」只在前段與頻道名相同時才去掉，避免把翻唱者或其他資訊當成歌手。清理後仍查無歌詞時，可匯入 LRC 或手選來源。播放中的 App 優先於瀏覽器分頁。Chrome 的 PWA 已實測可與分頁影片並存。Edge 安裝的 PWA 是否使用相同識別碼、th-ch 用戶端的識別碼，**待確認**。

依據見 [MediaSessions.cs](../src/MediaSessions.cs) 與 [CheckPlayers](../tests/WrapAndPlayerTests.cs)。

### L08　長句換行與快捷鍵

**條件與影響。** 長句的字級先縮到原本的 72% 左右，仍放不下才分兩行。最多兩行，更長時縮到最小字級並以「…」截斷，這時不顯示 KTV 高亮。上下句不會讓主句縮小，太長時以「…」省略。逐句時間的高亮依兩行的實際字寬分配進度。播放快捷鍵使用 `Ctrl + Alt` 加方向鍵或空白鍵，若被其他程式或顯示卡驅動佔用就會略過，目前沒有提示。

依據見 [LineWrap.cs](../src/LineWrap.cs)、[RenderRows](../src/SyncedLyrics.cs) 及 [CheckWrappedRender](../tests/WrapAndPlayerTests.cs)。

## 環境待確認項目

- **媒體 API 存取遭拒。** 若測試程序在 `GlobalSystemMediaTransportControlsSessionManager.RequestAsync` 就回傳 `0x80070005`，該程序尚未取得工作階段清單。分別觀察一般桌面浮窗和測試程序。只有測試程序受阻時，將該項標成「無法執行」，不要推論整台電腦無法播放或浮窗必定失效。具體權限原因需在相同環境重現後確認。
- **多螢幕與縮放。** 單一解析度的預覽無法涵蓋跨螢幕移動、不同 DPI 或喚醒後的位置。沒有實機證據時記錄待測的組合。
- **YouTube Music 實機。** PWA、th-ch 電腦版及瀏覽器分頁的工作階段識別碼、播放進度與上一首／下一首控制，需在實機播放確認。
- **長時間資源使用。** 沒有固定場景、量測時間與對照值時，不推論發生記憶體洩漏或效能改善。

## 已修正且需持續回歸的案例

| 原有問題 | 修正版本 | 回歸位置 |
|---|---|---|
| 切歌誤用舊進度、時間戳停滯、上一首請求阻塞下一首 | v1.1.7～v1.1.9 | [CheckTrackChanges、CheckPlaybackClock、CheckLyricsRequests](../tests/OverlayUpdateTests.cs) |
| 跨語言歌手名稱造成曲庫未命中 | v1.1.10 | [CheckLocalizedLyrics](../tests/OverlayUpdateTests.cs) |
| 來源將相鄰兩句合併，缺少下一句的顯示時間 | v1.2.0 加入符合條件的分句修正 | [CheckPhraseBoundaries](../tests/LyricOptionTests.cs) |
| 慢歌長句提前消失 | v1.3.0 | [CheckSlowVerse](../tests/KaraokeTests.cs) |

版本依據見 [CHANGELOG.md](../CHANGELOG.md)。若相似症狀再次出現，保留新的重現資料及版本，確認是否為同一原因。

## 新增或更新問題紀錄

每個已確認問題以穩定編號追蹤。未重現的回報先列「待確認」，確認修復後移入回歸清單。

| 欄位 | 需要的內容 |
|---|---|
| 識別與狀態 | 編號、簡短標題、影響程度、最早及最近可重現版本、目前狀態 |
| 條件 | Windows 版本、浮窗版本或提交、來源與翻譯設定、顯示模式等必要資訊 |
| 重現 | 最少操作步驟、發生次數／總嘗試次數、預期與實際結果、時間點 |
| 排查 | 已嘗試的方法、有效的暫時處理、已排除因素、仍待確認的推論 |
| 證據與結案 | 去識別化的錯誤碼或測試資料、Issue／PR、修正提交、驗證環境與回歸案例 |

公開紀錄不得包含帳號、個人路徑、私人 LRC、完整歌詞、含歌詞的請求網址或其他敏感資訊。
