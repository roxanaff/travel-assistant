using Microsoft.EntityFrameworkCore;
using TravelAssistant.Contracts;
using TravelAssistant.Data;
using TravelAssistant.Models;
using TravelAssistant.Validation;

namespace TravelAssistant.Services;

public static class SharedEventSchedule
{
    public static bool Supports(BookingCategory? category) =>
        category is BookingCategory.MuseumAttraction or BookingCategory.TourActivity
            or BookingCategory.ConcertEvent or BookingCategory.Restaurant;

    public static bool IsShared(Booking booking, ItineraryItem activity) =>
        activity.ScheduleId == booking.PrimaryScheduleId && activity.ItemCoreId == booking.ItemCoreId;

    public static bool IsEligible(Booking booking, ItineraryItem activity, BookingActivityRole role) =>
        Supports(booking.Category) && role == BookingActivityRole.General
        && booking.Activities.All(item => item.Id == activity.Id);

    public record ScheduleDifference(string Field, object? Booking, object? Activity)
    {
        public bool CanUseActivity => Field != "Date" || Activity is not null;
    }

    public static ScheduleDifference[] Differences(Booking booking, ItineraryItem activity) =>
        new ScheduleDifference[]
        {
            new("Date", booking.StartDate, activity.Date),
            new("Start time", booking.StartTime, activity.StartTime),
            new("Duration", booking.PrimarySchedule.GetDurationMinutes(), activity.DurationMinutes),
            new("Venue", booking.Location, activity.Location),
        }.Where(field => !Equals(field.Booking, field.Activity)).ToArray();

    public static string? ApplySelection(
        Booking booking, ItineraryItem activity, ScheduleDifference[] differences, EventScheduleSelection selection)
    {
        var choices = selection.UseActivityValue;
        if (choices is null || choices.Count != differences.Length
            || differences.Any(field => !choices.TryGetValue(field.Field, out var useActivity)
                || (useActivity && !field.CanUseActivity)))
        {
            return "Choose an available value for each schedule difference.";
        }

        return ApplyActivityEdit(booking, new CreateItineraryItemRequest(
            activity.Name,
            choices.GetValueOrDefault("Date") ? activity.Date : booking.StartDate,
            choices.GetValueOrDefault("Start time") ? activity.StartTime : booking.StartTime,
            choices.GetValueOrDefault("Duration") ? activity.DurationMinutes : booking.PrimarySchedule.GetDurationMinutes(),
            activity.OpeningTime,
            activity.ClosingTime,
            activity.Category,
            activity.Cost,
            choices.GetValueOrDefault("Venue") ? activity.Location : booking.Location,
            activity.ExternalLink,
            activity.Priority,
            activity.Note));
    }

    public static void Link(TravelAssistantDbContext database, Booking booking, ItineraryItem activity)
    {
        var previousCore = activity.ItemCore;
        activity.ItemCore = booking.ItemCore;
        activity.Schedule = booking.PrimarySchedule;
        booking.ItemCore.Revision = Guid.NewGuid();
        database.ChangeTracker.DetectChanges();
        database.ItemCores.Remove(previousCore);
    }

    public static void DetachActivity(TravelAssistantDbContext database, ItineraryItem activity)
    {
        activity.ItemCore.Revision = Guid.NewGuid();
        var core = new ItemCore { TripId = activity.TripId };
        var schedule = activity.Schedule.CopyTo(core);
        RetainActivityDuration(schedule);
        database.ItemSchedules.Add(schedule);
        activity.ItemCore = core;
        activity.Schedule = schedule;
    }

    // A schedule that only has its activity left uses duration instead of a separate end.
    public static void RetainActivityDuration(ItemSchedule schedule)
    {
        schedule.DurationMinutes = schedule.GetDurationMinutes();
        schedule.EndDate = null;
        schedule.EndTime = null;
    }

    public static string? ApplyActivityEdit(Booking booking, CreateItineraryItemRequest request)
    {
        if (request.Date is not DateOnly date)
        {
            return "Choose a date for this activity or unlink its booking before making it unscheduled.";
        }

        var schedule = booking.PrimarySchedule;
        var previousDuration = schedule.GetDurationMinutes();
        var dateChanged = date != booking.StartDate;
        var startChanged = dateChanged || request.StartTime != booking.StartTime;
        if (previousDuration != request.DurationMinutes || (startChanged && previousDuration is not null))
        {
            schedule.EndDate = null;
            schedule.EndTime = null;
            schedule.DurationMinutes = request.DurationMinutes;
            if (request.StartTime is TimeOnly time && request.DurationMinutes is int minutes)
            {
                var start = date.ToDateTime(time);
                if (TimeSpan.FromMinutes(minutes) > DateTime.MaxValue - start)
                {
                    return "The duration puts the activity end outside the supported date range.";
                }

                var end = start.AddMinutes(minutes);
                schedule.EndDate = DateOnly.FromDateTime(end);
                schedule.EndTime = TimeOnly.FromDateTime(end);
                schedule.DurationMinutes = null;
            }
        }

        booking.StartDate = date;
        booking.StartTime = request.StartTime;
        booking.Location = request.Location?.Trim() is { Length: > 0 } location ? location : null;
        if (dateChanged) booking.DismissedOutsideTripWarningKey = null;
        return BookingValidation.Validate(LinkedRecordReviews.ToRequest(booking));
    }
}
