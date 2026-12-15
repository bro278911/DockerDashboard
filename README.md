# Docker Dashboard

Windows WPF 桌面工具，用於集中管理多個 Docker Compose 專案。支援一鍵啟動/停止所有服務、即時日誌串流、Git 分支切換與系統匣常駐。

## 功能

- **多專案管理**：匯入多個含有 `docker-compose.yml` 的資料夾，集中檢視所有服務狀態
- **批次操作**：一鍵並行啟動 / 停止；強制重建（`--no-cache`）所有 image 後依序啟動
- **單一服務控制**：針對個別服務執行啟動、停止、快速重啟（`docker compose restart`）、重建重啟（`up -d --build`）
- **即時日誌**：串流顯示容器輸出，支援關鍵字過濾與匯出
- **Git 整合**：顯示目前分支與 dirty 狀態，支援圖形化切換本地/遠端分支
- **容器監控**：定期輪詢容器狀態，崩潰時以系統匣氣球提示通知
- **自動監控重建**：監聽原始碼變動，自動重新 build image 並重啟容器（可針對單一服務開關）
- **Docker 修復工具**：一鍵清除懸空 image、未使用 image/volume，或執行完整系統清除
- **系統匣常駐**：最小化後縮入系統匣，雙擊還原視窗

## 系統需求

| 項目 | 版本 |
|------|------|
| OS | Windows 10 / 11 (x64) |
| Runtime | .NET 10 Desktop Runtime |
| Docker | Docker Desktop（含 Docker Compose v2）或 Docker Engine + Compose Plugin |
| Git | 選用，啟用 Git 整合功能時需要 |

## 快速開始

### 直接執行（無需安裝）

1. 前往 [Releases](../../releases) 下載最新版 `DockerDashboard.exe`
2. 確認 Docker Desktop 已啟動
3. 執行 `DockerDashboard.exe`

### 從原始碼建置

```bash
git clone <repo-url>
cd src/DockerDashboard
dotnet publish -c Release -r win-x64 --self-contained false -o ../../publish
```

## 使用方式

1. 啟動程式後，點擊工具列的「匯入資料夾」按鈕
2. 選擇一個或多個含有 `docker-compose.yml` 的專案根目錄
3. 左側樹狀清單顯示所有專案與服務，右側顯示即時日誌
4. 使用頂部按鈕批次操作，或右鍵選單針對個別服務操作

### 操作說明

| 操作 | 說明 |
|------|------|
| 全部啟動 | `docker compose up -d`，並行執行所有專案 |
| 全部停止 | `docker compose down`，並行執行所有專案 |
| 重建啟動 | `docker compose build --no-cache` + `up -d`，強制從頭重建所有 image（循序執行，耗時較長）|
| 重啟（快速） | `docker compose restart`，只重啟 process，不重建 image |
| 重建重啟 | `docker compose up -d --build --no-deps`，重新 build image 後重啟（改動程式碼後使用）|

### 自動監控重建（Auto Watch & Rebuild）

對指定服務啟用後，`WatchRebuildService` 會監聽該服務的工作目錄（使用 `FileSystemWatcher`），偵測到原始碼異動時自動觸發 `docker compose up -d --build --no-deps`。

- **防抖延遲**：預設 2 秒（可在設定中調整），連續變動只觸發一次重建
- **跳過目錄**：`.git`、`bin`、`obj`、`node_modules` 的異動不觸發
- **全域開關**：設定視窗 → 「Auto Watch & Rebuild」ToggleButton（需先開啟才能生效）
- **個別服務**：主畫面服務列右側 Watch 圖示按鈕（或右鍵選單）獨立開關每個服務
- **持久化**：啟用清單（`WatchEnabledServiceKeys`）和防抖秒數（`WatchDebounceSeconds`）儲存於 `settings.json`
- **啟動平行度**：可於設定調整「全部啟動平行度」（1–8，建議 2–4）以平衡速度與資源競爭

### Docker 修復工具

透過工具列按鈕開啟，提供下列清除操作（可複選）：

| 操作 | 指令 | 風險等級 |
|------|------|----------|
| 清除懸空 Image | `docker image prune -f` | 低 |
| 清除所有未使用 Image | `docker image prune -af` | 中 |
| 清除未使用 Volume | `docker volume prune -f` | 中（注意資料遺失）|
| 完整系統清除 | `docker system prune -af --volumes` | 高 |

## CLI

`dd.exe` 讓你在命令列操作「已開啟」的 Docker Dashboard（後端服務與前端專案皆可）。指令實際在 GUI 內執行，畫面、狀態列與日誌會同步反映；`dd.exe` 本身只負責送出參數、印出結果並以對應的 exit code 結束。

與 GUI 會跳確認框的情況不同，CLI 遇到衝突不會跳框，而是拒絕（exit code 2）並列出原因與建議指令。

### 指令

| 指令 | 說明 |
|------|------|
| `dd status` | 顯示專案、服務、前端與進行中的操作 |
| `dd up <專案>` / `dd up --all` | 啟動專案（或全部） |
| `dd down <專案>` / `dd down --all` | 停止專案（或全部） |
| `dd service start\|stop\|restart\|rebuild\|apply <服務>` | 操作單一服務，服務寫法為 `<專案>/<服務>` |
| `dd pull <專案>` | Pull 後端專案 |
| `dd branch <專案> <分支>` | 切換後端專案分支 |
| `dd env <專案> <環境>` | 切換專案環境（Development／Stage） |
| `dd frontend start <前端>` | 啟動前端 dev server |
| `dd frontend stop <前端>` | 停止前端 dev server |
| `dd frontend pull <前端>` | Pull 前端專案 |
| `dd frontend branch <前端> <分支>` | 切換前端專案分支 |
| `dd import <路徑>` | 匯入後端專案資料夾（須為絕對路徑；已匯入視為成功） |
| `dd remove <專案>` | 移除已匯入的後端專案（會先停止執行中的服務） |
| `dd frontend import <路徑> --internal\|--external` | 匯入前端專案，須指定內部或外部組 |
| `dd frontend remove <前端>` | 移除已匯入的前端專案（dev server 執行中會被拒絕） |
| `dd lease take [--wait]` | 佔用環境；`--wait` 在被佔用時排隊等候 |
| `dd lease release` | 釋放佔用 |
| `dd lease status` | 顯示目前佔用者與排隊情形 |
| `dd cancel` | 取消 GUI 進行中的後端操作 |
| `dd help` | 顯示說明 |

旗標：

| 旗標 | 用途 | 適用指令 |
|------|------|----------|
| `--json` | 以 JSON 輸出 | 所有指令 |
| `--all` | 對全部專案執行 | `up`、`down` |
| `--stop-conflicts` | 自動停止佔用 Port 的服務 | `up`、`service start／restart／rebuild／apply`、`env` |
| `--exit-fastdev` | 允許離開 Fast Dev | `down`、`service rebuild` |
| `--allow-dirty` | 允許有未提交變更時切換分支 | `branch`、`frontend branch` |
| `--restart` | 切換環境後立即重啟 | `env` |
| `--replace` | 停掉同組已在跑的前端再啟動 | `frontend start` |
| `--allow-running` | 允許 dev server 執行中時操作 | `frontend pull`、`frontend branch` |
| `--wait` | 被佔用時排隊等候 | `lease take` |
| `--internal` / `--external` | 前端歸入內部組／外部組（擇一） | `frontend import` |

### 佔用（多人或多個 AI 同時用 dd 時）

同一台機器上可能有多個 shell 或 AI 工具同時下 `dd`。佔用讓它們輪流操作，避免互相切換分支、重啟服務。

- 先設定環境變數 `DD_OWNER` 作為身分（例如 `$env:DD_OWNER = "alice"`）；`lease take`、`lease release` 沒設會回 exit code 64。
- 全機同一時間只有一位佔用者，其餘排隊（先到先得）。佔用 2 小時後自動交棒給排隊的下一位；持有者每下一次寫入指令就重新計時 2 小時。
- 有人佔用時，其他身分下寫入指令（`up`、`down`、`service`、`pull`、`branch`、`env`、`frontend start／stop／pull／branch／import／remove`、`import`、`remove`、`cancel`）會被拒絕（exit code 2），輸出會寫明佔用者與到期時間。`status`、`lease` 與 `help` 不受限；GUI 上的取消按鈕也不受限。
- 沒有人佔用時，任何人（含沒設 `DD_OWNER`）都可以直接下寫入指令。
- 佔用只存在記憶體，重開 Docker Dashboard 即清空。GUI 上的操作不受佔用限制；主視窗會顯示目前佔用者，可手動「強制解除」。

範例（身分 `alice`）：

```powershell
$env:DD_OWNER = "alice"
dd lease take                 # 取得佔用，輸出到期時間
dd branch my-api feature/x    # 佔用期間可操作；別人下寫入指令會被拒絕
dd up my-api
dd lease release              # 用完釋放，排隊的人接手
```

若環境已被他人佔用，想排隊等候：

```powershell
dd lease take --wait          # 卡住直到輪到自己；按 Ctrl+C 即離開排隊
```

### exit code

| 碼 | 意義 |
|----|------|
| 0 | 成功 |
| 1 | 已執行但失敗，或被取消 |
| 2 | 因衝突被拒絕（輸出含原因與建議指令） |
| 3 | 連不上 Docker Dashboard（未開啟） |
| 64 | 用法錯誤 |

### PATH 設定

`dd.exe` 隨 Docker Dashboard 一併安裝，位於 `%LOCALAPPDATA%\DockerDashboard\current\`（與 `DockerDashboard.exe` 同一資料夾）。把該資料夾加入使用者的 `PATH` 後，即可在任何 shell 直接執行 `dd`；程式不會自動修改 `PATH`。

> 尚未驗證：首個含 `dd.exe` 的版本實際安裝後，`dd.exe` 是否出現在上述資料夾。

### 限制

- Docker Dashboard 必須已開啟；沒開時 `dd` 回 exit code 3，也不會代為啟動。
- GUI 卡住或正在關閉時，`dd` 等 5 秒沒被受理就回 exit code 3。
- `dd` 會等操作跑完才返回。等待中按 Ctrl+C 只中斷 `dd` 的連線，不會取消 GUI 的操作；要取消請用 `dd cancel`。
- 切到 Production、或以 Production 啟動，只能在畫面上操作，CLI 一律拒絕。
- 畫面上有對話框（例如設定視窗）開著時，指令會被拒絕，請先關閉對話框。
- 通道為 named pipe，僅限目前 Windows 使用者。

## 技術棧

- **框架**：.NET 10 WPF
- **MVVM**：CommunityToolkit.Mvvm
- **UI**：MaterialDesignThemes 5.x
- **YAML 解析**：YamlDotNet
- **DI**：Microsoft.Extensions.Hosting

## 專案結構

```
src/DockerDashboard/
├── Models/          # 資料模型（DockerProject, DockerService, ContainerInfo...）
├── ViewModels/      # MVVM ViewModel（MainViewModel）
├── Views/           # 額外視窗（SettingsWindow, BranchSelectorWindow）
├── Services/        # 業務邏輯（DockerCliService, GitService, ContainerMonitorService...）
├── Converters/      # WPF 值轉換器
└── Assets/          # 圖示資源

src/DockerDashboard.Cli/  # dd.exe（console 前端，只送出參數並印出回應）
```

## 設定

程式設定（匯入的資料夾清單、輪詢間隔、Compose 版本偏好、Docker 模式）自動儲存於：

```
%APPDATA%\DockerDashboard\settings.json
```

### Docker 模式

| 模式 | 說明 |
|------|------|
| Docker Desktop | 直接呼叫 `docker`（預設）|
| WSL2 | 透過 `wsl -d <distro>` 呼叫，需設定 Distro 名稱 |
