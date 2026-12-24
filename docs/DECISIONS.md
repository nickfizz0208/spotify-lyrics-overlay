# 工程決策紀錄

本頁整理截至 [v1.3.0](https://github.com/nickfizz0208/spotify-lyrics-overlay/tree/18935680b55aab4b3a4cb0a20ba62750f7fe3bd6) 可追溯的行為、問題及取捨。編號方便在 PR 與測試中引用，順序不代表採用日期。現行行為可由程式或測試確認，歷史動機只採用文件、註解或合併紀錄明確支持的說明。

## D01　分開處理媒體樣本與字幕時鐘

**已採用。** 曲目資訊、位置與播放狀態可能分次更新。曾出現新歌沿用舊曲長查詢、時間戳過舊導致字幕卡在尾段，以及恢復播放後長時間空白等問題。

保留 Windows 原始值供前後比對，另以時間基準推進字幕。遇到疑似舊進度先等待，逾時才暫估新曲進度，曲長視為未知。收到有效資料就校正。暫停時凍結位置。

**取捨與驗收。** 暫估期間可能與實際進度有差距，通知區需能區分等待及暫估。調整時一起驗證時間先歸零、曲目先更新、暫停後恢復、反向拖曳和快速切歌。兩秒等待值的量測依據待確認。

依據見 [v1.1.7～v1.1.9 更新日誌](../CHANGELOG.md)、[SpotifyTimeline.Accept](../src/SpotifyTimeline.cs) 及 [CheckPlaybackClock](../tests/OverlayUpdateTests.cs)。

## D02　請求失效與曲目識別分開判斷

**已採用。** 先前歌曲的請求可能晚於下一首完成。A → B → A 時，最早的 A 與最新的 A 可具有相同曲目鍵。使用者也可能在查詢期間匯入本機檔。

取消不再需要的工作，寫回主要結果與補查資料前同時比對目前請求及曲目。切歌或匯入中斷未完成的線上處理時，避免將半成品永久當成完整快取。負向快取、一般重試及服務端限流分開處理。

**取捨與驗收。** 回到之前的歌曲可能需要重新查詢。測試舊成功回覆、舊錯誤及晚到譯文，不得覆蓋目前結果或阻止新歌顯示。手動重試仍應遵守服務限流。

依據見 [Lookup、CancelLookup 與 Resync](../src/SyncedLyrics.cs) 及 [CheckLyricsRequests、CheckRepeatedSongLookup](../tests/OverlayUpdateTests.cs)。

## D03　查詢別名不改寫 Spotify 曲目身分

**已採用。** 同一名歌手在不同曲庫可能使用不同語言的名稱。例如 Spotify 顯示「魚韻」，曲庫可能使用「サカナクション」或「Sakanaction」。

將已知別名用於搜尋與比對，繼續用原始曲目資料顯示及識別快取與匯入檔。若 LRCLIB 需要推測未收錄的跨語言歌手名，必須有特定專輯、相同歌名與專輯、曲長差不超過一秒，而且只有一組符合的歌手，名稱還要屬於不同文字系統。

**取捨與驗收。** 資訊不足時可以查無結果。新增別名或放寬比對前，補測同名歌曲、不同錄音版本、無曲長及多組候選，並驗證舊匯入檔仍可使用。

依據見 [PR #2](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/2)、[FindLyrics 與 MatchLocalizedArtist](../src/SyncedLyrics.cs)。

## D04　本機優先，手選來源限定查詢範圍

**已採用。** [README](../README.md) 及 [PR #3](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/3) 明定本機匯入優先、手選限制服務，自動模式才跨來源比對。程式註解另外指出，離線或服務冷卻時仍要能讀取本機歌詞。

本機未命中才查線上。手選無結果時讓使用者決定是否改回自動。自動模式依翻譯選項調整優先順序，詳細順序見 [系統架構](ARCHITECTURE.md)。

**取捨與驗收。** 手選可能找不到其他服務已收錄的資料。測試必須檢查實際查過哪些服務，單看最後顯示的來源不足以證明沒有跨站。各來源排序的原始評估依據待確認。

依據見 [SelectLyrics](../src/LyricSources.cs) 及 [CheckSourceAdapters](../tests/LyricOptionTests.cs)。

## D05　線上翻譯必須經同意，本機內容不外傳

**已採用。** 顯示來源附帶的中文與送出歌詞給翻譯服務，涉及不同的資料流。翻譯預設關閉。切換到「含線上翻譯」須先確認，只有缺譯的線上歌詞可送出。

本機歌詞在取得後即結束補查流程，翻譯篩選也排除本機列。現成譯文以時間比對。線上回應若合併或漏掉句子，捨棄筆數不符的整批，避免後續譯文錯位。

**取捨與驗收。** 允許部分句子只有原文。保留拒絕確認、空缺譯文、重複句、回應筆數錯誤及取消後晚到等案例。不得把同意線上翻譯解讀為可上傳匯入檔。

依據見 [翻譯選單與確認視窗](../src/SpotifyLyricsOverlay.cs)、[LyricTranslation.cs](../src/LyricTranslation.cs)、[CheckLanguageBatches](../tests/LyricOptionTests.cs)。

## D06　保留可信的句界，只在資料足夠時補正

**已採用。** 兩種表面相似的長句需要分開處理。

| 情境 | 決定 | 回歸依據 |
|---|---|---|
| 來源把兩句合成一句 | 自動模式可採用酷狗的兩個時間點。先檢查相鄰文字依序合併後相符、開頭相差不超過 0.65 秒及時間順序合理。失配保留原句 | [PR #3](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/3)、[Refine](../src/LyricSources.cs) |
| 慢歌確實有長句 | 時間戳標示句首。保留明確空白，較長間隔再依逐字終點或鄰近句長判斷。換句、排程和上下句顯示共用可見時間邊界 | [PR #4](https://github.com/nickfizz0208/spotify-lyrics-overlay/pull/4)、[VisibleUntil](../src/SyncedLyrics.cs) |

**取捨與驗收。** 不依字數猜第二句的開始時間。改動時同時測試錯誤錄音、長句唱到下一句前、明確留白及真正的長間奏。只有逐句時間的資料仍有估算誤差。

## D07　逐字高亮限定在目前原文

**已採用。** 比例字型中，相同字數可能佔用不同寬度。現行繪製沿用原文字形，依實際量測的字寬和字詞時間前進。有效逐字資料不足時可用句長估算，缺少可用時長或原文截斷時保留白字。

**取捨與驗收。** 估算無法反映每個停頓。往回拖曳必須可還原原始亮度，譯文與上下句像素不應跟著改變。驗證單行／三行、靠左／置中及譯文開關的組合。

依據見 [WordTiming.cs](../src/WordTiming.cs)、[KaraokeMask.cs](../src/KaraokeMask.cs) 與 [KaraokeTests.cs](../tests/KaraokeTests.cs)。

## D08　更新必須驗證內容及啟動結果

**已採用。** 下載完成後仍可能遇到套件損毀、檔案鎖定、版本不符或新程式不能啟動。更新流程核對 HTTPS 來源、SHA-256、ZIP 結構、版本及適用簽章，由獨立程序處理替換及啟動確認。啟動失敗時嘗試回復前一份 EXE。

**取捨與驗收。** 一鍵更新有目錄及安全標記需求。已簽章的安裝版本要求相同簽章憑證。驗證時同時測試成功交接、失敗回復、原有檔案與啟動設定保留。不得將公開發行與發布後驗證合併為單一結果。

依據見 [更新說明](../README.md)、[ReleaseUpdates.cs](../src/ReleaseUpdates.cs)、[UpdateWorker.cs](../src/UpdateWorker.cs) 與 [CheckProcessTransaction](../tests/OverlayUpdateTests.cs)。

## 待確認的歷史背景

| 已知事實 | 尚缺的依據 |
|---|---|
| 採用 .NET Framework、Windows Forms 及分層視窗 | 最初選型時評估過哪些替代方案及其取捨 |
| [Build.ps1](../Build.ps1) 直接呼叫 `csc.exe` 並列出來源檔 | 最初採用此流程的原因，以及是否曾決定永久排除其他建置方式 |
| 程式內有輪詢間隔、快取容量與時間容許值 | 原始量測環境、樣本及門檻調整依據 |

後續決策請附上問題、採用方式、可查證的理由、代價、驗證方式及來源。若既有條目被取代，註明新決策與適用版本。未採用的提案需另標狀態。
