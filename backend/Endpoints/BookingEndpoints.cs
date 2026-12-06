// Handles reservation requests and their links to activities and the budget.
// BookingValidation checks input; this file coordinates database changes.
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using TravelAssistant.Contracts;
using TravelAssistant.Data;
using TravelAssistant.Models;
using TravelAssistant.Validation;
using TravelAssistant.Services;

namespace TravelAssistant.Endpoints;

public sealed record DismissBookingDateWarningRequest(string Key);
public sealed record SetBookingPaymentRequest(
    decimal AmountPaid,
    decimal ExpectedAmountPaid,
    decimal? ExpectedTotalCost,
    BookingStatus? ExpectedStatus,
    decimal? ExpectedAmountRefunded);

/// <summary>Defines the API workflow for trip bookings and their first-version relationships.</summary>
public static class BookingEndpoints
{
    /// <summary>Connects booking URLs to their request handlers and the owned-trip check.</summary>
    public static IEndpointRouteBuilder MapBookingEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapOwnedTripGroup();

        routes.MapGet("/bookings", async (Guid tripId, TravelAssistantDbContext database) =>
        {
            var tripExists = await database.Trips.AnyAsync(trip => trip.Id == tripId);
            if (!tripExists)
            {
                return Results.NotFound();
            }

            var bookings = await database.Bookings
                .Where(booking => booking.TripId == tripId)
                .Include(booking => booking.Trip)
                .Include(booking => booking.Activities)
                .Include(booking => booking.Expense)
                .Include(booking => booking.ItemCost).ThenInclude(cost => cost.PlannedCost)
                .ToListAsync();

            var ordered = bookings
                .OrderBy(booking => booking.Status == BookingStatus.Cancelled)
                .ThenBy(booking => booking.StartDate)
                .ThenBy(booking => booking.StartTime == null)
                .ThenBy(booking => booking.StartTime)
                .ThenBy(booking => booking.CreatedAtUtc);

            return Results.Ok(ordered.Select(ToResponse));
        }).WithName("GetBookings");

        routes.MapGet("/bookings/{id:guid}", async (Guid tripId, Guid id, TravelAssistantDbContext database) =>
        {
            var booking = await FindBooking(tripId, id, database);
            return booking is null ? Results.NotFound() : Results.Ok(ToResponse(booking));
        }).WithName("GetBooking");

        routes.MapPost("/bookings", async (Guid tripId, SaveBookingRequest request, TravelAssistantDbContext database) =>
        {
            var validationError = BookingValidation.Validate(request);
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            var trip = await database.Trips.SingleOrDefaultAsync(trip => trip.Id == tripId);
            if (trip is null)
            {
                return Results.NotFound();
            }

            var core = new ItemCore { TripId = tripId };
            var booking = new Booking
            {
                TripId = tripId,
                Trip = trip,
                ItemCore = core,
                PrimarySchedule = new ItemSchedule { ItemCore = core },
                ItemCost = new ItemCost { ItemCore = core },
                PaymentTotals = new ItemPaymentTotals { ItemCore = core }
            };
            ApplyRequest(booking, request, database);
            database.Bookings.Add(booking);
            await database.SaveChangesAsync();

            return Results.Created($"/api/trips/{tripId}/bookings/{booking.Id}", ToResponse(booking));
        }).WithName("CreateBooking");

        routes.MapPut("/bookings/{id:guid}", async (
            Guid tripId,
            Guid id,
            SaveBookingRequest request,
            TravelAssistantDbContext database) =>
        {
            var validationError = BookingValidation.Validate(request);
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            var booking = await FindBooking(tripId, id, database);
            if (booking is null)
            {
                return Results.NotFound();
            }

            var hasSharedSchedule = booking.Activities.Any(activity => SharedEventSchedule.IsShared(booking, activity));
            if ((hasSharedSchedule || request.ExpectedRevision.HasValue)
                && request.ExpectedRevision != booking.ItemCore.Revision)
            {
                return Results.Conflict("The booking or related activity changed. Refresh before saving.");
            }

            if ((request.TotalCost is null || request.TotalCost == 0) && booking.Expense is not null)
            {
                return Results.Conflict("Unlink or delete the related expense before clearing this booking's cost.");
            }

            if (request.TotalCost is null or 0 && await database.PlannedCosts.AnyAsync(item => item.ItemCoreId == booking.ItemCoreId))
            {
                return Results.Conflict("Remove the related planned cost before clearing this booking's cost.");
            }

            if (request.AmountPaid == 0 && booking.Expense?.SharesBookingPayment == true)
            {
                return Results.Conflict("Unlink or delete the related expense before clearing this booking's payment.");
            }

            if (hasSharedSchedule && !SharedEventSchedule.Supports(request.Category))
            {
                return Results.Conflict("Unlink the activity before changing to this booking category.");
            }
            foreach (var activity in booking.Activities)
            {
                var changedFields = GetChangedFields(
                    booking,
                    request,
                    activity.BookingRole ?? BookingActivityRole.General);
                if (SharedEventSchedule.IsShared(booking, activity))
                {
                    changedFields.RemoveAll(field => field != "cost");
                }
                if (changedFields.Count > 0)
                {
                    activity.HasPendingActivityUpdateReview = true;
                    activity.PendingActivityChangeFields = MergeChangeFields(
                        activity.PendingActivityChangeFields,
                        changedFields);
                }
            }

            ApplyRequest(booking, request, database);
            await LinkedRecordReviews.TrackAsync(database, booking);
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateException exception) when (BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict("The booking changed while saving. Refresh and try again.");
            }
            return Results.Ok(ToResponse(booking));
        }).WithName("UpdateBooking");

        routes.MapPost("/bookings/{id:guid}/payment", async (
            Guid tripId,
            Guid id,
            SetBookingPaymentRequest request,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var booking = await FindBooking(tripId, id, database);
            if (booking is null) return Results.NotFound();
            if (booking.AmountPaid != request.ExpectedAmountPaid || booking.TotalCost != request.ExpectedTotalCost
                || booking.Status != request.ExpectedStatus || booking.AmountRefunded != request.ExpectedAmountRefunded)
            {
                return Results.Conflict("This booking's payment details changed. Refresh before updating them.");
            }
            if (booking.Status == BookingStatus.Cancelled || booking.TotalCost is null or <= 0)
                return Results.Conflict("Use the booking edit form to change this booking's payment details.");
            if (request.AmountPaid == 0 && booking.Expense?.SharesBookingPayment == true)
            {
                return Results.Conflict("Unlink or delete the related expense before clearing this booking's payment.");
            }
            var validationError = BookingValidation.Validate(LinkedRecordReviews.ToRequest(booking) with
            {
                AmountPaid = request.AmountPaid,
            });
            if (validationError is not null) return Results.BadRequest(validationError);

            booking.AmountPaid = request.AmountPaid;
            await LinkedRecordReviews.TrackAsync(database, booking);
            try
            {
                await database.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();
            }
            catch (Exception exception) when (exception is DbUpdateException
                || BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict("The booking changed while saving. Refresh and try again.");
            }
            return Results.Ok(ToResponse(booking));
        }).WithName("SetBookingPayment");

        routes.MapDelete("/bookings/{id:guid}", async (Guid tripId, Guid id, TravelAssistantDbContext database) =>
        {
            var booking = await FindBooking(tripId, id, database);
            if (booking is null)
            {
                return Results.NotFound();
            }

            foreach (var activity in booking.Activities)
            {
                activity.HasPendingDeletedBookingNotice = true;
            }

            if (booking.Expense is not null)
            {
                booking.Expense.HasPendingDeletedBookingNotice = true;
            }

            var retainSchedule = booking.Activities.Any(activity => SharedEventSchedule.IsShared(booking, activity));
            var retainPayments = booking.Expense?.SharesBookingPayment == true;
            var retainCost = await database.PlannedCosts.AnyAsync(item => item.ItemCoreId == booking.ItemCoreId);
            database.Bookings.Remove(booking);
            if (retainPayments || retainCost || retainSchedule)
            {
                booking.ItemCore.Revision = Guid.NewGuid();
                if (retainSchedule) SharedEventSchedule.RetainActivityDuration(booking.PrimarySchedule);
                else database.ItemSchedules.Remove(booking.PrimarySchedule);
                if (booking.ReturnSchedule is { } returnSchedule) database.ItemSchedules.Remove(returnSchedule);
                if (!retainCost) database.ItemCosts.Remove(booking.ItemCost);
                if (!retainPayments) database.ItemPaymentTotals.Remove(booking.PaymentTotals);
            }
            else
            {
                database.ItemCores.Remove(booking.ItemCore);
            }
            await LinkedRecordReviews.ClearRecordAsync(database, tripId, id);
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateException exception) when (BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict("The booking changed while deleting it. Refresh and try again.");
            }
            return Results.NoContent();
        }).WithName("DeleteBooking");

        routes.MapPost("/bookings/{id:guid}/dismiss-deleted-link-notices", async (
            Guid tripId,
            Guid id,
            TravelAssistantDbContext database) =>
        {
            var booking = await database.Bookings.SingleOrDefaultAsync(item => item.Id == id && item.TripId == tripId);
            if (booking is null)
            {
                return Results.NotFound();
            }

            booking.HasPendingDeletedActivityNotice = false;
            booking.HasPendingDeletedExpenseNotice = false;
            await database.SaveChangesAsync();
            return Results.NoContent();
        }).WithName("DismissBookingDeletedLinkNotices");

        routes.MapPost("/bookings/{id:guid}/activities/{activityId:guid}", async (
            Guid tripId,
            Guid id,
            Guid activityId,
            LinkBookingActivityRequest request,
            TravelAssistantDbContext database) =>
        {
            var booking = await FindBooking(tripId, id, database);
            var activity = await database.ItineraryItems
                .SingleOrDefaultAsync(item => item.Id == activityId && item.TripId == tripId);
            if (booking is null || activity is null)
            {
                return Results.NotFound();
            }

            if (activity.BookingId is not null && activity.BookingId != booking.Id)
            {
                return Results.Conflict("This activity is already linked to another booking.");
            }

            if (request.Role != BookingActivityRole.General
                && booking.Category is not BookingCategory.Flight and not BookingCategory.RailBusFerry)
            {
                return Results.BadRequest("Journey-leg links are available only for flight, train, bus, or ferry bookings.");
            }

            if (request.Role == BookingActivityRole.Return && booking.ReturnStartDate is null)
            {
                return Results.BadRequest("Add a return journey before linking a return activity.");
            }

            if (SharedEventSchedule.IsShared(booking, activity))
            {
                return ActivityLinkResponse(booking, activity, true);
            }

            var eligible = request.ShareSchedule && SharedEventSchedule.IsEligible(booking, activity, request.Role)
                && !await database.PlannedCosts.AnyAsync(plan => plan.ItemCoreId == activity.ItemCoreId)
                && !await database.Expenses.AnyAsync(expense => expense.ItemCoreId == activity.ItemCoreId);
            var differences = eligible ? SharedEventSchedule.Differences(booking, activity) : [];
            if (request.ScheduleSelection is { } selection)
            {
                if (!eligible || selection.BookingRevision != booking.ItemCore.Revision
                    || selection.ActivityRevision != activity.ItemCore.Revision)
                {
                    return Results.Conflict("The booking or activity changed while linking. Reopen the link form and try again.");
                }

                if (SharedEventSchedule.ApplySelection(booking, activity, differences, selection) is { } error)
                {
                    return Results.BadRequest(error);
                }
            }
            else if (request.ReviewSchedule && differences.Length > 0)
            {
                return Results.Ok(new { ScheduleReview = new
                {
                    BookingRevision = booking.ItemCore.Revision,
                    ActivityRevision = activity.ItemCore.Revision,
                    Differences = differences,
                } });
            }

            var shareSchedule = eligible && (differences.Length == 0 || request.ScheduleSelection is not null);
            activity.BookingId = booking.Id;
            await LinkedRecordReviews.ClearPairAsync(database, booking.Id, activity.Id);
            activity.BookingRole = request.Role;
            activity.BookingRequired = true;
            activity.HasPendingDeletedBookingNotice = false;
            activity.HasPendingBookingUpdateReview = false;
            activity.HasPendingActivityUpdateReview = false;
            activity.PendingBookingChangeFields = null;
            activity.PendingActivityChangeFields = null;
            if (shareSchedule) SharedEventSchedule.Link(database, booking, activity);
            await LinkedRecordReviews.InitialiseActivityLinkAsync(database, booking, activity);
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict("The booking or activity changed while linking. Refresh and try again.");
            }

            return ActivityLinkResponse(booking, activity, shareSchedule);
        }).WithName("LinkBookingActivity");

        routes.MapDelete("/bookings/{id:guid}/activities/{activityId:guid}", async (
            Guid tripId,
            Guid id,
            Guid activityId,
            bool? detachBooking,
            TravelAssistantDbContext database) =>
        {
            var activity = await database.ItineraryItems.Include(item => item.Booking).SingleOrDefaultAsync(item =>
                item.Id == activityId && item.TripId == tripId && item.BookingId == id);
            if (activity is null)
            {
                return Results.NotFound();
            }

            if (activity.Booking is Booking booking && SharedEventSchedule.IsShared(booking, activity))
            {
                if (detachBooking == true)
                {
                    var loadedBooking = await FindBooking(tripId, id, database);
                    if (loadedBooking is null) return Results.NotFound();
                    await FinancialUnlink.DetachBookingAsync(database, loadedBooking);
                }
                else
                {
                    SharedEventSchedule.DetachActivity(database, activity);
                }
            }
            activity.BookingId = null;
            await LinkedRecordReviews.ClearPairAsync(database, id, activityId);
            activity.BookingRole = null;
            activity.HasPendingBookingUpdateReview = false;
            activity.HasPendingActivityUpdateReview = false;
            activity.PendingBookingChangeFields = null;
            activity.PendingActivityChangeFields = null;
            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Results.Conflict("The booking or activity changed while unlinking. Refresh and try again.");
            }
            return Results.NoContent();
        }).WithName("UnlinkBookingActivity");

        routes.MapPost("/bookings/{id:guid}/activities/{activityId:guid}/dismiss-booking-update-review", async (
            Guid tripId,
            Guid id,
            Guid activityId,
            TravelAssistantDbContext database) =>
        {
            var activity = await database.ItineraryItems.SingleOrDefaultAsync(item =>
                item.Id == activityId && item.BookingId == id && item.TripId == tripId);
            if (activity is null)
            {
                return Results.NotFound();
            }

            activity.HasPendingBookingUpdateReview = false;
            activity.PendingBookingChangeFields = null;
            var review = await database.LinkedRecordReviews.SingleOrDefaultAsync(item =>
                item.TripId == tripId && item.SourceId == activityId && item.TargetId == id);
            if (review is not null) database.LinkedRecordReviews.Remove(review);
            await database.SaveChangesAsync();
            return Results.NoContent();
        }).WithName("DismissBookingUpdateReview");

        routes.MapPost("/bookings/{id:guid}/activities/{activityId:guid}/dismiss-activity-update-review", async (
            Guid tripId,
            Guid id,
            Guid activityId,
            TravelAssistantDbContext database) =>
        {
            var activity = await database.ItineraryItems.SingleOrDefaultAsync(item =>
                item.Id == activityId && item.BookingId == id && item.TripId == tripId);
            if (activity is null)
            {
                return Results.NotFound();
            }

            activity.HasPendingActivityUpdateReview = false;
            activity.PendingActivityChangeFields = null;
            var review = await database.LinkedRecordReviews.SingleOrDefaultAsync(item =>
                item.TripId == tripId && item.SourceId == id && item.TargetId == activityId);
            if (review is not null) database.LinkedRecordReviews.Remove(review);
            await database.SaveChangesAsync();
            return Results.NoContent();
        }).WithName("DismissActivityUpdateReview");

        routes.MapPost("/bookings/{id:guid}/planned-costs", async (
            Guid tripId,
            Guid id,
            CreateBookingPlannedCostRequest request,
            TravelAssistantDbContext database) =>
        {
            var booking = await FindBooking(tripId, id, database);
            if (booking is null) return Results.NotFound();

            const string staleMessage = "The booking or a related entry changed. Refresh before adding a planned cost.";
            if (request.ExpectedRevision != booking.ItemCore.Revision) return Results.Conflict(staleMessage);
            if (booking.ItemCost.PlannedCost is not null)
            {
                return Results.Conflict("This booking already has a linked planned cost.");
            }

            var expense = booking.Expense;
            if (expense is { PlannedCostId: not null })
            {
                return Results.Conflict("The linked expense already has a planned cost.");
            }

            var validationError = PlannedCostValidation.Validate(
                new CreatePlannedCostRequest(request.Name, request.Category, booking.TotalCost ?? 0));
            if (validationError is not null) return Results.BadRequest(validationError);

            var plan = new PlannedCost
            {
                TripId = tripId,
                Name = NormalizeBudgetName(request.Name),
                Category = request.Category,
                ItemCore = booking.ItemCore,
                ItemCost = booking.ItemCost
            };
            database.PlannedCosts.Add(plan);
            if (expense is { SharesBookingPayment: true })
            {
                expense.PlannedCost = plan;
            }
            booking.ItemCore.Revision = Guid.NewGuid();

            try
            {
                await database.SaveChangesAsync();
            }
            catch (DbUpdateException exception) when (
                BudgetRelationshipConstraintErrors.IsBookingPlannedCostViolation(exception)
                || BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict(staleMessage);
            }

            return Results.Created($"/api/trips/{tripId}/planned-costs/{plan.Id}", ToResponse(booking));
        }).WithName("CreateBookingPlannedCost");

        routes.MapPost("/bookings/{id:guid}/planned-costs/{planId:guid}", async (
            Guid tripId,
            Guid id,
            Guid planId,
            LinkBookingPlannedCostRequest request,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var booking = await FindBooking(tripId, id, database);
            var plan = await database.PlannedCosts.Include(item => item.Expense)
                .SingleOrDefaultAsync(item => item.TripId == tripId && item.Id == planId);
            if (booking is null || plan is null) return Results.NotFound();
            if (plan.ItemCoreId == booking.ItemCoreId) return Results.Ok(ToResponse(booking));

            const string staleMessage = "The booking or planned cost changed. Refresh before linking.";
            if (request.BookingRevision != booking.ItemCore.Revision
                || request.PlannedCostRevision != plan.ItemCore.Revision)
            {
                return Results.Conflict(staleMessage);
            }

            if (booking.ItemCost.PlannedCost is not null || booking.Expense?.PlannedCostId is not null)
            {
                return Results.Conflict("The booking or its expense already has a planned cost.");
            }
            if (plan.Expense is not null
                || await database.Expenses.AnyAsync(item => item.ItemCoreId == plan.ItemCoreId)
                || await database.ItineraryItems.AnyAsync(item => item.ItemCoreId == plan.ItemCoreId)
                || await database.Bookings.AnyAsync(item => item.ItemCoreId == plan.ItemCoreId))
            {
                return Results.Conflict("Only a standalone planned cost can be linked here.");
            }

            var total = request.TotalSource switch
            {
                BookingExpenseTotalSource.Booking => booking.TotalCost,
                BookingExpenseTotalSource.PlannedCost => plan.Amount,
                null when booking.TotalCost is null || booking.TotalCost == plan.Amount => plan.Amount,
                _ => null
            };
            if (total is null or <= 0)
            {
                return Results.BadRequest("Choose a total cost greater than zero before linking.");
            }
            var paymentError = BookingValidation.ValidatePayment(total, booking.AmountPaid, booking.AmountRefunded, booking.Status);
            if (paymentError is not null) return Results.BadRequest(paymentError);

            booking.TotalCost = total;
            await LinkedRecordReviews.TrackAsync(database, booking);
            var originalCore = plan.ItemCore;
            plan.ItemCore = booking.ItemCore;
            plan.ItemCost = booking.ItemCost;
            if (booking.Expense is { SharesBookingPayment: true } expense)
            {
                expense.PlannedCost = plan;
            }
            database.ChangeTracker.DetectChanges();
            database.ItemCores.Remove(originalCore);

            try
            {
                await database.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();
            }
            catch (Exception exception) when (
                (exception is DbUpdateException update && BudgetRelationshipConstraintErrors.IsBookingPlannedCostViolation(update))
                || BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict(staleMessage);
            }
            return Results.Ok(ToResponse(booking));
        }).WithName("LinkBookingPlannedCost");

        routes.MapPost("/bookings/{id:guid}/expenses", async (
            Guid tripId,
            Guid id,
            CreateBookingExpenseRequest request,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var validationError = ExpenseValidation.Validate(new CreateExpenseRequest(
                request.Name,
                request.Category,
                request.Amount,
                request.ExpenseDate,
                null));
            if (validationError is not null)
            {
                return Results.BadRequest(validationError);
            }

            var booking = await FindBooking(tripId, id, database);
            if (booking is null)
            {
                return Results.NotFound();
            }

            if (booking.Expense is { SharesBookingPayment: true } existing)
            {
                return Results.Ok(ToExpenseResponse(existing, booking));
            }

            var eligibilityError = ValidateExpenseEligibility(booking);
            if (eligibilityError is not null)
            {
                return eligibilityError;
            }

            if (booking.Expense is not null)
            {
                return Results.Conflict("This booking already has a linked expense.");
            }

            if (request.PaymentUpdate is not null)
            {
                var paymentError = BookingExpensePayments.Apply(booking, request.Amount, request.PaymentUpdate);
                if (paymentError is not null) return Results.Conflict(paymentError);
                await LinkedRecordReviews.TrackAsync(database, booking);
            }
            else if (request.Amount != booking.GetPaymentAmounts().Net)
            {
                return Results.Conflict("Confirm the change to the booking payment before adding this expense.");
            }
            else
            {
                booking.ItemCore.Revision = Guid.NewGuid();
            }

            var expense = new Expense
            {
                TripId = tripId,
                Booking = booking,
                PlannedCost = await database.PlannedCosts.SingleOrDefaultAsync(item => item.ItemCoreId == booking.ItemCoreId),
                Name = NormalizeBudgetName(request.Name),
                Category = request.Category,
                ItemCore = booking.ItemCore,
                PaymentTotals = booking.PaymentTotals,
                ExpenseDate = request.ExpenseDate
            };
            database.Expenses.Add(expense);
            try
            {
                await database.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();
            }
            catch (Exception exception) when (
                BudgetRelationshipConstraintErrors.IsBookingExpenseViolation(exception))
            {
                return Results.Conflict("This booking already has a linked expense.");
            }
            catch (Exception exception) when (BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict("The booking changed while adding the expense. Refresh and try again.");
            }

            return Results.Created(
                $"/api/trips/{tripId}/expenses/{expense.Id}",
                ToExpenseResponse(expense, booking));
        }).WithName("CreateBookingExpense");

        routes.MapPost("/bookings/{id:guid}/expenses/{expenseId:guid}", async (
            Guid tripId,
            Guid id,
            Guid expenseId,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] LinkBookingExpenseRequest? request,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var booking = await FindBooking(tripId, id, database);
            var expense = await database.Expenses.Include(item => item.PlannedCost).SingleOrDefaultAsync(item =>
                item.Id == expenseId && item.TripId == tripId);
            if (booking is null || expense is null)
            {
                return Results.NotFound();
            }

            if (expense.BookingId == booking.Id && expense.ItemCoreId == booking.ItemCoreId)
            {
                return Results.Ok(ToExpenseResponse(expense, booking));
            }

            var eligibilityError = ValidateExpenseEligibility(booking);
            if (eligibilityError is not null)
            {
                return eligibilityError;
            }

            if (expense.BookingId is not null && expense.BookingId != booking.Id)
            {
                return Results.Conflict("This expense is already linked to another booking.");
            }

            try
            {
                var error = await PrepareSharedExpenseLink(database, booking, expense, request?.Selection);
                if (error is not null) return Results.Conflict(error);
                await LinkedRecordReviews.ClearPairAsync(database, booking.Id, expense.Id);
                await database.SaveChangesAsync();
                if (transaction is not null) await transaction.CommitAsync();
            }
            catch (Exception exception) when (
                BudgetRelationshipConstraintErrors.IsBookingExpenseViolation(exception))
            {
                return Results.Conflict("This booking already has a linked expense.");
            }
            catch (DbUpdateException exception) when (BudgetRelationshipConstraintErrors.IsBookingPlannedCostViolation(exception))
            {
                return Results.Conflict("The booking's planned cost changed. Refresh before linking.");
            }
            catch (Exception exception) when (BudgetRelationshipConstraintErrors.IsFinancialItemWriteConflict(exception))
            {
                return Results.Conflict("The booking changed while linking the expense. Refresh and try again.");
            }
            return Results.Ok(ToExpenseResponse(booking.Expense!, booking));
        }).WithName("LinkBookingExpense");

        routes.MapDelete("/bookings/{id:guid}/expenses/{expenseId:guid}", async (
            Guid tripId,
            Guid id,
            Guid expenseId,
            bool? detachBooking,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var expense = await database.Expenses.Include(item => item.Booking).SingleOrDefaultAsync(item =>
                item.Id == expenseId && item.TripId == tripId && item.BookingId == id);
            if (expense is null) return Results.NotFound();

            if (detachBooking == true)
            {
                var booking = await FindBooking(tripId, id, database);
                if (booking is null) return Results.NotFound();
                await FinancialUnlink.DetachBookingAsync(database, booking);
            }
            else if (expense.SharesBookingPayment)
            {
                await FinancialUnlink.DetachExpenseAsync(database, expense, keepBookingCostAndPayment: true);
            }
            else
            {
                expense.ItemCore.Revision = Guid.NewGuid();
                await FinancialUnlink.ClearBookingLinkAsync(database, expense);
            }
            return await FinancialUnlink.SaveAsync(database, transaction);
        }).WithName("UnlinkBookingExpense");

        routes.MapDelete("/bookings/{id:guid}/planned-costs/{planId:guid}", async (
            Guid tripId,
            Guid id,
            Guid planId,
            bool? detachBooking,
            TravelAssistantDbContext database) =>
        {
            await using var transaction = database.Database.IsRelational()
                ? await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            var booking = await FindBooking(tripId, id, database);
            if (booking?.ItemCost.PlannedCost is not PlannedCost plan || plan.Id != planId)
            {
                return Results.NotFound();
            }

            if (detachBooking == true)
            {
                await FinancialUnlink.DetachBookingAsync(database, booking);
            }
            else
            {
                var expense = await database.Expenses.SingleOrDefaultAsync(item =>
                    item.TripId == tripId && item.PlannedCostId == plan.Id);
                await FinancialUnlink.DetachPlanAsync(database, plan, expense, keepBookingCost: true);
            }
            return await FinancialUnlink.SaveAsync(database, transaction);
        }).WithName("UnlinkBookingPlannedCost");

        routes.MapPost("/bookings/{id:guid}/dismiss-outside-trip-warning", async (
            Guid tripId,
            Guid id,
            DismissBookingDateWarningRequest request,
            TravelAssistantDbContext database) =>
        {
            var booking = await FindBooking(tripId, id, database);
            if (booking is null) return Results.NotFound();
            var warning = BookingDateWarnings.Get(booking);
            if (warning is null || warning.Key != request.Key)
                return Results.Conflict("The booking or trip dates changed. Refresh before dismissing this warning.");
            booking.DismissedOutsideTripWarningKey = warning.Key;
            await database.SaveChangesAsync();
            return Results.NoContent();
        }).WithName("DismissBookingOutsideTripWarning");

        return app;
    }

    private static IResult ActivityLinkResponse(Booking booking, ItineraryItem activity, bool sharesSchedule) =>
        Results.Ok(new
        {
            activity.Id,
            activity.BookingId,
            activity.BookingRole,
            SharesBookingSchedule = sharesSchedule,
            BookingRevision = booking.ItemCore.Revision,
            Schedule = sharesSchedule ? new
            {
                booking.StartDate,
                booking.StartTime,
                booking.EndDate,
                booking.EndTime,
                booking.Location,
                activity.DurationMinutes,
            } : null,
        });

    private static Task<Booking?> FindBooking(Guid tripId, Guid id, TravelAssistantDbContext database) =>
        database.Bookings
            .Include(booking => booking.Trip)
            .Include(booking => booking.Activities)
            .Include(booking => booking.Expense)
            .Include(booking => booking.ItemCost).ThenInclude(cost => cost.PlannedCost)
            .SingleOrDefaultAsync(booking => booking.Id == id && booking.TripId == tripId);

    private static void ApplyRequest(Booking booking, SaveBookingRequest request, TravelAssistantDbContext database)
    {
        booking.Name = request.Name.Trim();
        booking.Category = request.Category;
        booking.Status = request.Status;
        booking.Provider = NormalizeOptionalText(request.Provider);
        booking.ConfirmationNumber = NormalizeOptionalText(request.ConfirmationNumber);
        booking.PrimarySchedule.Kind = request.Category switch
        {
            BookingCategory.Flight or BookingCategory.RailBusFerry or BookingCategory.LocalTransport => ItemScheduleKind.Journey,
            BookingCategory.Accommodation => ItemScheduleKind.Stay,
            BookingCategory.CarHire => ItemScheduleKind.Rental,
            _ => ItemScheduleKind.Event
        };
        booking.PrimarySchedule.FixedSlot = request.Category is BookingCategory.Flight or BookingCategory.RailBusFerry
            ? ItemScheduleSlot.Outbound
            : ItemScheduleSlot.Primary;
        booking.StartDate = request.StartDate;
        booking.StartTime = request.StartTime;
        booking.EndDate = request.EndDate;
        booking.EndTime = request.EndTime;
        if (request.EndDate is not null || request.EndTime is not null)
        {
            booking.PrimarySchedule.DurationMinutes = null;
        }
        booking.Location = NormalizeOptionalText(request.Location);
        booking.StartLocation = NormalizeOptionalText(request.StartLocation);
        booking.EndLocation = NormalizeOptionalText(request.EndLocation);
        if (request.ReturnStartDate is { } returnDate)
        {
            if (booking.ReturnSchedule is null)
            {
                booking.ReturnSchedule = new ItemSchedule
                {
                    ItemCore = booking.ItemCore,
                    Kind = ItemScheduleKind.Journey,
                    FixedSlot = ItemScheduleSlot.Return,
                };
                database.ItemSchedules.Add(booking.ReturnSchedule);
            }
            booking.ReturnSchedule.StartDate = returnDate;
            booking.ReturnSchedule.StartTime = request.ReturnStartTime;
            booking.ReturnSchedule.StartLocation = NormalizeOptionalText(request.ReturnStartLocation);
            booking.ReturnSchedule.EndDate = request.ReturnEndDate;
            booking.ReturnSchedule.EndTime = request.ReturnEndTime;
            booking.ReturnSchedule.EndLocation = NormalizeOptionalText(request.ReturnEndLocation);
        }
        else if (booking.ReturnSchedule is { } previousReturn)
        {
            booking.ReturnSchedule = null;
            booking.ReturnScheduleId = null;
            database.ItemSchedules.Remove(previousReturn);
        }
        booking.ExternalLink = NormalizeOptionalText(request.ExternalLink);
        booking.Note = NormalizeOptionalText(request.Note);
        booking.TotalCost = request.TotalCost;
        booking.AmountPaid = request.AmountPaid;
        booking.AmountRefunded = request.AmountRefunded;
    }

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult? ValidateExpenseEligibility(Booking booking)
    {
        var payment = booking.GetPaymentAmounts();
        if (booking.TotalCost is null or <= 0
            || (payment.Paid > 0 && payment.Net <= 0))
        {
            return Results.Conflict("Expenses need a positive booking cost and cannot be linked after a full refund.");
        }

        return null;
    }

    private static string NormalizeBudgetName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Cost item" : name.Trim();

    private static async Task<string?> PrepareSharedExpenseLink(
        TravelAssistantDbContext database,
        Booking booking,
        Expense expense,
        BookingExpenseLinkSelection? selection)
    {
        var bookingPayment = booking.GetPaymentAmounts();
        var expensePayment = new PaymentAmounts(expense.PaymentTotals.Paid, expense.PaymentTotals.Refunded);
        if (expensePayment.Refunded > 0 && booking.Status != BookingStatus.Cancelled)
        {
            return "Only a cancelled booking can link to an expense with a refund.";
        }

        if (selection is null || selection.BookingRevision != booking.ItemCore.Revision
            || selection.ExpenseRevision != expense.ItemCore.Revision)
        {
            return "Refresh the booking and expense before confirming which payment to keep.";
        }
        if (await database.ItineraryItems.AnyAsync(item => item.ItemCoreId == expense.ItemCoreId))
        {
            return "This expense belongs to an activity and cannot be moved to another booking yet.";
        }

        var bookedExpense = booking.Expense;
        var hasExpenseConflict = bookedExpense is not null && bookedExpense.Id != expense.Id;
        var expenseChoice = selection.DuplicateExpenses;
        var linkedExpense = expense;
        if (hasExpenseConflict && bookedExpense is not null)
        {
            if (expense.PlannedCost is null || booking.ItemCost.PlannedCost is not null)
            {
                return "This booking already has a linked expense.";
            }
            if (!bookedExpense.SharesBookingPayment)
            {
                return "Unlink the older expense before choosing a different expense.";
            }
            if (expenseChoice is null || expenseChoice.BookingExpenseId != bookedExpense.Id
                || expenseChoice.BookingExpenseRevision != bookedExpense.ItemCore.Revision
                || (expenseChoice.LinkedExpenseId != bookedExpense.Id && expenseChoice.LinkedExpenseId != expense.Id))
            {
                return "Choose which expense to link and what to do with the other.";
            }
            if (expenseChoice.LinkedExpenseId == bookedExpense.Id) linkedExpense = bookedExpense;
        }
        else if (expenseChoice is not null)
        {
            return "The booking's expense changed. Refresh before linking.";
        }

        var payment = selection.PaymentSource switch
        {
            BookingExpensePaymentSource.Booking => bookingPayment,
            BookingExpensePaymentSource.Expense => expensePayment,
            null when bookingPayment == expensePayment => bookingPayment,
            _ => (PaymentAmounts?)null
        };
        if (payment is not PaymentAmounts selected)
        {
            return "Choose which payment to keep before linking this expense.";
        }
        if (selected.Paid <= 0)
        {
            return "An expense needs a recorded payment. Choose the expense payment or keep the records separate.";
        }

        var sourcePlan = expense.PlannedCost;
        var differentTotal = sourcePlan is not null && sourcePlan.Amount != booking.TotalCost;
        var total = selection.TotalSource switch
        {
            BookingExpenseTotalSource.Booking when differentTotal => booking.TotalCost,
            BookingExpenseTotalSource.PlannedCost when differentTotal => sourcePlan!.Amount,
            null when !differentTotal => Math.Max(booking.TotalCost ?? 0, selected.Paid),
            _ => null
        };
        if (total is null)
        {
            return "Choose which total cost to keep before linking this expense.";
        }
        var error = BookingValidation.ValidatePayment(total, selected.Paid, selected.Refunded, booking.Status);
        if (error is not null) return error;

        var bookingPlan = booking.ItemCost.PlannedCost;
        var linkedPlan = sourcePlan ?? bookingPlan;
        var previousCore = expense.ItemCore;
        var retainSourcePlan = false;
        if (sourcePlan is not null && bookingPlan is not null)
        {
            var choice = selection.DuplicatePlans;
            if (choice is null || choice.BookingPlanId != bookingPlan.Id || choice.ExpensePlanId != sourcePlan.Id
                || (choice.LinkedPlanId != bookingPlan.Id && choice.LinkedPlanId != sourcePlan.Id))
            {
                return "Choose which planned cost to link and what to do with the other.";
            }

            linkedPlan = choice.LinkedPlanId == bookingPlan.Id ? bookingPlan : sourcePlan;
            var otherPlan = linkedPlan == bookingPlan ? sourcePlan : bookingPlan;
            if (choice.DeleteOtherPlan)
            {
                await LinkedRecordReviews.ClearRecordAsync(database, booking.TripId, otherPlan.Id);
                database.PlannedCosts.Remove(otherPlan);
            }
            else if (otherPlan == bookingPlan)
            {
                await FinancialUnlink.DetachPlanAsync(database, otherPlan, null, keepBookingCost: true);
            }
            else
            {
                retainSourcePlan = true;
                previousCore.Revision = Guid.NewGuid();
                await LinkedRecordReviews.ClearPairAsync(database, sourcePlan.Id, expense.Id);
            }
        }
        else if (selection.DuplicatePlans is not null)
        {
            return "The planned costs changed. Refresh before linking.";
        }

        var retainSourceExpense = false;
        if (hasExpenseConflict && expenseChoice is not null)
        {
            var otherExpense = linkedExpense == expense ? bookedExpense! : expense;
            if (expenseChoice.DeleteOtherExpense)
            {
                await LinkedRecordReviews.ClearRecordAsync(database, booking.TripId, otherExpense.Id);
                database.Expenses.Remove(otherExpense);
            }
            else if (otherExpense == bookedExpense)
            {
                await FinancialUnlink.DetachExpenseAsync(database, otherExpense, keepBookingCostAndPayment: true);
            }
            else
            {
                retainSourceExpense = true;
                previousCore.Revision = Guid.NewGuid();
                otherExpense.PlannedCost = retainSourcePlan ? sourcePlan : null;
            }
        }

        booking.TotalCost = total;
        booking.AmountPaid = selected.Paid;
        booking.AmountRefunded = selected.Refunded;
        await LinkedRecordReviews.TrackAsync(database, booking, linkedExpense.Id);

        var previousPayment = expense.PaymentTotals;
        var previousCost = sourcePlan?.ItemCost;
        linkedExpense.Booking = booking;
        linkedExpense.ItemCore = booking.ItemCore;
        linkedExpense.PaymentTotals = booking.PaymentTotals;
        linkedExpense.PlannedCost = linkedPlan;
        linkedExpense.HasPendingDeletedBookingNotice = false;
        if (sourcePlan is not null && linkedPlan == sourcePlan)
        {
            sourcePlan.ItemCore = booking.ItemCore;
            sourcePlan.ItemCost = booking.ItemCost;
            await LinkedRecordReviews.ClearPairAsync(database, sourcePlan.Id, expense.Id);
        }
        database.ChangeTracker.DetectChanges();
        if (retainSourcePlan || retainSourceExpense)
        {
            if (!retainSourceExpense) database.ItemPaymentTotals.Remove(previousPayment);
            if (!retainSourcePlan && previousCost is not null) database.ItemCosts.Remove(previousCost);
        }
        else
        {
            database.ItemCores.Remove(previousCore);
        }
        return null;
    }

    private static object ToExpenseResponse(Expense expense, Booking booking) => new
    {
        expense.Id,
        expense.TripId,
        expense.PlannedCostId,
        expense.BookingId,
        BookingName = booking.Name,
        expense.Name,
        expense.Category,
        expense.Amount,
        expense.PaymentTotals.Paid,
        expense.PaymentTotals.Refunded,
        expense.ItemCore.Revision,
        expense.SharesBookingPayment,
        PlannedAmount = expense.PlannedCost?.Amount,
        PlannedCostName = expense.PlannedCost?.Name,
        BookingTotalCost = expense.SharesBookingPayment ? booking.TotalCost : null,
        expense.ExpenseDate,
        expense.CreatedAtUtc,
        Booking = ToResponse(booking),
    };

    // Track which booking details changed so linked activities can show a
    // review notice instead of silently copying the new values.
    private static List<string> GetChangedFields(
        Booking booking,
        SaveBookingRequest request,
        BookingActivityRole role)
    {
        var fields = new List<string>();
        var costChanged = booking.TotalCost != request.TotalCost;
        if (role == BookingActivityRole.Return)
        {
            var returnScheduleChanged = booking.ReturnStartDate != request.ReturnStartDate
                || booking.ReturnStartTime != request.ReturnStartTime
                || booking.ReturnEndDate != request.ReturnEndDate
                || booking.ReturnEndTime != request.ReturnEndTime;
            var returnLocationChanged = booking.ReturnStartLocation != NormalizeOptionalText(request.ReturnStartLocation)
                || booking.ReturnEndLocation != NormalizeOptionalText(request.ReturnEndLocation);
            if (returnScheduleChanged) fields.Add("schedule");
            if (returnLocationChanged) fields.Add("location");
            if (costChanged) fields.Add("cost");
            return fields;
        }

        var scheduleChanged = booking.StartDate != request.StartDate
            || booking.StartTime != request.StartTime
            || booking.EndDate != request.EndDate
            || booking.EndTime != request.EndTime;
        var locationChanged = role == BookingActivityRole.Outbound
            ? booking.StartLocation != NormalizeOptionalText(request.StartLocation)
                || booking.EndLocation != NormalizeOptionalText(request.EndLocation)
            : booking.Location != NormalizeOptionalText(request.Location);

        if (scheduleChanged) fields.Add("schedule");
        if (locationChanged) fields.Add("location");
        if (costChanged) fields.Add("cost");
        return fields;
    }

    private static string MergeChangeFields(string? existing, IEnumerable<string> changedFields) =>
        string.Join(",", (existing ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Concat(changedFields)
            .Distinct(StringComparer.Ordinal)
            .Order());

    // Shape the stored booking and its related records for the frontend.
    private static object ToResponse(Booking booking) => new
    {
        booking.Id,
        booking.TripId,
        booking.Name,
        booking.Category,
        booking.Status,
        booking.Provider,
        booking.ConfirmationNumber,
        booking.StartDate,
        booking.StartTime,
        booking.EndDate,
        booking.EndTime,
        booking.Location,
        booking.StartLocation,
        booking.EndLocation,
        booking.ReturnStartDate,
        booking.ReturnStartTime,
        booking.ReturnStartLocation,
        booking.ReturnEndDate,
        booking.ReturnEndTime,
        booking.ReturnEndLocation,
        booking.ExternalLink,
        booking.Note,
        booking.TotalCost,
        booking.AmountPaid,
        booking.AmountRefunded,
        booking.ItemCore.Revision,
        booking.HasPendingDeletedActivityNotice,
        booking.HasPendingDeletedExpenseNotice,
        FinancialStatus = GetFinancialStatus(booking),
        OutsideTripWarning = BookingDateWarnings.Get(booking),
        booking.DismissedOutsideTripWarningKey,
        NetCost = booking.GetPaymentAmounts().Net,
        ActivityLinks = booking.Activities.Select(activity => new
        {
            activity.Id,
            activity.Name,
            activity.Date,
            activity.StartTime,
            SharesBookingSchedule = SharedEventSchedule.IsShared(booking, activity),
            Role = activity.BookingRole,
            activity.HasPendingBookingUpdateReview,
            activity.HasPendingActivityUpdateReview,
            activity.PendingBookingChangeFields,
            activity.PendingActivityChangeFields
        }),
        ExpenseId = booking.Expense?.Id,
        PlannedCost = booking.ItemCost.PlannedCost is PlannedCost plan
            ? new { plan.Id, plan.Name }
            : null,
        booking.CreatedAtUtc
    };

    private static string? GetFinancialStatus(Booking booking)
    {
        if (booking.TotalCost is null)
        {
            return null;
        }

        if (booking.TotalCost == 0)
        {
            return "Free";
        }

        if (booking.AmountRefunded > 0)
        {
            return "Refunded";
        }

        if (booking.AmountPaid == 0)
        {
            return "Unpaid";
        }

        return booking.AmountPaid == booking.TotalCost ? "Paid" : "PartiallyPaid";
    }
}
