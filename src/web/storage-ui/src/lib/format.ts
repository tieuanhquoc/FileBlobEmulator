const units = ["B", "KB", "MB", "GB", "TB"];

export function formatSize(bytes: number): string {
    let unit = 0;
    let value = bytes;
    while (value >= 1024 && unit < units.length - 1) {
        value /= 1024;
        unit++;
    }
    return `${unit ? value.toFixed(1) : value} ${units[unit]}`;
}

const minute = 60_000;
const hour = 60 * minute;
const day = 24 * hour;

export function formatAge(date: Date, now = Date.now()): string {
    const age = now - date.getTime();
    if (age < minute) return "just now";
    if (age < hour) return `${Math.floor(age / minute)} min ago`;
    if (age < day) return `${Math.floor(age / hour)} h ago`;
    if (age < 30 * day) return `${Math.floor(age / day)} d ago`;
    return date.toLocaleDateString("en-GB", { day: "numeric", month: "short", year: "numeric" });
}

export const formatTime = (date: Date): string => date.toLocaleString("en-GB", { dateStyle: "medium", timeStyle: "medium" });

export const countOf = (count: number, one: string, many = `${one}s`): string => `${count.toLocaleString("en")} ${count === 1 ? one : many}`;
