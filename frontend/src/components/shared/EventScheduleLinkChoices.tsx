import { useState } from "react";
import type { EventScheduleReview } from "../../api/bookingsApi";
import { formatDate } from "../../utils/format";

function formatValue(field: string, value: string | number | null) {
    if (value === null) return field === "Date" ? "Unscheduled" : "Not set";
    if (field === "Date") return formatDate(String(value));
    if (field === "Start time") return String(value).slice(0, 5);
    if (field === "Duration") return `${value} min`;
    return value;
}

export function useEventScheduleLinkChoices() {
    const [review, setReview] = useState<EventScheduleReview | null>(null);
    const [choices, setChoices] = useState<Record<string, boolean>>({});

    function showReview(next: EventScheduleReview | null) {
        setReview(next);
        setChoices({});
    }

    const ready = review?.differences.every(({ field }) => field in choices) ?? true;
    const selection = review ? {
        bookingRevision: review.bookingRevision,
        activityRevision: review.activityRevision,
        useActivityValue: choices,
    } : undefined;

    function render(isPending: boolean) {
        if (!review) return null;
        return (
            <div className="existing-record-link-form">
                <p>Choose the schedule values both entries will use.</p>
                {review.differences.map((difference) => (
                    <fieldset key={difference.field} disabled={isPending}>
                        <legend>{difference.field}</legend>
                        {[false, true].map((useActivity) => (
                            <label key={String(useActivity)} style={{ display: "block" }}>
                                <input
                                    type="radio"
                                    checked={choices[difference.field] === useActivity}
                                    disabled={useActivity && !difference.canUseActivity}
                                    onChange={() => setChoices((current) => ({
                                        ...current,
                                        [difference.field]: useActivity,
                                    }))}
                                />
                                {" "}{useActivity ? "Activity" : "Booking"} · {formatValue(
                                    difference.field,
                                    useActivity ? difference.activity : difference.booking,
                                )}
                            </label>
                        ))}
                    </fieldset>
                ))}
                {ready && (
                    <p>Both entries will use {review.differences.map(({ field, booking, activity }) =>
                        `${field.toLowerCase()}: ${formatValue(field, choices[field] ? activity : booking)}`,
                    ).join(" · ")}.</p>
                )}
            </div>
        );
    }

    return { review, showReview, ready, selection, render };
}
