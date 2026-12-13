using System.Globalization;

namespace Sunder.Agent.Execution.Common;

// An explicit target built-in, never a classification of arbitrary shell text.
internal sealed record LoopbackServerCommand(string Directory, int Port)
{
    private const string Name = "sunder:serve";
    internal const string Usage = "Use sunder:serve PORT (1024–65535) with an explicit workspace workingDirectory.";

    private static bool IsRequested(string command)
    {
        var text = command.AsSpan().TrimStart();
        return text.StartsWith(Name, StringComparison.Ordinal)
            && (text.Length == Name.Length || char.IsWhiteSpace(text[Name.Length]));
    }

    internal static void RejectUnary(string command)
    {
        if (IsRequested(command))
            throw new InvalidOperationException("A managed server requires a live command ticket.");
    }

    // Null means ordinary shell. A malformed built-in must never fall through to it.
    internal static LoopbackServerCommand? Parse(string command, string? directory)
    {
        if (!IsRequested(command)) return null;
        if (string.IsNullOrWhiteSpace(directory) || directory.Any(char.IsControl)
            || !command.StartsWith(Name + " ", StringComparison.Ordinal) || command.Contains('\0')
            || !int.TryParse(command.AsSpan(Name.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1024 or > 65535)
            throw new ArgumentException(Usage);
        return new(directory, port);
    }
}
