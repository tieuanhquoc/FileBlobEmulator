import { useEffect, useState } from "react";

/** The value after it has not changed for a moment, so that typing does not send a request per letter. */
export function useDebounced<T>(value: T, milliseconds = 250): T {
    const [settled, setSettled] = useState(value);
    useEffect(() => {
        const timer = setTimeout(() => setSettled(value), milliseconds);
        return () => clearTimeout(timer);
    }, [value, milliseconds]);
    return settled;
}
