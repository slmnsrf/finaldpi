using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinalDPI.Core.Lists;

internal sealed class ListStateDto
{
    public int Version { get; set; }

    public long Revision { get; set; }

    public List<GroupDto>? Groups { get; set; }

    public List<EntryDto>? Whitelist { get; set; }
}

internal sealed class GroupDto
{
    public GroupId Id { get; set; }

    public bool Enabled { get; set; }

    public List<EntryDto>? Entries { get; set; }
}

internal sealed class EntryDto
{
    public string? Value { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AddedAt { get; set; }
}

internal sealed class AdultListStateDto
{
    public DateTimeOffset? LastSuccess { get; set; }

    public DateTimeOffset? LastAttempt { get; set; }
}

/// <summary>Source-generated (trim/AOT-safe) JSON for the list state files.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ListStateDto))]
[JsonSerializable(typeof(AdultListStateDto))]
internal sealed partial class ListsJsonContext : JsonSerializerContext;
