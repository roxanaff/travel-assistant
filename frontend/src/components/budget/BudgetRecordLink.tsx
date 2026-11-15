import { useState, type MouseEventHandler, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { createCardFocusState } from "../../utils/useNavigationCardFocus";
import { ConfirmDialog } from "../shared/ConfirmDialog";

type Props = {
    tripId: string;
    recordId: string;
    name?: string | null;
    label: "Booking" | "Planned cost" | "Expense";
    onUnlink: () => Promise<void>;
    onDelete: () => Promise<void>;
    onNavigate?: MouseEventHandler<HTMLAnchorElement>;
    showLabel?: boolean;
    details?: ReactNode;
};

export function BudgetRecordLink({
    tripId, recordId, name, label, onUnlink, onDelete, onNavigate, showLabel = true, details,
}: Props) {
    const [isPending, setIsPending] = useState(false);
    const [confirmDelete, setConfirmDelete] = useState(false);
    const [error, setError] = useState<string | null>(null);

    const changeLink = async (action: () => Promise<void>, failure: string) => {
        setIsPending(true);
        setError(null);
        try {
            await action();
        } catch (exception) {
            setError(exception instanceof Error ? exception.message : failure);
        } finally {
            setIsPending(false);
        }
    };

    return (
        <>
            <div className="budget-record-link">
                {showLabel && <strong>{label}</strong>}
                <Link
                    className="internal-record-link"
                    to={`/trips/${tripId}/${label === "Booking" ? "bookings" : "budget"}`}
                    state={createCardFocusState(recordId)}
                    onClick={onNavigate}
                >
                    {name || `View ${label.toLowerCase()}`}
                </Link>
                {details}
                <button
                    className="text-button"
                    type="button"
                    disabled={isPending}
                    onClick={() => void changeLink(onUnlink, "Could not unlink this entry.")}
                >
                    Unlink
                </button>
                <button className="text-button" type="button" disabled={isPending} onClick={() => setConfirmDelete(true)}>
                    Delete
                </button>
            </div>
            <ConfirmDialog
                isOpen={confirmDelete}
                title={`Delete linked ${label.toLowerCase()}?`}
                confirmLabel="Delete"
                onCancel={() => setConfirmDelete(false)}
                onConfirm={() => {
                    setConfirmDelete(false);
                    void changeLink(onDelete, "Could not delete this entry.");
                }}
            >
                <p>Delete {name ? `“${name}”` : `this ${label.toLowerCase()}`}? All other entries will be kept.</p>
            </ConfirmDialog>
            {error && <p className="form-error" role="alert">{error}</p>}
        </>
    );
}
