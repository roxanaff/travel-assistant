import { useState, type ComponentProps } from "react";
import type { BookingExpensePaymentSource, BookingExpenseTotalSource } from "../../api/bookingsApi";
import type { Booking } from "../../types/booking";
import type { Expense } from "../../types/expense";
import { formatDate, formatMoney } from "../../utils/format";
import { ExistingRecordLinkForm } from "../shared/ExistingRecordLinkForm";
import { InlineMessage } from "../shared/InlineMessage";
import { BookingTotalChoice } from "./BookingTotalChoice";

export type ExpenseLinkChoices = {
    paymentSource: BookingExpensePaymentSource | null;
    totalSource: BookingExpenseTotalSource | null;
    linkedPlanId: string;
    deleteOtherPlan: boolean;
    linkedExpenseId: string;
    deleteOtherExpense: boolean;
};

const initialChoices: ExpenseLinkChoices = {
    paymentSource: null,
    totalSource: null,
    linkedPlanId: "",
    deleteOtherPlan: false,
    linkedExpenseId: "",
    deleteOtherExpense: false,
};

type Props = Omit<
    ComponentProps<typeof ExistingRecordLinkForm>,
    "canSubmit" | "onSubmit" | "onBack"
> & {
    kind: "expense" | "plan";
    booking: Booking;
    currency: string;
    selectedExpense?: Expense;
    linkedExpense?: Expense;
    reviewExpense: boolean;
    canReviewExpense?: boolean;
    canSubmitStandalone?: boolean;
    onConfirm: (choices?: ExpenseLinkChoices) => void;
};

/** Shares payment and conflict decisions across the booking's financial pickers. */
export function BookingFinancialLinkForm({
    kind,
    booking,
    currency,
    selectedExpense,
    linkedExpense,
    reviewExpense,
    canReviewExpense = true,
    canSubmitStandalone = false,
    onConfirm,
    onChange,
    actionLabel,
    isPending: isBudgetPending,
    children,
    ...picker
}: Props) {
    const [choices, setChoices] = useState(initialChoices);
    const [conflictStep, setConflictStep] = useState(0);
    const { paymentSource, totalSource, linkedPlanId, deleteOtherPlan, linkedExpenseId, deleteOtherExpense } = choices;
    const linkedPlan = booking.plannedCost;

    const changeSelection = (value: string) => {
        setChoices(initialChoices);
        setConflictStep(0);
        onChange(value);
    };

    const expenseConflict = Boolean(linkedExpense && selectedExpense && linkedExpense.id !== selectedExpense.id);
    const chosenExpense = linkedExpenseId === linkedExpense?.id ? linkedExpense
        : linkedExpenseId === selectedExpense?.id ? selectedExpense : undefined;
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
    const chosenPlan = duplicatePlans?.find((plan) => plan.id === linkedPlanId);
    const otherPlan = chosenPlan && duplicatePlans?.find((plan) => plan.id !== chosenPlan.id);
    const differentTotal = plannedAmount != null && plannedAmount !== booking.totalCost;
    const linkedPaid = paymentSource === "Expense" ? expensePaid : booking.amountPaid;
    const linkedRefunded = paymentSource === "Expense" ? expenseRefunded : booking.amountRefunded ?? 0;
    const linkedTotal = differentTotal
        ? (totalSource === "PlannedCost" ? plannedAmount : booking.totalCost)
        : Math.max(booking.totalCost ?? 0, linkedPaid);
    const choicesReady = (!differentTotal || totalSource !== null)
        && (!differentPayment || paymentSource !== null);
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
        : currentStep === "total" ? totalSource !== null
        : currentStep === "payment" ? paymentSource !== null
        : true;
    const confirmLink = () => {
        if (isConflictDecision) {
            if (canContinueConflict) setConflictStep((step) => step + 1);
        } else {
            onConfirm(reviewExpense ? choices : undefined);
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
    const expenseLinkDecisions = reviewExpense && canReviewExpense && (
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
                                checked={linkedExpenseId === expense.id}
                                onChange={() => setChoices((current) => ({
                                    ...current, linkedExpenseId: expense.id, deleteOtherExpense: false,
                                }))}
                            />
                            {expense.name} · {formatMoney(expense.amount, currency, 2)}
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
                            onChange={() => setChoices((current) => ({ ...current, deleteOtherExpense: false }))}
                        />
                        Keep separately
                    </label>
                    <label>
                        <input
                            type="radio"
                            name={`other-expense-${booking.id}`}
                            checked={deleteOtherExpense}
                            onChange={() => setChoices((current) => ({ ...current, deleteOtherExpense: true }))}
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
                                checked={linkedPlanId === plan.id}
                                onChange={() => setChoices((current) => ({
                                    ...current, linkedPlanId: plan.id, deleteOtherPlan: false,
                                }))}
                            />
                            {index === 0 ? "Booking" : "Expense"}
                            {" · "}{plan.name} · {formatMoney(plan.amount, currency, 2)}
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
                            onChange={() => setChoices((current) => ({ ...current, deleteOtherPlan: false }))}
                        />
                        Unlink “{otherPlan.name}”
                    </label>
                    <label>
                        <input
                            type="radio"
                            name={`other-plan-${booking.id}`}
                            checked={deleteOtherPlan}
                            onChange={() => setChoices((current) => ({ ...current, deleteOtherPlan: true }))}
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
                    currency={currency}
                    source={totalSource}
                    disabled={isBudgetPending}
                    onChange={(value) => setChoices((current) => ({ ...current, totalSource: value }))}
                />
            )}
            {differentPayment && !refundBlocksLink && (!currentStep || currentStep === "payment") && (
                <fieldset className="booking-expense-payment-offer" disabled={isBudgetPending}>
                    <legend>Which payment should the booking and expense use?</legend>
                    <label>
                        <input
                            type="radio"
                            name={`expense-payment-${booking.id}`}
                            checked={paymentSource === "Booking"}
                            disabled={booking.amountPaid <= 0}
                            onChange={() => setChoices((current) => ({ ...current, paymentSource: "Booking" }))}
                        />
                        Booking · Paid {formatMoney(booking.amountPaid, currency, 2)}
                        {Boolean(booking.amountRefunded) &&
                            ` · Refunded ${formatMoney(booking.amountRefunded, currency, 2)}`}
                    </label>
                    <label>
                        <input
                            type="radio"
                            name={`expense-payment-${booking.id}`}
                            checked={paymentSource === "Expense"}
                            onChange={() => setChoices((current) => ({ ...current, paymentSource: "Expense" }))}
                        />
                        Expense · Paid {formatMoney(expensePaid, currency, 2)}
                        {expenseRefunded > 0 && ` · Refunded ${formatMoney(expenseRefunded, currency, 2)}`}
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
                            {label} {formatMoney(before, currency, 2)}
                            {" → "}{formatMoney(after, currency, 2)}
                        </span>
                    ))}
                </div>
            )}
        </>
    );

    return (
        <ExistingRecordLinkForm
            {...picker}
            actionLabel={isConflictDecision ? "Next" : actionLabel}
            isPending={isBudgetPending}
            canSubmit={reviewExpense
                ? canReviewExpense && (isConflictDecision ? canContinueConflict : canConfirmExpenseLink)
                : canSubmitStandalone}
            onChange={changeSelection}
            onSubmit={confirmLink}
            onBack={conflictStep > 0 ? () => setConflictStep((step) => step - 1) : undefined}
        >
            {kind === "expense" && selectedExpense?.plannedCostName && !duplicatePlans && (
                <small className="booking-plan-link-hint">Also links “{selectedExpense.plannedCostName}”.</small>
            )}
            {kind === "plan" && reviewExpense && canReviewExpense && selectedExpense && (
                <small className="booking-plan-link-hint">
                    {expenseConflict || duplicatePlans ? "Currently linked to" : "Also links"} “{selectedExpense.name}”.
                </small>
            )}
            {expenseLinkDecisions}
            {children}
        </ExistingRecordLinkForm>
    );
}
