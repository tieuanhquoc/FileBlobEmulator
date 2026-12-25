# Components of Untitled UI React

`components/`, `hooks/`, `styles/` and `utils/` are copied from <https://github.com/untitleduico/react> at commit `bff7606` (MIT, see `LICENSE` in this directory).
Only the components that the page uses are here, and nothing of Untitled UI React PRO.
Code of this project belongs in `api/`, `lib/`, `ui/` and `screens/`.

Changed after copying:

| File | Change |
|---|---|
| `application/table/table.tsx` | Size `xs` with rows of 40 px. The table scrolls itself, which virtual rows need. `size` also works without a card around the table. Without the sample menu |
| `base/buttons/button-utility.tsx` | Takes the type of the placement from `react-aria-components` |
| `../hooks/use-clipboard.ts` | Copies inside of an open dialog on plain HTTP too, and says "copied" only when that worked |
| `../styles/globals.css` | Without typography for articles and the rules for charts |
