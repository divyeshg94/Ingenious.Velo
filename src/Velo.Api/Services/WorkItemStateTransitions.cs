using System.Globalization;
using Velo.Shared.Models;
using Velo.Shared.Models.Ado;

namespace Velo.Api.Services;

/// <summary>
/// Turns one Azure DevOps work item update (a workitem.updated webhook resource, or
/// one entry of the work item Updates REST API) into a <see cref="WorkItemEventDto"/>
/// for rework-rate tracking. Shared by the webhook handler and the sync backfill so
/// both record the same transition the same way, which also lets duplicates be
/// recognised.
/// </summary>
internal static class WorkItemStateTransitions
{
    /// <summary>
    /// Returns the state transition carried by <paramref name="update"/>, or null when
    /// the update did not move the item from one state to another (no State change,
    /// or the item's creation, which has no old state).
    /// </summary>
    public static WorkItemEventDto? FromUpdate(
        AdoWorkItemResource update,
        string orgId,
        string projectId,
        int workItemId,
        DateTimeOffset now)
    {
        var fields = update.Fields;
        if (fields is null ||
            !fields.TryGetValue("System.State", out var state) ||
            string.IsNullOrWhiteSpace(state.OldValue) ||
            string.IsNullOrWhiteSpace(state.NewValue) ||
            string.Equals(state.OldValue, state.NewValue, StringComparison.Ordinal))
            return null;

        return new WorkItemEventDto
        {
            Id           = Guid.NewGuid(),
            OrgId        = orgId,
            ProjectId    = projectId,
            WorkItemId   = workItemId,
            WorkItemType = ChangedOrCurrent(update, "System.WorkItemType"),
            OldState     = state.OldValue,
            NewState     = state.NewValue,
            ChangedAt    = ResolveChangedAt(update, now),
            IngestedAt   = now,
        };
    }

    /// <summary>
    /// When the change happened. System.ChangedDate is authoritative; RevisedDate is
    /// only a fallback because ADO sets it to when the revision was superseded
    /// (9999-01-01 for the latest one). Falls back to <paramref name="now"/>.
    /// </summary>
    internal static DateTimeOffset ResolveChangedAt(AdoWorkItemResource update, DateTimeOffset now)
    {
        if (TryParseDate(ChangedOrCurrent(update, "System.ChangedDate"), out var changed))
            return changed;

        if (update.RevisedDate is { } revised &&
            revised.Year >= 2000 &&
            revised <= now.AddDays(1))
            return revised;

        return now;
    }

    /// <summary>A field's new value from this update, else its value on the embedded revision.</summary>
    internal static string? ChangedOrCurrent(AdoWorkItemResource update, string field)
    {
        if (update.Fields is not null &&
            update.Fields.TryGetValue(field, out var change) &&
            !string.IsNullOrWhiteSpace(change.NewValue))
            return change.NewValue;

        return CurrentValue(update.Revision, field) ?? CurrentValue(update.WorkItem, field);
    }

    private static string? CurrentValue(AdoWorkItemDetail? detail, string field)
    {
        if (detail?.Fields is null || !detail.Fields.TryGetValue(field, out var value))
            return null;
        var text = AdoFieldChangeJsonConverter.ToText(value);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool TryParseDate(string? value, out DateTimeOffset result)
    {
        result = default;
        return !string.IsNullOrWhiteSpace(value) &&
               DateTimeOffset.TryParse(
                   value,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out result);
    }
}
