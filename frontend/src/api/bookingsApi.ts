// Handles booking requests and turns editable form values into API data.
// The backend remains responsible for saving bookings and checking their rules.
import type { Booking, BookingForm } from "../types/booking";
import type { Expense } from "../types/expense";
import type { PlannedCostCategory } from "../types/plannedCost";
import type { LegacyExpenseRequest } from "./expensesApi";
import { apiBaseUrl, apiFetch, throwIfApiError } from "./travelAssistantApi";

export type BookingActivityRole = "General" | "Outbound" | "Return";
export type BookingExpensePaymentSource = "Booking" | "Expense";
export type BookingExpenseTotalSource = "Booking" | "PlannedCost";

type DuplicatePlanSelection = {
    bookingPlanId: string;
    expensePlanId: string;
    linkedPlanId: string;
    deleteOtherPlan: boolean;
};

type BookingExpenseLinkSelection = {
    bookingRevision: string;
    expenseRevision: string;
    paymentSource: BookingExpensePaymentSource | null;
    totalSource: BookingExpenseTotalSource | null;
    duplicatePlans?: DuplicatePlanSelection;
    duplicateExpenses?: {
        bookingExpenseId: string;
        bookingExpenseRevision: string;
        linkedExpenseId: string;
        deleteOtherExpense: boolean;
    };
};

export const bookingExpensePaymentUpdate = (booking: Booking, amount: number) => ({
    expectedPaid: booking.amountPaid,
    expectedTotalCost: booking.totalCost!,
    expectedRefunded: booking.amountRefunded,
    expectedStatus: booking.status,
    expectedExpenseAmount: amount,
});

const bookingsUrl = (tripId: string) =>
    `${apiBaseUrl}/api/trips/${tripId}/bookings`;

const optional = (value: string) => value.trim() || null;

/** Converts form text into the values the API expects, including empty values and payment amounts. */
export const toBookingRequest = (form: BookingForm) => ({
    name: form.name.trim(),
    category: form.category || null,
    status: form.status || null,
    provider: optional(form.provider),
    confirmationNumber: optional(form.confirmationNumber),
    startDate: form.startDate,
    startTime: form.startTime || null,
    endDate: form.endDate || null,
    endTime: form.endTime || null,
    location: optional(form.location),
    startLocation: optional(form.startLocation),
    endLocation: optional(form.endLocation),
    returnStartDate: form.hasReturnJourney ? form.returnStartDate || null : null,
    returnStartTime: form.hasReturnJourney ? form.returnStartTime || null : null,
    returnStartLocation: form.hasReturnJourney ? optional(form.returnStartLocation) : null,
    returnEndDate: form.hasReturnJourney ? form.returnEndDate || null : null,
    returnEndTime: form.hasReturnJourney ? form.returnEndTime || null : null,
    returnEndLocation: form.hasReturnJourney ? optional(form.returnEndLocation) : null,
    externalLink: optional(form.externalLink),
    note: optional(form.note),
    totalCost:
        form.costState === "Free"
            ? 0
            : form.costState === "NotEntered" || form.totalCost === ""
              ? null
              : Number(form.totalCost),
    amountPaid:
        form.costState !== "HasCost" || form.amountPaid === ""
            ? 0
            : Number(form.amountPaid),
    amountRefunded:
        form.costState !== "HasCost" || !form.isRefunded || form.amountRefunded === ""
            ? null
            : Number(form.amountRefunded),
});

export async function getBookings(tripId: string): Promise<Booking[]> {
    const response = await apiFetch(bookingsUrl(tripId));
    await throwIfApiError(response, "Could not load bookings.");
    return response.json();
}

export async function createBookingPlannedCost(
    tripId: string,
    bookingId: string,
    request: { name: string; category: PlannedCostCategory | null; expectedRevision: string },
): Promise<Booking> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/planned-costs`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(request),
    });
    await throwIfApiError(response, "Could not add this planned cost.");
    return response.json();
}

export async function linkBookingPlannedCost(
    tripId: string,
    bookingId: string,
    planId: string,
    request: {
        bookingRevision: string;
        plannedCostRevision: string;
        totalSource: BookingExpenseTotalSource | null;
    },
): Promise<Booking> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/planned-costs/${planId}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(request),
    });
    await throwIfApiError(response, "Could not link this planned cost.");
    return response.json();
}

export async function setBookingPayment(tripId: string, booking: Booking, amountPaid: number): Promise<Booking> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${booking.id}/payment`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
            amountPaid,
            expectedAmountPaid: booking.amountPaid,
            expectedTotalCost: booking.totalCost,
            expectedStatus: booking.status,
            expectedAmountRefunded: booking.amountRefunded,
        }),
    });
    await throwIfApiError(response, "Could not update this booking's payment.");
    return response.json();
}

export async function createBooking(tripId: string, form: BookingForm): Promise<Booking> {
    const response = await apiFetch(bookingsUrl(tripId), {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(toBookingRequest(form)),
    });
    await throwIfApiError(response, "Could not save this booking.");
    return response.json();
}

export async function updateBooking(
    tripId: string,
    bookingId: string,
    form: BookingForm,
    expectedRevision?: string,
): Promise<Booking> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}`, {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ ...toBookingRequest(form), expectedRevision }),
    });
    await throwIfApiError(response, "Could not save these changes.");
    return response.json();
}

export async function deleteBooking(tripId: string, bookingId: string): Promise<void> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}`, {
        method: "DELETE",
    });
    await throwIfApiError(response, "Could not delete this booking.");
}

export async function dismissBookingDeletedLinkNotices(
    tripId: string,
    bookingId: string,
): Promise<void> {
    const response = await apiFetch(
        `${bookingsUrl(tripId)}/${bookingId}/dismiss-deleted-link-notices`,
        { method: "POST" },
    );
    await throwIfApiError(response, "Could not dismiss this message.");
}

export interface EventScheduleReview {
    bookingRevision: string;
    activityRevision: string;
    differences: {
        field: string;
        booking: string | number | null;
        activity: string | number | null;
        canUseActivity: boolean;
    }[];
}

export async function linkBookingActivity(
    tripId: string,
    bookingId: string,
    activityId: string,
    role: BookingActivityRole,
    schedule?: { reviewSchedule: true; scheduleSelection?: {
        bookingRevision: string;
        activityRevision: string;
        useActivityValue: Record<string, boolean>;
    } },
): Promise<{
    sharesBookingSchedule: boolean;
    bookingRevision: string;
    scheduleReview?: EventScheduleReview;
    schedule?: {
        startDate: string;
        startTime: string | null;
        endDate: string | null;
        endTime: string | null;
        location: string | null;
        durationMinutes: number | null;
    } | null;
}> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/activities/${activityId}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ role, shareSchedule: true, ...schedule }),
    });
    await throwIfApiError(response, "Could not link this booking.");
    return response.json();
}

export async function unlinkBookingActivity(
    tripId: string,
    bookingId: string,
    activityId: string,
    detachBooking = false,
): Promise<void> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/activities/${activityId}${detachBooking ? "?detachBooking=true" : ""}`, {
        method: "DELETE",
    });
    await throwIfApiError(response, "Could not unlink this booking.");
}

export async function dismissBookingOutsideTripWarning(tripId: string, bookingId: string, key: string): Promise<void> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/dismiss-outside-trip-warning`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ key }),
    });
    await throwIfApiError(response, "Could not dismiss this date warning.");
}

export async function dismissBookingActivityUpdateReview(
    tripId: string,
    bookingId: string,
    activityId: string,
    target: "booking" | "activity",
): Promise<void> {
    const response = await apiFetch(
        `${bookingsUrl(tripId)}/${bookingId}/activities/${activityId}/dismiss-${target}-update-review`,
        { method: "POST" },
    );
    await throwIfApiError(response, "Could not dismiss this review.");
}

export async function createBookingExpense(
    tripId: string,
    bookingId: string,
    request: Omit<LegacyExpenseRequest, "plannedCostId"> & {
        paymentUpdate?: ReturnType<typeof bookingExpensePaymentUpdate>;
    },
): Promise<Expense & { booking?: Booking }> {
    const response = await apiFetch(`${bookingsUrl(tripId)}/${bookingId}/expenses`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(request),
    });
    await throwIfApiError(response, "Could not add this booking to expenses.");
    return response.json();
}

export async function linkBookingExpense(
    tripId: string,
    bookingId: string,
    expenseId: string,
    selection: BookingExpenseLinkSelection,
): Promise<Expense & { booking: Booking }> {
    const response = await apiFetch(
        `${bookingsUrl(tripId)}/${bookingId}/expenses/${expenseId}`,
        {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ selection }),
        },
    );
    await throwIfApiError(response, "Could not link this expense.");
    return response.json();
}

export async function unlinkBookingExpense(
    tripId: string,
    bookingId: string,
    expenseId: string,
    detachBooking = false,
): Promise<void> {
    const response = await apiFetch(
        `${bookingsUrl(tripId)}/${bookingId}/expenses/${expenseId}${detachBooking ? "?detachBooking=true" : ""}`,
        { method: "DELETE" },
    );
    await throwIfApiError(response, "Could not unlink this expense.");
}

export async function unlinkBookingPlannedCost(
    tripId: string,
    bookingId: string,
    planId: string,
    detachBooking = false,
): Promise<void> {
    const response = await apiFetch(
        `${bookingsUrl(tripId)}/${bookingId}/planned-costs/${planId}${detachBooking ? "?detachBooking=true" : ""}`,
        { method: "DELETE" },
    );
    await throwIfApiError(response, "Could not unlink this planned cost.");
}

