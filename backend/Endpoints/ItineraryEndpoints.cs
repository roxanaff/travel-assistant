// Handles requests for a trip's activities. It checks input and trip access
// before saving scheduled or unscheduled itinerary items.
using Microsoft.EntityFrameworkCore;
using TravelAssistant.Contracts;
using TravelAssistant.Data;
using TravelAssistant.Models;
using TravelAssistant.Validation;
using TravelAssistant.Services;

namespace TravelAssistant.Endpoints;

/// <summary>
/// Defines the API workflow for a trip's activities, from an unscheduled idea to a timed itinerary entry.
/// </summary>
public static class ItineraryEndpoints
{
    /// <summary>Maps routes that list, create, change, and delete itinerary activities.</summary>
    public static IEndpointRouteBuilder MapItineraryEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapOwnedTripGroup();
        routes.MapGet("/itinerary-items", async (Guid tripId, TravelAssistantDbContext database) =>
        {
            var tripExists = await database.Trips.AnyAsync(trip => trip.Id == tripId);
            if (!tripExists)
            {
                return Results.NotFound();
            }

            var itineraryItems = await database.ItineraryItems
                .Where(item => item.TripId == tripId)
                .Include(item => item.Booking)
                .ToListAsync();

            // Scheduled activities come first in chronological order; unscheduled ideas follow.
            var ordered = itineraryItems
                .OrderBy(item => item.Date == null)
                .ThenBy(item => item.Date)
                .ThenBy(item => item.StartTime == null)
                .ThenBy(item => item.StartTime)
                .ThenBy(item => item.CreatedAtUtc);

            return Results.Ok(ordered.Select(ToResponse));
        }).WithName("GetItineraryItems");

        routes.MapPost("/itinerary-items", async (Guid tripId, CreateItineraryItemRequest request, TravelAssistantDbContext database) =>
        {
            var trip = await database.Trips.FindAsync(tripId);
            if (trip is null)
            {
                return Results.NotFound();
            }

            var validationError = ItineraryItemValidation.Validate(request, trip);
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            var core = new ItemCore { TripId = tripId };
            var itineraryItem = new ItineraryItem
            {
                TripId = tripId,
                ItemCore = core,
                Schedule = new ItemSchedule
                {
                    ItemCore = core,
                    Kind = ItemScheduleKind.Event,
                    FixedSlot = ItemScheduleSlot.Primary
                },
                Name = request.Name.Trim(),
                Date = request.Date,
                StartTime = request.StartTime,
                DurationMinutes = request.DurationMinutes,
                OpeningTime = request.OpeningTime,
                ClosingTime = request.ClosingTime,
                Category = request.Category,
                Cost = request.Cost,
                Location = NormalizeOptionalText(request.Location),
                ExternalLink = NormalizeOptionalText(request.ExternalLink),
                Priority = request.Priority,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
                BookingRequired = request.BookingRequired
            };

            database.ItineraryItems.Add(itineraryItem);
            await database.SaveChangesAsync();
            return Results.Created($"/api/trips/{tripId}/itinerary-items/{itineraryItem.Id}", ToResponse(itineraryItem));
        }).WithName("CreateItineraryItem");

        routes.MapPut("/itinerary-items/{id:guid}", async (Guid tripId, Guid id, CreateItineraryItemRequest request, TravelAssistantDbContext database) =>
        {
            var trip = await database.Trips.FindAsync(tripId);
            if (trip is null)
            {
                return Results.NotFound();
            }

            var itineraryItem = await database.ItineraryItems
                .Include(item => item.Booking)
                .SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId);
            if (itineraryItem is null)
            {
                return Results.NotFound();
            }
            var booking = itineraryItem.Booking;
            var sharesSchedule = booking is not null && SharedEventSchedule.IsShared(booking, itineraryItem);
            if ((sharesSchedule || request.ExpectedRevision.HasValue)
                && request.ExpectedRevision != itineraryItem.ItemCore.Revision)
            {
                return Results.Conflict("The activity or related booking changed. Refresh before saving.");
            }
            var validationError = ItineraryItemValidation.Validate(request, trip, allowOutsideTrip: sharesSchedule);
            if (validationError is not null) return Results.BadRequest(validationError);

            if (itineraryItem.BookingId is not null)
            {
                var changedFields = GetChangedFields(itineraryItem, request);
                if (sharesSchedule) changedFields.RemoveAll(field => field != "cost");
                if (changedFields.Count > 0)
                {
                    itineraryItem.HasPendingBookingUpdateReview = true;
                    itineraryItem.PendingBookingChangeFields = MergeChangeFields(
                        itineraryItem.PendingBookingChangeFields,
                        changedFields);
                }
            }

            itineraryItem.Name = request.Name.Trim();
            if (sharesSchedule && booking is not null)
            {
                var scheduleError = SharedEventSchedule.ApplyActivityEdit(booking, request);
                if (scheduleError is not null) return Results.BadRequest(scheduleError);
                await LinkedRecordReviews.TrackAsync(database, booking, itineraryItem.Id);
            }
            else
            {
                itineraryItem.Date = request.Date;
                itineraryItem.StartTime = request.StartTime;
                itineraryItem.DurationMinutes = request.DurationMinutes;
                itineraryItem.Location = NormalizeOptionalText(request.Location);
            }
            itineraryItem.OpeningTime = request.OpeningTime;
            itineraryItem.ClosingTime = request.ClosingTime;
            itineraryItem.Category = request.Category;
            itineraryItem.Cost = request.Cost;
            itineraryItem.ExternalLink = NormalizeOptionalText(request.ExternalLink);
            itineraryItem.Priority = request.Priority;
            itineraryItem.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            itineraryItem.BookingRequired = sharesSchedule || request.BookingRequired;

            await LinkedRecordReviews.TrackAsync(database, itineraryItem);
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict("The activity changed while saving. Refresh and try again.");
            }
            return Results.Ok(ToResponse(itineraryItem));
        }).WithName("UpdateItineraryItem");

        routes.MapDelete("/itinerary-items/{id:guid}", async (Guid tripId, Guid id, TravelAssistantDbContext database) =>
        {
            var itineraryItem = await database.ItineraryItems.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId);
            if (itineraryItem is null)
            {
                return Results.NotFound();
            }

            if (itineraryItem.BookingId is not null)
            {
                var booking = await database.Bookings.FindAsync(itineraryItem.BookingId);
                if (booking is not null)
                {
                    booking.HasPendingDeletedActivityNotice = true;
                }
            }

            database.ItineraryItems.Remove(itineraryItem);
            var coreId = itineraryItem.ItemCoreId;
            var keepsSchedule = await database.Bookings.AnyAsync(item => item.PrimaryScheduleId == itineraryItem.ScheduleId);
            if (keepsSchedule
                || await database.PlannedCosts.AnyAsync(item => item.ItemCoreId == coreId)
                || await database.Expenses.AnyAsync(item => item.ItemCoreId == coreId))
            {
                itineraryItem.ItemCore.Revision = Guid.NewGuid();
                if (!keepsSchedule) database.ItemSchedules.Remove(itineraryItem.Schedule);
            }
            else
            {
                database.ItemCores.Remove(itineraryItem.ItemCore);
            }
            await LinkedRecordReviews.ClearRecordAsync(database, tripId, id);
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict("The activity changed while deleting it. Refresh and try again.");
            }
            return Results.NoContent();
        }).WithName("DeleteItineraryItem");

        routes.MapPost("/itinerary-items/{id:guid}/dismiss-deleted-booking-notice", async (
            Guid tripId,
            Guid id,
            TravelAssistantDbContext database) =>
        {
            var itineraryItem = await database.ItineraryItems.SingleOrDefaultAsync(item =>
                item.Id == id && item.TripId == tripId);
            if (itineraryItem is null)
            {
                return Results.NotFound();
            }

            itineraryItem.HasPendingDeletedBookingNotice = false;
            await database.SaveChangesAsync();
            return Results.NoContent();
        }).WithName("DismissActivityDeletedBookingNotice");

        return app;
    }

    /// <summary>Stores blank optional text as <c>null</c>, avoiding meaningless whitespace values.</summary>
    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> GetChangedFields(
        ItineraryItem item,
        CreateItineraryItemRequest request)
    {
        var fields = new List<string>();
        if (item.Date != request.Date
            || item.StartTime != request.StartTime
            || item.DurationMinutes != request.DurationMinutes)
        {
            fields.Add("schedule");
        }
        if (item.Location != NormalizeOptionalText(request.Location)) fields.Add("location");
        if (item.Cost != request.Cost) fields.Add("cost");
        return fields;
    }

    private static string MergeChangeFields(string? existing, IEnumerable<string> changedFields) =>
        string.Join(",", (existing ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Concat(changedFields)
            .Distinct(StringComparer.Ordinal)
            .Order());

    /// <summary>Chooses the stable API shape returned to the React frontend.</summary>
    private static object ToResponse(ItineraryItem item) => new
    {
        item.Id,
        item.TripId,
        item.Name,
        item.Date,
        item.StartTime,
        item.DurationMinutes,
        item.OpeningTime,
        item.ClosingTime,
        item.Category,
        item.Cost,
        item.Location,
        item.ExternalLink,
        item.Priority,
        item.Note,
        item.BookingRequired,
        item.BookingId,
        item.BookingRole,
        BookingName = item.Booking?.Name,
        BookingStatus = item.Booking?.Status,
        SharesBookingSchedule = item.Booking is Booking booking && SharedEventSchedule.IsShared(booking, item),
        item.ItemCore.Revision,
        item.HasPendingDeletedBookingNotice,
        item.HasPendingBookingUpdateReview,
        item.HasPendingActivityUpdateReview,
        item.PendingBookingChangeFields,
        item.PendingActivityChangeFields,
        item.CreatedAtUtc
    };
}
