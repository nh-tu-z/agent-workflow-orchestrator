using Microsoft.Data.Sqlite;
using Orchestrator.Infrastructure.Workspaces;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class AntigravityWorkspaceSessionScannerTests
{
    [Fact]
    public void ScanSessionsForWorkspace_ShouldMatchOnlySessionsInsideWorkspaceBoundary()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agy_ws_test_{Guid.NewGuid():N}");
        var brainDir = Path.Combine(tempRoot, "brain");
        var matchingWorkspace = Path.Combine(tempRoot, "project-a");
        var siblingWorkspace = Path.Combine(tempRoot, "project-a-v2");

        Directory.CreateDirectory(brainDir);
        Directory.CreateDirectory(matchingWorkspace);
        Directory.CreateDirectory(siblingWorkspace);

        try
        {
            // Session 1: references a file inside project-a
            var session1LogDir = Path.Combine(brainDir, "11111111-1111-1111-1111-111111111111", ".system_generated", "logs");
            Directory.CreateDirectory(session1LogDir);
            var targetFileInA = Path.Combine(matchingWorkspace, "src", "Program.cs").Replace("\\", "\\\\");
            File.WriteAllLines(
                Path.Combine(session1LogDir, "transcript.jsonl"),
                [
                    """{"step_index":0,"type":"USER_INPUT","created_at":"2026-11-29T07:00:00Z","content":"<USER_REQUEST>\nImplement workspace session scanner\n</USER_REQUEST>"}""",
                    $$$"""{"step_index":1,"type":"PLANNER_RESPONSE","created_at":"2026-11-29T07:01:00Z","model":"gemini-4-neon-medium","input_tokens":1200,"cache_read_tokens":3800,"output_tokens":450,"tool_calls":[{"name":"read_file","args":{"Path":"\"{{{targetFileInA}}}\""}}]}"""
                ]);

            // Session 2: references a file inside project-a-v2 (must NOT match project-a)
            var session2LogDir = Path.Combine(brainDir, "22222222-2222-2222-2222-222222222222", ".system_generated", "logs");
            Directory.CreateDirectory(session2LogDir);
            var targetFileInAV2 = Path.Combine(siblingWorkspace, "README.md").Replace("\\", "\\\\");
            File.WriteAllLines(
                Path.Combine(session2LogDir, "transcript.jsonl"),
                [
                    """{"step_index":0,"type":"USER_INPUT","created_at":"2026-11-29T08:00:00Z","content":"<USER_REQUEST>\nSibling project session\n</USER_REQUEST>"}""",
                    $$$"""{"step_index":1,"type":"PLANNER_RESPONSE","created_at":"2026-11-29T08:01:00Z","model":"gemini-4-neon-medium","input_tokens":500,"cache_read_tokens":0,"output_tokens":100,"tool_calls":[{"name":"read_file","args":{"Path":"\"{{{targetFileInAV2}}}\""}}]}"""
                ]);

            var scanner = new AntigravityWorkspaceSessionScanner([brainDir]);

            var sessionsA = scanner.ScanSessionsForWorkspace(matchingWorkspace, forceRefresh: true);
            var sessionsAV2 = scanner.ScanSessionsForWorkspace(siblingWorkspace, forceRefresh: false);

            Assert.Single(sessionsA);
            Assert.Equal("11111111-1111-1111-1111-111111111111", sessionsA[0].SessionId);
            Assert.Equal("Implement workspace session scanner", sessionsA[0].Title);
            Assert.Equal("gemini-4-neon-medium", sessionsA[0].Model);
            Assert.Equal(1, sessionsA[0].UserTurnsCount);
            Assert.Equal(1, sessionsA[0].LlmStepsCount);
            Assert.Equal(1200, sessionsA[0].InputTokens);
            Assert.Equal(3800, sessionsA[0].CacheReadTokens);
            Assert.Equal(450, sessionsA[0].OutputTokens);
            Assert.Equal(5450, sessionsA[0].TotalTokens);
            Assert.Equal(76.0, sessionsA[0].CacheHitRatePercentage);

            Assert.Single(sessionsAV2);
            Assert.Equal("22222222-2222-2222-2222-222222222222", sessionsAV2[0].SessionId);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ScanSessionsForWorkspace_WithSummaryDb_ShouldNotLeakCrossRepoSessionToOtherWorkspace()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agy_ws_db_test_{Guid.NewGuid():N}");
        var brainDir = Path.Combine(tempRoot, "brain");
        var summaryDbPath = Path.Combine(tempRoot, "conversation_summaries.db");
        var backendWorkspace = Path.Combine(tempRoot, "agent-workflow-orchestrator");
        var frontendWorkspace = Path.Combine(tempRoot, "agent-workflow-portal");

        Directory.CreateDirectory(brainDir);
        Directory.CreateDirectory(backendWorkspace);
        Directory.CreateDirectory(frontendWorkspace);

        try
        {
            // Create synthetic conversation_summaries.db matching Antigravity schema
            using (var conn = new SqliteConnection($"Data Source={summaryDbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE conversation_summaries (
                        conversation_id TEXT PRIMARY KEY,
                        title TEXT NOT NULL DEFAULT "",
                        preview TEXT NOT NULL DEFAULT "",
                        step_count INTEGER NOT NULL DEFAULT 0,
                        last_modified_time DATETIME NOT NULL,
                        workspace_uris TEXT NOT NULL,
                        parent_conversation_id TEXT NOT NULL DEFAULT "",
                        nesting_depth INTEGER NOT NULL DEFAULT 0
                    );
                    """;
                cmd.ExecuteNonQuery();

                var backendUri = new Uri(backendWorkspace).AbsoluteUri;
                var frontendUri = new Uri(frontendWorkspace).AbsoluteUri;

                using var insert = conn.CreateCommand();
                insert.CommandText = """
                    INSERT INTO conversation_summaries
                        (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, parent_conversation_id, nesting_depth)
                    VALUES
                        ('aaaa1111-1111-1111-1111-111111111111', 'Backend Workspace Session', '', 10, '2026-11-29T07:05:00Z', $backendUris, '', 0),
                        ('bbbb2222-2222-2222-2222-222222222222', 'Frontend Only Session', '', 3, '2026-11-29T07:10:00Z', $frontendUris, '', 0);
                    """;
                insert.Parameters.AddWithValue("$backendUris", $"[\"{backendUri}\"]");
                insert.Parameters.AddWithValue("$frontendUris", $"[\"{frontendUri}\"]");
                insert.ExecuteNonQuery();
            }

            // Backend session transcript references BOTH backend AND frontend files
            var backendSessionDir = Path.Combine(brainDir, "aaaa1111-1111-1111-1111-111111111111", ".system_generated", "logs");
            Directory.CreateDirectory(backendSessionDir);
            var backendFile = Path.Combine(backendWorkspace, "README.md").Replace("\\", "\\\\");
            var frontendFile = Path.Combine(frontendWorkspace, "package.json").Replace("\\", "\\\\");
            File.WriteAllLines(
                Path.Combine(backendSessionDir, "transcript.jsonl"),
                [
                    """{"step_index":0,"type":"USER_INPUT","created_at":"2026-11-29T07:00:00Z","content":"<USER_REQUEST>Work across backend and frontend</USER_REQUEST>"}""",
                    $$$"""{"step_index":1,"type":"PLANNER_RESPONSE","created_at":"2026-11-29T07:01:00Z","model":"gemini-4-neon-medium","input_tokens":1000,"cache_read_tokens":2000,"output_tokens":300,"tool_calls":[{"name":"read_file","args":{"Path":"\"{{{backendFile}}}\""}},{"name":"read_file","args":{"Path":"\"{{{frontendFile}}}\""}}]}"""
                ]);

            var scanner = new AntigravityWorkspaceSessionScanner([brainDir], [summaryDbPath]);

            var backendSessions = scanner.ScanSessionsForWorkspace(backendWorkspace, forceRefresh: true);
            var frontendSessions = scanner.ScanSessionsForWorkspace(frontendWorkspace, forceRefresh: false);

            Assert.Single(backendSessions);
            Assert.Equal("aaaa1111-1111-1111-1111-111111111111", backendSessions[0].SessionId);
            Assert.Equal("Backend Workspace Session", backendSessions[0].Title);
            Assert.Equal(3300, backendSessions[0].TotalTokens);

            // Frontend workspace must ONLY see its own session (bbbb2222), NOT aaaa1111
            Assert.Single(frontendSessions);
            Assert.Equal("bbbb2222-2222-2222-2222-222222222222", frontendSessions[0].SessionId);
            Assert.Equal("Frontend Only Session", frontendSessions[0].Title);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
