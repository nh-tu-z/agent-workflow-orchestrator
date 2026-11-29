# Đánh giá Kiến trúc Hệ thống theo High-Level Architecture Design (Anthropic *Building Effective AI Agents*)

- **Phạm vi đánh giá:** `agent-workflow-orchestrator` (.NET 8 Backend) & `agent-workflow-portal` (Next.js 15 / React 19 Frontend)
- **Tài liệu tham chiếu:** High-Level Architecture Design — Kiến trúc tổng thể hệ thống AI Agent & Automation (7 tầng, chuẩn hóa theo *Building Effective AI Agents* của Anthropic)
- **Ngày đánh giá:** 2026-11-29

---

## 1. Bảng tổng hợp so sánh theo 7 tầng kiến trúc

| Tầng kiến trúc (Theo tài liệu thiết kế) | Mức độ đáp ứng hiện tại | Đã có (Codebase hiện tại) | Còn thiếu / Chênh lệch chính |
| :--- | :---: | :--- | :--- |
| **Tầng 1: Agent Foundations & Single-Agent** | 🟡 ~25% | Entity `Agent` tách riêng `Role`, `SystemPrompt`, `ModelProvider/Id`, `Temperature`, `MaxTokens`, `Tools`; UI CRUD Agent Registry & Node Inspector. | Chưa có **LLM runtime & autonomous loop** (hiện đang simulate); chưa có **Agent Skills**, **Prompt template variables**, **Dynamic Model Routing**. |
| **Tầng 2: MCP & Tooling** | 🔴 ~5% | Có `Agent.Tools` (`List<string>`) và enum `WorkflowNodeType.Tool`. | Chưa có **MCP**; chưa có Tool Registry/execution, phân loại **Data / Action / Agent-as-a-Tool**, hay **Pagination & Truncation** (< 25.000 tokens). |
| **Tầng 3: Multi-Agent & Workflow Patterns** | 🟡 ~20% | DAG topology với cycle check (DFS 3 màu), Kahn topological sort, Visual Workflow Studio (`@xyflow/react`), SSE streaming. | Mới chạy **tuần tự mô phỏng**; chưa hỗ trợ **Condition branching** thực tế, **Parallel (Fan-out/Fan-in)**, **Supervisor**, **Swarm**, **Hybrid Escalation**; **cấm cycle** nên không làm được **Evaluator-Optimizer Loop**. |
| **Tầng 4: Memory & Context Management** | 🔴 ~5% | Truyền chuỗi `currentContextOutput` đơn giản giữa các node trong 1 run. | Toàn bộ dữ liệu mới là **In-Memory** (`InMemoryDataStore`); chưa có **Working Context** có cấu trúc, **Persistent/Vector Memory**, hay **Context Editing/Pruning**. |
| **Tầng 5: Observability & Tracing** | 🟢 ~50% | OpenTelemetry (Aspire `ServiceDefaults`), SSE telemetry theo node, lưu `DurationMs` & `Input/OutputSnapshot`; **vượt thiết kế** ở mảng **Quota & Local Token Tracking** (Antigravity). | Token chạy workflow đang **hard-code** (`140`/`260`); chưa có **Reasoning Trace** (thinking/tool calls), **Interaction Graph**, **quy đổi chi phí ($)** và **tỷ lệ thành công**. |
| **Tầng 6: Governance & HITL** | 🔴 ~5% | Auth seam (`AnonymousUserContext`), lịch sử `WorkflowRun` cơ bản. | Thiếu toàn bộ **Tool Safeguards (Low/Med/High)**, **HITL Approval & Pause/Resume**, **Retry limit + Escalate**, **Guardrails (PII, Prompt Injection)**, **Audit Trail** & Auth/RBAC. |
| **Tầng 7: Evaluation & Evolution Framework** | 🔴 ~10% | Có nền tảng Clean Architecture + Vertical Slices sạch, dễ mở rộng; có Unit & Architecture Tests. | Chưa có **Evals Library / Regression Testing** cho prompt/model; lõi thực thi DAG tĩnh hiện tại chưa hỗ trợ tiến hóa sang vòng lặp / multi-agent động. |

---

## 2. Những điểm khác biệt cốt lõi về định hướng thiết kế

1. **Control Plane / Visual DAG-First vs. Autonomous Agent-First**
   - **Tài liệu thiết kế** đi theo nguyên tắc *Start Simple*: tối ưu **Single-Agent với vòng lặp tự chủ (Perception → Decision → Action)** + Skills + MCP trước, rồi mới tiến hóa lên Routing → Multi-Agent → Evaluator.
   - **Hệ thống hiện tại** đang xây dựng theo hướng **Visual DAG Control Plane** trước (tạo nhiều Agent tĩnh, kéo thả thành đồ thị DAG trên Portal và chạy mô phỏng), trong khi bản thân từng node Agent **chưa có thực thi LLM hay vòng lặp tự chủ thực sự** (`src/Orchestrator.Infrastructure/ExecutionEngine/WorkflowExecutionWorker.cs`).
2. **Ràng buộc DAG cấm chu trình (Acyclic) xung đột với Evaluator-Optimizer Loop**
   - `src/Orchestrator.Domain/Workflows/Workflow.cs` chặn hoàn toàn mọi cycle (`WorkflowErrors.CyclicGraphDetected`). Điều này tốt cho Sequential Workflow nhưng **không thể biểu diễn vòng lặp Generator ↔ Evaluator** hay retry loop ở cấp đồ thị.
3. **Điểm đặc thù hệ thống hiện tại CÓ nhưng tài liệu thiết kế KHÔNG đề cập**
   - Hệ thống hiện tại có định vị riêng là **AI Coding-Agent Subscription & Quota Hub** (`agent-workflow-portal/PRODUCT.md`): kết nối tài khoản AI coding-agent (hiện hỗ trợ Google Antigravity, dự kiến mở rộng Claude/Cursor/Copilot/Codex qua `src/Orchestrator.Domain/AgentConfigs/AgentConnectionConfig.cs`), theo dõi % quota còn lại theo model và đọc local transcripts để tổng hợp input/cache/output tokens (`src/Orchestrator.Infrastructure/AgentProviders/Antigravity/AntigravityLocalTranscriptTokenAggregator.cs`).

---

## 3. Chi tiết những gì ĐÃ CÓ và CÒN THIẾU theo từng tầng

### Tầng 1: Nền tảng thiết kế & Đơn tác tử (Agent Foundations & Single-Agent)

- **Đã có:**
  - Domain entity `src/Orchestrator.Domain/Agents/Agent.cs` tách riêng cấu hình `Name`, `Role`, `ModelProvider`, `ModelId`, `SystemPrompt`, `Temperature`, `MaxTokens`, `Tools`.
  - `WorkflowNode` (`src/Orchestrator.Domain/Workflows/Workflow.cs`) có trường `PromptTemplate` và `Config`.
  - Portal có UI quản lý Agent Registry (`/agents`) và cấu hình node trong `agent-workflow-portal/src/features/workflow-studio/components/workflow-studio-workspace.tsx`.
- **Còn thiếu:**
  - **Real LLM Execution & Autonomous Loop:** `ExecuteNodeSimulationAsync` hiện chỉ trả về text giả lập + `Task.Delay(180)`.
  - **Prompt Template Engine:** Chưa có parse/render biến (VD: `{{input.objective}}`, `{{steps.planner.output}}`) và quản lý phiên bản prompt.
  - **Agent Skills:** Chưa tách tri thức chuyên ngành thành module `Skill` tái sử dụng được cho nhiều Agent.
  - **Dynamic Model Routing:** Hiện mới gán cứng model cho từng Agent, chưa tự động định tuyến theo độ phức tạp tác vụ / chi phí / quota khả dụng.

### Tầng 2: Kết nối hệ thống & Quản lý công cụ (MCP & Tooling)

- **Đã có:**
  - Khai báo tên tool dạng chuỗi (`IReadOnlyList<string> Tools`) trong `Agent` và giá trị enum `WorkflowNodeType.Tool`.
- **Còn thiếu:**
  - Toàn bộ tầng **MCP Client / Server Registry** (kết nối DB, API nghiệp vụ qua Model Context Protocol).
  - **Tool Registry & Categorization:** Chưa phân biệt `Data Tools` (read-only), `Action Tools` (side-effects), và `Agent-as-a-Tool`; UI Studio hiện cũng chưa có node `Tool`.
  - **Output Pagination & Truncation:** Chưa có cơ chế phân trang, lọc và giới hạn token đầu ra (khuyến nghị dưới 25.000 tokens) để chống tràn context.

### Tầng 3: Mô thức điều phối đa tác tử (Multi-Agent & Workflow Patterns)

- **Đã có:**
  - Mô hình hóa & validate DAG (`src/Orchestrator.Domain/Workflows/Workflow.cs`), thực thi theo thứ tự topo qua producer-consumer channel (`WorkflowExecutionWorker`) và cập nhật UI theo thời gian thực qua SSE (`src/Orchestrator.Api/Endpoints/AllEndpoints.cs`).
- **Còn thiếu:**
  - **Condition Branching thực tế:** `WorkflowNodeType.Condition` và `WorkflowEdge.ConditionExpression` mới có trên model/UI, worker chưa evaluate điều kiện để rẽ nhánh.
  - **Parallel Execution (Fan-out / Fan-in):** Worker hiện chạy `foreach` tuần tự từng node dù đồ thị có thể vẽ nhánh song song; chưa chạy theo wavefront (`Task.WhenAll`) và chưa có bước merge/reduce.
  - **Evaluator-Optimizer Loop:** Đang bị chặn bởi rule `CyclicGraphDetected` (cần cơ chế bounded loop hoặc state-graph).
  - **Supervisor (Hierarchical), Peer-to-Peer / Swarm (Blackboard / Group Chat + Effort Budget), Hybrid Escalation:** Chưa có.

### Tầng 4: Bộ nhớ & Quản lý ngữ cảnh (Memory & Context Management)

- **Đã có:**
  - Truyền `currentContextOutput` dạng `string` tuyến tính từ bước trước sang bước sau trong `src/Orchestrator.Infrastructure/ExecutionEngine/WorkflowExecutionWorker.cs`.
- **Còn thiếu:**
  - **Persistence thực sự:** Toàn bộ state đang lưu trong `src/Orchestrator.Infrastructure/Persistence/InMemoryRepositories.cs` (khởi động lại là mất).
  - **Structured Working Context:** State dạng key-value/JSON theo từng node và lịch sử hội thoại trong phiên.
  - **External / Persistent Memory:** File-based memory hoặc Vector DB xuyên phiên.
  - **Context Editing:** Tự động cắt tỉa tool calls / kết quả trung gian cũ khi gần chạm giới hạn context window.

### Tầng 5: Quan sát & Gỡ lỗi (Observability & Tracing)

- **Đã có:**
  - OpenTelemetry (metrics, tracing, logging, OTLP exporter) trong `src/Orchestrator.ServiceDefaults/Extensions.cs`.
  - SSE event stream (`run.started`, `node.started`, `node.delta`, `node.completed`, `run.completed`) + màn hình lịch sử `agent-workflow-portal/src/features/executions/components/executions-history-view.tsx` hiển thị duration, token, snapshot từng bước.
  - Theo dõi **Quota & Account Token Usage** (input, cache_read, output, peak context window) cho tài khoản Antigravity.
- **Còn thiếu:**
  - **Token & Cost thực tế cho Workflow Run:** `PromptTokens = 140`, `CompletionTokens = 260` đang hard-code; chưa có bảng giá quy đổi chi phí ($) và tổng hợp tỷ lệ thành công (success rate).
  - **Reasoning Trace:** `NodeExecutionStep` (`src/Orchestrator.Domain/Executions/WorkflowRun.cs`) chưa lưu thinking trace, lý do chọn tool, tool input/output, hay ngữ cảnh truy xuất.
  - **Interaction Graph:** Chưa ghi nhận luồng ủy quyền/thương lượng động giữa các agent.

### Tầng 6: Quản trị an toàn, Rào chắn & Can thiệp của con người (Governance & HITL)

- **Đã có:**
  - `ICurrentUserContext` (hiện đang là `AnonymousUserContext` chờ tích hợp Auth) và `TriggeredBy` trên `WorkflowRun`.
- **Còn thiếu:**
  - **Tool Safeguards:** Gán nhãn rủi ro `Low / Medium / High` cho từng tool/action dựa trên quyền đọc/ghi, khả năng hoàn tác và tác động tài chính.
  - **Human-in-the-Loop (HITL):** Chưa có trạng thái `WaitingForApproval` trong `ExecutionStatus`, chưa có cơ chế pause/resume workflow, API/UI phê duyệt, hay `retry limit` để escalate sang con người.
  - **Guardrails:** Chưa có lớp kiểm tra chống prompt injection, lọc PII, kiểm tra phạm vi đầu vào/đầu ra.
  - **Audit Trail:** Chưa có nhật ký kiểm toán bất biến (ai duyệt, tool nào đã chạy với tham số gì, quyết định nào được đưa ra).

### Tầng 7: Đánh giá & Tiến hóa (Evaluation & Evolution Framework)

- **Đã có:**
  - Nền tảng kiến trúc phần mềm tốt (Clean Architecture + Vertical Slices ở backend, Feature-Sliced ở frontend, OpenAPI typed contract) kèm Domain & Architecture Tests.
- **Còn thiếu:**
  - **Evals Library & Regression Testing:** Chưa có tập test cases phản ánh dữ liệu thực tế, evaluator/scorer, hay pipeline so sánh chất lượng trước khi cập nhật prompt hoặc model mới.

---

## 4. Lộ trình ưu tiên đề xuất

1. **P0 — Đưa hệ thống từ "mô phỏng" sang "chạy thật":**
   - Thay `InMemoryDataStore` bằng database thực (PostgreSQL/SQLite + EF Core).
   - Thay `ExecuteNodeSimulationAsync` bằng LLM runtime thực tế (VD: `Microsoft.Extensions.AI`) có **autonomous tool-calling loop**, **token usage thật**, và **template variable rendering**.
2. **P1 — Hoàn thiện Tầng 2 & 3:**
   - Tích hợp **MCP Client** + **Tool Registry** (gắn nhãn `Data`/`Action` và risk level `Low`/`Medium`/`High`, kèm output pagination & truncation < 25k tokens).
   - Nâng cấp Execution Engine hỗ trợ **Condition branching**, **Parallel wavefront (Fan-out/Fan-in)**, và **Bounded Loop** (cho Evaluator-Optimizer).
3. **P2 — Quản trị & An toàn doanh nghiệp (Tầng 5 & 6):**
   - Bổ sung **HITL Approval** (`WaitingForApproval` + UI phê duyệt trên Portal), **Reasoning Trace** (ghi tool calls/thinking vào `NodeExecutionStep`), **Cost calculation**, **Guardrails**, và **Auth + Audit Trail**.
4. **P3 — Bộ nhớ dài hạn & Đánh giá (Tầng 4 & 7):**
   - Thêm **Persistent/Vector Memory + Context Editing** và **Evals Library** để chạy regression test trước khi publish workflow/prompt mới.
