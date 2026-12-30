# Spotify 歌詞浮窗系統架構

佇列最多循序準備兩首。兩個位置分開管理取消、預覽、拼音與翻譯。切歌時核對播放器、曲名、歌手、實際曲長與設定，第一首命中後可遞補已完成的第二首。第一首未變但第二首變動時，只重建第二個位置。無法辨識的佇列項目不可跨越。

新增的保留檔包含選填的 Recording 曲目鍵。管理介面可讀取舊檔，匯入前檢查檔名、壓縮檔大小、解壓上限、格式及時間順序。新檔另核對曲目鍵和檔名。校正資料夾備份不含手動偏移、搜尋詞及拼音覆寫。

自動來源在譯文覆蓋率相同且不足時，額外參考曲長差異與歌詞時間跨度。保留指定來源和已符合優先條件的結果。三句以上不同原文整批收到相同譯文時，在請求預算內逐句重試。

`Corrections` 是使用者明確保留的本機版本，沿用線上歌詞的壓縮資料格式，以完整曲目鍵的 SHA-256 作檔名。依序讀取本機 LRC、符合來源與版本的保留檔、一般快取、預載和網路。保留檔不參與快取修剪，無法讀取時回到一般流程。讀取成功時不進行補詞或翻譯請求。手動校時和拼音覆寫仍由既有設定處理。

單曲剪輯版本核對與小幅校時分開處理。預設自動順序下，若專輯以曲名開頭或曲名為同名專輯的 Radio Edit／Single Edit、LRCLIB 首句晚於或等於 30 秒、沒有逐字時間且未手動指定版本或調整偏移，會在原文顯示後比對 QQ 音樂。至少十個不重複的相同句跨越半首，且來源曲長與播放器相符、時間差穩定在 5 至 35 秒時，使用該版本自己的時間軸。來源不可用或曲中發生剪輯時保留原資料。本機匯入不參與。

預載先保存核對過曲長的獨立預覽，切歌時先查本機與有效快取，完成版優先，若只有預覽則繼續一般查詢。翻譯服務合併四句以上的批次時，只在原請求預算內拆成兩段各重試一次，各自檢查回傳行數。

預載僅接受 Spotify。目前播放曲目須與 Web API 或桌面佇列相符，實際切歌再核對歌名、主唱及錄音長度。桌面備援只記錄現在與後五首的順序，20 分鐘失效，無法確認順序就不推進。播放器先回報新長度與舊標題時，短暫等待新的中繼資料。播放通知後暫時縮短喚醒間隔，日常輪詢不變。

SpotifyQueueApi.cs 採 PKCE、隨機 state 和 IPv4 loopback 接收授權，透過 Windows DPAPI CurrentUser 保護本機更新權杖。只在背景存取固定 HTTPS 端點，限制回應大小、逾時與重試。解除連結會讓先前權杖交換失效。

拼音預讀涵蓋目前句與下五句，切歌後重新檢查目標。原文及拼音使用獨立的繪圖範圍。背景執行緒逐段比對整句拼音，記下原文和拼音的 UTF-16 結束位置。完全匹配時沿用原始或估算的詞時間，按拼音字寬計算各段終點。不可分的漢字複合詞合用起訖時間，沒有可靠對應時沿用整句比例。對應表只存在記憶體中。外觀選項以 Presentation 二進位值儲存，逐項驗證，舊版忽略新值。新曲進來時若動畫尚未結束，先合成當下畫面再進入下一段動畫，最多保留一張過渡來源圖。

本文依 [v1.3.0 的原始碼](https://github.com/nickfizz0208/spotify-lyrics-overlay/tree/18935680b55aab4b3a4cb0a20ba62750f7fe3bd6) 整理。數值描述此版本的實作。變更時對照 [開發規範](../AGENTS.md)、[決策紀錄](DECISIONS.md) 與 [測試指南](TESTING.md)。

## 介面主題

`UiTheme` 集中管理主色調和壓克力底色，主機碼使用 `AccentRgb`、`GlassOpacity`。兩者與字幕配色及透明度獨立。啟用壓克力時移除 `WS_CAPTION`，保留調整大小邊框，透過 Buffered Paint 的預乘 Alpha 緩衝區畫標題列。停用時還原系統標題列。選色與快捷鍵對話框共用 `GlassDialog`。

設定主視窗的 `GlassBlur` 為 0 到 3，對應高斯模糊標準差 1、6、16、32。缺少此值或值無效時使用 1（標準）。`SettingsBlur` 在設定視窗正下方維護一個不接收焦點的背景視窗。它使用 `WS_EX_NOREDIRECTIONBITMAP` 與 `CreateBackdropBrush` 取得桌面背景，先模糊再套用獨立的 `GlassOpacity` 色罩。文字和按鈕留在上層 WinForms 視窗。背景跟著用戶端範圍移動或隱藏，主視窗控制代碼銷毀時釋放。無法建立 Composition 或更新效果時，使用原有 Acrylic 或純色。正式程式不需要擷取螢幕，也不載入 Win2D。

搜尋框是原生 `EDIT` 控制項，GDI 畫字會讓像素的 Alpha 為 0，且輸入、組字、選取及游標閃爍不一定經過 `WM_PAINT`。`SearchField` 因此在每次處理訊息後以 `SettingsGlass.MakeOpaque` 補滿 Alpha，搜尋列使用不透明的 `Field` 底色。

## 從畫面追到資料來源

| 現象 | 從哪裡開始 | 下一步 |
|---|---|---|
| 通知區沒有曲目 | `SyncedLyrics.ReadPlayer`、`SelectSession`、`PlayerKind` | 檢查播放器識別碼、瀏覽器選項、必要欄位及 `Refresh` 重試 |
| 快捷鍵沒反應 | `Overlay.HandleHotkey`、`SyncedLyrics.SendCommand` | 確認 `RegisterHotKey` 是否成功，以及選到的工作階段 |
| 歌詞整首太快或太慢 | `LyricStore.cs` 的 `AdjustOffset`、`LyricPosition` | 偏移只用於選句與高亮，`SpotifyTimeline` 的播放時鐘不受影響；每首歌以 `Track.Song` 的雜湊存在 `Offsets.txt` |
| 換一個歌詞版本、重開後不連網 | `NextVersion`、`SelectVariant`、`ReadStored`、`WriteStored` | 版本 0 為原本選擇，之後依自動順序換來源；手選來源用同一家的下一個搜尋結果。磁碟副本以曲目鍵、來源與翻譯設定分檔 |
| 設定視窗與右鍵選單不同步 | `SettingsUi.cs`、`TrayMenu.SettingsModel` | 視窗由 `SettingsModel` 的選項產生，選擇時呼叫原選項的 `PerformClick`，再讀回勾選狀態；右鍵選單只放常用動作 |
| 製作名單出現在字幕 | `StripCredits`、`IsCreditLine` | 只處理開頭與結尾連續的名單、標題行及相鄰的括號名單 |
| 高亮跟不上唱法 | `OptionalWords`、`AttachKrc`、`MatchTiming` | 確認是否有 YRC／KRC、文字是否相符，以及 `EstimateKaraoke` |
| 長句太小或換行怪 | `RenderRows`、`LineWrap.Break` | 檢查字級下限、斷點與 `KaraokeMask` 各行範圍 |
| 換歌後還在等待 | `SpotifyTimeline.Accept` | 比較原始位置、更新時間、曲長及新曲等待起點 |
| 曲目正確但歌詞錯誤 | `ApplyTrack`、`Lookup` | 核對曲目鍵、本機命中、來源設定與錄音比對 |
| 譯文錯位或缺行 | `AttachTranslations`、`TranslateMissing` | 檢查時間差、語言分批、回應筆數及取消狀態 |
| 長句消失或高亮跑偏 | `DisplayIndex`、`VisibleUntil` | 檢查空白列、逐字資料、句尾及 `KaraokeMask` |
| 有歌詞但畫面空白 | `Overlay.UpdateSyncedFrame` | 看 `Hidden`、`retryFrame`、顯示狀態及分層視窗繪製結果 |
| 更新失敗 | `DesktopUpdates`、`OverlayRelease`、`UpdateWorker` | 分開檢查版本查詢、下載驗證、檔案替換與啟動確認 |

## 啟動與執行個體

[SpotifyLyricsOverlay.cs](../src/SpotifyLyricsOverlay.cs) 的 `Program.Main` 是程式入口。一般啟動先取得目前登入工作階段的互斥鎖，處理更新協調與 DPI 設定，再以 STA 執行緒啟動 Windows Forms 訊息迴圈。`--update-worker` 走獨立的更新程序。更新後啟動與回復啟動另有參數及身分檢查。

`Overlay` 擁有通知區圖示、[TrayMenu](../src/TrayMenu.cs)、更新控制器、計時器及 `SyncedLyrics`。[Shortcuts.cs](../src/Shortcuts.cs) 中的 `ShortcutMap` 管理九個動作。設定儲存在 `HKCU\Software\SpotifyLyricsOverlay\Shortcuts`，0 代表停用，缺少值才採預設。換鍵時先用另一個 ID 試註冊，成功才釋出舊 ID。設定頁、使用說明與註冊共用同一份綁定。

主機碼的 `GameMode` 暫停滑鼠編輯。只有遊戲模式關閉、未鎖定且編輯綁定為滑鼠按鍵時才安裝滑鼠 Hook。命中字幕後沿用 `DesktopUpdates.ForegroundIsFullscreen` 判斷是否放行。鎖定狀態儲存於主設定機碼的 `EditLocked`，鎖定解除編輯捷徑、取消未套用的調整並停用調整入口。播放控制、顯示及同步獨立運作。

[MediaSessions.cs](../src/MediaSessions.cs) 負責選擇媒體工作階段。`PlayerKind` 依識別碼分成 Spotify、YouTube Music 及瀏覽器，瀏覽器需 `IncludeBrowsers`（登錄值 `IncludeBrowsers`，預設 0）。依 `SessionRank` 選擇：播放中優先於暫停，Spotify 與 YouTube Music App 優先於瀏覽器分頁。非 Spotify 來源由 `CleanMetadata` 清理標題與頻道名，Spotify 原樣保留，所以 `Track.Key` 與本機 LRC 檔名不變。`ReadPlayer` 另外檢查是否有其他瀏覽器工作階段正在播放（`IsCompetingVideo`），開啟 `HideDuringVideo`（登錄值 `HideDuringVideo`，預設 0）時 `Suppressed` 為真，`Overlay` 把目前句當成隱藏並淡出，歌詞與播放位置保持載入。`SendCommand` 在背景執行緒對目前跟隨的工作階段送出控制指令，完成後提前下一次讀取。測試可傳入非零 `testSource` 及替代歌詞引擎，使用真實視窗與模擬資料，略過一般設定讀寫、即時 Spotify 輪詢和部分啟動動作。

## 播放資訊與字幕時鐘

```mermaid
flowchart TD
    A["浮窗計時器"] --> B["UpdateOverlay"]
    B --> C["Refresh 背景讀取 Spotify"]
    B --> D["Tick 推算目前位置"]
    C --> E{"接受這次時間資料？"}
    E -->|是| F["ApplyTrack 查快取或啟動查詢"]
    E -->|否| G["暫時收起舊字幕"]
    F --> H["SetTrack 更新曲目與歌詞"]
    H --> I["Changed 通知浮窗"]
    D -->|換句或進入間奏| I
    D -->|同一句| J["更新高亮位置"]
    I --> K["繪製與轉場"]
    J -->|像素改變| K
```

### 讀取與校正

[SyncedLyrics.cs](../src/SyncedLyrics.cs) 的 `Refresh` 以 `pending` 避免重疊讀取，GSMTC 非同步操作以完成通知喚醒讀取工作，保留一秒逾時。播放中輪詢間隔至少約 190 毫秒，其餘一般輪詢至少約 300 毫秒。收到 `MediaPropertiesChanged` 時立即排程讀取，讀取中收到的通知合併成一次重讀。事件不可用時仍有輪詢備援。`ReadPlayer` 透過 `GlobalSystemMediaTransportControlsSessionManager` 列舉來源識別含 Spotify 的工作階段，略過已關閉及已停止的項目，優先使用播放中的工作階段。歌名或歌手缺失時無法建立有效曲目。

[SpotifyTimeline.cs](../src/SpotifyTimeline.cs) 將原始樣本和字幕使用的時間基準分開。

| 欄位 | 用途 |
|---|---|
| `Position`、`Duration`、`Updated` | Windows 回報的相對位置、曲長與更新時間，用於比對相鄰樣本 |
| `Anchor`、`PositionTime`、`Rate` | 用於 `Track.PositionAt(now)`。播放時為基準秒數加上非負經過時間乘以速率，暫停時只取基準秒數 |
| `Waiting` | 已偵測切歌，收到的進度仍疑似屬於上一首，暫不接受樣本 |
| `Estimated`、`Length` | 暫估期間 `Length` 回傳 0，避免將舊曲長用於新歌查詢 |

切歌時，若歌名、歌手或有效專輯改變，但位置與時間戳仍像舊曲，先顯示歌名和歌手，暫不查詞，等待期間每約 75 毫秒重讀。兩秒內收到可用位置就立即採用。等待逾時才以新曲被偵測的時間為基準暫估。快速切歌時每首分別計時。時間先歸零、曲目稍後更新的情形也有獨立判斷。

在同曲、同位置的樣本中，持續播放可沿用基準。暫停、恢復或速率變更時會重新定位基準。遇到位置改變而時間戳停滯、過舊或異常時，需避免將經過時間重複加到新位置。

### 查詢與顯示各自推進

`Refresh` 讀取媒體狀態，`Tick` 可在讀取尚未完成時繼續推進已有字幕。播放中依下一個時間邊界調整更新間隔，通常為 16～150 毫秒。未播放時可拉長至 750 毫秒。高亮尚未完成時，`Overlay.UpdateOverlay` 可將下一次更新間隔縮至 32 毫秒以內。轉場另有動畫計時器。這些是排程設定，實際延遲受 UI 訊息迴圈影響。

## 曲目、快取與本機匯入

`SyncedLyrics` 是跨檔案的 `partial class`。`latestTrack` 保留最新可用樣本，`activeTrack` 表示目前曲目鍵，`Lines` 和 `LineIndex` 表示字幕內容與目前位置。`Intro` 和 `Hidden` 分別表示前奏與無需顯示字幕。

1. `Track.Song` 由 Spotify 的歌名、歌手、專輯以換行分隔。`Track.Key` 再附上換行與四捨五入後的 `Length`。曲長未知時使用 0。外部查詢的別名不改寫這組值。
2. `ApplyTrack` 先讀記憶體快取，將資料交給 `SetTrack`。沒有快取命中、進行中的請求或一般重試限制時才進入 `Lookup`。快取最多 64 筆，一般未命中保留一分鐘。LRCLIB 精確查詢明確標成純音樂、曲目與曲長相符且沒有其他可用結果時保留 30 分鐘，手動重新同步可提前重查。寫入線上快取時，清除超過 30 天未使用的副本，再依最近使用時間保留最多 2,000 筆、合計至多 64 MiB。成功項目可重用到遭淘汰或失效。
3. `Lookup` 先讀本機。檔名為曲目鍵 UTF-8 位元組的 SHA-256 十六進位值加上 `.lrc`。若已知曲長且未命中，再查同曲曲長為 0 的鍵。這一步在服務冷卻檢查之前。
4. 未命中本機才查線上服務。主要下載區段最多兩個查詢，每個歌詞來源另有兩個請求名額。取消時停止等待舊查詢，尚未退出的讀取仍占用該來源的名額。同次查詢的分句、逐字時間和選詞共用各來源的結果，含查無資料。
5. 回應到達時核對請求物件及最新曲目鍵。使用最新樣本決定顯示位置，避免搜尋耗時造成落後。先呈現選定原文，再處理可選補查及線上翻譯。本機列在補查前就返回。

`Import` 驗證曲目未變、檔案可讀且含有效時間戳歌詞。檔案上限為 512 KiB。先寫入同目錄暫存檔，再替換或移入目標位置。成功後取消舊查詢、更新快取並顯示，不需重新啟動。

| 操作 | 對資料的影響 |
|---|---|
| 換曲或匯入 | 取消舊請求，避免未完成的線上結果長期留在快取 |
| `Resync` | 標記重連、更新時間基準、清除一般重試等待，無歌詞時可移除該曲未命中項目。保留服務限流與已載入的有效歌詞 |
| `ReloadLyrics` | 清空歌詞快取、重新同步、清掉目前歌詞。用於變更來源或翻譯模式 |
| 外觀及高亮切換 | 重畫或重新排版。保留目前的歌詞資料與播放位置 |

## 來源選擇與補查

[LyricSources.cs](../src/LyricSources.cs) 的 `SelectLyrics` 決定採用哪份原文。`FromSource` 負責標記來源並整理可預期的錯誤。來源設定的數值為自動 0、LRCLIB 1、網易雲 2、QQ 3、酷狗 4。已解析資料列的 `Source == 0` 專指本機。

- **手選**直接查一次指定來源。該服務仍可能需要搜尋、下載或同站補查，不能據此推論只會有一個 HTTP 請求。
一般自動查詢（版本 0）透過 `FastSelection` 提前顯示第一份通過比對的同步歌詞。酷狗的 LRC 通過曲長檢查後即可顯示，KRC 逐字資料與譯文稍後補上。酷狗、網易雲、LRCLIB 同時啟動。網易雲未命中或還需要譯文時，可在酷狗查詢期間啟動 QQ，每次查詢最多三個來源並行。暫時顯示的副本只放在記憶體，切歌或匯入時失效。最終選擇仍遵循下列順序，手選來源和切換版本沿用原流程。

- **自動、原文**依序查酷狗、網易雲、QQ、LRCLIB，取得有效結果即返回。
- **自動、含翻譯需求**順序相同。中文原文直接採用。其他曲目依非空行計算譯文覆蓋率，達 90% 即優先採用（總列數至多兩列時為 50%）。皆未達標時選覆蓋率最高者，同分保留先查到的來源。選定後，若缺少已啟用的逐字時間、讀音或譯文，最多再等 350 毫秒，收集仍在查詢的其他來源並比對補行。首筆預覽不等候這段時間。本機檔與磁碟快取在同一背景工作依序讀取。自動模式有空位且部分服務未命中時，QQ 的額外等待縮短為 90 毫秒。手選酷狗第一版也會先預覽 LRC，再補 KRC。酷狗的譯文來自 KRC 內的 `[language:]`（`KrcTranslation`），行數不符時整段捨棄。
- 搜尋與比對前，`NormalizeMetadata` 將繁體轉為簡體，沒有假名的查詢字串也以簡體送出（`Simplified`）。若完全沒有資料且曾出現可處理的服務錯誤，回報最後一次該類錯誤。

LRCLIB 的 `FindLyrics` 在資料適用時嘗試精確查詢，再以歌名和歌手搜尋，必要時改查已知別名或用專輯補查。`BestLyrics` 排除純音樂、無同步歌詞及錄音條件不合的候選。一般已知曲長的容許差為 3 秒。跨文字系統推測歌手還需相符歌名、特定專輯、曲長差不超過 1 秒且只對應到一組歌手。

網易雲、QQ 和酷狗由 `ProviderLyrics` 查曲庫，核對歌名、歌手和可用曲長，依時間差挑選至多兩個候選下載。網易雲還能提供 YRC，QQ 可回傳編碼後的原文與譯文，酷狗透過候選識別資料取得 LRC。

| 補充資料 | 適用條件與處理 |
|---|---|
| 酷狗分句 | 自動模式偵測可能合併的長句。`Refine` 比對相鄰兩句，合併文字須吻合、首句時間差不超過 0.65 秒，並符合句序及間距。失配保留原句 |
| 網易雲逐字時間 | 可重用來源選擇期間取得的資料。自動原文模式下，KTV 開啟且 LRCLIB 結果完全沒有逐字時間時，可另行補查。時間差不超過 0.75 秒，還需文字與字詞邊界相容 |
| 現成譯文 | `AttachTranslations` 依最接近的時間戳配對，容許差 0.35 秒。檢查中文內容後透過 Windows 繁體轉換，缺行不移動後續對應關係 |

### 資料出境與失敗處理

[Romanization.cs](../src/Romanization.cs) 由獨立的 `Romanize` 設定控制，預設關閉。磁碟快取的 R 欄位可省略。專用 STA 背景執行緒檢查目前與後五句，包括來源與快取已有讀音的行。[JapaneseAnalyzer.cs](../src/JapaneseAnalyzer.cs) 延遲載入 IPADIC。依日文片段列舉候選詞，使用 Viterbi 演算法累計詞成本和相鄰詞連接成本，同一終點與右文脈只保留最佳路徑。助詞取發音，其餘取假名讀音。片段超過 256 字或無完整路徑時，交給 Windows 與 Mozc 子集備援。以 .NET Framework csc 編譯 tools/CompileIpadic.cs，從儲存庫根目錄執行並傳入指定提交的 mecab-ipadic 目錄即可重建詞典和授權文件。韓文依前後音節處理連音、鼻音化、緊音與送氣。來源與本機拼音不同時，以文字種類、長度、語法與詞典判斷是否替換，漢字異讀仍可能保留。每個浮窗只提交一筆待轉寫工作。完成後按最新播放位置重選目前句和後五句，換歌後舊結果不觸發重繪。拼音與譯文都要求雙向最近時間戳，誤差上限 0.35 秒，避免相鄰短句共用同一筆資料。拼音與譯文共用副行排版，逐字時間仍對應原文。

[LyricTranslation.cs](../src/LyricTranslation.cs) 只在已啟用線上翻譯時處理缺譯的線上原文。`TranslateMissing` 從目前句起巡覽、排除本機列與既有譯文、去除重複文字、按語言分批。取消時停止回寫，回應行數不符則捨棄該批。結果更新既有歌詞列，保留原時間與歌詞行身分。

LRCLIB 與更新使用 [WindowsHttp.cs](../src/WindowsHttp.cs)。其餘歌詞來源與翻譯主要走 `LyricSources.cs` 的 `Json`。排查時先分辨網路路徑。各歌詞來源分開記錄 HTTP 429 和 `Retry-After` 的冷卻期限，逾時或伺服器 5xx 暫停該來源 5 秒。自動模式仍可向其他可用來源查詢。一般可復原查詢錯誤目前延後約 30 秒，與查無結果的快取分開處理。避免記錄完整翻譯網址、請求本文或本機 LRC。

## 從 LRC 到螢幕

1. `Parse` 解析多重時間戳與毫秒偏移，合併相同時間的列並優先保留非空白文字。[WordTiming.cs](../src/WordTiming.cs) 解析增強型 LRC 及 YRC，將有效字詞映射回原文。異常逐字資料可捨棄，原句仍可讀。
2. `FindLine` 用二分搜尋定位。`DisplayIndex` 和 `VisibleUntil` 處理前奏、明確空白、長句、間奏及尾奏。間隔小於 16 秒或下一列明確留白時沿用下一時間點。較長間隔才依字詞終點或附近的句長判斷。最後一句在曲長未知時沒有固定結束點。
3. `Render` 排出前奏或歌詞，按設定加入上下句及目前譯文。[KaraokeMask.cs](../src/KaraokeMask.cs) 儲存主句的字形覆蓋資訊，按實際字寬與時間推進。只有逐句時間時才用可用句長估算。短句依英文字母的母音群、假名拗音、韓文字塊及標點分配時間。超過 10 秒、超過 80 個單位或不適用時維持等速。估算結果只留在繪圖遮罩中。倒退時能從原始覆蓋資訊還原已變亮的像素。
4. 取得播放中的新曲資訊時，若尚無歌詞，立即顯示歌名與歌手，最多六秒。取得歌詞後直接依播放位置顯示前奏或當前句。同曲線上來源更換時，若當前句文字不同或起點相差超過 350 毫秒，保留原句到換句或跳轉，再按播放位置套用最新版本。`Overlay` 在切歌時交叉淡化兩張遮罩 180 毫秒，間隔未滿 700 毫秒改為 100 毫秒，歌名轉歌詞為 150 毫秒。補齊資料只更新目標畫面，整體亮度獨立控制，暫停與間奏仍淡出。三行與五行模式在同曲相鄰句間滑動，目前句固定在中間列，晚到的譯文或逐字時間只更新目標畫面。每張圖保留實際行高與字級，[LyricsFrame.cs](../src/LyricsFrame.cs) 以原文中心對齊，將譯文和主句一起移動，並在有譯文時逐步調整共用句子的大小。文字、描邊及陰影沿用 `TextOpacity`，底色另用 `BackgroundOpacity`（預設 100%）。先縮放文字圖層的預乘色彩與 Alpha，再把底色合成到後方，最後以共用淡入淡出值呼叫 `UpdateLayeredWindow`。顯示失敗時保留重畫機會。動畫期間在背景等待 DwmFlush，每次最多排入一次重繪，另用 WinForms 計時器防止合成器停滯。遊戲模式中一般 KTV 更新間隔由 32 調至 40 毫秒，密集逐字保留 16 毫秒；已知停頓會等待下一個起音或最長 150 毫秒。陰影模糊只計算有字形及相鄰取樣的位置。水波沿用既有換句進度，以查表方式改變底色上緣最多五個像素。設定值 CaptionWave 只在圓角底色時生效，舊版可沿用 CaptionRounded。浮窗重用同尺寸 DIB 和 DC，尺寸改變或視窗控制代碼銷毀時釋放。原生尺寸的換行及等尺寸淡化直接將預乘 Alpha 圖層雙線性取樣到 DIB，再處理陰影與底色。預覽和過渡快照仍用 GDI+，兩條路徑共用行位置與縮放計算。
5. [PlacementGuide.cs](../src/PlacementGuide.cs) 與 [PlacementArtwork.cs](../src/PlacementArtwork.cs) 管理調整模式的輸入與繪製。預覽時可使用範例文字，套用才儲存，取消時恢復原始範圍和對齊。

## 設定與更新程序

| 位置 | 內容 |
|---|---|
| `HKCU\Software\SpotifyLyricsOverlay` | `Position`、`LyricRows`（1、3 或 5；舊版把 1 以外都當三行，降版時五行會變回三行）、`LyricAlignment`、`IncludeBrowsers`、`Karaoke`、`TextSize`、`ShadowStyle`、`LyricProvider`、`Translation` 及更新偏好 |
| `%LOCALAPPDATA%\SpotifyLyricsOverlay\Lyrics` | 依曲目鍵命名的匯入歌詞 |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | `SpotifyLyricsOverlay` 值指向加上引號的執行檔路徑與 `--startup` |

[UpdateUi.cs](../src/UpdateUi.cs) 的 `DesktopUpdates` 管理手動與自動檢查。自動檢查預設開啟，正常啟動時及每小時查詢。安裝前重新取得版本資料，遇到較新版本需再次確認。只有本機標有 -preview 的測試版能升級到相同版號的正式版，候選 EXE 必須符合正式版識別。全螢幕時延後通知，稍後提醒與略過版本依標籤記錄。手動檢查可查看被延後的版本。登入啟動只在第一次執行時由 `Overlay.EnableStartupOnce` 開啟，並寫入 `StartupDefault` 標記。已有設定機碼的安裝只補標記，不改啟動狀態。新安裝的其他預設值由 `Overlay.ApplyDefaults` 提供：僅現成譯文、陰影加深。讀取瀏覽器播放維持預設關閉。

[ReleaseUpdates.cs](../src/ReleaseUpdates.cs) 的 `OverlayRelease` 先查 GitHub 正式版 API。特定 HTTP 或連線錯誤可改查官方發布頁轉址。使用者確認後，下載並檢查來源、檔案大小、SHA-256、ZIP 內容及 EXE 版本。關閉進度視窗不會終止下載。

[UpdateWorker.cs](../src/UpdateWorker.cs) 在原程式旁準備候選檔與更新程序，驗證適用簽章、寫入 Windows 下載安全標記，再由更新程序重新核對檔案。等待原程序結束後替換 EXE，啟動新版並等待確認。新版在 `Shown` 先呼叫 `ClearDownloadMark` 移除自身標記，再以 `SignalReady` 回報正常。失敗時嘗試回復舊檔及重啟。檔案遭鎖定或中斷時的處理見 [已知限制](KNOWN_ISSUES.md)。

## 歌詞顯示與校正

Line.Text 保留來源文字，顯示與量字共用準備好的繁體文字。一般磁碟快取讀取時再次執行 StripCredits，明確儲存的校正則保留使用者內容。SongTools 在套用前核對播放中的曲目與原歌詞清單。本機修改另存 LocalEdits，以錄音及檔案內容識別，線上版本的手動校正存入 Corrections。
QueuePreload 依近期切歌、查詢延遲及命中情況調整預載深度，最多三首。時間漂移校正需要多個吻合點，遇到中段跳變時放棄整曲縮放。
OverlayOptions 同時接受六欄及二十四欄遊戲設定，擴充欄位只在該遊戲作用中套用。更新率由顯示同步與上限共同控制，無法保證固定幀率。

## v1.11.0

- 自動模式的分段時鐘以曲長中點為接點。兩個其他來源要有覆蓋兩段的不重複歌詞錨點，檢查各段斜率、殘差及接點連續性，並限制總修正量。快取保留接點與斜率差，手動時間偏移優先。
- 主查詢與預載共用服務限制、併發槽與健康統計。服務成本只調整比較清單的查詢順序，保留選定來源及自動優先順序。連續暫時故障退避 5 至 60 秒，優先遵守更長的伺服器限流。
- GameLoad 使用 Windows PDH 的 3D 引擎計數器，背景採樣並依引擎分組。遊戲或全螢幕啟用時每兩秒更新，累積壓力再降幀，離開即清除。繪圖不等待採樣，不將負載數字寫入磁碟。
- 更新回復僅在分享或映射鎖定錯誤時有限重試，不會替使用者確認安全性提示。安裝失敗的分類和錯誤碼保存在本機 LastUpdateFailure。
