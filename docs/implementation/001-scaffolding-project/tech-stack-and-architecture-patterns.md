# Tech Stack, Modern Architecture & Scaffolding Plan — Agent Workflow Orchestrator (Backend)

> **Project**: `agent-workflow-orchestrator`  
> **Role**: Backend Orchestration Engine & RESTful API Server  
> **Target Framework**: Latest .NET (**.NET 10** / LTS, compatible with .NET 8/9+ SDK)  
> **Communication**: RESTful API (OpenAPI v3.1 / Scalar) + Server-Sent Events (SSE) for real-time Agent execution telemetry  
> **Authentication**: None in Phase 001 (Designed with decoupled Middleware/Endpoint Filter seam for Phase 002+ AuthN/AuthZ)

---

## 1. Tổng Quan Nghiên Cứu (Official Documentation & Community Consensus)

### 1.1. Khuyến nghị chính thức từ Microsoft (`learn.microsoft.com`)
Từ tài liệu chính thức của Microsoft về kiến trúc ứng dụng hiện đại và hệ sinh thái AI trên .NET:
1. **Cloud-Native Orchestration với .NET Aspire**:
   - Microsoft định vị **.NET Aspire** là tiêu chuẩn mặc định cho mọi dự án .NET hiện đại thông qua 2 project cốt lõi: `*.AppHost` (quản lý local orchestration, container, service discovery) và `*.ServiceDefaults` (tích hợp sẵn OpenTelemetry, Health Checks, `Microsoft.Extensions.Http.Resilience`).
2. **Hệ sinh thái AI & Agentic Orchestration (`Microsoft.Extensions.AI` & `Microsoft Agent Framework`)**:
   - **`Microsoft.Extensions.AI` (MEAI)**: Lớp abstraction nền tảng của .NET (tương tự `Microsoft.Extensions.Logging`), cung cấp `IChatClient`, `IEmbeddingGenerator`, và `AIFunction` giúp tách biệt hoàn toàn logic hệ thống khỏi nhà cung cấp LLM cụ thể (OpenAI, Azure OpenAI, Anthropic, Ollama).
   - **Microsoft Agent Framework**: Thế hệ kế nhiệm hợp nhất sức mạnh multi-agent của *AutoGen* và tính enterprise-ready của *Semantic Kernel*. Hỗ trợ sẵn **Graph-based Workflow Engine** (Directed Acyclic Graph / Cyclic Graph với `Executors` và `Edges`), State Checkpointing, Human-in-the-Loop, và 5 mẫu điều phối chuẩn: *Sequential*, *Concurrent*, *Handoff*, *Group Chat*, và *Magentic*.
3. **ASP.NET Core Modern Web API**:
   - Ưu tiên **Minimal APIs** kết hợp với `TypedResults` (đảm bảo compile-time type safety và tự động sinh OpenAPI metadata chính xác).
   - Xử lý lỗi toàn cục theo chuẩn **RFC 9457 / RFC 7807 (`ProblemDetails`)** kết hợp cùng `IExceptionHandler`.
   - Tối ưu bộ nhớ và hiệu năng I/O với **HybridCache** (`Microsoft.Extensions.Caching.Hybrid`) và `System.Threading.Channels` cho xử lý bất đồng bộ.

### 1.2. Góc nhìn & Best Practices từ Cộng đồng Chuyên gia (.NET Architects)
Tổng hợp từ các bài viết, kiến trúc mẫu của những tác giả uy tín nhất trong cộng đồng .NET:
1. **Jimmy Bogard** (*Creator of Vertical Slice Architecture, MediatR*):
   - Chỉ ra nhược điểm của kiến trúc phân tầng truyền thống (Traditional Layered Architecture) là "fighting how applications change": một thay đổi nhỏ ở một tính năng buộc lập trình viên phải sửa 5-7 projects/layers khác nhau.
   - Đề xuất **Vertical Slice Architecture (VSA)**: Gom nhóm code theo **Use Case / Feature** thay vì theo tầng kỹ thuật. Mỗi slice tự đóng gói Endpoint, Request/Response DTO, Validator, Handler và Data Access.
2. **Milan Jovanović** (*Practical Clean Architecture & Modular Monolith Advocate*):
   - Đề xuất mô hình lai thực dụng (**Pragmatic Hybrid: Clean Architecture + Vertical Slices** trong cấu trúc **Modular Monolith**).
   - Giữ lại một tầng **`Domain` (Rich Domain Model)** tinh gọn ở lõi để bảo vệ các quy tắc nghiệp vụ cốt lõi (Invariants, Entities, Value Objects, Domain Events), trong khi tầng `Application` và `API` được tổ chức dưới dạng **Vertical Slices** theo từng module nghiệp vụ để tối đa hóa tốc độ phát triển và giảm thiểu coupling.
   - Áp dụng **Result Pattern** cho các lỗi nghiệp vụ dự kiến (Expected Domain/Validation Errors) thay vì throw exception tốn kém chi phí stack trace.
3. **Steve Smith - Ardalis** (*Author of Microsoft eShopOnWeb, Clean Architecture Templates*):
   - Nhấn mạnh **REPR Pattern (Request - Endpoint - Response)** cho API: thay vì dùng các Fat Controllers chứa hàng chục actions, mỗi HTTP Endpoint là một class độc lập, tuân thủ tuyệt đối Single Responsibility Principle (SRP).
   - Bảo vệ Domain bằng **Guard Clauses** và **Strongly-Typed IDs** để ngăn ngừa lỗi *Primitive Obsession*.
4. **Stephen Toub & David Fowler** (*Microsoft .NET Runtime & ASP.NET Core Architects*):
   - Đối với các tác vụ chạy ngầm như Agent Workflow Execution: tuyệt đối không dùng `Task.Run` fire-and-forget trong HTTP Request lifecycle. Thay vào đó, sử dụng **`System.Threading.Channels` (Bounded Channel)** kết hợp với **`BackgroundService`** để tạo hàng đợi thực thi an toàn, có kiểm soát backpressure.

---

## 2. Quyết Định Kiến Trúc Cho Agent Workflow Orchestrator

Trong ngữ cảnh phát triển hệ thống **Agent Workflow Orchestrator** (quản lý định nghĩa Agent, thiết kế đồ thị Workflow DAG, điều phối thực thi đa bước và stream trạng thái về Frontend Portal), hệ thống đòi hỏi:
- **Rich Domain Invariants**: Đồ thị Workflow cần kiểm tra tính hợp lệ chặt chẽ (chu trình, kiểu dữ liệu đầu vào/đầu ra giữa các node, trạng thái chuyển tiếp của một lượt chạy `WorkflowRun`).
- **Tốc độ mở rộng tính năng nhanh**: Các loại node mới, công cụ (tools/plugins) mới và các API quản lý cần được thêm vào mà không làm phình to các class hiện có.

### Kiến trúc lựa chọn: **Pragmatic Clean Architecture + Vertical Slices**

```mermaid
flowchart TD
    subgraph Aspire["☁️ .NET Aspire Orchestration"]
        AppHost["Orchestrator.AppHost"]
        ServiceDefaults["Orchestrator.ServiceDefaults"]
    end

    subgraph Presentation["🌐 Presentation & Execution Host"]
        Api["Orchestrator.Api<br/>(Minimal APIs / REPR Endpoints / SSE Streaming)"]
        Worker["Background Workflow Execution Engine<br/>(System.Threading.Channels + HostedService)"]
    end

    subgraph Core["🧠 Core Business & Features"]
        Application["Orchestrator.Application<br/>(Vertical Feature Slices: CQRS, Validators, Pipeline Behaviors)"]
        Domain["Orchestrator.Domain<br/>(Rich Entities: Agent, WorkflowGraph, WorkflowRun, Domain Events, Result<T>)"]
    end

    subgraph Infra["🔌 Infrastructure & External Adapters"]
        Infrastructure["Orchestrator.Infrastructure<br/>(EF Core PostgreSQL JSONB, Microsoft.Extensions.AI, Agent Runtime)"]
    end

    AppHost -.->|Orchestrates| Api
    Api --> ServiceDefaults
    Api --> Application
    Api --> Infrastructure
    Worker --> Application
    Application --> Domain
    Infrastructure --> Application
    Infrastructure --> Domain
```

### Quy tắc phụ thuộc (Dependency Rule):
- **`Orchestrator.Domain`**: Không phụ thuộc vào bất kỳ project hay thư viện hạ tầng nào (Zero external dependencies).
- **`Orchestrator.Application`**: Chỉ phụ thuộc vào `Orchestrator.Domain`. Tổ chức bên trong theo **Vertical Slices** (`Features/Agents/...`, `Features/Workflows/...`, `Features/Executions/...`). Định nghĩa các interface cổng giao tiếp (`IWorkflowExecutionQueue`, `IAgentRunner`, `IApplicationDbContext`).
- **`Orchestrator.Infrastructure`**: Phụ thuộc vào `Application` và `Domain`. Cài đặt chi tiết lưu trữ dữ liệu (EF Core / PostgreSQL), tích hợp `Microsoft.Extensions.AI` và `Microsoft Agent Framework`, cùng Background Worker xử lý hàng đợi thực thi.
- **`Orchestrator.Api`**: Entry point khởi chạy ứng dụng, cấu hình DI, Middleware pipeline, và định nghĩa các RESTful Endpoints theo mẫu REPR.

---

## 3. Chi Tiết Tech Stack (Backend)

| Thành phần | Công nghệ / Thư viện lựa chọn | Lý do lựa chọn trong ngữ cảnh Agent Orchestrator |
| :--- | :--- | :--- |
| **Runtime & SDK** | **.NET 10** (C# 14) *(Tương thích ngược .NET 8/9)* | Hiệu năng cao nhất, hỗ trợ native AOT/JIT tối ưu, cú pháp C# mới nhất (Primary Constructors, Collection Expressions, `field` keyword). |
| **Cloud-Native & Telemetry** | **.NET Aspire** (`AppHost` + `ServiceDefaults`) | Cung cấp sẵn Dashboard theo dõi Distributed Tracing, Metrics, Logs của từng bước chạy Agent (LLM calls, tool invocations) qua OpenTelemetry mà không cần cấu hình thủ công phức tạp. |
| **Web Framework** | **ASP.NET Core Minimal APIs** | Nhẹ, hiệu năng vượt trội so với MVC Controllers truyền thống, hỗ trợ `TypedResults`, Endpoint Filters và gom nhóm route (`MapGroup`) cực tốt cho Vertical Slices. |
| **AI & Agent Engine** | **`Microsoft.Extensions.AI`** + **Microsoft Agent Framework** | Chuẩn chính thức từ Microsoft để xây dựng hệ thống Multi-Agent và Graph Workflow, dễ dàng cắm (plug-and-play) nhiều LLM providers. |
| **Database & ORM** | **PostgreSQL** + **EF Core** (`Npgsql`) | PostgreSQL hỗ trợ kiểu dữ liệu **`jsonb`** cực mạnh để lưu trữ cấu trúc đồ thị `Nodes`/`Edges` linh hoạt của React Flow từ Portal gửi xuống, đồng thời hỗ trợ `pgvector` khi cần mở rộng Agent Memory. |
| **Async Queue & Background** | **`System.Threading.Channels`** + **`BackgroundService`** | Xử lý bất đồng bộ các yêu cầu chạy Workflow (`TriggerRun`) ngay trong process mà không cần gánh nặng vận hành Kafka/RabbitMQ ở giai đoạn đầu, dễ dàng nâng cấp sang Distributed Queue sau này. |
| **Real-time Streaming** | **Server-Sent Events (SSE)** (`Results.ServerSentEvents`) | Truyền tải trực tiếp (one-way stream) trạng thái của từng Node và token trả về từ Agent tới Next.js Portal qua chuẩn HTTP thuần, nhẹ và thân thiện với firewall hơn SignalR/WebSockets. |
| **Validation** | **FluentValidation** | Tách biệt rõ ràng logic kiểm tra hợp lệ của Request/Graph topology khỏi logic xử lý nghiệp vụ. |
| **API Documentation** | **`Microsoft.AspNetCore.OpenApi`** + **Scalar** | Scalar cung cấp giao diện tài liệu và thử nghiệm API hiện đại thay thế cho Swagger UI đã cũ, đồng thời xuất chuẩn OpenAPI v3.1 JSON để Frontend Next.js tự động generate TypeScript types. |
| **Testing** | **xUnit** + **NetArchTest.Rules** + **Testcontainers** | `NetArchTest` giúp kiểm tra tự động các quy tắc Clean Architecture (không cho phép Domain gọi Infrastructure) ngay trong CI/CD. |

---

## 4. Danh Mục Các Design Patterns Áp Dụng (Backend)

### 4.1. REPR Pattern (Request - Endpoint - Response)
Thay vì sử dụng Controller chứa hàng trăm dòng code, mỗi API operation được tách thành một Endpoint độc lập:
- **Request**: `record CreateWorkflowRequest(string Name, string Description, WorkflowGraphDto Graph);`
- **Endpoint**: Class cài đặt `IEndpoint` ánh xạ trực tiếp vào `IEndpointRouteBuilder` (`POST /api/v1/workflows`).
- **Response**: Trả về `Results<Created<WorkflowResponse>, ValidationProblem, ProblemHttpResult>`.

### 4.2. Vertical Slice + CQRS Pattern (Command Query Responsibility Segregation)
Mọi tính năng trong `Orchestrator.Application/Features` được chia thành các lát cắt (slices) độc lập:
- **Command Slices** (Thay đổi trạng thái: `CreateAgent`, `SaveWorkflowGraph`, `StartWorkflowRun`): Đi qua Validation Pipeline, sử dụng Rich Domain Entities để kiểm tra bất biến (invariants) và lưu xuống DB qua Unit of Work (`DbContext.SaveChangesAsync`).
- **Query Slices** (Đọc dữ liệu: `GetWorkflowById`, `ListWorkflowRuns`, `GetExecutionLogs`): Bỏ qua các bước khởi tạo Domain phức tạp, truy vấn trực tiếp qua EF Core với `.AsNoTracking()` và chiếu (project) thẳng ra Response DTO để đạt tốc độ đọc tối đa.

### 4.3. Result Pattern & RFC 9457 ProblemDetails
Không dùng `throw new Exception()` để điều khiển luồng nghiệp vụ:
- Mọi Handler trả về `Result<TValue>` hoặc `Result`.
- Các lỗi nghiệp vụ được định nghĩa tường minh qua `Error(string Code, string Description, ErrorType Type)` (ví dụ: `WorkflowErrors.CyclicGraphDetected`, `AgentErrors.ModelNotSupported`).
- Tại tầng API (`Orchestrator.Api`), một extension method `.ToProblemDetails()` sẽ tự động ánh xạ `ErrorType.Validation` -> `400 Bad Request`, `ErrorType.NotFound` -> `404 Not Found`, `ErrorType.Conflict` -> `409 Conflict` theo đúng định dạng chuẩn RFC 9457.

### 4.4. Producer-Consumer Queue Pattern cho Workflow Execution
Khi Portal gọi API `POST /api/v1/workflows/{id}/runs`:
1. **Command Handler** tạo bản ghi `WorkflowRun` với trạng thái `Queued` trong DB.
2. Đẩy `WorkflowRunId` vào `IWorkflowExecutionQueue` (bọc bên ngoài `Channel<Guid>`).
3. Trả về ngay lập tức HTTP `202 Accepted` kèm `runId` và đường dẫn SSE stream (`/api/v1/runs/{runId}/stream`) cho Frontend Portal.
4. **`WorkflowExecutionWorker` (`BackgroundService`)** đọc `runId` từ Channel, nạp đồ thị Workflow, khởi tạo DAG Executor và phát (publish) các sự kiện thay đổi trạng thái node (`NodeStarted`, `NodeOutputChunk`, `NodeCompleted`, `RunCompleted`) qua kênh Event Stream cho những client đang lắng nghe SSE.

### 4.5. Seam Pattern cho Authentication trong tương lai (No-Auth Now, Auth-Ready Later)
Mặc dù giai đoạn hiện tại **không bật Authentication**, kiến trúc được thiết kế sẵn điểm nối (Seam):
- Định nghĩa interface `ICurrentUserContext` trong `Orchestrator.Application/Common/Interfaces` (chứa `UserId`, `TenantId`, `IsAuthenticated`).
- Hiện tại đăng ký `AnonymousUserContext` (trả về một default system user cố định) trong Dependency Injection.
- Toàn bộ các nhóm Route trong Minimal API được gom qua một root group `/api/v1`. Khi bổ sung Auth ở giai đoạn sau, chỉ cần gắn `.RequireAuthorization()` lên root group và thay `AnonymousUserContext` bằng `HttpContextUserContext` đọc từ JWT/Claims mà **không phải sửa bất kỳ dòng code nào trong các Feature Slices**.

---

## 5. Cấu Trúc Thư Mục & Giải Pháp (Solution Directory Structure)

```text
agent-workflow-orchestrator/
├── src/
│   ├── Orchestrator.AppHost/                     # .NET Aspire Orchestrator (Local Dev & Infra)
│   │   ├── Program.cs                            # Khai báo Postgres, Api, và liên kết với Next.js Portal
│   │   └── Orchestrator.AppHost.csproj
│   │
│   ├── Orchestrator.ServiceDefaults/             # Cấu hình chuẩn Cloud-Native dùng chung
│   │   ├── Extensions.cs                         # OpenTelemetry, HealthChecks, ServiceDiscovery, Resilience
│   │   └── Orchestrator.ServiceDefaults.csproj
│   │
│   ├── Orchestrator.Domain/                      # Lõi nghiệp vụ thuần túy (Zero external dependencies)
│   │   ├── Common/
│   │   │   ├── Entity.cs
│   │   │   ├── AggregateRoot.cs
│   │   │   ├── IDomainEvent.cs
│   │   │   ├── Result.cs                         # Result<T> & Error primitives
│   │   │   └── Error.cs
│   │   ├── Agents/
│   │   │   ├── Agent.cs                          # Aggregate Root: Cấu hình LLM, SystemPrompt, Tools
│   │   │   ├── AgentTool.cs
│   │   │   └── AgentErrors.cs
│   │   ├── Workflows/
│   │   │   ├── Workflow.cs                       # Aggregate Root: Quản lý phiên bản và cấu trúc DAG
│   │   │   ├── WorkflowNode.cs                   # Value Object / Entity: AgentNode, ConditionNode, Start/End
│   │   │   ├── WorkflowEdge.cs                   # Value Object: Kết nối Source -> Target + Điều kiện rẽ nhánh
│   │   │   └── WorkflowErrors.cs
│   │   ├── Executions/
│   │   │   ├── WorkflowRun.cs                    # Aggregate Root: Trạng thái lượt chạy (Queued, Running, Completed, Failed)
│   │   │   ├── NodeExecutionStep.cs              # Lịch sử thực thi, input/output, token usage của từng node
│   │   │   └── ExecutionStatus.cs
│   │   └── Orchestrator.Domain.csproj
│   │
│   ├── Orchestrator.Application/                 # Tầng Use Cases tổ chức theo Vertical Slices
│   │   ├── Common/
│   │   │   ├── Behaviors/                        # LoggingBehavior, ValidationBehavior, UnhandledExceptionBehavior
│   │   │   ├── Interfaces/
│   │   │   │   ├── IApplicationDbContext.cs
│   │   │   │   ├── ICurrentUserContext.cs        # Seam cho Auth sau này (hiện dùng AnonymousUserContext)
│   │   │   │   ├── IWorkflowExecutionQueue.cs
│   │   │   │   └── IWorkflowEventStream.cs       # Pub/Sub nội bộ cho SSE streaming
│   │   │   └── Messaging/                        # ICommand, ICommandHandler, IQuery, IQueryHandler abstractions
│   │   ├── Features/
│   │   │   ├── Agents/
│   │   │   │   ├── CreateAgent/                  # CreateAgentCommand.cs, CreateAgentValidator.cs, CreateAgentHandler.cs
│   │   │   │   ├── UpdateAgent/
│   │   │   │   ├── GetAgentById/
│   │   │   │   └── ListAgents/
│   │   │   ├── Workflows/
│   │   │   │   ├── CreateWorkflow/
│   │   │   │   ├── UpdateWorkflowGraph/          # Lưu sơ đồ Nodes/Edges từ React Flow
│   │   │   │   ├── ValidateWorkflowGraph/        # Kiểm tra DAG cycle và kết nối hợp lệ
│   │   │   │   ├── GetWorkflowById/
│   │   │   │   └── ListWorkflows/
│   │   │   └── Executions/
│   │   │       ├── StartWorkflowRun/             # Đưa lượt chạy vào hàng đợi Background Channel
│   │   │       ├── CancelWorkflowRun/
│   │   │       ├── GetWorkflowRunStatus/
│   │   │       └── StreamWorkflowRunEvents/      # Cung cấp IAsyncEnumerable<ExecutionEventDto>
│   │   ├── DependencyInjection.cs
│   │   └── Orchestrator.Application.csproj
│   │
│   ├── Orchestrator.Infrastructure/              # Cài đặt hạ tầng kỹ thuật & AI Execution Runtime
│   │   ├── Persistence/
│   │   │   ├── ApplicationDbContext.cs
│   │   │   ├── Configurations/                   # EF Core Fluent API (ánh xạ JSONB cho Graph Nodes/Edges)
│   │   │   └── Migrations/
│   │   ├── AI/
│   │   │   ├── ChatClientFactory.cs              # Quản lý IChatClient (Microsoft.Extensions.AI)
│   │   │   ├── GraphWorkflowEngine.cs            # Bộ thực thi đồ thị Agent theo DAG
│   │   │   └── BuiltInTools/                     # Các công cụ mặc định cho Agent
│   │   ├── ExecutionEngine/
│   │   │   ├── ChannelWorkflowExecutionQueue.cs  # Bounded Channel<Guid>
│   │   │   ├── InMemoryWorkflowEventStream.cs    # Quản lý luồng sự kiện real-time cho SSE
│   │   │   └── WorkflowExecutionWorker.cs        # BackgroundService tiêu thụ hàng đợi
│   │   ├── Identity/
│   │   │   └── AnonymousUserContext.cs           # Cài đặt mặc định khi chưa có Auth
│   │   ├── DependencyInjection.cs
│   │   └── Orchestrator.Infrastructure.csproj
│   │
│   └── Orchestrator.Api/                         # RESTful API Host
│       ├── Endpoints/
│       │   ├── IEndpoint.cs                      # Interface tự động đăng ký REPR Endpoints
│       │   ├── EndpointExtensions.cs
│       │   ├── Agents/                           # POST, GET, PUT, DELETE /api/v1/agents
│       │   ├── Workflows/                        # POST, GET, PUT /api/v1/workflows
│       │   └── Executions/                       # POST /api/v1/workflows/{id}/runs, GET /api/v1/runs/{id}/stream (SSE)
│       ├── Middleware/
│       │   └── GlobalExceptionHandler.cs         # IExceptionHandler chuyển mọi lỗi không lường trước về RFC 9457 ProblemDetails
│       ├── Extensions/
│       │   └── ResultExtensions.cs               # Chuyển đổi Result<T> sang TypedResults / ProblemHttpResult
│       ├── Program.cs
│       ├── appsettings.json
│       └── Orchestrator.Api.csproj
│
├── tests/
│   ├── Orchestrator.Domain.UnitTests/            # Kiểm thử logic đồ thị DAG, trạng thái Run
│   ├── Orchestrator.Application.UnitTests/       # Kiểm thử các Feature Slice Handlers & Validators
│   ├── Orchestrator.Api.IntegrationTests/        # Kiểm thử REST API với WebApplicationFactory & Testcontainers
│   └── Orchestrator.ArchitectureTests/           # Kiểm thử ràng buộc kiến trúc bằng NetArchTest
│
├── Directory.Build.props                         # Quản lý cấu hình C# compiler, Nullable, ImplicitUsings tập trung
├── Directory.Packages.props                      # Central Package Management (CPM) quản lý version NuGet tại một nơi duy nhất
├── global.json                                   # Cố định phiên bản .NET SDK
└── AgentWorkflowOrchestrator.slnx                # Định dạng Solution XML mới nhất của .NET
```

---

## 6. Thiết Kế Hợp Đồng Giao Tiếp RESTful API (Contract với Next.js Portal)

Để đảm bảo giao tiếp giữa **Next.js Portal** và **.NET Orchestrator** đạt tính nhất quán, an toàn kiểu (type-safe) và dễ mở rộng:

### 6.1. Quy ước chung
- **Base URL**: `/api/v1`
- **Content-Type**: `application/json` (trừ endpoint stream sử dụng `text/event-stream`).
- **CORS Policy**: Cấu hình explicit CORS policy (`AllowPortalOrigin`) trong `Orchestrator.Api` cho phép origin của Next.js Portal (`http://localhost:3000` ở môi trường dev và domain cấu hình qua `appsettings`/biến môi trường).
- **OpenAPI Contract**: Xuất tài liệu chuẩn OpenAPI 3.1 tại `/openapi/v1.json` và giao diện tương tác Scalar tại `/scalar/v1`. Frontend sẽ dùng file `/openapi/v1.json` này để tự động sinh TypeScript types (`openapi-typescript`).

### 6.2. Các nhóm Endpoints cốt lõi (Phase 001 Scaffolding)
1. **System & Health**:
   - `GET /health` & `GET /alive` (Aspire health checks)
   - `GET /api/v1/system/info` (Trả về phiên bản Orchestrator, danh sách các AI Model Providers đã đăng ký).
2. **Agents Management (`/api/v1/agents`)**:
   - `GET /api/v1/agents`: Danh sách các Agent templates/instances (hỗ trợ phân trang & lọc).
   - `POST /api/v1/agents`: Tạo mới cấu hình Agent (Name, Role, ModelProvider, ModelId, SystemPrompt, Temperature, Tools).
   - `GET /api/v1/agents/{id}`: Chi tiết Agent.
   - `PUT /api/v1/agents/{id}`: Cập nhật cấu hình Agent.
   - `DELETE /api/v1/agents/{id}`: Xóa Agent.
3. **Workflows & DAG Graph (`/api/v1/workflows`)**:
   - `GET /api/v1/workflows`: Danh sách Workflows.
   - `POST /api/v1/workflows`: Tạo mới Workflow kèm cấu trúc đồ thị khởi tạo.
   - `GET /api/v1/workflows/{id}`: Lấy chi tiết Workflow bao gồm danh sách `nodes` (tọa độ UI, cấu hình Agent gắn với node) và `edges`.
   - `PUT /api/v1/workflows/{id}/graph`: Cập nhật toàn bộ đồ thị `nodes` và `edges` từ React Flow Canvas (kèm kiểm tra chu trình/hợp lệ).
4. **Workflow Executions & Real-time Telemetry (`/api/v1/runs`)**:
   - `POST /api/v1/workflows/{id}/runs`: Kích hoạt một lượt chạy Workflow mới với `inputPayload`. Trả về `202 Accepted` với `{ runId, status: "Queued", streamUrl }`.
   - `GET /api/v1/runs/{runId}`: Lấy trạng thái tổng thể và kết quả của từng bước (`nodeSteps`).
   - `GET /api/v1/runs/{runId}/stream`: Endpoint **Server-Sent Events (SSE)** đẩy sự kiện thời gian thực (`node.started`, `node.delta`, `node.completed`, `run.completed`, `run.failed`) về Next.js Portal để cập nhật hiệu ứng chạy trực tiếp trên sơ đồ React Flow.

---

## 7. Kế Hoạch Thực Thi Scaffolding (Step-by-Step Implementation Plan)

Kế hoạch dưới đây chia quá trình khởi tạo khung dự án (scaffolding) thành **6 bước tuần tự, rõ ràng và có kiểm chứng**:

### Bước 1: Khởi tạo Quản lý Tập trung & Solution Root
1. Tạo `global.json` (có cấu hình `rollForward: "latestMajor"` để tương thích linh hoạt với SDK trên máy dev và CI).
2. Tạo `Directory.Build.props` bật `TargetFramework`, `ImplicitUsings`, `Nullable=enable`, `TreatWarningsAsErrors=true`.
3. Tạo `Directory.Packages.props` kích hoạt **Central Package Management (`ManagePackageVersionsCentrally=true`)** để đồng bộ toàn bộ phiên bản NuGet trên tất cả các project.
4. Khởi tạo solution `AgentWorkflowOrchestrator.slnx` (hoặc `.sln`).

### Bước 2: Khởi tạo Tầng Lõi (`Orchestrator.Domain` & `Orchestrator.Application`)
1. Tạo class library `src/Orchestrator.Domain`:
   - Cài đặt các lớp cơ sở: `Entity<TId>`, `AggregateRoot<TId>`, `IDomainEvent`, `Result`, `Result<T>`, `Error`, `ErrorType`.
   - Cài đặt các thực thể cốt lõi: `Agent`, `Workflow`, `WorkflowNode`, `WorkflowEdge`, `WorkflowRun`, `NodeExecutionStep`.
   - Cài đặt thuật toán kiểm tra tính hợp lệ đồ thị cơ bản ngay trong `Workflow` aggregate (ví dụ: không có cạnh trỏ tới node không tồn tại, phát hiện chu trình nếu là DAG).
2. Tạo class library `src/Orchestrator.Application`:
   - Thiết lập các abstraction CQRS nhẹ (`ICommand`, `ICommandHandler`, `IQuery`, `IQueryHandler`) hoặc MediatR cùng Pipeline Behaviors (`ValidationBehavior`, `LoggingBehavior`).
   - Tạo các Vertical Slices mẫu đầu tiên cho cả 3 phân hệ:
     - `Features/Agents/CreateAgent` & `Features/Agents/ListAgents`
     - `Features/Workflows/CreateWorkflow`, `Features/Workflows/GetWorkflowById`, `Features/Workflows/UpdateWorkflowGraph`
     - `Features/Executions/StartWorkflowRun` & `Features/Executions/GetWorkflowRunStatus`

### Bước 3: Khởi tạo Tầng Hạ tầng (`Orchestrator.Infrastructure`)
1. Tạo class library `src/Orchestrator.Infrastructure`:
   - Thiết lập `ApplicationDbContext` (EF Core) với cấu hình lưu trữ JSONB cho metadata của Node/Edge (hỗ trợ cả In-Memory / SQLite fallback cho chế độ chạy thử nhanh không cần Docker, và PostgreSQL cho chế độ chuẩn).
   - Cài đặt `ChannelWorkflowExecutionQueue` và `InMemoryWorkflowEventStream` sử dụng `System.Threading.Channels`.
   - Cài đặt `WorkflowExecutionWorker` (`BackgroundService`) và bộ điều phối `GraphWorkflowEngine` tích hợp `Microsoft.Extensions.AI` (`IChatClient`) kèm một `SimulatedAgentChatClient` mặc định để có thể test luồng chạy đồ thị ngay sau khi scaffold mà chưa bắt buộc phải có API Key của OpenAI/Anthropic.
   - Cài đặt `AnonymousUserContext` cho `ICurrentUserContext`.

### Bước 4: Khởi tạo Tầng Giao tiếp RESTful API (`Orchestrator.Api`)
1. Tạo project Web API `src/Orchestrator.Api`:
   - Thiết lập cơ chế tự động quét và đăng ký các class cài đặt `IEndpoint` (REPR pattern).
   - Cài đặt `GlobalExceptionHandler` (`IExceptionHandler`) và `ProblemDetails` middleware.
   - Cấu hình CORS cho phép Next.js Portal (`http://localhost:3000`) gọi API và kết nối SSE.
   - Cấu hình OpenAPI v3.1 (`AddOpenApi()`) và giao diện tài liệu tương tác **Scalar** (`MapScalarApiReference()`).
   - Tạo đầy đủ các REPR Endpoints cho `/api/v1/system/info`, `/api/v1/agents`, `/api/v1/workflows`, và `/api/v1/runs/{runId}/stream`.

### Bước 5: Khởi tạo Tầng Điều phối Cloud-Native (`Orchestrator.ServiceDefaults` & `Orchestrator.AppHost`)
1. Tạo `src/Orchestrator.ServiceDefaults` cấu hình sẵn OpenTelemetry (Tracing, Metrics, Logging), Health Checks (`/health`, `/alive`), và HTTP Resilience.
2. Tạo `src/Orchestrator.AppHost` kết nối `Orchestrator.Api`, cơ sở dữ liệu PostgreSQL, và khai báo kết nối với ứng dụng frontend `agent-workflow-portal`.

### Bước 6: Khởi tạo Hệ thống Kiểm thử & Architecture Guards (`tests/`)
1. Tạo `tests/Orchestrator.ArchitectureTests` dùng `NetArchTest.Rules` để khóa chặt quy tắc phụ thuộc giữa `Domain`, `Application`, `Infrastructure`, và `Api`.
2. Tạo `tests/Orchestrator.Domain.UnitTests` kiểm thử việc tạo đồ thị `Workflow` và phát hiện lỗi cấu trúc đồ thị.
3. Chạy `dotnet build` và `dotnet test` toàn bộ solution để xác nhận project biên dịch sạch sẽ (0 warnings, 0 errors).

---

## 8. Tài Liệu Tham Khảo Chính (References)

1. **Microsoft Official Documentation**:
   - [.NET Architecture Guides & eShop Reference Application](https://dotnet.microsoft.com/en-us/learn/dotnet/architecture-guides)
   - [.NET Aspire Overview & ServiceDefaults](https://learn.microsoft.com/en-us/dotnet/aspire/get-started/aspire-overview)
   - [Microsoft.Extensions.AI Abstractions](https://learn.microsoft.com/en-us/dotnet/ai/ai-extensions)
   - [Microsoft Agent Framework Documentation](https://learn.microsoft.com/en-us/agent-framework/overview/)
   - [ASP.NET Core Minimal APIs & TypedResults Best Practices](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis)
2. **Community Architects & Thought Leaders**:
   - **Jimmy Bogard**: *Vertical Slice Architecture* & *Refactoring Contoso University*.
   - **Milan Jovanović**: *Clean Architecture vs. Vertical Slice Architecture*, *Modular Monolith with Vertical Slices*, *Result Pattern in .NET*.
   - **Steve Smith (Ardalis)**: *Clean Architecture Solution Template (`Ardalis.CleanArchitecture`)* & *FastEndpoints / REPR Pattern*.
