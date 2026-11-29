// Database model for one trip activity. It may be an unscheduled idea or
// have a date and time, and it can link to a separate booking.
namespace TravelAssistant.Models;

/// <summary>
/// Represents one planned activity. It can be unscheduled or placed on a specific day and time.
/// </summary>
public class ItineraryItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TripId { get; set; }

    public Trip Trip { get; set; } = null!;

    public Guid ItemCoreId { get; set; }

    public ItemCore ItemCore { get; set; } = null!;

    public Guid ScheduleId { get; set; }

    public ItemSchedule Schedule { get; set; } = null!;

    public Guid? BookingId { get; set; }

    public Booking? Booking { get; set; }

    public BookingActivityRole? BookingRole { get; set; }

    public bool BookingRequired { get; set; }

    public bool HasPendingDeletedBookingNotice { get; set; }

    public bool HasPendingBookingUpdateReview { get; set; }

    public bool HasPendingActivityUpdateReview { get; set; }

    public string? PendingBookingChangeFields { get; set; }

    public string? PendingActivityChangeFields { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateOnly? Date
    {
        get => Schedule.StartDate;
        set => Schedule.StartDate = value;
    }

    public TimeOnly? StartTime
    {
        get => Schedule.StartTime;
        set => Schedule.StartTime = value;
    }

    public int? DurationMinutes
    {
        get => Schedule.GetDurationMinutes();
        set => Schedule.DurationMinutes = value;
    }

    public TimeOnly? OpeningTime { get; set; }

    public TimeOnly? ClosingTime { get; set; }

    public ItineraryCategory? Category { get; set; }

    public decimal? Cost { get; set; }

    public string? Location
    {
        get => Schedule.Location;
        set => Schedule.Location = value;
    }

    public string? ExternalLink { get; set; }

    public ItineraryPriority Priority { get; set; } = ItineraryPriority.WouldLikeToDo;

    public string? Note { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Groups itinerary activities for display and filtering.</summary>
public enum ItineraryCategory
{
    Museum,
    Tour,
    Event,
    Food,
    Beach,
    Bar,
    Attraction,
    Other
}

/// <summary>Captures how essential an activity is to the trip.</summary>
public enum ItineraryPriority
{
    MustDo,
    WouldLikeToDo,
    Optional
}
