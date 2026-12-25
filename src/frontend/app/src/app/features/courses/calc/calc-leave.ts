import { CalcReviewPatch } from './calc-review.util';

/** Obergrenze für Anfragen mit `keepalive`: der Browser lässt je Seite zusammen rund 64 KB zu und lehnt alles darüber ab. */
export const KEEPALIVE_LIMIT_BYTES = 60_000;
/** Zuschlag je Anfrage: Chrome zählt Adresse und Kopfzeilen (Token) mit. */
const KEEPALIVE_OVERHEAD_BYTES = 2_000;

/** Größe eines JSON-Rumpfs in Bytes, so wie er über die Leitung geht. */
export function jsonBytes(body: unknown): number {
  return new TextEncoder().encode(JSON.stringify(body)).length;
}

/** Gemeinsamer Vorrat für alle gleichzeitig laufenden `keepalive`-Anfragen der Seite (Baum UND Bewertung). */
export class KeepaliveBudget {
  private used = 0;

  /** Platz belegen; `null` = passt nicht mehr. Die Rückgabe gibt ihn wieder frei (mehrfach aufrufbar). */
  reserve(bodyBytes: number): (() => void) | null {
    const bytes = bodyBytes + KEEPALIVE_OVERHEAD_BYTES;
    if (this.used + bytes > KEEPALIVE_LIMIT_BYTES) return null;
    this.used += bytes;
    let open = true;
    return () => { if (open) { open = false; this.used -= bytes; } };
  }
}

/** Kennung für einen Schreibvorgang (Baum bzw. Festlegung/Bewertung) — sie muss nur eindeutig sein. */
export function newWriteId(): string {
  return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}${Math.random().toString(36).slice(2)}`;
}

/** Schreibvorgänge je Stellung, auf denen der Server stehen KANN (`null` = keiner bekannt): der bestätigte und alle seither gesendeten. */
class KnownWrites {
  private readonly byId = new Map<number, (string | null)[]>();

  get(bookPuzzleId: number): (string | null)[] { return this.byId.get(bookPuzzleId) ?? []; }
  set(bookPuzzleId: number, ids: (string | null)[]): void { this.byId.set(bookPuzzleId, ids); }
  add(bookPuzzleId: number, id: string): void {
    const ids = this.get(bookPuzzleId);
    this.byId.set(bookPuzzleId, [...ids.slice(0, 1), ...ids.slice(1).slice(-20), id]);
  }
}

const PREFIX = 'rct_calc_unload_';

/** Beim Verlassen der Seite noch nicht bestätigter Baum einer Stellung. */
export interface CalcLeaveCopy {
  /** Serialisierter Baum; `null` = der Nutzer hat ihn geleert (Löschung steht aus). */
  tree: string | null;
  /** Schreibvorgänge am Server-Baum VOR dieser Kopie (`null` = keiner bekannt). Steht er auf einem anderen, kam die Kopie an
   *  oder es wurde seither anderswo gespeichert. */
  known: (string | null)[];
  /** Kennung dieser Kopie — nur wer sie geschrieben oder übernommen hat, räumt sie nach dem Speichern weg. */
  stamp: string;
}

/**
 * Gerätekopien EINES Kontos: das Netz unter dem Senden beim Verlassen (Baum zu groß für `keepalive`, offline, Anfrage
 * verloren). Der Schlüssel trägt die Konto-Id — ein anderes Konto am selben Gerät liest und sendet sie nie. Ein gesperrter
 * oder voller Gerätespeicher ist kein Fehler, dann gibt es eben keine Kopie.
 */
export class CalcLeaveCopies {
  constructor(private readonly userId: number) {}

  read(bookPuzzleId: number): CalcLeaveCopy | null {
    try {
      const c = JSON.parse(localStorage.getItem(this.key(bookPuzzleId)) ?? 'null') as Partial<CalcLeaveCopy> | null;
      if (!c || (c.tree !== null && typeof c.tree !== 'string') || !Array.isArray(c.known) || typeof c.stamp !== 'string') return null;
      return { tree: c.tree, known: c.known, stamp: c.stamp };
    } catch { return null; }
  }

  /** `false` = nichts geschrieben (Speicher voll/gesperrt). */
  write(bookPuzzleId: number, copy: CalcLeaveCopy): boolean {
    try { localStorage.setItem(this.key(bookPuzzleId), JSON.stringify(copy)); return true; } catch { return false; }
  }

  remove(bookPuzzleId: number): void {
    try { localStorage.removeItem(this.key(bookPuzzleId)); } catch { /* gesperrt */ }
  }

  /** Stellungen, zu denen dieses Konto hier eine Kopie hat. */
  ids(): number[] {
    const prefix = this.key('');
    try { return Object.keys(localStorage).filter(k => k.startsWith(prefix)).map(k => Number(k.slice(prefix.length))).filter(Number.isInteger); }
    catch { return []; }
  }

  private key(bookPuzzleId: number | ''): string { return `${PREFIX}${this.userId}_${bookPuzzleId}`; }
}

/**
 * Buchführung über die Gerätekopien der Bäume während einer Sitzung: auf welchem Stand kann der Server je Stellung sein, welche
 * Kopie stammt von hier, und darf eine gefundene Kopie gespeichert werden? Ohne Konto (`copies === null`) tut sie nichts.
 */
export class CalcLeaveLedger {
  private readonly known = new KnownWrites();
  private readonly owned = new Map<number, string>();
  /** Stellungen, bei denen ein ÄLTERER Stand unterwegs überholt wurde (käme er später an, gewänne er). */
  private readonly overtaken = new Set<number>();

  constructor(private readonly copies: CalcLeaveCopies | null) {}

  ids(): number[] { return this.copies?.ids() ?? []; }

  /** Server-Stand, von dem aus diese Sitzung weiterarbeitet. */
  loaded(bookPuzzleId: number, writeId: string | null): void { this.known.set(bookPuzzleId, [writeId]); }

  /** Kennung für einen Versand vergeben: ab jetzt KANN der Server darauf stehen. */
  sent(bookPuzzleId: number): string {
    const writeId = newWriteId();
    this.known.add(bookPuzzleId, writeId);
    return writeId;
  }

  overtake(bookPuzzleId: number): void { this.overtaken.add(bookPuzzleId); }

  /** Bestätigt: Kopie weg — außer ein jüngerer Stand wartet noch oder ein überholter älterer könnte noch eintreffen. */
  confirmed(bookPuzzleId: number, writeId: string, tree: string | null, newerWaiting: boolean): void {
    if (this.overtaken.delete(bookPuzzleId)) return;   // darüber entscheidet das nächste Speichern bzw. Laden
    // Löschen ohne Zeile am Server hinterlässt keine Kennung: die früheren bleiben dann gültig.
    if (tree !== null) this.known.set(bookPuzzleId, [writeId]);
    if (!newerWaiting) this.drop(bookPuzzleId);
  }

  keep(bookPuzzleId: number, tree: string | null): void {
    const stamp = newWriteId();
    if (this.copies?.write(bookPuzzleId, { tree, known: this.known.get(bookPuzzleId), stamp })) this.owned.set(bookPuzzleId, stamp);
  }

  /** Eigene Kopie wegräumen — eine inzwischen von einem anderen Tab geschriebene bleibt liegen. */
  drop(bookPuzzleId: number): void {
    const stamp = this.owned.get(bookPuzzleId);
    if (stamp === undefined) return;
    this.owned.delete(bookPuzzleId);
    if (this.copies?.read(bookPuzzleId)?.stamp === stamp) this.copies.remove(bookPuzzleId);
  }

  /**
   * Kopie, die noch gespeichert werden muss; `undefined` = keine, oder sie ist angekommen bzw. der Server ist weiter (dann ist
   * sie weg). Verglichen wird die Kennung des letzten Schreibvorgangs: der Inhalt reicht nicht, denn nach einer Änderung
   * anderswo kann er wieder aussehen wie vorher.
   */
  adopt(bookPuzzleId: number, serverTree: string | null, writeId: string | null): string | null | undefined {
    const copy = this.copies?.read(bookPuzzleId);
    if (!copy) return undefined;
    if ((serverTree || null) === copy.tree || !copy.known.includes(writeId)) { this.copies!.remove(bookPuzzleId); return undefined; }
    this.known.set(bookPuzzleId, copy.known);
    this.owned.set(bookPuzzleId, copy.stamp);
    return copy.tree;
  }
}

const REVIEW_PREFIX = 'rct_calc_review_';

/** Noch nicht bestätigte Zeit, Festlegung und Bewertung einer Stellung. */
export interface CalcReviewCopy {
  /** Trägt die Marke der Zeit: der Server rechnet sie auch bei einer Wiederholung nur einmal an. */
  patch: CalcReviewPatch;
  /** Kennung, unter der Festlegung/Bewertung geschrieben werden. */
  writeId: string;
  /** Schreibvorgänge an Festlegung/Bewertung VOR dieser Kopie; steht der Server auf einem anderen, gilt nur noch die Zeit. */
  known: (string | null)[];
  at: number;
}

export interface StoredReviewCopy {
  bookPuzzleId: number;
  copy: CalcReviewCopy;
  key: string;
  raw: string;
}

/**
 * Gerätekopien von Zeit, Festlegung und Bewertung EINES Kontos. Anders als beim Baum hat jede geöffnete Seite ihre eigene je
 * Stellung (`…_<userId>_<bookPuzzleId>_<Seite>`): Zeiten zweier Tabs addieren sich, keine darf die andere ersetzen.
 */
export class CalcReviewLedger {
  private readonly known = new KnownWrites();
  private readonly owned = new Set<number>();
  private readonly page = newWriteId();
  /** Stellungen, bei denen eine ÄLTERE Meldung unterwegs überholt wurde (käme sie später an, gewänne sie). */
  private readonly overtaken = new Set<number>();

  /** `null` = ohne Konto, dann gibt es keine Kopien. */
  constructor(private readonly userId: number | null) {}

  loaded(bookPuzzleId: number, writeId: string | null): void { this.known.set(bookPuzzleId, [writeId]); }

  sent(bookPuzzleId: number): string {
    const writeId = newWriteId();
    this.known.add(bookPuzzleId, writeId);
    return writeId;
  }

  overtake(bookPuzzleId: number): void { this.overtaken.add(bookPuzzleId); }

  /**
   * Antwort des Servers: `writeId` ist sein Stand, `flying` eine noch laufende eigene Änderung.
   * Rückgabe: darf die Kopie nachgezogen werden? `false` = eine überholte ältere Meldung könnte noch eintreffen, sie bleibt liegen.
   */
  confirmed(bookPuzzleId: number, writeId: string | null, flying?: string): boolean {
    if (this.overtaken.delete(bookPuzzleId)) return false;
    this.known.set(bookPuzzleId, flying ? [writeId, flying] : [writeId]);
    return true;
  }

  isOwned(bookPuzzleId: number): boolean { return this.owned.has(bookPuzzleId); }

  /** Offenes ablegen; `writeId` = Kennung, unter der es schon unterwegs ist. */
  keep(bookPuzzleId: number, patch: CalcReviewPatch, writeId = newWriteId()): void {
    if (this.userId === null) return;
    // Der eigene Schreibvorgang zählt nicht als „davor": steht der Server darauf, ist die Kopie angekommen.
    const copy: CalcReviewCopy = { patch, writeId, known: this.known.get(bookPuzzleId).filter(k => k !== writeId), at: Date.now() };
    try { localStorage.setItem(this.key(bookPuzzleId), JSON.stringify(copy)); this.owned.add(bookPuzzleId); } catch { /* voll/gesperrt */ }
  }

  drop(bookPuzzleId: number): void {
    if (!this.owned.delete(bookPuzzleId)) return;
    try { localStorage.removeItem(this.key(bookPuzzleId)); } catch { /* gesperrt */ }
  }

  /** Kopien früherer Seiten dieses Kontos, die jüngste zuerst (bei Festlegung/Bewertung gilt sie). */
  others(): StoredReviewCopy[] {
    if (this.userId === null) return [];
    const prefix = `${REVIEW_PREFIX}${this.userId}_`;
    const found: StoredReviewCopy[] = [];
    try {
      for (const key of Object.keys(localStorage)) {
        if (!key.startsWith(prefix) || key.endsWith(`_${this.page}`)) continue;
        const raw = localStorage.getItem(key) ?? '';
        const copy = parseReviewCopy(raw);
        const bookPuzzleId = Number(key.slice(prefix.length).split('_')[0]);
        if (copy && Number.isInteger(bookPuzzleId)) found.push({ bookPuzzleId, copy, key, raw });
      }
    } catch { return []; }
    return found.sort((a, b) => b.copy.at - a.copy.at);
  }

  /** Nachgereicht: Kopie weg — außer ihre Seite lebt noch und hat sie inzwischen erneuert. */
  forget(stored: StoredReviewCopy): void {
    try { if (localStorage.getItem(stored.key) === stored.raw) localStorage.removeItem(stored.key); } catch { /* gesperrt */ }
  }

  private key(bookPuzzleId: number): string { return `${REVIEW_PREFIX}${this.userId}_${bookPuzzleId}_${this.page}`; }
}

function parseReviewCopy(raw: string): CalcReviewCopy | null {
  try {
    const c = JSON.parse(raw) as Partial<CalcReviewCopy> | null;
    if (!c || typeof c.patch !== 'object' || c.patch === null || typeof c.writeId !== 'string' || !Array.isArray(c.known)) return null;
    return { patch: c.patch, writeId: c.writeId, known: c.known, at: Number(c.at) || 0 };
  } catch { return null; }
}
