# Implementation Plan 002: AI Agent Account Connection Config & Antigravity Usage Limit View (Backend Scope)

> **Repository**: `agent-workflow-orchestrator` (.NET 8 Backend)  
> **Feature ID**: `002-connect-agent-and-usage-limit-view`  
> **Architecture**: Pragmatic Clean Architecture + Vertical Slices (REPR Minimal APIs + CQRS + Result Pattern)  
> **Related Analysis**: [antigravity-usage-checking.md](../../analysis/001-antigravity-usage-checking.md/antigravity-usage-checking.md)  
> **Companion Frontend Plan**: `d:/agent-workflow-portal/docs/implementation/002-connect-agent-and-usage-limit-view.md`

---

## 1. Tổng Quan Yêu Cầu & Phạm Vi (Backend Scope)

### 1.1. Mục tiêu nghiệp vụ
Xây dựng hệ thống cấu hình kết nối tài khoản **AI Agent Provider** (`AgentConnectionConfig`) ở phía Backend (.NET), cho phép:
1. **Định nghĩa danh sách các loại AI Agent hỗ trợ trong hệ thống**:
   - `Antigravity` (Google Antigravity — **Hỗ trợ chi tiết & tích hợp thật ở Phase 002 này**)
   - `Claude` (Anthropic Claude Code / Claude — *Placeholder nghiên cứu sau*)
   - `Cursor` (Cursor AI — *Placeholder nghiên cứu sau*)
   - `GitHubCopilot` (GitHub Copilot — *Placeholder nghiên cứu sau*)
   - `Codex` (OpenAI Codex — *Placeholder nghiên cứu sau*)
2. **Ràng buộc Single-Active-Provider**:
   - Tại thời điểm hiện tại, hệ thống **chỉ cho phép kích hoạt / cấu hình 1 loại AI Agent duy nhất** (và chỉ `Antigravity` được mở khóa đầy đủ chức năng Test Connection & Usage Limit).
3. **Bảng / Entity `AgentConnectionConfig` & CRUD API**:
   - Thiết kế bảng `agent_connection_configs` (EF Core Entity Configuration + Repository) để thực hiện đầy đủ các thao tác **CRUD** cấu hình kết nối tài khoản AI Agent.
4. **Tính năng Test Connection (`POST /api/v1/agent-configs/test-connection` & `POST /api/v1/agent-configs/{id}/test-connection`)**:
   - Kiểm tra kết nối trực tiếp tới tài khoản Google Antigravity theo quy trình tại tài liệu phân tích `001-antigravity-usage-checking.md`:
     - Hỗ trợ tự động đọc token từ máy local (`state.vscdb` tại `%APPDATA%\Antigravity\User\globalStorage\state.vscdb`, hoặc thư mục CLI `~/.gemini/antigravity-cli/`, hoặc file JSON) **HOẶC** nhận `AccessToken` / `RefreshToken` truyền trực tiếp từ cấu hình.
     - Tự động kiểm tra hạn `AccessToken` (`expiry`), thực hiện đổi `RefreshToken` qua `https://oauth2.googleapis.com/token` nếu hết hạn/sắp hết hạn (`< 5 phút`), và cache lại `AccessToken` mới để tránh lỗi **Token Churn / Race Condition**.
     - Gọi `POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels` với header `User-Agent: antigravity/hub/2.24.0` và payload `{"project": "aicode-consumers"}` để xác nhận kết nối thành công.
5. **Tính năng Xem Usage Limit (`GET /api/v1/agent-configs/active/usage`)**:
   - Khi tài khoản AI Agent đã kết nối thành công (`ConnectionStatus == Connected`), cung cấp endpoint trả về danh sách hạn mức (`QuotaInfo`: phần trăm còn lại `RemainingFraction`, phần trăm hiển thị `RemainingPercentage`, cờ `IsExhausted`, thời gian làm mới `ResetTimeUtc`) của từng model để hiển thị trên màn hình **Overview Dashboard** của Frontend.

---

## 2. Kiến Trúc & Thiết Kế Chi Tiết Theo Từng Tầng (Layer-by-Layer Design)

```mermaid
flowchart LR
    subgraph ApiLayer["Orchestrator.Api (REPR Endpoints)"]
        ConfigEndpoints["AgentConfigEndpoints<br/>/api/v1/agent-configs"]
    end

    subgraph AppLayer["Orchestrator.Application (Vertical Slices)"]
        CrudSlices["CRUD Slices<br/>Get / Create / Update / Delete"]
        TestSlice["TestAgentConnectionCommand"]
        UsageSlice["GetActiveAgentUsageQuery"]
        Interfaces["IAgentConfigRepository<br/>IAgentProviderConnectionService"]
    end

    subgraph DomainLayer["Orchestrator.Domain"]
        Entity["AgentConnectionConfig (AggregateRoot)"]
        Enums["AiAgentProviderType<br/>AgentConnectionStatus<br/>CredentialSourceType"]
    end

    subgraph InfraLayer["Orchestrator.Infrastructure"]
        Repo["EF Core Table Mapping +<br/>InMemoryAgentConfigRepository"]
        AntigravitySvc["AntigravityUsageClient &<br/>LocalTokenExtractor"]
        ExtGoogle["oauth2.googleapis.com &<br/>cloudcode-pa.googleapis.com"]
    end

    ConfigEndpoints --> CrudSlices
    ConfigEndpoints --> TestSlice
    ConfigEndpoints --> UsageSlice
    CrudSlices --> Interfaces
    TestSlice --> Interfaces
    UsageSlice --> Interfaces
    Interfaces --> Entity
    Repo -.-> Interfaces
    AntigravitySvc -.-> Interfaces
    AntigravitySvc --> ExtGoogle
```

---

### 2.1. Tầng Domain (`src/Orchestrator.Domain/AgentConfigs/`)

Tạo file `src/Orchestrator.Domain/AgentConfigs/AgentConnectionConfig.cs`:

#### A. Enums & Value Objects
1. **`AiAgentProviderType`**:
   - `Antigravity = 1` *(Supported in Phase 002)*
   - `Claude = 2` *(Not supported yet)*
   - `Cursor = 3` *(Not supported yet)*
   - `GitHubCopilot = 4` *(Not supported yet)*
   - `Codex = 5` *(Not supported yet)*
2. **`CredentialSourceType`** (Chế độ lấy thông tin xác thực cho Antigravity):
   - `AutoLocalDetect = 1`: Tự động đọc từ SQLite `state.vscdb` hoặc CLI token file trên máy host.
   - `CustomLocalFile = 2`: Đọc từ đường dẫn file do người dùng chỉ định (`LocalCredentialPath`).
   - `ManualToken = 3`: Người dùng nhập trực tiếp `AccessToken` và/hoặc `RefreshToken` (+ `OAuthClientId`, `OAuthClientSecret`).
3. **`AgentConnectionStatus`**:
   - `Untested = 0`
   - `Connected = 1`
   - `Failed = 2`
   - `TokenExpired = 3`

#### B. Bảng / Aggregate Root `AgentConnectionConfig`
Kế thừa `AggregateRoot<Guid>`, ánh xạ tới bảng `agent_connection_configs`:

| Cột (Column / Property) | Kiểu dữ liệu (.NET / SQL) | Ràng buộc | Mô tả |
| :--- | :--- | :--- | :--- |
| `Id` | `Guid` (`uuid`) | `PK` | Khóa chính của bản ghi cấu hình |
| `DisplayName` | `string` (`varchar(120)`) | `NOT NULL` | Tên gợi nhớ (VD: `"My Personal Antigravity Pro"`) |
| `ProviderType` | `AiAgentProviderType` (`varchar(40)`) | `NOT NULL, UNIQUE (active)` | Loại AI Agent (`Antigravity`, `Claude`, `Cursor`, `GitHubCopilot`, `Codex`) |
| `CredentialSource` | `CredentialSourceType` (`varchar(40)`) | `NOT NULL` | Nguồn lấy token (`AutoLocalDetect`, `CustomLocalFile`, `ManualToken`) |
| `LocalCredentialPath` | `string?` (`varchar(500)`) | `NULL` | Đường dẫn tùy chỉnh tới `state.vscdb` hoặc file JSON credentials |
| `AccessToken` | `string?` (`text`) | `NULL` | OAuth Bearer token (`ya29...`) đang được cache hoặc nhập tay |
| `RefreshToken` | `string?` (`text`) | `NULL` | OAuth Refresh token (`1//...`) dùng để tự động cấp mới `AccessToken` |
| `AccessTokenExpiryUtc` | `DateTimeOffset?` (`timestamptz`) | `NULL` | Thời điểm hết hạn của `AccessToken` hiện tại |
| `OAuthClientId` | `string?` (`varchar(255)`) | `NULL` | Client ID dùng khi đổi `refresh_token` |
| `OAuthClientSecret` | `string?` (`varchar(255)`) | `NULL` | Client Secret dùng khi đổi `refresh_token` |
| `GcpProjectId` | `string` (`varchar(120)`) | `NOT NULL`, Default: `"aicode-consumers"` | Project gửi lên `cloudcode-pa.googleapis.com` (`"aicode-consumers"`) |
| `UserAgentHeader` | `string` (`varchar(120)`) | `NOT NULL`, Default: `"antigravity/hub/2.24.0"` | Header `User-Agent` bắt buộc khi gọi Cloud Code API |
| `ConnectionStatus` | `AgentConnectionStatus` (`varchar(30)`) | `NOT NULL` | Trạng thái kết nối (`Untested`, `Connected`, `Failed`) |
| `LastTestedAtUtc` | `DateTimeOffset?` (`timestamptz`) | `NULL` | Thời điểm bấm Test Connection gần nhất |
| `LastErrorMessage` | `string?` (`varchar(1000)`) | `NULL` | Thông báo lỗi chi tiết nếu kết nối thất bại |
| `IsActive` | `bool` (`boolean`) | `NOT NULL` | Cờ đánh dấu config đang được sử dụng (chỉ 1 config active tại 1 thời điểm) |
| `CreatedAtUtc` | `DateTimeOffset` (`timestamptz`) | `NOT NULL` | Thời điểm tạo |
| `UpdatedAtUtc` | `DateTimeOffset?` (`timestamptz`) | `NULL` | Thời điểm cập nhật gần nhất |

#### C. Domain Invariants & Business Rules (`AgentConfigErrors`)
- **`UnsupportedProvider`**: Nếu `ProviderType != AiAgentProviderType.Antigravity`, trả về lỗi `Error.Validation("AgentConfigs.UnsupportedProvider", $"Provider '{provider}' is not supported yet. Only 'Antigravity' is supported in this release.")`.
- **`SingleActiveConfigLimit`**: Hệ thống chỉ cho phép tồn tại tối đa 1 cấu hình AI Agent đang active (hoặc tự động ghi đè/chặn tạo mới khi đã có config tồn tại trừ khi xóa hoặc update config hiện tại).
- **Domain Methods**:
  - `AgentConnectionConfig.Create(...)`: Kiểm tra `ProviderType == Antigravity`, chuẩn hóa `GcpProjectId = "aicode-consumers"` và `UserAgentHeader = "antigravity/hub/2.24.0"` nếu để trống.
  - `UpdateDetails(...)`: Cập nhật cấu hình; nếu thông tin xác thực thay đổi thì reset `ConnectionStatus = Untested`.
  - `MarkConnectionTested(bool isSuccess, string? errorMessage, string? refreshedAccessToken, DateTimeOffset? newExpiryUtc)`: Cập nhật trạng thái sau khi bấm nút **Test Connection** hoặc sau khi refresh token thành công.

---

### 2.2. Tầng Application (`src/Orchestrator.Application/Features/AgentConfigs/`)

#### A. Interfaces (`src/Orchestrator.Application/Common/Interfaces/`)
1. Mở rộng `IRepositories.cs` với **`IAgentConfigRepository`**:
   ```csharp
   public interface IAgentConfigRepository
   {
       Task<IReadOnlyList<AgentConnectionConfig>> ListAsync(CancellationToken ct = default);
       Task<AgentConnectionConfig?> GetByIdAsync(Guid id, CancellationToken ct = default);
       Task<AgentConnectionConfig?> GetActiveAsync(CancellationToken ct = default);
       Task AddAsync(AgentConnectionConfig config, CancellationToken ct = default);
       Task UpdateAsync(AgentConnectionConfig config, CancellationToken ct = default);
       Task DeleteAsync(AgentConnectionConfig config, CancellationToken ct = default);
   }
   ```
2. Tạo `IAgentUsageProviderService.cs`:
   ```csharp
   public sealed record AgentModelQuotaDto(
       string ModelId,
       string DisplayName,
       double RemainingFraction,      // 0.0 -> 1.0 (Tuân thủ quy tắc Proto3: nếu thiếu trường này thì mặc định = 0.0)
       int RemainingPercentage,       // 0 -> 100
       bool IsExhausted,              // true nếu RemainingFraction <= 0.0 hoặc isExhausted == true
       DateTimeOffset? ResetTimeUtc);

   public sealed record AgentConnectionTestResultDto(
       bool IsConnected,
       string ProviderType,
       string CredentialSourceUsed,
       string? DetectedCredentialLocation,
       string Message,
       DateTimeOffset TestedAtUtc,
       IReadOnlyList<AgentModelQuotaDto> ModelsQuota);

   public sealed record AgentUsageSummaryDto(
       Guid ConfigId,
       string DisplayName,
       string ProviderType,
       string ConnectionStatus,
       DateTimeOffset? LastSyncedAtUtc,
       int TotalModelsCount,
       int AvailableModelsCount,
       int ExhaustedModelsCount,
       double AverageRemainingPercentage,
       IReadOnlyList<AgentModelQuotaDto> Models);

   public interface IAgentUsageProviderService
   {
       Task<Result<AgentConnectionTestResultDto>> TestConnectionAndFetchQuotaAsync(
           AgentConnectionConfig config,
           CancellationToken cancellationToken = default);
   }
   ```

#### B. Vertical Slices (`src/Orchestrator.Application/Features/AgentConfigs/AgentConfigSlices.cs`)
1. **`GetSupportedAgentProvidersQuery`**:
   - Trả về danh sách 5 providers để Frontend hiển thị trên Tab Config:
     - `Antigravity` (`isSupported: true`, `badge: "Supported"`, `defaultProject: "aicode-consumers"`)
     - `Claude` (`isSupported: false`, `badge: "Coming Soon"`)
     - `Cursor` (`isSupported: false`, `badge: "Coming Soon"`)
     - `GitHubCopilot` (`isSupported: false`, `badge: "Coming Soon"`)
     - `Codex` (`isSupported: false`, `badge: "Coming Soon"`)
2. **`ListAgentConfigsQuery` & `GetActiveAgentConfigQuery` & `GetAgentConfigByIdQuery`**:
   - Trả về `AgentConfigResponse`.
   - **Bảo mật dữ liệu nhạy cảm (Secret Masking)**: Không trả raw `AccessToken`, `RefreshToken`, `OAuthClientSecret` ra JSON response! Thay bằng cờ boolean `HasAccessToken`, `HasRefreshToken` và chuỗi che mật khẩu `MaskedAccessToken` (VD: `"ya29.a0AX...****"`), `MaskedRefreshToken` (VD: `"1//0g****"`).
3. **`CreateAgentConfigCommand` (hoặc Upsert Single Config)**:
   - Validate bằng FluentValidation:
     - `ProviderType` bắt buộc là `Antigravity` (các loại khác trả về `400 Validation ProblemDetails` báo chưa hỗ trợ ở phiên bản hiện tại).
     - Kiểm tra điều kiện **Single AI Agent Config**: Nếu trong DB đã có 1 config đang tồn tại, trả về lỗi `409 Conflict` (`AgentConfigs.SingleAgentLimitReached`: *"Hệ thống hiện tại chỉ hỗ trợ kết nối 1 tài khoản AI Agent duy nhất. Vui lòng cập nhật hoặc xóa cấu hình hiện tại."*) hoặc cho phép cập nhật trực tiếp.
4. **`UpdateAgentConfigCommand`**:
   - Cho phép chỉnh sửa `DisplayName`, `CredentialSource`, `LocalCredentialPath`, `AccessToken` (nếu gửi chuỗi mới), `RefreshToken` (nếu gửi chuỗi mới), `GcpProjectId`, `UserAgentHeader`.
5. **`DeleteAgentConfigCommand`**:
   - Xóa cấu hình kết nối AI Agent khỏi bảng.
6. **`TestAgentConnectionCommand`**:
   - Hỗ trợ 2 chế độ:
     - Test theo `ConfigId` đã lưu trong DB (`POST /api/v1/agent-configs/{id}/test`).
     - Test nhanh payload nháp trên form trước khi lưu hoặc sau khi lưu (`POST /api/v1/agent-configs/test`).
   - Gọi `IAgentUsageProviderService.TestConnectionAndFetchQuotaAsync(config)`.
   - Nếu config đã lưu trong DB: tự động cập nhật `ConnectionStatus = Connected` (hoặc `Failed`), `LastTestedAtUtc`, `LastErrorMessage`, và lưu `AccessToken` mới (nếu vừa được refresh) vào repository.
7. **`GetActiveAgentUsageQuery`**:
   - Lấy config đang active (`GetActiveAsync()`).
   - Nếu chưa có config hoặc `ConnectionStatus != Connected`, trả về trạng thái chưa kết nối hoặc lỗi `404 / 422`.
   - Nếu đã kết nối, gọi `IAgentUsageProviderService` (có In-Memory Cache 60–300 giây kèm cờ `?forceRefresh=true`) để lấy dữ liệu Usage Limit mới nhất từ `cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels` cho trang **Overview**.

---

### 2.3. Tầng Infrastructure (`src/Orchestrator.Infrastructure/`)

#### A. Persistence & EF Core Table Configuration (`src/Orchestrator.Infrastructure/Persistence/`)
1. **EF Core Entity Mapping (`Configurations/AgentConnectionConfigConfiguration.cs` & `OrchestratorDbContext.cs`)**:
   - Định nghĩa `DbSet<AgentConnectionConfig> AgentConnectionConfigs` và mapping chuẩn bảng `agent_connection_configs` (với unique filter index trên `IsActive = true` để đảm bảo chỉ 1 AI Agent active).
2. **In-Memory & Seeded Repository (`InMemoryAgentConfigRepository`)**:
   - Bổ sung `ConcurrentDictionary<Guid, AgentConnectionConfig> AgentConfigs` vào `InMemoryDataStore` để đồng bộ với kiến trúc hiện tại của repo (và sẵn sàng chạy ngay không cần cài PostgreSQL rời, đồng thời có đầy đủ EF Core DbContext configuration cho production).

#### B. Antigravity Cloud Code Integration (`src/Orchestrator.Infrastructure/AgentProviders/Antigravity/`)
Triển khai chi tiết theo đúng đặc tả trong `docs/analysis/001-antigravity-usage-checking.md`:

1. **`AntigravityLocalTokenExtractor.cs` (Bước 1 trong tài liệu phân tích)**:
   - Tự động dò tìm thông tin xác thực trên máy local theo thứ tự ưu tiên:
     1. Nếu `CredentialSource == CustomLocalFile` và có `LocalCredentialPath`: đọc trực tiếp từ đường dẫn đó.
     2. **Antigravity IDE / Desktop App (`state.vscdb`)**:
        - Windows: `%APPDATA%\Antigravity\User\globalStorage\state.vscdb` hoặc `%APPDATA%\Antigravity IDE\User\globalStorage\state.vscdb`
        - macOS: `~/Library/Application Support/Antigravity/User/globalStorage/state.vscdb`
        - Linux: `~/.config/Antigravity/User/globalStorage/state.vscdb`
        - **Tránh SQLite Lock (`SQLITE_BUSY` Race Condition - Mục 5.1)**: Copy file `state.vscdb` ra một file tạm `Path.GetTempFileName()` với `FileShare.ReadWrite | FileShare.Delete` trước khi đọc (hoặc đọc binary/SQLite read-only), truy vấn key `antigravityUnifiedStateSync.oauthToken` từ bảng `ItemTable`.
        - **Giải mã Sentinel / JSON / Base64 / Protobuf**: Sử dụng Regex & JSON parser để trích xuất an toàn `accessToken` (`ya29.[A-Za-z0-9\-_]+`), `refreshToken` (`1//[A-Za-z0-9\-_]+`) và `expiry`.
     3. **Antigravity CLI (`agy`) & Wrapper JSON**:
        - Kiểm tra `%USERPROFILE%\.gemini\antigravity-cli\`, `%USERPROFILE%\.gemini\antigravity\`, `~/.config/opencode/antigravity-accounts.json`, `~/.codexbar/antigravity/oauth_creds.json`.
2. **`AntigravityOAuthTokenRefresher.cs` (Bước 2 & Mục 5.1 trong tài liệu phân tích)**:
   - Kiểm tra hạn của `AccessToken`: Nếu `AccessToken` còn hạn lớn hơn 5 phút (`UtcNow < ExpiryUtc - TimeSpan.FromMinutes(5)`), **tái sử dụng ngay `AccessToken` đang có** (tuyệt đối không gọi `/token` liên tục để tránh lỗi `429 Too Many Requests` / Token Churn).
   - Nếu `AccessToken` đã hết hạn hoặc bị `401 Unauthorized` khi gọi API và có `RefreshToken` + `ClientId` + `ClientSecret`:
     - Gọi `POST https://oauth2.googleapis.com/token` (`application/x-www-form-urlencoded`) với `grant_type=refresh_token`.
     - Nhận `access_token` mới và `expires_in` (3600s), cập nhật lại vào `AgentConnectionConfig`.
3. **`AntigravityCloudCodeUsageService.cs` (Bước 3, Bước 4 & Mục 5.2, 5.3 trong tài liệu phân tích)**:
   - Sử dụng `HttpClient` được quản lý qua `IHttpClientFactory`:
     - **Endpoint**: `POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels`
     - **Headers bắt buộc**:
       - `Authorization: Bearer <accessToken>`
       - `User-Agent: antigravity/hub/2.24.0` (hoặc `config.UserAgentHeader`)
       - `Content-Type: application/json`
     - **Body**: `{"project": "aicode-consumers"}` (hoặc `config.GcpProjectId`)
   - **Proto3 Serialization Parser (Lưu ý quan trọng ở Bước 4)**:
     - Khi parse JSON `models`:
       ```csharp
       // Trong Proto3, nếu remainingFraction == 0.0, trường này sẽ bị lược bỏ khỏi JSON!
       double remainingFraction = quotaInfo.TryGetProperty("remainingFraction", out var rfProp)
           ? rfProp.GetDouble()
           : 0.0;
       bool isExhausted = (quotaInfo.TryGetProperty("isExhausted", out var exProp) && exProp.GetBoolean())
           || remainingFraction <= 0.0;
       int remainingPercentage = (int)Math.Round(Math.Clamp(remainingFraction * 100.0, 0.0, 100.0));
       ```
   - **Caching & Rate Limit Protection (Mục 5.2)**:
     - Cache kết quả `fetchAvailableModels` trong bộ nhớ (`IMemoryCache` / Singleton Cache) trong **2 phút** theo `ConfigId` để việc người dùng F5 trang Overview liên tục không spam vào `cloudcode-pa.googleapis.com`.
     - Khi người dùng chủ động bấm nút **"Test Connection"** hoặc **"Refresh Usage"**, cho phép bypass cache nhưng có cooldown tối thiểu (ví dụ 10 giây) và xử lý `HTTP 429 (RESOURCE_EXHAUSTED)` rõ ràng.

---

### 2.4. Tầng API (`src/Orchestrator.Api/Endpoints/`)

Thêm class **`AgentConfigEndpoints : IEndpoint`** trong `AllEndpoints.cs` (hoặc tách file `src/Orchestrator.Api/Endpoints/AgentConfigEndpoints.cs`), đăng ký vào group `/api/v1/agent-configs` với tag `"AgentConfigs"`:

| HTTP Method & Route | Tên Endpoint (`WithName`) | Chức năng | Response |
| :--- | :--- | :--- | :--- |
| `GET /api/v1/agent-configs/providers` | `GetSupportedAgentProviders` | Lấy danh sách 5 loại AI Agent (`Antigravity`, `Claude`, `Cursor`, `GitHubCopilot`, `Codex`) kèm trạng thái support | `200 OK` (`IReadOnlyList<AgentProviderMetadataDto>`) |
| `GET /api/v1/agent-configs` | `ListAgentConfigs` | Lấy danh sách cấu hình (hiện tại tối đa 1 bản ghi) | `200 OK` (`IReadOnlyList<AgentConfigResponse>`) |
| `GET /api/v1/agent-configs/active` | `GetActiveAgentConfig` | Lấy cấu hình AI Agent đang active hiện tại | `200 OK` (`AgentConfigResponse`) hoặc `204/404` |
| `GET /api/v1/agent-configs/{id:guid}` | `GetAgentConfigById` | Lấy chi tiết cấu hình theo ID | `200 OK` / `404 ProblemDetails` |
| `POST /api/v1/agent-configs` | `CreateAgentConfig` | Tạo mới (hoặc lưu) cấu hình AI Agent (chỉ cho phép `Antigravity` và tối đa 1 config) | `201 Created` / `400` / `409` |
| `PUT /api/v1/agent-configs/{id:guid}` | `UpdateAgentConfig` | Cập nhật cấu hình AI Agent | `200 OK` / `400` / `404` |
| `DELETE /api/v1/agent-configs/{id:guid}` | `DeleteAgentConfig` | Xóa cấu hình AI Agent | `204 NoContent` / `404` |
| `POST /api/v1/agent-configs/{id:guid}/test` | `TestSavedAgentConnection` | Thực hiện **Test Connection** cho cấu hình đã lưu, cập nhật trạng thái & trả về kết quả + quota | `200 OK` (`AgentConnectionTestResultDto`) |
| `POST /api/v1/agent-configs/test-preview` | `TestPreviewAgentConnection` | Thực hiện **Test Connection** trực tiếp từ dữ liệu trên Form (trước khi bấm Save) | `200 OK` (`AgentConnectionTestResultDto`) |
| `GET /api/v1/agent-configs/active/usage` | `GetActiveAgentUsage` | Lấy dữ liệu **Usage Limit / Quota** của AI Agent đã kết nối để hiển thị trên khung **Overview** (`?forceRefresh=false`) | `200 OK` (`AgentUsageSummaryDto`) |

---

## 3. Kế Hoạch Triển Khai Từng Bước (Step-by-Step Implementation Tasks)

### Bước 1: Xây dựng Domain Model & Rules (`Orchestrator.Domain`)
- [ ] Tạo `src/Orchestrator.Domain/AgentConfigs/AgentConnectionConfig.cs`:
  - Khai báo `AiAgentProviderType`, `CredentialSourceType`, `AgentConnectionStatus`.
  - Khai báo `AgentConfigErrors` (`NotFound`, `UnsupportedProvider`, `SingleConfigLimitReached`, `CredentialsNotFound`, `ExternalApiError`, `RateLimited`).
  - Cài đặt Aggregate Root `AgentConnectionConfig` với các factory & mutation methods (`Create`, `Update`, `MarkConnectionTested`).

### Bước 2: Xây dựng Interfaces & Vertical Slices (`Orchestrator.Application`)
- [ ] Cập nhật `src/Orchestrator.Application/Common/Interfaces/IRepositories.cs`:
  - Thêm `IAgentConfigRepository`.
- [ ] Tạo `src/Orchestrator.Application/Common/Interfaces/IAgentUsageProviderService.cs`:
  - Định nghĩa các DTO `AgentModelQuotaDto`, `AgentConnectionTestResultDto`, `AgentUsageSummaryDto` và interface `IAgentUsageProviderService`.
- [ ] Tạo `src/Orchestrator.Application/Features/AgentConfigs/AgentConfigSlices.cs`:
  - Cài đặt đầy đủ các Query/Command Handlers cho CRUD, Get Providers, Test Connection, và Get Active Usage Limit.
  - Cài đặt FluentValidation validators (`CreateAgentConfigValidator`, `UpdateAgentConfigValidator`) chặn các provider chưa được hỗ trợ (`Claude`, `Cursor`, `GitHubCopilot`, `Codex`) với thông báo rõ ràng.
- [ ] Đăng ký toàn bộ handlers mới vào `src/Orchestrator.Application/DependencyInjection.cs`.

### Bước 3: Xây dựng Persistence & Antigravity Cloud Code Client (`Orchestrator.Infrastructure`)
- [ ] Thêm package `Microsoft.Data.Sqlite` (nếu cần đọc SQLite `state.vscdb` chuẩn) hoặc binary/SQLite reader vào `Directory.Packages.props` & `Orchestrator.Infrastructure.csproj`.
- [ ] Tạo EF Core Entity Configuration `src/Orchestrator.Infrastructure/Persistence/Configurations/AgentConnectionConfigConfiguration.cs` và cập nhật `InMemoryDataStore` + `InMemoryAgentConfigRepository` trong `InMemoryRepositories.cs`.
- [ ] Tạo `src/Orchestrator.Infrastructure/AgentProviders/Antigravity/AntigravityLocalTokenExtractor.cs`:
  - Hỗ trợ đọc an toàn (copy temp file read-only tránh `SQLITE_BUSY`) từ `%APPDATA%\Antigravity\User\globalStorage\state.vscdb`, `~/.gemini/antigravity-cli/`, và file JSON.
- [ ] Tạo `src/Orchestrator.Infrastructure/AgentProviders/Antigravity/AntigravityCloudCodeUsageService.cs`:
  - Tích hợp OAuth Token Refresh (`https://oauth2.googleapis.com/token`).
  - Tích hợp gọi `POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels` với `User-Agent: antigravity/hub/2.24.0`.
  - Xử lý chính xác quy tắc **Proto3 `remainingFraction = 0.0` omission** và caching chống Rate Limit `429`.
- [ ] Đăng ký `HttpClient`, `IAgentConfigRepository`, và `IAgentUsageProviderService` vào `src/Orchestrator.Infrastructure/DependencyInjection.cs`.

### Bước 4: Xây dựng REPR Endpoints (`Orchestrator.Api`)
- [ ] Thêm `AgentConfigEndpoints` vào `src/Orchestrator.Api/Endpoints/AllEndpoints.cs` (hoặc `AgentConfigEndpoints.cs`).
- [ ] Kiểm tra Swagger/OpenAPI schema tại `/openapi/v1.json` để đảm bảo đầy đủ kiểu dữ liệu cho Frontend đồng bộ.

### Bước 5: Viết Unit Tests & Integration Tests (`tests/`)
- [ ] Kiểm tra Domain rules: chỉ cho phép `Antigravity`, từ chối `Claude`/`Cursor`/`GitHubCopilot`/`Codex`, đảm bảo chỉ 1 config active.
- [ ] Kiểm tra Parser của `fetchAvailableModels`:
  - Case 1: Model có `remainingFraction: 0.85` $\rightarrow$ `RemainingPercentage = 85%`, `IsExhausted = false`.
  - Case 2 (Proto3 Edge Case): Model có `resetTime` nhưng **không có** `remainingFraction` $\rightarrow$ `RemainingFraction = 0.0`, `RemainingPercentage = 0%`, `IsExhausted = true`.
- [ ] Kiểm tra API CRUD & Test Connection endpoints qua `dotnet test`.
