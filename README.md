# Sportify-lycires

## Spotify 三行歌詞

給 Windows 桌面版 Spotify 的透明置頂歌詞。三行白字帶有柔和陰影，繁體中文優先使用 Noto Sans TC，電腦未安裝時使用微軟正黑體。換句時，下一句會往上滑到中央並放大，唱過的一句則縮小移到上方。開啟 Windows 的減少動畫設定時，歌詞會直接切換。

![三行歌詞浮窗的實際預覽，中央為正在唱的一句](./preview.png)

## 開始使用

1. 下載並雙擊 [SpotifyLyrics.exe](https://github.com/Apoke0524/Sportify-lycires/raw/refs/heads/main/SpotifyLyrics.exe)。
2. 在這台電腦的 Spotify 桌面版播放歌曲。找到同步歌詞後，三行文字會出現在螢幕下方，並隨暫停、續播與拖動播放進度更新。
3. **按住任一行歌詞，直接拖到想放的位置。** 拖曳時，浮窗後方的桌面會變模糊，細框會標出完整範圍。放手後恢復透明，並記住新位置。若 Windows 關閉透明效果或啟用高對比，拖曳時會以底色和邊框標示範圍。

平常歌詞周圍的透明區域可以點穿。若連文字也想點穿，請在工作列通知區右鍵點選綠底三行白線圖示，勾選「鎖定位置（滑鼠完全穿透）」。取消勾選即可再次拖曳。沒有播放歌曲時，選「預覽三行歌詞（8 秒）」也能試看換行、調整位置。

通知區選單可還原預設位置或結束程式。找不到同步歌詞時，浮窗會清空，查詢狀態可在選單頂端查看。

## 跟隨 Spotify 啟閉

第一次開啟歌詞工具，在通知區選單勾選「跟隨 Spotify 啟閉」。以後照常從原來的 Spotify 圖示啟動，歌詞浮窗會自動開啟。當 Spotify 桌面程式結束時，浮窗也會退出。若 Spotify 把右上角的 × 設成縮到通知區，請用 Spotify 的「結束」完整退出。

這個選項會將工具與輕量偵測程式安裝到 `%LOCALAPPDATA%\SportifyLyrics\bin`，並在目前使用者的 Windows 登入啟動項目加入「Spotify 三行歌詞」。平時由偵測程式等候 Spotify，歌詞浮窗只在需要時執行。取消勾選即可停止偵測並移除登入啟動項目。如果只是從歌詞選單按「結束」，下一次開啟 Spotify 時仍會自動跟隨。

## 播放與歌詞來源

適用於 Windows 10 1809 以上或 Windows 11，需有 .NET Framework 4.8。程式從 Windows 的媒體工作階段讀取本機 Spotify 桌面版提供的播放進度，使用時無須另外登入。[Windows 媒體工作階段文件](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession)

**歌詞從哪裡來？** 工具把曲名、演出者，以及可取得的專輯和曲長送到 LRCLIB 查詢，並核對歌曲版本。比對成功後，會取得每一句都附有開始時間的 LRC 歌詞，並在記憶體中暫存。如果只找到沒有時間標記的歌詞，浮窗會留白。[LRCLIB API 文件](https://lrclib.net/docs)

**怎麼知道該換句？** 假設一句標記為 `[00:18.40]`，下一句為 `[00:23.10]`。播放到第 20 秒時，中央顯示 18.40 秒那句。正常速度播放再過 3.10 秒，下一句就會移到中央。暫停會停止換句計時，快轉或倒轉時，工具會依 Windows 回報的新位置重新對應歌詞。

兩句之間只排定下一個歌詞時間點，動畫結束後就停止更新畫面。程式另會定時核對播放狀態，以補回遺漏的事件。

## 從原始碼建置

在 Windows 安裝 .NET Framework 4.8 Developer Pack、Windows SDK 10.0.17763 或更新版本，以及 Visual Studio 或 Build Tools 的「使用 C++ 的桌面開發」工作負載（MSVC x86/x64）。在專案資料夾執行以下 PowerShell 指令。輸出為單一 `SpotifyLyrics.exe`，已內嵌啟閉偵測程式。

```powershell
.\build.ps1
```
