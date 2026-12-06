// The backend's main connection to stored data. EF Core uses the model classes
// and the relationship rules here to read and write database records.
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TravelAssistant.Models;
using TravelAssistant.Validation;

namespace TravelAssistant.Data;

/// <summary>
/// The application's unit of work for PostgreSQL. Entity Framework uses this class to translate
/// the model classes and relationships below into database tables and constraints.
/// </summary>
public class TravelAssistantDbContext(DbContextOptions<TravelAssistantDbContext> options)
    : IdentityUserContext<User, Guid>(options), IDataProtectionKeyContext
{
    // Each DbSet represents a queryable table and the collection used to add or remove its rows.
    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<PlannedCost> PlannedCosts => Set<PlannedCost>();
    public DbSet<ItineraryItem> ItineraryItems => Set<ItineraryItem>();
    public DbSet<PackingItem> PackingItems => Set<PackingItem>();
    public DbSet<TodoItem> TodoItems => Set<TodoItem>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<ItemCore> ItemCores => Set<ItemCore>();
    public DbSet<ItemSchedule> ItemSchedules => Set<ItemSchedule>();
    public DbSet<ItemCost> ItemCosts => Set<ItemCost>();
    public DbSet<ItemPaymentTotals> ItemPaymentTotals => Set<ItemPaymentTotals>();

    public DbSet<LinkedRecordReview> LinkedRecordReviews => Set<LinkedRecordReview>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    // Sets up field limits, links, and database rules that protect stored data
    // even when a request does not come from the normal browser form.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        ConfigureSharedItems(modelBuilder);

        modelBuilder.Entity<LinkedRecordReview>(review =>
        {
            review.Property(item => item.SourceKind).HasConversion<string>().HasMaxLength(30);
            review.Property(item => item.TargetKind).HasConversion<string>().HasMaxLength(30);
            review.Property(item => item.Revision).IsConcurrencyToken();
            review.HasIndex(item => new { item.TripId, item.SourceId, item.TargetId }).IsUnique();
            review.HasOne(item => item.Trip)
                .WithMany()
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // These database rules mirror the validation layer and protect data even if an API client
        // bypasses the frontend.
        modelBuilder.Entity<Trip>(trip =>
        {
            trip.HasOne(item => item.User)
                .WithMany(user => user.Trips)
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            trip.Property(item => item.Name).HasMaxLength(150).IsRequired();
            trip.Property(item => item.Destination).HasMaxLength(200);
            trip.Property(item => item.Type).HasConversion<string>().HasMaxLength(30);
            trip.Property(item => item.Budget).HasPrecision(12, 2);
            trip.Property(item => item.Currency).HasMaxLength(3).IsRequired();
            trip.Property(item => item.Note).HasMaxLength(1000);
            trip.Property(item => item.HasStartedPackingList).HasDefaultValue(false);
            trip.Property(item => item.HasStartedTodoList).HasDefaultValue(false);
            trip.Property(item => item.HasPendingTodoDeadlineReview).HasDefaultValue(false);
        });

        modelBuilder.Entity<User>(user =>
        {
            user.Property(item => item.DisplayName).HasMaxLength(100).IsRequired();
        });

        modelBuilder.Entity<Expense>(expense =>
        {
            expense.Property(item => item.Name).HasMaxLength(150).IsRequired();
            expense.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            expense.HasOne(item => item.ItemCore)
                .WithMany()
                .HasForeignKey(item => new { item.TripId, item.ItemCoreId })
                .HasPrincipalKey(item => new { item.TripId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            expense.HasOne(item => item.PaymentTotals)
                .WithOne()
                .HasForeignKey<Expense>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.NoAction);
            expense.Navigation(item => item.PaymentTotals).AutoInclude();
            expense.Navigation(item => item.ItemCore).AutoInclude();
            expense.Property(item => item.HasPendingDeletedBookingNotice).HasDefaultValue(false);
            // An actual expense can represent at most one planned cost.
            expense.HasIndex(item => item.PlannedCostId).IsUnique();
            expense.HasIndex(item => item.BookingId).IsUnique();
            expense.HasOne(item => item.Booking)
                .WithOne(booking => booking.Expense)
                .HasForeignKey<Expense>(item => item.BookingId)
                .OnDelete(DeleteBehavior.SetNull);
            expense.HasOne(item => item.Trip)
                .WithMany(trip => trip.Expenses)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade); // Deleting a trip removes its child records.
            expense.HasOne(item => item.PlannedCost)
                .WithOne(cost => cost.Expense)
                .HasForeignKey<Expense>(item => item.PlannedCostId)
                .OnDelete(DeleteBehavior.SetNull); // Keep an expense if its linked plan is removed.
        });

        modelBuilder.Entity<PlannedCost>(plannedCost =>
        {
            plannedCost.Property(item => item.Name).HasMaxLength(150).IsRequired();
            plannedCost.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            plannedCost.HasOne(item => item.ItemCore)
                .WithMany()
                .HasForeignKey(item => new { item.TripId, item.ItemCoreId })
                .HasPrincipalKey(item => new { item.TripId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            plannedCost.HasOne(item => item.ItemCost)
                .WithOne(cost => cost.PlannedCost)
                .HasForeignKey<PlannedCost>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.NoAction);
            plannedCost.Navigation(item => item.ItemCost).AutoInclude();
            plannedCost.Navigation(item => item.ItemCore).AutoInclude();
            plannedCost.HasOne(item => item.Trip)
                .WithMany(trip => trip.PlannedCosts)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ItineraryItem>(itineraryItem =>
        {
            itineraryItem.Property(item => item.Name).HasMaxLength(150).IsRequired();
            itineraryItem.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            itineraryItem.Property(item => item.Cost).HasPrecision(12, 2);
            itineraryItem.Ignore(item => item.Date);
            itineraryItem.Ignore(item => item.StartTime);
            itineraryItem.Ignore(item => item.DurationMinutes);
            itineraryItem.Ignore(item => item.Location);
            itineraryItem.Property(item => item.ExternalLink).HasMaxLength(2000);
            itineraryItem.Property(item => item.Priority).HasConversion<string>().HasMaxLength(30).IsRequired();
            itineraryItem.Property(item => item.Note).HasMaxLength(1000);
            itineraryItem.Property(item => item.BookingRole).HasConversion<string>().HasMaxLength(20);
            itineraryItem.Property(item => item.BookingRequired).HasDefaultValue(false);
            itineraryItem.Property(item => item.HasPendingDeletedBookingNotice).HasDefaultValue(false);
            itineraryItem.Property(item => item.HasPendingBookingUpdateReview).HasDefaultValue(false);
            itineraryItem.Property(item => item.HasPendingActivityUpdateReview).HasDefaultValue(false);
            itineraryItem.Property(item => item.PendingBookingChangeFields).HasMaxLength(100);
            itineraryItem.Property(item => item.PendingActivityChangeFields).HasMaxLength(100);
            itineraryItem.HasOne(item => item.Trip)
                .WithMany(trip => trip.ItineraryItems)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
            itineraryItem.HasOne(item => item.Booking)
                .WithMany(booking => booking.Activities)
                .HasForeignKey(item => item.BookingId)
                .OnDelete(DeleteBehavior.SetNull);
            itineraryItem.HasOne(item => item.ItemCore)
                .WithMany()
                .HasForeignKey(item => new { item.TripId, item.ItemCoreId })
                .HasPrincipalKey(item => new { item.TripId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            itineraryItem.HasOne(item => item.Schedule)
                .WithMany()
                .HasForeignKey(item => new { item.ItemCoreId, item.ScheduleId })
                .HasPrincipalKey(item => new { item.ItemCoreId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            itineraryItem.Navigation(item => item.ItemCore).AutoInclude();
            itineraryItem.Navigation(item => item.Schedule).AutoInclude();
        });

        modelBuilder.Entity<Booking>(booking =>
        {
            booking.Property(item => item.Name).HasMaxLength(150).IsRequired();
            booking.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            booking.Property(item => item.Status).HasConversion<string>().HasMaxLength(20);
            booking.Property(item => item.Provider).HasMaxLength(200);
            booking.Property(item => item.ConfirmationNumber).HasMaxLength(100);
            booking.Ignore(item => item.StartDate);
            booking.Ignore(item => item.StartTime);
            booking.Ignore(item => item.EndDate);
            booking.Ignore(item => item.EndTime);
            booking.Ignore(item => item.Location);
            booking.Ignore(item => item.StartLocation);
            booking.Ignore(item => item.EndLocation);
            booking.Ignore(item => item.ReturnStartDate);
            booking.Ignore(item => item.ReturnStartTime);
            booking.Ignore(item => item.ReturnStartLocation);
            booking.Ignore(item => item.ReturnEndDate);
            booking.Ignore(item => item.ReturnEndTime);
            booking.Ignore(item => item.ReturnEndLocation);
            booking.Property(item => item.ExternalLink).HasMaxLength(2000);
            booking.Property(item => item.Note).HasMaxLength(1000);
            booking.Ignore(item => item.TotalCost);
            booking.Ignore(item => item.AmountPaid);
            booking.Ignore(item => item.AmountRefunded);
            booking.HasOne(item => item.ItemCore)
                .WithOne()
                .HasForeignKey<Booking>(item => new { item.TripId, item.ItemCoreId })
                .HasPrincipalKey<ItemCore>(item => new { item.TripId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            booking.HasOne(item => item.ItemCost)
                .WithOne()
                .HasForeignKey<Booking>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.NoAction);
            booking.HasOne(item => item.PaymentTotals)
                .WithOne()
                .HasForeignKey<Booking>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.NoAction);
            booking.Navigation(item => item.ItemCore).AutoInclude();
            booking.Navigation(item => item.ItemCost).AutoInclude();
            booking.Navigation(item => item.PaymentTotals).AutoInclude();
            booking.HasOne(item => item.PrimarySchedule)
                .WithOne()
                .HasForeignKey<Booking>(item => new { item.ItemCoreId, item.PrimaryScheduleId })
                .HasPrincipalKey<ItemSchedule>(item => new { item.ItemCoreId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            booking.Navigation(item => item.PrimarySchedule).AutoInclude();
            booking.HasOne(item => item.ReturnSchedule)
                .WithOne()
                .HasForeignKey<Booking>(item => new { item.ItemCoreId, item.ReturnScheduleId })
                .HasPrincipalKey<ItemSchedule>(item => new { item.ItemCoreId, item.Id })
                .OnDelete(DeleteBehavior.NoAction);
            booking.Navigation(item => item.ReturnSchedule).AutoInclude();
            booking.Property(item => item.HasPendingDeletedActivityNotice).HasDefaultValue(false);
            booking.Property(item => item.HasPendingDeletedExpenseNotice).HasDefaultValue(false);
            booking.Property(item => item.DismissedOutsideTripWarningKey).HasMaxLength(64);
            booking.HasOne(item => item.Trip)
                .WithMany(trip => trip.Bookings)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PackingItem>(packingItem =>
        {
            // Database-level guard for data written outside the normal request validation flow.
            packingItem.ToTable(item => item.HasCheckConstraint(
                "CK_PackingItems_Quantity_Positive",
                "\"Quantity\" > 0"));
            packingItem.Property(item => item.Name).HasMaxLength(150).IsRequired();
            packingItem.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            packingItem.Property(item => item.Quantity).HasDefaultValue(1);
            packingItem.Property(item => item.IsPacked).HasDefaultValue(false);
            packingItem.Property(item => item.SortOrder).HasDefaultValue(0);
            packingItem.HasOne(item => item.Trip)
                .WithMany(trip => trip.PackingItems)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TodoItem>(todoItem =>
        {
            todoItem.Property(item => item.Name).HasMaxLength(150).IsRequired();
            todoItem.Property(item => item.Category).HasConversion<string>().HasMaxLength(30);
            todoItem.Property(item => item.IsCompleted).HasDefaultValue(false);
            todoItem.Property(item => item.SortOrder).HasDefaultValue(0);
            todoItem.HasOne(item => item.Trip)
                .WithMany(trip => trip.TodoItems)
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureSharedItems(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ItemCore>(core =>
        {
            core.Property(item => item.Revision).IsConcurrencyToken();
            core.HasOne(item => item.Trip)
                .WithMany()
                .HasForeignKey(item => item.TripId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ItemSchedule>(schedule =>
        {
            schedule.Property(item => item.Kind).HasConversion<string>().HasMaxLength(20);
            schedule.Property(item => item.FixedSlot).HasConversion<string>().HasMaxLength(20);
            schedule.Property(item => item.Location).HasMaxLength(300);
            schedule.Property(item => item.StartLocation).HasMaxLength(300);
            schedule.Property(item => item.EndLocation).HasMaxLength(300);
            schedule.HasIndex(item => new { item.ItemCoreId, item.FixedSlot }).IsUnique();
            schedule.HasOne(item => item.ItemCore)
                .WithMany()
                .HasForeignKey(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.Cascade);
            schedule.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_ItemSchedules_StartTimeRequiresDate",
                    "\"StartTime\" IS NULL OR \"StartDate\" IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_ItemSchedules_DurationWithoutEnd",
                    // An earlier itinerary migration rounded short events to zero minutes.
                    "\"DurationMinutes\" IS NULL OR ((\"DurationMinutes\" > 0 OR "
                    + "(\"DurationMinutes\" = 0 AND \"Kind\" = 'Event')) "
                    + "AND \"EndDate\" IS NULL AND \"EndTime\" IS NULL)");
            });
        });

        modelBuilder.Entity<ItemCost>(cost =>
        {
            cost.HasKey(item => item.ItemCoreId);
            cost.Property(item => item.Cost).HasPrecision(12, 2);
            cost.HasOne(item => item.ItemCore)
                .WithOne()
                .HasForeignKey<ItemCost>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.Cascade);
            cost.ToTable(table => table.HasCheckConstraint(
                "CK_ItemCosts_CostRange",
                FormattableString.Invariant($"CAST(\"Cost\" AS numeric) BETWEEN 0 AND {MoneyValidation.MaximumAmount}")));
        });

        modelBuilder.Entity<ItemPaymentTotals>(totals =>
        {
            totals.HasKey(item => item.ItemCoreId);
            totals.Property(item => item.Paid).HasPrecision(12, 2);
            totals.Property(item => item.Refunded).HasPrecision(12, 2);
            totals.HasOne(item => item.ItemCore)
                .WithOne()
                .HasForeignKey<ItemPaymentTotals>(item => item.ItemCoreId)
                .OnDelete(DeleteBehavior.Cascade);
            totals.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_ItemPaymentTotals_PaidRange",
                    FormattableString.Invariant($"CAST(\"Paid\" AS numeric) BETWEEN 0 AND {MoneyValidation.MaximumAmount}"));
                table.HasCheckConstraint(
                    "CK_ItemPaymentTotals_RefundedRange",
                    "CAST(\"Refunded\" AS numeric) BETWEEN 0 AND CAST(\"Paid\" AS numeric)");
            });
        });
    }
}
