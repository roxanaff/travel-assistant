// Database model for a reservation. It stores booking and payment details;
// related activities and an expense remain separate records.
namespace TravelAssistant.Models;

/// <summary>Represents one reservation recorded for a trip.</summary>
public class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TripId { get; set; }

    public Trip Trip { get; set; } = null!;

    public Guid ItemCoreId { get; set; }

    public ItemCore ItemCore { get; set; } = null!;

    public ItemCost ItemCost { get; set; } = null!;

    public ItemPaymentTotals PaymentTotals { get; set; } = null!;

    public string Name { get; set; } = string.Empty;

    public BookingCategory? Category { get; set; }

    public BookingStatus? Status { get; set; }

    public string? Provider { get; set; }

    public string? ConfirmationNumber { get; set; }

    public Guid PrimaryScheduleId { get; set; }

    public ItemSchedule PrimarySchedule { get; set; } = null!;

    public DateOnly StartDate
    {
        get => PrimarySchedule.StartDate!.Value;
        set => PrimarySchedule.StartDate = value;
    }

    public TimeOnly? StartTime
    {
        get => PrimarySchedule.StartTime;
        set => PrimarySchedule.StartTime = value;
    }

    public DateOnly? EndDate
    {
        get => PrimarySchedule.EndDate;
        set => PrimarySchedule.EndDate = value;
    }

    public TimeOnly? EndTime
    {
        get => PrimarySchedule.EndTime;
        set => PrimarySchedule.EndTime = value;
    }

    public string? Location
    {
        get => PrimarySchedule.Location;
        set => PrimarySchedule.Location = value;
    }

    public string? StartLocation
    {
        get => PrimarySchedule.StartLocation;
        set => PrimarySchedule.StartLocation = value;
    }

    public string? EndLocation
    {
        get => PrimarySchedule.EndLocation;
        set => PrimarySchedule.EndLocation = value;
    }

    public Guid? ReturnScheduleId { get; set; }

    public ItemSchedule? ReturnSchedule { get; set; }

    public DateOnly? ReturnStartDate => ReturnSchedule?.StartDate;

    public TimeOnly? ReturnStartTime => ReturnSchedule?.StartTime;

    public string? ReturnStartLocation => ReturnSchedule?.StartLocation;

    public DateOnly? ReturnEndDate => ReturnSchedule?.EndDate;

    public TimeOnly? ReturnEndTime => ReturnSchedule?.EndTime;

    public string? ReturnEndLocation => ReturnSchedule?.EndLocation;

    public string? ExternalLink { get; set; }

    public string? Note { get; set; }

    /// <summary><c>null</c> means unknown, zero means explicitly free, and a positive value means paid or payable.</summary>
    public decimal? TotalCost
    {
        get => ItemCost.Cost;
        set => ItemCost.Cost = value;
    }

    public decimal AmountPaid
    {
        get => PaymentTotals.Paid;
        set => PaymentTotals.Paid = value;
    }

    public decimal? AmountRefunded
    {
        get => PaymentTotals.Refunded == 0 ? null : PaymentTotals.Refunded;
        set => PaymentTotals.Refunded = value ?? 0;
    }

    public PaymentAmounts GetPaymentAmounts() => new(PaymentTotals.Paid, PaymentTotals.Refunded);

    public bool HasPendingDeletedActivityNotice { get; set; }

    public bool HasPendingDeletedExpenseNotice { get; set; }

    public string? DismissedOutsideTripWarningKey { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public List<ItineraryItem> Activities { get; set; } = [];

    public Expense? Expense { get; set; }
}

public enum BookingCategory
{
    Accommodation,
    Flight,
    RailBusFerry,
    LocalTransport,
    CarHire,
    MuseumAttraction,
    TourActivity,
    ConcertEvent,
    Restaurant,
    Other
}

public enum BookingStatus
{
    Requested,
    Confirmed,
    Cancelled
}

public enum BookingActivityRole
{
    General,
    Outbound,
    Return
}
