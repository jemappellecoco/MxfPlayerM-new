# MxfPlayer 去交錯實驗與修改紀錄

整理日期：2026 年 12 月 4 日。

本紀錄整理去交錯 filter、GPU 顯示、8 倍速播放的實驗流程與結果，並記錄已套用的修改及尚待驗證的項目。其他誤傳內容不列入。

目前結論：正式播放路徑仍為 YADIF 去交錯後交給 D3D11 縮放顯示。BWDIF 曾正式使用；Field Blend、Estdif、Weave 與 HandBrake Decomb 曾做比較。GPU Field Blend 的短測接近 8 倍速，但長測發生停滯且未完成整片播放，不能視為已通過替換驗證。

## 一 原本希望解決的問題

- 保留人臉、頭髮、衣服、沙地及細字幕的紋理與細線。
- 減少字幕細節的黑點、缺線及去交錯造成的破碎感。
- 動態播放不能出現 Weave 那種橫向梳齒線。
- 不能只用模糊或單場放大掩蓋橫線，也要注意 Blend 的拖影。
- 除了畫質，仍須維持實際影音播放與長時間 8 倍速的穩定性。

驗收需要同時看靜態細節、動態畫面與長時間播放。單張截圖、離線處理 fps 或一次建置成功，各自只能證明其中一部分。

## 二 已套用的 filter 與顯示修改

以下日期取自 Git 提交；提交說明不是完整測試報告。

| 日期 | 提交 | 實際改變 | 驗證或解讀限制 |
| --- | --- | --- | --- |
| 2026-08-11 | `a2982ff` 修改 filter 邏輯 | 原本寫死的 `bwdif=mode=send_field:parity=auto:deint=all` 改為由呼叫端傳入 filter 字串；當次使用 `separatefields,framestep=2,scale=iw:ih*2:flags=bicubic`，顯示單位改為每來源 frame 一個 | 曾實際嘗試抽場後放大；旁邊的 `tblend` 字串是註解，不能當成這次執行的路徑 |
| 2026-10-01 | `243dc9a` 拿掉 filter | 移除當時大量 filter 相關流程 | 此項依提交及差異統計記錄，沒有據此推定移除原因 |
| 2026-10-01 | `52055f7` bwdif=mode=send_frame | 播放器曾實際使用 `bwdif=mode=send_frame:parity=auto:deint=interlaced` | BWDIF 不只是比較提案，確實進過播放程式 |
| 2026-10-16 | `28165f7` 換成 direct3D | 新增 D3D11 renderer、視圖與 frame 資料，調整顯示流程 | 使用 D3D11 顯示，不等於使用硬體 Motion Adaptive 去交錯 |
| 2026-10-22 | `90f3e99` yadif_bicubic | 將 BWDIF 換為 `yadif=mode=send_frame:parity=auto:deint=interlaced`，搭配 GPU bicubic 縮放 | 差異證明替換內容，不能單靠差異斷定當時替換的理由 |

### 本次核對的程式狀態

2026-12-04 查閱時，分支為 `continuous-decoding`，HEAD 為 `90f3e99`。

`Services/PlayerService.cs` 的 filter 仍是：

```text
yadif=mode=send_frame:parity=auto:deint=interlaced
```

此路徑每個來源 frame 輸出一張，先做去交錯，再由 D3D11 縮放與呈現。本次整理沒有切換 filter。

## 三 靜態字幕與細節比較

### 流程

1. 以同一支 `11013643.MXF` 的相同 frame 比較，避免不同時間畫面造成誤判。
2. 針對 `00:28:10;28`、frame 50676，輸出 Weave、YADIF、BWDIF、Estdif、Field Blend 等版本。
3. 在字幕細節區域裁切，再用 nearest 放大以檢查細線與黑點；參數記錄中的裁切為 `120×110`、位置 `460,915`、放大 3 倍。
4. 另外輸出動態片段，確認靜態看起來清楚的方法是否會在移動時出現梳齒或拖影。

### 方法與觀察

| 方法 | 當時觀察 | 取捨 |
| --- | --- | --- |
| Weave | 保留上下場原始掃描線，靜態細節可保留 | 動態會有明顯梳齒，不能只憑靜態效果採用 |
| YADIF | 作為目前播放基準 | 仍需檢查細字幕與原始紋理，不能將所有黑點都歸因於 filter |
| BWDIF | 與 YADIF 比較字幕及動態細節 | 部分片段兩者相近，需由實際畫面判斷 |
| Estdif | 先前比較摘要記錄為比 BWDIF 平順 | 未完全保留細橫線，沒有完成正式替換驗證 |
| Field Blend | 先前比較摘要記錄為測試靜態中減少黑點、保留部分線條 | 畫面較軟，動態可能拖影 |
| 單場抽取後放大 | 用來觀察單一場的細節與缺陷 | 使用者認為太模糊，不接受以此作為最終方案 |

Estdif 與部分靜態觀察沿用先前比較摘要；本次沒有重新評分圖片。

### Field Blend 的具體定義

當次參數檔記錄：從同一個 frame 分別抽出 top 與 bottom field，各自由 `1920×540` 用 bilinear 放大至 `1920×1080`，再以 50/50 平均。這不是相鄰完整 frame 的平均，也沒有做運動補償或動作對齊。

另有 `frame_vertical_blend` 比較輸出，應與上述 Field Blend 分開識別。來源本身也是 TFF 交錯素材，沙地紋理不能直接判為 YADIF 或 GPU 額外製造的瑕疵。

## 四 固定時間碼的動態比較

來源：`C:\Users\coco\mxf影片\11013643.MXF`。先前 FFprobe 檢查為 `1920×1080`、`30000/1001 fps`、Top Field First，起始 timecode `00:00:00;00`。

| 比較位置 | 對應 frame 與時間 | 輸出內容 |
| --- | --- | --- |
| `00:29:33;13` | frame 53149，約 1773.405 秒 | 約 6 秒同步比較 Weave、YADIF、BWDIF、Field Blend、單場放大 |
| `00:44:19;20` | frame 79710，約 2659.657 秒 | 約 6.006 秒 1080p 比較，重點為移動的人臉、頭髮與格紋衣服 |

使用者明確要求對齊參考圖的相同時間碼，且動態「不可以有 Weave 那種橫線」。

測試片段中，Weave 在移動的頭髮、臉與衣服出現梳齒；YADIF 與 BWDIF 大幅減少梳齒，且比 Field Blend、單場放大保留更多細節。兩者在該片段很接近，當時未因此將正式播放器切回 BWDIF。

## 五 HandBrake Decomb 比較

### 流程

1. 使用官方 HandBrakeCLI 1.10.2，先前紀錄已核對官方 SHA-256。
2. 以 `00:44:19;20` 附近同一個 180-frame 片段，輸出預設 Decomb 與強制每張處理的 Decomb。
3. 查看 comb detection 統計，並比較兩份輸出的逐 frame MD5。
4. 製作 HandBrake YADIF、HandBrake BWDIF、預設 Decomb、每張 Decomb 的同步比較。

### 結果

預設 Decomb 將 180/180 張都判為 heavy combing，全部進行去交錯；沒有 blended 或 unfiltered frame。預設與強制每張 Decomb 的 frame MD5 完全相同。

因此，在這個片段，預設偵測並沒有留下不處理的畫面；不能宣稱選擇性偵測在此片段保留更多原始 frame。當時的比較也沒有證明 Decomb 明顯優於 BWDIF，未正式採用。

### 曾遇到的工具問題

- 同時傳入 `--deinterlace` 與 `--no-deinterlace`，或 `--bwdif` 與 `--no-bwdif`，造成互斥選項錯誤；改成只傳其中一種。
- FFmpeg 比較圖曾因 Fontconfig 找不到預設字型失敗；指定 `fontfile='C:/Windows/Fonts/arial.ttf'` 後解決。

## 六 CPU 與 GPU Field Blend 的 8 倍速實驗

以約 29.97 fps 的素材播放 8 倍速，需要約 239.76 個來源 frame 每秒的處理能力，且播放管線必須持續供應連續畫面與音訊。

先前摘要中的離線 CPU 測試：YADIF 約 437–446 fps，CPU Field Blend 約 20.9–21.4 fps。這組數字本次沒有重跑，僅作歷史參考；不能當成目前機器的效能保證。

### 一分鐘實際播放測試

獨立實驗位於 `obj/GpuFieldBlendTest`。目前保留的三份 JSON 使用來源 `B:\TEST-7F-NAS\11013643.MXF`，顯示控制項為 `680×584`；以下是該條件的結果，不能推論全螢幕效能。

| 路徑 | 實測時間 | 有效倍率 | 累計停滯 | 音訊輸出停止狀態累計 | 結果 |
| --- | --- | --- | --- | --- | --- |
| YADIF 基準 | 60.03 秒 | 7.996x | 0 秒 | 0 秒 | 該次短測接近目標 |
| 初版 GPU Field Blend | 60.03 秒 | 4.797x | 0.613 秒 | 1.348 秒 | 未達 8x，有 20 次 stall transition |
| 合成權重 GPU Field Blend | 60.01 秒 | 7.930x | 0 秒 | 0 秒 | 短測接近目標，但有 2 次呈現間隔超過 50 ms |

資料來源依序為 `yadif.json`、`gpu-blend.json`、`gpu-blend-composed.json`。合成權重版本的短測改善不足以證明長時間穩定。

### 2026 年 10 月 28 日 GPU Field Blend 長測

依保存的 `gpu-field-blend-long-test.txt`，測試使用獨立版本，該次沒有更動正式播放檔案。來源有 128692 張 frame；從片頭以 +8x 播放，暖機 2 秒後統計，安全上限 1200 秒。

WaveOut 維持啟動但輸出靜音，這是播放狀態與效能測試，沒有以聆聽確認聲音內容。

| 經過實際時間 | 來源 frame | 前一區間約 30 秒的倍率 | 累計停滯時間 |
| --- | --- | --- | --- |
| 60.027 秒 | 14867 | 7.999x | 0 秒 |
| 180.080 秒 | 43504 | 7.944x | 0 秒 |
| 240.130 秒 | 55719 | 5.653x | 8.228 秒 |
| 360.206 秒 | 79346 | 6.872x | 28.499 秒 |
| 450.231 秒 | 98513 | 7.162x | 38.285 秒 |
| 570.301 秒 | 127223 | 7.958x | 38.285 秒 |
| 600.301 秒 | 128676 | 1.616x | 58.331 秒 |
| 660.329 秒 | 128676 | 0x | 118.359 秒 |

最後停在 frame 128676，距最後 frame 128691 還有 15 張；確認卡住後手動停止，沒有完成整片播放。570 秒時 working set 約 2058 MiB；450 秒以前約 1629–1670 MiB。

長測程序未正常結束產生最終彙總，因此不能宣稱整段零跳格或零 decoder restart。當時可見接近 EOF 的恢復條件仍要求固定數量的前方 frame，可能造成尾端無法恢復；但首次觸發停滯的原因未被定位，不能只憑這次結果認定 GPU filter 是唯一原因。NAS 讀取、解碼供應與 stall 恢復也需要分別檢查。

結論：GPU Field Blend 曾改善短測吞吐量，但尚未通過全片穩定 8x 驗證。

## 七 播放恢復與 EOF 的現有未提交變更

2026-12-04 工作目錄相對 HEAD 有以下既存修改。本次只檢查並記錄，沒有新增或調整這些程式；其修改日期與完整驗證結果不由 diff 推定。

| 檔案 | diff 可確認的改變 | 仍需驗證 |
| --- | --- | --- |
| `Services/MxfAudioProvider.cs` | 新增 `_endOfStream` 與 `MarkEndOfStream()`；EOF 後不再將 underrun 回報為需恢復的事件，允許尾端不滿完整緩衝區的資料就緒判斷 | 最後音訊是否完整、尾端補零與停止行為 |
| `Services/PlayerService.cs` | PCM 快取解碼達 EOF 後 flush 並回呼標記；影像 stall 與恢復改成呼叫 `EnsureVideoDecoderNearCurrentFrame()`；向前的就緒門檻限制在剩餘 frame 數內 | 長時間 8x、接近 EOF、最末張 frame、聲音同步及反向播放回歸 |
| `Services/Direct3D11FrameRenderer.cs` | 建立裝置的功能等級陣列改為 `null!` | 實際硬體建立與顯示行為 |

前兩項與尾端等待、重啟解碼問題相關，但沒有新的長測結果可據此宣告問題已解決。

## 八 2026 年 11 月 9 日建置錯誤修正

這次是編譯修正，沒有切換去交錯方法。

1. Visual Studio 畫面曾出現信任服務錯誤，專案資料夾已列在信任位置；畫面不足以定位服務異常原因。
2. 實際建置發現 `Direct3D11FrameRenderer.cs` 第 47 行多出 `7`，造成 CS1003。
3. 移除 `7` 後出現 CS1503、CS1615：呼叫仍缺少 `FeatureLevel[]` 參數。
4. 核對本機 Vortice.Direct3D11 3.8.3 的方法簽章，補上使用預設功能等級的 `null!`。

最終呼叫：

```csharp
D3D11CreateDevice(IntPtr.Zero, DriverType.Hardware,
    DeviceCreationFlags.BgraSupport, null!,
    out _device, out _, out _context).CheckError();
```

相對目前 HEAD，原本已提交的呼叫曾明確指定 `Level_11_0`、`Level_10_1`、`Level_10_0`；目前工作檔改為預設功能等級。因此，修正不只是移除字元，也改變了功能等級清單的傳入方式。

當時執行：

```powershell
dotnet build .\MxfPlayer.csproj --no-restore -c Debug -p:Platform=x64
```

結果為建置成功、0 個錯誤、2 個既有 CS8602 警告，位於 `MainForm.cs` 的 2706 與 2722 行；`git diff --check` 通過。該次未測實際播放。本次文件整理沒有重新執行建置。

## 九 目前待完成項目

| 項目 | 目前狀態 | 下一次應記錄的內容 |
| --- | --- | --- |
| 最終 filter 選擇 | 仍使用 YADIF，未確認新的替換方案 | 同時間碼下的靜態及動態判斷，明確記下接受或拒絕原因 |
| GPU Field Blend | 有獨立實驗與短測數據，長測未通過 | 固定來源、視窗大小、GPU、輸入路徑與版本後重新測量 |
| EOF 與 stall 修正 | 工作目錄有修改，尚無本紀錄可確認的長測驗收 | 全片跑完、抵達最後 frame、音訊結尾與停滯恢復 |
| 真實音訊品質 | GPU 長測為靜音狀態 | 實際聆聽、影音同步、是否斷音及爆音 |
| 持續 8x | 不能只依一分鐘結果判定通過 | 完整片長，必要時多輪或多小時；記錄倍率、連續快取範圍、停滯與記憶體 |

往後每次實驗應記下：日期、分支與 commit、未提交修改、來源與時間碼、filter 精確參數、硬體及顯示尺寸、測試時長、靜態與動態觀察、音訊狀態、效能數據、輸出位置，以及是否正式套用。

## 十 實驗資料位置

以下為本機資料；`obj` 屬建置暫存區，清理時可能消失，並非永久封存。

| 資料 | 位置 |
| --- | --- |
| 字幕與 Blend 比較、GPU 長測文字紀錄 | `C:\Users\coco\.codex\visualizations\2026\10\16\01a142a2-12b6-7033-ad74-28ed0aa51b23\hat-filter-comparison` |
| `00:29:33;13` 比較 | `C:\Users\coco\.codex\visualizations\2026\11\03\01a1a099-a1f0-7700-9577-8a0fbfe9e062\tc-00293313` |
| `00:44:19;20` 與 Decomb 比較 | `C:\Users\coco\.codex\visualizations\2026\11\03\01a1a099-a1f0-7700-9577-8a0fbfe9e062\tc-00441920` |
| HandBrake 同步比較影片 | 上述資料夾內的 `handbrake-decomb-comparison.mp4` |
| Decomb 預覽 | 上述資料夾內的 `decomb-default-preview.mp4` |
| GPU Blend 獨立程式、截圖、短測 JSON | `C:\Users\coco\projects\MxfPlayer\MxfPlayer\obj\GpuFieldBlendTest` |

歷史比較依先前實驗紀錄整理；當次效能數據保留原測試條件。2026-12-04 另外核對了目前 filter、Git 歷史與未提交 diff、三份短測 JSON、長測文字檔及 Field Blend 參數檔。
