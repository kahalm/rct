import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { CourseStateService } from '../../../core/course-state.service';
import { Observable, tap } from 'rxjs';
import { CalcGrade, CalcReviewPatch, toReviewBody } from './calc-review.util';

/** Eine Stellung in der Sprungliste (leicht — ohne FEN/Kommentar, ohne Züge). */
export interface CalcPositionListItem {
  id: number;
  round: string;
  title: string | null;
  /** null = ohne Kapitel. */
  chapter: string | null;
  /** Der Nutzer hat zu dieser Stellung schon einen Analysebaum gespeichert. */
  hasTree: boolean;
  /** Festlegung: erster Zug, auf den sich der Nutzer festgelegt hat (SAN); null = keine. */
  chosenSan: string | null;
  /** Dieselbe Festlegung in UCI. */
  chosenUci: string | null;
  /** Aufsummierte aktive Rechenzeit an dieser Stellung (Sekunden). */
  secondsSpent: number;
  /**
   * Selbstbewertung als STUFE 0..4; null = noch nicht bewertet (≠ Stufe 0 „nicht gelöst").
   * Die Punkte schickt der Server zwar mit, die Anzeige leitet sie aber selbst aus der Stufe ab
   * (`gradePoints`) — sonst gäbe es zwei Wahrheiten, die beim optimistischen Klick auseinanderlaufen.
   */
  grade: CalcGrade | null;
}

/** Fertige Summen eines Kapitels (kommen vom Server, siehe {@link CalcBook}). */
export interface CalcChapterSummary {
  /** null = Sammelgruppe „ohne Kapitel". */
  chapter: string | null;
  /** Hat das Kapitel ein Review-Video? */
  hasVideo?: boolean;
  /** YouTube-Adresse des Review-Videos — der Server schickt sie NUR an Admins. */
  videoUrl?: string | null;
  /** Zahl der BEWERTETEN Stellungen des Kapitels (>0 ⇒ „vom Nutzer bewertet"). */
  ratedCount?: number;
  /** Summe der erreichten Punkte. */
  points: number;
  /** Erreichbare Punkte des Kapitels (4 je Stellung) — eine Summe ohne Maximum ist nicht lesbar. */
  maxPoints: number;
  /**
   * Summe der Rechenzeit (Sekunden). Heißt bewusst `secondsSum` und nicht `secondsSpent`: es ist
   * eine SUMME über mehrere Stellungen, während `secondsSpent` überall sonst die Zeit EINER
   * Stellung meint. Der Name MUSS mit `CalcChapterSummaryDto.SecondsSum` im Backend übereinstimmen —
   * eine Abweichung fällt nicht auf, sie zeigt nur still 0 an.
   */
  secondsSum: number;
}

export interface CalcBook {
  bookId: number;
  displayName: string;
  isCalculation: boolean;
  /** Kurszugang DIESES Users (Freischaltung/Tester/Admin) — steuert die Startseite. */
  courseAccess?: boolean;
  /** Zuletzt angelegtes sichtbares Kapitel — Ziel des Training-Knopfs. */
  newestChapter?: string | null;
  /** Hat dieses KONTO die Guidelines schon gesehen? (Einmal-Popup je User.) */
  guidelinesSeen?: boolean;
  positions: CalcPositionListItem[];
  /** Summen je Kapitel. Fehlen sie, rechnet die Ansicht sie aus den Zeilen selbst. */
  chapters?: CalcChapterSummary[];
  /** Erreichte Punkte des ganzen Kurses. */
  points?: number;
  /** Erreichbare Punkte des ganzen Kurses. */
  maxPoints?: number;
  /** Gesamte Rechenzeit des Kurses (Sekunden) — Summe, daher `secondsSum` (siehe
   *  {@link CalcChapterSummary}). */
  secondsSum?: number;
}

/** Eine Stellung inkl. eigenem Baum. Enthält NIE die Buchlösung — nur den Vorlauf `setupMoves`. */
export interface CalcPosition {
  id: number;
  bookId: number;
  round: string;
  title: string | null;
  chapter: string | null;
  fen: string;
  /** UCI-Züge von `fen` bis zur Aufgabenstellung (leer bei reinen Stellungs-Linien). */
  setupMoves: string;
  comment: string | null;
  treeJson: string | null;
  treeUpdatedAt: string | null;
  /** Letzter Schreibvorgang am Baum, auch nach dem Verwerfen; null = keiner bekannt (siehe calc-leave.ts). */
  treeWriteId?: string | null;
  /** Dasselbe für Festlegung und Bewertung. */
  reviewWriteId?: string | null;
  /** Festlegung/Zeit/Stufe — die Sprungliste führt dieselben Werte; hier nur, falls der
   *  Server sie an der Einzelstellung mitliefert (dann gewinnen sie beim Laden). */
  chosenSan?: string | null;
  chosenUci?: string | null;
  secondsSpent?: number;
  grade?: CalcGrade | null;
}

export interface CalcTreeSaved {
  bookPuzzleId: number;
  updatedAt: string;
}

/** Antwort auf das Setzen von Festlegung/Stufe/Zeit — der Server schickt den neuen Stand zurück
 *  (insbesondere die AUFADDIERTE `secondsSpent`, die der Client nicht selbst kennen kann). */
export interface CalcReviewSaved {
  bookPuzzleId: number;
  chosenSan: string | null;
  chosenUci: string | null;
  secondsSpent: number;
  grade: CalcGrade | null;
  /** Letzter Schreibvorgang an Festlegung/Bewertung. */
  reviewWriteId?: string | null;
}

/**
 * Eine Stellung eines ÖFFENTLICHEN Kalkulationsbuchs, so wie sie ein anonymer Aufrufer bekommt.
 *
 * **Ohne Lösung** — wie überall im Kalkulations-Modus: `BookPuzzle.Moves` taucht hier nicht auf,
 * höchstens der Vorlauf bis zum Trainingsstart (`setupMoves`). Es gibt bewusst keinen eigenen
 * Baum und keine Trainings-Werte: die liegen bei anonymen Nutzern im localStorage
 * (`calc-local.util.ts`), nicht auf dem Server.
 */
export interface CalcPublicPosition {
  id: number;
  round: string;
  title: string | null;
  chapter: string | null;
  fen: string;
  setupMoves: string;
  comment: string | null;
}

/** Ein öffentlich freigegebenes Kalkulationsbuch am Stück (ein Abruf, danach arbeitet alles lokal). */
export interface CalcPublicBook {
  bookId: number;
  displayName: string;
  isCalculation: boolean;
  positions: CalcPublicPosition[];
}

export type ChapterVideoStatus = 'None' | 'Ready' | 'Preparing' | 'Unavailable';

/** Review-Video vom eigenen Server: Stand + befristete Adresse (nur bei `Ready`). */
export interface ChapterVideo {
  status: ChapterVideoStatus;
  url: string | null;
  expiresAt: string | null;
}

/** Wie eine Speicherung hinausgeht. */
export interface CalcSendOptions {
  /** Die Seite wird gerade verlassen: die Anfrage muss das Entladen überleben. */
  leaving?: boolean;
  /** Kennung dieses Schreibvorgangs (Baum bzw. Festlegung/Bewertung). */
  writeId?: string;
}

/** Wie eine Bewertung/Zeit hinausgeht. */
export interface CalcReviewSendOptions extends CalcSendOptions {
  /** Nachgereichte Gerätekopie: Festlegung/Bewertung nur setzen, wenn der Server noch auf einem dieser Schreibvorgänge steht. */
  known?: (string | null)[];
}

/**
 * `keepalive` lässt die Anfrage das Entladen der Seite überleben (sonst bricht der Browser sie ab). Sie läuft weiter über den
 * HttpClient (fetch) und damit durch den Interceptor mit dem Token. `ngsw-bypass`: der Service Worker soll eine Anfrage nicht
 * weiterreichen müssen, deren Seite schon weg ist.
 */
function sendOptions(options?: CalcSendOptions): { keepalive?: boolean; headers?: Record<string, string> } {
  return options?.leaving ? { keepalive: true, headers: { 'ngsw-bypass': 'true' } } : {};
}

/**
 * Was der Kalkulations-Modus vom Speicher braucht — mehr nicht. Es gibt zwei Umsetzungen:
 * {@link CalculationService} (angemeldet, Server) und `LocalCalculationBackend` (anonym,
 * localStorage). Die Komponente kennt nur diese Schnittstelle und muss an keiner Stelle
 * „bin ich eingeloggt?" fragen.
 */
export interface CalcBackend {
  getBook(bookId: number): Observable<CalcBook>;
  getPosition(bookPuzzleId: number): Observable<CalcPosition>;
  saveTree(bookPuzzleId: number, treeJson: string, options?: CalcSendOptions): Observable<CalcTreeSaved>;
  deleteTree(bookPuzzleId: number, options?: CalcSendOptions): Observable<void>;
  saveReview(bookPuzzleId: number, patch: CalcReviewPatch, options?: CalcReviewSendOptions): Observable<CalcReviewSaved>;
}

/** HTTP-Zugang zum Kalkulations-Modus (`/api/calculations`). */
@Injectable({ providedIn: 'root' })
export class CalculationService implements CalcBackend {
  constructor(private http: HttpClient, private courseState: CourseStateService) {}

  /**
   * Stellungen eines ÖFFENTLICH freigegebenen Kalkulationsbuchs — der einzige anonym erreichbare
   * Weg in diesen Modus, und er ist rein LESEND. Der Server gated hart auf „Buch ist öffentlich
   * freigegeben" (Slug/IsPublic) und antwortet auf jede andere bookId mit 404; geschrieben wird
   * anonym gar nichts (siehe `calc-local.util.ts`).
   */
  getPublicBook(bookId: number): Observable<CalcPublicBook> {
    return this.http.get<CalcPublicBook>(`/api/calculations/books/${bookId}/public`);
  }

  getBook(bookId: number): Observable<CalcBook> {
    // Nebenbei den app-weiten Kurszugang nachziehen (Toolbar blendet damit „Trial" aus).
    return this.http.get<CalcBook>(`/api/calculations/books/${bookId}`)
      .pipe(tap(b => this.courseState.set(!!b.courseAccess)));
  }

  getPosition(bookPuzzleId: number): Observable<CalcPosition> {
    return this.http.get<CalcPosition>(`/api/calculations/positions/${bookPuzzleId}`);
  }

  /** Review-Video zum Kapitel dieser Stellung; jeder Aufruf stellt eine frische Adresse aus. */
  getChapterVideo(bookPuzzleId: number): Observable<ChapterVideo> {
    return this.http.get<ChapterVideo>(`/api/calculations/positions/${bookPuzzleId}/video`);
  }

  saveTree(bookPuzzleId: number, treeJson: string, options?: CalcSendOptions): Observable<CalcTreeSaved> {
    return this.http.put<CalcTreeSaved>(`/api/calculations/positions/${bookPuzzleId}`, { treeJson, treeWriteId: options?.writeId }, sendOptions(options));
  }

  deleteTree(bookPuzzleId: number, options?: CalcSendOptions): Observable<void> {
    return this.http.delete<void>(`/api/calculations/positions/${bookPuzzleId}`,
      { ...sendOptions(options), ...(options?.writeId ? { params: { treeWriteId: options.writeId } } : {}) });
  }

  /**
   * Setzt Festlegung/Stufe und meldet Rechenzeit — bewusst NEBEN dem Baum-Speichern (PATCH statt
   * PUT): der Baum ist für den Server opak und bis zu 256 KB groß, diese drei Werte sind eigene
   * Spalten (auswertbar) und ändern sich unabhängig von ihm. Gesendet werden nur die geänderten
   * Felder; `secondsDelta` wird serverseitig AUFADDIERT.
   */
  saveReview(bookPuzzleId: number, patch: CalcReviewPatch, options?: CalcReviewSendOptions): Observable<CalcReviewSaved> {
    return this.http.patch<CalcReviewSaved>(`/api/calculations/positions/${bookPuzzleId}`,
      { ...toReviewBody(patch), reviewWriteId: options?.writeId, knownReviewWriteIds: options?.known }, sendOptions(options));
  }
}
