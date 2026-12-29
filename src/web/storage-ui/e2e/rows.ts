import type { Page } from "@playwright/test";

/** The row with exactly this text in one of its cells. */
export const row = (page: Page, text: string) => page.getByRole("row").filter({ has: page.getByText(text, { exact: true }) });

export const inSelection = (page: Page, button: string) => page.getByRole("toolbar", { name: "Selected rows" }).getByRole("button", { name: button }).click();
