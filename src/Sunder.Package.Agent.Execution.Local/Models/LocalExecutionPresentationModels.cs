namespace Sunder.Package.Agent.Execution.Local;

public sealed record LocalExecutionOperationResponse(
    string? TimeoutSeconds = null,
    IReadOnlyList<LocalShellDefinition>? DetectedShells = null,
    IReadOnlyList<LocalShellDefinition>? CustomShells = null,
    [property: Sunder.Sdk.Services.SunderValueConstraints(Minimum = "0")] long? ShellCatalogRevision = null,
    string? Message = null,
    bool Success = true,
    LocalExecutionOperationError? Error = null);

public sealed record LocalExecutionOperationError(
    string Code,
    string Message,
    bool IsTransient = false,
    string? CorrelationId = null);

public sealed record LocalShellDefinition(
    string ShellId,
    string DisplayName,
    string ExecutablePath,
    string SyntaxKind,
    bool IsDetected);
