import { dataDragonPlainText } from "@/lib/dataDragonText";

export type ItemEffect = { kind: "passive" | "active"; name: string; text: string };
export type ItemDescription = { stats: string[]; effects: ItemEffect[] };

export function parseItemDescription(markup: string | null | undefined): ItemDescription {
  if (!markup) return { stats: [], effects: [] };
  const statsBlock = /<stats>([\s\S]*?)<\/stats>/i.exec(markup)?.[1] ?? "";
  const stats = statsBlock.split(/<br\s*\/?>/i).map(dataDragonPlainText).filter(Boolean);
  const effects: ItemEffect[] = [];
  const effectPattern = /<(passive|active)>([\s\S]*?)<\/\1>([\s\S]*?)(?=<(?:passive|active)>|<\/mainText>|$)/gi;
  for (const [, kind, name, body] of markup.matchAll(effectPattern)) {
    const text = dataDragonPlainText(body.replace(/<rules>[\s\S]*?<\/rules>|<flavorText>[\s\S]*?<\/flavorText>/gi, ""));
    effects.push({ kind: kind.toLowerCase() as ItemEffect["kind"], name: dataDragonPlainText(name), text });
  }
  return { stats, effects };
}
