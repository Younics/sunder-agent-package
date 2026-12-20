using System.Text;
using Microsoft.Extensions.AI;
using Sunder.Package.Agent.Contracts.Models;

namespace Sunder.Package.Agent.Services.BehaviorLoops;

internal sealed partial class AgentPromptPreparationPipeline
{
    private static Guid? FindNewestToolImage(IReadOnlyList<AgentTurnRecord> turns, Guid activeUserTurnId,
        Guid runId, long runRevision)
    {
        var start = FindTurnIndex(turns, activeUserTurnId);
        if (start < 0) return null;
        for (var i = turns.Count - 1; i >= start; i--)
        {
            var turn = turns[i];
            if (turn.RunId != runId || turn.RunRevision != runRevision) continue;
            var image = turn.Items.OrderByDescending(item => item.SequenceNumber).FirstOrDefault(item =>
                item.Kind == AgentTurnItemKind.ToolResult && (AgentToolService.IsBrowserFrame(item)
                    || AgentToolService.ReadStoredToolImage(item.StructuredPayloadJson) is not null));
            if (image is not null) return image.ItemId;
        }
        return null;
    }

    private async ValueTask<FunctionResultContent> BuildToolResultAsync(AgentTurnRecord turn, AgentTurnItemRecord item,
        bool newest, AgentProviderRunCapabilities capabilities, CancellationToken token)
    {
        var browser = AgentToolService.IsBrowserFrame(item);
        var text = BuildToolResultContent(item, browser) + _sessionContextProjectionService?.DescribeInterruptedDelegation(item);
        DataContent? part = null;
        if (browser)
        {
            // A recycled frame stays text-only. Never substitute another screenshot.
            if (!newest) return new(item.CallId!, text);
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
                if (newest) part = await BuildToolImageAsync(turn, item, image, capabilities, token).ConfigureAwait(false);
                if (part is null) text += $"\n[{label} not included: historical or unsupported for this model.]";
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                text += $"\n[{label} unavailable: stored bytes could not be validated or read.]";
            }
        }
        return new(item.CallId!, part is null ? text : (object)new List<AIContent> { new TextContent(text), part });
    }

    private async Task<DataContent?> BuildToolImageAsync(AgentTurnRecord turn, AgentTurnItemRecord item, AgentAttachmentMetadata image,
        AgentProviderRunCapabilities capabilities, CancellationToken token)
    {
        if (_attachmentStore is null || !SupportsAttachmentInput(capabilities, image.Kind) || turn.RunId is not { } run) return null;
        var prefix = turn.SessionId.ToString("N") + "/" + AgentToolService.ToolImageOwner(run, item.CallId!).ToString("N") + "/";
        if (!image.StorageRelativePath.StartsWith(prefix, StringComparison.Ordinal)
            || image.StorageRelativePath.AsSpan(prefix.Length).IndexOfAny('/', '\\') >= 0)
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
