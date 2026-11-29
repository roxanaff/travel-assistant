// Frontend shapes for trip activities. ItineraryItem is received from the
// API; form values are converted into an API request in utils/itineraryForm.ts.
export type ItineraryItem = {
    id: string;
    tripId: string;
    name: string;
    date: string | null;
    startTime: string | null;
    durationMinutes: number | null;
    openingTime: string | null;
    closingTime: string | null;
    category: string | null;
    cost: number | null;
    location: string | null;
    externalLink: string | null;
    priority: string;
    note: string | null;
    bookingRequired: boolean;
    bookingId: string | null;
    sharesBookingSchedule?: boolean;
    revision?: string;
    bookingRole: "General" | "Outbound" | "Return" | null;
    bookingName: string | null;
    bookingStatus: "Requested" | "Confirmed" | "Cancelled" | null;
    hasPendingDeletedBookingNotice: boolean;
    hasPendingBookingUpdateReview: boolean;
    hasPendingActivityUpdateReview: boolean;
    pendingBookingChangeFields: string | null;
    pendingActivityChangeFields: string | null;
    createdAtUtc: string;
};

export type ItineraryItemForm = {
    name: string;
    date: string;
    startTime: string;
    duration: string;
    openingTime: string;
    closingTime: string;
    category: string;
    cost: string;
    location: string;
    externalLink: string;
    priority: string;
    note: string;
    bookingRequired: boolean;
};

/** Returns a fresh form object so separate create/edit panels never share mutable state. */
export const createEmptyItineraryItemForm = (): ItineraryItemForm => ({
    name: "",
    date: "",
    startTime: "",
    duration: "",
    openingTime: "",
    closingTime: "",
    category: "",
    cost: "",
    location: "",
    externalLink: "",
    priority: "WouldLikeToDo",
    note: "",
    bookingRequired: false,
});
