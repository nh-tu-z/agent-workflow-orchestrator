# 003 — Always-On Agents (Backend · `agent-workflow-orchestrator`)

> **Trạng thái:** Kế hoạch đã chốt, chưa triển khai
> **Ngày:** 10/12/2026
> **Nguồn tham khảo:** [Building always-on agents](https://claude.com/resources/articles/building-always-on-agents) — William Hu, Anthropic (13/11/2026)
> **Tài liệu liên quan (frontend):** `agent-workflow-portal/docs/analysis/004-always-on-agents/always-on-agents.md`
> **Phạm vi tài liệu này:** chỉ phần backend .NET 8 (Domain / Application / Infrastructure / Api / Tests). UI nằm ở tài liệu frontend.

---

## Mục lục

1. [Tóm tắt nghiên cứu](#1-tóm-tắt-nghiên-cứu)
2. [Quyết định đã chốt](#2-quyết-định-đã-chốt)
3. [Hiện trạng & gap analysis](#3-hiện-trạng--gap-analysis)
4. [Kiến trúc mục tiêu](#4-kiến-trúc-mục-tiêu)
5. [Domain model](#5-domain-model)
6. [Schema SQLite](#6-schema-sqlite)
7. [Background services](#7-background-services)
8. [Agent run & loop runner](#8-agent-run--loop-runner)
9. [Built-in tools của agent](#9-built-in-tools-của-agent)
10. [Memory](#10-memory)
11. [Permissions & credential proxy](#11-permissions--credential-proxy)
12. [Outbox & kênh gửi](#12-outbox--kênh-gửi)
13. [Refactor HITL của Workflow](#13-refactor-hitl-của-workflow)
14. [API contract](#14-api-contract)
15. [Cấu hình](#15-cấu-hình)
16. [Lộ trình theo phase (task + Definition of Done)](#16-lộ-trình-theo-phase)
17. [Chiến lược kiểm thử](#17-chiến-lược-kiểm-thử)
18. [Observability](#18-observability)
19. [Rủi ro & giảm thiểu](#19-rủi-ro--giảm-thiểu)
20. [Ngoài phạm vi](#20-ngoài-phạm-vi)

---

## 1. Tóm tắt nghiên cứu

Một agent "always-on" **không chạy liên tục**. Nó ngủ phần lớn thời gian, thức dậy khi có **event**, thực hiện một **run** bên trong một **session** (transcript message + tool call), lưu lại kết quả rồi ngủ tiếp. Vòng lặp lặp vô hạn tạo cảm giác "luôn bật".

Kiến trúc bao quanh agent loop gồm 5 primitive:

| Primitive | Ý chính áp dụng |
| :--- | :--- |
| **Event Inbox** | Mọi nguồn ghi event vào bảng inbox (không gọi agent trực tiếp). Handler ack nhanh. Inbox là source of truth. Chỉ 1 worker active/inbox. Dedupe theo ID nguồn. Batch các event pending vào 1 run. Event tiếp nối → resume session; còn lại → session mới. |
| **Timers** | Follow-up (agent tự đặt) và schedule (định kỳ). Bảng riêng. Scheduler poll → follow-up `Done` / schedule tính lần kế → **insert event vào inbox** → đánh thức worker. |
| **Memory** | Thư mục file lưu bền vững. Chỉ lưu những gì không tra lại được (còn lại lưu con trỏ). Gồm: user instructions, user notes, past messages, task progress. Chỉ load index; chi tiết đọc khi cần. Context overhead gọn + prompt caching. |
| **Permissions** | Credential store qua proxy (agent không thấy secret). Auto mode (classifier chặn hành động nguy hiểm). Deferred tool call: run kết thúc, session lưu giữa chừng tool call, câu trả lời của user quay về như event trong inbox. |
| **Outbox** | Run kết thúc bằng: gửi message / im lặng / deferred call. Bảng outbox + dispatcher để pacing & retry. Bắt đầu "im lặng" rồi dần giành sự chú ý; cần eval độ ồn. |

---

## 2. Quyết định đã chốt

| # | Chủ đề | Quyết định | Hệ quả kỹ thuật |
| :--- | :--- | :--- | :--- |
| D1 | Agent loop | Hỗ trợ **cả hai**, ưu tiên **Claude Messages API** | `ClaudeMessagesLoopRunner` làm trước, là mặc định; `AgyCliLoopRunner` là lựa chọn phụ có giới hạn |
| D2 | Phạm vi | **Loại agent mới** `AlwaysOnAgent` | Aggregate mới, bọc `Agent` hiện có (model, system prompt, tools); nối workflow qua tool `run_workflow` |
| D3 | Database | **Chỉ SQLite** | EF Core + `Microsoft.Data.Sqlite`, WAL; gỡ `Npgsql.EntityFrameworkCore.PostgreSQL` |
| D4 | Kênh outbox | **Portal trước**, cho phép cấu hình **Slack** và **Email** | `PortalNotificationChannel` → `SlackChannel` → `EmailChannel` (MailKit) |
| D5 | HITL workflow | **Refactor** sang deferred pattern | Bỏ `IWorkflowApprovalGate` blocking; `WorkflowRun` lưu SQLite & resume |
| D6 | Claude Managed Agents | **Không dùng** | Tự build đủ 5 primitive |

---

## 3. Hiện trạng & gap analysis

| Thành phần hiện có | Vấn đề | Hướng xử lý |
| :--- | :--- | :--- |
| `ChannelWorkflowExecutionQueue` (in-memory `Channel<Guid>`) — `Infrastructure/ExecutionEngine/ExecutionChannels.cs` | Mất khi restart, không dedupe, không status | Inbox trên SQLite; Channel chỉ làm "doorbell" |
| `InMemoryDataStore` + `InMemory*Repository` — `Infrastructure/Persistence/InMemoryRepositories.cs` | Không transaction; `WorkflowRun` mất khi restart | `OrchestratorDbContext` (SQLite); chuyển `IWorkflowRunRepository` sang SQLite |
| `WorkflowExecutionWorker` gọi `approvalGate.WaitForApprovalAsync` | Worker duy nhất (`SingleReader`) **bị block** trong lúc chờ duyệt | Deferred: lưu trạng thái, thoát, resume khi có decision |
| `IWorkflowApprovalGate` / `InMemoryWorkflowApprovalGate` | Trạng thái chờ chỉ trong RAM | Xoá; decision lưu trong `WorkflowRun` |
| `RegisteredTool.RiskLevel` / `RequiresApproval` | Chỉ 2 trạng thái (chạy / chờ) | `IToolPermissionPolicy` → `Allow` / `Deny` / `Defer` + auto-mode classifier |
| `IAgyCliRunner.ExecutePromptStreamAsync` + simulation | Không có session bền vững, không tool-use loop | `IAgentLoopRunner` + `AgentSession` |
| `IWorkflowEventStream` (SSE theo run) | Dành cho xem trực tiếp | Giữ cho debug; thêm Outbox + Notification SSE |
| `ClaudeUsageService` (đã có header `x-api-key`, `anthropic-version`) | Chỉ dùng cho usage/models | Tái dùng hằng số & cách tạo request cho Messages API |
| `AnonymousUserContext` | Chưa có user | **1 inbox / AlwaysOnAgent** (InboxKey = AgentId) |

---

## 4. Kiến trúc mục tiêu

```mermaid
flowchart LR
    subgraph API["Orchestrator.Api"]
        EV["POST /always-on-agents/{id}/events"]
        HK["POST /hooks/{id}/{source}"]
        DEC["POST /pending-calls/{callId}/decision"]
        RPL["POST /notifications/{id}/reply"]
        NSSE["GET /notifications/stream"]
    end
    EV --> INBOX[("agent_events")]
    HK --> INBOX
    DEC --> INBOX
    RPL --> INBOX
    SCH["AgentTimerScheduler"] --> INBOX
    TIM[("agent_timers")] --> SCH
    INBOX --> WRK["AgentInboxWorker"]
    WRK --> ORC["AgentRunOrchestrator"]
    ORC --> LOOP["IAgentLoopRunner"]
    ORC <--> MEM[("agent_memory_files")]
    ORC <--> SES[("agent_sessions")]
    LOOP --> POL{"IToolPermissionPolicy"}
    POL -->|"Allow"| TOOLS["ToolExecutionService / MCP + CredentialInjectingHandler"]
    POL -->|"Defer"| PEND[("pending_tool_calls")]
    ORC --> OUT[("outbox_messages")]
    ORC --> TIM
    OUT --> DSP["OutboxDispatcher"]
    DSP --> PORTAL["PortalNotificationChannel"] --> NSSE
    DSP --> SLACK["SlackChannel"]
    DSP --> MAIL["EmailChannel"]
```

**Nguyên tắc layer (giữ nguyên Clean Architecture hiện tại):**

- `Domain/AlwaysOn/*` — entity, state machine, error; **không** phụ thuộc EF/HTTP.
- `Application/AlwaysOn/*` — interface (`IAgentLoopRunner`, `IAgentMemoryStore`, `IToolPermissionPolicy`, `IOutboxChannel`, `ICredentialVault`, `IClock`, `IInboxDoorbell`), `AgentRunOrchestrator`, `ContextBuilder`, built-in tools; `Features/AlwaysOn/*Slices.cs` cho command/query (REPR).
- `Infrastructure/AlwaysOn/*` — DbContext, repository, background service, loop runner, channel, vault.
- `Api/Endpoints/AlwaysOnEndpoints.cs`, `NotificationEndpoints.cs`, `CredentialEndpoints.cs`, `HookEndpoints.cs`.

---

## 5. Domain model

Thư mục: `src/Orchestrator.Domain/AlwaysOn/`

### 5.1 `AlwaysOnAgent` (AggregateRoot<Guid>)

| Thuộc tính | Kiểu | Ghi chú |
| :--- | :--- | :--- |
| `Name`, `Description` | string | |
| `AgentId` | Guid | FK → `Agent` (model, system prompt, tools) |
| `WorkspaceId` | Guid? | thư mục làm việc (tuỳ chọn) |
| `Status` | `Active` \| `Paused` \| `Disabled` | `Paused`: vẫn nhận event nhưng worker không chạy |
| `LoopProvider` | `ClaudeMessagesApi` \| `AgyCli` \| `Simulated` | mặc định `ClaudeMessagesApi` |
| `ModelOverride` | string? | vd `claude-opus-5-5`; null → dùng `Agent.ModelId` |
| `PermissionProfile` | value object | `AutoModeEnabled`, `ClassifierModel`, `ToolRules[]` (`ToolPattern`, `Decision`, `ArgsMatcher?`) |
| `OutboxPolicy` | value object | `MaxMessagesPerHour` (mặc định 4), `QuietHours` (`Start`, `End`, `TimeZone`), `DigestLowPriority` (bool) |
| `SessionPolicy` | value object | `MaxContextTokens` (mặc định 120k), `CompactAtRatio` (0.8), `IdleSessionTimeoutMinutes` (mặc định 1440) |
| `RunLimits` | value object | `MaxRunsPerHour` (12), `MaxToolIterationsPerRun` (25), `MaxOutputTokensPerTurn` (4096) |
| `InboxStrategy` | `NextRun` \| `Fold` \| `Interrupt` | hành vi khi event mới đến giữa run (mặc định `NextRun`) |

Phương thức: `Create(...)`, `Update(...)`, `Pause()`, `Resume()`, `Disable()`; trả `Result`.

### 5.2 Các entity khác

| Entity | Trạng thái (state machine) | Chuyển trạng thái hợp lệ |
| :--- | :--- | :--- |
| `AgentEvent` | `Pending → Processing → Done` / `Processing → Pending` (retry) / `→ Failed → DeadLetter` | `Claim(runId)`, `Complete()`, `Release(error)`, `DeadLetter()`; `Attempts` tăng mỗi lần `Release` |
| `AgentTimer` | `Active → Done` (FollowUp) / `Active → Active` (Schedule, dời `DueAtUtc`) / `→ Cancelled` | `Fire(now, cronCalculator)`, `Cancel()` |
| `AgentSession` | `Active ↔ AwaitingInput → Closed` | `AppendMessages(...)`, `MarkAwaitingInput(pendingCallId)`, `Resume()`, `Compact(summary, keptMessages)`, `Close()` |
| `AgentRun` | `Running → Succeeded(Outcome)` / `→ Failed` | Outcome: `Sent` \| `Silent` \| `Deferred` |
| `PendingToolCall` | `Waiting → Approved/Rejected/Answered/Expired → Consumed` | `Decide(approved, by, comment, answer)`, `Expire()`, `Consume()` |
| `AgentMemoryFile` | — | `Write(content, expectedVersion)` tăng `Version` |
| `OutboxMessage` | `Pending → Dispatched` / `→ Suppressed` / `→ Failed` | `Kind`: `Message` \| `ApprovalRequest` \| `Digest` \| `RunFailure` |
| `OutboxDelivery` | `Pending → Sent` / `→ Failed` (retry) | mỗi (message, channel) 1 delivery |
| `OutboxChannelConfig` | `IsEnabled` | `ChannelType`: `Portal` \| `Slack` \| `Email` |
| `CredentialEntry` | — | value chỉ ghi, không bao giờ trả về API |

`AlwaysOnErrors` gom error code: `AlwaysOn.NotFound`, `AlwaysOn.AgentNotFound`, `AlwaysOn.Paused`, `Inbox.DuplicateEvent` (không phải lỗi — trả `deduplicated=true`), `Timer.InvalidCron`, `Timer.InPast`, `Memory.VersionConflict`, `Memory.InvalidPath`, `PendingCall.NotWaiting`, `Channel.InvalidSettings`, `Credential.NameConflict`.

---

## 6. Schema SQLite

DbContext: `Infrastructure/Persistence/OrchestratorDbContext.cs`, file DB mặc định `~/.agent-workflow-orchestrator/orchestrator.db`.

| Bảng | Cột chính | Index / ràng buộc |
| :--- | :--- | :--- |
| `always_on_agents` | Id, Name, Description, AgentId, WorkspaceId, Status, LoopProvider, ModelOverride, PermissionProfileJson, OutboxPolicyJson, SessionPolicyJson, RunLimitsJson, InboxStrategy, CreatedAtUtc, UpdatedAtUtc | IX(Status) |
| `agent_events` | Id, AgentId, Source (`user`/`webhook`/`timer`/`approval`/`system`/`notification_reply`), Type, ExternalId, PayloadJson, SessionId?, Status, Attempts, LastError, RunId?, ReceivedAtUtc, ProcessedAtUtc | **UX(AgentId, Source, ExternalId)**; IX(AgentId, Status, ReceivedAtUtc) |
| `inbox_leases` | AgentId (PK), WorkerId, LeaseUntilUtc, RowVersion | concurrency token |
| `agent_timers` | Id, AgentId, Kind (`FollowUp`/`Schedule`), Title, DueAtUtc, CronExpression?, TimeZone?, PayloadJson, SessionId?, Status, CreatedBy (`agent`/`user`), LastFiredAtUtc, FireCount | IX(Status, DueAtUtc) |
| `agent_sessions` | Id, AgentId, Status, Title, TokenCount, CompactedSummary?, PendingToolCallId?, CreatedAtUtc, LastRunAtUtc | IX(AgentId, Status) |
| `agent_session_messages` | Id, SessionId, Sequence, Role (`user`/`assistant`), ContentJson (content block theo Messages API), TokenEstimate, RunId, CreatedAtUtc | UX(SessionId, Sequence) |
| `agent_runs` | Id, AgentId, SessionId, ConsumedEventIdsJson, Status, Outcome, InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens, ToolIterations, Error, StartedAtUtc, CompletedAtUtc | IX(AgentId, StartedAtUtc DESC) |
| `pending_tool_calls` | Id, AgentId, SessionId, RunId, ToolUseId, ToolName, ArgsJson, Kind (`Approval`/`Question`), Prompt, OptionsJson?, Reason, Status, DecidedBy, DecidedAtUtc, Comment, AnswerJson, ExpiresAtUtc | IX(AgentId, Status) |
| `agent_memory_files` | AgentId, Path, Content, Version, UpdatedAtUtc, UpdatedByRunId?, UpdatedBy (`agent`/`user`) | PK(AgentId, Path) |
| `outbox_messages` | Id, AgentId, RunId?, SessionId?, Kind, Priority (`Low`/`Normal`/`High`), Title, Body (markdown), DedupeKey, PendingToolCallId?, Status, NotBeforeUtc, IsRead, ReadAtUtc, CreatedAtUtc | UX(AgentId, DedupeKey); IX(Status, NotBeforeUtc); IX(IsRead, CreatedAtUtc) |
| `outbox_deliveries` | Id, OutboxMessageId, ChannelConfigId, Status, Attempts, NextAttemptAtUtc, LastError, SentAtUtc | UX(OutboxMessageId, ChannelConfigId) |
| `outbox_channel_configs` | Id, AgentId, ChannelType, DisplayName, IsEnabled, MinPriority, SettingsJson, CredentialEntryId? | IX(AgentId) |
| `credential_entries` | Id, Name, Kind (`AnthropicApiKey`/`HttpHeader`/`SlackWebhookUrl`/`SlackBotToken`/`SmtpPassword`), HostPattern?, HeaderName?, HeaderPrefix?, EncryptedValue, Last4, CreatedAtUtc, UpdatedAtUtc | UX(Name) |
| `workflow_runs` (+ `workflow_run_steps`) | như `WorkflowRun` hiện tại **+ `PendingApprovalNodeId`, `ResumeContextOutput`, `PendingDecisionJson`** | IX(WorkflowId, CreatedAtUtc) |

**SQLite settings:** `PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;` (qua `DbConnectionInterceptor`). Transaction ngắn; **không bao giờ giữ transaction trong lúc gọi LLM hoặc tool**. Lưu `DateTimeOffset` dạng ticks UTC (`DateTimeOffsetToBinaryConverter`) để so sánh/sort đúng trên SQLite.

---

## 7. Background services

### 7.1 `AgentInboxWorker` (`BackgroundService`)

```text
loop:
  chờ doorbell (Channel<Guid> agentId) HOẶC sweep timer 30s
  với mỗi agentId có event Pending và agent.Status == Active:
    if !TryAcquireLease(agentId, workerId, ttl=5m): continue
    try:
      events = SELECT * FROM agent_events WHERE AgentId=? AND Status='Pending' ORDER BY ReceivedAtUtc LIMIT 50
      kiểm tra RunLimits.MaxRunsPerHour → nếu vượt: để Pending, lên lịch doorbell sau
      groups = BatchBySession(events)    // event có SessionId / approval / reply → session đó; còn lại → 1 nhóm "new"
      foreach group:
        mark events Processing (claim runId)   [txn ngắn]
        renew lease định kỳ trong lúc chạy (heartbeat 60s)
        outcome = AgentRunOrchestrator.RunAsync(agent, sessionOrNull, group)
        mark events Done                          [cùng txn với commit kết quả run]
      nếu có event mới đến trong lúc chạy → lặp lại (InboxStrategy=NextRun)
    catch: release events (Attempts++), quá 5 lần → DeadLetter + OutboxMessage(Kind=RunFailure)
    finally: ReleaseLease
```

- Lease hết hạn (worker crash / process restart) → sweep kế tiếp nhận lại event `Processing` có lease hết hạn → reset về `Pending`.
- `InboxStrategy=Fold`: event đến giữa run được inject vào vòng tool-use kế tiếp dưới dạng user message bổ sung. `Interrupt`: hủy run hiện tại (CancellationToken), giữ transcript tới tool_result gần nhất, chạy lại với toàn bộ event.

### 7.2 `AgentTimerScheduler`

- Poll mỗi 15s (`AlwaysOn:Scheduler:PollIntervalSeconds`).
- Mỗi pass, trong **1 transaction**: lấy timer `Active` có `DueAtUtc <= now` (limit 100) → `Fire()` (FollowUp → `Done`; Schedule → `DueAtUtc = Cronos.GetNextOccurrence(now, tz)`) → insert `AgentEvent(Source=timer, Type=timer.fired, ExternalId="timer:{id}:{dueAtTicks}")` → commit → ring doorbell.
- Misfire policy: schedule bị lỡ nhiều lần (server tắt) → chỉ fire **1 lần** rồi nhảy tới lần kế tiếp trong tương lai.
- Package mới: **Cronos** (cron 5/6 trường + timezone).

### 7.3 `OutboxDispatcher`

- Poll 5s + doorbell khi có message mới.
- Với `OutboxMessage(Status=Pending, NotBeforeUtc<=now)`:
  1. Áp dụng `OutboxPolicy`: quiet hours → dời `NotBeforeUtc` (trừ `High` và `ApprovalRequest`); vượt `MaxMessagesPerHour` → `Low` gộp vào digest, `Normal` dời; dedupe theo `DedupeKey`.
  2. Tạo `OutboxDelivery` cho mỗi `OutboxChannelConfig` bật & `Priority >= MinPriority`. Kênh Portal luôn có (implicit) để giữ lịch sử thông báo.
  3. Gửi từng delivery qua `IOutboxChannel.SendAsync`; lỗi → backoff (30s, 2m, 10m, 1h; tối đa 6 lần).
  4. Message gửi thành công → append vào memory `/memories/past-messages.md` (giữ 50 dòng gần nhất).

### 7.4 `PendingCallExpiryJob`

- Mỗi 5 phút: `PendingToolCall(Waiting)` quá `ExpiresAtUtc` (mặc định 72h) → `Expired` + event `approval.expired` vào inbox (agent quyết định bước tiếp).

### 7.5 `SessionMaintenanceJob`

- Mỗi giờ: đóng session `Active` quá `IdleSessionTimeoutMinutes` (không đóng `AwaitingInput`).

---

## 8. Agent run & loop runner

### 8.1 `AgentRunOrchestrator` (Application)

```mermaid
sequenceDiagram
    participant W as AgentInboxWorker
    participant O as AgentRunOrchestrator
    participant C as ContextBuilder
    participant L as IAgentLoopRunner
    participant P as IToolPermissionPolicy
    participant T as Tool executor
    participant DB as UnitOfWork
    W->>O: RunAsync(agent, session?, events)
    O->>DB: tạo AgentRun(Running), tạo/resume session
    O->>C: Build(system prompt, tools, memory index, session history, events)
    loop tối đa MaxToolIterationsPerRun
        O->>L: NextTurnAsync(context)
        L-->>O: assistant content (text / tool_use[])
        alt không có tool_use
            O-->>O: kết thúc vòng
        else có tool_use
            O->>P: Evaluate(toolCall, agent)
            alt Allow
                O->>T: Execute (built-in hoặc registry/MCP)
                T-->>O: tool_result
            else Deny
                O-->>O: tool_result is_error "Blocked by policy: ...; try a safer approach"
            else Defer
                O->>DB: PendingToolCall(Waiting), session AwaitingInput, OutboxMessage(ApprovalRequest)
                O-->>W: Outcome = Deferred (dừng run)
            end
        end
    end
    O->>DB: commit messages, memory, timers, outbox, run Succeeded(Outcome), events Done
    O-->>W: Outcome
```

- **Outcome** xác định: có `OutboxMessage(Kind=Message)` trong run → `Sent`; có `stay_silent` hoặc không gửi gì → `Silent`; có deferred → `Deferred`.
- **Resume sau deferred**: event `approval.decided` → load session, lấy `PendingToolCall`; nếu Approved → thực thi tool thật và chèn `tool_result`; Rejected → `tool_result` is_error kèm comment; Question → `tool_result` chứa câu trả lời. Sau đó tiếp tục loop như bình thường. Nếu batch có thêm event khác, append dưới dạng user message sau `tool_result`.
- Ghi transcript **sau mỗi lượt** (crash giữa run vẫn giữ tiến độ; resume an toàn nhờ `ToolUseId`).
- Publish SSE debug theo run qua `IAgentRunEventStream` (tái dùng pattern `InMemoryWorkflowEventStream`).

### 8.2 `ContextBuilder`

Thứ tự (ổn định để cache):

1. **System** = `Agent.SystemPrompt` + "Always-on operating rules" (cách dùng memory/timer/send/silent, nguyên tắc "start quiet", nguyên tắc chỉ lưu thứ không tra lại được) — `cache_control: ephemeral`.
2. **Tools** = built-in tools + tool của `Agent.Tools` (từ registry/MCP) — breakpoint cache cuối danh sách tool.
3. **Memory block** (user message đầu tiên của session mới): `instructions.md`, `user-notes/index.md`, `past-messages.md`, `tasks/index.md` — breakpoint cache.
4. **Session history** (nếu resume) hoặc `CompactedSummary` + các message giữ lại.
5. **Events** của batch, format XML: `<event source="webhook" type="github.issue_opened" received_at="..."><payload>...</payload></event>`; nội dung bên ngoài bọc trong `<untrusted_content>` (giảm prompt injection).

**Compaction:** nếu `TokenCount > MaxContextTokens * CompactAtRatio` trước khi chạy → gọi model tóm tắt phần cũ (giữ N lượt cuối nguyên vẹn, không cắt giữa cặp tool_use/tool_result) → `session.Compact(...)`. Nhắc agent ghi điều quan trọng vào memory trước khi compact.

### 8.3 `IAgentLoopRunner`

```csharp
public interface IAgentLoopRunner
{
    AgentLoopProvider Provider { get; }
    LoopCapabilities Capabilities { get; } // SupportsNativeToolUse, SupportsMidToolResume, SupportsPromptCaching
    Task<AssistantTurn> NextTurnAsync(AgentTurnRequest request, CancellationToken ct);
}
```

| Runner | Chi tiết |
| :--- | :--- |
| **`ClaudeMessagesLoopRunner`** (ưu tiên, Phase 2) | Typed `HttpClient` (`AddHttpClient<ClaudeMessagesClient>` + `AddStandardResilienceHandler`, retry 429/529/5xx tôn trọng `retry-after`). `POST https://api.anthropic.com/v1/messages`, header `anthropic-version` (dùng lại hằng số trong `ClaudeUsageService`). Model: `AlwaysOnAgent.ModelOverride` ?? `Agent.ModelId`. Request: `system` (array block + `cache_control`), `tools` (JSON schema), `messages`, `max_tokens`. Xử lý `stop_reason`: `end_turn`, `tool_use`, `max_tokens` (nối tiếp tối đa 1 lần), `refusal`, `pause_turn`. Ghi `usage` (input/output/cache_read/cache_creation) vào `AgentRun`. **API key không truyền vào runner**: `CredentialInjectingHandler` chèn `x-api-key` cho host `api.anthropic.com` từ credential `Kind=AnthropicApiKey` (fallback biến môi trường `ANTHROPIC_API_KEY` khi Development). Phase 2 dùng non-streaming; streaming (SSE) để debug là tuỳ chọn ở Phase 7. |
| `AgyCliLoopRunner` (Phase 2b) | Dùng `IAgyCliRunner.ExecutePromptStreamAsync`. Tool-use mô phỏng: prompt yêu cầu trả JSON `{"tool_calls":[...]}` hoặc `{"final":"..."}`; parse lỗi → coi là text cuối. Hạn chế: không prompt caching, không resume mid-tool-call (deferred chỉ ở dạng `request_input`, tool rủi ro cao bị `Deny` thay vì `Defer`). UI phải hiển thị cảnh báo khi chọn runner này. |
| `SimulatedLoopRunner` | Kịch bản xác định (script) để test cơ chế inbox/timer/outbox không tốn token. |

---

## 9. Built-in tools của agent

Đăng ký trong `Application/AlwaysOn/BuiltInAgentTools.cs`; luôn `Allow` (trừ khi profile chặn).

| Tool | Input schema (tóm tắt) | Hành vi |
| :--- | :--- | :--- |
| `memory` | `command`: `view`\|`create`\|`str_replace`\|`insert`\|`delete`\|`rename`, `path`, … | Theo spec memory tool của Messages API; path bắt buộc bắt đầu bằng `/memories`, chặn `..`, giới hạn 100 KB/file, 500 file/agent |
| `set_follow_up` | `title`, `due_in` (ISO-8601 duration) **hoặc** `due_at` (UTC), `note`, `attach_session` (bool) | Tạo `AgentTimer(FollowUp, CreatedBy=agent)`; tối thiểu 1 phút, tối đa 90 ngày; tối đa 20 timer active/agent |
| `cancel_timer` | `timer_id` | Chỉ huỷ timer của chính agent |
| `list_timers` | — | Trả timer active |
| `send_message` | `title`, `body` (markdown), `priority` | Tạo `OutboxMessage(Kind=Message)`; `DedupeKey = hash(body)` trong 24h |
| `request_input` | `question`, `options[]?`, `reason` | Deferred `Kind=Question` → run dừng với `Deferred` |
| `stay_silent` | `reason` | Đánh dấu Outcome `Silent` (phục vụ eval) |
| `run_workflow` | `workflow_id`, `input` | Tạo `WorkflowRun` qua `StartWorkflowRunCommand`; trả `runId` (agent có thể đặt follow-up để kiểm tra kết quả) |
| `get_workflow_run` | `run_id` | Trả trạng thái/kết quả run |

---

## 10. Memory

- Interface `IAgentMemoryStore` (Application) — `ViewAsync`, `ReadAsync`, `WriteAsync(path, content, expectedVersion)`, `DeleteAsync`, `RenameAsync`, `ListAsync(prefix)`.
- Implementation `DbAgentMemoryStore` trên `agent_memory_files` (optimistic concurrency bằng `Version`).
- **Seed khi tạo agent:**

```text
/memories/instructions.md          # user steer agent — luôn load
/memories/user-notes/index.md      # luôn load; chi tiết user-notes/*.md
/memories/past-messages.md         # luôn load; dispatcher cập nhật
/memories/tasks/index.md           # luôn load; tasks/{slug}.md đọc khi cần
```

- User sửa memory qua API (`UpdatedBy=user`); agent nhận thay đổi ở run kế tiếp.
- Cờ `ReadOnlyMemory` trên `PermissionProfile` cho agent xử lý nội dung bên ngoài không tin cậy.
- **Dreaming** (Phase 7, tuỳ chọn): schedule hằng đêm tạo event `system.dream` → run đặc biệt đọc tóm tắt các run 24h qua, gộp/xoá memory lỗi thời; không được gửi outbox.

---

## 11. Permissions & credential proxy

### 11.1 `IToolPermissionPolicy`

Thứ tự đánh giá (dừng ở rule đầu tiên khớp):

1. Built-in tool → `Allow` (trừ `memory` khi `ReadOnlyMemory` → chỉ cho `view`).
2. `PermissionProfile.ToolRules` (pattern glob theo `uniqueName`, matcher theo args tuỳ chọn) → `Allow` / `Deny` / `Defer`.
3. `RegisteredTool.RequiresApproval == true` hoặc `RiskLevel == High` → `Defer`.
4. `RiskLevel == Medium` và `AutoModeEnabled` → **AutoModeClassifier**: gọi model nhỏ (mặc định Haiku) với tool name/args/ngữ cảnh rút gọn → `{"decision":"allow|block|ask","reason":"..."}`; `block` → `Deny` (agent nhận lý do và tìm cách khác), `ask` → `Defer`. Classifier lỗi/timeout → `Defer` (fail-safe).
5. `RiskLevel == Medium` và auto-mode tắt → `Defer`.
6. `Low` → `Allow`.

Mọi quyết định ghi vào transcript metadata + metric `permission_decisions_total{decision}`.

### 11.2 Deferred tool call

- `PendingToolCall` lưu `ToolUseId`, args, lý do; session → `AwaitingInput`.
- `OutboxMessage(Kind=ApprovalRequest, Priority=High)` → portal card (+ Slack/Email kèm link portal).
- `POST /pending-calls/{callId}/decision` → `Decide(...)` + insert event `approval.decided` (ExternalId = callId) → ring doorbell → **202**.
- Trong lúc chờ, worker vẫn xử lý event khác của agent ở **session khác**.

### 11.3 Credential vault & proxy

- `ICredentialVault` (Application) / `DataProtectionCredentialVault` (Infrastructure) — mã hoá bằng ASP.NET Core Data Protection, key ring lưu tại `~/.agent-workflow-orchestrator/keys/`.
- `CredentialInjectingHandler : DelegatingHandler` gắn vào `HttpClient` của: `ClaudeMessagesClient`, MCP HTTP client, `SlackChannel`. Khớp `HostPattern` → set header (`HeaderName`, `HeaderPrefix` + secret).
- Agent/tool args chỉ tham chiếu **tên** credential; transcript, log, outbox đi qua `SecretRedactor` (thay chuỗi secret bằng `***`).
- API chỉ trả `Last4`, không bao giờ trả giá trị.

---

## 12. Outbox & kênh gửi

`IOutboxChannel { ChannelType Type; Task<DeliveryResult> SendAsync(OutboxMessage msg, OutboxChannelConfig cfg, CancellationToken ct); Task<DeliveryResult> SendTestAsync(OutboxChannelConfig cfg, CancellationToken ct); }`

| Kênh | Thứ tự | Chi tiết |
| :--- | :--- | :--- |
| **Portal** | 1 | Lưu trong `outbox_messages` (lịch sử + `IsRead`); push realtime qua `INotificationHub` → SSE `GET /api/v1/notifications/stream`. Luôn bật. |
| **Slack** | 2 | `SettingsJson`: `{ "mode": "IncomingWebhook" \| "BotToken", "channelId": "C123" }`. IncomingWebhook: POST URL webhook (credential `SlackWebhookUrl`). BotToken: `POST https://slack.com/api/chat.postMessage` (credential `SlackBotToken`, header `Authorization: Bearer`), Block Kit: tiêu đề, body (markdown → mrkdwn), nút link "Open in Portal". Approval request: chỉ link về portal (nút tương tác Slack ngoài phạm vi). |
| **Email** | 3 | Package mới **MailKit**. `SettingsJson`: `{ "smtpHost", "smtpPort", "useStartTls", "username", "fromAddress", "fromName", "toAddresses": [] }`, password = credential `SmtpPassword`. Template text + HTML tối giản; approval request kèm link portal. |

- Link portal cấu hình qua `AlwaysOn:PortalBaseUrl` (mặc định `http://localhost:3000`), dạng `{PortalBaseUrl}/always-on-agents/{agentId}?tab=approvals&callId={callId}`.
- Reply từ portal: `POST /notifications/{id}/reply` → event `Source=notification_reply`, `SessionId` của message gốc.

---

## 13. Refactor HITL của Workflow

**Mục tiêu:** worker không còn block; trạng thái chờ duyệt sống sót qua restart; contract với portal thay đổi tối thiểu.

| Hạng mục | Thay đổi |
| :--- | :--- |
| `WorkflowRun` (Domain) | Thêm `PendingApprovalNodeId`, `ResumeContextOutput`, `PendingDecision` (value object). Thêm `RequestApproval(nodeId, contextOutput)`, `RecordDecision(nodeId, approved, by, comment)` (trả `ExecutionErrors.ApprovalNotPending` nếu sai node), `MarkResuming()`. |
| `IWorkflowRunRepository` | Implementation mới `SqliteWorkflowRunRepository` (thay in-memory). |
| `WorkflowExecutionWorker` | Gặp tool High-risk/RequiresApproval → `RequestApproval` → lưu → publish `node.approval_required` → **return** (không `CompleteRun` SSE stream). Khi xử lý run có `PendingDecision`: bỏ qua các node `Succeeded`, khôi phục `ResumeContextOutput`, áp dụng decision (Approved → publish `node.approved` và chạy node; Rejected → `run.failed`). Startup: run đang `Running` mà không có worker xử lý (do restart) → enqueue lại. |
| `ResolveStepApprovalHandler` | Không gọi `approvalGate.TryResolveApproval` nữa: `RecordDecision` → lưu → `queue.EnqueueAsync(runId)` → trả `WorkflowRunResponse` (status `Running`). |
| Endpoint `POST /runs/{runId}/steps/{nodeId}/approval` | Giữ route & request body; trả **`202 Accepted`** + body `WorkflowRunResponse` (frontend vẫn parse được vì `apiClient` đọc JSON với mọi 2xx ≠ 204). |
| `WorkflowRunResponse` DTO | Thêm `pendingApprovalNodeId: string \| null`. |
| `IWorkflowApprovalGate`, `InMemoryWorkflowApprovalGate` | **Xoá** + bỏ đăng ký DI. |
| SSE | Event types không đổi (`node.approval_required`, `node.approved`, `run.failed`, …). Stream không bị đóng khi chờ duyệt. |

> [!WARNING]
> Sau restart, buffer SSE in-memory mất lịch sử; portal cần gọi `GET /runs/{runId}` để lấy trạng thái hiện tại rồi mới subscribe stream (xem tài liệu frontend).

---

## 14. API contract

Base: `/api/v1`. Lỗi theo RFC 9457 ProblemDetails (giữ `errorCode` như hiện tại). Tất cả endpoint mới gắn `.WithTags(...)` + `.WithName(...)` để OpenAPI sinh type cho portal (`npm run api:gen-types`).

### 14.1 Always-on agents — tag `AlwaysOnAgents`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/always-on-agents` | — | `AlwaysOnAgentSummaryDto[]` (kèm `inboxPendingCount`, `awaitingApprovalCount`, `lastRunAtUtc`, `nextTimerDueAtUtc`, `unreadCount`) |
| GET | `/always-on-agents/{id}` | — | `AlwaysOnAgentDto` |
| POST | `/always-on-agents` | `CreateAlwaysOnAgentRequest` | `201` `AlwaysOnAgentDto` |
| PUT | `/always-on-agents/{id}` | `UpdateAlwaysOnAgentRequest` | `AlwaysOnAgentDto` |
| DELETE | `/always-on-agents/{id}` | — | `204` |
| POST | `/always-on-agents/{id}/pause` · `/resume` | — | `AlwaysOnAgentDto` |
| GET | `/always-on-agents/loop-providers` | — | `LoopProviderInfoDto[]` (`provider`, `isAvailable`, `capabilities`, `unavailableReason`) |

`CreateAlwaysOnAgentRequest`:

```json
{
  "name": "Repo Watcher",
  "description": "Theo dõi issue mới và tóm tắt mỗi sáng",
  "agentId": "guid",
  "workspaceId": "guid | null",
  "loopProvider": "ClaudeMessagesApi",
  "modelOverride": null,
  "permissionProfile": {
    "autoModeEnabled": true,
    "readOnlyMemory": false,
    "toolRules": [{ "toolPattern": "github.*", "decision": "Defer" }]
  },
  "outboxPolicy": {
    "maxMessagesPerHour": 4,
    "quietHours": { "start": "22:00", "end": "07:00", "timeZone": "Asia/Ho_Chi_Minh" },
    "digestLowPriority": true
  },
  "sessionPolicy": { "maxContextTokens": 120000, "idleSessionTimeoutMinutes": 1440 },
  "runLimits": { "maxRunsPerHour": 12, "maxToolIterationsPerRun": 25 },
  "inboxStrategy": "NextRun",
  "initialInstructions": "Nội dung seed cho /memories/instructions.md"
}
```

### 14.2 Inbox — tag `AlwaysOnInbox`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| POST | `/always-on-agents/{id}/events` | `{ type, payload (json), externalId?, sessionId? }` | `202` `{ eventId, deduplicated }` |
| POST | `/hooks/{agentId}/{source}` | raw JSON; header `X-Delivery-Id` (dedupe), `X-Hook-Signature: sha256=...` (HMAC, secret theo agent) | `202` |
| GET | `/always-on-agents/{id}/events?status=&limit=&before=` | — | `AgentEventDto[]` |
| POST | `/always-on-agents/{id}/events/{eventId}/retry` | — | `202` (chỉ cho `DeadLetter`/`Failed`) |

### 14.3 Sessions & runs — tag `AlwaysOnRuns`

| Method | Route | Response |
| :--- | :--- | :--- |
| GET | `/always-on-agents/{id}/sessions?status=` | `AgentSessionSummaryDto[]` |
| GET | `/always-on-agents/{id}/sessions/{sessionId}` | `AgentSessionDto` (messages đã redact, content block render-friendly: `text`, `tool_use`, `tool_result`) |
| POST | `/always-on-agents/{id}/sessions/{sessionId}/close` | `204` |
| GET | `/always-on-agents/{id}/runs?limit=&before=` | `AgentRunDto[]` |
| GET | `/always-on-agents/{id}/runs/{runId}` | `AgentRunDto` (events đã tiêu thụ, outcome, token usage, permission decisions) |
| GET | `/always-on-agents/{id}/runs/{runId}/stream` | SSE: `run.started`, `run.text_delta`, `run.tool_call`, `run.permission`, `run.tool_result`, `run.deferred`, `run.completed`, `run.failed` |

### 14.4 Timers — tag `AlwaysOnTimers`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/always-on-agents/{id}/timers?status=` | — | `AgentTimerDto[]` |
| POST | `/always-on-agents/{id}/timers` | `{ kind, title, dueAtUtc?, cronExpression?, timeZone?, payload? }` | `201` `AgentTimerDto` (kèm `nextOccurrencesUtc[3]` cho schedule) |
| PUT | `/always-on-agents/{id}/timers/{timerId}` | như trên | `AgentTimerDto` |
| DELETE | `/always-on-agents/{id}/timers/{timerId}` | — | `204` (Cancel) |
| POST | `/always-on-agents/{id}/timers/{timerId}/fire-now` | — | `202` |
| POST | `/always-on-agents/timers/preview-cron` | `{ cronExpression, timeZone }` | `{ isValid, error?, nextOccurrencesUtc[5] }` |

### 14.5 Memory — tag `AlwaysOnMemory`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/always-on-agents/{id}/memory` | — | `MemoryFileSummaryDto[]` (path, size, version, updatedAtUtc, updatedBy) |
| GET | `/always-on-agents/{id}/memory/file?path=` | — | `MemoryFileDto` |
| PUT | `/always-on-agents/{id}/memory/file` | `{ path, content, expectedVersion }` | `MemoryFileDto`; `409` khi lệch version |
| DELETE | `/always-on-agents/{id}/memory/file?path=` | — | `204` |

### 14.6 Pending calls — tag `AlwaysOnApprovals`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/always-on-agents/{id}/pending-calls?status=` | — | `PendingToolCallDto[]` |
| GET | `/pending-calls?status=Waiting` | — | tất cả agent (cho badge toàn cục) |
| POST | `/always-on-agents/{id}/pending-calls/{callId}/decision` | `{ approved, comment?, answer? }` | `202` `PendingToolCallDto` |

### 14.7 Channels — tag `AlwaysOnChannels`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/always-on-agents/{id}/channels` | — | `OutboxChannelConfigDto[]` (settings không chứa secret; `credentialName`) |
| POST | `/always-on-agents/{id}/channels` | `{ channelType, displayName, isEnabled, minPriority, settings, credentialId? }` | `201` |
| PUT · DELETE | `/always-on-agents/{id}/channels/{channelId}` | | |
| POST | `/always-on-agents/{id}/channels/{channelId}/test` | — | `{ succeeded, error? }` |

### 14.8 Credentials — tag `Credentials`

| Method | Route | Request | Response |
| :--- | :--- | :--- | :--- |
| GET | `/credentials` | — | `CredentialDto[]` (`id`, `name`, `kind`, `hostPattern`, `headerName`, `last4`, `updatedAtUtc`) |
| POST | `/credentials` | `{ name, kind, value, hostPattern?, headerName?, headerPrefix? }` | `201` `CredentialDto` |
| PUT | `/credentials/{id}` | như trên, `value` tuỳ chọn (bỏ trống = giữ nguyên) | `CredentialDto` |
| DELETE | `/credentials/{id}` | — | `204` (`409` nếu đang được channel tham chiếu) |

### 14.9 Notifications — tag `Notifications`

| Method | Route | Response |
| :--- | :--- | :--- |
| GET | `/notifications?unreadOnly=&agentId=&kind=&before=&limit=` | `NotificationDto[]` (từ `outbox_messages`: id, agentId, agentName, kind, priority, title, body, isRead, createdAtUtc, pendingCallId?, pendingCallStatus?, sessionId?, deliveries[]) |
| GET | `/notifications/unread-count` | `{ total, byAgent: { [agentId]: n } }` |
| POST | `/notifications/{id}/read` · `/notifications/read-all` | `204` |
| POST | `/notifications/{id}/reply` | `{ body }` → `202` `{ eventId }` |
| GET | `/notifications/stream` | SSE: `notification.created`, `notification.updated`, `approval.resolved`, `agent.status_changed`, `heartbeat` (mỗi 25s) |

### 14.10 Thay đổi endpoint hiện có

| Endpoint | Thay đổi |
| :--- | :--- |
| `POST /runs/{runId}/steps/{nodeId}/approval` | `200` → **`202`**, body vẫn là `WorkflowRunResponse` |
| `WorkflowRunResponse` | thêm `pendingApprovalNodeId` |
| `GET /system/info` | thêm `features.alwaysOnAgents = true` |

---

## 15. Cấu hình

`src/Orchestrator.Api/appsettings.json`:

```json
{
  "ConnectionStrings": {
    "Orchestrator": "Data Source=~/.agent-workflow-orchestrator/orchestrator.db"
  },
  "AlwaysOn": {
    "Enabled": true,
    "PortalBaseUrl": "http://localhost:3000",
    "Inbox": { "SweepIntervalSeconds": 30, "LeaseTtlSeconds": 300, "MaxAttempts": 5, "BatchSize": 50 },
    "Scheduler": { "PollIntervalSeconds": 15 },
    "Outbox": { "PollIntervalSeconds": 5, "MaxDeliveryAttempts": 6 },
    "PendingCalls": { "DefaultExpiryHours": 72 },
    "Claude": {
      "BaseUrl": "https://api.anthropic.com",
      "DefaultModel": "claude-sonnet-4-5",
      "ClassifierModel": "claude-haiku-4-5",
      "RequestTimeoutSeconds": 120
    }
  }
}
```

> [!NOTE]
> Tên model mặc định chỉ là placeholder; chốt khi triển khai Phase 2 theo danh sách `GET /v1/models` (đã có `ModelsEndpoint` trong `ClaudeUsageService`).

Package mới (thêm vào `Directory.Packages.props`): `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.EntityFrameworkCore.Design` (migrations), `Cronos`, `MailKit`. Gỡ: `Npgsql.EntityFrameworkCore.PostgreSQL`.

---

## 16. Lộ trình theo phase

```mermaid
flowchart LR
    P0["P0 SQLite foundation"] --> P1["P1 Inbox"] --> P2["P2 Session + Claude loop"]
    P2 --> P2b["P2b AgyCli runner"]
    P2 --> P3["P3 Memory"]
    P3 --> P4["P4 Timers"]
    P2 --> P5["P5 Permissions + HITL refactor + Vault"]
    P5 --> P6["P6 Outbox: Portal → Slack → Email"]
    P4 --> P7["P7 Observability, eval, dreaming"]
    P6 --> P7
```

### P0 — Nền tảng SQLite (3–4 ngày)

| # | Task |
| :--- | :--- |
| 0.1 | Thêm/gỡ package; tạo `OrchestratorDbContext`, `IUnitOfWork`, `SqlitePragmaInterceptor`, converter `DateTimeOffset` |
| 0.2 | `IClock` (`SystemClock`, `FakeClock` cho test) |
| 0.3 | Migration khởi tạo + `MigrateAsync()` khi startup (tạo thư mục data nếu thiếu) |
| 0.4 | `SqliteWorkflowRunRepository` (steps lưu bảng con hoặc JSON), thay đăng ký in-memory |
| 0.5 | Tạo project `tests/Orchestrator.IntegrationTests` (xUnit + `WebApplicationFactory` + SQLite file tạm) |

**DoD:** app chạy, các run workflow cũ hoạt động như trước, run còn tồn tại sau restart; test kiến trúc vẫn xanh.

### P1 — Event Inbox (1 tuần)

| # | Task |
| :--- | :--- |
| 1.1 | Domain `AlwaysOnAgent`, `AgentEvent` + unit test state machine |
| 1.2 | EF configuration + migration (`always_on_agents`, `agent_events`, `inbox_leases`) |
| 1.3 | Slices: Create/Update/Get/List/Delete/Pause/Resume agent; `IngestEventCommand` (dedupe → `deduplicated=true`) |
| 1.4 | Endpoints 14.1, 14.2 (gồm webhook HMAC) |
| 1.5 | `IInboxDoorbell` (Channel), `InboxLeaseManager`, `AgentInboxWorker` (batch, retry, dead-letter, lease recovery) |
| 1.6 | `SimulatedLoopRunner` + `AgentRunOrchestrator` bản tối thiểu để chạy end-to-end |

**DoD:** gửi cùng `externalId` 2 lần → 1 event; 5 event liên tiếp → 1 run; kill process giữa run → sau restart event được xử lý lại; agent `Paused` không chạy.

### P2 — Session, run & Claude Messages loop (1–1.5 tuần)

| # | Task |
| :--- | :--- |
| 2.1 | Domain `AgentSession`, `AgentSessionMessage`, `AgentRun` + migration |
| 2.2 | `ICredentialVault` tối thiểu + `CredentialInjectingHandler` cho `api.anthropic.com` (UI credential đầy đủ ở P5) |
| 2.3 | `ClaudeMessagesClient` + `ClaudeMessagesLoopRunner` (tool-use, caching, usage, xử lý stop_reason, resilience) |
| 2.4 | `ContextBuilder` + định dạng event + `<untrusted_content>` |
| 2.5 | `AgentRunOrchestrator` đầy đủ (vòng tool-use, ghi transcript mỗi lượt, outcome) |
| 2.6 | Built-in tools: `send_message` (ghi outbox — dispatcher Portal tối giản), `stay_silent`, `run_workflow`, `get_workflow_run` |
| 2.7 | Compaction |
| 2.8 | Endpoints 14.3 + SSE run stream; `GET /loop-providers` |

**DoD:** với API key hợp lệ, event `user.message` → agent trả lời qua `send_message`; resume session khi event có `sessionId`; usage & cache token ghi vào run; test runner bằng `HttpMessageHandler` giả lập response Anthropic.

### P2b — AgyCli runner (3 ngày)

`AgyCliLoopRunner` + JSON tool protocol + capability flags; policy tự chuyển `Defer` → `Deny` cho runner không hỗ trợ mid-tool resume.

### P3 — Memory (4–5 ngày)

| # | Task |
| :--- | :--- |
| 3.1 | `AgentMemoryFile` + migration + `DbAgentMemoryStore` |
| 3.2 | Built-in `memory` tool (6 command, kiểm tra path, giới hạn kích thước) |
| 3.3 | Seed khi tạo agent (`initialInstructions`) + ContextBuilder load index files |
| 3.4 | Endpoints 14.5 (409 khi version conflict) |

**DoD:** agent ghi note ở run 1, đọc lại ở run 2 (session mới); user sửa `instructions.md` → run kế tiếp tuân theo.

### P4 — Timers (4–5 ngày)

| # | Task |
| :--- | :--- |
| 4.1 | `AgentTimer` + migration + Cronos |
| 4.2 | `AgentTimerScheduler` (transaction fire + insert event, misfire policy) |
| 4.3 | Built-in `set_follow_up`, `cancel_timer`, `list_timers` |
| 4.4 | Endpoints 14.4 + `preview-cron` |

**DoD:** schedule `0 8 * * *` Asia/Ho_Chi_Minh fire đúng giờ (test bằng `FakeClock`); fire trùng không tạo 2 event; follow-up do agent đặt đánh thức đúng session.

### P5 — Permissions, HITL refactor, credential vault (1.5–2 tuần)

| # | Task |
| :--- | :--- |
| 5.1 | `IToolPermissionPolicy` + rule engine + metric |
| 5.2 | `AutoModeClassifier` (Claude Haiku, timeout 10s, fail-safe Defer) |
| 5.3 | `PendingToolCall` + migration; luồng Defer → ApprovalRequest outbox → decision → event → resume |
| 5.4 | Built-in `request_input`; `PendingCallExpiryJob` |
| 5.5 | Endpoints 14.6 |
| 5.6 | **Refactor HITL workflow** theo mục 13; xoá `IWorkflowApprovalGate`; recovery run khi startup |
| 5.7 | Credential vault đầy đủ (Data Protection), endpoints 14.8, `SecretRedactor`, gắn handler cho MCP HTTP client |

**DoD:** tool High-risk không bao giờ chạy trước khi có decision; restart server khi đang chờ → approve → resume đúng (cả always-on lẫn workflow); secret không xuất hiện trong transcript/log/API.

### P6 — Outbox & kênh gửi (1–1.5 tuần)

| # | Task |
| :--- | :--- |
| 6.1 | `OutboxMessage`, `OutboxDelivery`, `OutboxChannelConfig` + migration |
| 6.2 | `OutboxDispatcher` (pacing, quiet hours, digest, dedupe, retry/backoff, cập nhật `past-messages.md`) |
| 6.3 | **Portal**: `INotificationHub` + endpoints 14.9 (SSE + heartbeat, read, reply) |
| 6.4 | **Slack**: IncomingWebhook + BotToken, Block Kit, test endpoint |
| 6.5 | **Email**: MailKit SMTP, template, test endpoint |
| 6.6 | Endpoints 14.7 |

**DoD:** message xuất hiện realtime trên portal; Slack/Email nhận đúng theo `MinPriority`; quiet hours dời message `Normal` nhưng không dời `ApprovalRequest`; lỗi kênh retry độc lập.

### P7 — Observability, eval, dreaming (liên tục)

- Metrics/traces (mục 18); dashboard Aspire.
- Bộ eval "độ ồn" (`tests/Orchestrator.Evals`): kịch bản event → kỳ vọng `Sent`/`Silent`; chạy thủ công với API key thật.
- Dreaming (tuỳ chọn); streaming text delta cho run stream.

**Tổng ước tính:** ~8–10 tuần cho 1 developer backend.

---

## 17. Chiến lược kiểm thử

| Tầng | Phạm vi |
| :--- | :--- |
| **Unit (Domain)** | State machine `AgentEvent`/`AgentTimer`/`AgentSession`/`PendingToolCall`/`WorkflowRun` (RequestApproval/RecordDecision); tính next occurrence theo timezone (DST); validate path memory; rule matching permission |
| **Unit (Application)** | `ContextBuilder` (thứ tự, cache breakpoint, untrusted wrap); `AgentRunOrchestrator` với `SimulatedLoopRunner` (Allow/Deny/Defer, outcome); compaction không cắt cặp tool_use/tool_result |
| **Integration** | Dedupe; 2 worker tranh lease → 1 chạy; crash recovery; batching; scheduler + FakeClock; deferred → restart → resume; HITL workflow sau restart; outbox retry; quiet hours; credential redaction; webhook HMAC sai → 401 |
| **Contract** | `ClaudeMessagesLoopRunner` với fixture JSON response (text, tool_use, max_tokens, 429 retry-after, 529) |
| **Architecture** | Mở rộng `CleanArchitectureLayerTests`: `Domain.AlwaysOn` không tham chiếu EF Core/HTTP; Application không tham chiếu Infrastructure |
| **Eval** | Độ ồn outbox; tỉ lệ dùng memory đúng; không lặp message |

---

## 18. Observability

OpenTelemetry qua `Orchestrator.ServiceDefaults`:

| Metric | Loại | Label |
| :--- | :--- | :--- |
| `alwayson_inbox_pending` | gauge | agent |
| `alwayson_inbox_lag_seconds` | histogram | agent, source |
| `alwayson_runs_total` | counter | agent, outcome |
| `alwayson_run_duration_seconds` | histogram | agent, provider |
| `alwayson_tokens_total` | counter | agent, kind (input/output/cache_read/cache_write) |
| `alwayson_permission_decisions_total` | counter | agent, decision, source (rule/risk/classifier) |
| `alwayson_pending_calls_waiting` | gauge | agent |
| `alwayson_outbox_deliveries_total` | counter | channel, status |
| `alwayson_timers_fired_total` | counter | kind |

Trace: span `alwayson.run` (con: `llm.turn`, `tool.execute`, `permission.evaluate`), liên kết với `event.id`.

---

## 19. Rủi ro & giảm thiểu

| Rủi ro | Giảm thiểu |
| :--- | :--- |
| SQLite single-writer gây `database is locked` | WAL + busy_timeout; transaction ngắn; không giữ transaction khi gọi LLM/tool |
| Chi phí token tăng không kiểm soát | `MaxRunsPerHour`, `MaxToolIterationsPerRun`, prompt caching bắt buộc, metric token theo agent |
| Prompt injection từ webhook/tool output | `<untrusted_content>`, permission policy, classifier, `ReadOnlyMemory` |
| Agent quá ồn | Mặc định `MaxMessagesPerHour=4`, quiet hours, digest, `stay_silent`, eval |
| Breaking change endpoint approval (200 → 202) | Body giữ nguyên `WorkflowRunResponse`; phối hợp release cùng portal (tài liệu 004) |
| AgyCli thiếu tool-use native | Capability flags, Deny thay Defer, cảnh báo trên UI |
| Mất SSE history sau restart | Portal luôn fetch trạng thái qua REST trước khi subscribe |

---

## 20. Ngoài phạm vi

- Postgres / multi-instance worker phân tán.
- Authentication, multi-tenant, "1 inbox/user" (chờ hệ thống auth).
- Nút tương tác trong Slack, nhận reply từ Slack/Email vào inbox (cần endpoint public).
- Claude Managed Agents.
- Kênh Telegram/Teams/SMS.
