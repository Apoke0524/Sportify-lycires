# Sportify-lycires

## Spotify 三行歌詞

給 Windows 桌面版 Spotify 的透明置頂歌詞。上一句在上方，正在唱的一句以較大的白字置中，下一句在下方。滑鼠可以直接穿過文字，繼續操作底下的工作視窗。

![三行歌詞浮窗的實際預覽，中央為正在唱的一句](./preview.png)

## 開始使用

1. 下載並雙擊 [SpotifyLyrics.exe](https://github.com/Apoke0524/Sportify-lycires/raw/refs/heads/main/SpotifyLyrics.exe)。
2. 在這台電腦的 Spotify 桌面版播放歌曲。找到同步歌詞後，三行文字會出現在螢幕下方，並隨暫停、續播與拖動播放進度更新。
3. 要移動歌詞，在工作列通知區展開隱藏圖示，右鍵點選綠底三行白線圖示，勾選「調整歌詞位置」。拖曳文字後，再點一次選項即可恢復滑鼠穿透。下次開啟會記住位置。

通知區選單也可以預覽三行歌詞、還原預設位置或結束程式。找不到同步歌詞時，浮窗會清空，查詢狀態可在選單頂端查看。

## 播放與歌詞來源

適用於 Windows 10 1809 以上或 Windows 11，需有 .NET Framework 4.8。程式從 Windows 的媒體工作階段讀取本機 Spotify 桌面版提供的播放進度，使用時無須另外登入。[Windows 媒體工作階段文件](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession)

查詢時會把曲名、演出者，以及可取得的專輯和曲長傳送給 LRCLIB。同步歌詞的可用性取決於該曲目版本是否有時間標記。已查到的歌詞會在程式開啟期間暫存於記憶體。[LRCLIB API 文件](https://lrclib.net/docs)

## 從原始碼建置

在 Windows 安裝 .NET Framework 4.8 Developer Pack 與 Windows SDK 10.0.17763 或更新版本後，在專案資料夾執行以下 PowerShell 指令。執行檔會輸出到專案根目錄。

```powershell
.\build.ps1
```
