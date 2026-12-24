# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## 專案概覽

Windows WPF 桌面工具，集中管理多個 Docker Compose 專案。單一 C# 專案，無 solution 檔。

## 常用指令

```powershell
# 建置
dotnet build src/DockerDashboard

# 執行（開發用）
dotnet run --project src/DockerDashboard

# 發布（自包含，win-x64）
dotnet publish src/DockerDashboard -c Release -r win-x64 --self-contained false -o publish

# 格式化
dotnet format src/DockerDashboard
```

## 架構

### 技術棧

- .NET 10 WPF，`net10.0-windows`
- MVVM：CommunityToolkit.Mvvm（`[ObservableProperty]`、`[RelayCommand]`）
- UI：MaterialDesignThemes 5.x
- DI：Microsoft.Extensions.DependencyInjection（所有服務均為 Singleton）
- YAML 解析：YamlDotNet（ComposeFileScanner fallback 用）

### DI 設定（`App.xaml.cs`）

所有服務、ViewModel、MainWindow 均在啟動時注入為 Singleton。`DockerCliService` 同時以具體型別和介面 `IDockerCliService` 註冊（方便測試替換）。

### 核心資料流

```
MainWindow
  └── MainViewModel（唯一 ViewModel）
        ├── IDockerCliService  → 包裝 docker/docker-compose CLI 呼叫
        ├── IGitService        → 包裝 git CLI 呼叫
        ├── ComposeFileScanner → 掃描資料夾尋找 compose 檔
        ├── SettingsService    → 讀寫 %APPDATA%\DockerDashboard\settings.json
        └── ContainerMonitorService → 雙迴圈監控（PeriodicTimer + docker events stream）
```

### ComposeFileScanner 掃描策略

1. **優先**：執行 `docker compose config --format json` 解析（支援變數展開、merge key、多檔合併）
2. **Fallback**：Docker CLI 不可用時改用 YamlDotNet 手動解析 YAML

掃描時自動跳過 `obj/`、`bin/`、`node_modules/`、`.git/`、`packages/` 目錄。  
支援的 compose 檔名：`docker-compose.yml/yaml`、`compose.yml/yaml`，並自動合併同目錄的 `override` 和 `build` 變體。

### ContainerMonitorService 雙迴圈

- **MonitorLoop**：定期輪詢 `docker ps` 更新狀態。間隔為 `CurrentPollInterval`：事件串流健康且上次查詢成功時是 `max(設定值, 30 秒)`（`EventDrivenPollFloor`），串流斷線或 `docker ps` 失敗時回到設定值；狀態轉變會喚醒等待中的輪詢。失敗狀態只有「失敗之後才發出」的成功查詢能清除
- **EventsLoop**：串流 `docker events` 即時偵測容器狀態變化（start/stop/die/kill 等），收到事件後觸發 `ForceRefreshAsync`。串流讀到第一行、或啟動後 5 秒未斷（`EventsHealthyAfter`）才算健康，結束時設回不健康
- 定期輪詢拉長後，會新增服務到畫面的流程（如 `AddProjectFromFolderAsync`）要自己補一次 `ForceRefreshAsync`，不能等下一輪輪詢

容器崩潰偵測：比對前後快照，若 `Running → Exited/Dead` 則觸發 `ContainerCrashed` 事件，MainViewModel 透過系統匣氣球通知使用者。

### Docker 模式

`IDockerCliService` 支援兩種執行模式（在 `AppSettings.DockerMode` 設定）：
- `DockerMode.DockerDesktop`：直接呼叫 `docker`
- `DockerMode.Wsl2`：透過 `wsl -d <distro> docker` 呼叫

### 容器狀態比對（`MainViewModel.OnContainersUpdated`）

三種比對策略（依序）：
1. 比對 `ContainerName`（`container_name:` 欄位）
2. 比對 docker compose label `com.docker.compose.service=<name>`
3. 比對容器名稱與 service 名稱

### 日誌管理

- 上限 5000 行；超過時保留後 4500 行（捨棄最舊 500 行）
- 支援關鍵字即時過濾（`ICollectionView.Filter`）
- 可匯出為 `.txt`/`.log` 檔

### 設定持久化

`%APPDATA%\DockerDashboard\settings.json`，由 `SettingsService` 以 JSON 讀寫，包含：匯入的資料夾清單、最近移除的資料夾（最多 10 筆）、輪詢間隔、Docker 模式、WSL2 Distro 名稱。

### 專案環境（ASPNETCORE_ENVIRONMENT）

每個專案可在右鍵「環境」切換 Development／Stage／Production（`AppSettings.ProjectEnvironments`，缺項 = Development；`AllowProductionEnvironment` 預設關，關閉時不列 Production、載入時已存的 Production 回落 Development）。可選項目由 `ProjectEnvironment.DetectAvailable` 掃各 csproj 目錄的 `appsettings.<Env>.json` 決定（背景執行緒）。

- `FastDevComposeGenerator.ServiceOverrideBlock` 依環境寫 `ASPNETCORE_ENVIRONMENT`；非 Development 且有憑證時另寫 `AZURE_TENANT_ID/CLIENT_ID/CLIENT_SECRET`（`$` 跳脫成 `$$`）。所有環境另寫 `DOTNET_gcServer=0`（Workstation GC，降低本機多服務的記憶體）。
- 憑證由 `EnvironmentCredentialResolver` 讀服務自己的 `appsettings.<Env>.json` 的 `AppRegistration`，缺欄位時退到同目錄其他服務（AuthenticationBackend 優先）。找不到只記警告、不寫 AZURE_*。憑證值不得進日誌：compose 輸出經 `RedactSecrets` 遮蔽。
- 切到 Production 與以 Production 啟動（`StartServicesAsync` 非 exitFastDev）都走 `ConfirmProductionEnvironment` 二次確認，批次啟動（`StartServicesByDirectoryAsync`）的確認在 Port 衝突停止服務之前、整批只問一次；熱重載與離開 Fast Dev 不重問。`AllowProductionEnvironment` 關閉時直接拒絕切到 Production。環境只影響 Fast Dev 的 .NET 服務，切換後需重啟（重建容器）才生效，由使用者決定是否立刻重啟。
- 「待重啟」標示（`EnvironmentPendingRestart`）由 `RefreshEnvironmentPending` 計算：專案內任一在跑的 Fast Dev 服務，其 `AppliedEnvironment`（容器實際套用的環境，啟動成功時寫入 `AppSettings.AppliedEnvironments`，缺項 = Development）不等於專案選定環境即為待重啟，所以跨目錄分批重啟、重開 App 後都能正確判斷。
- Fast Dev 啟動失敗／取消的回滾（`RollbackFastDevAsync`）依容器實際狀態校正：容器 image 為 `<服務>:fastdev` 保留（或還原）旗標與設定，否則清除；查不到容器或取不到清單才沿用整批還原。
- 批次操作遇取消（`_lastOperationCancelled`）即停止處理後續目錄；可選環境掃描以 `EnvironmentScanVersion` 與 allow 旗標丟棄過期結果。
- 注意：Stage 首次使用要實測 AuthenticationBackend（未驗證其 Stage 設定能在本機容器啟動）；注入的服務主體需有對應 Blob／Key Vault 權限；本機容器會共用同環境的 Data Protection key ring（可能與雲端實例互相影響）。

### CLI 控制（dd.exe）

`src/DockerDashboard.Cli`（assembly 名 `dd`）是薄的 console 前端，透過 named pipe 控制執行中的 GUI；發布時與主程式同進 `publish/`，隨 Velopack 一起安裝更新（release.yml 與 `scripts/release.ps1` 各有一步 CLI publish，CI 另跑 CLI build，因為測試專案不參考它）。

- **pipe 名稱**：`CliPipe.DefaultName` = `"DockerDashboard.cli.<使用者 SID>.<登入 session ID>"`（同一使用者多個 RDP session 互不干擾），伺服器與用戶端都用 `PipeOptions.CurrentUserOnly`。`CliPipe.cs` 同時編進 `dd.exe`，只能用 BCL，不得引用主專案其他型別。
- **`dd.exe` 不解析指令**：只把 argv 原樣送出、印出回應、以回應的 exit code 結束；解析（`CliCommandParser`）、目標解析（`CliTargetResolver`）與說明文字（`dd help`）都在 GUI 端，避免兩邊版本不同造成解析不一致。連不上 pipe 一律 exit code 3。伺服器收到合法請求先回一行 `{"accepted":true}` 再呼叫 handler；`dd` 送出後 5 秒內沒收到受理也回 3（GUI 卡住或正在關閉），受理後不限時。
- **`CliScope`**：以 `AsyncLocal<CliContext?>` 標記「這條呼叫鏈來自 CLI」，GUI 來源為 null；不用 `MainViewModel` 上的欄位，因為前端指令不經後端忙碌鎖，GUI 與 CLI 的操作可以交錯。`CliContext` 收集該次指令的拒絕、逐項結果與建議，最後轉成 `CliResponse`。要讓後續工作以 GUI 來源執行用 `CliScope.Suppress()`。
- **慣例：新增會跳框的確認點必須經 `MainViewModel.ConfirmOrReject(conflict, message, requiredFlag, askGui, fixes)`**。GUI 來源執行 `askGui`（照舊跳框）；CLI 來源帶 `requiredFlag` 即放行，否則記下拒絕與建議、回 false，不跳框。直接呼叫 `MessageBox.Show` 而不經它，CLI 路徑經過時 GUI 會卡在對話框等人按。
- exit code 見 `CliExitCode`：0 成功、1 失敗或被取消、2 因衝突被拒絕、3 連不上 GUI、64 用法錯誤。
- 主視窗被模態對話框擋住時（`IsModalDialogOpen`）除 `help` 外的 CLI 指令（含 `status`）直接拒絕。例外：`lease take|release|status` 與佔用檢查在 Dispatcher 之外處理（`App.RouteCliAsync`），不受對話框與忙碌檢查影響。
- **佔用（`CliLease`）**：全機單一持有者＋FIFO 排隊，只存記憶體（重開 GUI 即清空）。取得／續約都把到期時間重設為 `Duration`（2 小時），逾時由計時器自動交棒給佇列下一位；同一 owner 重複排隊共用一筆佇列項目。所有狀態由單一 lock 保護。GUI 操作不受佔用限制，主視窗顯示佔用狀態並可「強制解除」（`MainViewModel.ForceReleaseCliLease`，會先確認，`CliLease.ForceRelease(expectedOwner)` 只在持有者仍是確認時看到的那位才解除）。lease 操作（`TryTake`／`TakeWaitAsync`／`Release`）一律回傳鎖內判定當下的持有者，路由層不得再另讀 `Snapshot()`（會與釋放／到期競態）。
- **身分**：`dd.exe` 讀環境變數 `DD_OWNER` 放進請求 JSON 的 `owner` 欄位（空值不寫入）；伺服器端 `owner` 必須是字串。`lease take|release` 未帶 owner 回 exit code 64；寫入指令未帶 owner 時，只有「無人佔用」才放行。
- **寫入指令 vs 不檢查**：需佔用檢查的清單是 `App.IsWriteCommand`（up／down／service *／pull／branch／env／frontend start|stop|pull|branch|import|remove／import／remove／cancel）；`status`、`help`、`lease *` 不檢查。`cancel` 列入是為了不讓非持有者中斷持有者的操作（GUI 的取消不受限）。持有者本人通過檢查時順便續約；被他人佔用回 exit code 2（`CliLeaseReport.HeldByOther`）。新增寫入類 `CliCommandKind` 必須加進該清單。
- **斷線偵測**：`CliServer` 在請求行之後起背景讀取，用戶端送完請求行後**不得再送任何資料**——伺服器讀到任何結果（EOF、例外或資料）都視為斷線並取消 handler 的 `CancellationToken`，讓 `lease take --wait` 的排隊項目出隊。此為通訊協定假設，改 `dd.exe` 傳輸時不可破壞。
- **匯入／移除**：`dd import <路徑>` 與 `dd frontend import` 的路徑須為絕對路徑（GUI 工作目錄是 %LOCALAPPDATA%，相對路徑回 64），無法取得資料夾名稱（如 `C:\`）也回 64；路徑正規化後以 OrdinalIgnoreCase 比對既有 `FolderPath`，已匯入視為 ok；成功後自 recent 清單移除並存設定。`dd remove <專案>` 忙碌時拒絕（`RemoveProjectAsync` 忙碌會靜默返回）、會先停在跑的服務。`dd frontend import <路徑> --internal|--external` 須且僅能指定一個組別旗標，不跳 `FrontendProjectDialog`；資料夾不存在、同名專案（拒絕）、無 `package.json` 都不跳框直接失敗／拒絕。`dd frontend remove <前端>` 在 dev server 執行中或專案忙碌時拒絕。
- **`CliLease.Changed`**：不帶狀態，且可能在任意執行緒（含計時器執行緒）於鎖外觸發；訂閱端須重讀 `Snapshot()` 並回 Dispatcher 更新 UI（參考 `MainViewModel.OnCliLeaseChanged`）。

## 重要慣例

- 停止類批次操作（AllDown/ProjectDown）與 PullAll 使用 `Task.WhenAll` 並行執行
- 所有啟動／套用最新 code／完整重建／離開 Fast Dev 一律走 `MainViewModel.StartServicesAsync(dir, scope)`：只 `up -d --build --no-deps` scope 內服務、override 含目錄內所有 Fast Dev 服務、非 .NET 服務照常 up；不要另寫整包 `up`。容器在跑的「重啟」是 `docker restart`，不經此流程
- 單服務啟動（非完整重建）會依 compose `depends_on` 遞迴帶起「未執行」的依賴（`ExpandDependencies`；已在跑的不動）；up 後若 scope 內容器被重建（ID 改變），會自動 `docker restart` 同目錄中在跑且直接／間接依賴它的服務（nginx 的 proxy_pass 寫死主機名，後端換 IP 後會 502），失敗只警告不回滾
- 批次／多目錄／多步驟流程（停止、多目錄啟動、離開 Fast Dev 迴圈、環境切換、手動重載）由最外層 `BeginHeldOperation()` 持鎖、`finally` 內 `EndHeldOperation()` 放鎖，並把持有中的 `CancellationTokenSource` 以 `heldCts` 參數往下傳給 `StartServicesAsync`／`RunOperationAsync`／`RunComposeBatchAsync`／`EnsureNoPortConflictAsync`／`ConfirmAndStopPortConflictsAsync`／`OnFastDevSolutionChangedAsync`；內層收到 `heldCts` 就不查忙碌、不搶鎖、不放鎖、不把 `IsOperating` 設回 false（否則熱重載補跑會在目錄之間插隊）。不得用 AsyncLocal 或旗標判斷擁有者。`StartServicesAsync` 未收到 `heldCts` 時自己從開頭持鎖到結束。確認框與設定存取的 await 必須在持鎖之後
- 熱重載遇操作進行中會記入 `_pendingReloadDirs`，操作結束（`OnIsOperatingChanged`）後補跑；Port 衝突在批次啟動開頭整批只問一次
- 日誌一律用 `docker compose logs -f`（restart 後不中斷）；不再使用 `docker logs -f`
- Views（`SettingsWindow`、`BranchSelectorWindow`）由 `MainViewModel` 直接實例化並呼叫 `ShowDialog()`，不透過 DI
- 所有 UI 更新須透過 `Application.Current?.Dispatcher.InvokeAsync` 回到 UI 執行緒
- `MainViewModel` 實作 `IDisposable`，關閉時清理日誌串流與監控服務
