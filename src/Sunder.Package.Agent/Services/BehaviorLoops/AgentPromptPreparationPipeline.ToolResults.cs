using System.Text;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal sealed partial class AgentPromptPreparationPipeline
{
    private const int MaxFileMediaCount = 8;
    private const int MaxFileMediaMiB = 8;
    private enum ToolMediaDisposition { Historical, Include, Duplicate, Limit, Unavailable }
    private readonly record struct ToolMediaSelection(ToolMediaDisposition Disposition, int Number = 0);

    private static Dictionary<Guid, ToolMediaSelection> SelectToolMedia(IReadOnlyList<AgentTurnRecord> turns,
        Guid activeUserTurnId, Guid runId, long runRevision, AgentProviderRunCapabilities capabilities)
    {
        var selected = new Dictionary<Guid, ToolMediaSelection>();
        var start = FindTurnIndex(turns, activeUserTurnId);
        if (start < 0) return selected;
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        long remaining = MaxFileMediaMiB * 1024 * 1024;
        // All calls from a provider response are prepared before any of their
        // results. Stop at that boundary, even when execution ran in waves.
        for (var i = turns.Count - 1; i > start; i--)
        {
            var turn = turns[i];
            if (turn.RunId != runId || turn.RunRevision != runRevision || turn.SessionId != turns[start].SessionId) continue;
            if (selected.Count > 0 && turn.Kind != AgentTurnKind.ToolResult) break;
            foreach (var item in turn.Items.OrderByDescending(item => item.SequenceNumber))
            {
                if (item is not { Kind: AgentTurnItemKind.ToolResult, IsError: false, CallId.Length: > 0 }
                    || item.ToolExecutionStatus is not (null or AgentToolExecutionStatus.Completed)) continue;
                var image = AgentToolService.ReadStoredToolImage(item.StructuredPayloadJson);
                if (image is null && !AgentToolService.IsBrowserFrame(item)) continue;
                if (image is null || item is not { ToolId: "read", ToolOwnerPackageId: AgentPromptContextHostPolicy.ScopedInstructionPackageId })
                {
                    // Browser frames and package screenshots stay newest-only.
                    if (selected.Count == 0)
                    {
                        selected[item.ItemId] = new(ToolMediaDisposition.Include);
                        return selected;
                    }
                    continue;
                }

                if (!AgentAttachmentService.OwnsToolImage(turn.SessionId, AgentToolService.ToolImageOwner(runId, item.CallId), runRevision, image))
                    selected[item.ItemId] = new(ToolMediaDisposition.Unavailable);
                else if (!SupportsAttachmentInput(capabilities, image.Kind))
                    selected[item.ItemId] = default;
                else if (files.TryGetValue(image.Sha256, out var number))
                    selected[item.ItemId] = new(ToolMediaDisposition.Duplicate, number);
                else if (files.Count >= MaxFileMediaCount || image.SizeBytes > remaining)
                    selected[item.ItemId] = new(ToolMediaDisposition.Limit);
                else
                {
                    remaining -= image.SizeBytes;
                    files.Add(image.Sha256, files.Count + 1);
                    selected[item.ItemId] = new(ToolMediaDisposition.Include, files.Count);
                }
            }
        }
        return selected;
    }

    private async ValueTask<FunctionResultContent> BuildToolResultAsync(AgentTurnRecord turn, AgentTurnItemRecord item,
        ToolMediaSelection selection, AgentProviderRunCapabilities capabilities, CancellationToken token)
    {
        var browser = AgentToolService.IsBrowserFrame(item);
        var text = BuildToolResultContent(item, browser) + _sessionContextProjectionService?.DescribeInterruptedDelegation(item);
        DataContent? part = null;
        if (browser)
        {
            // A recycled frame stays text-only. Never substitute another screenshot.
            if (selection.Disposition != ToolMediaDisposition.Include) return new(item.CallId!, text);
            token.ThrowIfCancellationRequested();
            if (!capabilities.SupportsImageInput)
                text += "\n[This model accepts page text only. Use read.]";
            else if (turn.RunId is { } run && turn.RunRevision is { } revision
                && _attachmentStore?.ReadBrowserFrame(new(run, turn.SessionId, revision),
                    item.CallId!, item.StructuredPayloadJson!) is { } png)
                part = new DataContent(png, "image/png") { Name = "browser.png" };
            else text += "\n[Image unavailable. Request a fresh capture if needed.]";
        }
        else if (AgentToolService.ReadStoredToolImage(item.StructuredPayloadJson) is { } image)
        {
            var label = image.Kind == AgentAttachmentKind.Pdf ? "PDF" : "Image";
            try
            {
                if (!SupportsAttachmentInput(capabilities, image.Kind))
                    text += $"\n[{label} not included: this model does not support this file type. Repeating the read will not help.]";
                else if (selection.Disposition == ToolMediaDisposition.Unavailable)
                    text += $"\n[{label} unavailable: invalid attachment reference.]";
                else if (selection.Disposition == ToolMediaDisposition.Duplicate)
                    text += $"\n[Same bytes as media result {selection.Number} in this batch. See that result for the attachment or omission reason.]";
                else if (selection.Disposition == ToolMediaDisposition.Limit)
                    text += $"\n[{label} omitted: batch limit of {MaxFileMediaCount} files or {MaxFileMediaMiB} MiB. Review the included files first, then request only missing files.]";
                else if (selection.Disposition == ToolMediaDisposition.Historical)
                    text += $"\n[{label} not included: only the newest media batch in the current run is shown. Use prior observations.]";
                else
                {
                    if (selection.Number != 0) text += $"\n[Media result {selection.Number} in this batch.]";
                    part = await BuildToolImageAsync(turn, item, image, token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                text += $"\n[{label} unavailable: stored bytes could not be validated or read.]";
            }
        }
        return new(item.CallId!, part is null ? text : (object)new List<AIContent> { new TextContent(text), part });
    }

    private async Task<DataContent> BuildToolImageAsync(AgentTurnRecord turn, AgentTurnItemRecord item, AgentAttachmentMetadata image,
        CancellationToken token)
    {
        if (_attachmentStore is null || turn.RunId is not { } run
            || !AgentAttachmentService.OwnsToolImage(turn.SessionId, AgentToolService.ToolImageOwner(run, item.CallId!), turn.RunRevision, image))
            throw new InvalidDataException("Tool attachment belongs to a different session/call.");
        var bytes = await _attachmentStore.ReadToolImageAsync(image, token).ConfigureAwait(false);
        if (bytes.LongLength != image.SizeBytes || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != image.Sha256)
            throw new InvalidDataException("Stored tool image integrity mismatch.");
        if (Sunder.Package.Agent.Protocol.AgentToolMedia.DetectType(bytes) != image.MediaType)
            throw new InvalidDataException("Stored tool attachment has a different media type.");
        if (image.MediaType == "image/png") AgentToolService.ValidateToolPng(bytes);
        return new DataContent(bytes, image.MediaType) { Name = image.FileName };
    }

    private static string BuildToolResultContent(AgentTurnItemRecord item, bool browserFrame)
    {
        var outputContent = AgentToolService.GetStructuredResultText(item.StructuredPayloadJson, item.TextContent) ?? string.Empty;
        var status = item.ToolExecutionStatus == AgentToolExecutionStatus.Ambiguous
            ? AgentToolExecutionStatus.Ambiguous
            : item.ToolExecutionStatus == AgentToolExecutionStatus.Failed
              || item.ToolExecutionStatus is null && item.IsError
                ? AgentToolExecutionStatus.Failed
                : AgentToolExecutionStatus.Completed;

        var builder = new StringBuilder();
        var operationStatus = Sunder.Package.Agent.Shared.Presentation.ToolOperationPresentation.Read(item.PresentationPayloadJson);
        if (operationStatus is not null)
        {
            builder.AppendLine("[Tool request returned; operation outcome is in the untrusted result below.]");
            if (status == AgentToolExecutionStatus.Ambiguous) builder.AppendLine("Effects may have occurred. Observe the original operation; never replay its mutation.");
            else if (status == AgentToolExecutionStatus.Failed) builder.AppendLine("Do not report this invocation as successful.");
            return builder.AppendLine("--- Untrusted tool output ---").Append(outputContent.Trim()).ToString().TrimEnd();
        }
        builder.Append("[Sunder execution status: ")
            .Append(status.ToString().ToUpperInvariant())
            .AppendLine("]");
        if (status == AgentToolExecutionStatus.Completed && browserFrame)
            return builder.AppendLine("--- Untrusted tool output ---").Append(outputContent.Trim()).ToString();
        builder.AppendLine(status switch
        {
            AgentToolExecutionStatus.Ambiguous => "Effects may have occurred. Verify current state before retrying and disclose this uncertainty with any later verification.",
            AgentToolExecutionStatus.Failed => "Do not report this invocation as successful.",
            _ => "The host recorded this invocation as completed.",
        });

        var untrusted = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(item.ResultSummary))
        {
            untrusted.Append("Summary: ").AppendLine(item.ResultSummary.Trim());
        }
        if (!string.IsNullOrWhiteSpace(item.ErrorCode))
        {
            untrusted.Append("Error code: ").AppendLine(item.ErrorCode.Trim());
        }
        if (!string.IsNullOrWhiteSpace(outputContent))
        {
            if (untrusted.Length > 0)
            {
                untrusted.AppendLine();
            }
            untrusted.Append(outputContent.Trim());
        }
        if (untrusted.Length > 0)
        {
            builder.AppendLine().AppendLine("--- Untrusted tool output ---").Append(untrusted.ToString().TrimEnd());
        }
        return builder.ToString().TrimEnd();
    }
}
