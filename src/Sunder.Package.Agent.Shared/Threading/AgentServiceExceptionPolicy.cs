using System.Runtime.InteropServices;

namespace Sunder.Package.Agent;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class AgentServiceExceptionPolicy
{
    internal static bool IsFatal(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OutOfMemoryException or StackOverflowException or AccessViolationException or SEHException)
                return true;
            // The first aggregate child is also InnerException. Visit it once.
            if (current is AggregateException aggregate)
                return aggregate.InnerExceptions.Any(IsFatal);
        }
        return false;
    }
}
