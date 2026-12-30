using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Services;

namespace Sunder.Package.Agent.Memory.Semantic.Runtime;

[Sunder.Sdk.Packaging.SunderPackageCodeRole(Sunder.Sdk.Packaging.SunderPackageCodeRole.Shared)]
internal static class ProjectionContent
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new SunderRpcJsonConverterFactory(), new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    internal static SunderContent Create(MemoryProjection projection)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(projection, Json);
        if (bytes.Length > MaximumBytes)
            throw new SunderRpcException(new(SunderRpcErrorKind.Domain, "memory.semantic.operation-failed", "The semantic memory projection exceeds its 16 MiB content limit."));
        return SunderContent.FromBytes(bytes, "application/json", "memory-projection.json");
    }

    internal static MemoryGraphPage BoundGraphPage(IReadOnlyList<StoredMemoryRecord> records, int limit)
    {
        // Account for encoded bytes as well as row count; non-ASCII content can
        // be much larger on the wire than its character count suggests.
        var selected = new List<StoredMemoryRecord>();
        var bytes = 0;
        foreach (var record in records.Take(limit))
        {
            var size = JsonSerializer.SerializeToUtf8Bytes(record, Json).Length;
            if (bytes + size > MaximumBytes - 64 * 1024) break;
            selected.Add(record);
            bytes += size;
        }
        return new(selected, records.Count > selected.Count);
    }

    internal static async ValueTask<MemoryProjection> Read(ValueTask<SunderContent> result, CancellationToken token)
    {
        await using var reference = await result.ConfigureAwait(false);
        if (!string.Equals(reference.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || reference.ExpiresAtUtc is { } expiry && expiry <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("The semantic memory content reference is invalid.");
        var bytes = await reference.ReadAllBytesAsync(MaximumBytes, requireSha256: true, cancellationToken: token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<MemoryProjection>(bytes, Json)
            ?? throw new InvalidDataException("The semantic memory projection is empty.");
    }
}
