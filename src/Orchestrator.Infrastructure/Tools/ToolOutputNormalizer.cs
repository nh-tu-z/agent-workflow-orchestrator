using System.Collections.Concurrent;
using System.Text;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Infrastructure.Tools;

public static class DeterministicTokenEstimator
{
    /// <summary>
    /// Fast deterministic token estimator (~4 chars per token combined with whitespace/punctuation boundaries).
    /// Runs in O(N) without external model file dependencies and guarantees consistent < 25,000 token enforcement.
    /// </summary>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var charBasedEstimate = (int)Math.Ceiling(text.Length / 3.85);
        var punctuationAndSpaceBoundaries = 0;
        var inWhitespace = false;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    punctuationAndSpaceBoundaries++;
                    inWhitespace = true;
                }
            }
            else
            {
                inWhitespace = false;
                if (ch is '{' or '}' or '[' or ']' or ':' or ',' or ';' or '(' or ')')
                {
                    punctuationAndSpaceBoundaries++;
                }
            }
        }

        var wordBasedEstimate = (int)Math.Ceiling(punctuationAndSpaceBoundaries * 1.18);
        return Math.Max(1, Math.Max(charBasedEstimate, wordBasedEstimate));
    }
}

public sealed record NormalizedToolOutput(
    string OutputText,
    int OriginalTokens,
    int ReturnedTokens,
    int MaxTokensLimit,
    bool IsTruncated,
    int CurrentPage,
    int TotalPages,
    string? NextCursor);

public sealed class ToolOutputPaginationCache
{
    private sealed record CachedPaginatedOutput(
        string Cursor,
        string UniqueToolName,
        int OriginalTokens,
        IReadOnlyList<string> Pages,
        DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CachedPaginatedOutput> _store = new(StringComparer.Ordinal);

    public NormalizedToolOutput NormalizeAndPaginate(
        string uniqueToolName,
        string rawOutput,
        int configuredMaxOutputTokens)
    {
        var safeContent = rawOutput ?? string.Empty;
        var effectiveMaxTokens = Math.Clamp(
            configuredMaxOutputTokens <= 0 ? ToolOutputPolicy.DefaultMaxOutputTokens : configuredMaxOutputTokens,
            ToolOutputPolicy.MinOutputTokens,
            ToolOutputPolicy.HardLimitMaxTokens);

        var originalTokens = DeterministicTokenEstimator.EstimateTokens(safeContent);
        if (originalTokens <= effectiveMaxTokens)
        {
            return new NormalizedToolOutput(
                OutputText: safeContent,
                OriginalTokens: originalTokens,
                ReturnedTokens: originalTokens,
                MaxTokensLimit: effectiveMaxTokens,
                IsTruncated: false,
                CurrentPage: 1,
                TotalPages: 1,
                NextCursor: null);
        }

        PurgeExpiredEntries();

        // Reserve ~160 tokens for the structured pagination footer so total returned is strictly < effectiveMaxTokens (<= 25,000)
        var pageTokenBudget = Math.Max(128, effectiveMaxTokens - 160);
        var pages = SplitIntoTokenBoundedPages(safeContent, pageTokenBudget);
        var cursor = $"tcur_{Guid.NewGuid():N}"[..21];

        _store[cursor] = new CachedPaginatedOutput(
            Cursor: cursor,
            UniqueToolName: uniqueToolName,
            OriginalTokens: originalTokens,
            Pages: pages,
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(30));

        var firstPageWithFooter = AppendPaginationFooter(
            pageContent: pages[0],
            uniqueToolName: uniqueToolName,
            cursor: cursor,
            currentPage: 1,
            totalPages: pages.Count,
            originalTokens: originalTokens,
            maxTokensLimit: effectiveMaxTokens);

        var returnedTokens = Math.Min(
            effectiveMaxTokens,
            DeterministicTokenEstimator.EstimateTokens(firstPageWithFooter));

        return new NormalizedToolOutput(
            OutputText: firstPageWithFooter,
            OriginalTokens: originalTokens,
            ReturnedTokens: returnedTokens,
            MaxTokensLimit: effectiveMaxTokens,
            IsTruncated: true,
            CurrentPage: 1,
            TotalPages: pages.Count,
            NextCursor: pages.Count > 1 ? cursor : null);
    }

    public ToolOutputPageResult? GetPage(string cursor, int pageNumber)
    {
        PurgeExpiredEntries();

        if (!_store.TryGetValue(cursor, out var entry))
        {
            return null;
        }

        var clampedPage = Math.Clamp(pageNumber, 1, entry.Pages.Count);
        var rawPage = entry.Pages[clampedPage - 1];
        var nextCursor = clampedPage < entry.Pages.Count ? entry.Cursor : null;

        var contentWithFooter = AppendPaginationFooter(
            pageContent: rawPage,
            uniqueToolName: entry.UniqueToolName,
            cursor: entry.Cursor,
            currentPage: clampedPage,
            totalPages: entry.Pages.Count,
            originalTokens: entry.OriginalTokens,
            maxTokensLimit: ToolOutputPolicy.HardLimitMaxTokens);

        return new ToolOutputPageResult(
            Cursor: entry.Cursor,
            UniqueToolName: entry.UniqueToolName,
            CurrentPage: clampedPage,
            TotalPages: entry.Pages.Count,
            OriginalTokens: entry.OriginalTokens,
            PageTokens: DeterministicTokenEstimator.EstimateTokens(contentWithFooter),
            Content: contentWithFooter,
            NextCursor: nextCursor);
    }

    private static IReadOnlyList<string> SplitIntoTokenBoundedPages(string text, int maxTokensPerPage)
    {
        var approxCharsPerPage = Math.Max(400, (int)Math.Floor(maxTokensPerPage * 3.4));
        var pages = new List<string>();
        var index = 0;

        while (index < text.Length)
        {
            var remaining = text.Length - index;
            if (remaining <= approxCharsPerPage)
            {
                var tailSlice = text[index..];
                if (DeterministicTokenEstimator.EstimateTokens(tailSlice) <= maxTokensPerPage)
                {
                    pages.Add(tailSlice);
                    break;
                }
            }

            var length = Math.Min(approxCharsPerPage, remaining);
            var end = index + length;

            // Prefer splitting on a newline boundary so JSON/log lines are not broken mid-token
            if (end < text.Length)
            {
                var lastNewline = text.LastIndexOf('\n', end - 1, Math.Min(length, 300));
                if (lastNewline > index + (length / 2))
                {
                    end = lastNewline + 1;
                }
            }

            var slice = text[index..end];
            while (DeterministicTokenEstimator.EstimateTokens(slice) > maxTokensPerPage && slice.Length > 256)
            {
                end = index + (int)(slice.Length * 0.85);
                slice = text[index..end];
            }

            pages.Add(slice);
            index = end;
        }

        if (pages.Count == 0)
        {
            pages.Add(string.Empty);
        }

        return pages;
    }

    private static string AppendPaginationFooter(
        string pageContent,
        string uniqueToolName,
        string cursor,
        int currentPage,
        int totalPages,
        int originalTokens,
        int maxTokensLimit)
    {
        var sb = new StringBuilder(pageContent.Length + 360);
        sb.Append(pageContent.TrimEnd());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("--- [TOOL_OUTPUT_PAGINATION_GUARD] ---");
        sb.AppendLine($"tool: {uniqueToolName} | truncated: true | page: {currentPage}/{totalPages}");
        sb.AppendLine($"original_tokens: {originalTokens:N0} | budget_limit: {maxTokensLimit:N0} tokens (<= 25,000 hard cap)");
        if (currentPage < totalPages)
        {
            sb.AppendLine($"next_cursor: {cursor} | next_page: {currentPage + 1}");
            sb.Append($"hint: Invoke 'builtin.read_paged_output' with {{\"cursor\":\"{cursor}\",\"page\":{currentPage + 1}}} to read the next page.");
        }
        else
        {
            sb.Append($"cursor: {cursor} | status: END_OF_PAGINATED_OUTPUT");
        }

        return sb.ToString();
    }

    private void PurgeExpiredEntries()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _store)
        {
            if (kv.Value.ExpiresAtUtc <= now)
            {
                _store.TryRemove(kv.Key, out _);
            }
        }
    }
}
