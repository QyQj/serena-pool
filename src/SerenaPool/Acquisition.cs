using System.Text.Json.Serialization;

namespace SerenaPool;

internal sealed record Acquisition(string instance_id, string workdir,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? instructions);
