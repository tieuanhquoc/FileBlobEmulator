import { useSyncExternalStore } from "react";

const storageKey = "storage-ui-theme";
const listeners = new Set<() => void>();

export type Theme = "light" | "dark";

const currentTheme = (): Theme => (document.documentElement.classList.contains("dark-mode") ? "dark" : "light");

export function setTheme(theme: Theme): void {
    document.documentElement.classList.toggle("dark-mode", theme === "dark");
    localStorage.setItem(storageKey, theme);
    for (const listener of listeners) listener();
}

const subscribe = (listener: () => void) => {
    listeners.add(listener);
    return () => listeners.delete(listener);
};

/** The theme can be changed in more than one place, and all of them show it. */
export const useTheme = (): Theme => useSyncExternalStore(subscribe, currentTheme);

/** Before the first drawing, so that the page does not flash in the other colours. */
export function startTheme(): void {
    const isDark = window.matchMedia("(prefers-color-scheme: dark)").matches;
    const theme = localStorage.getItem(storageKey) ?? (isDark ? "dark" : "light");
    document.documentElement.classList.toggle("dark-mode", theme === "dark");
}
