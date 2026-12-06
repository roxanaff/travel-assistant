using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TravelAssistant.Contracts;
using TravelAssistant.Data;
using TravelAssistant.Models;
using TravelAssistant.Services;
using Xunit;

namespace TravelAssistant.Tests;

public sealed class BookingApiTests : IAsyncLifetime
{
    private readonly ApiTestFixture factory = new();

    public async Task InitializeAsync() => await factory.InitializeDatabaseAsync();

    public Task DisposeAsync()
    {
        factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ActivitySchedulesRetainOrderAndDurationWhenTripDatesChange()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "activity-schedule@example.com");
        var trip = await CreateTripAsync(client);
        var undated = await ReadJson(await client.PostAsJsonAsync($"{trip}/itinerary-items",
            new CreateItineraryItemRequest("Museum", null, null, 90, null, null, null, 25,
                "City centre", null, ItineraryPriority.Optional, null)));
        var dateOnly = await ReadJson(await client.PostAsJsonAsync($"{trip}/itinerary-items",
            new CreateItineraryItemRequest("Walk", new DateOnly(2027, 4, 2), null, 30, null, null, null, null,
                null, null, ItineraryPriority.Optional, null)));
        var scheduledId = await CreateActivityAsync(client, trip);
        var updateTrip = new CreateTripRequest("Rome", null, new DateOnly(2027, 4, 8),
            new DateOnly(2027, 4, 11), null, null, null, "EUR", null);
        await ReadJson(await client.PutAsJsonAsync(trip, updateTrip));

        var activities = (await ReadJson(await client.GetAsync($"{trip}/itinerary-items"))).EnumerateArray().ToArray();
        Assert.Equal(scheduledId, activities[0].GetProperty("id").GetGuid());
        Assert.Equal("2027-04-08", activities[0].GetProperty("date").GetString());
        Assert.Equal("10:00:00", activities[0].GetProperty("startTime").GetString());
        var dateOnlyId = dateOnly.GetProperty("id").GetGuid();
        Assert.Equal(dateOnlyId, activities[1].GetProperty("id").GetGuid());
        Assert.Equal(undated.GetProperty("id").GetGuid(), activities[2].GetProperty("id").GetGuid());
        Assert.Equal(90, activities[2].GetProperty("durationMinutes").GetInt32());

        await ReadJson(await client.PutAsJsonAsync(trip, updateTrip with { StartDate = null, EndDate = null }));
        activities = (await ReadJson(await client.GetAsync($"{trip}/itinerary-items"))).EnumerateArray().ToArray();
        var unscheduled = Assert.Single(activities, item => item.GetProperty("id").GetGuid() == scheduledId);
        Assert.Equal(JsonValueKind.Null, unscheduled.GetProperty("date").ValueKind);
        Assert.Equal(JsonValueKind.Null, unscheduled.GetProperty("startTime").ValueKind);
        Assert.Equal(60, unscheduled.GetProperty("durationMinutes").GetInt32());
        Assert.Equal("Rome airport", unscheduled.GetProperty("location").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{trip}/itinerary-items/{scheduledId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{trip}/itinerary-items/{dateOnlyId}")).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var remaining = await database.ItineraryItems.SingleAsync();
        var schedule = await database.ItemSchedules.SingleAsync();
        Assert.Equal(remaining.ScheduleId, schedule.Id);
        Assert.Equal(remaining.ItemCoreId, (await database.ItemCores.SingleAsync()).Id);
    }

    [Fact]
    public async Task ReturnScheduleCanBeAddedRemovedAndAddedAgain()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "return-schedule@example.com");
        var trip = await CreateTripAsync(client);
        var outbound = CreateBookingRequest();
        var created = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", outbound));
        var path = $"{trip}/bookings/{created.GetProperty("id").GetGuid()}";
        var roundTrip = outbound with
        {
            ReturnStartDate = new DateOnly(2027, 4, 5),
            ReturnStartTime = new TimeOnly(15, 30),
            ReturnEndTime = new TimeOnly(17, 0),
        };

        foreach (var request in new[] { roundTrip, outbound, roundTrip })
        {
            var saved = await ReadJson(await client.PutAsJsonAsync(path, request));
            Assert.Equal(request.ReturnStartDate, saved.GetProperty("returnStartDate").Deserialize<DateOnly?>());
            Assert.Equal(request.ReturnEndTime, saved.GetProperty("returnEndTime").Deserialize<TimeOnly?>());
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("returnEndDate").ValueKind);
            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
            Assert.Equal(request.ReturnStartDate is null ? 0 : 1,
                await database.ItemSchedules.CountAsync(schedule => schedule.FixedSlot == ItemScheduleSlot.Return));
        }
    }

    [Theory]
    [InlineData("unlink")]
    [InlineData("detach booking")]
    [InlineData("booking")]
    [InlineData("activity")]
    [InlineData("reconcile")]
    public async Task MatchingConcertLinkSharesScheduleEditsAndRetainsTheRemainingSchedule(string remove)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "shared-concert@example.com");
        var trip = await CreateTripAsync(client);
        var bookingRequest = CreateBookingRequest(name: "Concert booking", totalCost: 150) with
        {
            Category = BookingCategory.ConcertEvent,
            StartTime = new TimeOnly(19, 0),
            EndTime = new TimeOnly(20, 0),
            Location = "Concert hall",
            StartLocation = null,
            EndLocation = null
        };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", bookingRequest));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var activityRequest = new CreateItineraryItemRequest("Concert activity", bookingRequest.StartDate,
            bookingRequest.StartTime, 60, null, null, ItineraryCategory.Event, 150, "Concert hall",
            null, ItineraryPriority.MustDo, null);
        var activity = await ReadJson(await client.PostAsJsonAsync($"{trip}/itinerary-items", activityRequest));
        var activityId = activity.GetProperty("id").GetGuid();
        var activityPath = $"{trip}/itinerary-items/{activityId}";
        var linkPath = $"{bookingPath}/activities/{activityId}";
        var link = new LinkBookingActivityRequest(BookingActivityRole.General, ShareSchedule: true, ReviewSchedule: true);
        if (remove == "reconcile")
        {
            await ReadJson(await client.PutAsJsonAsync(activityPath, activityRequest with
            {
                Date = null, StartTime = null, Location = "Alternate venue",
            }));
            var preview = (await ReadJson(await client.PostAsJsonAsync(linkPath, link))).GetProperty("scheduleReview");
            var selection = new EventScheduleSelection(
                preview.GetProperty("bookingRevision").GetGuid(),
                preview.GetProperty("activityRevision").GetGuid(),
                new() { ["Date"] = false, ["Start time"] = false, ["Venue"] = true });
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, link with
            {
                ScheduleSelection = selection with { BookingRevision = Guid.NewGuid() },
            })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, link with
            {
                ScheduleSelection = selection with { ActivityRevision = Guid.NewGuid() },
            })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(linkPath, link with
            {
                ScheduleSelection = selection with
                {
                    UseActivityValue = new() { ["Date"] = true, ["Start time"] = false, ["Venue"] = true },
                },
            })).StatusCode);
            link = link with { ScheduleSelection = selection };
        }

        var linked = await ReadJson(await client.PostAsJsonAsync(linkPath, link));
        Assert.True(linked.GetProperty("sharesBookingSchedule").GetBoolean());
        var initialRevision = linked.GetProperty("bookingRevision").GetGuid();
        if (remove == "reconcile")
        {
            var retry = await ReadJson(await client.PostAsJsonAsync(linkPath, link));
            Assert.Equal(initialRevision, retry.GetProperty("bookingRevision").GetGuid());
            Assert.Equal(linked.GetProperty("schedule").GetRawText(), retry.GetProperty("schedule").GetRawText());
            Assert.Equal("Alternate venue", retry.GetProperty("schedule").GetProperty("location").GetString());
            return;
        }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(activityPath, activityRequest)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(bookingPath, bookingRequest)).StatusCode);
        var editedActivity = await ReadJson(await client.PutAsJsonAsync(activityPath, activityRequest with
        {
            DurationMinutes = 90,
            Location = "New venue",
            ExpectedRevision = initialRevision
        }));
        booking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal("20:30:00", booking.GetProperty("endTime").GetString());
        Assert.Equal("New venue", booking.GetProperty("location").GetString());
        Assert.Equal("Concert booking", booking.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(bookingPath, bookingRequest with
        {
            ExpectedRevision = initialRevision
        })).StatusCode);

        var outside = new DateOnly(2027, 4, 6);
        await ReadJson(await client.PutAsJsonAsync(bookingPath, bookingRequest with
        {
            StartDate = outside,
            EndTime = new TimeOnly(20, 30),
            Location = "Final venue",
            ExpectedRevision = editedActivity.GetProperty("revision").GetGuid()
        }));
        var activities = (await ReadJson(await client.GetAsync($"{trip}/itinerary-items"))).EnumerateArray();
        activity = Assert.Single(activities);
        Assert.Equal("2027-04-06", activity.GetProperty("date").GetString());
        Assert.Equal("Final venue", activity.GetProperty("location").GetString());
        Assert.Equal(90, activity.GetProperty("durationMinutes").GetInt32());
        Assert.Empty(await GetReviews(client, trip));

        if (remove == "detach booking")
        {
            var updatedBooking = await ReadJson(await client.GetAsync(bookingPath));
            await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/planned-costs",
                new CreateBookingPlannedCostRequest("Concert budget", null, updatedBooking.GetProperty("revision").GetGuid())));
        }
        var removePath = remove switch
        {
            "activity" => activityPath,
            "booking" => bookingPath,
            "detach booking" => $"{linkPath}?detachBooking=true",
            _ => linkPath
        };
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(removePath)).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(remove is "unlink" or "detach booking" ? 2 : 1, await database.ItemSchedules.CountAsync());
        if (remove != "activity")
        {
            var retained = await database.ItineraryItems.SingleAsync();
            Assert.Null(retained.BookingId);
            Assert.Equal(outside, retained.Date);
            Assert.Equal(90, retained.DurationMinutes);
            Assert.Equal("Final venue", retained.Location);
            if (remove == "detach booking")
            {
                var plan = await database.PlannedCosts.SingleAsync();
                Assert.Equal(retained.ItemCoreId, plan.ItemCoreId);
            }
        }
    }

    [Fact]
    public async Task UserCanCreateRoundTripBookingOutsideTripDates()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);

        var response = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings",
            CreateBookingRequest(
                startDate: new DateOnly(2027, 3, 31),
                returnStartDate: new DateOnly(2027, 4, 6),
                totalCost: 200,
                amountPaid: 50));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("PartiallyPaid", body.RootElement.GetProperty("financialStatus").GetString());
        Assert.Equal("2027-04-06", body.RootElement.GetProperty("returnStartDate").GetString());
    }

    [Theory]
    [InlineData(0, null, "Unpaid")]
    [InlineData(80, null, "PartiallyPaid")]
    [InlineData(150, 0, "Paid")]
    [InlineData(80, 50, "Refunded")]
    [InlineData(80, 80, "Refunded")]
    public async Task CancelledBookingPreservesPaymentStateUnlessMoneyWasRefunded(
        int paid,
        int? refunded,
        string expectedStatus)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 150, amountPaid: paid) with
        {
            Status = BookingStatus.Cancelled,
            AmountRefunded = refunded,
        };

        var response = await client.PostAsJsonAsync($"{tripLocation}/bookings", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedStatus, body.RootElement.GetProperty("financialStatus").GetString());
        Assert.Equal(paid, body.RootElement.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(paid - (refunded ?? 0), body.RootElement.GetProperty("netCost").GetDecimal());
    }

    [Fact]
    public async Task SavedOutsideTripWarningsPersistDismissalAndReturnAfterDateChanges()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "saved-date-warning@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(startDate: new DateOnly(2027, 4, 1), returnStartDate: new DateOnly(2027, 4, 6));
        var created = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var id = created.GetProperty("id").GetGuid();
        var warning = created.GetProperty("outsideTripWarning");
        Assert.Equal(2, warning.GetProperty("dates").GetArrayLength());
        var key = warning.GetProperty("key").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(
            $"{trip}/bookings/{id}/dismiss-outside-trip-warning", new { Key = key })).StatusCode);
        var saved = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(key, saved.GetProperty("dismissedOutsideTripWarningKey").GetString());
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", request with { Name = "Renamed flight" });
        saved = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(key, saved.GetProperty("dismissedOutsideTripWarningKey").GetString());

        await client.PutAsJsonAsync($"{trip}/bookings/{id}", request with { ReturnStartDate = new DateOnly(2027, 4, 7) });
        saved = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("dismissedOutsideTripWarningKey").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(
            $"{trip}/bookings/{id}/dismiss-outside-trip-warning", new { Key = key })).StatusCode);

        using var other = CreateClient();
        await RegisterAsync(other, "Other", "other-date-warning@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(
            $"{trip}/bookings/{id}/dismiss-outside-trip-warning", new { Key = key })).StatusCode);

        key = saved.GetProperty("outsideTripWarning").GetProperty("key").GetString();
        await client.PostAsJsonAsync($"{trip}/bookings/{id}/dismiss-outside-trip-warning", new { Key = key });
        await client.PutAsJsonAsync(trip, new CreateTripRequest(
            "Rome weekend", "Rome", new DateOnly(2027, 4, 3), new DateOnly(2027, 4, 5),
            null, null, 500, "EUR", null));
        saved = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("dismissedOutsideTripWarningKey").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddBookingPlanUsesTheBookingTotalAndSharesAnExistingExpense(bool hasExpense)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "create-booking-plan@example.com");
        var trip = await CreateTripAsync(client);
        var id = await CreateBookingAsync(client, trip, "Flight");
        var bookingPath = $"{trip}/bookings/{id}";
        var planPath = $"{bookingPath}/planned-costs";
        var initialBooking = await ReadJson(await client.GetAsync(bookingPath));
        var request = new CreateBookingPlannedCostRequest(
            "Flight budget", PlannedCostCategory.TravelToFrom, initialBooking.GetProperty("revision").GetGuid());

        if (hasExpense)
        {
            var expenseResponse = await client.PostAsJsonAsync(
                $"{bookingPath}/expenses", new CreateBookingExpenseRequest("Flight payment", null, 150, null));
            Assert.Equal(HttpStatusCode.Created, expenseResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(planPath, request)).StatusCode);
            request = request with
            {
                ExpectedRevision = (await ReadJson(await client.GetAsync(bookingPath))).GetProperty("revision").GetGuid()
            };
        }

        var response = await client.PostAsJsonAsync(planPath, request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var booking = await ReadJson(response);
        var planId = booking.GetProperty("plannedCost").GetProperty("id").GetGuid();
        var revision = booking.GetProperty("revision").GetGuid();
        Assert.NotEqual(request.ExpectedRevision, revision);
        Assert.Equal(150, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(
            planPath, request with { ExpectedRevision = revision })).StatusCode);

        var plan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
        Assert.Equal(planId, plan.GetProperty("id").GetGuid());
        Assert.Equal("Flight budget", plan.GetProperty("name").GetString());
        Assert.Equal("TravelToFrom", plan.GetProperty("category").GetString());
        Assert.Equal(200, plan.GetProperty("amount").GetDecimal());
        Assert.Equal(id, plan.GetProperty("bookingId").GetGuid());
        if (hasExpense)
        {
            var expense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
            Assert.Equal(planId, expense.GetProperty("plannedCostId").GetGuid());
            Assert.Equal(150, expense.GetProperty("amount").GetDecimal());
        }
        else
        {
            Assert.Empty((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(1, await database.ItemCores.CountAsync());
        Assert.Equal(1, await database.ItemCosts.CountAsync());
    }

    [Theory]
    [InlineData(200, BookingExpenseTotalSource.Booking, 200)]
    [InlineData(200, BookingExpenseTotalSource.PlannedCost, 175)]
    [InlineData(null, null, 175)]
    public async Task LinkStandalonePlanKeepsItsIdentityAndSharesTheChosenTotal(
        int? originalTotal, BookingExpenseTotalSource? source, int expectedTotal)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "link-booking-plan@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: originalTotal, amountPaid: originalTotal is null ? 0 : 150)));
        var bookingId = booking.GetProperty("id").GetGuid();
        var bookingPath = $"{trip}/bookings/{bookingId}";
        if (originalTotal is not null)
        {
            await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
                new CreateBookingExpenseRequest("Flight deposit", null, 150, null)));
            booking = await ReadJson(await client.GetAsync(bookingPath));
        }
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Flight plan", PlannedCostCategory.TravelToFrom, 175)));
        var planId = plan.GetProperty("id").GetGuid();
        var linkPath = $"{bookingPath}/planned-costs/{planId}";
        var request = new LinkBookingPlannedCostRequest(
            booking.GetProperty("revision").GetGuid(), plan.GetProperty("revision").GetGuid(), source);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
            request with { PlannedCostRevision = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
            request with { BookingRevision = Guid.NewGuid() })).StatusCode);
        if (originalTotal is not null)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(linkPath,
                request with { TotalSource = null })).StatusCode);
        }

        var updated = await ReadJson(await client.PostAsJsonAsync(linkPath, request));
        Assert.Equal(expectedTotal, updated.GetProperty("totalCost").GetDecimal());
        Assert.Equal(planId, updated.GetProperty("plannedCost").GetProperty("id").GetGuid());
        var retried = await ReadJson(await client.PostAsJsonAsync(linkPath, request));
        Assert.Equal(updated.GetProperty("revision").GetGuid(), retried.GetProperty("revision").GetGuid());
        Assert.Equal(expectedTotal, retried.GetProperty("totalCost").GetDecimal());
        var saved = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
        Assert.Equal(bookingId, saved.GetProperty("bookingId").GetGuid());
        Assert.Equal("Flight plan", saved.GetProperty("name").GetString());
        Assert.Equal(expectedTotal, saved.GetProperty("amount").GetDecimal());
        if (originalTotal is not null)
        {
            var expense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
            Assert.Equal(planId, expense.GetProperty("plannedCostId").GetGuid());
            Assert.Equal(150, expense.GetProperty("amount").GetDecimal());
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(1, await database.ItemCores.CountAsync());
        Assert.Equal(1, await database.ItemCosts.CountAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LinkingExpenseResolvesDuplicatePlans(bool linkExpensePlan, bool deleteOther)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "merge-plans@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 200, amountPaid: 150)));
        var bookingId = booking.GetProperty("id").GetGuid();
        var bookingPath = $"{trip}/bookings/{bookingId}";
        booking = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/planned-costs",
            new CreateBookingPlannedCostRequest("Booked plan", null, booking.GetProperty("revision").GetGuid())));
        var bookingPlanId = booking.GetProperty("plannedCost").GetProperty("id").GetGuid();
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Expense plan", PlannedCostCategory.TravelToFrom, 175)));
        var expensePlanId = plan.GetProperty("id").GetGuid();
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Deposit", null, 150, null, expensePlanId)));
        var expenseId = expense.GetProperty("id").GetGuid();
        var linkPath = $"{bookingPath}/expenses/{expenseId}";
        var totalSource = linkExpensePlan && !deleteOther
            ? BookingExpenseTotalSource.PlannedCost
            : BookingExpenseTotalSource.Booking;
        var choice = SharedExpenseSelection(booking, expense, null, totalSource);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, choice)).StatusCode);
        var selectedPlanId = linkExpensePlan ? expensePlanId : bookingPlanId;
        var otherPlanId = linkExpensePlan ? bookingPlanId : expensePlanId;
        var selection = choice.Selection! with
        {
            DuplicatePlans = new DuplicatePlanSelection(bookingPlanId, expensePlanId, selectedPlanId, deleteOther)
        };
        var invalid = selection with { DuplicatePlans = selection.DuplicatePlans! with { LinkedPlanId = Guid.NewGuid() } };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
            new LinkBookingExpenseRequest(invalid))).StatusCode);

        var request = new LinkBookingExpenseRequest(selection);
        var linked = await ReadJson(await client.PostAsJsonAsync(linkPath, request));
        Assert.Equal(selectedPlanId, linked.GetProperty("plannedCostId").GetGuid());
        Assert.Equal(selectedPlanId, linked.GetProperty("booking").GetProperty("plannedCost").GetProperty("id").GetGuid());
        Assert.Equal(150, linked.GetProperty("amount").GetDecimal());
        Assert.Equal(selectedPlanId, (await ReadJson(await client.PostAsJsonAsync(linkPath, request)))
            .GetProperty("plannedCostId").GetGuid());

        var plans = (await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray().ToArray();
        Assert.Equal(deleteOther ? 1 : 2, plans.Length);
        var kept = Assert.Single(plans, item => item.GetProperty("id").GetGuid() == selectedPlanId);
        Assert.Equal(bookingId, kept.GetProperty("bookingId").GetGuid());
        Assert.Equal(totalSource == BookingExpenseTotalSource.PlannedCost ? 175 : 200, kept.GetProperty("amount").GetDecimal());
        if (!deleteOther)
        {
            var separate = Assert.Single(plans, item => item.GetProperty("id").GetGuid() == otherPlanId);
            Assert.Equal(JsonValueKind.Null, separate.GetProperty("bookingId").ValueKind);
            Assert.Equal(JsonValueKind.Null, separate.GetProperty("expenseId").ValueKind);
            Assert.Equal(linkExpensePlan ? 200 : 175, separate.GetProperty("amount").GetDecimal());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task AddBookingPlanRequiresAPositiveTotal(int? total)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "no-booking-plan@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: total)));
        var id = booking.GetProperty("id").GetGuid();
        var response = await client.PostAsJsonAsync($"{trip}/bookings/{id}/planned-costs",
            new CreateBookingPlannedCostRequest("Plan", null, booking.GetProperty("revision").GetGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LinkingPairResolvesOccupiedExpenseSlot(bool useIncoming, bool deleteOther)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "choose-expense@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 200, amountPaid: 100)));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var booked = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
            new CreateBookingExpenseRequest("Deposit", null, 100, null)));
        booking = booked.GetProperty("booking");
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Hotel budget", null, 200)));
        var planId = plan.GetProperty("id").GetGuid();
        var incoming = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Hotel payment", null, 150, null, planId)));
        var bookedId = booked.GetProperty("id").GetGuid();
        var incomingId = incoming.GetProperty("id").GetGuid();
        var linkedId = useIncoming ? incomingId : bookedId;
        var choice = SharedExpenseSelection(booking, incoming, BookingExpensePaymentSource.Expense);
        var linkPath = $"{bookingPath}/expenses/{incomingId}";
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, choice)).StatusCode);
        choice = choice with
        {
            Selection = choice.Selection! with
            {
                DuplicateExpenses = new DuplicateExpenseSelection(
                    bookedId, booked.GetProperty("revision").GetGuid(), linkedId, deleteOther)
            }
        };
        var linked = await ReadJson(await client.PostAsJsonAsync(linkPath, choice));
        Assert.Equal(linkedId, linked.GetProperty("id").GetGuid());
        Assert.Equal(planId, linked.GetProperty("plannedCostId").GetGuid());
        Assert.Equal(150, linked.GetProperty("amount").GetDecimal());
        var expenses = (await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray().ToArray();
        Assert.Equal(deleteOther ? 1 : 2, expenses.Length);
        if (!deleteOther)
        {
            var separate = Assert.Single(expenses, item => item.GetProperty("id").GetGuid() != linkedId);
            Assert.Equal(JsonValueKind.Null, separate.GetProperty("bookingId").ValueKind);
            Assert.Equal(JsonValueKind.Null, separate.GetProperty("plannedCostId").ValueKind);
            Assert.Equal(useIncoming ? 100 : 150, separate.GetProperty("amount").GetDecimal());
        }
    }

    [Fact]
    public async Task LinkingStandalonePlanRequiresAnEmptyPlanSlot()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "choose-standalone-plan@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 200, amountPaid: 100)));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        booking = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/planned-costs",
            new CreateBookingPlannedCostRequest("Current plan", null, booking.GetProperty("revision").GetGuid())));
        var oldPlanId = booking.GetProperty("plannedCost").GetProperty("id").GetGuid();
        var expense = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
            new CreateBookingExpenseRequest("Deposit", null, 100, null)));
        booking = expense.GetProperty("booking");
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Replacement plan", null, 175)));
        var planId = plan.GetProperty("id").GetGuid();
        var request = new LinkBookingPlannedCostRequest(
            booking.GetProperty("revision").GetGuid(), plan.GetProperty("revision").GetGuid(),
            BookingExpenseTotalSource.PlannedCost);

        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{bookingPath}/planned-costs/{planId}", request)).StatusCode);
        var unchanged = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(oldPlanId, unchanged.GetProperty("plannedCost").GetProperty("id").GetGuid());
        Assert.Equal(200, unchanged.GetProperty("totalCost").GetDecimal());
        var deposit = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
        Assert.Equal(100, deposit.GetProperty("amount").GetDecimal());
        Assert.Equal(oldPlanId, deposit.GetProperty("plannedCostId").GetGuid());
        var separate = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == planId);
        Assert.Equal(175, separate.GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, separate.GetProperty("bookingId").ValueKind);
    }

    [Theory]
    [InlineData("plan", true, true)]
    [InlineData("expense", true, true)]
    [InlineData("plan", true, false)]
    [InlineData("expense", false, true)]
    public async Task UnlinkingTheNamedBookingRetainsItsValuesAndTheRemainingFinancialLinks(
        string from, bool hasPlan, bool hasExpense)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "detach-booking@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 200, amountPaid: 150)));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        Guid? planId = null;
        Guid? expenseId = null;
        if (hasPlan)
        {
            booking = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/planned-costs",
                new CreateBookingPlannedCostRequest("Plan", null, booking.GetProperty("revision").GetGuid())));
            planId = booking.GetProperty("plannedCost").GetProperty("id").GetGuid();
        }
        if (hasExpense)
        {
            var expense = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
                new CreateBookingExpenseRequest("Payment", null, 150, null)));
            expenseId = expense.GetProperty("id").GetGuid();
        }
        var pairPath = from == "plan"
            ? $"planned-costs/{planId}"
            : $"expenses/{expenseId}";
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{bookingPath}/{pairPath}?detachBooking=true")).StatusCode);
        booking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(200, booking.GetProperty("totalCost").GetDecimal());
        Assert.Equal(150, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(JsonValueKind.Null, booking.GetProperty("plannedCost").ValueKind);
        Assert.Equal(JsonValueKind.Null, booking.GetProperty("expenseId").ValueKind);
        Assert.Equal("2027-04-02", booking.GetProperty("startDate").GetString());
        if (hasPlan)
        {
            var plan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
            Assert.Equal(200, plan.GetProperty("amount").GetDecimal());
            Assert.Null(plan.GetProperty("bookingId").GetString());
            Assert.Equal(expenseId?.ToString(), plan.GetProperty("expenseId").GetString());
        }
        if (hasExpense)
        {
            var expense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
            Assert.Equal(150, expense.GetProperty("amount").GetDecimal());
            Assert.Null(expense.GetProperty("bookingId").GetString());
            Assert.Equal(planId?.ToString(), expense.GetProperty("plannedCostId").GetString());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{bookingPath}/{pairPath}?detachBooking=true")).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var savedBooking = await database.Bookings.SingleAsync();
        var schedule = await database.ItemSchedules.SingleAsync();
        Assert.Equal(savedBooking.PrimaryScheduleId, schedule.Id);
        Assert.Equal(savedBooking.ItemCoreId, schedule.ItemCoreId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuickPaymentAndUndoUpdateSharedSpendingWithoutReviews(bool hasExpense)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "quick-payment@example.com");
        var trip = await CreateTripAsync(client);
        var id = await CreateBookingAsync(client, trip, "Flight");
        if (hasExpense)
        {
            await client.PostAsJsonAsync($"{trip}/bookings/{id}/expenses", new CreateBookingExpenseRequest("Deposit", null, 150, null));
        }
        var booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        var paid = await ReadJson(await SetPayment(client, trip, booking, 200));
        Assert.Equal("Paid", paid.GetProperty("financialStatus").GetString());
        Assert.Equal(200, paid.GetProperty("amountPaid").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));
        if (hasExpense)
        {
            var expense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
            Assert.Equal(200, expense.GetProperty("amount").GetDecimal());
        }

        // A payment-only Undo must preserve edits to unrelated booking fields.
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", CreateBookingRequest(name: "Renamed flight", totalCost: 200, amountPaid: 200));
        var undone = await ReadJson(await SetPayment(client, trip, paid, 150));
        Assert.Equal(150, undone.GetProperty("amountPaid").GetDecimal());
        Assert.Equal("Renamed flight", undone.GetProperty("name").GetString());
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(hasExpense ? 1 : 0, await database.Expenses.CountAsync());
        if (hasExpense) Assert.Equal(150, (await database.Expenses.SingleAsync()).Amount);
    }

    [Fact]
    public async Task QuickPaymentRejectsStaleUndoIneligibleBookingsAndAnotherAccount()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "guarded-payment@example.com");
        var trip = await CreateTripAsync(client);
        var id = await CreateBookingAsync(client, trip, "Flight");
        var booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        var paid = await ReadJson(await SetPayment(client, trip, booking, 200));
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", CreateBookingRequest(totalCost: 220, amountPaid: 200));
        Assert.Equal(HttpStatusCode.Conflict, (await SetPayment(client, trip, paid, 150)).StatusCode);
        var current = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await SetPayment(client, trip, current, 221)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetPayment(client, trip, current, -1)).StatusCode);
        using var other = CreateClient();
        await RegisterAsync(other, "Other", "other-payment@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await SetPayment(other, trip, current, 220)).StatusCode);

        foreach (var request in new[]
        {
            CreateBookingRequest(totalCost: 220, amountPaid: 200) with { Status = BookingStatus.Cancelled },
            CreateBookingRequest(totalCost: 0),
            CreateBookingRequest(),
        })
        {
            current = await ReadJson(await client.PutAsJsonAsync($"{trip}/bookings/{id}", request));
            Assert.Equal(HttpStatusCode.Conflict, (await SetPayment(client, trip, current, 0)).StatusCode);
        }
    }

    private static Task<HttpResponseMessage> SetPayment(HttpClient client, Uri trip, JsonElement booking, decimal amount) =>
        client.PostAsJsonAsync($"{trip}/bookings/{booking.GetProperty("id").GetGuid()}/payment", new
        {
            AmountPaid = amount,
            ExpectedAmountPaid = booking.GetProperty("amountPaid").GetDecimal(),
            ExpectedTotalCost = booking.GetProperty("totalCost").ValueKind == JsonValueKind.Null
                ? (decimal?)null : booking.GetProperty("totalCost").GetDecimal(),
            ExpectedStatus = booking.GetProperty("status").GetString(),
            ExpectedAmountRefunded = booking.GetProperty("amountRefunded").ValueKind == JsonValueKind.Null
                ? (decimal?)null : booking.GetProperty("amountRefunded").GetDecimal(),
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpaidBookingRequiresConfirmationForNewExpensePayment(bool recordPayment)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "expense-payment@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", CreateBookingRequest(totalCost: 50)));
        var id = booking.GetProperty("id").GetGuid();
        var update = recordPayment ? new BookingExpensePaymentUpdate(0, 50, null, BookingStatus.Confirmed, 100) : null;
        var response = await client.PostAsJsonAsync($"{trip}/bookings/{id}/expenses",
            new CreateBookingExpenseRequest("Payment", null, 100, null, update));
        Assert.Equal(recordPayment ? HttpStatusCode.Created : HttpStatusCode.Conflict, response.StatusCode);
        booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(recordPayment ? 100 : 0, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(recordPayment ? 100 : 50, booking.GetProperty("totalCost").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(recordPayment ? 1 : 0, await database.Expenses.CountAsync());
        Assert.Single(await database.ItemPaymentTotals.ToListAsync());
        Assert.Empty(await database.PlannedCosts.ToListAsync());
    }

    [Fact]
    public async Task LinkStandaloneExpenseRequiresCurrentVersionsAndExplicitChoice()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "shared-existing-expense@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 60, amountPaid: 50)));
        var bookingId = booking.GetProperty("id").GetGuid();
        var createExpense = new CreateExpenseRequest("Deposit", null, 70, new DateOnly(2027, 4, 2), null);
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", createExpense));
        var expenseId = expense.GetProperty("id").GetGuid();
        var linkPath = $"{trip}/bookings/{bookingId}/expenses/{expenseId}";
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync(linkPath, SharedExpenseSelection(booking, expense, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(linkPath, null)).StatusCode);

        var selection = SharedExpenseSelection(booking, expense, BookingExpensePaymentSource.Expense);
        expense = await ReadJson(await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}", createExpense with { Amount = 75 }));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, selection)).StatusCode);
        var linked = await ReadJson(await client.PostAsJsonAsync(linkPath,
            SharedExpenseSelection(booking, expense, BookingExpensePaymentSource.Expense)));
        Assert.True(linked.GetProperty("sharesBookingPayment").GetBoolean());
        Assert.Equal(expenseId, linked.GetProperty("id").GetGuid());
        Assert.Equal("2027-04-02", linked.GetProperty("expenseDate").GetString());
        Assert.Equal(75, linked.GetProperty("paid").GetDecimal());
        Assert.Equal(75, linked.GetProperty("booking").GetProperty("totalCost").GetDecimal());

        var retry = await ReadJson(await client.PostAsJsonAsync(linkPath, selection));
        Assert.Equal(expenseId, retry.GetProperty("id").GetGuid());
        Assert.Equal(75, retry.GetProperty("paid").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Single(await database.ItemCores.ToListAsync());
        Assert.Single(await database.ItemPaymentTotals.ToListAsync());
    }

    [Theory]
    [InlineData(80, 30, BookingExpensePaymentSource.Booking, 50, 0)]
    [InlineData(80, 80, BookingExpensePaymentSource.Expense, 80, 80)]
    [InlineData(50, 0, null, 50, 0)]
    public async Task LinkStandaloneExpensePreservesTheSelectedGrossPaymentAndRefund(
        int paid, int refunded, BookingExpensePaymentSource? source, int expectedPaid, int expectedRefund)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "choose-existing-payment@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 100, amountPaid: 50);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Deposit", null, null, null, null, Paid: paid, Refunded: refunded)));
        var linkPath = $"{bookingPath}/expenses/{expense.GetProperty("id").GetGuid()}";

        if (refunded > 0)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
                SharedExpenseSelection(booking, expense, source))).StatusCode);
            booking = await ReadJson(await client.PutAsJsonAsync(bookingPath, request with { Status = BookingStatus.Cancelled }));
        }

        var linked = await ReadJson(await client.PostAsJsonAsync(linkPath, SharedExpenseSelection(booking, expense, source)));
        Assert.Equal(expectedPaid, linked.GetProperty("paid").GetDecimal());
        Assert.Equal(expectedRefund, linked.GetProperty("refunded").GetDecimal());
        Assert.Equal(expectedPaid - expectedRefund, linked.GetProperty("amount").GetDecimal());
        Assert.Equal(expectedPaid, linked.GetProperty("booking").GetProperty("amountPaid").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetUnlinkKeepsBothEntriesAndAllowsAnotherExpense(bool detachPlan)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "budget-unlink@example.com");
        var trip = await CreateTripAsync(client);
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Hotel budget", null, 150)));
        var planId = plan.GetProperty("id").GetGuid();
        var request = new CreateExpenseRequest("Deposit", null, 80, null, planId);
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", request));
        var expenseId = expense.GetProperty("id").GetGuid();
        Assert.Equal("Hotel budget", expense.GetProperty("plannedCostName").GetString());
        var linkedPlan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
        Assert.Equal("Deposit", linkedPlan.GetProperty("expenseName").GetString());
        var path = $"{trip}/planned-costs/{planId}/expenses/{expenseId}/link?detachPlan={detachPlan}";

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(path)).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        var savedPlan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
        var savedExpense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
        Assert.Equal(planId, savedPlan.GetProperty("id").GetGuid());
        Assert.Equal(150, savedPlan.GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, savedPlan.GetProperty("expenseId").ValueKind);
        Assert.Equal(expenseId, savedExpense.GetProperty("id").GetGuid());
        Assert.Equal(80, savedExpense.GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, savedExpense.GetProperty("plannedCostId").ValueKind);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"{trip}/expenses", request)).StatusCode);
    }

    [Theory]
    [InlineData(BookingExpenseTotalSource.Booking, 150, false)]
    [InlineData(BookingExpenseTotalSource.PlannedCost, 110, true)]
    public async Task UnlinkDetachesOnlyTheSelectedFinancialEntry(
        BookingExpenseTotalSource source, int expectedTotal, bool unlinkFromPlan)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "shared-booked-plan@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 150, amountPaid: 40)));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Hotel plan", null, 60)));
        var planId = plan.GetProperty("id").GetGuid();
        var planPath = $"{trip}/planned-costs/{planId}";
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Deposit", null, 80, null, planId)));
        var linkPath = $"{bookingPath}/expenses/{expense.GetProperty("id").GetGuid()}";
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
            SharedExpenseSelection(booking, expense, BookingExpensePaymentSource.Expense))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath,
            SharedExpenseSelection(booking, expense, BookingExpensePaymentSource.Expense, BookingExpenseTotalSource.PlannedCost))).StatusCode);
        var untouchedBooking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(150, untouchedBooking.GetProperty("totalCost").GetDecimal());
        Assert.Equal(40, untouchedBooking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(JsonValueKind.Null, untouchedBooking.GetProperty("expenseId").ValueKind);
        var selection = SharedExpenseSelection(booking, expense, BookingExpensePaymentSource.Expense, source);

        var editedPlan = await ReadJson(await client.PutAsJsonAsync(planPath, new CreatePlannedCostRequest("Hotel plan", null, 110)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(linkPath, selection)).StatusCode);
        var revision = editedPlan.GetProperty("revision").GetGuid();
        expense = await ReadJson(await client.PostAsJsonAsync(linkPath, selection with
        {
            Selection = selection.Selection! with { ExpenseRevision = revision }
        }));
        Assert.Equal(planId, expense.GetProperty("plannedCostId").GetGuid());
        Assert.Equal(expectedTotal, expense.GetProperty("plannedAmount").GetDecimal());
        Assert.Equal(expectedTotal, expense.GetProperty("booking").GetProperty("totalCost").GetDecimal());
        Assert.Equal(planId, expense.GetProperty("booking").GetProperty("plannedCost").GetProperty("id").GetGuid());
        Assert.Equal(80, expense.GetProperty("amount").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));

        var planEdit = new CreatePlannedCostRequest("Hotel plan", null, 200, expense.GetProperty("revision").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(planPath, planEdit with { Amount = 60 })).StatusCode);
        await ReadJson(await client.PutAsJsonAsync(planPath, planEdit));
        booking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(200, booking.GetProperty("totalCost").GetDecimal());
        Assert.Equal(80, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));

        var unlinkPath = unlinkFromPlan ? $"{bookingPath}/planned-costs/{planId}" : linkPath;
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(unlinkPath)).StatusCode);
        var listedPlan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
        Assert.Equal(200, listedPlan.GetProperty("amount").GetDecimal());
        var listedExpense = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, listedExpense.GetProperty("plannedCostId").ValueKind);
        Assert.Equal(80, listedExpense.GetProperty("amount").GetDecimal());
        var bookingId = booking.GetProperty("id").GetGuid();
        booking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(200, booking.GetProperty("totalCost").GetDecimal());
        Assert.Equal(80, booking.GetProperty("amountPaid").GetDecimal());
        if (unlinkFromPlan)
        {
            Assert.Equal(JsonValueKind.Null, booking.GetProperty("plannedCost").ValueKind);
            Assert.Equal(JsonValueKind.Null, listedPlan.GetProperty("bookingId").ValueKind);
            Assert.Equal(bookingId, listedExpense.GetProperty("bookingId").GetGuid());
            Assert.True(listedExpense.GetProperty("sharesBookingPayment").GetBoolean());
            Assert.Equal(listedExpense.GetProperty("id").GetGuid(), booking.GetProperty("expenseId").GetGuid());
        }
        else
        {
            Assert.Equal(planId, booking.GetProperty("plannedCost").GetProperty("id").GetGuid());
            Assert.Equal(bookingId, listedPlan.GetProperty("bookingId").GetGuid());
            Assert.Equal(JsonValueKind.Null, listedExpense.GetProperty("bookingId").ValueKind);
            Assert.Equal(JsonValueKind.Null, booking.GetProperty("expenseId").ValueKind);
        }
        Assert.Empty(await GetReviews(client, trip));
    }

    [Theory]
    [InlineData("expense")]
    [InlineData("booking")]
    [InlineData("booking-without-expense")]
    [InlineData("plan")]
    public async Task BookedPlanRetainsTheOtherFinancialPartsOnDeletion(string removed)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "retain-booked-plan@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings",
            CreateBookingRequest(totalCost: 150, amountPaid: 80)));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Hotel plan", null, 150)));
        var planId = plan.GetProperty("id").GetGuid();
        var request = new CreateExpenseRequest("Deposit", null, 80, null, planId);
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", request));
        var expenseId = expense.GetProperty("id").GetGuid();
        await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses/{expenseId}", SharedExpenseSelection(booking, expense, null)));

        Guid? bookedPlanRevision = null;
        if (removed == "booking-without-expense")
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{trip}/expenses/{expenseId}")).StatusCode);
            var bookedPlan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
            bookedPlanRevision = bookedPlan.GetProperty("revision").GetGuid();
        }

        var deletePath = removed switch
        {
            "expense" => $"{trip}/expenses/{expenseId}",
            "plan" => $"{trip}/planned-costs/{planId}",
            _ => bookingPath
        };
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(deletePath)).StatusCode);
        if (bookedPlanRevision is Guid staleRevision)
        {
            var stale = await client.PostAsJsonAsync($"{trip}/expenses", request with
            {
                Amount = 150,
                ExpectedRevision = staleRevision
            });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        }
        if (removed == "expense")
        {
            var currentPlan = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/planned-costs"))).EnumerateArray());
            var stale = await client.PostAsJsonAsync($"{trip}/expenses", request with
            {
                ExpectedRevision = plan.GetProperty("revision").GetGuid()
            });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var recreated = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", request with
            {
                Amount = 150,
                ExpectedRevision = currentPlan.GetProperty("revision").GetGuid()
            }));
            Assert.Equal(80, recreated.GetProperty("amount").GetDecimal());
            Assert.True(recreated.GetProperty("sharesBookingPayment").GetBoolean());
            var duplicate = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
                new CreateBookingExpenseRequest("Deposit", null, 80, null)));
            Assert.Equal(recreated.GetProperty("id").GetGuid(), duplicate.GetProperty("id").GetGuid());
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Single(await database.ItemCores.ToListAsync());
        Assert.Equal(150, (await database.ItemCosts.SingleAsync()).Cost);
        if (removed == "booking-without-expense")
        {
            Assert.Empty(await database.ItemPaymentTotals.ToListAsync());
            Assert.Empty(await database.Expenses.ToListAsync());
        }
        else
        {
            Assert.Equal(80, (await database.ItemPaymentTotals.SingleAsync()).Paid);
            Assert.Single(await database.Expenses.ToListAsync());
        }
        Assert.Equal(removed is "booking" or "booking-without-expense" ? 0 : 1, await database.Bookings.CountAsync());
        Assert.Equal(removed == "plan" ? 0 : 1, await database.PlannedCosts.CountAsync());
    }

    [Fact]
    public async Task CreatingSharedExpenseWithPaymentUpdateRetainsExistingRefund()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "refunded-expense-payment@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", CreateBookingRequest(totalCost: 150, amountPaid: 80) with
        {
            Status = BookingStatus.Cancelled,
            AmountRefunded = 50,
        }));
        var id = booking.GetProperty("id").GetGuid();
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings/{id}/expenses", new CreateBookingExpenseRequest(
            "Net payment", null, 60, null, new BookingExpensePaymentUpdate(80, 150, 50, BookingStatus.Cancelled, 60))));
        booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.Equal(110, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(150, booking.GetProperty("totalCost").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));
        Assert.True(expense.GetProperty("sharesBookingPayment").GetBoolean());
        Assert.Equal(110, expense.GetProperty("paid").GetDecimal());
        Assert.Equal(50, expense.GetProperty("refunded").GetDecimal());
        Assert.Equal(60, expense.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task StaleExpensePaymentDoesNotCreateExpenseOrChangeExistingLink()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "stale-expense-payment@example.com");
        var trip = await CreateTripAsync(client);
        var id = await CreateBookingAsync(client, trip, "Flight");
        var oldBooking = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", CreateBookingRequest(totalCost: 200, amountPaid: 120));
        var stale = new BookingExpensePaymentUpdate(150, 200, null, BookingStatus.Confirmed, 100);
        var response = await client.PostAsJsonAsync($"{trip}/bookings/{id}/expenses",
            new CreateBookingExpenseRequest("Payment", null, 120, null, stale with { ExpectedExpenseAmount = 120 }));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", new CreateExpenseRequest("Payment", null, 130, null, null)));
        var expenseId = expense.GetProperty("id").GetGuid();
        response = await client.PostAsJsonAsync($"{trip}/bookings/{id}/expenses/{expenseId}",
            SharedExpenseSelection(oldBooking, expense, BookingExpensePaymentSource.Expense));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Single(await database.Expenses.ToListAsync());
        Assert.Null((await database.Expenses.SingleAsync()).BookingId);
        Assert.Equal(120, (await database.Bookings.SingleAsync()).AmountPaid);
    }

    [Fact]
    public async Task ActivityCanBelongToOnlyOneBooking()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var activityId = await CreateActivityAsync(client, tripLocation);
        var firstBookingId = await CreateBookingAsync(client, tripLocation, "Outbound flight");
        var secondBookingId = await CreateBookingAsync(client, tripLocation, "Another flight");

        var firstLink = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{firstBookingId}/activities/{activityId}",
            new LinkBookingActivityRequest(BookingActivityRole.Outbound));
        var secondLink = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{secondBookingId}/activities/{activityId}",
            new LinkBookingActivityRequest(BookingActivityRole.Outbound));

        Assert.Equal(HttpStatusCode.OK, firstLink.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, secondLink.StatusCode);
    }

    [Fact]
    public async Task DeletingBookingKeepsLinkedRecordsAndAddsNotices()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var activityId = await CreateActivityAsync(client, tripLocation);
        var bookingId = await CreateBookingAsync(client, tripLocation, "Hotel");

        await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/activities/{activityId}",
            new LinkBookingActivityRequest(BookingActivityRole.General));

        var plannedCostResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/planned-costs",
            new CreatePlannedCostRequest("Hotel", PlannedCostCategory.Accommodation, 200));
        using var plannedCostBody = JsonDocument.Parse(await plannedCostResponse.Content.ReadAsStringAsync());
        var plannedCostId = plannedCostBody.RootElement.GetProperty("id").GetGuid();
        var expenseResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/expenses",
            new CreateExpenseRequest("Hotel", ExpenseCategory.Accommodation, 200, new DateOnly(2027, 3, 1), plannedCostId));
        using var expenseBody = JsonDocument.Parse(await expenseResponse.Content.ReadAsStringAsync());
        var expenseId = expenseBody.RootElement.GetProperty("id").GetGuid();
        await AttachLegacyExpense(bookingId, expenseId);

        var delete = await client.DeleteAsync($"{tripLocation}/bookings/{bookingId}");

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.SingleAsync(item => item.Id == activityId);
        var plannedCost = await database.PlannedCosts.SingleAsync(cost => cost.Id == plannedCostId);
        var expense = await database.Expenses.SingleAsync(item => item.PlannedCostId == plannedCostId);

        Assert.Null(activity.BookingId);
        Assert.True(activity.HasPendingDeletedBookingNotice);
        Assert.Equal(200, plannedCost.Amount);
        Assert.Null(expense.BookingId);
        Assert.True(expense.HasPendingDeletedBookingNotice);
        Assert.Equal(plannedCost.ItemCoreId, expense.ItemCoreId);
        var retainedCoreIds = await database.ItemCores.Select(core => core.Id).ToListAsync();
        Assert.Equal(2, retainedCoreIds.Count);
        Assert.Contains(plannedCost.ItemCoreId, retainedCoreIds);
        Assert.Contains(activity.ItemCoreId, retainedCoreIds);
        Assert.Equal(activity.ScheduleId, (await database.ItemSchedules.SingleAsync()).Id);
        Assert.Equal(plannedCost.ItemCoreId, (await database.ItemCosts.SingleAsync()).ItemCoreId);
        Assert.Equal(expense.ItemCoreId, (await database.ItemPaymentTotals.SingleAsync()).ItemCoreId);
    }

    [Fact]
    public async Task LinkedRecordReviewSurvivesReloadUntilDismissed()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var activityId = await CreateActivityAsync(client, tripLocation);
        var bookingId = await CreateBookingAsync(client, tripLocation, "Hotel");

        await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/activities/{activityId}",
            new LinkBookingActivityRequest(BookingActivityRole.General));

        var nameOnlyUpdate = await client.PutAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}",
            CreateBookingRequest(name: "Renamed hotel", totalCost: 200));
        Assert.Equal(HttpStatusCode.OK, nameOnlyUpdate.StatusCode);

        var bookingsBeforeRelevantChange = await client.GetFromJsonAsync<JsonElement>($"{tripLocation}/bookings");
        var activityBeforeRelevantChange = bookingsBeforeRelevantChange[0].GetProperty("activityLinks")[0];
        Assert.False(activityBeforeRelevantChange.GetProperty("hasPendingActivityUpdateReview").GetBoolean());

        var update = await client.PutAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}",
            CreateBookingRequest(
                name: "Renamed hotel",
                startDate: new DateOnly(2027, 4, 3),
                totalCost: 200));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var bookings = await client.GetFromJsonAsync<JsonElement>($"{tripLocation}/bookings");
        var linkedActivity = bookings[0].GetProperty("activityLinks")[0];
        Assert.True(linkedActivity.GetProperty("hasPendingActivityUpdateReview").GetBoolean());

        var dismiss = await client.PostAsync(
            $"{tripLocation}/bookings/{bookingId}/activities/{activityId}/dismiss-activity-update-review",
            null);
        Assert.Equal(HttpStatusCode.NoContent, dismiss.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.SingleAsync(item => item.Id == activityId);
        Assert.False(activity.HasPendingActivityUpdateReview);
    }

    [Fact]
    public async Task JourneyLinksAllowMultipleActivitiesAndOnlyFlagTheChangedLeg()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var firstOutboundId = await CreateActivityAsync(client, tripLocation);
        var secondOutboundId = await CreateActivityAsync(client, tripLocation);
        var returnId = await CreateActivityAsync(client, tripLocation);

        var bookingResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings",
            CreateBookingRequest(returnStartDate: new DateOnly(2027, 4, 4)));
        Assert.Equal(HttpStatusCode.Created, bookingResponse.StatusCode);
        using var bookingBody = JsonDocument.Parse(await bookingResponse.Content.ReadAsStringAsync());
        var bookingId = bookingBody.RootElement.GetProperty("id").GetGuid();

        foreach (var activityId in new[] { firstOutboundId, secondOutboundId })
        {
            var linkResponse = await client.PostAsJsonAsync(
                $"{tripLocation}/bookings/{bookingId}/activities/{activityId}",
                new LinkBookingActivityRequest(BookingActivityRole.Outbound));
            Assert.Equal(HttpStatusCode.OK, linkResponse.StatusCode);
        }

        var returnLinkResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/activities/{returnId}",
            new LinkBookingActivityRequest(BookingActivityRole.Return));
        Assert.Equal(HttpStatusCode.OK, returnLinkResponse.StatusCode);

        var updateResponse = await client.PutAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}",
            CreateBookingRequest(returnStartDate: new DateOnly(2027, 4, 5)));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        var bookings = await client.GetFromJsonAsync<JsonElement>($"{tripLocation}/bookings");
        var links = bookings[0].GetProperty("activityLinks").EnumerateArray().ToArray();
        var outboundLinks = links.Where(link => link.GetProperty("role").GetString() == "Outbound");
        var returnLink = links.Single(link => link.GetProperty("role").GetString() == "Return");

        Assert.All(outboundLinks, link =>
            Assert.False(link.GetProperty("hasPendingActivityUpdateReview").GetBoolean()));
        Assert.True(returnLink.GetProperty("hasPendingActivityUpdateReview").GetBoolean());
        Assert.Equal("schedule", returnLink.GetProperty("pendingActivityChangeFields").GetString());
    }

    [Fact]
    public async Task BookingCreatesOneDirectExpenseWithoutCreatingAPlan()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, tripLocation, "Flights");
        var request = new CreateBookingExpenseRequest(
            "  Flight deposit  ", ExpenseCategory.TravelToFrom, 150, new DateOnly(2027, 3, 1));

        var created = await client.PostAsJsonAsync($"{tripLocation}/bookings/{bookingId}/expenses", request);
        var duplicate = await client.PostAsJsonAsync($"{tripLocation}/bookings/{bookingId}/expenses", request);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var repeated = await ReadJson(duplicate);
        Assert.Equal(body.RootElement.GetProperty("id").GetGuid(), repeated.GetProperty("id").GetGuid());
        Assert.True(body.RootElement.GetProperty("sharesBookingPayment").GetBoolean());
        Assert.Equal(bookingId, body.RootElement.GetProperty("bookingId").GetGuid());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("plannedCostId").ValueKind);
        Assert.Equal("Flight deposit", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(150, body.RootElement.GetProperty("amount").GetDecimal());

        using var bookingBody = JsonDocument.Parse(await client.GetStringAsync(
            $"{tripLocation}/bookings/{bookingId}"));
        Assert.Equal(
            body.RootElement.GetProperty("id").GetGuid(),
            bookingBody.RootElement.GetProperty("expenseId").GetGuid());
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Empty(await database.PlannedCosts.ToListAsync());
        Assert.Single(await database.Expenses.ToListAsync());
        Assert.Single(await database.ItemPaymentTotals.ToListAsync());
    }

    [Theory]
    [InlineData("unlink")]
    [InlineData("delete-booking")]
    [InlineData("delete-expense")]
    public async Task SharedBookingExpenseFollowsPaymentsAndRetainsHistory(string operation)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "shared-payment@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 200, amountPaid: 150);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var bookingPath = $"{trip}/bookings/{booking.GetProperty("id").GetGuid()}";
        var expense = await ReadJson(await client.PostAsJsonAsync($"{bookingPath}/expenses",
            new CreateBookingExpenseRequest("Deposit", null, 150, null)));
        var expenseId = expense.GetProperty("id").GetGuid();
        var expensePath = $"{trip}/expenses/{expenseId}";
        Assert.True(expense.GetProperty("sharesBookingPayment").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PutAsJsonAsync(bookingPath, request with { AmountPaid = 0 })).StatusCode);
        var edit = new CreateExpenseRequest("Deposit", null, null, null, null,
            Paid: 160, Refunded: 0, ExpectedRevision: expense.GetProperty("revision").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync(expensePath, edit with { Refunded = 10 })).StatusCode);
        expense = await ReadJson(await client.PutAsJsonAsync(expensePath, edit));
        booking = await ReadJson(await client.GetAsync(bookingPath));
        Assert.Equal(160, booking.GetProperty("amountPaid").GetDecimal());

        await ReadJson(await client.PutAsJsonAsync(bookingPath, request with
        {
            Status = BookingStatus.Cancelled,
            AmountPaid = 160,
            AmountRefunded = 160
        }));
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PutAsJsonAsync(expensePath, edit with
            {
                ExpectedRevision = expense.GetProperty("revision").GetGuid()
            })).StatusCode);
        var listed = Assert.Single((await ReadJson(await client.GetAsync($"{trip}/expenses"))).EnumerateArray());
        Assert.Equal(0, listed.GetProperty("amount").GetDecimal());
        Assert.Equal(160, listed.GetProperty("refunded").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));

        var path = operation switch
        {
            "unlink" => $"{bookingPath}/expenses/{expenseId}",
            "delete-booking" => bookingPath,
            _ => expensePath
        };
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var totals = await database.ItemPaymentTotals.ToListAsync();
        Assert.Equal(operation == "unlink" ? 2 : 1, totals.Count);
        Assert.All(totals, row =>
        {
            Assert.Equal(160, row.Paid);
            Assert.Equal(160, row.Refunded);
        });
        if (operation != "delete-expense")
        {
            var retained = await database.Expenses.SingleAsync();
            Assert.Equal(expenseId, retained.Id);
            Assert.Null(retained.BookingId);
        }
    }

    [Fact]
    public async Task ExistingPlanExpenseCanLinkToOneBookingAndUnlinkWithoutChangingThePlan()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var firstBookingId = await CreateBookingAsync(client, tripLocation, "Hotel");
        var secondBookingId = await CreateBookingAsync(client, tripLocation, "Other hotel");
        var planResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/planned-costs",
            new CreatePlannedCostRequest("Hotel", PlannedCostCategory.Accommodation, 200));
        using var planBody = JsonDocument.Parse(await planResponse.Content.ReadAsStringAsync());
        var planId = planBody.RootElement.GetProperty("id").GetGuid();
        var expenseResponse = await client.PostAsJsonAsync(
            $"{tripLocation}/expenses",
            new CreateExpenseRequest("Deposit", ExpenseCategory.Accommodation, 100, null, planId));
        using var expenseBody = JsonDocument.Parse(await expenseResponse.Content.ReadAsStringAsync());
        var expenseId = expenseBody.RootElement.GetProperty("id").GetGuid();

        await AttachLegacyExpense(firstBookingId, expenseId);
        var duplicate = await client.PostAsync(
            $"{tripLocation}/bookings/{secondBookingId}/expenses/{expenseId}", null);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // A stale Add expense action on the plan must not create duplicate spending.
        var duplicatePlanExpense = await client.PostAsJsonAsync(
            $"{tripLocation}/expenses",
            new CreateExpenseRequest("Duplicate", null, 100, null, planId));
        Assert.Equal(HttpStatusCode.Conflict, duplicatePlanExpense.StatusCode);

        var unlinked = await client.DeleteAsync(
            $"{tripLocation}/bookings/{firstBookingId}/expenses/{expenseId}");
        Assert.Equal(HttpStatusCode.NoContent, unlinked.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var expense = await database.Expenses.SingleAsync();
        Assert.Null(expense.BookingId);
        Assert.Equal(planId, expense.PlannedCostId);
        Assert.Equal(100, expense.Amount);
        Assert.Single(await database.PlannedCosts.ToListAsync());
    }

    [Fact]
    public async Task DeletingPlanKeepsDirectBookingExpenseLinkAndDeletingExpenseNotifiesBooking()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, tripLocation, "Hotel");
        var plan = await client.PostAsJsonAsync(
            $"{tripLocation}/planned-costs", new CreatePlannedCostRequest("Hotel", null, 200));
        using var planBody = JsonDocument.Parse(await plan.Content.ReadAsStringAsync());
        var planId = planBody.RootElement.GetProperty("id").GetGuid();
        var created = await client.PostAsJsonAsync(
            $"{tripLocation}/expenses", new CreateExpenseRequest("Hotel", null, 200, null, planId));
        using var expenseBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var expenseId = expenseBody.RootElement.GetProperty("id").GetGuid();
        await AttachLegacyExpense(bookingId, expenseId);

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"{tripLocation}/planned-costs/{planId}")).StatusCode);
        using var bookingBody = JsonDocument.Parse(await client.GetStringAsync(
            $"{tripLocation}/bookings/{bookingId}"));
        Assert.Equal(expenseId, bookingBody.RootElement.GetProperty("expenseId").GetGuid());

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"{tripLocation}/expenses/{expenseId}")).StatusCode);
        using var refreshed = JsonDocument.Parse(await client.GetStringAsync(
            $"{tripLocation}/bookings/{bookingId}"));
        Assert.Equal(JsonValueKind.Null, refreshed.RootElement.GetProperty("expenseId").ValueKind);
        Assert.True(refreshed.RootElement.GetProperty("hasPendingDeletedExpenseNotice").GetBoolean());
    }

    [Theory]
    [InlineData(null, 0, null)]
    [InlineData(0, 0, null)]
    [InlineData(200, 150, 150)]
    public async Task FreeUnknownAndFullyRefundedBookingsCannotCreateOrLinkExpense(
        int? totalCost,
        int amountPaid,
        int? amountRefunded)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: totalCost, amountPaid: amountPaid) with
        {
            Status = amountRefunded is null ? BookingStatus.Confirmed : BookingStatus.Cancelled,
            AmountRefunded = amountRefunded
        };
        var booking = await client.PostAsJsonAsync($"{tripLocation}/bookings", request);
        Assert.Equal(HttpStatusCode.Created, booking.StatusCode);
        using var body = JsonDocument.Parse(await booking.Content.ReadAsStringAsync());
        var bookingId = body.RootElement.GetProperty("id").GetGuid();
        var expense = await client.PostAsJsonAsync(
            $"{tripLocation}/expenses", new CreateExpenseRequest("Separate purchase", null, 50, null, null));
        using var expenseBody = JsonDocument.Parse(await expense.Content.ReadAsStringAsync());
        var expenseId = expenseBody.RootElement.GetProperty("id").GetGuid();

        var created = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses",
            new CreateBookingExpenseRequest("Payment", null, 50, null));
        var linked = await client.PostAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses/{expenseId}", null);

        Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, linked.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Single(await database.Expenses.ToListAsync());
        Assert.Empty(await database.PlannedCosts.ToListAsync());
    }

    [Fact]
    public async Task BookingExpenseRoutesRejectCrossTripLinksAndOtherAccounts()
    {
        using var owner = CreateClient();
        await RegisterAsync(owner, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(owner);
        var otherTrip = await CreateTripAsync(owner);
        var bookingId = await CreateBookingAsync(owner, tripLocation, "Hotel");
        var expense = await owner.PostAsJsonAsync(
            $"{otherTrip}/expenses", new CreateExpenseRequest("Other trip", null, 100, null, null));
        using var expenseBody = JsonDocument.Parse(await expense.Content.ReadAsStringAsync());
        var expenseId = expenseBody.RootElement.GetProperty("id").GetGuid();

        var crossTrip = await owner.PostAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses/{expenseId}", null);
        Assert.Equal(HttpStatusCode.NotFound, crossTrip.StatusCode);

        using var otherUser = CreateClient();
        await RegisterAsync(otherUser, "Other", "other@example.com");
        var create = await otherUser.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses",
            new CreateBookingExpenseRequest("Hotel", null, 100, null));
        var link = await otherUser.PostAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses/{expenseId}", null);
        var unlink = await otherUser.DeleteAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses/{expenseId}");
        Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, link.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unlink.StatusCode);
    }

    [Fact]
    public async Task BookingExpenseCreationRejectsInvalidDetailsWithoutPersistingRecords()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "roxi@example.com");
        var tripLocation = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, tripLocation, "Hotel");

        var response = await client.PostAsJsonAsync(
            $"{tripLocation}/bookings/{bookingId}/expenses",
            new CreateBookingExpenseRequest(new string('x', 151), ExpenseCategory.Accommodation, 100, null));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Empty(await database.Expenses.ToListAsync());
        Assert.Empty(await database.PlannedCosts.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanAndExpenseShareACoreUntilBothAreDeleted(bool deletePlanFirst)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "shared-planned-cost@example.com");
        var trip = await CreateTripAsync(client);
        var planRequest = new CreatePlannedCostRequest("Museum budget", null, 100);
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs", planRequest));
        var planId = plan.GetProperty("id").GetGuid();
        var expenseDate = new DateOnly(2027, 3, 1);
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Museum expense", null, 100, expenseDate, planId)));
        var expenseId = expense.GetProperty("id").GetGuid();

        var updated = await ReadJson(await client.PutAsJsonAsync($"{trip}/planned-costs/{planId}",
            planRequest with { Amount = 120 }));
        Assert.Equal(120, updated.GetProperty("amount").GetDecimal());
        Assert.Empty(await GetReviews(client, trip));

        // An old review may still be stored or open in another tab.
        LinkedRecordReview oldReview;
        await using (var oldScope = factory.Services.CreateAsyncScope())
        {
            var oldDatabase = oldScope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
            var oldPlan = await oldDatabase.PlannedCosts.SingleAsync(item => item.Id == planId);
            var oldExpense = await oldDatabase.Expenses.SingleAsync(item => item.Id == expenseId);
            await LinkedRecordReviews.InitialiseExpenseLinkAsync(oldDatabase, oldPlan, oldExpense);
            await oldDatabase.SaveChangesAsync();
            oldReview = await oldDatabase.LinkedRecordReviews.SingleAsync(item => item.SourceId == planId);
        }
        Assert.Empty(await GetReviews(client, trip));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(
            $"{trip}/linked-record-reviews/{oldReview.Id}",
            new { oldReview.Revision, Action = "apply" })).StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var savedPlan = await database.PlannedCosts.AsNoTracking().SingleAsync(item => item.Id == planId);
        var savedCost = await database.ItemCosts.AsNoTracking().SingleAsync(item => item.ItemCoreId == savedPlan.ItemCoreId);
        var savedExpense = await database.Expenses.AsNoTracking().SingleAsync(item => item.Id == expenseId);
        Assert.Equal(120, savedCost.Cost);
        Assert.Equal(savedPlan.ItemCoreId, savedExpense.ItemCoreId);
        Assert.Equal(100, savedExpense.PaymentTotals.Paid);

        var planPath = $"{trip}/planned-costs/{planId}";
        var expensePath = $"{trip}/expenses/{expenseId}";
        var firstPath = deletePlanFirst ? planPath : expensePath;
        var secondPath = deletePlanFirst ? expensePath : planPath;
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(firstPath)).StatusCode);
        Assert.True(await database.ItemCores.AnyAsync(item => item.Id == savedPlan.ItemCoreId));

        if (deletePlanFirst)
        {
            Assert.False(await database.ItemCosts.AnyAsync(item => item.ItemCoreId == savedPlan.ItemCoreId));
            var retainedExpense = await database.Expenses.AsNoTracking().SingleAsync(item => item.Id == expenseId);
            Assert.Null(retainedExpense.PlannedCostId);
            Assert.Equal(100, retainedExpense.Amount);
            Assert.Equal(expenseDate, retainedExpense.ExpenseDate);
        }
        else
        {
            Assert.False(await database.ItemPaymentTotals.AnyAsync(item => item.ItemCoreId == savedPlan.ItemCoreId));
            var retainedPlan = await database.PlannedCosts.AsNoTracking().SingleAsync(item => item.Id == planId);
            Assert.Equal(120, retainedPlan.Amount);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(secondPath)).StatusCode);
        Assert.False(await database.ItemCores.AnyAsync(item => item.Id == savedPlan.ItemCoreId));
    }

    [Fact]
    public async Task StalePlanDeletionRollsBackWhenAnExpenseHasJoinedItsCore()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "concurrent-plan-deletion@example.com");
        var trip = await CreateTripAsync(client);
        var plan = await ReadJson(await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Museum budget", null, 100)));
        var planId = plan.GetProperty("id").GetGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var stalePlan = await database.PlannedCosts.Include(item => item.ItemCore)
            .SingleAsync(item => item.Id == planId);
        Assert.False(await database.Expenses.AnyAsync(item => item.ItemCoreId == stalePlan.ItemCoreId));

        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Museum expense", null, 80, null, planId)));
        var expenseId = expense.GetProperty("id").GetGuid();

        database.PlannedCosts.Remove(stalePlan);
        database.ItemCores.Remove(stalePlan.ItemCore);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => database.SaveChangesAsync());

        Assert.True(await database.PlannedCosts.AnyAsync(item => item.Id == planId));
        var savedExpense = await database.Expenses.AsNoTracking().SingleAsync(item => item.Id == expenseId);
        Assert.Equal(planId, savedExpense.PlannedCostId);
        Assert.Equal(stalePlan.ItemCoreId, savedExpense.ItemCoreId);
        Assert.Equal(80, savedExpense.Amount);
    }

    [Fact]
    public async Task StandaloneExpenseKeepsItsPaymentHistoryAtZeroNetAndRejectsStaleWrites()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "expense-refund@example.com");
        var trip = await CreateTripAsync(client);
        var payment = new CreateExpenseRequest("Museum ticket", null, null, null, null, Paid: 120, Refunded: 20);
        var original = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses", payment));
        Assert.Equal(100, original.GetProperty("amount").GetDecimal());
        var expenseId = original.GetProperty("id").GetGuid();
        var path = $"{trip}/expenses/{expenseId}";
        var edit = payment with { ExpectedRevision = original.GetProperty("revision").GetGuid() };

        var invalid = await client.PutAsJsonAsync(path, edit with { Refunded = 121 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var refunded = await ReadJson(await client.PutAsJsonAsync(path, edit with { Refunded = 120 }));
        Assert.Equal(0, refunded.GetProperty("amount").GetDecimal());
        Assert.Equal(120, refunded.GetProperty("paid").GetDecimal());
        Assert.Equal(120, refunded.GetProperty("refunded").GetDecimal());

        var stale = await client.PutAsJsonAsync(path, edit);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var legacy = await client.PutAsJsonAsync(path, new CreateExpenseRequest("Museum ticket", null, 120, null, null));
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);

        var bookingId = await CreateBookingAsync(client, trip, "Museum booking");
        var link = await client.PostAsync($"{trip}/bookings/{bookingId}/expenses/{expenseId}", null);
        Assert.Equal(HttpStatusCode.Conflict, link.StatusCode);
        var expenses = await ReadJson(await client.GetAsync($"{trip}/expenses"));
        var saved = Assert.Single(expenses.EnumerateArray());
        Assert.Equal(expenseId, saved.GetProperty("id").GetGuid());
        Assert.Equal(0, saved.GetProperty("amount").GetDecimal());
        Assert.Equal(120, saved.GetProperty("refunded").GetDecimal());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("bookingId").ValueKind);
    }

    [Fact]
    public async Task StaleBookingPaymentRollsBackAfterCostChanges()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "concurrent-booking-payment@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 100, amountPaid: 50);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var bookingId = booking.GetProperty("id").GetGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var staleBooking = await database.Bookings.SingleAsync(item => item.Id == bookingId);
        var edit = await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", request with { TotalCost = 60 });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);

        staleBooking.AmountPaid = 90;
        await LinkedRecordReviews.TrackAsync(database, staleBooking);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => database.SaveChangesAsync());

        var savedBooking = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal(60, savedBooking.GetProperty("totalCost").GetDecimal());
        Assert.Equal(50, savedBooking.GetProperty("amountPaid").GetDecimal());
    }

    [Fact]
    public async Task LegacyBookingPaymentReviewsKeepThePlannedAmountIndependent()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var planResponse = await client.PostAsJsonAsync($"{trip}/planned-costs",
            new CreatePlannedCostRequest("Flight budget", PlannedCostCategory.TravelToFrom, 150));
        var plan = await ReadJson(planResponse);
        var expenseResponse = await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest("Deposit", ExpenseCategory.TravelToFrom, 150, new DateOnly(2027, 3, 1), plan.GetProperty("id").GetGuid()));
        var expense = await ReadJson(expenseResponse);
        var expenseId = expense.GetProperty("id").GetGuid();
        await AttachLegacyExpense(bookingId, expenseId);

        var editResponse = await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}",
            new CreateExpenseRequest("Deposit", ExpenseCategory.TravelToFrom, 170, new DateOnly(2027, 3, 1), plan.GetProperty("id").GetGuid()));
        Assert.Equal(170, (await ReadJson(editResponse)).GetProperty("amount").GetDecimal());
        var reviews = await GetReviews(client, trip);
        var bookingReview = Assert.Single(reviews);
        Assert.Equal("Booking", bookingReview.GetProperty("targetKind").GetString());
        Assert.Equal("Amount", bookingReview.GetProperty("changes")[0].GetProperty("field").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, bookingReview, "apply")).StatusCode);
        var updatedBooking = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal(170, updatedBooking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(200, updatedBooking.GetProperty("totalCost").GetDecimal());
        Assert.Equal("Flight", updatedBooking.GetProperty("name").GetString());
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var savedPlan = await database.PlannedCosts.AsNoTracking().SingleAsync(item => item.Id == plan.GetProperty("id").GetGuid());
        Assert.Equal(150, savedPlan.Amount);
        Assert.Equal("Flight budget", savedPlan.Name);

        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(name: "Flight", totalCost: 200, amountPaid: 180));
        var expenseReview = (await GetReviews(client, trip)).Single();
        Assert.Equal("Expense", expenseReview.GetProperty("targetKind").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, expenseReview, "keep")).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        var keptExpense = await database.Expenses.AsNoTracking().SingleAsync(item => item.Id == expenseId);
        Assert.Equal(170, keptExpense.Amount);
    }

    [Fact]
    public async Task ActivityReviewsRetainFirstBeforeValueAndApplyOnlyChangedFields()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "activity-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(name: "Flight", startDate: new DateOnly(2027, 4, 3), totalCost: 200, amountPaid: 150));
        var oldReview = (await GetReviews(client, trip)).Single();
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(name: "Flight", startDate: new DateOnly(2027, 4, 4), totalCost: 200, amountPaid: 150));
        var review = (await GetReviews(client, trip)).Single();
        var changes = review.GetProperty("changes");
        Assert.Equal(1, changes.GetArrayLength());
        Assert.Equal("Date", changes[0].GetProperty("field").GetString());
        Assert.Equal("2027-04-02", changes[0].GetProperty("before").GetString());
        Assert.Equal("2027-04-04", changes[0].GetProperty("after").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, oldReview, "apply")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var savedActivity = await database.ItineraryItems.AsNoTracking().SingleAsync(item => item.Id == activityId);
        Assert.Equal(new DateOnly(2027, 4, 4), savedActivity.Date);
        Assert.Equal(new TimeOnly(10, 0), savedActivity.StartTime);
        Assert.Equal(60, savedActivity.DurationMinutes);
        Assert.Equal("Rome airport", savedActivity.Location);
        Assert.Empty(await GetReviews(client, trip));
    }

    [Fact]
    public async Task MismatchedAmountsOfferExplicitPriceIncreaseAndRespectOwnershipAndUnlinking()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "mismatch-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var expenseId = await LinkExistingExpense(client, trip, bookingId, "Oversized expense", 250);
        var reviews = await GetReviews(client, trip);
        Assert.Equal(2, reviews.Length);
        var review = reviews.Single(item => item.GetProperty("targetKind").GetString() == "Booking");
        Assert.True(review.GetProperty("isMismatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, review.GetProperty("blockedReason").ValueKind);
        Assert.Equal(250, review.GetProperty("proposedTotalCost").GetDecimal());
        Assert.Equal(200, review.GetProperty("targetTotalCost").GetDecimal());
        Assert.Equal(150, review.GetProperty("targetPaid").GetDecimal());

        var edit = await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}",
            CreateBookingRequest(name: "Flight", totalCost: 210, amountPaid: 150));
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, review, "apply")).StatusCode);
        review = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Booking");
        Assert.Equal(210, review.GetProperty("targetTotalCost").GetDecimal());
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        var booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal(250, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(250, booking.GetProperty("totalCost").GetDecimal());

        using var otherUser = CreateClient();
        await RegisterAsync(otherUser, "Other", "other-reviews@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await otherUser.GetAsync($"{trip}/linked-record-reviews")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Resolve(otherUser, trip, review, "keep")).StatusCode);
        await client.DeleteAsync($"{trip}/bookings/{bookingId}/expenses/{expenseId}");
        Assert.Empty(await GetReviews(client, trip));
    }

    [Fact]
    public async Task ApplyingActivityStartChangesPreservesBookingDuration()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "duration-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 200, amountPaid: 150) with
        {
            EndDate = new DateOnly(2027, 4, 3),
            EndTime = new TimeOnly(10, 0)
        };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var bookingId = booking.GetProperty("id").GetGuid();
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        var changedActivity = new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 4), new TimeOnly(11, 0), 60,
            null, null, ItineraryCategory.Other, null, "Rome airport", null, ItineraryPriority.MustDo, null, true);
        await ReadJson(await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", changedActivity));
        var review = (await GetReviews(client, trip)).Single();
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        var updated = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal("2027-04-04", updated.GetProperty("startDate").GetString());
        Assert.Equal("11:00:00", updated.GetProperty("startTime").GetString());
        Assert.Equal("2027-04-05", updated.GetProperty("endDate").GetString());
        Assert.Equal("12:00:00", updated.GetProperty("endTime").GetString());
        Assert.Empty(await GetReviews(client, trip));
    }

    [Fact]
    public async Task FinancialReviewsRespectRefundHistoryAndDoNotCreateZeroExpenses()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "refund-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var request = CreateBookingRequest(totalCost: 200, amountPaid: 150) with
        {
            Status = BookingStatus.Cancelled,
            AmountRefunded = 30
        };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", request));
        var bookingId = booking.GetProperty("id").GetGuid();
        var expenseId = await LinkExistingExpense(client, trip, bookingId, "Net expense", 120);
        await ReadJson(await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}", new CreateExpenseRequest("Net expense", null, 130, null, null)));
        var review = (await GetReviews(client, trip)).Single();
        Assert.Equal(160, review.GetProperty("proposedAmount").GetDecimal());
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        var updated = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal(160, updated.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(30, updated.GetProperty("amountRefunded").GetDecimal());
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", request with { AmountPaid = 160, AmountRefunded = 160 });
        var zeroReview = (await GetReviews(client, trip)).Single();
        Assert.Contains("positive", zeroReview.GetProperty("blockedReason").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, zeroReview, "apply")).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        Assert.Equal(130, (await database.Expenses.AsNoTracking().SingleAsync(item => item.Id == expenseId)).Amount);
    }

    [Fact]
    public async Task SourceRevertsClearReviewsAndIndependentTargetEditsRequireAFreshDecision()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "conflict-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(startDate: new DateOnly(2027, 4, 3), totalCost: 200, amountPaid: 150));
        Assert.Single(await GetReviews(client, trip));
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 200, amountPaid: 150));
        Assert.Empty(await GetReviews(client, trip));
        var reverted = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.False(reverted.GetProperty("activityLinks")[0].GetProperty("hasPendingActivityUpdateReview").GetBoolean());

        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(startDate: new DateOnly(2027, 4, 3), totalCost: 200, amountPaid: 150));
        var review = (await GetReviews(client, trip)).Single();
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 4), new TimeOnly(10, 0), 60,
            null, null, ItineraryCategory.Other, null, "Rome airport", null, ItineraryPriority.MustDo, null, true));
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, review, "apply")).StatusCode);
        var refreshed = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.Equal(JsonValueKind.Null, refreshed.GetProperty("blockedReason").ValueKind);
        Assert.Equal("2027-04-04", refreshed.GetProperty("changes")[0].GetProperty("targetValue").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, refreshed, "apply")).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.AsNoTracking().SingleAsync(item => item.Id == activityId);
        Assert.Equal(new DateOnly(2027, 4, 3), activity.Date);
        Assert.Equal(new TimeOnly(10, 0), activity.StartTime);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptingEitherCostDirectionKeepsUnrelatedLocationChanges(bool preferBooking)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "two-sided-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 250, amountPaid: 150));
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 2), new TimeOnly(10, 0), 60,
            null, null, ItineraryCategory.Other, 190, "New airport", null, ItineraryPriority.MustDo, null, true));

        var reviews = await GetReviews(client, trip);
        Assert.Equal(2, reviews.Length);
        var fromBooking = reviews.Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.Equal(JsonValueKind.Null, fromBooking.GetProperty("blockedReason").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, fromBooking, preferBooking ? "apply" : "keep")).StatusCode);
        var remaining = Assert.Single(await GetReviews(client, trip));
        var fields = remaining.GetProperty("changes").EnumerateArray().Select(change => change.GetProperty("field").GetString()).ToArray();
        Assert.Contains("Location", fields);
        if (preferBooking)
        {
            Assert.DoesNotContain("Cost", fields);
            Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, reviews.Single(item => item.GetProperty("targetKind").GetString() == "Booking"), "apply")).StatusCode);
        }
        else
        {
            Assert.Contains("Cost", fields);
            Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, remaining, "apply")).StatusCode);
            Assert.Empty(await GetReviews(client, trip));
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.AsNoTracking().SingleAsync(item => item.Id == activityId);
        var booking = await database.Bookings.AsNoTracking().SingleAsync(item => item.Id == bookingId);
        Assert.Equal(preferBooking ? 250 : 190, activity.Cost);
        Assert.Equal(preferBooking ? 250 : 190, booking.TotalCost);
        Assert.Equal("New airport", activity.Location);
        Assert.Equal(preferBooking ? "Berlin" : "New airport", booking.StartLocation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptedDurationChangesClearReciprocalBookingEndChanges(bool preferBooking)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "two-sided-duration@example.com");
        var trip = await CreateTripAsync(client);
        var initial = CreateBookingRequest(totalCost: 200, amountPaid: 150) with
        {
            EndDate = new DateOnly(2027, 4, 2),
            EndTime = new TimeOnly(10, 0),
        };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", initial));
        var bookingId = booking.GetProperty("id").GetGuid();
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", initial with { EndTime = new TimeOnly(11, 0) });
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 2), new TimeOnly(10, 0), 90,
            null, null, ItineraryCategory.Other, null, "Rome airport", null, ItineraryPriority.MustDo, null, true));

        var review = (await GetReviews(client, trip)).Single(item =>
            item.GetProperty("sourceKind").GetString() == (preferBooking ? "Booking" : "Activity"));
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.AsNoTracking().SingleAsync(item => item.Id == activityId);
        var updated = await database.Bookings.AsNoTracking().SingleAsync(item => item.Id == bookingId);
        Assert.Equal(preferBooking ? 120 : 90, activity.DurationMinutes);
        Assert.Equal(preferBooking ? new TimeOnly(11, 0) : new TimeOnly(10, 30), updated.EndTime);
    }

    [Fact]
    public async Task IndependentlyEditedPaymentsCanBeExplicitlyUpdatedWithoutReciprocalWarnings()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "two-sided-payments@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var expenseId = await LinkExistingExpense(client, trip, bookingId, "Deposit", 150);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 200, amountPaid: 120));
        await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}", new CreateExpenseRequest("Deposit", null, 130, null, null));

        var review = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Booking");
        Assert.Equal(JsonValueKind.Null, review.GetProperty("blockedReason").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "apply")).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        var booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        Assert.Equal(130, booking.GetProperty("amountPaid").GetDecimal());
        Assert.Equal(200, booking.GetProperty("totalCost").GetDecimal());
    }

    [Fact]
    public async Task ReviewUpdatesRespectLinkedExpenseCostAndTripDateGuards()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "guard-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await LinkExistingExpense(client, trip, bookingId, "Deposit", 150);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 200, amountPaid: 0));
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 2), new TimeOnly(10, 0), 60,
            null, null, ItineraryCategory.Other, 0, "Rome airport", null, ItineraryPriority.MustDo, null, true));
        var costReview = (await GetReviews(client, trip)).Single(review => review.GetProperty("targetKind").GetString() == "Booking");
        Assert.Contains("Unlink or delete", costReview.GetProperty("blockedReason").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, costReview, "apply")).StatusCode);

        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(startDate: new DateOnly(2027, 4, 6), totalCost: 200, amountPaid: 0));
        var dateReview = (await GetReviews(client, trip)).Single(review => review.GetProperty("targetKind").GetString() == "Activity");
        Assert.True(dateReview.GetProperty("requiresUnscheduled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, dateReview.GetProperty("blockedReason").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, dateReview, "apply")).StatusCode);
    }

    [Theory]
    [InlineData("unschedule")]
    [InlineData("keep")]
    public async Task OutsideTripReviewOffersExplicitUnscheduledOrKeepDecision(string action)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "outside-review@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(
            startDate: new DateOnly(2027, 4, 6), totalCost: 250, amountPaid: 150));

        var review = Assert.Single(await GetReviews(client, trip));
        Assert.True(review.GetProperty("requiresUnscheduled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, review.GetProperty("blockedReason").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, action)).StatusCode);
        Assert.Empty(await GetReviews(client, trip));

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var activity = await database.ItineraryItems.AsNoTracking().SingleAsync(item => item.Id == activityId);
        Assert.Equal(action == "keep" ? new DateOnly(2027, 4, 2) : null, activity.Date);
        Assert.Equal(action == "keep" ? new TimeOnly(10, 0) : null, activity.StartTime);
        Assert.Equal(action == "keep" ? null : 250m, activity.Cost);
        Assert.Equal(60, activity.DurationMinutes);
        Assert.Equal("Rome airport", activity.Location);
        Assert.Equal("Airport transfer", activity.Name);
        Assert.Equal(bookingId, activity.BookingId);
        var booking = await database.Bookings.AsNoTracking().SingleAsync(item => item.Id == bookingId);
        Assert.Equal(new DateOnly(2027, 4, 6), booking.StartDate);
        Assert.Equal(new DateOnly(2027, 4, 5), (await database.Trips.AsNoTracking().SingleAsync()).EndDate);
    }

    [Fact]
    public async Task UnscheduledDecisionRejectsStaleTargetAndCannotBeUsedForAnInTripChange()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "stale-unscheduled@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(
            startDate: new DateOnly(2027, 4, 6), totalCost: 200, amountPaid: 150));
        var stale = Assert.Single(await GetReviews(client, trip));
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Renamed transfer", new DateOnly(2027, 4, 2), new TimeOnly(10, 0), 60,
            null, null, ItineraryCategory.Other, null, "Rome airport", null, ItineraryPriority.MustDo, null, true));
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, stale, "unschedule")).StatusCode);
        var refreshed = Assert.Single(await GetReviews(client, trip));
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(
            startDate: new DateOnly(2027, 4, 3), totalCost: 200, amountPaid: 150));
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, refreshed, "unschedule")).StatusCode);
        var inTrip = Assert.Single(await GetReviews(client, trip));
        Assert.False(inTrip.GetProperty("requiresUnscheduled").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Resolve(client, trip, inTrip, "unschedule")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, inTrip, "apply")).StatusCode);
    }

    [Fact]
    public async Task AcceptingConvergedChangesClearsBothLegacyWarningDirections()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "converged-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var activityId = await CreateActivityAsync(client, trip);
        await LinkActivityKeepingInitialDifferences(client, trip, bookingId, activityId);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 250, amountPaid: 150));
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Airport transfer", new DateOnly(2027, 4, 2), new TimeOnly(10, 0), 60,
            null, null, ItineraryCategory.Other, 250, "Rome airport", null, ItineraryPriority.MustDo, null, true));
        var review = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        var resolved = await Resolve(client, trip, review, "apply");
        Assert.True(resolved.StatusCode == HttpStatusCode.NoContent, await resolved.Content.ReadAsStringAsync());
        Assert.Empty(await GetReviews(client, trip));
        var booking = await ReadJson(await client.GetAsync($"{trip}/bookings/{bookingId}"));
        var link = booking.GetProperty("activityLinks")[0];
        Assert.False(link.GetProperty("hasPendingBookingUpdateReview").GetBoolean());
        Assert.False(link.GetProperty("hasPendingActivityUpdateReview").GetBoolean());
    }

    [Fact]
    public async Task ManuallyMatchingEitherFinancialAmountClearsBothMismatchNotices()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "matched-amount-reviews@example.com");
        var trip = await CreateTripAsync(client);
        var bookingId = await CreateBookingAsync(client, trip, "Flight");
        var expenseId = await LinkExistingExpense(client, trip, bookingId, "Deposit", 100);
        Assert.Equal(2, (await GetReviews(client, trip)).Length);
        await client.PutAsJsonAsync($"{trip}/bookings/{bookingId}", CreateBookingRequest(totalCost: 200, amountPaid: 100));
        Assert.Empty(await GetReviews(client, trip));

        await client.DeleteAsync($"{trip}/bookings/{bookingId}/expenses/{expenseId}");
        await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}", new CreateExpenseRequest("Deposit", null, 120, null, null));
        await AttachLegacyExpense(bookingId, expenseId);
        Assert.Equal(2, (await GetReviews(client, trip)).Length);
        await client.PutAsJsonAsync($"{trip}/expenses/{expenseId}", new CreateExpenseRequest("Deposit", null, 100, null, null));
        Assert.Empty(await GetReviews(client, trip));
    }

    [Theory]
    [InlineData(BookingActivityRole.Outbound)]
    [InlineData(BookingActivityRole.Return)]
    public async Task LinkingExistingActivityImmediatelyOffersRoleSpecificDifferencesWithoutChangingRecords(BookingActivityRole role)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "link-activity-differences@example.com");
        var trip = await CreateTripAsync(client);
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", CreateBookingRequest(
            totalCost: 200, returnStartDate: new DateOnly(2027, 4, 4)) with
        {
            EndTime = new TimeOnly(10, 0),
            ReturnStartTime = new TimeOnly(15, 0),
            ReturnEndTime = new TimeOnly(17, 0),
        }));
        var id = booking.GetProperty("id").GetGuid();
        var activityId = await CreateActivityAsync(client, trip);
        var response = await client.PostAsJsonAsync($"{trip}/bookings/{id}/activities/{activityId}", new LinkBookingActivityRequest(role));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reviews = await GetReviews(client, trip);
        Assert.Equal(2, reviews.Length);
        var forward = reviews.Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.True(forward.GetProperty("isMismatch").GetBoolean());
        Assert.Equal(role.ToString(), forward.GetProperty("role").GetString());
        var fields = forward.GetProperty("changes").EnumerateArray().Select(change => change.GetProperty("field").GetString()).ToArray();
        Assert.Contains("Time", fields);
        Assert.Contains("Cost", fields);
        Assert.Contains("Location", fields);
        Assert.DoesNotContain("ArrivalLocation", fields);
        Assert.Equal(role == BookingActivityRole.Return, fields.Contains("Date"));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var activity = await scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>().ItineraryItems.AsNoTracking().SingleAsync();
            Assert.Equal(new TimeOnly(10, 0), activity.StartTime);
            Assert.Null(activity.Cost);
        }
        var reverse = reviews.Single(item => item.GetProperty("targetKind").GetString() == "Booking");
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, reverse, "keep")).StatusCode);
        Assert.Single(await GetReviews(client, trip));
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, forward, "apply")).StatusCode);
        Assert.Empty(await GetReviews(client, trip));
        await using var finalScope = factory.Services.CreateAsyncScope();
        var updated = await finalScope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>().ItineraryItems.AsNoTracking().SingleAsync();
        Assert.Equal(role == BookingActivityRole.Return ? new TimeOnly(15, 0) : new TimeOnly(9, 0), updated.StartTime);
        Assert.Equal(role == BookingActivityRole.Return ? 120 : 60, updated.DurationMinutes);
        Assert.Equal(200, updated.Cost);
    }

    [Fact]
    public async Task LinkTimeDifferencesStayCurrentAndMatchingEditsClearOnlyMatchingFields()
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "current-activity-mismatch@example.com");
        var trip = await CreateTripAsync(client);
        var original = CreateBookingRequest(totalCost: 200) with { EndTime = new TimeOnly(10, 0) };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", original));
        var id = booking.GetProperty("id").GetGuid();
        var activityId = await CreateActivityAsync(client, trip);
        await client.PostAsJsonAsync($"{trip}/bookings/{id}/activities/{activityId}", new LinkBookingActivityRequest(BookingActivityRole.Outbound));
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", original with { EndTime = new TimeOnly(11, 0) });
        var forward = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.Equal(120, forward.GetProperty("changes").EnumerateArray().Single(change => change.GetProperty("field").GetString() == "Duration").GetProperty("after").GetInt32());
        await client.PutAsJsonAsync($"{trip}/itinerary-items/{activityId}", new CreateItineraryItemRequest(
            "Transfer", new DateOnly(2027, 4, 2), new TimeOnly(9, 0), 120,
            null, null, ItineraryCategory.Other, 150, "Berlin", null, ItineraryPriority.MustDo, null, true));
        foreach (var review in await GetReviews(client, trip))
        {
            var change = Assert.Single(review.GetProperty("changes").EnumerateArray());
            Assert.Equal("Cost", change.GetProperty("field").GetString());
        }
        await client.PutAsJsonAsync($"{trip}/bookings/{id}", original with { EndTime = new TimeOnly(11, 0), TotalCost = 150 });
        Assert.Empty(await GetReviews(client, trip));
        var current = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
        Assert.False(current.GetProperty("activityLinks")[0].GetProperty("hasPendingActivityUpdateReview").GetBoolean());
        Assert.False(current.GetProperty("activityLinks")[0].GetProperty("hasPendingBookingUpdateReview").GetBoolean());
    }

    [Theory]
    [InlineData(150, 0)]
    [InlineData(180, 2)]
    public async Task EditingAfterKeepingOneMismatchOnlyReviewsRemainingDifferences(int cost, int expectedReviews)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "kept-activity-mismatch@example.com");
        var trip = await CreateTripAsync(client);
        var original = CreateBookingRequest(totalCost: 200) with { EndTime = new TimeOnly(10, 0) };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", original));
        var id = booking.GetProperty("id").GetGuid();
        var activity = await ReadJson(await client.PostAsJsonAsync($"{trip}/itinerary-items", new CreateItineraryItemRequest(
            "Transfer", new DateOnly(2027, 4, 2), new TimeOnly(9, 0), 60,
            null, null, ItineraryCategory.Other, 150, "Berlin", null, ItineraryPriority.MustDo, null, true)));
        var activityId = activity.GetProperty("id").GetGuid();
        await client.PostAsJsonAsync($"{trip}/bookings/{id}/activities/{activityId}", new LinkBookingActivityRequest(BookingActivityRole.Outbound));
        var forward = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, forward, "keep")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{trip}/bookings/{id}", original with { TotalCost = cost })).StatusCode);
        Assert.Equal(expectedReviews, (await GetReviews(client, trip)).Length);
        if (expectedReviews == 0)
        {
            var current = await ReadJson(await client.GetAsync($"{trip}/bookings/{id}"));
            Assert.False(current.GetProperty("activityLinks")[0].GetProperty("hasPendingActivityUpdateReview").GetBoolean());
            Assert.False(current.GetProperty("activityLinks")[0].GetProperty("hasPendingBookingUpdateReview").GetBoolean());
        }
    }

    [Theory]
    [InlineData(false, "ArrivalLocation")]
    [InlineData(true, "EndTime")]
    public async Task LinkTimeMismatchPreservesLaterManualScheduleChanges(bool incompleteSchedule, string expectedField)
    {
        using var client = CreateClient();
        await RegisterAsync(client, "Roxi", "manual-activity-mismatch@example.com");
        var trip = await CreateTripAsync(client);
        var original = CreateBookingRequest(totalCost: 200) with
        {
            StartTime = incompleteSchedule ? null : new TimeOnly(9, 0),
            EndTime = new TimeOnly(10, 0)
        };
        var booking = await ReadJson(await client.PostAsJsonAsync($"{trip}/bookings", original));
        var id = booking.GetProperty("id").GetGuid();
        var activityId = await CreateActivityAsync(client, trip);
        await client.PostAsJsonAsync($"{trip}/bookings/{id}/activities/{activityId}", new LinkBookingActivityRequest(BookingActivityRole.Outbound));
        var changed = incompleteSchedule
            ? original with { EndTime = new TimeOnly(12, 0) }
            : original with { EndLocation = "New arrival airport" };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{trip}/bookings/{id}", changed)).StatusCode);
        var forward = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.Contains(forward.GetProperty("changes").EnumerateArray(), change => change.GetProperty("field").GetString() == expectedField);
        Assert.False(string.IsNullOrWhiteSpace(forward.GetProperty("blockedReason").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"{trip}/bookings/{id}", original)).StatusCode);
        var reverted = (await GetReviews(client, trip)).Single(item => item.GetProperty("targetKind").GetString() == "Activity");
        Assert.DoesNotContain(reverted.GetProperty("changes").EnumerateArray(), change => change.GetProperty("field").GetString() == expectedField);
        Assert.Equal(JsonValueKind.Null, reverted.GetProperty("blockedReason").ValueKind);
    }

    private static async Task LinkActivityKeepingInitialDifferences(HttpClient client, Uri trip, Guid bookingId, Guid activityId)
    {
        var linked = await client.PostAsJsonAsync($"{trip}/bookings/{bookingId}/activities/{activityId}", new LinkBookingActivityRequest(BookingActivityRole.Outbound));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        // These existing edit/revert scenarios intentionally start with different records.
        // Acknowledge link-time differences so each test isolates its later change.
        foreach (var review in await GetReviews(client, trip))
        {
            if (review.GetProperty("isMismatch").GetBoolean()
                && (review.GetProperty("sourceId").GetGuid() == activityId
                    || review.GetProperty("targetId").GetGuid() == activityId))
            {
                Assert.Equal(HttpStatusCode.NoContent, (await Resolve(client, trip, review, "keep")).StatusCode);
            }
        }
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement[]> GetReviews(HttpClient client, Uri trip) =>
        (await ReadJson(await client.GetAsync($"{trip}/linked-record-reviews"))).EnumerateArray().ToArray();

    private static Task<HttpResponseMessage> Resolve(HttpClient client, Uri trip, JsonElement review, string action) =>
        client.PostAsJsonAsync($"{trip}/linked-record-reviews/{review.GetProperty("id").GetGuid()}", new
        {
            Revision = review.GetProperty("revision").GetGuid(),
            TargetVersion = review.GetProperty("targetVersion").GetString(),
            Action = action
        });

    private async Task<Uri> CreateTripAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/trips", new CreateTripRequest(
            "Rome weekend",
            "Rome",
            new DateOnly(2027, 4, 2),
            new DateOnly(2027, 4, 5),
            null,
            null,
            500,
            "EUR",
            null));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        return response.Headers.Location;
    }

    private static async Task<Guid> CreateActivityAsync(HttpClient client, Uri tripLocation)
    {
        var response = await client.PostAsJsonAsync(
            $"{tripLocation}/itinerary-items",
            new CreateItineraryItemRequest(
                "Airport transfer",
                new DateOnly(2027, 4, 2),
                new TimeOnly(10, 0),
                60,
                null,
                null,
                ItineraryCategory.Other,
                null,
                "Rome airport",
                null,
                ItineraryPriority.MustDo,
                null,
                true));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateBookingAsync(HttpClient client, Uri tripLocation, string name)
    {
        var response = await client.PostAsJsonAsync($"{tripLocation}/bookings", CreateBookingRequest(name: name, totalCost: 200, amountPaid: 150));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetGuid();
    }

    private static LinkBookingExpenseRequest SharedExpenseSelection(
        JsonElement booking, JsonElement expense, BookingExpensePaymentSource? source,
        BookingExpenseTotalSource? totalSource = null) =>
        new(Selection: new BookingExpenseLinkSelection(
            booking.GetProperty("revision").GetGuid(),
            expense.GetProperty("revision").GetGuid(),
            source,
            totalSource));

    private async Task<Guid> LinkExistingExpense(HttpClient client, Uri trip, Guid bookingId, string name, decimal amount)
    {
        var expense = await ReadJson(await client.PostAsJsonAsync($"{trip}/expenses",
            new CreateExpenseRequest(name, null, amount, null, null)));
        var expenseId = expense.GetProperty("id").GetGuid();
        await AttachLegacyExpense(bookingId, expenseId);
        return expenseId;
    }

    private async Task AttachLegacyExpense(Guid bookingId, Guid expenseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TravelAssistantDbContext>();
        var booking = await database.Bookings.SingleAsync(item => item.Id == bookingId);
        var expense = await database.Expenses.SingleAsync(item => item.Id == expenseId);
        expense.Booking = booking;
        await LinkedRecordReviews.InitialiseExpenseLinkAsync(database, booking, expense);
        await database.SaveChangesAsync();
    }

    private static SaveBookingRequest CreateBookingRequest(
        string name = "Rome flights",
        DateOnly? startDate = null,
        DateOnly? returnStartDate = null,
        decimal? totalCost = null,
        decimal amountPaid = 0) => new(
            name,
            BookingCategory.Flight,
            BookingStatus.Confirmed,
            "Airline",
            "ABC123",
            startDate ?? new DateOnly(2027, 4, 2),
            new TimeOnly(9, 0),
            null,
            null,
            null,
            "Berlin",
            "Rome",
            returnStartDate,
            null,
            returnStartDate is null ? null : "Rome",
            null,
            null,
            returnStartDate is null ? null : "Berlin",
            null,
            null,
            totalCost,
            amountPaid,
            null);

    private HttpClient CreateClient() => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = true,
    });

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string displayName, string email) =>
        client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(displayName, email, "password123"));
}
