# Implementation Plan: Workspace Session Management (Backend Scope)

> **Repository**: `agent-workflow-orchestrator` (.NET 8 — Pragmatic Clean Architecture + Vertical Slices / REPR)  
> **Feature ID**: `003-workspace`  
> **Companion Frontend Plan**: `agent-workflow-portal/docs/implementation/003-workspace/workspace-feature.md`  
> **Status**: Planned

---

## 1. Goal & Scope

Enable users to register local project directories as **Workspaces** and inspect all AI coding agent sessions (starting with Google Antigravity IDE / CLI local transcripts) that belong to each workspace folder.

### Core Requirements
1. **Workspace Registration**: Add a workspace by providing a local directory path (`folderPath`). The workspace's display name (`name`) defaults to the folder's basename (e.g., `/Users/tuhngo/agent-workflow-orchestrator` -> `agent-workflow-orchestrator`) and can optionally be overridden or renamed later.
2. **Local Directory Browsing**: Provide a safe directory-browsing endpoint so the web frontend can offer a native-like folder picker modal (since browsers cannot expose absolute OS paths from `<input webkitdirectory>`).
3. **Workspace Persistence**: Persist registered workspaces across API restarts using a lightweight local JSON file repository (`~/.agent-workflow-orchestrator/workspaces.json`).
4. **Workspace Session Discovery**: When a workspace is selected, list all Antigravity sessions associated with that folder, enriched with session title/preview, model, timestamps, turn/step counts, and token metrics (`input_tokens`, `cache_read_tokens`, `output_tokens`, `cacheHitRatePercentage`, `peakContextWindowTokens`).
5. **Clean Architecture Compliance**: Strictly preserve layer boundaries verified by `Orchestrator.ArchitectureTests`:
   - `Domain` -> no dependencies on `Application`, `Infrastructure`, or `Api`
   - `Application` -> depends only on `Domain`
   - `Infrastructure` -> depends on `Application` and `Domain` (not `Api`)
   - `Api` -> REPR Minimal API endpoints delegating to `ICommandHandler` / `IQueryHandler`

---

## 2. Architecture & Design Decisions

### 2.1 How Sessions Map to a Workspace Folder
Antigravity stores session transcripts centrally under:
- `~/.gemini/antigravity/brain/<conversation-id>/.system_generated/logs/transcript.jsonl`
- `~/.gemini/antigravity-cli/brain/<conversation-id>/.system_generated/logs/transcript.jsonl`

Because sessions are stored centrally by `conversationId` rather than inside the project directory itself, the backend resolves workspace ownership by extracting file/directory references from each session's `transcript.jsonl`:
1. **Path Normalization**: Normalize both the registered `workspace.FolderPath` and any candidate path found in a transcript using `Path.GetFullPath(...)`, trimming trailing directory separators, and comparing with OS-appropriate case sensitivity (`OrdinalIgnoreCase` on Windows/macOS, `Ordinal` on Linux).
2. **Path Extraction Signals** (in priority order):
   - `<ADDITIONAL_METADATA>` open document paths (e.g. `- /Users/.../file.cs`).
   - `tool_calls` arguments containing absolute paths (`Path`, `Cwd`, `CommandLine`, `Directory`, `TargetFile`, `SearchPath`).
   - `file:///` URIs or absolute path references in `USER_INPUT` / `PLANNER_RESPONSE`.
3. **Boundary-Safe Prefix Matching**: A session matches workspace `W` if any extracted path `P` satisfies:
   - `P == W.NormalizedPath`, OR
   - `P.StartsWith(W.NormalizedPath + Path.DirectorySeparatorChar, pathComparison)`.
   *(The trailing separator check prevents `/repo` from falsely matching `/repo-v2`.)*
4. **Session Title Extraction**: Extract the first `<USER_REQUEST>...</USER_REQUEST>` block (or first non-empty `USER_INPUT` content) and truncate cleanly to ~120 characters for display as `Title`.
5. **Incremental Caching**: Reuse the `ConcurrentDictionary<string, CachedEntry>` pattern from `AntigravityLocalTranscriptTokenAggregator` keyed by `(FileLength, LastWriteTimeUtc)` so repeated workspace clicks are sub-millisecond.

### 2.2 API Contract (`/api/v1/workspaces`)

| Method | Route | Handler | Description |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/v1/workspaces` | `ListWorkspacesQuery` | List all registered workspaces with session count & latest activity summary |
| `GET` | `/api/v1/workspaces/{id:guid}` | `GetWorkspaceByIdQuery` | Get workspace detail by ID |
| `POST` | `/api/v1/workspaces` | `CreateWorkspaceCommand` | Register a local folder as a workspace (auto-derives `name` from folder name if omitted) |
| `PUT` | `/api/v1/workspaces/{id:guid}` | `UpdateWorkspaceCommand` | Rename workspace or update description |
| `DELETE` | `/api/v1/workspaces/{id:guid}` | `DeleteWorkspaceCommand` | Remove workspace registration (does **not** delete local files) |
| `GET` | `/api/v1/workspaces/{id:guid}/sessions` | `ListWorkspaceSessionsQuery` | List all sessions belonging to the workspace folder (`?forceRefresh=bool&search=string`) |
| `GET` | `/api/v1/workspaces/browse` | `BrowseLocalDirectoriesQuery` | List subdirectories of a given path (`?path=string`) for the frontend Folder Picker modal |

---

## 3. Step-by-Step Implementation Plan

### Step 1: Domain Layer — `Workspace` Aggregate & Value Normalization
**Files to create:**
- `src/Orchestrator.Domain/Workspaces/Workspace.cs`

**Implementation details:**
1. Create `Workspace : AggregateRoot<Guid>` with properties:
   - `string Name` (display name, defaults to folder name)
   - `string FolderPath` (canonical normalized absolute path)
   - `string? Description` (optional user note)
   - `DateTimeOffset? LastScannedAtUtc`
   - Inherited `Id`, `CreatedAtUtc`, `UpdatedAtUtc` from `Entity<Guid>`
2. Add static factory `Result<Workspace> Create(string folderPath, string? name = null, string? description = null)`:
   - Validate `folderPath` is non-empty (`Error.Validation("Workspace.FolderPathRequired", ...)`).
   - Normalize `folderPath` (trim whitespace and trailing `/` or `\` unless root path like `/` or `C:\`).
   - Derive `resolvedName`: if `name` is null/whitespace, extract the folder basename using `ExtractFolderName(normalizedPath)` (handling root paths gracefully).
   - Validate `resolvedName.Length <= 120`.
3. Add domain methods:
   - `Result Rename(string name, string? description = null)`
   - `void MarkScanned(DateTimeOffset scannedAtUtc)`
   - `public static string ExtractFolderName(string folderPath)` (pure helper, unit-testable).

---

### Step 2: Application Layer — Interfaces & DTO Contracts
**Files to modify / create:**
- `src/Orchestrator.Application/Common/Interfaces/IRepositories.cs` (add `IWorkspaceRepository`)
- `src/Orchestrator.Application/Common/Interfaces/IWorkspaceSessionScanner.cs` (new)
- `src/Orchestrator.Application/Common/Interfaces/ILocalDirectoryBrowser.cs` (new)

**Implementation details:**
1. **`IWorkspaceRepository`** in `IRepositories.cs`:
   ```csharp
   public interface IWorkspaceRepository
   {
       Task<IReadOnlyList<Workspace>> ListAsync(CancellationToken cancellationToken = default);
       Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
       Task<bool> ExistsByFolderPathAsync(string normalizedFolderPath, Guid? excludeId = null, CancellationToken cancellationToken = default);
       Task AddAsync(Workspace workspace, CancellationToken cancellationToken = default);
       Task UpdateAsync(Workspace workspace, CancellationToken cancellationToken = default);
       Task DeleteAsync(Workspace workspace, CancellationToken cancellationToken = default);
   }
   ```
2. **`IWorkspaceSessionScanner`** DTOs & interface:
   - `WorkspaceSessionDto`:
     - `string SessionId`
     - `string Title`
     - `string SourceBrain`
     - `string Model`
     - `DateTimeOffset? StartedAtUtc`
     - `DateTimeOffset? UpdatedAtUtc`
     - `int UserTurnsCount`
     - `int LlmStepsCount`
     - `long InputTokens`
     - `long CacheReadTokens`
     - `long TotalPromptTokens`
     - `long OutputTokens`
     - `long TotalTokens`
     - `double CacheHitRatePercentage`
     - `long CurrentContextWindowTokens`
     - `long PeakContextWindowTokens`
     - `IReadOnlyList<string> MatchedPaths`
   - `WorkspaceSessionsSummaryDto`:
     - `Guid WorkspaceId`
     - `string WorkspaceName`
     - `string FolderPath`
     - `bool FolderExists`
     - `DateTimeOffset ScannedAtUtc`
     - `int TotalSessionsCount`
     - `long TotalTokens`
     - `IReadOnlyList<WorkspaceSessionDto> Sessions`
   - Methods:
     - `IReadOnlyList<WorkspaceSessionDto> ScanSessionsForWorkspace(string folderPath, bool forceRefresh = false);`
     - `int CountSessionsForWorkspace(string folderPath, bool forceRefresh = false);`
     - `bool DirectoryExists(string folderPath);`
3. **`ILocalDirectoryBrowser`** DTOs & interface:
   - `LocalDirectoryEntryDto(string Name, string FullPath, bool HasSubdirectories)`
   - `LocalDirectoryBrowseResultDto(string CurrentPath, string? ParentPath, string FolderName, IReadOnlyList<LocalDirectoryEntryDto> Directories)`
   - Method: `Result<LocalDirectoryBrowseResultDto> Browse(string? path = null);`

---

### Step 3: Application Layer — Vertical Slices & Validators
**Files to create / modify:**
- `src/Orchestrator.Application/Features/Workspaces/WorkspaceSlices.cs` (new)
- `src/Orchestrator.Application/DependencyInjection.cs` (register handlers)

**Slices to implement in `WorkspaceSlices.cs`:**
1. **Response DTO**:
   - `WorkspaceResponse(Guid Id, string Name, string FolderPath, string? Description, bool FolderExists, int SessionCount, DateTimeOffset? LastSessionAtUtc, DateTimeOffset CreatedAtUtc, DateTimeOffset? UpdatedAtUtc)`
2. **`ListWorkspacesQuery` + `ListWorkspacesHandler`**:
   - Fetches workspaces from `IWorkspaceRepository`.
   - Enriches each workspace with `FolderExists`, `SessionCount`, and `LastSessionAtUtc` from `IWorkspaceSessionScanner` (fast due to transcript cache).
   - Orders by `LastSessionAtUtc ?? CreatedAtUtc` descending.
3. **`GetWorkspaceByIdQuery` + `GetWorkspaceByIdHandler`**:
   - Returns `Error.NotFound("Workspace.NotFound", ...)` if missing.
4. **`CreateWorkspaceCommand` + `CreateWorkspaceValidator` + `CreateWorkspaceHandler`**:
   - Validates `FolderPath` is non-empty and exists on disk via `IWorkspaceSessionScanner.DirectoryExists(normalizedPath)` -> returns `Error.Validation("Workspace.DirectoryNotFound", ...)` if not found.
   - Checks duplicate normalized path via `ExistsByFolderPathAsync` -> returns `Error.Conflict("Workspace.AlreadyExists", ...)` if already registered.
   - Calls `Workspace.Create(normalizedPath, command.Name, command.Description)` (automatically sets `Name` to folder basename when `command.Name` is null/empty).
   - Saves via `IWorkspaceRepository.AddAsync(...)` and returns `WorkspaceResponse`.
5. **`UpdateWorkspaceCommand` + `UpdateWorkspaceValidator` + `UpdateWorkspaceHandler`**:
   - Loads workspace, calls `workspace.Rename(command.Name, command.Description)`, persists via `UpdateAsync`.
6. **`DeleteWorkspaceCommand` + `DeleteWorkspaceHandler`**:
   - Loads workspace, deletes registration via `DeleteAsync` (does not touch filesystem).
7. **`ListWorkspaceSessionsQuery(Guid WorkspaceId, bool ForceRefresh = false, string? Search = null)` + `ListWorkspaceSessionsHandler`**:
   - Loads workspace (404 if not found).
   - Calls `IWorkspaceSessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, query.ForceRefresh)`.
   - Applies optional case-insensitive `Search` filter against `Title`, `SessionId`, `Model`, and `SourceBrain`.
   - Returns `WorkspaceSessionsSummaryDto`.
8. **`BrowseLocalDirectoriesQuery(string? Path = null)` + `BrowseLocalDirectoriesHandler`**:
   - Delegates to `ILocalDirectoryBrowser.Browse(query.Path)`.
9. **DI Registration**: Register all 7 command/query handlers in `Orchestrator.Application/DependencyInjection.cs`.

---

### Step 4: Infrastructure Layer — Persistence, Session Scanner & Directory Browser
**Files to create / modify:**
- `src/Orchestrator.Infrastructure/Persistence/JsonFileWorkspaceRepository.cs` (new)
- `src/Orchestrator.Infrastructure/Workspaces/AntigravityWorkspaceSessionScanner.cs` (new)
- `src/Orchestrator.Infrastructure/Workspaces/LocalDirectoryBrowser.cs` (new)
- `src/Orchestrator.Infrastructure/DependencyInjection.cs` (register services)

**Implementation details:**
1. **`JsonFileWorkspaceRepository : IWorkspaceRepository`**:
   - Storage file path: `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agent-workflow-orchestrator", "workspaces.json")` (configurable via constructor for testing).
   - Uses `SemaphoreSlim(1, 1)` for thread safety.
   - Loads existing workspaces on first access; writes atomically (`workspaces.json.tmp` -> `File.Move(..., overwrite: true)`).
   - Stores clean DTO records (`Id`, `Name`, `FolderPath`, `Description`, `CreatedAtUtc`, `UpdatedAtUtc`, `LastScannedAtUtc`) and hydrates `Workspace` domain objects.
2. **`AntigravityWorkspaceSessionScanner : IWorkspaceSessionScanner`**:
   - Scans candidate brain directories using `AntigravityLocalTranscriptTokenAggregator.GetCandidateBrainDirectories()`.
   - Maintains a `ConcurrentDictionary<string, CachedWorkspaceTranscriptEntry>` keyed by `transcriptPath` with `(FileLength, LastWriteTimeUtc)` cache invalidation.
   - Parses each `transcript.jsonl` line-by-line (streamed with `FileShare.ReadWrite | FileShare.Delete` so live IDE sessions never lock):
     - Extracts `Title` from the first `USER_INPUT` (`<USER_REQUEST>...</USER_REQUEST>` regex, stripped & truncated to 120 chars).
     - Extracts token & turn metrics (same accurate logic as `AntigravityLocalTranscriptTokenAggregator`).
     - Extracts referenced file/directory paths:
       - Regex for `<ADDITIONAL_METADATA>` open document lines (`^- ([^\r\n(]+)`).
       - JSON inspection of `tool_calls[*].args` for path-like properties (`Path`, `Cwd`, `Directory`, `TargetFile`, `SearchPath`, `CommandLine`).
       - Normalizes extracted paths and stores a deduplicated `HashSet<string>` on the cached entry.
   - Filters cached sessions against `workspaceFolderPath` using boundary-safe prefix matching (`Equals` or `StartsWith(normalizedWorkspace + separator)`).
   - Orders matching sessions by `UpdatedAtUtc ?? StartedAtUtc` descending.
3. **`LocalDirectoryBrowser : ILocalDirectoryBrowser`**:
   - Defaults `path` to `Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)` when null/empty.
   - Resolves `Path.GetFullPath(...)`, verifies `Directory.Exists`.
   - Lists non-hidden (or optionally all) readable subdirectories sorted alphabetically, skipping unauthorized directories gracefully (`UnauthorizedAccessException` / `IOException`).
   - Computes `ParentPath` (`Directory.GetParent(currentPath)?.FullName`).
4. **DI Registration** in `Orchestrator.Infrastructure/DependencyInjection.cs`:
   - `services.AddSingleton<IWorkspaceRepository, JsonFileWorkspaceRepository>();`
   - `services.AddSingleton<IWorkspaceSessionScanner, AntigravityWorkspaceSessionScanner>();`
   - `services.AddSingleton<ILocalDirectoryBrowser, LocalDirectoryBrowser>();`

---

### Step 5: API Layer — REPR Minimal API Endpoints
**Files to create / modify:**
- `src/Orchestrator.Api/Endpoints/WorkspaceEndpoints.cs` (new — auto-discovered by `IEndpoint` assembly scanning in `Program.cs`, or verify `Program.cs` registration!)

**Implementation details:**
1. Check `Program.cs` to confirm `IEndpoint` implementations are auto-discovered via reflection.
2. Implement `WorkspaceEndpoints : IEndpoint` mapping `/workspaces` with `.WithTags("Workspaces")`:
   - `GET /browse` -> `BrowseLocalDirectories`
   - `GET /` -> `ListWorkspaces`
   - `GET /{id:guid}` -> `GetWorkspaceById`
   - `POST /` -> `CreateWorkspace` (returns `201 Created` with `/api/v1/workspaces/{id}`)
   - `PUT /{id:guid}` -> `UpdateWorkspace`
   - `DELETE /{id:guid}` -> `DeleteWorkspace` (returns `204 NoContent`)
   - `GET /{id:guid}/sessions` -> `ListWorkspaceSessions`
3. Use `result.ToProblemDetails()` consistently for all error responses (`400`, `404`, `409`).
4. Verify Scalar OpenAPI (`/openapi/v1.json` and `/scalar/v1`) exposes all new workspace endpoints and DTO schemas cleanly.

---

### Step 6: Unit & Architecture Tests
**Files to create:**
- `tests/Orchestrator.Domain.UnitTests/WorkspaceTests.cs`
- `tests/Orchestrator.Domain.UnitTests/AntigravityWorkspaceSessionScannerTests.cs`

**Test cases to cover:**
1. **`WorkspaceTests`**:
   - `Create` with `name = null` automatically extracts folder name (Unix `/Users/dev/my-app` -> `my-app`, Windows `D:\repos\my-app\` -> `my-app`).
   - `Create` with trailing slashes normalizes `FolderPath` cleanly.
   - `Create` with explicit `name` preserves custom display name.
   - `Create` with empty `folderPath` returns `Validation` error.
   - `Rename` updates `Name` and `UpdatedAtUtc`.
2. **`AntigravityWorkspaceSessionScannerTests`**:
   - Synthetic temp brain directory with mock `transcript.jsonl` files:
     - Matches session referencing `/tmp/project-a/src/file.cs` to workspace `/tmp/project-a`.
     - Does **not** falsely match `/tmp/project-a-v2/src/file.cs` to workspace `/tmp/project-a` (boundary check).
     - Correctly extracts `<USER_REQUEST>` title, model, turn count, and token totals.
     - Returns empty list when workspace has no matching sessions.
3. **Architecture Tests**:
   - Run `dotnet test tests/Orchestrator.ArchitectureTests/Orchestrator.ArchitectureTests.csproj` to confirm zero layer violations.

---

## 4. Verification Checklist

```bash
# 1. Build entire solution
dotnet build AgentWorkflowOrchestrator.sln

# 2. Run Domain & Scanner unit tests
dotnet test tests/Orchestrator.Domain.UnitTests/Orchestrator.Domain.UnitTests.csproj

# 3. Run Clean Architecture dependency tests
dotnet test tests/Orchestrator.ArchitectureTests/Orchestrator.ArchitectureTests.csproj

# 4. Run API and verify endpoints via curl / Scalar UI
dotnet run --project src/Orchestrator.Api/Orchestrator.Api.csproj
# GET  http://localhost:5080/api/v1/workspaces/browse
# POST http://localhost:5080/api/v1/workspaces  {"folderPath": "/Users/tuhngo/agent-workflow-orchestrator"}
# GET  http://localhost:5080/api/v1/workspaces
# GET  http://localhost:5080/api/v1/workspaces/{id}/sessions
```
