// Data Dragon descriptions are Riot's own markup (<stats>, <passive>, <keyword>, ...). Only the text is
// kept, so nothing from it is ever rendered as HTML.
export function dataDragonPlainText(markup: string) {
  return markup
    .replace(/<br\s*\/?>/gi, " ")
    .replace(/<[^>]+>/g, "")
    .replace(/\s+/g, " ")
    .trim();
}
