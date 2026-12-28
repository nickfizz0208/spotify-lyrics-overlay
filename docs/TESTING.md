# 建置與測試指南

### PR #9 播放回歸

Windows 一般測試的 Slide 使用 480 × 220 浮窗來回切換相鄰兩句六次，以 Stopwatch 統計 DrawFrame 進入間隔與送出分層視窗的耗時（毫秒），排除兩段動畫之間的停頓。配置量是繪圖期間整個 AppDomain 的受控配置估計，包含其他執行緒，不含原生配置。SWITCH 使用 20 首注入曲目，計算 ApplyTrack 到狀態更新或工作完成，不含 Spotify 辨識及螢幕掃描輸出。請另以高更新率螢幕確認水波、拼音、譯文與 KTV 同時啟用的效果。

用注入的曲目切換 100 次並確認最後一首。另用 7,200 次模擬播放時鐘更新和 480 次繪圖記錄 GDI、受控記憶體及處理程序私有記憶體變化。這些測試不含 Spotify 的網路延遲，也不能代替連續兩小時實播。實機請檢查拼音換行及往回拖曳，並確認譯文不會跟著高亮。

### PR #9 手動驗收

1. 以 100% 和 150% 縮放開啟三種選色視窗。確認色碼、起色、終色、選色、取消和套用清晰可讀。取消後應保留原色。
2. 快速連按下一首五次，確認歌名直接跟上最新曲目、沒有全黑空檔，舊查詢不會切回舊歌。拖曳進度後比對原文、拼音與譯文。
3. 鎖定 Spotify，並播放瀏覽器影片，確認控制鍵仍送到 Spotify。暫停兩分鐘、睡眠喚醒、拔除第二螢幕後檢查同步與位置。
4. 改變自動排序、重開程式，確認排序與 0.05 秒校準保留，手選服務及本機檔案仍優先。測試外觀復原與重做。

先選驗證目標，再記錄實際執行環境和結果。以本次提交的 [Build.ps1](../Build.ps1)、[測試入口](../tests/OverlayUpdateTests.cs) 及 [Windows 工作流程](../.github/workflows/windows.yml) 為準。行為邊界見 [AGENTS.md](../AGENTS.md)。

## 依變更選擇測試

| 修改範圍 | 優先驗證 | 需要額外確認時 |
|---|---|---|
| 只改文件 | 核對路徑、相對連結、指令、差異及提交標題 | 檢查同一提交的 CI 與發布工作狀態 |
| 歌詞、時間、翻譯或快取 | `-Test` 及相關固定資料案例 | 用模擬服務檢查實際請求範圍，再按需驗證外部曲庫 |
| 高亮、繪圖、浮窗或選單 | `-Test` 及輸出的預覽圖 | Windows 桌面檢查操作、DPI、焦點與動態轉場 |
| Spotify 工作階段 | `-Test` 中的時間與競態案例 | 實際 Spotify 桌面版播放、暫停、切歌及拖曳 |
| 更新、建置或相依性 | `-Test -Package`，另確認 `-PublishedSmoke` 可編譯 | 依授權及版本狀態選擇連線與發布後測試 |

修正錯誤時，先找能穩定重現的輸入，再驗證修正後的結果。新增測試要確認入口確實呼叫該方法，並在執行紀錄看到預期斷言。

## Windows 環境與標準指令

從儲存庫根目錄開啟 Windows PowerShell。使用 Windows x64、可寫入的工作目錄及可建立 WinForms 視窗的工作階段。若浮窗已在相同登入工作階段執行，單一執行個體測試可能衝突，宜使用獨立測試環境。

建置腳本使用 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`、GAC 的 `System.Runtime.dll`、`System.Runtime.WindowsRuntime.dll`，以及 `System32\WinMetadata` 下的 `Windows.Foundation.winmd`、`Windows.Graphics.winmd`、`Windows.Media.winmd`。專案採明列來源檔，編譯警告視為錯誤。`dotnet build`、`dotnet test` 不適用於這套流程。

依目的選擇下列一條指令，不必逐條重複建置。

```powershell
.\Build.ps1
.\Build.ps1 -Test
.\Build.ps1 -Test -Package
.\Build.ps1 -Test -Package -PublishedSmoke
```

| 選項 | 產物與判定 |
|---|---|
| 無選項 | 建立 `dist\SpotifyLyricsOverlay.exe`。檔案與組件版本為 `VERSION` 加上第四段 0 |
| `-Test` | 編譯並執行 `OverlayUpdateTests.exe`。另建 `PreviousVersion.exe` 及 `UnhealthyVersion.exe` 模擬舊版與無法正常啟動的新版 |
| `-Package` | 將主 EXE 單獨封裝為 `dist\SpotifyLyricsOverlay-win-x64.zip`，另產生 `dist\SHA256SUMS.txt`。單用此選項不含測試 |
| `-PublishedSmoke` | 編譯 `PublishedUpdateSmoke.exe` 及必要的測試工具。未同時指定 `-Test` 就不會跑一般測試，也不會自行執行公開更新驗證 |

### 判讀測試結果

- 完整 `-Test` 執行由腳本傳入三個 EXE 路徑。不要直接無參數啟動 `OverlayUpdateTests.exe` 代替完整測試。
- 檢查本次 `dist\update-tests.log` 和 `dist\update-errors.log`。測試程序需在 150 秒內完成、傳回 0，且有正整數的 `Assertions: N` 摘要。只生成 EXE 或只看到幾行 PASS 都不足以判定成功。
- 斷言數會隨測試增減。檢查關鍵案例有執行，避免把歷史總數寫成固定門檻。使用獨立建置目錄或核對本次產物時間，避免誤讀舊檔。
- 一般測試以固定回應及模擬播放進度為主，無須依賴即時曲庫。Windows 測試會使用真實視窗、子程序及暫存檔，並暫時變動目前使用者的登入啟動值後還原。若程序遭強制中斷，檢查是否留下測試程序或異動。
- 本機剛連續編譯、啟動大量新 EXE 後，防毒掃描可能拖慢子程序啟動，`old process restarts after unhealthy candidate` 偶爾會在 45 秒等待內逾時（2026-12-25 觀察到數次，重跑通過，同提交的 CI 通過）。重跑前確認沒有殘留的測試程序。
- `dist/` 內的 `tray-menu.png`、`lyrics-preview.png`、`placement-preview.png`、`karaoke-frames.png` 可用來檢查版面。預覽圖無法證明音畫同步或動畫流暢度。

### 新增來源檔時

| 目標 | 應檢查的編譯清單 |
|---|---|
| 主程式與共用程式碼 | `$core`、`$sources` |
| 一般測試 | `$testSources` 與 `OverlayUpdateTests.Main` 的呼叫路徑 |
| 更新模擬程序 | `$fixture` 另列來源，確認 [UpdateProcessFixture.cs](../tests/UpdateProcessFixture.cs) 所需相依性也在內 |
| 正式版本驗證工具 | `$smokeSources` 從主程式清單排除一般版本資訊，另加入測試版本及 [PublishedUpdateSmoke.cs](../tests/PublishedUpdateSmoke.cs) |

## 固定資料回歸案例

以下是排查時的起點。測試函式集中在同一個 `partial class OverlayUpdateTests`。

| 測試位置 | 輸入或操作 | 預期結果 |
|---|---|---|
| [CheckTrackChanges、CheckPlaybackClock](../tests/OverlayUpdateTests.cs) | A 在 179 秒切至 B，Windows 仍送舊樣本 | 1.9 秒仍等待，2 秒開始暫估且曲長未知，收到有效時間立即校正 |
| [CheckPlaybackClock](../tests/OverlayUpdateTests.cs) | 位置 12 秒，3 秒後暫停，到第 60 秒恢復 | 暫停期間維持 15 秒，恢復 2 秒後為 17 秒。拖曳遇到凍結的時間戳也能重新定位 |
| [CheckLyricsRequests、CheckRepeatedSongLookup](../tests/OverlayUpdateTests.cs) | 延遲請求、A → B → A、手動重試、HTTP 429 | 新歌不等待單一舊請求，舊回應不覆蓋新狀態，服務冷卻時本機 LRC 仍可用 |
| [CheckSourceAdapters](../tests/LyricOptionTests.cs) | 記錄模擬來源呼叫，指定酷狗且無結果 | 只查酷狗。改回自動才可略過失敗來源，翻譯模式優先採用現成譯文 |
| [CheckLanguageBatches](../tests/LyricOptionTests.cs) | 重複句、本機列、回應合併、取消後回傳 | 略過本機與已有譯文的字句，沒有錯位、過期寫入或原文遺失 |
| [CheckPhraseBoundaries](../tests/LyricOptionTests.cs) | 38.20 秒的長句，下一句從 50.31 秒開始 | 到 50.309 秒仍保留原句，50.31 秒換句，明確的空白段落應隱藏 |
| [CheckKaraoke、CheckSlowVerse](../tests/KaraokeTests.cs) | 增強型 LRC、YRC、無效時間、反覆倒退 | 只有主句亮度改變，倒退可還原原始像素，慢歌原文與譯文共同維持到換句 |
| [CheckTranslatedSlides](../tests/KaraokeTests.cs) | 連續譯文、下一句缺譯、倒退與跨句跳轉 | 相鄰句滑動，跨句跳轉直接定位。檢查 `dist/slide-preview.png` 的九個畫面，確認原文沒有大小不同的重影、譯文隨主句移動 |
| [CheckLineWrap、CheckWrappedRender](../tests/WrapAndPlayerTests.cs) | 36 字的日文長句、空格位置不同的句子、表情符號、長譯文 | 主句分成兩行且字高至少 18px，KTV 先掃第一行再接第二行，倒退還原，上下句不變亮，短句維持單行 |
| [CheckWordSources](../tests/WrapAndPlayerTests.cs) | KRC 解碼、拆分與合併斷句、開頭結尾製作名單、只用逐字時間 | KRC 依行內偏移接上，文字不同不接，名單只從兩端拿掉，沒有逐字時間的句子不跑高亮 |
| [CheckLyricStore](../tests/WrapAndPlayerTests.cs) | 時間微調、磁碟副本、過期、容量上限、換版本 | 偏移每首歌獨立且重開後保留，副本保留譯文與逐字時間、設定不同分開存、匯入 LRC 不寫入，版本依序輪替；測試使用暫存資料夾，不碰使用者的檔案 |
| [CheckPlayers](../tests/WrapAndPlayerTests.cs) | Spotify、YouTube Music PWA、th-ch 用戶端與瀏覽器識別碼，各種影片標題 | 瀏覽器預設不跟隨，Spotify 資料不清理，影片標題去掉 MV／Official／Topic 等字樣 |
| [CheckPlacement、CheckAlignment](../tests/PlacementTests.cs) | 移動、縮放、預覽對齊、切換行數與翻譯，分別取消與套用 | 取消恢復原範圍、對齊、行數與翻譯，套用保留結果，選單與畫面一致 |
| [CheckReplace、CheckWindows、CheckProcessTransaction](../tests/OverlayUpdateTests.cs) | 鎖檔、重複啟動、新版成功或無法啟動 | 保留單一執行個體，正常時替換，異常時還原舊 EXE，測試資料不被刪除 |

## 選跑測試與外部連線

先以 `.\Build.ps1 -Test` 產生測試程式。依需要單獨執行下列指令，每次立即確認 `$LASTEXITCODE`、輸出與錯誤。單項入口不一定輸出一般測試的斷言摘要。

| Windows PowerShell 指令 | 範圍 |
|---|---|
| `.\dist\OverlayUpdateTests.exe --check-lyrics` | 以固定資料執行 `CheckAllLyrics`，包含 WinForms 案例，不含完整更新程序測試 |
| `.\dist\OverlayUpdateTests.exe --check-catalog` | 連線 LRCLIB 比對魚韻五首曲目，使用模擬進度確認〈忘れられないの〉第 9 秒前奏與第 15 秒第一句 |
| `.\dist\OverlayUpdateTests.exe --check-karaoke` | 連線網易雲，檢查〈涙の河〉長句、譯文與〈Hello〉逐字資料 |
| `.\dist\OverlayUpdateTests.exe --check-network` | 檢查 GitHub 更新端點、正式發布頁及 LRCLIB 同步歌詞連線，不涵蓋所有供應商 |
| `.\dist\OverlayUpdateTests.exe --check-current` | 確認更新介面顯示已是最新正式版本。先核對測試版本與目前公開版本 |

連線結果可能受地區、曲庫、HTTP 限制或格式變更影響。失敗時記錄服務、時間、錯誤碼及條件，另跑固定資料案例比對。不得在公開紀錄貼出整段歌詞、翻譯網址、個人路徑或權杖。

## Windows 桌面實測

使用可控制的測試環境，記錄 Windows 版本、程式版本、Spotify 桌面版狀態、螢幕縮放與來源設定。涉及匯入時使用測試曲目及自製資料，避免取代使用者已儲存的歌詞。測試結束還原原本設定。

### 播放與同步

1. 開啟浮窗並觀察已在播放的 Spotify。對照通知區歌名、歌手、同步狀態、實際播放位置與目前字幕。分別記錄讀取曲目、取得歌詞及畫面顯示是否成功。
2. 在一句中間暫停數秒再恢復。字幕應淡出並接回原來位置，不得加上暫停時間。拖曳到同句較早位置，再跨句向前及向後拖曳，確認高亮可倒退。
3. 快速切換 A → B → A，再測同曲重播。留意舊歌詞、舊譯文及舊曲長。若未自然出現資料延遲，改用固定樣本驗證等待邏輯，分開記錄。
4. 比較前奏、慢歌長句、明確空白、間奏及尾段。記錄預期與實際換句時間及差值。分辨來源的逐字時間與依句長估算的效果。
5. 隱藏浮窗後按「重新同步歌詞」，檢查浮窗重現、設定及有效歌詞保留。需要精準計時時使用可重現的測試資料與多個取樣點。

### 本機優先、手選來源與隱私

以 UTF-8 建立暫用的測試 LRC。下列標記用於測試畫面與時間邊界。

```text
[00:02.00]TEST A
[00:05.00]<00:05.00>TEST <00:07.00>B<00:09.00>
[00:09.00]
[00:12.00]TEST C
```

- 匯入後比對 2 秒、5 秒、9 秒及 12 秒。應依序看到 A、帶逐字資料的 B、收起字幕、C。切換來源或在離線狀態重新載入同曲，仍優先使用本機資料。
- 開啟選檔視窗後換歌，再完成選取。應拒絕套用到不同曲目。無效檔或取消選取不應改寫既有檔。
- 在未匯入的測試曲目，模擬指定來源查無結果、逾時及限流。追蹤查詢的服務識別，確認沒有跨來源補查。切回自動再驗證備援順序。
- 切換「含線上翻譯」時先拒絕，確認模式維持原值。測試已同意的情境時，使用模擬翻譯委派記錄呼叫次數，確認本機列為零次。不可使用私人歌詞做外傳測試。
- 只有程式碼檢查或模擬委派結果時，將「實際網路流量驗證」另列。需要網路層驗證時，只使用獲授權的測試環境與合成資料。

### 浮窗與通知區

- 交叉測試單行／三行、靠左／置中、譯文顯示／隱藏，再切換 KTV，確認主句之外的文字不被高亮。
- 確認一般顯示時不搶焦點且滑鼠可穿透，`Ctrl + Alt + L` 可切換顯示。以中鍵進入調整模式，測試方向鍵 1 像素、Shift 加方向鍵 10 像素、邊角縮放、取消、Esc、套用及重開。
- 有條件時測試不同 DPI、跨螢幕、螢幕配置改變與休眠喚醒。只測到單一螢幕時如實註明。
- 量測效能時固定曲目資料、浮窗尺寸、DPI、模式與取樣長度。分開記錄播放、暫停、隱藏時的 CPU、記憶體與 GDI 物件數。沒有實測數據時不宣稱改善幅度。

## CI 與發布後驗證

[windows.yml](../.github/workflows/windows.yml) 的一般 `main` 推送執行建置、測試及打包，PR 另編譯公開更新測試工具。一般 CI 也會核對目前版本是否有對應的更新日誌。下載 `windows-release-files` 後，區分外層 CI 產物與內層正式格式 ZIP，核對內層 ZIP 的 SHA-256 及單一 EXE 結構。

只有在需要驗證已公開版本、且具備適當授權及隔離環境時，才使用下列流程。`VERSION` 必須對應 GitHub 最新正式版。

```powershell
# Windows PowerShell，準備工具
.\Build.ps1 -PublishedSmoke
```

```powershell
# 工作流程的 pwsh 步驟，使用已設定 RUNNER_TEMP 的 Windows 執行器
.\tests\VerifyPublished.ps1
```

[VerifyPublished.ps1](../tests/VerifyPublished.ps1) 下載公開套件、核對校驗碼、測試舊版偵測及更新、重啟、設定保留、登入啟動路徑，以及更新完成後下載安全標記已移除。腳本會建立暫存環境、執行程序並暫時寫入登錄值。舊版探測與完整更新測試的涵蓋範圍不同，依各步驟紀錄回報。

一般文件或功能驗證不需觸發正式發布。未經授權不得修改 `VERSION`、建立標籤、填入發布版本、使用發布提交標題或重跑具發布作用的工作。詳見 [發布規範](../AGENTS.md)。

## Windows、Linux 與證據範圍

Windows 自動化測試可實際建立視窗，但模擬進度不等於真實 Spotify 播放。單張截圖可證明當時的顯示內容，無法證明延遲、拖曳校正或網路傳輸行為。

Linux 可核對差異、連結、來源檔清單、判斷條件與相同提交的 Windows CI。一般測試入口檢查 `PlatformID.Win32NT`，非 Windows 會略過歌詞、視窗及更新程序等分支。跨平台局部檢查不可當作正式 Windows 驗證。

| 狀態 | 判定 |
|---|---|
| 通過 | 已完整執行該項，結果符合預期 |
| 失敗 | 已執行，觀察到錯誤或不符預期。附失敗步驟或斷言 |
| 未執行 | 具備條件但本次未跑。列出範圍或原因 |
| 無法執行 | 缺少必要環境、權限或連線，無法完成驗證。指出受阻步驟與待確認行為 |

回報時附上提交 SHA、平台、指令或操作、預期、實際結果及狀態。將本機、CI、外部連線和實機播放分列。CI 步驟若略過，說明原因，不計為通過。已驗證的限制與排查方式見 [KNOWN_ISSUES.md](KNOWN_ISSUES.md)。

### 字幕外觀與預覽

- `CheckSettingsWindow` 透過字級按鈕比較單行、三行和五行預覽的實際像素高度。`CheckCaptionStyle` 比對兩種矩形角落、五行與譯文區、描邊、色號及漸層。
- Windows 桌面另測白字黑底、超深灰字搭配超淺灰描邊、純黑字無陰影。切換直角與圓角、關閉再開啟底色、重啟程式並確認選擇保留。
- 以長句換行、逐字高亮及前後拖曳確認底色只包住主句。用不同縮放的螢幕測試選色、取消、輸入無效值及套用兩端漸層。

### 遊戲模式與外觀個人化

- 在小視窗內將游標移至歌詞上。切換遊戲模式，確認中鍵與側鍵放行、托盤金點、鍵盤調整與鎖定各自生效。重啟確認狀態，全螢幕仍應放行。
- 在「設定 → 外觀」把毛玻璃透明度設為 40%，移到有文字及線條的背景前，依序切換輕微、標準、強烈、極強。確認後方細節逐漸模糊，標題列與內容一致，前景文字無暈邊。改回 100% 應遮住背景，模糊選項仍保留。搜尋「模糊度」並重開確認。
- 拖曳跨螢幕、改變大小、最大化、最小化、還原及關閉，確認背景跟隨且不殘留、不搶焦點。高對比及遠端桌面檢查純色備援和停用模糊選項。自訂色彩、快捷鍵編輯與歌詞浮窗應維持原樣。
- 切換五個主色與自訂色，逐一調整五檔毛玻璃透明度。重啟確認設定、各頁高亮及托盤更新提示。打開九個快捷鍵對話框檢查背景。
- 切換描邊、底色、水平漸層並試用自訂按鈕。確認第二色只在漸層開啟時可編輯。
- 確認設定視窗只有一列標題列，移動到深淺交界時確認透出背景且頂緣和下方都沒有黑條。確認上緣和左右上角可調整大小，最大化後標題列完整可見，還原後頂緣仍無黑邊。切換到其他視窗，確認外框維持深色，再切回測試標題列拖曳、雙擊、最小化、最大化、還原、關閉。遠端桌面與高對比時確認原生標題列。

### 設定視窗的毛玻璃與排版

- `CheckSettingsWindow` 檢查透明效果條件、色層、內距、卡片間距、選項右緣、迷你預覽字級和搜尋提示、開關與自訂色彩介面。
- 在 Windows 10 1803 以上及 Windows 11 的本機桌面，移動設定視窗跨越明暗交界，確認背景模糊、字清楚，重開後仍自動啟用且沒有手動開關。分別開啟字色、描邊和底色對話框，檢查毛玻璃、原生文字與「選色…」。另以遠端桌面與高對比模式確認純色回退。
- 於 100%、125%、150% 縮放下，檢查搜尋提示、選中指示條、綠底分段選項、迷你預覽與捲動至最下方。切換歌曲與翻譯時檢查預覽更新。
- 在舊設定已有 `TextOpacity=60` 且未存底色透明度時，確認兩者分別為 60% 和 100%。從托盤及設定交替改動，重開確認保留。以播放、暫停、換句驗證兩層一起淡入淡出。
- 放大檢查 100%、125%、150% 下的「關閉」與粗體標題，確認沒有彩邊、硬黑邊或重影，並測試中文輸入法、清空搜尋及鍵盤焦點。

### 快捷鍵與字幕鎖定

- `CheckShortcuts` 用模擬註冊與獨立暫存登錄機碼檢查預設、停用、衝突、解除、重開及全螢幕放行。`CheckNativeShortcut` 在兩個 Windows 視窗驗證快捷鍵衝突和釋放。測試結束移除暫存值與註冊。
- 桌面播放時，在字幕內外分別按中鍵。前景依序使用一般視窗、最大化視窗和覆蓋螢幕的無邊框視窗，確認只有非全螢幕且命中時開啟調整。另測滑鼠側鍵、改綁鍵盤和停用。
- 從通知區、設定及自訂快捷鍵切換編輯鎖定。確認兩個調整入口同步停用、未套用的變更會取消、播放及換歌不受影響。重開後核對綁定、鎖定狀態、使用說明與解鎖操作。

### 日韓羅馬拼音與多語曲庫

- Windows 下執行 `.\Build.ps1 -Test`，檢查縮寫、錄音版本、密集逐字時間、稀疏譯文與拼音、背景轉寫及開關。Windows 不支援日文漢字分析時，保留原文、來源拼音及翻譯。
- 需要連線抽樣時再執行 `.\dist\OverlayUpdateTests.exe --measure-languages`。此指令以固定曲目資料向線上曲庫查詢 30 首英文、30 首日文、5 首韓文，停用磁碟快取。不要在限流期間連續重跑。
- `COLD end` 的 first 從 ApplyTrack 起算，-1 代表沒取得同步歌詞。translated 與 timed 只代表至少一行有資料。ROMA 每首最多抽 12 句，ready 計算來源或本機可產生拼音的行數，不評估讀音正確率。另以 CHECK 的 relevant 和 visible 檢查當前句。實機須另測 Spotify 換歌、快速拖曳和重新啟動後保留設定。

### 四語曲庫抽查

執行 `.\Build.ps1 -Test` 後，另行選用 `.\dist\OverlayUpdateTests.exe --measure-matrix`。連線查詢英、日、韓、中各 100 首，兩組交錯執行，停用磁碟快取。使用近似曲長，錄音版本、曲庫、網路及限流都會影響結果。請避免短時間重跑。

每筆 MATRIX 依次記錄編號、曲目分組、從 ApplyTrack 到首筆回應的毫秒數、非空行數、有中文譯文的行數、有逐字時間的行數、抽查讀音句數、可取得讀音句數。首筆為 -1 表示沒有取得結果。讀音抽查每首最多 12 句。分組依測試清單，部分曲目包含多種語言。這項測試不代表實際播放器的通知延遲、讀音正確率或逐字同步誤差。
