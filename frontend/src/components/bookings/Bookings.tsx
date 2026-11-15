// Booking feature for one trip: list and edit reservations, and show links
// to itinerary activities. API files send changes to the backend for saving.
import { useCallback, useEffect, useMemo, useRef, useState, type Dispatch, type SetStateAction } from "react";
import { Link, useNavigate } from "react-router-dom";
import {
    createBooking,
    bookingExpensePaymentUpdate,
    createBookingExpense,
    createBookingPlannedCost,
    deleteBooking,
    dismissBookingActivityUpdateReview,
    dismissBookingDeletedLinkNotices,
    dismissBookingOutsideTripWarning,
    getBookings,
    linkBookingActivity,
    linkBookingExpense,
    linkBookingPlannedCost,
    unlinkBookingActivity,
    unlinkBookingExpense,
    unlinkBookingPlannedCost,
    updateBooking,
    setBookingPayment,
    type BookingActivityRole,
    type BookingExpensePaymentSource,
    type BookingExpenseTotalSource,
} from "../../api/bookingsApi";
import {
    createItineraryItem,
    getItineraryItems,
} from "../../api/itineraryApi";
import { deleteExpense, getExpenses } from "../../api/expensesApi";
import { deletePlannedCost, getPlannedCosts } from "../../api/plannedCostsApi";
import type { Booking, BookingCategory, BookingForm } from "../../types/booking";
import { createEmptyBookingForm } from "../../types/booking";
import type { Expense, NewExpenseForm } from "../../types/expense";
import { createEmptyPlannedCostForm, type PlannedCost, type PlannedCostForm } from "../../types/plannedCost";
import { ExpenseFormFields } from "../budget/ExpenseFormFields";
import { PlannedCostFormFields } from "../budget/PlannedCostFormFields";
import { BudgetRecordLink } from "../budget/BudgetRecordLink";
import { localToday } from "../../utils/localToday";
import { subscribeToActivityDeletions } from "../../utils/activityDeletionEvents";
import type { ItineraryItem, ItineraryItemForm } from "../../types/itineraryItem";
import type { Trip } from "../../types/trip";
import { formatDate, formatMoney } from "../../utils/format";
import { normalizeMoneyInput } from "../../utils/numberInput";
import { suggestedBudgetCategory } from "../../utils/bookingBudget";
import { formatLinkChangeFields } from "../../utils/linkChangeNotice";
import {
    bookingToForm,
    createBookingFormFromActivity,
    formatBookingRole,
    getAvailableBookingRoles,
} from "../../utils/bookingActivityLinks";
import {
    createActivityFormFromBooking,
    getItineraryResponseFormErrors,
    itineraryFormToRequest,
    validateItineraryForm,
    type ItineraryFormErrors,
} from "../../utils/itineraryForm";
import { useExpandableCards } from "../../utils/useExpandableCards";
import {
    createCardFocusState,
    useNavigationCardFocus,
} from "../../utils/useNavigationCardFocus";
import { ExpandedCardDetails } from "../shared/ExpandedCardDetails";
import { ConfirmDialog } from "../shared/ConfirmDialog";
import { LegacyLinkedRecordWarning, LinkedRecordWarnings } from "../shared/LinkedRecordWarnings";
import { RelatedRecordReviews } from "../shared/RelatedRecordReviews";
import { useLinkedRecordReviews } from "../../utils/useLinkedRecordReviews";
import { FieldLabel, FormActions, FormSurface } from "../shared/FormPrimitives";
import { FormDiscardDialog } from "../shared/FormDiscardDialog";
import { FormDetailsToggle } from "../shared/FormDetailsToggle";
import { ExpandableCardActions } from "../shared/ExpandableCardActions";
import { InlineMessage } from "../shared/InlineMessage";
import { UndoToast } from "../shared/UndoToast";
import { ExistingRecordLinkForm } from "../shared/ExistingRecordLinkForm";
import { SectionCard } from "../shared/SectionCard";
import { SectionHeader } from "../shared/SectionHeader";
import { StatusPill } from "../shared/StatusPill";
import { ActivityForm } from "../itinerary/ActivityForm";
import { BookingTotalChoice } from "./BookingTotalChoice";
import "./Bookings.css";

type Props = {
    trip: Trip;
    setHasUnsavedForm?: Dispatch<SetStateAction<boolean>>;
    embeddedDraft?: {
        activity: ItineraryItem;
        onCancel: () => void;
        onCreated: (booking: Booking, wasLinked: boolean) => void;
    };
};

type FormErrors = Partial<Record<keyof BookingForm, string>>;

const immediateErrorFields: Array<keyof BookingForm> = [
    "endDate",
    "endTime",
    "totalCost",
    "amountPaid",
    "amountRefunded",
    "returnStartDate",
    "returnEndDate",
    "returnEndTime",
];

const categoryOptions: Array<{ value: BookingCategory; label: string }> = [
    { value: "Accommodation", label: "Accommodation" },
    { value: "Flight", label: "Flight" },
    { value: "RailBusFerry", label: "Rail, bus & ferry" },
    { value: "LocalTransport", label: "Local transport" },
    { value: "CarHire", label: "Car hire" },
    { value: "MuseumAttraction", label: "Museum / attraction" },
    { value: "TourActivity", label: "Tour / activity" },
    { value: "ConcertEvent", label: "Concert / event" },
    { value: "Restaurant", label: "Restaurant" },
    { value: "Other", label: "Other" },
];

const categoryLabels = Object.fromEntries(categoryOptions.map((option) => [option.value, option.label]));
const financialLabels: Record<string, string> = {
    Free: "Free",
    Unpaid: "Unpaid",
    PartiallyPaid: "Partially paid",
    Paid: "Paid",
    Refunded: "Refunded",
};

const paymentFields = (booking?: Booking | void) => booking ? {
    totalCost: booking.totalCost,
    amountPaid: booking.amountPaid,
    amountRefunded: booking.amountRefunded,
    revision: booking.revision,
    financialStatus: booking.financialStatus,
    netCost: booking.netCost,
} : {};

const pairedExpenseForPlan = (plan: PlannedCost, expenses: Expense[]) =>
    expenses.find((expense) =>
        expense.id === plan.expenseId && expense.plannedCostId === plan.id
        && expense.bookingId === null && expense.revision === plan.revision,
    );

const isJourney = (category: BookingForm["category"] | null) =>
    category === "Flight" || category === "RailBusFerry";
const showsLocations = (category: BookingForm["category"]) =>
    category === "Flight" || category === "RailBusFerry" || category === "CarHire";

const labelsFor = (category: BookingForm["category"]) => {
    if (category === "Accommodation") {
        return { start: "Check-in", end: "Check-out", startLocation: "Location", endLocation: "Location" };
    }
    if (category === "Flight" || category === "RailBusFerry") {
        return { start: "Departure", end: "Arrival", startLocation: "From", endLocation: "To" };
    }
    if (category === "LocalTransport") {
        return { start: "Valid from", end: "Valid until", startLocation: "Location", endLocation: "Location" };
    }
    if (category === "CarHire") {
        return { start: "Pick-up", end: "Drop-off", startLocation: "Pick-up location", endLocation: "Drop-off location" };
    }
    return { start: "Start", end: "End", startLocation: "Location", endLocation: "Location" };
};

// Give quick feedback in the form; the backend checks these rules again on save.
const getImmediateErrors = (values: BookingForm): FormErrors => {
    const errors: FormErrors = {};
    const total = values.totalCost === "" ? null : Number(values.totalCost);
    const paid = values.amountPaid === "" ? 0 : Number(values.amountPaid);
    const refunded = values.amountRefunded === "" ? 0 : Number(values.amountRefunded);

    if (values.endDate && values.startDate && values.endDate < values.startDate) {
        errors.endDate = "End cannot be before start.";
    }
    if (
        values.endDate === values.startDate
        && values.endTime
        && values.startTime
        && values.endTime < values.startTime
    ) {
        errors.endTime = "End cannot be before start.";
    }
    if (values.costState === "HasCost") {
        if (total !== null && total <= 0) {
            errors.totalCost = "Enter a positive total cost.";
        }
        if (total !== null && paid > total) {
            errors.amountPaid = "Amount paid cannot exceed the total cost.";
        }
        if (refunded > paid) {
            errors.amountRefunded = "Amount refunded cannot exceed the amount paid.";
        }
        if (refunded > 0 && values.status !== "Cancelled") {
            errors.amountRefunded = "Refunds can be recorded only for a cancelled booking.";
        }
    }
    if (values.returnStartDate && values.startDate && values.returnStartDate < values.startDate) {
        errors.returnStartDate = "Return cannot depart before the outbound journey.";
    }
    if (
        values.returnStartDate === values.startDate
        && values.returnStartTime
        && values.startTime
        && values.returnStartTime < values.startTime
    ) {
        errors.returnStartDate = "Return cannot depart before the outbound journey.";
    }

    const returnEndDate = values.returnEndDate || (values.returnEndTime ? values.returnStartDate : "");
    if (returnEndDate && values.returnStartDate && returnEndDate < values.returnStartDate) {
        errors.returnEndDate = "Return arrival cannot be before return departure.";
    }
    if (
        returnEndDate === values.returnStartDate
        && values.returnEndTime
        && values.returnStartTime
        && values.returnEndTime < values.returnStartTime
    ) {
        errors.returnEndTime = "Return arrival cannot be before return departure.";
    }

    return errors;
};

/** Renders the trip's reservation register and its create/edit workflow. */
export function Bookings({ trip, setHasUnsavedForm, embeddedDraft }: Props) {
    const navigate = useNavigate();
    const initialBookingDraft = embeddedDraft
        ? {
            activityId: embeddedDraft.activity.id,
            form: createBookingFormFromActivity(embeddedDraft.activity),
        }
        : null;
    const [bookings, setLoadedBookings] = useState<Booking[]>([]);
    const bookingsMutationVersion = useRef(0);
    const setBookings = useCallback((update: SetStateAction<Booking[]>) => {
        bookingsMutationVersion.current += 1;
        setLoadedBookings(update);
    }, []);
    const [activities, setActivities] = useState<ItineraryItem[]>([]);
    const linkedReviews = useLinkedRecordReviews(trip.id, "Booking", bookings);
    const {
        isExpanded: isRelatedReviewOpen,
        toggleExpanded: toggleRelatedReview,
    } = useExpandableCards(bookings.map((booking) => booking.id), `trip:${trip.id}:bookings:related-reviews`);
    const [expenses, setExpenses] = useState<Expense[]>([]);
    const [loadedBudgetTripId, setLoadedBudgetTripId] = useState<string | null>(null);
    const [budgetLoadVersion, setBudgetLoadVersion] = useState(0);
    const isBudgetLoading = loadedBudgetTripId !== trip.id;
    const [budgetLoadError, setBudgetLoadError] = useState<string | null>(null);
    const [budgetAction, setBudgetAction] = useState<
        | { bookingId: string; kind: "create" }
        | { bookingId: string; kind: "link"; revision?: string }
        | { bookingId: string; kind: "create-plan"; revision: string; initialDraft: PlannedCostForm }
        | { bookingId: string; kind: "link-plan"; booking: Booking }
        | null
    >(null);
    const [planDraft, setPlanDraft] = useState(createEmptyPlannedCostForm);
    const [availablePlans, setAvailablePlans] = useState<PlannedCost[]>([]);
    const [selectedPlan, setSelectedPlan] = useState<PlannedCost | null>(null);
    const [planTotalSource, setPlanTotalSource] = useState<BookingExpenseTotalSource | null>(null);
    const [isPlanListLoading, setIsPlanListLoading] = useState(false);
    const [planListError, setPlanListError] = useState<string | null>(null);
    const [budgetDraft, setBudgetDraft] = useState<NewExpenseForm>({
        name: "",
        category: "",
        amount: "",
        expenseDate: "",
        plannedCostId: null,
    });
    const [initialBudgetDraft, setInitialBudgetDraft] = useState<NewExpenseForm>({
        name: "",
        category: "",
        amount: "",
        expenseDate: "",
        plannedCostId: null,
    });
    const [selectedExpenseId, setSelectedExpenseId] = useState("");
    const [selectedExpenseRevision, setSelectedExpenseRevision] = useState<string>();
    const [budgetError, setBudgetError] = useState<string | null>(null);
    const [budgetErrorBookingId, setBudgetErrorBookingId] = useState<string | null>(null);
    const [isBudgetPending, setIsBudgetPending] = useState(false);
    const [expensePaymentSource, setExpensePaymentSource] = useState<BookingExpensePaymentSource | null>(null);
    const [expenseTotalSource, setExpenseTotalSource] = useState<BookingExpenseTotalSource | null>(null);
    const [linkedExpensePlanId, setLinkedExpensePlanId] = useState("");
    const [deleteOtherPlan, setDeleteOtherPlan] = useState(false);
    const [linkedExpenseChoice, setLinkedExpenseChoice] = useState("");
    const [deleteOtherExpense, setDeleteOtherExpense] = useState(false);
    const [conflictStep, setConflictStep] = useState(0);
    const [expenseToDelete, setExpenseToDelete] = useState<Expense | null>(null);
    const [pendingBudgetTransition, setPendingBudgetTransition] = useState<(() => void) | null>(null);
    const [isLoading, setIsLoading] = useState(true);
    const [bookingLoadVersion, setBookingLoadVersion] = useState(0);
    const [error, setError] = useState<string | null>(null);
    const [isAdding, setIsAdding] = useState(initialBookingDraft !== null);
    const [editingId, setEditingId] = useState<string | null>(null);
    const [form, setForm] = useState<BookingForm>(
        initialBookingDraft?.form ?? createEmptyBookingForm(),
    );
    const [formErrors, setFormErrors] = useState<FormErrors>({});
    const [formError, setFormError] = useState<string | null>(null);
    const [isSaving, setIsSaving] = useState(false);
    const [isPaymentPending, setIsPaymentPending] = useState(false);
    const paymentPendingRef = useRef(false);
    const [paymentUndo, setPaymentUndo] = useState<{ booking: Booking; previousPaid: number } | null>(null);
    const [isMoreDetailsOpen, setIsMoreDetailsOpen] = useState(false);
    const [costInfo, setCostInfo] = useState<string | null>(null);
    const [relationshipError, setRelationshipError] = useState<{ bookingId: string; message: string } | null>(null);
    const [unlinkingActivityId, setUnlinkingActivityId] = useState<string | null>(null);
    const [linkingBookingId, setLinkingBookingId] = useState<string | null>(null);
    const [selectedActivityId, setSelectedActivityId] = useState("");
    const [selectedActivityRole, setSelectedActivityRole] = useState<BookingActivityRole>("General");
    const [isLinkingActivity, setIsLinkingActivity] = useState(false);
    const [creatingActivityForBookingId, setCreatingActivityForBookingId] = useState<string | null>(null);
    const [newActivity, setNewActivity] = useState<ItineraryItemForm | null>(null);
    const [newActivityRole, setNewActivityRole] = useState<BookingActivityRole>("General");
    const [newActivityErrors, setNewActivityErrors] = useState<ItineraryFormErrors>({});
    const [newActivityError, setNewActivityError] = useState<string | null>(null);
    const [isSavingActivity, setIsSavingActivity] = useState(false);
    const [isActivityMoreDetailsOpen, setIsActivityMoreDetailsOpen] = useState(false);
    const [dismissingDeletedNoticeId, setDismissingDeletedNoticeId] = useState<string | null>(null);
    const [dismissingActivityChangeId, setDismissingActivityChangeId] = useState<string | null>(null);
    const [dismissingDateWarningId, setDismissingDateWarningId] = useState<string | null>(null);
    const [sourceActivityId, setSourceActivityId] = useState<string | null>(
        initialBookingDraft?.activityId ?? null,
    );
    const formRef = useRef<HTMLFormElement>(null);
    const budgetFormRef = useRef<HTMLFormElement>(null);

    useEffect(() => {
        if (!paymentUndo || isPaymentPending) return;
        const timer = window.setTimeout(() => setPaymentUndo(null), 5000);
        return () => window.clearTimeout(timer);
    }, [isPaymentPending, paymentUndo]);

    const savePayment = async (booking: Booking, amountPaid: number, undo = false) => {
        if (paymentPendingRef.current) return;
        paymentPendingRef.current = true;
        setIsPaymentPending(true);
        setError(null);
        try {
            const updated = await setBookingPayment(trip.id, booking, amountPaid);
            // Only payment fields changed; preserve local relationship changes made while saving.
            setBookings(current => current.map(item => item.id === updated.id ? {
                ...item,
                amountPaid: updated.amountPaid,
                revision: updated.revision,
                financialStatus: updated.financialStatus,
                netCost: updated.netCost,
            } : item));
            setPaymentUndo(undo ? null : { booking: updated, previousPaid: booking.amountPaid });
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : "Could not update this booking's payment.");
        } finally {
            paymentPendingRef.current = false;
            setIsPaymentPending(false);
        }
    };

    useEffect(() => {
        setHasUnsavedForm?.(
            isAdding
            || editingId !== null
            || creatingActivityForBookingId !== null
            || budgetAction !== null,
        );
        return () => setHasUnsavedForm?.(false);
    }, [budgetAction, creatingActivityForBookingId, editingId, isAdding, setHasUnsavedForm]);

    useEffect(() => {
        let isCurrent = true;
        let requestVersion = 0;
        const load = async (): Promise<void> => {
            const version = ++requestVersion;
            const mutationVersion = bookingsMutationVersion.current;
            const canApply = () => isCurrent
                && version === requestVersion
                && mutationVersion === bookingsMutationVersion.current;
            try {
                const loadedBookings = await getBookings(trip.id);
                if (!canApply()) return;
                setLoadedBookings(loadedBookings);
                setError(null);
                try {
                    const loadedActivities = await getItineraryItems(trip.id);
                    if (canApply()) setActivities(loadedActivities);
                } catch {
                    if (canApply()) setActivities([]);
                }
            } catch (exception) {
                if (canApply()) {
                    setError(exception instanceof Error ? exception.message : "Could not load bookings.");
                }
            } finally {
                if (isCurrent && version === requestVersion) {
                    if (mutationVersion !== bookingsMutationVersion.current) {
                        // A local save finished while this snapshot was loading; fetch its latest state.
                        void load();
                    } else {
                        setIsLoading(false);
                    }
                }
            }
        };

        void load();
        const unsubscribe = subscribeToActivityDeletions(trip.id, () => void load());
        return () => {
            isCurrent = false;
            unsubscribe();
        };
    }, [trip.id, bookingLoadVersion]);

    useEffect(() => {
        if (!budgetAction) return;
        if (budgetAction.kind === "link-plan" && isPlanListLoading) return;

        const frame = window.requestAnimationFrame(() => {
            const selectLabel = budgetAction.kind === "link-plan" ? "Planned cost" : "Expense";
            const control = budgetAction.kind === "create" || budgetAction.kind === "create-plan"
                ? budgetFormRef.current?.querySelector<HTMLElement>("input")
                : document.querySelector<HTMLElement>(
                    `#booking-${budgetAction.bookingId} select[aria-label="${selectLabel}"]`,
                );
            control?.focus();
        });

        return () => window.cancelAnimationFrame(frame);
    }, [budgetAction, isPlanListLoading]);

    useEffect(() => {
        if (budgetAction?.kind !== "link-plan") return;

        let isCurrent = true;
        void Promise.all([getPlannedCosts(trip.id), getExpenses(trip.id)])
            .then(([plans, loadedExpenses]) => {
                if (isCurrent) {
                    setExpenses(loadedExpenses);
                    setAvailablePlans(plans.filter((plan) =>
                        !plan.bookingId && plan.revision,
                    ));
                }
            })
            .catch((exception: unknown) => {
                if (isCurrent) setPlanListError(exception instanceof Error ? exception.message : "Could not load planned costs.");
            })
            .finally(() => {
                if (isCurrent) setIsPlanListLoading(false);
            });
        return () => { isCurrent = false; };
    }, [budgetAction, trip.id]);

    useEffect(() => {
        let isCurrent = true;
        void getExpenses(trip.id)
            .then((loadedExpenses) => {
                if (!isCurrent) return;
                setExpenses(loadedExpenses);
                setBudgetLoadError(null);
                setLoadedBudgetTripId(trip.id);
            })
            .catch(() => {
                if (isCurrent) {
                    setBudgetLoadError("Could not load linked budget records.");
                    setLoadedBudgetTripId(trip.id);
                }
            });

        return () => {
            isCurrent = false;
        };
    }, [trip.id, budgetLoadVersion]);

    const activeBookings = useMemo(
        () => bookings.filter((booking) => booking.status !== "Cancelled"),
        [bookings],
    );
    const cancelledBookings = useMemo(
        () => bookings.filter((booking) => booking.status === "Cancelled"),
        [bookings],
    );
    const expandableBookingIds = useMemo(
        () => bookings.map((booking) => booking.id),
        [bookings],
    );
    const {
        areAllExpanded: allExpanded,
        expand,
        isExpanded,
        toggleAll,
        toggleExpanded,
    } = useExpandableCards(expandableBookingIds, `trip:${trip.id}:bookings:expanded`);

    const highlightedBookingId = useNavigationCardFocus({
        availableIds: bookings.map((booking) => booking.id),
        elementIdPrefix: "booking",
        expand,
    });

    const updateField = (field: keyof BookingForm, value: string | boolean) => {
        if ((field === "totalCost" || field === "amountPaid" || field === "amountRefunded") && typeof value === "string") {
            const normalized = normalizeMoneyInput(value);
            if (normalized === null) return;
            value = normalized;
        }
        if (field === "amountPaid" && typeof value === "string" && Number(value) > Number(form.totalCost)) {
            setCostInfo("Total cost was updated to match the amount paid.");
        } else if (field === "totalCost" || field === "amountPaid") {
            setCostInfo(null);
        }
        const next = { ...form, [field]: value };
        if (field === "amountPaid" && typeof value === "string" && Number(value) > Number(form.totalCost)) {
            next.totalCost = value;
        }
        if (field === "category" && !isJourney(value as BookingForm["category"])) {
            next.hasReturnJourney = false;
            next.returnStartDate = "";
            next.returnStartTime = "";
            next.returnStartLocation = "";
            next.returnEndDate = "";
            next.returnEndTime = "";
            next.returnEndLocation = "";
        }

        setForm(next);
        const immediateErrors = getImmediateErrors(next);
        setFormErrors((current) => {
            const updated = { ...current };
            immediateErrorFields.forEach((errorField) => {
                updated[errorField] = immediateErrors[errorField];
            });
            updated[field] = immediateErrors[field];
            return updated;
        });
    };

    const validate = (): FormErrors => {
        const errors: FormErrors = {};
        if (!form.name.trim()) errors.name = "Enter a booking name.";
        if (!form.startDate) errors.startDate = "Choose a date.";
        if (form.externalLink && !/^https?:\/\//i.test(form.externalLink.trim())) {
            errors.externalLink = "Enter a full http or https link.";
        }
        if (form.costState === "HasCost" && form.totalCost === "") {
            errors.totalCost = "Enter a positive total cost.";
        }
        if (form.hasReturnJourney && !form.returnStartDate) errors.returnStartDate = "Choose a return departure date.";
        return { ...errors, ...getImmediateErrors(form) };
    };

    const focusFirstError = (errors: FormErrors) => {
        const firstField = Object.keys(errors)[0];
        const detailsFields: Array<keyof BookingForm> = [
            "externalLink",
            "totalCost",
            "amountPaid",
            "amountRefunded",
        ];
        if (detailsFields.includes(firstField as keyof BookingForm)) {
            setIsMoreDetailsOpen(true);
        }
        window.requestAnimationFrame(() => {
            window.requestAnimationFrame(() => {
                const input = formRef.current?.querySelector<HTMLElement>(`[data-booking-field="${firstField}"]`);
                input?.scrollIntoView({ behavior: "smooth", block: "center" });
                input?.focus({ preventScroll: true });
            });
        });
    };

    const validateLink = () => {
        const externalLink = form.externalLink.trim();
        const message = externalLink && !/^https?:\/\//i.test(externalLink)
            ? "Enter a full http or https link."
            : undefined;
        setFormErrors((current) => ({ ...current, externalLink: message }));
    };

    const save = async (event: React.FormEvent<HTMLFormElement>) => {
        event.preventDefault();
        const errors = validate();
        if (Object.keys(errors).length > 0) {
            setFormErrors(errors);
            focusFirstError(errors);
            return;
        }

        setIsSaving(true);
        setFormError(null);
        try {
            const saved = editingId
                ? await updateBooking(trip.id, editingId, form)
                : await createBooking(trip.id, form);
            let savedWithLinks = saved;
            let sourceActivityWasLinked = false;
            if (!editingId && sourceActivityId) {
                const sourceActivity = activities.find(
                    (activity) => activity.id === sourceActivityId,
                );
                try {
                    await linkBookingActivity(
                        trip.id,
                        saved.id,
                        sourceActivityId,
                        "General",
                    );
                    savedWithLinks = {
                        ...saved,
                        activityLinks: [
                            ...saved.activityLinks,
                            {
                                id: sourceActivityId,
                                name: sourceActivity?.name ?? form.name.trim(),
                                date: (sourceActivity?.date ?? form.startDate) || null,
                                startTime: (sourceActivity?.startTime ?? form.startTime) || null,
                                role: "General",
                                hasPendingBookingUpdateReview: false,
                                hasPendingActivityUpdateReview: false,
                                pendingBookingChangeFields: null,
                                pendingActivityChangeFields: null,
                            },
                        ],
                    };
                    sourceActivityWasLinked = true;
                    setActivities((current) => current.map((activity) => activity.id === sourceActivityId
                        ? {
                            ...activity,
                            bookingRequired: true,
                            bookingId: saved.id,
                            bookingRole: "General",
                            bookingName: saved.name,
                            bookingStatus: saved.status,
                        }
                        : activity));
                } catch {
                    // The booking remains valid. The parent keeps the activity unlinked and
                    // presents a recovery message beside the activity after this form closes.
                }
            }
            setBookings((current) => {
                const next = editingId
                    ? current.map((booking) => (booking.id === saved.id ? savedWithLinks : booking))
                    : [...current, savedWithLinks];
                return next.sort(compareBookings);
            });
            embeddedDraft?.onCreated(savedWithLinks, sourceActivityWasLinked);
            expand(saved.id);
            closeForm();
        } catch (exception) {
            setFormError(exception instanceof Error ? exception.message : "Could not save this booking.");
        } finally {
            setIsSaving(false);
        }
    };

    const hasChangedBudgetAction = () => {
        if (budgetAction?.kind === "create") {
            return JSON.stringify(budgetDraft) !== JSON.stringify(initialBudgetDraft);
        }

        if (budgetAction?.kind === "create-plan") {
            return planDraft.name !== budgetAction.initialDraft.name
                || planDraft.category !== budgetAction.initialDraft.category;
        }

        if (budgetAction?.kind === "link-plan") return selectedPlan !== null;

        return budgetAction?.kind === "link" && selectedExpenseId !== "";
    };

    const requestBudgetTransition = (transition: () => void) => {
        if (isBudgetPending) return;

        if (hasChangedBudgetAction()) {
            setPendingBudgetTransition(() => transition);
            return;
        }

        setBudgetAction(null);
        transition();
    };

    const handleRelatedRecordNavigation = (
        event: React.MouseEvent<HTMLAnchorElement>,
        destination: "budget" | "itinerary",
        recordId: string,
    ) => {
        if (isBudgetPending) {
            event.preventDefault();
            return;
        }

        if (!hasChangedBudgetAction()
            || event.button !== 0
            || event.metaKey
            || event.ctrlKey
            || event.shiftKey
            || event.altKey) return;

        event.preventDefault();
        requestBudgetTransition(() => navigate(
            `/trips/${trip.id}/${destination}`,
            { state: createCardFocusState(recordId) },
        ));
    };

    const openBudgetAction = (booking: Booking, kind: "create" | "link" | "create-plan" | "link-plan") => {
        if (isBudgetPending || paymentPendingRef.current) return;
        requestBudgetTransition(() => {
            selectExpenseForLink();
            setPaymentUndo(null);
            if (kind === "create") {
                const draft: NewExpenseForm = {
                    name: booking.name,
                    category: suggestedBudgetCategory(booking.category) ?? "",
                    amount: booking.netCost > 0 ? String(booking.netCost) : "",
                    expenseDate: localToday(),
                    plannedCostId: null,
                };
                setBudgetDraft(draft);
                setInitialBudgetDraft(draft);
            }

            setBudgetErrorBookingId(null);
            if (kind === "create-plan") {
                if (!booking.revision || !booking.totalCost) return;
                const initialDraft: PlannedCostForm = {
                    name: booking.name,
                    category: suggestedBudgetCategory(booking.category) ?? "",
                    amount: String(booking.totalCost),
                };
                setPlanDraft(initialDraft);
                setBudgetAction({ bookingId: booking.id, kind, revision: booking.revision, initialDraft });
            } else if (kind === "link-plan") {
                setSelectedPlan(null);
                setPlanTotalSource(null);
                setAvailablePlans([]);
                setPlanListError(null);
                setIsPlanListLoading(true);
                setBudgetAction({ bookingId: booking.id, kind, booking });
            } else if (kind === "link") {
                setBudgetAction({ bookingId: booking.id, kind, revision: booking.revision });
            } else {
                setBudgetAction({ bookingId: booking.id, kind });
            }
            setCreatingActivityForBookingId(null);
            setNewActivity(null);
            setLinkingBookingId(null);
            expand(booking.id);
        });
    };

    const linkSelectedPlan = async () => {
        if (budgetAction?.kind !== "link-plan" || !selectedPlan?.revision || isBudgetPending) return;
        if (selectedPlan.expenseId || selectedPlan.expenseAdded) {
            await linkSelectedExpense();
            return;
        }
        const { booking } = budgetAction;
        if (!booking.revision) return;

        setIsBudgetPending(true);
        setBudgetError(null);
        try {
            const updated = await linkBookingPlannedCost(trip.id, booking.id, selectedPlan.id, {
                bookingRevision: booking.revision,
                plannedCostRevision: selectedPlan.revision,
                totalSource: planTotalSource,
            });
            finishBookingPlan(updated);
        } catch (exception) {
            setBudgetError(exception instanceof Error ? exception.message : "Could not link this planned cost.");
        } finally {
            setIsBudgetPending(false);
        }
    };

    const finishBookingPlan = (updated: Booking) => {
        setBookings((current) => current.map((booking) => booking.id === updated.id ? updated : booking));
        if (updated.expenseId) {
            setBudgetLoadVersion((version) => version + 1);
        }
        setBudgetAction(null);
    };

    const saveBookingPlan = async (event: React.FormEvent<HTMLFormElement>) => {
        event.preventDefault();
        if (budgetAction?.kind !== "create-plan" || isBudgetPending) return;

        const name = planDraft.name.trim();
        if (name.length > 150) {
            setBudgetError("Planned cost name cannot be longer than 150 characters.");
            return;
        }

        setIsBudgetPending(true);
        setBudgetError(null);
        try {
            const updated = await createBookingPlannedCost(trip.id, budgetAction.bookingId, {
                name,
                category: planDraft.category || null,
                expectedRevision: budgetAction.revision,
            });
            finishBookingPlan(updated);
        } catch (exception) {
            setBudgetError(exception instanceof Error ? exception.message : "Could not add this planned cost.");
        } finally {
            setIsBudgetPending(false);
        }
    };

    const updateBudgetDraft = (field: keyof NewExpenseForm, value: string) => {
        if (field === "amount") {
            const normalized = normalizeMoneyInput(value);
            if (normalized === null) return;
            value = normalized;
        }

        setBudgetDraft((current) => ({ ...current, [field]: value }));
        setBudgetError(null);
    };

    const createBudgetExpense = async (event: React.FormEvent<HTMLFormElement>) => {
        event.preventDefault();
        if (!budgetAction || budgetAction.kind !== "create") return;

        const amount = Number(budgetDraft.amount);
        if (!budgetDraft.amount || !Number.isFinite(amount) || amount <= 0) {
            setBudgetErrorBookingId(budgetAction.bookingId);
            setBudgetError("Enter an amount greater than zero.");
            return;
        }
        if (budgetDraft.name.trim().length > 150) {
            setBudgetErrorBookingId(budgetAction.bookingId);
            setBudgetError("Expense name cannot be longer than 150 characters.");
            return;
        }

        setIsBudgetPending(true);
        setBudgetError(null);
        setBudgetErrorBookingId(budgetAction.bookingId);
        try {
            const booking = bookings.find(item => item.id === budgetAction.bookingId);
            if (!booking) return;
            const created = await createBookingExpense(
                trip.id,
                budgetAction.bookingId,
                {
                    name: budgetDraft.name.trim(),
                    category: budgetDraft.category || null,
                    amount,
                    expenseDate: budgetDraft.expenseDate || null,
                    ...(amount !== booking.netCost ? { paymentUpdate: bookingExpensePaymentUpdate(booking, amount) } : {}),
                },
            );
            setExpenses((current) => [...current.filter((expense) => expense.id !== created.id), created]);
            setBookings((current) => current.map((booking) => (
                booking.id === budgetAction.bookingId
                    ? { ...booking, ...paymentFields(created.booking), expenseId: created.id }
                    : booking
            )));
            setBudgetAction(null);
        } catch (exception) {
            setBudgetError(
                exception instanceof Error
                    ? exception.message
                    : "Could not add this booking to expenses.",
            );
        } finally {
            setIsBudgetPending(false);
        }
    };

    const selectExpenseForLink = (expense?: Expense) => {
        setSelectedExpenseId(expense?.id ?? "");
        setSelectedExpenseRevision(expense?.revision);
        setExpensePaymentSource(null);
        setExpenseTotalSource(null);
        setLinkedExpensePlanId("");
        setDeleteOtherPlan(false);
        setLinkedExpenseChoice("");
        setDeleteOtherExpense(false);
        setConflictStep(0);
        setBudgetError(null);
    };

    const linkSelectedExpense = async () => {
        if (!budgetAction || (budgetAction.kind !== "link" && budgetAction.kind !== "link-plan")
            || isBudgetPending) return;
        const expense = expenses.find((item) => item.id === selectedExpenseId);
        if (!expense || expense.bookingId !== null) return;

        setIsBudgetPending(true);
        setBudgetError(null);
        setBudgetErrorBookingId(budgetAction.bookingId);
        try {
            const booking = bookings.find(item => item.id === budgetAction.bookingId);
            if (!booking) return;
            const bookingRevision = budgetAction.kind === "link-plan"
                ? budgetAction.booking.revision
                : budgetAction.revision;
            const pairChanged = budgetAction.kind === "link-plan"
                && (!selectedPlan || pairedExpenseForPlan(selectedPlan, expenses) !== expense);
            if (!bookingRevision || !selectedExpenseRevision || pairChanged
                || bookingRevision !== booking.revision || selectedExpenseRevision !== expense.revision) {
                setBudgetError("Refresh the booking and expense before linking.");
                return;
            }
            const bookedExpense = expenses.find((item) => item.id === booking.expenseId);
            const updated = await linkBookingExpense(trip.id, booking.id, expense.id, {
                bookingRevision,
                expenseRevision: selectedExpenseRevision,
                paymentSource: expensePaymentSource,
                totalSource: expense.plannedAmount != null && expense.plannedAmount !== booking.totalCost
                    ? expenseTotalSource
                    : null,
                ...(booking.plannedCost && expense.plannedCostId && {
                    duplicatePlans: {
                        bookingPlanId: booking.plannedCost.id,
                        expensePlanId: expense.plannedCostId,
                        linkedPlanId: linkedExpensePlanId,
                        deleteOtherPlan,
                    },
                }),
                ...(bookedExpense?.revision && bookedExpense.id !== expense.id && {
                    duplicateExpenses: {
                        bookingExpenseId: bookedExpense.id,
                        bookingExpenseRevision: bookedExpense.revision,
                        linkedExpenseId: linkedExpenseChoice,
                        deleteOtherExpense,
                    },
                }),
            });
            if (bookedExpense) {
                setLoadedBudgetTripId(null);
                setBudgetLoadVersion((version) => version + 1);
            }
            setExpenses((current) => current.map((item) => item.id === updated.id ? updated : item));
            setBookings((current) => current.map((booking) => (
                booking.id === budgetAction.bookingId
                    ? {
                        ...booking,
                        ...paymentFields(updated.booking),
                        expenseId: updated.id,
                        plannedCost: updated.booking.plannedCost,
                    }
                    : booking
            )));
            setBudgetAction(null);
        } catch (exception) {
            setBudgetError(
                exception instanceof Error ? exception.message : "Could not link this expense.",
            );
        } finally {
            setIsBudgetPending(false);
        }
    };

    const refreshDetachedExpense = (booking: Booking) => {
        if (!booking.expenseId) return;
        setLoadedBudgetTripId(null);
        setBudgetLoadVersion((version) => version + 1);
    };

    const refreshBookingPayment = () => {
        setIsLoading(true);
        setBookingLoadVersion((version) => version + 1);
    };

    const refreshRemovedPlan = (booking: Booking, planId: string) => {
        setBookings((current) => current.map((candidate) =>
            candidate.id === booking.id && candidate.plannedCost?.id === planId
                ? { ...candidate, plannedCost: null }
                : candidate,
        ));
        refreshDetachedExpense(booking);
        refreshBookingPayment();
    };

    const unlinkExpense = async (booking: Booking) => {
        if (!booking.expenseId || isBudgetPending) return;

        setIsBudgetPending(true);
        setBudgetError(null);
        setBudgetErrorBookingId(booking.id);
        try {
            await unlinkBookingExpense(trip.id, booking.id, booking.expenseId);
            refreshDetachedExpense(booking);
            setBookings((current) => current.map((candidate) => (
                candidate.id === booking.id ? { ...candidate, expenseId: null } : candidate
            )));
            refreshBookingPayment();
        } catch (exception) {
            setBudgetError(
                exception instanceof Error ? exception.message : "Could not unlink this expense.",
            );
        } finally {
            setIsBudgetPending(false);
        }
    };

    const confirmExpenseDeletion = async () => {
        if (!expenseToDelete || isBudgetPending) return;

        const expense = expenseToDelete;
        setExpenseToDelete(null);
        setIsBudgetPending(true);
        setBudgetError(null);
        setBudgetErrorBookingId(expense.bookingId);
        try {
            // A 404 means another view already removed it; clear the stale link as well.
            await deleteExpense(trip.id, expense.id);
            setExpenses((current) => current.filter((item) => item.id !== expense.id));
            setBookings((current) => current.map((booking) => (
                booking.expenseId === expense.id
                    ? { ...booking, expenseId: null, hasPendingDeletedExpenseNotice: true }
                    : booking
            )));
            if (expense.bookingId) {
                refreshBookingPayment();
            }
        } catch (exception) {
            setBudgetError(
                exception instanceof Error ? exception.message : "Could not delete this expense.",
            );
        } finally {
            setIsBudgetPending(false);
        }
    };

    const startAdding = () => {
        if (paymentPendingRef.current) return;
        requestBudgetTransition(() => {
            setPaymentUndo(null);
            setEditingId(null);
            setForm(createEmptyBookingForm());
            setFormErrors({});
            setFormError(null);
            setIsMoreDetailsOpen(false);
            setCostInfo(null);
            setSourceActivityId(null);
            embeddedDraft?.onCancel();
            setIsAdding(true);
        });
    };

    const startEditing = (booking: Booking) => {
        if (paymentPendingRef.current) return;
        requestBudgetTransition(() => {
            setPaymentUndo(null);
            setIsAdding(false);
            setEditingId(booking.id);
            setForm(bookingToForm(booking));
            setFormErrors({});
            setFormError(null);
            setIsMoreDetailsOpen(false);
            setCostInfo(null);
            expand(booking.id);
        });
    };

    const toggleBooking = (bookingId: string) => {
        if (budgetAction?.bookingId === bookingId && isExpanded(bookingId)) {
            requestBudgetTransition(() => toggleExpanded(bookingId));
            return;
        }

        toggleExpanded(bookingId);
    };

    const toggleAllBookings = () => {
        if (allExpanded && budgetAction && isExpanded(budgetAction.bookingId)) {
            requestBudgetTransition(toggleAll);
            return;
        }

        toggleAll();
    };

    const closeForm = () => {
        setIsAdding(false);
        setEditingId(null);
        setForm(createEmptyBookingForm());
        setFormErrors({});
        setFormError(null);
        setIsMoreDetailsOpen(false);
        setCostInfo(null);
        setSourceActivityId(null);
    };

    const remove = async (booking: Booking) => {
        const hasLinks = booking.activityLinks.length > 0 || booking.expenseId !== null || Boolean(booking.plannedCost);
        const message = hasLinks
            ? "Delete this booking? Its related activities and budget entries will be kept and unlinked."
            : "Delete this booking?";
        if (!window.confirm(message)) return;

        try {
            await deleteBooking(trip.id, booking.id);
            setBookings((current) => current.filter((item) => item.id !== booking.id));
            setPaymentUndo(current => current?.booking.id === booking.id ? null : current);
            refreshDetachedExpense(booking);
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : "Could not delete this booking.");
        }
    };

    const requestRemove = (booking: Booking) => {
        requestBudgetTransition(() => void remove(booking));
    };

    const dismissDateWarning = async (booking: Booking, key: string) => {
        setDismissingDateWarningId(booking.id);
        try {
            await dismissBookingOutsideTripWarning(trip.id, booking.id, key);
            setBookings(current => current.map(item => item.id === booking.id && item.outsideTripWarning?.key === key
                ? { ...item, dismissedOutsideTripWarningKey: key }
                : item));
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : "Could not dismiss this date warning.");
        } finally {
            setDismissingDateWarningId(null);
        }
    };

    const dismissDeletedLinkNotices = async (bookingId: string) => {
        setDismissingDeletedNoticeId(bookingId);
        try {
            await dismissBookingDeletedLinkNotices(trip.id, bookingId);
            setBookings((current) => current.map((booking) => booking.id === bookingId
                ? {
                    ...booking,
                    hasPendingDeletedActivityNotice: false,
                    hasPendingDeletedExpenseNotice: false,
                }
                : booking));
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : "Could not dismiss this message.");
        } finally {
            setDismissingDeletedNoticeId(null);
        }
    };

    const dismissActivityChangeNotice = async (
        bookingId: string,
        activityId: string,
    ) => {
        setDismissingActivityChangeId(activityId);
        setError(null);
        try {
            await dismissBookingActivityUpdateReview(
                trip.id,
                bookingId,
                activityId,
                "booking",
            );
            setBookings((current) => current.map((booking) => booking.id === bookingId
                ? {
                    ...booking,
                    activityLinks: booking.activityLinks.map((activity) => activity.id === activityId
                        ? {
                            ...activity,
                            hasPendingBookingUpdateReview: false,
                            pendingBookingChangeFields: null,
                        }
                        : activity),
                }
                : booking));
            setActivities((current) => current.map((activity) => activity.id === activityId
                ? {
                    ...activity,
                    hasPendingBookingUpdateReview: false,
                    pendingBookingChangeFields: null,
                }
                : activity));
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : "Could not dismiss this review.");
        } finally {
            setDismissingActivityChangeId(null);
        }
    };

    const unlinkActivity = async (bookingId: string, activityId: string) => {
        setUnlinkingActivityId(activityId);
        setRelationshipError(null);
        try {
            await unlinkBookingActivity(trip.id, bookingId, activityId);
            setBookings((current) => current.map((booking) => booking.id === bookingId
                ? {
                    ...booking,
                    activityLinks: booking.activityLinks.filter((activity) => activity.id !== activityId),
                }
                : booking));
            setActivities((current) => current.map((activity) => activity.id === activityId
                ? {
                    ...activity,
                    bookingId: null,
                    bookingRole: null,
                    bookingName: null,
                    bookingStatus: null,
                }
                : activity));
        } catch (exception) {
            setRelationshipError({
                bookingId,
                message: exception instanceof Error ? exception.message : "Could not unlink this activity.",
            });
        } finally {
            setUnlinkingActivityId(null);
        }
    };

    const startLinkingActivity = (bookingId: string) => {
        requestBudgetTransition(() => {
            setLinkingBookingId(bookingId);
            setSelectedActivityId("");
            setSelectedActivityRole("General");
            setRelationshipError(null);
        });
    };

    const linkSelectedActivity = async (booking: Booking) => {
        const activity = activities.find((candidate) => candidate.id === selectedActivityId);
        if (!activity) return;

        setIsLinkingActivity(true);
        setRelationshipError(null);
        try {
            await linkBookingActivity(
                trip.id,
                booking.id,
                activity.id,
                selectedActivityRole,
            );
            setBookings((current) => current.map((candidate) => candidate.id === booking.id
                ? {
                    ...candidate,
                    activityLinks: [
                        ...candidate.activityLinks.filter((link) => link.id !== activity.id),
                        {
                            id: activity.id,
                            name: activity.name,
                            date: activity.date,
                            startTime: activity.startTime,
                            role: selectedActivityRole,
                            hasPendingBookingUpdateReview: false,
                            hasPendingActivityUpdateReview: false,
                            pendingBookingChangeFields: null,
                            pendingActivityChangeFields: null,
                        },
                    ],
                }
                : candidate));
            setActivities((current) => current.map((candidate) => candidate.id === activity.id
                ? {
                    ...candidate,
                    bookingRequired: true,
                    bookingId: booking.id,
                    bookingRole: selectedActivityRole,
                    bookingName: booking.name,
                    bookingStatus: booking.status,
                }
                : candidate));
            setLinkingBookingId(null);
            setSelectedActivityId("");
        } catch (exception) {
            setRelationshipError({
                bookingId: booking.id,
                message: exception instanceof Error ? exception.message : "Could not link this activity.",
            });
        } finally {
            setIsLinkingActivity(false);
        }
    };

    const startCreatingActivity = (booking: Booking) => {
        requestBudgetTransition(() => {
            const role = getAvailableBookingRoles(booking)[0] ?? "General";
            setCreatingActivityForBookingId(booking.id);
            setNewActivityRole(role);
            setNewActivity(createActivityFormFromBooking(booking, role, trip));
            setNewActivityErrors({});
            setNewActivityError(null);
            setIsActivityMoreDetailsOpen(false);
            setLinkingBookingId(null);
        });
    };

    const cancelCreatingActivity = () => {
        setCreatingActivityForBookingId(null);
        setNewActivity(null);
        setNewActivityErrors({});
        setNewActivityError(null);
        setIsActivityMoreDetailsOpen(false);
    };

    const changeNewActivityRole = (booking: Booking, role: BookingActivityRole) => {
        setNewActivityRole(role);
        setNewActivity(createActivityFormFromBooking(booking, role, trip));
        setNewActivityErrors({});
        setNewActivityError(null);
    };

    const updateNewActivity = (field: keyof ItineraryItemForm, value: string | boolean) => {
        if (field === "cost" && typeof value === "string") {
            const normalized = normalizeMoneyInput(value);
            if (normalized === null) return;
            value = normalized;
        }

        setNewActivity((current) => current ? { ...current, [field]: value } : current);
        setNewActivityErrors((current) => ({ ...current, [field]: undefined }));
    };

    const saveActivityFromBooking = async (
        event: React.FormEvent<HTMLFormElement>,
        booking: Booking,
    ) => {
        event.preventDefault();
        if (!newActivity) return;

        const validationErrors = validateItineraryForm(newActivity, trip);
        if (Object.keys(validationErrors).length > 0) {
            setNewActivityErrors(validationErrors);
            return;
        }

        setIsSavingActivity(true);
        setNewActivityErrors({});
        setNewActivityError(null);
        let created: ItineraryItem | null = null;
        try {
            created = await createItineraryItem(
                trip.id,
                itineraryFormToRequest(
                    {
                        ...newActivity,
                        bookingRequired: true,
                    },
                    trip,
                ),
            );
            await linkBookingActivity(
                trip.id,
                booking.id,
                created.id,
                newActivityRole,
            );
            const linkedCreated = created;

            const linkedActivity: ItineraryItem = {
                ...linkedCreated,
                bookingRequired: true,
                bookingId: booking.id,
                bookingRole: newActivityRole,
                bookingName: booking.name,
                bookingStatus: booking.status,
            };
            setActivities((current) => [...current, linkedActivity]);
            setBookings((current) => current.map((candidate) => candidate.id === booking.id
                ? {
                    ...candidate,
                    activityLinks: [
                        ...candidate.activityLinks,
                        {
                            id: linkedCreated.id,
                            name: linkedCreated.name,
                            date: linkedCreated.date,
                            startTime: linkedCreated.startTime,
                            role: newActivityRole,
                            hasPendingBookingUpdateReview: false,
                            hasPendingActivityUpdateReview: false,
                            pendingBookingChangeFields: null,
                            pendingActivityChangeFields: null,
                        },
                    ],
                }
                : candidate));
            cancelCreatingActivity();
        } catch (exception) {
            const message = exception instanceof Error
                ? exception.message
                : "Could not create this activity.";
            if (created) {
                setActivities((current) => [...current, created as ItineraryItem]);
                setRelationshipError({
                    bookingId: booking.id,
                    message: "The activity was created, but it could not be linked. You can link it from this booking.",
                });
                setCreatingActivityForBookingId(null);
                setNewActivity(null);
                return;
            }

            const responseErrors = getItineraryResponseFormErrors(message);
            if (Object.keys(responseErrors).length > 0) {
                setNewActivityErrors(responseErrors);
            } else {
                setNewActivityError(message);
            }
        } finally {
            setIsSavingActivity(false);
        }
    };

    const renderForm = () => {
        const labels = labelsFor(form.category);
        const hasPositiveCost = form.costState === "HasCost" && Number(form.totalCost) > 0;
        const showRefund = form.status === "Cancelled" && Number(form.amountPaid) > 0;
        const hasJourneyLegs = isJourney(form.category);

        const errorRow = (...fields: Array<keyof BookingForm>) => {
            const message = fields.map((field) => formErrors[field]).find(Boolean);
            return message ? (
                <InlineMessage className="booking-field-message" variant="error">
                    {message}
                </InlineMessage>
            ) : null;
        };

        const outsideTripWarning = (date: string, fieldDescription: string) => {
            const isOutsideTrip = Boolean(
                date &&
                trip.startDate &&
                trip.endDate &&
                (date < trip.startDate || date > trip.endDate),
            );

            return isOutsideTrip ? (
                <InlineMessage className="booking-field-message" variant="warning">
                    The {fieldDescription} is outside the trip dates. You can still save the booking.
                </InlineMessage>
            ) : null;
        };

        return (
            <FormSurface formRef={formRef} className="booking-form" onSubmit={save}>
                <div className="booking-form-grid booking-identity-grid">
                    <label className="booking-name-field">
                        <FieldLabel required>Name</FieldLabel>
                        <input
                            data-booking-field="name"
                            aria-invalid={Boolean(formErrors.name)}
                            value={form.name}
                            maxLength={150}
                            onChange={(event) => updateField("name", event.target.value)}
                        />
                    </label>
                    <label className="booking-category-field">
                        <FieldLabel>Category</FieldLabel>
                        <select
                            value={form.category}
                            onChange={(event) => updateField("category", event.target.value)}
                        >
                            <option value="">Not specified</option>
                            {categoryOptions.map((option) => (
                                <option key={option.value} value={option.value}>{option.label}</option>
                            ))}
                        </select>
                    </label>
                    {errorRow("name")}
                </div>

                <div className="booking-form-grid booking-reference-grid">
                    <label>
                        <FieldLabel>Status</FieldLabel>
                        <select value={form.status} onChange={(event) => updateField("status", event.target.value)}>
                            <option value="">Not specified</option>
                            <option value="Requested">Requested</option>
                            <option value="Confirmed">Confirmed</option>
                            <option value="Cancelled">Cancelled</option>
                        </select>
                    </label>
                    <label>
                        <FieldLabel>Provider</FieldLabel>
                        <input
                            value={form.provider}
                            maxLength={200}
                            placeholder="Hotel, airline, or restaurant"
                            onChange={(event) => updateField("provider", event.target.value)}
                        />
                    </label>
                    <label>
                        <FieldLabel>Confirmation number</FieldLabel>
                        <input
                            value={form.confirmationNumber}
                            maxLength={100}
                            onChange={(event) => updateField("confirmationNumber", event.target.value)}
                        />
                    </label>
                </div>

                {hasJourneyLegs && <h4>Outbound</h4>}
                {showsLocations(form.category) ? (
                    <>
                        <div className="booking-event-row">
                            <FieldLabel required>{labels.start}</FieldLabel>
                            <input
                                data-booking-field="startDate"
                                aria-label={`${labels.start} date`}
                                aria-invalid={Boolean(formErrors.startDate)}
                                type="date"
                                value={form.startDate}
                                onChange={(event) => updateField("startDate", event.target.value)}
                            />
                            <input
                                aria-label={`${labels.start} time`}
                                type="time"
                                value={form.startTime}
                                onChange={(event) => updateField("startTime", event.target.value)}
                            />
                            <input
                                aria-label={labels.startLocation}
                                placeholder={labels.startLocation}
                                value={form.startLocation}
                                onChange={(event) => updateField("startLocation", event.target.value)}
                            />
                        </div>
                        {errorRow("startDate")}
                        {outsideTripWarning(
                            form.startDate,
                            hasJourneyLegs ? "outbound departure" : labels.start.toLowerCase(),
                        )}
                        <div className="booking-event-row">
                            <FieldLabel>{labels.end}</FieldLabel>
                            <input
                                data-booking-field="endDate"
                                aria-label={`${labels.end} date`}
                                aria-invalid={Boolean(formErrors.endDate)}
                                type="date"
                                value={form.endDate}
                                onChange={(event) => updateField("endDate", event.target.value)}
                            />
                            <input
                                data-booking-field="endTime"
                                aria-label={`${labels.end} time`}
                                aria-invalid={Boolean(formErrors.endTime)}
                                type="time"
                                value={form.endTime}
                                onChange={(event) => updateField("endTime", event.target.value)}
                            />
                            <input
                                aria-label={labels.endLocation}
                                placeholder={labels.endLocation}
                                value={form.endLocation}
                                onChange={(event) => updateField("endLocation", event.target.value)}
                            />
                        </div>
                        {errorRow("endDate", "endTime")}
                        {outsideTripWarning(
                            form.endDate,
                            hasJourneyLegs ? "outbound arrival" : labels.end.toLowerCase(),
                        )}
                    </>
                ) : (
                    <>
                        <div className="booking-combined-schedule-row">
                            <div className="booking-datetime-group">
                                <FieldLabel required>{labels.start}</FieldLabel>
                                <input
                                    data-booking-field="startDate"
                                    aria-label={`${labels.start} date`}
                                    aria-invalid={Boolean(formErrors.startDate)}
                                    type="date"
                                    value={form.startDate}
                                    onChange={(event) => updateField("startDate", event.target.value)}
                                />
                                <input
                                    aria-label={`${labels.start} time`}
                                    type="time"
                                    value={form.startTime}
                                    onChange={(event) => updateField("startTime", event.target.value)}
                                />
                            </div>
                            <div className="booking-datetime-group">
                                <FieldLabel>{labels.end}</FieldLabel>
                                <input
                                    data-booking-field="endDate"
                                    aria-label={`${labels.end} date`}
                                    aria-invalid={Boolean(formErrors.endDate)}
                                    type="date"
                                    value={form.endDate}
                                    onChange={(event) => updateField("endDate", event.target.value)}
                                />
                                <input
                                    data-booking-field="endTime"
                                    aria-label={`${labels.end} time`}
                                    aria-invalid={Boolean(formErrors.endTime)}
                                    type="time"
                                    value={form.endTime}
                                    onChange={(event) => updateField("endTime", event.target.value)}
                                />
                            </div>
                        </div>
                        {errorRow("startDate", "endDate", "endTime")}
                        {outsideTripWarning(form.startDate, labels.start.toLowerCase())}
                        {outsideTripWarning(form.endDate, labels.end.toLowerCase())}
                    </>
                )}

                {hasJourneyLegs && (
                    <div className="booking-return-section">
                        <label className="booking-checkbox">
                            <input
                                type="checkbox"
                                checked={form.hasReturnJourney}
                                onChange={(event) => updateField("hasReturnJourney", event.target.checked)}
                            />
                            Add return journey
                        </label>
                        {form.hasReturnJourney && (
                            <>
                                <h4>Return</h4>
                                <div className="booking-event-row">
                                    <FieldLabel required>Departure</FieldLabel>
                                    <input
                                        data-booking-field="returnStartDate"
                                        aria-label="Return departure date"
                                        aria-invalid={Boolean(formErrors.returnStartDate)}
                                        type="date"
                                        value={form.returnStartDate}
                                        onChange={(event) => updateField("returnStartDate", event.target.value)}
                                    />
                                    <input
                                        aria-label="Return departure time"
                                        type="time"
                                        value={form.returnStartTime}
                                        onChange={(event) => updateField("returnStartTime", event.target.value)}
                                    />
                                    <input
                                        aria-label="Return from"
                                        placeholder="From"
                                        value={form.returnStartLocation}
                                        onChange={(event) => updateField("returnStartLocation", event.target.value)}
                                    />
                                </div>
                                {errorRow("returnStartDate")}
                                {outsideTripWarning(form.returnStartDate, "return departure")}
                                <div className="booking-event-row">
                                    <FieldLabel>Arrival</FieldLabel>
                                    <input
                                        data-booking-field="returnEndDate"
                                        aria-label="Return arrival date"
                                        aria-invalid={Boolean(formErrors.returnEndDate)}
                                        type="date"
                                        value={form.returnEndDate}
                                        onChange={(event) => updateField("returnEndDate", event.target.value)}
                                    />
                                    <input
                                        data-booking-field="returnEndTime"
                                        aria-label="Return arrival time"
                                        aria-invalid={Boolean(formErrors.returnEndTime)}
                                        type="time"
                                        value={form.returnEndTime}
                                        onChange={(event) => updateField("returnEndTime", event.target.value)}
                                    />
                                    <input
                                        aria-label="Return to"
                                        placeholder="To"
                                        value={form.returnEndLocation}
                                        onChange={(event) => updateField("returnEndLocation", event.target.value)}
                                    />
                                </div>
                                {errorRow("returnEndDate", "returnEndTime")}
                                {outsideTripWarning(form.returnEndDate, "return arrival")}
                            </>
                        )}
                    </div>
                )}

                <FormDetailsToggle
                    isExpanded={isMoreDetailsOpen}
                    onToggle={() => setIsMoreDetailsOpen((current) => !current)}
                />

                {isMoreDetailsOpen && (
                    <div className="booking-more-details">
                        <div className="booking-form-grid booking-details-grid">
                            {!showsLocations(form.category) && (
                                <label>
                                    <FieldLabel>Location</FieldLabel>
                                    <input value={form.location} onChange={(event) => updateField("location", event.target.value)} />
                                </label>
                            )}
                            <label>
                                <FieldLabel>Link</FieldLabel>
                                <input
                                    data-booking-field="externalLink"
                                    aria-invalid={Boolean(formErrors.externalLink)}
                                    type="url"
                                    value={form.externalLink}
                                    placeholder="Booking page, ticket, or confirmation link"
                                    onChange={(event) => updateField("externalLink", event.target.value)}
                                    onBlur={validateLink}
                                />
                            </label>
                            {errorRow("externalLink")}
                        </div>

                        <div className="booking-money-section">
                            <div className="booking-cost-choice" role="group" aria-label="Cost information">
                                <span className="field-label">Cost</span>
                                <button
                                    className={form.costState === "Free" ? "is-selected" : ""}
                                    type="button"
                                    aria-pressed={form.costState === "Free"}
                                    onClick={() => updateField("costState", form.costState === "Free" ? "NotEntered" : "Free")}
                                >
                                    Free
                                </button>
                                <button
                                    className={form.costState === "HasCost" ? "is-selected" : ""}
                                    type="button"
                                    aria-pressed={form.costState === "HasCost"}
                                    onClick={() => updateField("costState", form.costState === "HasCost" ? "NotEntered" : "HasCost")}
                                >
                                    Has cost
                                </button>
                            </div>
                            {form.costState === "HasCost" && (
                                <div className="booking-form-grid booking-money-grid">
                                    <label>
                                        <FieldLabel required>Total cost ({trip.currency})</FieldLabel>
                                        <input
                                            data-booking-field="totalCost"
                                            aria-invalid={Boolean(formErrors.totalCost)}
                                            inputMode="decimal"
                                            value={form.totalCost}
                                            onChange={(event) => updateField("totalCost", event.target.value)}
                                        />
                                    </label>
                                    {hasPositiveCost && (
                                        <label>
                                            <FieldLabel>Paid ({trip.currency})</FieldLabel>
                                            <input
                                                data-booking-field="amountPaid"
                                                aria-invalid={Boolean(formErrors.amountPaid)}
                                                inputMode="decimal"
                                                value={form.amountPaid}
                                                placeholder="0"
                                                onChange={(event) => updateField("amountPaid", event.target.value)}
                                            />
                                        </label>
                                    )}
                                    {showRefund && (
                                        <label className="booking-checkbox booking-refunded-checkbox">
                                            <input
                                                type="checkbox"
                                                checked={form.isRefunded}
                                                onChange={(event) => {
                                                    updateField("isRefunded", event.target.checked);
                                                    if (event.target.checked && !form.amountRefunded) {
                                                        updateField("amountRefunded", form.amountPaid);
                                                    }
                                                }}
                                            />
                                            Refunded
                                        </label>
                                    )}
                                    {showRefund && form.isRefunded && (
                                        <label>
                                            <FieldLabel>Refunded ({trip.currency})</FieldLabel>
                                            <input
                                                data-booking-field="amountRefunded"
                                                aria-invalid={Boolean(formErrors.amountRefunded)}
                                                inputMode="decimal"
                                                value={form.amountRefunded}
                                                onChange={(event) => updateField("amountRefunded", event.target.value)}
                                            />
                                        </label>
                                    )}
                                </div>
                            )}
                            {form.costState === "HasCost" && errorRow("totalCost", "amountPaid", "amountRefunded")}
                            {form.costState === "HasCost" && costInfo && (
                                <InlineMessage className="booking-field-message" variant="info">
                                    {costInfo}
                                </InlineMessage>
                            )}
                        </div>

                        <label className="booking-notes-field">
                            <FieldLabel>Notes</FieldLabel>
                            <textarea rows={3} value={form.note} maxLength={1000} onChange={(event) => updateField("note", event.target.value)} />
                        </label>
                    </div>
                )}

                {formError && <InlineMessage variant="error">{formError}</InlineMessage>}
                <FormActions>
                    <button className="text-button" type="button" onClick={closeForm}>Cancel</button>
                    <button className="primary-button" type="submit" disabled={isSaving}>
                        {isSaving ? "Saving…" : editingId ? "Save changes" : "Add booking"}
                    </button>
                </FormActions>
            </FormSurface>
        );
    };

    const refreshRelatedRecords = async () => {
        const mutationVersion = bookingsMutationVersion.current;
        const [loadedBookings, loadedActivities, loadedExpenses] = await Promise.all([
            getBookings(trip.id), getItineraryItems(trip.id), getExpenses(trip.id),
        ]);
        if (mutationVersion !== bookingsMutationVersion.current) return;
        setBookings(loadedBookings);
        setActivities(loadedActivities);
        setExpenses(loadedExpenses);
    };

    const renderBooking = (booking: Booking) => {
        if (editingId === booking.id) {
            return <li key={booking.id}>{renderForm()}</li>;
        }

        const linkableActivities = activities.filter((activity) => activity.bookingId === null);
        const outgoingReviews = linkedReviews.outgoingReviews.filter((review) => review.sourceId === booking.id);
        const relatedReviewPanelId = `booking-related-reviews-${booking.id}`;
        const linkedExpense = expenses.find((expense) => expense.id === booking.expenseId);
        const linkedPlan = booking.plannedCost;
        const isCreatingPlan = budgetAction?.bookingId === booking.id && budgetAction.kind === "create-plan";
        const planLink = budgetAction?.bookingId === booking.id && budgetAction.kind === "link-plan"
            ? budgetAction
            : null;
        const canAddExpense = booking.totalCost !== null && booking.totalCost > 0
            && (booking.amountPaid === 0 || booking.netCost > 0);
        const canBringExpenseWithPlan = canAddExpense
            && (booking.expenseId === null || linkedExpense?.sharesBookingPayment);
        const canLinkPlan = booking.revision && !linkedPlan
            && !isBudgetLoading && !budgetLoadError;
        const canAddPlan = canLinkPlan && !linkedExpense?.plannedCostId && (booking.totalCost ?? 0) > 0;
        const originalBookingTotal = planLink?.booking.totalCost ?? null;
        const differentPlanTotal = selectedPlan !== null && originalBookingTotal !== null
            && selectedPlan.amount !== originalBookingTotal;
        const proposedPlanTotal = planTotalSource === "Booking" ? originalBookingTotal : selectedPlan?.amount;
        const planTotalTooLow = proposedPlanTotal != null && proposedPlanTotal < (planLink?.booking.amountPaid ?? 0);
        const canConfirmPlanLink = (!differentPlanTotal || planTotalSource !== null)
            && proposedPlanTotal != null && proposedPlanTotal > 0 && !planTotalTooLow;
        const selectedPlanHasExpense = Boolean(selectedPlan?.expenseId || selectedPlan?.expenseAdded);
        const selectedPairIsEligible = Boolean(selectedPlan && selectedPlanHasExpense
            && canLinkPlan && canBringExpenseWithPlan && pairedExpenseForPlan(selectedPlan, expenses));
        const selectedExpense = expenses.find((expense) => expense.id === selectedExpenseId);
        const expenseConflict = Boolean(linkedExpense && selectedExpense && linkedExpense.id !== selectedExpense.id);
        const chosenExpense = linkedExpenseChoice === linkedExpense?.id ? linkedExpense
            : linkedExpenseChoice === selectedExpense?.id ? selectedExpense : undefined;
        const otherExpense = chosenExpense === linkedExpense ? selectedExpense : linkedExpense;
        const expensePaid = selectedExpense?.paid ?? selectedExpense?.amount ?? 0;
        const expenseRefunded = selectedExpense?.refunded ?? 0;
        const differentPayment = Boolean(selectedExpense
            && (expensePaid !== booking.amountPaid || expenseRefunded !== (booking.amountRefunded ?? 0)));
        const refundBlocksLink = expenseRefunded > 0 && booking.status !== "Cancelled";
        const plannedAmount = selectedExpense?.plannedAmount;
        const duplicatePlans = linkedPlan && selectedExpense?.plannedCostId && plannedAmount != null
            ? [
                { id: linkedPlan.id, name: linkedPlan.name, amount: booking.totalCost },
                { id: selectedExpense.plannedCostId, name: selectedExpense.plannedCostName || "Planned cost", amount: plannedAmount },
            ]
            : null;
        const chosenPlan = duplicatePlans?.find((plan) => plan.id === linkedExpensePlanId);
        const otherPlan = chosenPlan && duplicatePlans?.find((plan) => plan.id !== chosenPlan.id);
        const differentTotal = plannedAmount != null && plannedAmount !== booking.totalCost;
        const linkedPaid = expensePaymentSource === "Expense" ? expensePaid : booking.amountPaid;
        const linkedRefunded = expensePaymentSource === "Expense" ? expenseRefunded : booking.amountRefunded ?? 0;
        const linkedTotal = differentTotal
            ? (expenseTotalSource === "PlannedCost" ? plannedAmount : booking.totalCost)
            : Math.max(booking.totalCost ?? 0, linkedPaid);
        const choicesReady = (!differentTotal || expenseTotalSource !== null)
            && (!differentPayment || expensePaymentSource !== null);
        const paidExceedsTotal = choicesReady && linkedTotal != null && linkedPaid > linkedTotal;
        const canConfirmExpenseLink = !refundBlocksLink && choicesReady && !paidExceedsTotal && linkedPaid > 0
            && (!duplicatePlans || Boolean(chosenPlan)) && (!expenseConflict || Boolean(chosenExpense));
        const conflictSteps = selectedExpense && !refundBlocksLink && (expenseConflict || duplicatePlans)
            ? [
                ...(expenseConflict ? ["expense", "other-expense"] : []),
                ...(duplicatePlans ? ["plan", "other-plan"] : []),
                ...(differentTotal ? ["total"] : []),
                ...(differentPayment ? ["payment"] : []),
                "confirm",
            ]
            : [];
        const currentStep = conflictSteps[conflictStep];
        const isConflictDecision = Boolean(currentStep && currentStep !== "confirm");
        const canContinueConflict = currentStep === "expense" ? Boolean(chosenExpense)
            : currentStep === "plan" ? Boolean(chosenPlan)
            : currentStep === "total" ? expenseTotalSource !== null
            : currentStep === "payment" ? expensePaymentSource !== null
            : true;
        const advanceExpenseLink = (submit: () => Promise<void>) => {
            if (isConflictDecision) {
                if (canContinueConflict) setConflictStep((step) => step + 1);
            } else {
                void submit();
            }
        };
        const linkChanges = choicesReady && !paidExceedsTotal && selectedExpense
            ? ([
                ["Booking total", booking.totalCost, linkedTotal],
                ["Planned cost", chosenPlan?.amount ?? plannedAmount ?? linkedTotal, linkedTotal],
                ["Booking paid", booking.amountPaid, linkedPaid],
                ["Booking refunded", booking.amountRefunded ?? 0, linkedRefunded],
                ["Expense paid", chosenExpense && chosenExpense === linkedExpense ? booking.amountPaid : expensePaid, linkedPaid],
                ["Expense refunded", chosenExpense && chosenExpense === linkedExpense ? booking.amountRefunded ?? 0 : expenseRefunded, linkedRefunded],
            ] as const).filter(([, before, after]) => before !== after)
            : [];
        const expenseLinkDecisions = budgetAction?.bookingId === booking.id
            && (budgetAction.kind === "link" || selectedPairIsEligible) && (
            <>
                {refundBlocksLink && (
                    <InlineMessage variant="warning">
                        Only a cancelled booking can link to an expense with a refund.
                    </InlineMessage>
                )}
                {currentStep === "expense" && linkedExpense && selectedExpense && (
                    <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                        <legend>Which expense should stay linked?</legend>
                        {[linkedExpense, selectedExpense].map((expense) => (
                            <label key={expense.id}>
                                <input
                                    type="radio"
                                    name={`linked-expense-${booking.id}`}
                                    checked={linkedExpenseChoice === expense.id}
                                    onChange={() => {
                                        setLinkedExpenseChoice(expense.id);
                                        setDeleteOtherExpense(false);
                                    }}
                                />
                                {expense.name} · {formatMoney(expense.amount, trip.currency, 2)}
                                {expense.expenseDate && ` · ${formatDate(expense.expenseDate)}`}
                            </label>
                        ))}
                    </fieldset>
                )}
                {currentStep === "other-expense" && otherExpense && (
                    <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                        <legend>What should happen to “{otherExpense.name}”?</legend>
                        <label>
                            <input
                                type="radio"
                                name={`other-expense-${booking.id}`}
                                checked={!deleteOtherExpense}
                                onChange={() => setDeleteOtherExpense(false)}
                            />
                            Keep separately
                        </label>
                        <label>
                            <input
                                type="radio"
                                name={`other-expense-${booking.id}`}
                                checked={deleteOtherExpense}
                                onChange={() => setDeleteOtherExpense(true)}
                            />
                            Delete “{otherExpense.name}”
                        </label>
                    </fieldset>
                )}
                {duplicatePlans && currentStep === "plan" && (
                    <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                        <legend>Which planned cost should stay linked?</legend>
                        {duplicatePlans.map((plan, index) => (
                            <label key={plan.id}>
                                <input
                                    type="radio"
                                    name={`linked-plan-${booking.id}`}
                                    checked={linkedExpensePlanId === plan.id}
                                    onChange={() => {
                                        setLinkedExpensePlanId(plan.id);
                                        setDeleteOtherPlan(false);
                                    }}
                                />
                                {index === 0 ? "Booking" : "Expense"}
                                {" · "}{plan.name} · {formatMoney(plan.amount, trip.currency, 2)}
                            </label>
                        ))}
                    </fieldset>
                )}
                {otherPlan && currentStep === "other-plan" && (
                    <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                        <legend>What should happen to the other planned cost, “{otherPlan.name}”?</legend>
                        <label>
                            <input
                                type="radio"
                                name={`other-plan-${booking.id}`}
                                checked={!deleteOtherPlan}
                                onChange={() => setDeleteOtherPlan(false)}
                            />
                            Unlink “{otherPlan.name}”
                        </label>
                        <label>
                            <input
                                type="radio"
                                name={`other-plan-${booking.id}`}
                                checked={deleteOtherPlan}
                                onChange={() => setDeleteOtherPlan(true)}
                            />
                            Delete “{otherPlan.name}”
                        </label>
                    </fieldset>
                )}
                {differentTotal && plannedAmount != null && !refundBlocksLink && (!currentStep || currentStep === "total") && (
                    <BookingTotalChoice
                        name={`expense-total-${booking.id}`}
                        bookingTotal={booking.totalCost}
                        plannedTotal={plannedAmount}
                        currency={trip.currency}
                        source={expenseTotalSource}
                        disabled={isBudgetPending}
                        onChange={setExpenseTotalSource}
                    />
                )}
                {differentPayment && !refundBlocksLink && (!currentStep || currentStep === "payment") && (
                    <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                        <legend>Which payment should the booking and expense use?</legend>
                        <label>
                            <input
                                type="radio"
                                name={`expense-payment-${booking.id}`}
                                checked={expensePaymentSource === "Booking"}
                                disabled={booking.amountPaid <= 0}
                                onChange={() => setExpensePaymentSource("Booking")}
                            />
                            Booking · Paid {formatMoney(booking.amountPaid, trip.currency, 2)}
                            {Boolean(booking.amountRefunded) &&
                                ` · Refunded ${formatMoney(booking.amountRefunded, trip.currency, 2)}`}
                        </label>
                        <label>
                            <input
                                type="radio"
                                name={`expense-payment-${booking.id}`}
                                checked={expensePaymentSource === "Expense"}
                                onChange={() => setExpensePaymentSource("Expense")}
                            />
                            Expense · Paid {formatMoney(expensePaid, trip.currency, 2)}
                            {expenseRefunded > 0 && ` · Refunded ${formatMoney(expenseRefunded, trip.currency, 2)}`}
                        </label>
                        {booking.amountPaid <= 0 && (
                            <small>An expense needs a recorded payment.</small>
                        )}
                    </fieldset>
                )}
                {paidExceedsTotal && !refundBlocksLink && (!currentStep || currentStep === "confirm") && (
                    <InlineMessage variant="warning">
                        Choose a total cost that covers the amount paid.
                    </InlineMessage>
                )}
                {!refundBlocksLink && (currentStep === "confirm" || (!currentStep && linkChanges.length > 0)) && (
                    <div className="booking-expense-payment-offer">
                        <strong>Changes when linked</strong>
                        {currentStep === "confirm" && (
                            <>
                                {chosenExpense && otherExpense && (
                                    <span>Link “{chosenExpense.name}”. {deleteOtherExpense ? "Delete" : "Keep separately"} “{otherExpense.name}”.</span>
                                )}
                                {chosenPlan && otherPlan && (
                                    <span>Link “{chosenPlan.name}”. {deleteOtherPlan ? "Delete" : "Unlink"} “{otherPlan.name}”.</span>
                                )}
                                {!duplicatePlans && selectedExpense?.plannedCostName && (
                                    <span>Link planned cost “{selectedExpense.plannedCostName}”.</span>
                                )}
                            </>
                        )}
                        {linkChanges.map(([label, before, after]) => (
                            <span key={label}>
                                {label} {formatMoney(before, trip.currency, 2)}
                                {" → "}{formatMoney(after, trip.currency, 2)}
                            </span>
                        ))}
                    </div>
                )}
            </>
        );
        const proposedExpenseAmount = Number(budgetDraft.amount);
        const proposedPaid = Math.round((proposedExpenseAmount + (booking.amountRefunded ?? 0)) * 100) / 100;
        const proposedTotal = Math.max(booking.totalCost ?? 0, proposedPaid);
        const paymentChanges = Number.isFinite(proposedExpenseAmount) && proposedExpenseAmount > 0
            && proposedExpenseAmount !== booking.netCost;
        const paymentOffer = paymentChanges ? (
            <div className="booking-expense-payment-offer">
                <strong>Update the booking payment?</strong>
                <span>
                    Paid {formatMoney(booking.amountPaid, trip.currency)} → {formatMoney(proposedPaid, trip.currency)}
                    {` · Total cost ${formatMoney(booking.totalCost, trip.currency)}`}
                    {proposedTotal !== booking.totalCost && ` → ${formatMoney(proposedTotal, trip.currency)}`}
                </span>
                <small>This sets the recorded payment total; it does not add another payment.</small>
            </div>
        ) : null;
        const unlinkedExpenses = expenses.filter((expense) => expense.bookingId === null);
        const hasAdditionalDetails = true;
        const newActivitySourceDate = newActivityRole === "Return"
            ? booking.returnStartDate
            : booking.startDate;
        const newActivityDateIsOutsideTrip = Boolean(
            newActivitySourceDate
            && trip.startDate
            && trip.endDate
            && (newActivitySourceDate < trip.startDate || newActivitySourceDate > trip.endDate),
        );
        const expanded = isExpanded(booking.id);
        const outbound = formatBookingPeriod(
            booking.startDate,
            booking.startTime,
            booking.endDate,
            booking.endTime,
        );
        const outboundLocation = formatLocationRoute(
            booking.location ?? booking.startLocation,
            booking.endLocation,
        );
        const returnJourney = booking.returnStartDate
            ? formatBookingPeriod(
                booking.returnStartDate,
                booking.returnStartTime,
                booking.returnEndDate,
                booking.returnEndTime,
            )
            : null;
        const returnLocation = formatLocationRoute(
            booking.returnStartLocation,
            booking.returnEndLocation,
        );
        const activityGroups = isJourney(booking.category)
            ? [
                {
                    label: "Outbound activities",
                    links: booking.activityLinks.filter((activity) => activity.role === "Outbound"),
                },
                {
                    label: "Return activities",
                    links: booking.activityLinks.filter((activity) => activity.role === "Return"),
                },
                {
                    label: "Other activities",
                    links: booking.activityLinks.filter((activity) => (
                        activity.role === "General" || activity.role === null
                    )),
                },
            ].filter((group) => group.links.length > 0)
            : [{ label: "Activities", links: booking.activityLinks }];

        const renderRelatedActivity = (activity: Booking["activityLinks"][number]) => {
            return (
                <div className="booking-related-activity-entry" key={activity.id}>
                    <div className="booking-related-activity">
                        <Link
                            className="internal-record-link"
                            to={`/trips/${trip.id}/itinerary`}
                            state={createCardFocusState(activity.id)}
                            onClick={(event) => handleRelatedRecordNavigation(
                                event,
                                "itinerary",
                                activity.id,
                            )}
                        >
                            {activity.name}
                        </Link>
                        <button
                            className="text-button"
                            type="button"
                            disabled={unlinkingActivityId === activity.id}
                            onClick={() => void unlinkActivity(booking.id, activity.id)}
                        >
                            Unlink
                        </button>
                    </div>
                </div>
            );
        };

        return (
            <li
                id={`booking-${booking.id}`}
                className={`item-card booking-card${booking.status === "Cancelled" ? " booking-card-cancelled" : ""}${highlightedBookingId === booking.id ? " booking-card-highlighted" : ""}`}
                key={booking.id}
            >
                <div className="booking-card-header">
                    <div
                        className={hasAdditionalDetails ? "booking-card-main booking-card-main-expandable" : "booking-card-main"}
                        role={hasAdditionalDetails ? "button" : undefined}
                        tabIndex={hasAdditionalDetails ? 0 : undefined}
                        aria-expanded={hasAdditionalDetails ? expanded : undefined}
                        onClick={hasAdditionalDetails ? () => toggleBooking(booking.id) : undefined}
                        onKeyDown={hasAdditionalDetails ? (event) => {
                            if (event.key === "Enter" || event.key === " ") {
                                event.preventDefault();
                                toggleBooking(booking.id);
                            }
                        } : undefined}
                    >
                        <strong className="booking-card-name">{booking.name}</strong>
                        <div className={`booking-summary-details${returnJourney ? " booking-summary-round-trip" : ""}`}>
                            <div className="booking-journey-summary">
                                {returnJourney && <strong>Outbound</strong>}
                                <span>{outbound}</span>
                                {outboundLocation && <span>{outboundLocation}</span>}
                            </div>
                            {returnJourney && (
                                <div className="booking-journey-summary">
                                    <strong>Return</strong>
                                    <span>{returnJourney}</span>
                                    {returnLocation && <span>{returnLocation}</span>}
                                </div>
                            )}
                        </div>
                    </div>
                    <div className="booking-card-price">
                        {booking.status !== "Cancelled" && booking.totalCost !== null && booking.totalCost > 0 && (
                            <strong>
                                {booking.amountPaid < booking.totalCost
                                    ? `${formatMoney(booking.amountPaid, trip.currency)} / ${formatMoney(booking.totalCost, trip.currency)}`
                                    : formatMoney(booking.totalCost, trip.currency)}
                            </strong>
                        )}
                    </div>
                    <div className="booking-statuses">
                        {booking.status && (
                            <StatusPill className="booking-status-pill">{booking.status}</StatusPill>
                        )}
                        {booking.financialStatus && (
                            <StatusPill className="booking-financial-status-pill">
                                {financialLabels[booking.financialStatus]}
                            </StatusPill>
                        )}
                    </div>
                    <ExpandableCardActions
                        itemName={booking.name}
                        disabled={isPaymentPending}
                        hasAdditionalDetails={hasAdditionalDetails}
                        isExpanded={expanded}
                        onToggle={() => toggleBooking(booking.id)}
                        onEdit={() => startEditing(booking)}
                        onDelete={() => requestRemove(booking)}
                    />
                </div>
                {booking.outsideTripWarning && booking.outsideTripWarning.key !== booking.dismissedOutsideTripWarningKey && (
                    <InlineMessage
                        className="booking-deleted-link-notice"
                        variant="warning"
                        dismissLabel={`Dismiss outside-trip dates for ${booking.name}`}
                        isDismissDisabled={dismissingDateWarningId === booking.id}
                        onDismiss={() => void dismissDateWarning(booking, booking.outsideTripWarning!.key)}
                    >
                        Outside trip dates: {booking.outsideTripWarning.dates.map(({ field, date }) => {
                            const labels = labelsFor(booking.category ?? "");
                            const label = field === "ReturnStartDate" ? "Return departure"
                                : field === "ReturnEndDate" ? "Return arrival"
                                : field === "StartDate" ? `${returnJourney ? "Outbound " : ""}${labels.start.toLowerCase()}`
                                : `${returnJourney ? "Outbound " : ""}${labels.end.toLowerCase()}`;
                            return `${label} ${formatDate(date)}`;
                        }).join(" · ")}.
                    </InlineMessage>
                )}
                <LinkedRecordWarnings
                    tripId={trip.id}
                    currency={trip.currency}
                    reviews={linkedReviews.reviews.filter((review) => review.targetId === booking.id)}
                    disabled={isSaving || isBudgetPending || isPaymentPending || budgetAction !== null}
                    onResolved={refreshRelatedRecords}
                />
                <RelatedRecordReviews
                    tripId={trip.id}
                    currency={trip.currency}
                    recordName={booking.name}
                    panelId={relatedReviewPanelId}
                    reviews={outgoingReviews}
                    isExpanded={isRelatedReviewOpen(booking.id)}
                    onToggle={() => toggleRelatedReview(booking.id)}
                    disabled={isSaving || isBudgetPending || isPaymentPending || budgetAction !== null
                        || creatingActivityForBookingId !== null || linkingBookingId !== null}
                    onResolved={refreshRelatedRecords}
                />
                {booking.activityLinks.filter((activity) => linkedReviews.loaded && activity.hasPendingBookingUpdateReview
                    && !linkedReviews.reviews.some((review) => review.targetId === booking.id && review.sourceId === activity.id)).map((activity) => {
                    return (
                        <LegacyLinkedRecordWarning
                            key={activity.id}
                            label={`Keep changes from ${activity.name} as is`}
                            disabled={dismissingActivityChangeId === activity.id}
                            onKeep={() => void dismissActivityChangeNotice(booking.id, activity.id)}
                        >
                            Activity “{activity.name}”{activity.role && activity.role !== "General"
                                ? ` (${formatBookingRole(activity.role)})`
                                : ""}: {formatLinkChangeFields(activity.pendingBookingChangeFields)} changed.
                        </LegacyLinkedRecordWarning>
                    );
                })}
                {(booking.hasPendingDeletedActivityNotice
                    || booking.hasPendingDeletedExpenseNotice) && (
                    <InlineMessage
                        className="booking-deleted-link-notice"
                        variant="warning"
                        dismissLabel="Dismiss deleted linked record message"
                        isDismissDisabled={dismissingDeletedNoticeId === booking.id}
                        onDismiss={() => void dismissDeletedLinkNotices(booking.id)}
                    >
                        {getDeletedLinkNotice(booking)}
                    </InlineMessage>
                )}
                {hasAdditionalDetails && expanded && (
                    <ExpandedCardDetails className="booking-expanded-details aligned-card-details">
                        <div className="booking-detail-grid">
                            {booking.provider && (
                                <p className="aligned-detail-row">
                                    <strong>Provider</strong>
                                    <span>{booking.provider}</span>
                                </p>
                            )}
                            {booking.confirmationNumber && (
                                <p className="aligned-detail-row">
                                    <strong>Confirmation number</strong>
                                    <span>{booking.confirmationNumber}</span>
                                </p>
                            )}
                            {booking.category && (
                                <p className="aligned-detail-row">
                                    <strong>Category</strong>
                                    <span>{categoryLabels[booking.category]}</span>
                                </p>
                            )}
                            {booking.status === "Cancelled" && booking.totalCost !== null && booking.totalCost > 0 && (
                                <p className="aligned-detail-row">
                                    <strong>Total cost</strong>
                                    <span>{formatMoney(booking.totalCost, trip.currency)}</span>
                                </p>
                            )}
                            {booking.totalCost !== null && booking.totalCost > 0 && (
                                <p className="aligned-detail-row">
                                    <strong>Paid</strong>
                                    <span className="booking-payment-actions">
                                        {formatMoney(booking.amountPaid, trip.currency)}
                                        {booking.status !== "Cancelled" && booking.amountPaid < booking.totalCost && (
                                            <button className="text-button" type="button"
                                                disabled={isPaymentPending || isSaving || editingId !== null || isAdding || budgetAction !== null}
                                                onClick={() => void savePayment(booking, booking.totalCost!)}>
                                                Mark as paid
                                            </button>
                                        )}
                                    </span>
                                </p>
                            )}
                            {booking.amountRefunded !== null && (
                                <p className="aligned-detail-row">
                                    <strong>Refunded</strong>
                                    <span>
                                        {formatMoney(booking.amountRefunded, trip.currency)}
                                        {` · Net cost ${formatMoney(booking.netCost, trip.currency)}`}
                                    </span>
                                </p>
                            )}
                        </div>
                        {booking.externalLink && (
                            <p className="aligned-detail-row">
                                <strong>Link</strong>
                                <a href={booking.externalLink} target="_blank" rel="noreferrer">
                                    {booking.externalLink}
                                </a>
                            </p>
                        )}
                        <section className="booking-related-activities">
                            <div className="booking-related-activity-list">
                                {booking.activityLinks.length > 0 && (
                                    <div className="booking-related-activity-links">
                                        {activityGroups.map((group) => (
                                            <section className="booking-activity-group" key={group.label ?? "activities"}>
                                                <strong>{group.label}</strong>
                                                <div className="booking-activity-group-items">
                                                    {group.links.map(renderRelatedActivity)}
                                                </div>
                                            </section>
                                        ))}
                                    </div>
                                )}
                                {linkingBookingId === booking.id ? (
                                    <ExistingRecordLinkForm
                                        ariaLabel="Activity"
                                        value={selectedActivityId}
                                        options={linkableActivities.map((activity) => ({
                                            value: activity.id,
                                            label: activity.name,
                                        }))}
                                        onChange={setSelectedActivityId}
                                        placeholder="Select an activity"
                                        actionLabel="Link activity"
                                        pendingActionLabel="Linking…"
                                        isPending={isLinkingActivity}
                                        onSubmit={() => void linkSelectedActivity(booking)}
                                        onCancel={() => setLinkingBookingId(null)}
                                        secondarySelect={getAvailableBookingRoles(booking).length > 1 ? {
                                            ariaLabel: "Journey part",
                                            value: selectedActivityRole,
                                            options: getAvailableBookingRoles(booking).map((role) => ({
                                                value: role,
                                                label: formatBookingRole(role),
                                            })),
                                            onChange: (value) => setSelectedActivityRole(
                                                value as BookingActivityRole,
                                            ),
                                        } : undefined}
                                    />
                                ) : creatingActivityForBookingId !== booking.id && (
                                    <div className="booking-activity-actions">
                                        {linkableActivities.length > 0 && (
                                            <button
                                                className="text-button booking-link-activity-button"
                                                type="button"
                                                onClick={() => startLinkingActivity(booking.id)}
                                            >
                                                Link existing activity
                                            </button>
                                        )}
                                        <button
                                            className="text-button booking-link-activity-button"
                                            type="button"
                                            onClick={() => startCreatingActivity(booking)}
                                        >
                                            Add new activity
                                        </button>
                                    </div>
                                )}
                            </div>
                            {relationshipError?.bookingId === booking.id && (
                                <InlineMessage variant="error">{relationshipError.message}</InlineMessage>
                            )}
                        </section>
                        {creatingActivityForBookingId === booking.id && newActivity && (
                            <div className="booking-create-activity">
                                {getAvailableBookingRoles(booking).length > 1 && (
                                    <label className="booking-create-activity-role">
                                        <span className="field-label">Journey part</span>
                                        <select
                                            className="form-control"
                                            value={newActivityRole}
                                            onChange={(event) => changeNewActivityRole(
                                                booking,
                                                event.target.value as BookingActivityRole,
                                            )}
                                        >
                                            {getAvailableBookingRoles(booking).map((role) => (
                                                <option key={role} value={role}>
                                                    {formatBookingRole(role)}
                                                </option>
                                            ))}
                                        </select>
                                    </label>
                                )}
                                {newActivityDateIsOutsideTrip && (
                                    <InlineMessage variant="warning">
                                        The booking date is outside this trip, so the activity will start unscheduled.
                                    </InlineMessage>
                                )}
                                <ActivityForm
                                    trip={trip}
                                    value={newActivity}
                                    errors={newActivityErrors}
                                    generalError={newActivityError}
                                    isSaving={isSavingActivity}
                                    isBookingRequiredLocked
                                    isMoreDetailsOpen={isActivityMoreDetailsOpen}
                                    onChange={updateNewActivity}
                                    onToggleMoreDetails={() => setIsActivityMoreDetailsOpen((current) => !current)}
                                    onCancel={cancelCreatingActivity}
                                    onSubmit={(event) => void saveActivityFromBooking(event, booking)}
                                />
                                </div>
                        )}
                        {(canAddExpense || booking.expenseId !== null) && (
                            <section
                                className="booking-related-budget"
                                aria-label={`Expenses for ${booking.name}`}
                                onKeyDown={(event) => {
                                    if (event.key === "Escape" && budgetAction?.bookingId === booking.id) {
                                        event.preventDefault();
                                        requestBudgetTransition(() => {});
                                    }
                                }}
                            >
                                {booking.expenseId && <strong>Expense</strong>}
                                {isBudgetLoading && (
                                    <p className="detail-message">Loading expenses…</p>
                                )}
                                {!isBudgetLoading && budgetLoadError && (
                                    <InlineMessage variant="error">{budgetLoadError}</InlineMessage>
                                )}
                                {!isBudgetLoading && !budgetLoadError && booking.expenseId && (
                                    <div className="booking-budget-record">
                                        {linkedExpense ? (
                                            <>
                                                <Link
                                                    className="internal-record-link"
                                                    to={`/trips/${trip.id}/budget`}
                                                    state={createCardFocusState(linkedExpense.id)}
                                                    onClick={(event) => handleRelatedRecordNavigation(
                                                        event,
                                                        "budget",
                                                        linkedExpense.id,
                                                    )}
                                                >
                                                    {linkedExpense.name}
                                                </Link>
                                                <span>
                                                    {formatMoney(
                                                        linkedExpense.sharesBookingPayment ? booking.netCost : linkedExpense.amount,
                                                        trip.currency,
                                                    )}
                                                </span>
                                            </>
                                        ) : (
                                            <span>Linked expense</span>
                                        )}
                                        <button
                                            className="text-button"
                                            type="button"
                                            disabled={isBudgetPending}
                                            onClick={() => void unlinkExpense(booking)}
                                        >
                                            Unlink
                                        </button>
                                        {linkedExpense && (
                                            <button
                                                className="text-button"
                                                type="button"
                                                disabled={isBudgetPending}
                                                onClick={() => setExpenseToDelete(linkedExpense)}
                                            >
                                                Delete
                                            </button>
                                        )}
                                    </div>
                                )}
                                {!isBudgetLoading && !budgetLoadError && canAddExpense
                                    && booking.expenseId === null
                                    && creatingActivityForBookingId === null
                                    && linkingBookingId === null && (
                                        <div className="booking-budget-actions">
                                            {unlinkedExpenses.length > 0 && (
                                                <button
                                                    className="text-button"
                                                    type="button"
                                                    disabled={isBudgetPending || isPaymentPending || isLoading}
                                                    onClick={() => openBudgetAction(booking, "link")}
                                                >
                                                    Link existing expense
                                                </button>
                                            )}
                                            <button
                                                className="text-button"
                                                type="button"
                                                disabled={isBudgetPending || isPaymentPending}
                                                onClick={() => openBudgetAction(booking, "create")}
                                            >
                                                Add new expense
                                            </button>
                                        </div>
                                    )}
                                {budgetAction?.bookingId === booking.id && budgetAction.kind === "create" && (
                                    <FormSurface
                                        formRef={budgetFormRef}
                                        className="booking-budget-form"
                                        onSubmit={(event) => void createBudgetExpense(event)}
                                    >
                                        <p>Review the expense before recording your spending.</p>
                                        <ExpenseFormFields
                                            value={budgetDraft}
                                            currency={trip.currency}
                                            amountLabel={booking.amountRefunded ? "Net spending" : undefined}
                                            onChange={updateBudgetDraft}
                                        />
                                        {paymentOffer}
                                        <FormActions>
                                            <button
                                                className="text-button"
                                                type="button"
                                                disabled={isBudgetPending}
                                                onClick={() => requestBudgetTransition(() => {})}
                                            >
                                                Cancel
                                            </button>
                                            <button className="primary-button" type="submit" disabled={isBudgetPending}>
                                                {isBudgetPending ? "Saving…" : paymentChanges
                                                    ? "Update payment and add expense"
                                                    : "Add expense"}
                                            </button>
                                        </FormActions>
                                    </FormSurface>
                                )}
                                {budgetAction?.bookingId === booking.id && budgetAction.kind === "link" && (
                                    <ExistingRecordLinkForm
                                        ariaLabel="Expense"
                                        value={selectedExpenseId}
                                        options={unlinkedExpenses.map((expense) => ({
                                            value: expense.id,
                                            label: `${expense.name} · ${formatMoney(expense.amount, trip.currency)}`,
                                        }))}
                                        onChange={(value) => selectExpenseForLink(unlinkedExpenses.find((expense) => expense.id === value))}
                                        placeholder="Select an expense"
                                        actionLabel={isConflictDecision ? "Next" : "Link expense"}
                                        pendingActionLabel="Linking…"
                                        isPending={isBudgetPending}
                                        canSubmit={isConflictDecision ? canContinueConflict : canConfirmExpenseLink}
                                        onSubmit={() => advanceExpenseLink(linkSelectedExpense)}
                                        onBack={conflictStep > 0 ? () => setConflictStep((step) => step - 1) : undefined}
                                        onCancel={() => {
                                            setBudgetError(null);
                                            setBudgetAction(null);
                                        }}
                                    >
                                        {selectedExpense?.plannedCostName && !duplicatePlans && (
                                            <small className="booking-plan-link-hint">Also links “{selectedExpense.plannedCostName}”.</small>
                                        )}
                                        {expenseLinkDecisions}
                                    </ExistingRecordLinkForm>
                                )}
                                {budgetError && budgetErrorBookingId === booking.id && (
                                    <InlineMessage variant="error">{budgetError}</InlineMessage>
                                )}
                            </section>
                        )}
                        {(linkedPlan || canLinkPlan || isCreatingPlan || planLink) && (
                            <section
                                className="booking-related-budget"
                                aria-label={`Planned cost for ${booking.name}`}
                                onKeyDown={(event) => {
                                    if (event.key === "Escape" && (isCreatingPlan || planLink)) {
                                        event.preventDefault();
                                        requestBudgetTransition(() => {});
                                    }
                                }}
                            >
                                {linkedPlan && (
                                    <>
                                        <strong>Planned cost</strong>
                                        <div>
                                            <BudgetRecordLink
                                                tripId={trip.id}
                                                recordId={linkedPlan.id}
                                                name={linkedPlan.name}
                                                label="Planned cost"
                                                showLabel={false}
                                                details={<span>{formatMoney(booking.totalCost, trip.currency)}</span>}
                                                onNavigate={(event) => handleRelatedRecordNavigation(event, "budget", linkedPlan.id)}
                                                onUnlink={async () => {
                                                    await unlinkBookingPlannedCost(trip.id, booking.id, linkedPlan.id);
                                                    refreshRemovedPlan(booking, linkedPlan.id);
                                                }}
                                                onDelete={async () => {
                                                    await deletePlannedCost(trip.id, linkedPlan.id);
                                                    refreshRemovedPlan(booking, linkedPlan.id);
                                                }}
                                            />
                                        </div>
                                    </>
                                )}
                                {canLinkPlan && !isCreatingPlan && !planLink && !creatingActivityForBookingId && !linkingBookingId && (
                                    <div className="booking-budget-actions">
                                        <button
                                            className="text-button"
                                            type="button"
                                            disabled={isBudgetPending || isPaymentPending}
                                            onClick={() => openBudgetAction(booking, "link-plan")}
                                        >
                                            Link existing planned cost
                                        </button>
                                        {canAddPlan && (
                                            <button
                                                className="text-button"
                                                type="button"
                                                disabled={isBudgetPending || isPaymentPending}
                                                onClick={() => openBudgetAction(booking, "create-plan")}
                                            >
                                                Add new planned cost
                                            </button>
                                        )}
                                    </div>
                                )}
                                {planLink && (
                                    <ExistingRecordLinkForm
                                        ariaLabel="Planned cost"
                                        value={selectedPlan?.id ?? ""}
                                        options={availablePlans.map((plan) => ({
                                            value: plan.id,
                                            label: `${plan.name} · ${formatMoney(plan.amount, trip.currency, 2)}`,
                                        }))}
                                        onChange={(value) => {
                                            const plan = availablePlans.find((candidate) => candidate.id === value);
                                            setSelectedPlan(plan ?? null);
                                            selectExpenseForLink(plan && pairedExpenseForPlan(plan, expenses));
                                            setPlanTotalSource(null);
                                            setBudgetError(null);
                                        }}
                                        placeholder={isPlanListLoading ? "Loading planned costs…" : "Select a planned cost"}
                                        actionLabel={isConflictDecision ? "Next" : "Link planned cost"}
                                        pendingActionLabel="Linking…"
                                        isPending={isBudgetPending}
                                        canSubmit={selectedPlanHasExpense
                                            ? selectedPairIsEligible && (isConflictDecision ? canContinueConflict : canConfirmExpenseLink)
                                            : canConfirmPlanLink && Boolean(canLinkPlan) && !linkedExpense?.plannedCostId}
                                        onSubmit={() => advanceExpenseLink(linkSelectedPlan)}
                                        onBack={conflictStep > 0 ? () => setConflictStep((step) => step - 1) : undefined}
                                        onCancel={() => setBudgetAction(null)}
                                    >
                                        {planListError && <InlineMessage variant="error">{planListError}</InlineMessage>}
                                        {!isPlanListLoading && !planListError && availablePlans.length === 0 && (
                                            <small className="booking-plan-link-hint">No planned costs available to link.</small>
                                        )}
                                        {selectedPairIsEligible && selectedExpense && (
                                            <>
                                    <small className="booking-plan-link-hint">
                                        {expenseConflict || duplicatePlans ? "Currently linked to" : "Also links"} “{selectedExpense.name}”.
                                    </small>
                                                {expenseLinkDecisions}
                                            </>
                                        )}
                                        {selectedPlanHasExpense && !selectedPairIsEligible && (
                                            <InlineMessage variant="warning">
                                                {canBringExpenseWithPlan
                                                    ? "This plan and expense aren’t available to link together. Reopen the picker to refresh."
                                                    : "This plan has an expense that cannot be linked to this booking."}
                                            </InlineMessage>
                                        )}
                                        {selectedPlan && !selectedPlanHasExpense && linkedExpense?.plannedCostId && (
                                            <InlineMessage variant="warning">The linked expense already has a planned cost.</InlineMessage>
                                        )}
                                        {!selectedPlanHasExpense && differentPlanTotal && selectedPlan
                                            && (!currentStep || currentStep === "total") && (
                                            <BookingTotalChoice
                                                name={`plan-total-${booking.id}`}
                                                bookingTotal={originalBookingTotal}
                                                plannedTotal={selectedPlan.amount}
                                                currency={trip.currency}
                                                source={planTotalSource}
                                                disabled={isBudgetPending}
                                                disableBookingTotal={originalBookingTotal === 0}
                                                onChange={setPlanTotalSource}
                                            />
                                        )}
                                        {!selectedPlanHasExpense && planTotalTooLow && (!currentStep || currentStep === "confirm") && (
                                            <InlineMessage variant="warning">Choose a total cost that covers the amount paid.</InlineMessage>
                                        )}
                                        {!selectedPlanHasExpense && canConfirmPlanLink && selectedPlan
                                            && (!currentStep || currentStep === "confirm")
                                            && (originalBookingTotal !== proposedPlanTotal
                                                || selectedPlan.amount !== proposedPlanTotal) && (
                                            <div className="booking-expense-payment-offer">
                                                {originalBookingTotal !== proposedPlanTotal && (
                                                    <span>Booking total {originalBookingTotal === null
                                                        ? "not set"
                                                        : formatMoney(originalBookingTotal, trip.currency, 2)}
                                                    {" → "}{formatMoney(proposedPlanTotal, trip.currency, 2)}</span>
                                                )}
                                                {selectedPlan.amount !== proposedPlanTotal && (
                                                    <span>Planned cost {formatMoney(selectedPlan.amount, trip.currency, 2)}
                                                    {" → "}{formatMoney(proposedPlanTotal, trip.currency, 2)}</span>
                                                )}
                                            </div>
                                        )}
                                        {budgetError && <InlineMessage variant="error">{budgetError}</InlineMessage>}
                                    </ExistingRecordLinkForm>
                                )}
                                {isCreatingPlan && (
                                    <FormSurface
                                        formRef={budgetFormRef}
                                        className="booking-budget-form"
                                        onSubmit={(event) => void saveBookingPlan(event)}
                                    >
                                        <PlannedCostFormFields
                                            value={planDraft}
                                            currency={trip.currency}
                                            sharedAmount
                                            disabled={isBudgetPending}
                                            onChange={(field, value) => {
                                                setPlanDraft((current) => ({ ...current, [field]: value }));
                                                setBudgetError(null);
                                            }}
                                        />
                                        {budgetError && <InlineMessage variant="error">{budgetError}</InlineMessage>}
                                        <FormActions>
                                            <button
                                                className="text-button"
                                                type="button"
                                                disabled={isBudgetPending}
                                                onClick={() => requestBudgetTransition(() => {})}
                                            >
                                                Cancel
                                            </button>
                                            <button className="primary-button" type="submit" disabled={isBudgetPending}>
                                                {isBudgetPending ? "Saving…" : "Add planned cost"}
                                            </button>
                                        </FormActions>
                                    </FormSurface>
                                )}
                            </section>
                        )}
                        {booking.note && (
                            <p className="aligned-detail-row">
                                <strong>Notes</strong>
                                <span>{booking.note}</span>
                            </p>
                        )}
                    </ExpandedCardDetails>
                )}
            </li>
        );
    };

    if (embeddedDraft) {
        return isAdding ? renderForm() : null;
    }

    return (
        <SectionCard className="bookings-section">
            <SectionHeader
                title="Bookings"
                actions={
                    <div className="booking-section-actions">
                        {expandableBookingIds.length > 0 && (
                            <button className="text-button" type="button" onClick={toggleAllBookings}>
                                {allExpanded ? "Collapse all" : "Expand all"}
                            </button>
                        )}
                        <button className="primary-button" type="button" onClick={startAdding} disabled={isPaymentPending}>
                            Add booking
                        </button>
                    </div>
                }
            />
            {isAdding && renderForm()}
            {isLoading && <p className="detail-message">Loading bookings…</p>}
            {error && <InlineMessage variant="error">{error}</InlineMessage>}
            {linkedReviews.error && <InlineMessage variant="error">{linkedReviews.error}</InlineMessage>}
            {paymentUndo && (
                <UndoToast message="Booking marked as paid." onUndo={() => {
                    void savePayment(paymentUndo.booking, paymentUndo.previousPaid, true);
                }} />
            )}
            {!isLoading && !error && bookings.length === 0 && !isAdding && <div className="booking-empty-state"><h3>No bookings yet</h3><p>Keep reservation details, confirmations, dates, and costs together.</p><button className="primary-button" type="button" onClick={startAdding}>Add booking</button></div>}
            {activeBookings.length > 0 && <ul className="list-items card-list booking-list">{activeBookings.map(renderBooking)}</ul>}
            {cancelledBookings.length > 0 && <section className="cancelled-bookings"><h3>Cancelled</h3><ul className="list-items card-list booking-list">{cancelledBookings.map(renderBooking)}</ul></section>}
            <ConfirmDialog
                isOpen={expenseToDelete !== null}
                title="Delete linked expense?"
                confirmLabel="Delete"
                onCancel={() => setExpenseToDelete(null)}
                onConfirm={() => void confirmExpenseDeletion()}
            >
                <p>
                    Delete {expenseToDelete?.name}? It will be removed from spending.
                    {expenseToDelete?.plannedCostId && expenseToDelete.sharesBookingPayment
                        ? " The booking and planned cost will stay linked."
                        : expenseToDelete?.plannedCostId
                        ? " Its booking and planned cost will be kept and unlinked."
                        : " Its booking will be kept and unlinked."}
                </p>
            </ConfirmDialog>
            <FormDiscardDialog
                isOpen={pendingBudgetTransition !== null}
                onCancel={() => setPendingBudgetTransition(null)}
                onConfirm={() => {
                    const transition = pendingBudgetTransition;
                    setPendingBudgetTransition(null);
                    setBudgetAction(null);
                    transition?.();
                }}
            />
        </SectionCard>
    );
}

function getDeletedLinkNotice(booking: Booking) {
    const deletedRecordCount = [
        booking.hasPendingDeletedActivityNotice,
        booking.hasPendingDeletedExpenseNotice,
    ].filter(Boolean).length;

    if (deletedRecordCount > 1) {
        return "Some linked records were deleted. This booking was kept.";
    }
    if (booking.hasPendingDeletedActivityNotice) {
        return "A linked activity was deleted. This booking was kept.";
    }
    return "The linked expense was deleted. This booking was kept.";
}

function formatBookingPeriod(
    startDate: string,
    startTime: string | null,
    endDate: string | null,
    endTime: string | null,
) {
    const formattedStartDate = formatDate(startDate);
    const formattedStartTime = startTime?.slice(0, 5) ?? null;
    const effectiveEndDate = endDate ?? (endTime ? startDate : null);
    const formattedEndTime = endTime?.slice(0, 5) ?? null;

    if (!effectiveEndDate) {
        return formattedStartTime
            ? `${formattedStartDate}, ${formattedStartTime}`
            : formattedStartDate;
    }

    if (effectiveEndDate === startDate) {
        if (formattedStartTime && formattedEndTime) {
            return `${formattedStartDate}, ${formattedStartTime} – ${formattedEndTime}`;
        }

        return `${formattedStartDate}${formattedStartTime || formattedEndTime ? `, ${formattedStartTime ?? formattedEndTime}` : ""}`;
    }

    const start = `${formattedStartDate}${formattedStartTime ? `, ${formattedStartTime}` : ""}`;
    const end = `${formatDate(effectiveEndDate)}${formattedEndTime ? `, ${formattedEndTime}` : ""}`;
    return `${start} – ${end}`;
}

function formatLocationRoute(startLocation: string | null, endLocation: string | null) {
    if (startLocation && endLocation) {
        return `${startLocation} → ${endLocation}`;
    }

    return startLocation ?? endLocation;
}

function compareBookings(left: Booking, right: Booking) {
    if ((left.status === "Cancelled") !== (right.status === "Cancelled")) {
        return left.status === "Cancelled" ? 1 : -1;
    }
    return left.startDate.localeCompare(right.startDate)
        || Number(left.startTime === null) - Number(right.startTime === null)
        || (left.startTime ?? "").localeCompare(right.startTime ?? "")
        || left.createdAtUtc.localeCompare(right.createdAtUtc);
}

