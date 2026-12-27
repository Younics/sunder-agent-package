using System.Text;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Tools.Shell;

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal static class ShellDisplayText
{
    // Ignore terminal control sequences only at presentation time. Keep the
    // issuer's bytes and offsets intact in the journal and the tool result.
    internal static string Clean(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\x1b' && i + 1 < text.Length && text[i + 1] is '[' or ']' or 'P' or '^' or '_')
                c = (char)(text[++i] + 0x40);
            if (c == '\u009b')
            {
                while (i + 1 < text.Length && text[i + 1] is >= ' ' and <= '?') i++;
                if (i + 1 < text.Length && text[i + 1] is >= '@' and <= '~') i++;
            }
            else if (c is '\u009d' or '\u0090' or '\u009e' or '\u009f')
            {
                while (i + 1 < text.Length && text[i + 1] is not ('\r' or '\n'))
                {
                    if (text[++i] is '\a' or '\u009c') break;
                    if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '\\') { i++; break; }
                }
            }
            else if (c is '\r' or '\n' or '\t' || !char.IsControl(c)) result.Append(c);
        }
        return result.ToString();
    }
}
