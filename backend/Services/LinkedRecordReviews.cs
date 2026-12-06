using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TravelAssistant.Contracts;
using TravelAssistant.Data;
using TravelAssistant.Models;
using TravelAssistant.Validation;

namespace TravelAssistant.Services;

public sealed record LinkedFieldChange(string Field, JsonElement Before, JsonElement After);

/// <summary>
/// Records source changes without synchronising records. Canonical fields describe the
/// shared meaning of a relationship, not unrelated names, categories, or payment dates.
/// </summary>
public static class LinkedRecordReviews
{
    public sealed record Edge(object Source, object Target, ItineraryItem? Activity = null)
    {
        public bool IsFinancial => Source is Expense or PlannedCost || Target is Expense or PlannedCost;
        public bool SharesSchedule => Activity is not null
            && (Source as Booking ?? Target as Booking) is Booking booking
            && SharedEventSchedule.IsShared(booking, Activity);
    }

    public static async Task TrackAsync(
        TravelAssistantDbContext database,
        object source,
        Guid? excludedTarget = null)
    {
        var entry = database.Entry(source);
        if (entry.State == EntityState.Added) return;

        var before = entry.OriginalValues.ToObject();
        if (source is Booking booking && before is Booking originalBooking)
        {
            originalBooking.PrimarySchedule = (ItemSchedule)database.Entry(booking.PrimarySchedule).OriginalValues.ToObject();
            if (originalBooking.ReturnScheduleId is { } originalReturnId)
            {
                var originalReturn = database.ChangeTracker.Entries<ItemSchedule>()
                    .Single(schedule => schedule.Entity.Id == originalReturnId);
                originalBooking.ReturnSchedule = (ItemSchedule)originalReturn.OriginalValues.ToObject();
            }
            originalBooking.ItemCost = (ItemCost)database.Entry(booking.ItemCost).OriginalValues.ToObject();
            originalBooking.PaymentTotals = (ItemPaymentTotals)database.Entry(booking.PaymentTotals).OriginalValues.ToObject();
            // Cost, payment and status edits must agree on the version of the booking they validated.
            booking.ItemCore.Revision = Guid.NewGuid();
            if (booking.StartDate != originalBooking.StartDate || booking.EndDate != originalBooking.EndDate
                || booking.ReturnStartDate != originalBooking.ReturnStartDate || booking.ReturnEndDate != originalBooking.ReturnEndDate)
            {
                booking.DismissedOutsideTripWarningKey = null;
            }
        }
        if (source is Expense updatedExpense)
        {
            updatedExpense.ItemCore.Revision = Guid.NewGuid();
        }
        if (source is ItineraryItem activity && before is ItineraryItem originalActivity)
        {
            originalActivity.Schedule = (ItemSchedule)database.Entry(activity.Schedule).OriginalValues.ToObject();
            activity.ItemCore.Revision = Guid.NewGuid();
        }
        if (source is PlannedCost updatedPlan)
        {
            updatedPlan.ItemCore.Revision = Guid.NewGuid();
        }
        foreach (var edge in await GetEdges(database, source))
        {
            if (Id(edge.Target) == excludedTarget) continue;
            var oldValues = source switch
            {
                PlannedCost plan => ProjectFinancialAmount(database.Entry(plan.ItemCost).Property(cost => cost.Cost).OriginalValue!.Value),
                Expense expense => ProjectFinancialAmount(OriginalExpenseAmount(database, expense)),
                _ => Project(before, edge)
            };
            var newValues = Project(source, edge);
            var mismatch = await RefreshMismatchReviews(database, edge, oldValues, newValues);
            if (mismatch.ForwardHandled) continue;
            var changes = oldValues
                .Where(pair => !edge.SharesSchedule || pair.Key == "Cost")
                .Where(pair => source is Booking
                    ? pair.Key != "Duration"
                    : pair.Key is not "EndDate" and not "EndTime")
                .Where(pair => !Equal(pair.Value, newValues[pair.Key]))
                .Where(pair => !mismatch.ConvergedFields.Contains(pair.Key))
                .Select(pair => new LinkedFieldChange(pair.Key, pair.Value, newValues[pair.Key]))
                .ToList();
            if (changes.Count > 0)
            {
                await Record(database, edge, changes);
            }
            else if (mismatch.ConvergedFields.Count > 0
                && !await database.LinkedRecordReviews.AnyAsync(review =>
                    review.SourceId == Id(edge.Source) && review.TargetId == Id(edge.Target)))
            {
                ClearActivityReviewFlags(edge.Activity, Kind(edge.Target));
            }
        }
    }

    public static async Task InitialiseExpenseLinkAsync(TravelAssistantDbContext database, object source, Expense expense)
    {
        var forward = new Edge(source, expense);
        if (Project(source, forward)["Amount"].GetDecimal() == expense.Amount) return;

        foreach (var edge in new[] { forward, new Edge(expense, source) })
        {
            var actual = Project(edge.Source, edge)["Amount"];
            var expected = Project(edge.Target, edge)["Amount"];
            await Record(database, edge, [new LinkedFieldChange("Amount", expected, actual)], true);
        }
    }

    private static readonly string[] ActivityFields =
        ["Date", "Time", "Duration", "Location", "Cost"];

    public static async Task InitialiseActivityLinkAsync(
        TravelAssistantDbContext database,
        Booking booking,
        ItineraryItem activity)
    {
        var edges = new[]
        {
            new Edge(booking, activity, activity),
            new Edge(activity, booking, activity)
        };
        foreach (var edge in edges)
        {
            var source = Project(edge.Source, edge);
            var target = Project(edge.Target, edge);
            var changes = ActivityFields
                .Where(field => !edge.SharesSchedule || field == "Cost")
                .Where(field => !Equal(source[field], target[field]))
                .Select(field => new LinkedFieldChange(field, target[field], source[field]))
                .ToList();
            if (changes.Count > 0)
            {
                await Record(database, edge, changes, true);
            }
        }
    }

    private static async Task<(bool ForwardHandled, HashSet<string> ConvergedFields)> RefreshMismatchReviews(
        TravelAssistantDbContext database,
        Edge edge,
        Dictionary<string, JsonElement> oldValues,
        Dictionary<string, JsonElement> newValues)
    {
        var sourceId = Id(edge.Source);
        var targetId = Id(edge.Target);
        var tripId = TripId(edge.Source);
        var mismatches = await database.LinkedRecordReviews
            .Where(review => review.TripId == tripId && review.IsMismatch
                && ((review.SourceId == sourceId && review.TargetId == targetId)
                    || (review.SourceId == targetId && review.TargetId == sourceId)))
            .ToListAsync();
        var targetValues = Project(edge.Target, edge);
        var changedFields = newValues.Keys
            .Where(field => !edge.SharesSchedule || field == "Cost")
            .Where(field => edge.IsFinancial || field is not "EndDate" and not "EndTime"
                || (edge.Source is Booking && newValues["Duration"].ValueKind == JsonValueKind.Null))
            .Where(field => !Equal(oldValues[field], newValues[field]))
            .ToArray();
        foreach (var review in mismatches)
        {
            var forward = review.SourceId == sourceId;
            var source = forward ? newValues : targetValues;
            var target = forward ? targetValues : newValues;
            var pending = ReadChanges(review).ToDictionary(change => change.Field);
            if (forward)
            {
                foreach (var field in changedFields)
                {
                    pending.TryAdd(field, new LinkedFieldChange(field, oldValues[field], newValues[field]));
                }
            }
            var changes = new List<LinkedFieldChange>();
            foreach (var change in pending.Values)
            {
                // Shared fields compare current linked values. Later manual-only
                // fields retain edit history so reverting them clears the notice.
                var baseline = edge.IsFinancial || ActivityFields.Contains(change.Field)
                    ? target[change.Field]
                    : change.Before;
                if (!Equal(source[change.Field], baseline))
                {
                    changes.Add(new LinkedFieldChange(change.Field, baseline, source[change.Field]));
                }
            }
            if (changes.Count == 0)
            {
                RemoveReview(database, review, edge.Activity);
            }
            else
            {
                var json = JsonSerializer.Serialize(changes);
                if (json == review.ChangesJson) continue;
                review.ChangesJson = json;
                review.Revision = Guid.NewGuid();
            }
        }
        var convergedFields = mismatches.Count == 0
            ? []
            : newValues.Keys.Where(field => Equal(newValues[field], targetValues[field])).ToHashSet();
        return (mismatches.Any(review => review.SourceId == sourceId), convergedFields);
    }

    public static async Task ClearPairAsync(TravelAssistantDbContext database, Guid firstId, Guid secondId)
    {
        var reviews = await database.LinkedRecordReviews.Where(review =>
            (review.SourceId == firstId && review.TargetId == secondId)
            || (review.SourceId == secondId && review.TargetId == firstId)).ToListAsync();
        database.LinkedRecordReviews.RemoveRange(reviews);
    }

    public static async Task ClearRecordAsync(TravelAssistantDbContext database, Guid tripId, Guid id)
    {
        var obsolete = await database.LinkedRecordReviews.Where(review =>
            review.TripId == tripId && (review.SourceId == id || review.TargetId == id)).ToListAsync();
        database.LinkedRecordReviews.RemoveRange(obsolete);
    }

    private static async Task Record(
        TravelAssistantDbContext database,
        Edge edge,
        List<LinkedFieldChange> changes,
        bool mismatch = false)
    {
        var tripId = TripId(edge.Source);
        var sourceId = Id(edge.Source);
        var targetId = Id(edge.Target);
        var review = await database.LinkedRecordReviews.SingleOrDefaultAsync(item =>
            item.TripId == tripId && item.SourceId == sourceId && item.TargetId == targetId);
        if (review is null)
        {
            review = new LinkedRecordReview
            {
                TripId = tripId,
                SourceKind = Kind(edge.Source),
                SourceId = sourceId,
                TargetKind = Kind(edge.Target),
                TargetId = targetId,
                IsMismatch = mismatch
            };
            database.LinkedRecordReviews.Add(review);
        }
        else if (database.Entry(review).State == EntityState.Deleted)
        {
            // Relinking the same pair resets the old decision before checking a fresh mismatch.
            database.Entry(review).State = EntityState.Modified;
            review.ChangesJson = "[]";
            review.TargetSnapshotJson = "{}";
            review.IsMismatch = mismatch;
        }

        var pending = ReadChanges(review).ToDictionary(change => change.Field);
        var baseline = ReadSnapshot(review);
        var currentTarget = Project(edge.Target, edge);
        foreach (var change in changes)
        {
            var first = pending.GetValueOrDefault(change.Field)?.Before ?? change.Before;
            if (!baseline.ContainsKey(change.Field)) baseline[change.Field] = currentTarget[change.Field];
            if (Equal(first, change.After))
            {
                pending.Remove(change.Field);
                baseline.Remove(change.Field);
            }
            else
            {
                pending[change.Field] = change with { Before = first };
            }
        }

        if (pending.Count == 0)
        {
            RemoveReview(database, review, edge.Activity);
            return;
        }
        review.ChangesJson = JsonSerializer.Serialize(pending.Values);
        review.TargetSnapshotJson = JsonSerializer.Serialize(baseline);
        review.Revision = Guid.NewGuid();
    }

    private static void RemoveReview(TravelAssistantDbContext database, LinkedRecordReview review, ItineraryItem? activity)
    {
        database.LinkedRecordReviews.Remove(review);
        ClearActivityReviewFlags(activity, review.TargetKind);
    }

    private static void ClearActivityReviewFlags(ItineraryItem? activity, LinkedRecordKind targetKind)
    {
        if (activity is null) return;
        if (targetKind == LinkedRecordKind.Booking)
        {
            activity.HasPendingBookingUpdateReview = false;
            activity.PendingBookingChangeFields = null;
        }
        else
        {
            activity.HasPendingActivityUpdateReview = false;
            activity.PendingActivityChangeFields = null;
        }
    }

    public static List<LinkedFieldChange> ReadChanges(LinkedRecordReview review) =>
        JsonSerializer.Deserialize<List<LinkedFieldChange>>(review.ChangesJson) ?? [];

    private static Dictionary<string, JsonElement> ReadSnapshot(LinkedRecordReview review) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(review.TargetSnapshotJson) ?? [];

    public static async Task<Edge?> LoadEdge(TravelAssistantDbContext database, LinkedRecordReview review)
    {
        var source = await Find(database, review.SourceKind, review.SourceId, review.TripId);
        if (source is null) return null;
        return (await GetEdges(database, source)).SingleOrDefault(edge =>
            Id(edge.Target) == review.TargetId && Kind(edge.Target) == review.TargetKind);
    }

    public static string TargetVersion(TravelAssistantDbContext database, object target)
    {
        // Scalar values avoid navigation cycles and protect all destination inputs used by validation/mapping.
        var values = database.Entry(target).CurrentValues;
        var snapshot = values.Properties
            .OrderBy(property => property.Name)
            .ToDictionary(
                property => property.Name,
                property => values[property] is decimal number
                    ? number.ToString("G29", CultureInfo.InvariantCulture)
                    : values[property]);
        if (target is PlannedCost plan)
        {
            snapshot[nameof(PlannedCost.Amount)] = plan.Amount.ToString("G29", CultureInfo.InvariantCulture);
        }
        if (target is Booking booking)
        {
            snapshot[nameof(Booking.StartDate)] = booking.StartDate;
            snapshot[nameof(Booking.StartTime)] = booking.StartTime;
            snapshot[nameof(Booking.EndDate)] = booking.EndDate;
            snapshot[nameof(Booking.EndTime)] = booking.EndTime;
            snapshot[nameof(Booking.Location)] = booking.Location;
            snapshot[nameof(Booking.StartLocation)] = booking.StartLocation;
            snapshot[nameof(Booking.EndLocation)] = booking.EndLocation;
            snapshot[nameof(Booking.TotalCost)] = booking.TotalCost?.ToString("G29", CultureInfo.InvariantCulture);
            snapshot[nameof(Booking.AmountPaid)] = booking.AmountPaid.ToString("G29", CultureInfo.InvariantCulture);
            snapshot[nameof(Booking.AmountRefunded)] = booking.AmountRefunded?.ToString("G29", CultureInfo.InvariantCulture);
        }
        if (target is Expense expense)
        {
            snapshot[nameof(ItemPaymentTotals.Paid)] = expense.PaymentTotals.Paid.ToString("G29", CultureInfo.InvariantCulture);
            snapshot[nameof(ItemPaymentTotals.Refunded)] = expense.PaymentTotals.Refunded.ToString("G29", CultureInfo.InvariantCulture);
        }
        if (target is ItineraryItem activity)
        {
            snapshot[nameof(ItineraryItem.Date)] = activity.Date;
            snapshot[nameof(ItineraryItem.StartTime)] = activity.StartTime;
            snapshot[nameof(ItineraryItem.DurationMinutes)] = activity.DurationMinutes;
            snapshot[nameof(ItineraryItem.Location)] = activity.Location;
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
    }

    public static async Task<bool> NeedsUnscheduledAsync(
        TravelAssistantDbContext database,
        LinkedRecordReview review,
        Edge edge)
    {
        if (edge.Source is not Booking || edge.Target is not ItineraryItem) return false;
        var dateChange = ReadChanges(review).SingleOrDefault(change => change.Field == "Date");
        if (dateChange?.After.ValueKind != JsonValueKind.String) return false;
        var proposedDate = DateOnly.Parse(dateChange.After.GetString()!);
        var trip = await database.Trips.SingleAsync(item => item.Id == review.TripId);
        return trip.StartDate is null || trip.EndDate is null
            || proposedDate < trip.StartDate || proposedDate > trip.EndDate;
    }

    public static object Response(
        TravelAssistantDbContext database,
        LinkedRecordReview review,
        Edge edge,
        string? blockedReason,
        bool requiresUnscheduled)
    {
        var targetBooking = edge.IsFinancial ? edge.Target as Booking : null;
        var sourceAmount = edge.IsFinancial ? Project(edge.Source, edge)["Amount"].GetDecimal() : (decimal?)null;
        var projectedPayment = targetBooking is not null && sourceAmount is decimal amount
            ? BookingExpensePayments.Project(targetBooking, amount)
            : ((decimal Paid, decimal TotalCost)?)null;

        return new
        {
            review.Id,
            review.Revision,
            RequiresUnscheduled = requiresUnscheduled,
            TargetVersion = TargetVersion(database, edge.Target),
            review.SourceKind,
            review.SourceId,
            SourceName = Name(edge.Source),
            review.TargetKind,
            review.TargetId,
            TargetName = Name(edge.Target),
            review.IsMismatch,
            Role = edge.Activity?.BookingRole,
            Changes = ReadChanges(review).Select(change => new
            {
                change.Field,
                change.Before,
                change.After,
                TargetValue = Project(edge.Target, edge)[change.Field],
            }),
            ProposedAmount = projectedPayment?.Paid ?? sourceAmount,
            TargetPaid = targetBooking?.AmountPaid,
            TargetTotalCost = targetBooking?.TotalCost,
            ProposedTotalCost = projectedPayment?.TotalCost,
            UpdateLabel = edge.Target is Booking && edge.Source is Expense
                ? "Update amount paid"
                : $"Update {Kind(edge.Target) switch { LinkedRecordKind.PlannedCost => "planned amount", LinkedRecordKind.Expense => "expense amount", LinkedRecordKind.Activity => "activity", _ => "booking" }}",
            BlockedReason = blockedReason
        };
    }

    /// <summary>Changes only affected fields. The caller restores proposed values after validation-only checks.</summary>
    public static async Task<string?> ApplyAsync(
        TravelAssistantDbContext database,
        LinkedRecordReview review,
        Edge edge,
        bool makeUnscheduled = false)
    {
        var current = Project(edge.Target, edge);
        var changes = ReadChanges(review);

        if (changes.Any(change => change.Field == "ArrivalLocation"))
        {
            return "This activity has one location, not separate departure and arrival locations. Edit its location manually or keep it as is.";
        }

        var values = changes.ToDictionary(change => change.Field, change => change.After);
        if (edge.Target is Booking booking)
        {
            if (edge.IsFinancial)
            {
                var projected = BookingExpensePayments.Project(booking, Number(values["Amount"])!.Value);
                booking.AmountPaid = projected.Paid;
                booking.TotalCost = projected.TotalCost;
            }
            else
            {
                var returning = edge.Activity?.BookingRole == BookingActivityRole.Return;
                if (returning && booking.ReturnSchedule is null
                    && values.Keys.Any(field => field is "Date" or "Time" or "Duration" or "Location"))
                {
                    return "Add a return journey before applying changes from the return activity.";
                }
                // Moving the start preserves the booking's own duration unless duration itself changed.
                if (!values.ContainsKey("Duration")
                    && (values.ContainsKey("Date") || values.ContainsKey("Time"))
                    && current["Duration"].ValueKind != JsonValueKind.Null)
                {
                    values["Duration"] = current["Duration"];
                }
                if (values.TryGetValue("Date", out var date))
                {
                    if (date.ValueKind == JsonValueKind.Null) return "Bookings require a date. Edit the booking manually or keep it as is.";
                    if (returning) booking.ReturnSchedule!.StartDate = DateOnly.Parse(date.GetString()!);
                    else booking.StartDate = DateOnly.Parse(date.GetString()!);
                }
                if (values.TryGetValue("Time", out var time))
                {
                    if (returning) booking.ReturnSchedule!.StartTime = Time(time);
                    else booking.StartTime = Time(time);
                }
                if (values.TryGetValue("Duration", out var duration))
                {
                    var startDate = returning ? booking.ReturnStartDate : booking.StartDate;
                    var startTime = returning ? booking.ReturnStartTime : booking.StartTime;
                    if (duration.ValueKind != JsonValueKind.Null && (startDate is null || startTime is null))
                        return "A date and start time are needed to update the booking's duration.";
                    DateTime? end = duration.ValueKind == JsonValueKind.Null
                        ? null
                        : startDate!.Value.ToDateTime(startTime!.Value).AddMinutes(duration.GetInt32());
                    if (returning)
                    {
                        booking.ReturnSchedule!.EndDate = end is null ? null : DateOnly.FromDateTime(end.Value);
                        booking.ReturnSchedule!.EndTime = end is null ? null : TimeOnly.FromDateTime(end.Value);
                    }
                    else
                    {
                        booking.EndDate = end is null ? null : DateOnly.FromDateTime(end.Value);
                        booking.EndTime = end is null ? null : TimeOnly.FromDateTime(end.Value);
                    }
                }
                if (values.TryGetValue("Location", out var location))
                {
                    if (returning) booking.ReturnSchedule!.StartLocation = Text(location);
                    else if (edge.Activity?.BookingRole == BookingActivityRole.Outbound) booking.StartLocation = Text(location);
                    else booking.Location = Text(location);
                }
                if (values.TryGetValue("Cost", out var cost)) booking.TotalCost = Number(cost);
            }
            var error = BookingValidation.Validate(ToRequest(booking));
            if (error is not null) return error + " Edit the booking manually or keep it as is.";
            if (booking.TotalCost is null or 0
                && await database.Expenses.AnyAsync(item => item.TripId == review.TripId && item.BookingId == booking.Id))
            {
                return "Unlink or delete the related expense before clearing this booking's cost.";
            }
            if (booking.TotalCost is null or 0
                && await database.PlannedCosts.AnyAsync(item => item.ItemCoreId == booking.ItemCoreId))
            {
                return "Remove the related planned cost before clearing this booking's cost.";
            }
        }
        else if (edge.Target is ItineraryItem activity)
        {
            if (values.ContainsKey("EndDate") || values.ContainsKey("EndTime"))
            {
                var sourceDuration = Project(edge.Source, edge)["Duration"];
                if (sourceDuration.ValueKind == JsonValueKind.Null
                    && (values.GetValueOrDefault("EndDate").ValueKind == JsonValueKind.String
                        || values.GetValueOrDefault("EndTime").ValueKind == JsonValueKind.String))
                {
                    return "The booking needs departure and arrival times before its end can update an activity's duration. Edit the activity manually or keep it as is.";
                }
                values["Duration"] = sourceDuration;
            }
            if (values.TryGetValue("Date", out var date)) activity.Date = date.ValueKind == JsonValueKind.Null ? null : DateOnly.Parse(date.GetString()!);
            if (values.TryGetValue("Time", out var time)) activity.StartTime = Time(time);
            if (values.TryGetValue("Duration", out var duration)) activity.DurationMinutes = duration.ValueKind == JsonValueKind.Null ? null : duration.GetInt32();
            if (values.TryGetValue("Location", out var location)) activity.Location = Text(location);
            if (values.TryGetValue("Cost", out var cost)) activity.Cost = Number(cost);
            if (makeUnscheduled)
            {
                activity.Date = null;
                activity.StartTime = null;
            }
            var trip = await database.Trips.SingleAsync(item => item.Id == review.TripId);
            var error = ItineraryItemValidation.Validate(new CreateItineraryItemRequest(
                activity.Name, activity.Date, activity.StartTime, activity.DurationMinutes,
                activity.OpeningTime, activity.ClosingTime, activity.Category, activity.Cost,
                activity.Location, activity.ExternalLink, activity.Priority, activity.Note, activity.BookingRequired),
                trip, allowOutsideTrip: edge.SharesSchedule);
            if (error is not null) return error + " Edit the activity manually or keep it as is.";
        }
        else if (edge.Target is Expense expense)
        {
            if (expense.PaymentTotals.Refunded > 0)
            {
                return "This expense has a refund. Edit its payment details directly.";
            }
            var amount = Number(values["Amount"])!.Value;
            if (amount <= 0) return "Expenses require a positive amount. Keep the expense and unlink it, or delete the expense; the booking's payment and refund history will remain.";
            var error = ExpenseValidation.Validate(new CreateExpenseRequest(expense.Name, expense.Category, amount, expense.ExpenseDate, expense.PlannedCostId));
            if (error is not null) return error;
            expense.PaymentTotals.Paid = amount;
        }
        else if (edge.Target is PlannedCost plan)
        {
            var amount = Number(values["Amount"])!.Value;
            var error = PlannedCostValidation.Validate(new CreatePlannedCostRequest(plan.Name, plan.Category, amount));
            if (error is not null) return error;
            plan.ItemCost.Cost = amount;
        }
        return null;
    }

    public static SaveBookingRequest ToRequest(Booking booking) => new(
        booking.Name, booking.Category, booking.Status, booking.Provider, booking.ConfirmationNumber,
        booking.StartDate, booking.StartTime, booking.EndDate, booking.EndTime, booking.Location,
        booking.StartLocation, booking.EndLocation, booking.ReturnStartDate, booking.ReturnStartTime,
        booking.ReturnStartLocation, booking.ReturnEndDate, booking.ReturnEndTime, booking.ReturnEndLocation,
        booking.ExternalLink, booking.Note, booking.TotalCost, booking.AmountPaid, booking.AmountRefunded);

    private static Dictionary<string, JsonElement> ProjectFinancialAmount(decimal amount) =>
        new() { ["Amount"] = JsonSerializer.SerializeToElement(amount) };

    private static decimal OriginalExpenseAmount(TravelAssistantDbContext database, Expense expense)
    {
        var original = database.Entry(expense.PaymentTotals).OriginalValues;
        var paid = original.GetValue<decimal>(nameof(ItemPaymentTotals.Paid));
        var refunded = original.GetValue<decimal>(nameof(ItemPaymentTotals.Refunded));
        return new PaymentAmounts(paid, refunded).Net;
    }

    private static Dictionary<string, JsonElement> Project(object record, Edge edge)
    {
        if (edge.IsFinancial)
        {
            var amount = record switch
            {
                Booking booking => booking.GetPaymentAmounts().Net,
                Expense expense => expense.Amount,
                PlannedCost plan => plan.Amount,
                _ => throw new InvalidOperationException("Unsupported financial relationship.")
            };
            return ProjectFinancialAmount(amount);
        }

        object? date;
        object? time;
        object? duration;
        object? location;
        object? cost;
        object? arrival = null;
        object? projectedEndDate = null;
        object? projectedEndTime = null;
        if (record is Booking reservation)
        {
            var returning = edge.Activity?.BookingRole == BookingActivityRole.Return;
            var startDate = returning ? reservation.ReturnStartDate : reservation.StartDate;
            var startTime = returning ? reservation.ReturnStartTime : reservation.StartTime;
            var endDate = returning ? reservation.ReturnEndDate : reservation.EndDate;
            var endTime = returning ? reservation.ReturnEndTime : reservation.EndTime;
            projectedEndDate = endDate;
            projectedEndTime = endTime;
            date = startDate;
            time = startTime;
            duration = startDate is not null && startTime is not null && endTime is not null
                ? (int?)((endDate ?? startDate.Value).ToDateTime(endTime.Value) - startDate.Value.ToDateTime(startTime.Value)).TotalMinutes
                : null;
            location = returning ? reservation.ReturnStartLocation
                : edge.Activity?.BookingRole == BookingActivityRole.Outbound ? reservation.StartLocation : reservation.Location;
            cost = reservation.TotalCost;
            arrival = returning ? reservation.ReturnEndLocation : reservation.EndLocation;
        }
        else
        {
            var activity = (ItineraryItem)record;
            date = activity.Date;
            time = activity.StartTime;
            duration = activity.DurationMinutes;
            location = activity.Location;
            cost = activity.Cost;
            if (activity.Date is DateOnly activityDate && activity.StartTime is TimeOnly activityTime
                && activity.DurationMinutes is int activityDuration)
            {
                var end = activityDate.ToDateTime(activityTime).AddMinutes(activityDuration);
                projectedEndDate = DateOnly.FromDateTime(end);
                projectedEndTime = TimeOnly.FromDateTime(end);
            }
        }
        return new Dictionary<string, object?>
        {
            ["Date"] = date,
            ["Time"] = time,
            ["Duration"] = duration,
            ["Location"] = location,
            ["Cost"] = cost,
            ["ArrivalLocation"] = arrival,
            ["EndDate"] = projectedEndDate,
            ["EndTime"] = projectedEndTime
        }.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
    }

    private static async Task<List<Edge>> GetEdges(TravelAssistantDbContext database, object source)
    {
        var result = new List<Edge>();
        var tripId = TripId(source);
        if (source is Booking booking)
        {
            var activities = await database.ItineraryItems.Where(item => item.TripId == tripId && item.BookingId == booking.Id).ToListAsync();
            result.AddRange(activities.Select(activity => new Edge(booking, activity, activity)));
            var bookingExpense = await database.Expenses.SingleOrDefaultAsync(item => item.TripId == tripId && item.BookingId == booking.Id);
            if (bookingExpense is not null && bookingExpense.ItemCoreId != booking.ItemCoreId)
            {
                result.Add(new Edge(booking, bookingExpense));
            }
        }
        else if (source is ItineraryItem activity && activity.BookingId is Guid bookingId)
        {
            var linkedBooking = await database.Bookings.SingleOrDefaultAsync(item => item.TripId == tripId && item.Id == bookingId);
            if (linkedBooking is not null) result.Add(new Edge(activity, linkedBooking, activity));
        }
        else if (source is Expense expense)
        {
            if (expense.BookingId is Guid linkedBookingId)
            {
                var linkedBooking = await database.Bookings.SingleOrDefaultAsync(item => item.TripId == tripId && item.Id == linkedBookingId);
                if (linkedBooking is not null && linkedBooking.ItemCoreId != expense.ItemCoreId)
                {
                    result.Add(new Edge(expense, linkedBooking));
                }
            }
        }
        return result;
    }

    private static async Task<object?> Find(TravelAssistantDbContext database, LinkedRecordKind kind, Guid id, Guid tripId) => kind switch
    {
        LinkedRecordKind.Booking => await database.Bookings.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId),
        LinkedRecordKind.Activity => await database.ItineraryItems.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId),
        LinkedRecordKind.Expense => await database.Expenses.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId),
        LinkedRecordKind.PlannedCost => await database.PlannedCosts.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId),
        _ => null
    };

    public static Guid Id(object record) => record switch
    {
        Booking item => item.Id,
        ItineraryItem item => item.Id,
        Expense item => item.Id,
        PlannedCost item => item.Id,
        _ => throw new InvalidOperationException("Unsupported linked record.")
    };

    private static Guid TripId(object record) => record switch
    {
        Booking item => item.TripId,
        ItineraryItem item => item.TripId,
        Expense item => item.TripId,
        PlannedCost item => item.TripId,
        _ => throw new InvalidOperationException("Unsupported linked record.")
    };

    private static LinkedRecordKind Kind(object record) => record switch
    {
        Booking => LinkedRecordKind.Booking,
        ItineraryItem => LinkedRecordKind.Activity,
        Expense => LinkedRecordKind.Expense,
        PlannedCost => LinkedRecordKind.PlannedCost,
        _ => throw new InvalidOperationException("Unsupported linked record.")
    };

    private static string Name(object record) => record switch
    {
        Booking item => item.Name,
        ItineraryItem item => item.Name,
        Expense item => item.Name,
        PlannedCost item => item.Name,
        _ => "Linked record"
    };

    private static bool Equal(JsonElement first, JsonElement second) => JsonElement.DeepEquals(first, second);
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    private static decimal? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();
    private static TimeOnly? Time(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : TimeOnly.Parse(value.GetString()!);
}
