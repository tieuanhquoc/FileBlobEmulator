/**
 * Many Azure SDKs send messages as Base64. Returns the text behind it, or nothing when the message is not Base64 of a
 * readable text. Short words can look like Base64 by chance, so control characters count as not readable.
 */
export function decodeMessage(text: string): string | undefined {
    if (text.length < 4 || text.length % 4 !== 0 || !/^[A-Za-z0-9+/]+={0,2}$/.test(text)) return undefined;
    try {
        const bytes = Uint8Array.from(atob(text), (character) => character.charCodeAt(0));
        const decoded = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
        return /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/.test(decoded) ? undefined : decoded;
    } catch {
        return undefined;
    }
}
