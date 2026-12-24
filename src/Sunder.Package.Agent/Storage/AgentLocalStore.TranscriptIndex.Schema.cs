namespace Sunder.Package.Agent.Storage;

public sealed partial class AgentLocalStore
{
    private static readonly string TranscriptIndexSql = ReadMigration("agent-transcript-index.sql");
}
