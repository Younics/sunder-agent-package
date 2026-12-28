namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    internal const int SubmissionVersion = 5;
    internal const string SubmissionName = "caller-scoped-session-inputs";
    internal const string SubmissionChecksum = "a6441b26527128fb1785279f94588a61f5949d3ca426661734a591f8e6400bf6";

    // Rebuild the v4 inbox to allow explicitly authorized package steering.
    // Row order, retry keys and already-delivered run links must survive.
    private static readonly string SubmissionSql = ReadMigration("agent-submissions-5.sql");
}
