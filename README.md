# Agent Workflow Orchestrator (Backend API)

.NET 8 backend service for the **Agent Workflow Orchestrator**, built with Pragmatic Clean Architecture + Vertical Slices (REPR pattern). It powers DAG workflow execution, SSE real-time run telemetry, specialist agent registry, and AI coding agent quota monitoring (Google Antigravity Cloud Code API).

---

## Prerequisites

- **.NET 8 SDK** (`8.0.x` or later)
  ```powershell
  dotnet --version
  ```

---

## Quick Start: Run the Backend Service

From the repository root (`d:\agent-workflow-orchestrator`):

### Option 1: Standard Run (Port `5080`)
Uses the default `http` profile in `src/Orchestrator.Api/Properties/launchSettings.json` (`http://localhost:5080`):

```powershell
dotnet run --project src/Orchestrator.Api/Orchestrator.Api.csproj
```

### Option 2: Hot-Reload Watch Mode (Recommended for Development)
Automatically recompiles and restarts when C# files change:

```powershell
dotnet watch --project src/Orchestrator.Api/Orchestrator.Api.csproj
```

### Option 3: Explicit URL Override
If running with `--no-launch-profile` or in a custom environment:

```powershell
dotnet run --project src/Orchestrator.Api/Orchestrator.Api.csproj --urls "http://localhost:5080"
```

---

## Key Service URLs

Once running on `http://localhost:5080`:

| Endpoint / UI | URL | Description |
| :--- | :--- | :--- |
| **API Base URL (v1)** | `http://localhost:5080/api/v1` | Root route group expected by `agent-workflow-portal` |
| **Scalar API Reference UI** | `http://localhost:5080/scalar/v1` | Interactive API documentation & request tester |
| **OpenAPI 3.0 Spec JSON** | `http://localhost:5080/openapi/v1.json` | Raw OpenAPI specification document |
| **System Info** | `http://localhost:5080/api/v1/system/info` | Service metadata, version, and supported providers |
| **Health Check** | `http://localhost:5080/health` | Aspire health check probe |
| **Liveness Probe** | `http://localhost:5080/alive` | Aspire liveness probe |

---

## Connecting with the Frontend Portal (`agent-workflow-portal`)

The Next.js frontend (`d:\agent-workflow-portal`) connects to `http://localhost:5080` by default (`NEXT_PUBLIC_API_BASE_URL=http://localhost:5080`) and is pre-authorized via CORS (`http://localhost:3000` and `http://127.0.0.1:3000`).

1. **Terminal 1 — Start Backend API (`5080`)**:
   ```powershell
   cd d:\agent-workflow-orchestrator
   dotnet run --project src/Orchestrator.Api/Orchestrator.Api.csproj
   ```
2. **Terminal 2 — Start Frontend Portal (`3000`)**:
   ```powershell
   cd d:\agent-workflow-portal
   npm run dev
   ```

---

## Running Tests

Run all unit and architecture tests across the solution:

```powershell
# Domain & Antigravity token extraction unit tests
dotnet test tests/Orchestrator.Domain.UnitTests/Orchestrator.Domain.UnitTests.csproj

# Clean Architecture layer dependency tests
dotnet test tests/Orchestrator.ArchitectureTests/Orchestrator.ArchitectureTests.csproj
```

---

## Project Structure

```text
d:\agent-workflow-orchestrator
├── src/
│   ├── Orchestrator.Domain/           # Enterprise domain entities, value objects, Result<T> & Error primitives
│   ├── Orchestrator.Application/      # Vertical feature slices (AgentConfigs, Agents, Workflows, Executions)
│   ├── Orchestrator.Infrastructure/   # Repositories, DAG execution worker, Antigravity OAuth & Cloud Code service
│   ├── Orchestrator.ServiceDefaults/  # OpenTelemetry, health checks, service discovery, HTTP resilience
│   ├── Orchestrator.Api/              # Minimal API REPR endpoints (/api/v1), CORS, ProblemDetails, Scalar OpenAPI
│   └── Orchestrator.AppHost/          # .NET Aspire local orchestration manifest
└── tests/
    ├── Orchestrator.Domain.UnitTests/ # Unit tests for DAG validation, quota parsing, and local token extraction
    └── Orchestrator.ArchitectureTests/# Layer dependency enforcement tests
```