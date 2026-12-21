using System.Text.Json;
using System.Text.Json.Serialization;

namespace Velo.Shared.Models.Ado;

/// <summary>
/// Root payload for git.pullrequest.created and git.pullrequest.updated service hook events.
/// </summary>
public record AdoPrEvent(
    string? EventType,
    AdoPrResource? Resource,
    AdoResourceContainers? ResourceContainers);

/// <summary>
/// The Pull Request object embedded in the ADO PR service hook payload.
/// </summary>
public record AdoPrResource(
    int PullRequestId,
    string? Title,
    /// <summary>active | completed | abandoned</summary>
    string? Status,
    string? SourceRefName,
    string? TargetRefName,
    DateTimeOffset CreationDate,
    DateTimeOffset? ClosedDate,
    AdoIdentity? CreatedBy,
    AdoPrReviewer[]? Reviewers,
    AdoPrRepository? Repository);

/// <summary>A reviewer entry; Vote >= 10 means approved.</summary>
public record AdoPrReviewer(string? DisplayName, int Vote);

public record AdoPrRepository(AdoPrProject? Project);
public record AdoPrProject(string? Id, string? Name);

// ── Work Item event wrapper ───────────────────────────────────────────────────

/// <summary>
/// Root payload for workitem.updated service hook events.
/// Mirrors the pattern used by AdoBuildCompleteEvent and AdoPrEvent.
/// </summary>
public record AdoWorkItemEvent(
    string? EventType,
    AdoWorkItemResource? Resource,
    AdoResourceContainers? ResourceContainers);

// ── Work Item field models (workitem.updated payload + Updates REST API) ───────

/// <summary>
/// A single work item update. Used for both the resource of ADO workitem.updated
/// service hook payloads and each entry of GET _apis/wit/workItems/{id}/updates.
/// Fields is a dictionary keyed by ADO field reference name (e.g. "System.State")
/// holding only the fields that changed in this update.
///
/// RevisedDate is when this revision was superseded, not when the change happened:
/// ADO sends 9999-01-01 for the latest revision. Use System.ChangedDate for the
/// time of the change.
/// </summary>
public record AdoWorkItemResource(
    int WorkItemId,
    DateTimeOffset? RevisedDate,
    Dictionary<string, AdoFieldChange>? Fields,
    AdoWorkItemDetail? WorkItem,
    AdoWorkItemDetail? Revision,
    string? Url = null);

/// <summary>
/// Represents the before/after values for a single field in a work item update.
/// ADO sends numbers, booleans and identity objects as well as strings, so the
/// values are read leniently into their text form (see <see cref="AdoFieldChangeJsonConverter"/>).
/// </summary>
[JsonConverter(typeof(AdoFieldChangeJsonConverter))]
public record AdoFieldChange(string? OldValue, string? NewValue);

/// <summary>
/// The full field set of the work item at this revision (resource.revision in
/// workitem.updated payloads). Values are kept as raw JSON because they mix
/// strings, numbers and identity objects.
/// </summary>
public record AdoWorkItemDetail(int Id, Dictionary<string, JsonElement>? Fields, string? Url = null);

/// <summary>Response of GET _apis/wit/workItems/{id}/updates.</summary>
public record AdoWorkItemUpdateList(int Count, List<AdoWorkItemResource>? Value);

/// <summary>Response of POST _apis/wit/wiql.</summary>
public record AdoWiqlResult(List<AdoWiqlWorkItemRef>? WorkItems);

public record AdoWiqlWorkItemRef(int Id);

/// <summary>
/// Reads { "oldValue": ..., "newValue": ... } where each value may be any JSON kind.
/// Strings are taken as-is, numbers and booleans as their JSON text, identity
/// objects as their display name, and null or missing values as null.
/// </summary>
public sealed class AdoFieldChangeJsonConverter : JsonConverter<AdoFieldChange>
{
    public override AdoFieldChange? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new AdoFieldChange(null, ToText(root));

        string? oldValue = null, newValue = null;
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "oldValue", StringComparison.OrdinalIgnoreCase))
                oldValue = ToText(prop.Value);
            else if (string.Equals(prop.Name, "newValue", StringComparison.OrdinalIgnoreCase))
                newValue = ToText(prop.Value);
        }
        return new AdoFieldChange(oldValue, newValue);
    }

    public override void Write(Utf8JsonWriter writer, AdoFieldChange value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("oldValue", value.OldValue);
        writer.WriteString("newValue", value.NewValue);
        writer.WriteEndObject();
    }

    /// <summary>Text form of a field value of any JSON kind; null for null/undefined.</summary>
    public static string? ToText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Object => FirstString(value, "displayName", "name", "uniqueName") ?? value.GetRawText(),
        _ => value.GetRawText(),
    };

    private static string? FirstString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }
}
