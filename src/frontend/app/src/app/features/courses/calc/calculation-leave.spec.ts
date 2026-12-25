import { provideHttpClient, withFetch } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { CalcTree, addMove, createTree, deserializeTree, serializeTree, setComment } from './calc-tree.util';
import { CalculationComponent } from './calculation.component';
import { CalcPosition, CalcReviewSaved, CalculationService } from './calculation.service';

const START = 'rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1';
const POS = 77;
const URL = `/api/calculations/positions/${POS}`;

function pos(treeJson: string | null = null, treeWriteId: string | null = null, reviewWriteId: string | null = null): CalcPosition {
  return { id: POS, bookId: 1, round: '1', title: null, chapter: null, fen: START, setupMoves: '', comment: null,
    treeJson, treeUpdatedAt: treeJson ? '2026-12-01T10:00:00Z' : null, treeWriteId, reviewWriteId };
}
function treeOf(...sans: string[]): CalcTree {
  const t = createTree(START);
  for (const san of sans) addMove(t, t.rootId, { san, uci: san, fen: 'x' });
  return t;
}
function bigTree(): CalcTree {
  const t = treeOf('e4');
  setComment(t, t.nodes.find(n => n.id !== t.rootId)!.id, 'ä'.repeat(40_000));
  return t;
}
const V1 = serializeTree(treeOf('e4'));
const V2 = serializeTree(treeOf('e4', 'd4'));

/** Seite verlassen (Neuladen, Tab schließen): Gemessenes und Gezeichnetes kommt an oder liegt bis zum nächsten Besuch bereit. */
describe('Kalkulations-Modus beim Verlassen der Seite', () => {
  let http: HttpTestingController;

  /** Eine geöffnete Seite für ein Konto; die Dienste, die nur die Ansicht braucht, sind Attrappen. */
  function page(userId = 5) {
    const snackbar = { warn: jasmine.createSpy('warn'), quick: jasmine.createSpy('quick') };
    const auth = { isLoggedIn: true, currentUser: { userId } };
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const c: any = new CalculationComponent({} as never, { url: '/' } as never, TestBed.inject(CalculationService), {} as never,
      snackbar as never, { instant: (k: string) => k } as never, auth as never, {} as never);
    c.useLedger();
    c.positions = [{ id: POS, round: '1', title: null, chapter: null, hasTree: false, chosenSan: null, chosenUci: null, secondsSpent: 0, grade: null }];
    return {
      c,
      open: (p: CalcPosition) => { c.position = p; c.applyPosition(p); },
      draw: (t: CalcTree) => { c.tree = t; c.markDirty(); },
      measure: (seconds: number) => { c.watchPositionId = POS; c.watch = { stop: () => seconds, start: () => undefined, elapsedSeconds: seconds }; },
    };
  }
  const open = (method: string): TestRequest[] => http.match(r => r.method === method && r.url === URL).filter(r => !r.cancelled);
  const copies = () => Object.keys(localStorage).filter(k => k.startsWith('rct_calc_unload_') || k.startsWith('rct_calc_review_'));
  const clear = () => copies().forEach(k => localStorage.removeItem(k));
  /** Nächster Besuch: Buch geladen, frühere Kopien werden nachgereicht. */
  function visit(p: CalcPosition, userId = 5) {
    const next = page(userId);
    next.c.recoverReviews();
    next.open(p);
    return next;
  }
  const saved = (review: Partial<CalcReviewSaved> = {}) =>
    ({ bookPuzzleId: POS, chosenSan: null, chosenUci: null, secondsSpent: 0, grade: null, reviewWriteId: null, ...review });

  beforeEach(() => {
    clear();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideHttpClient(withFetch()), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(clear);

  it('schickt Baum und gemessene Zeit so, dass die Anfragen das Entladen überleben', () => {
    const p = page();
    p.open(pos());
    p.draw(treeOf('e4'));
    p.measure(42);
    p.c.onPageHide();

    const [tree] = open('PUT');
    const [review] = open('PATCH');
    expect(tree.request.keepalive).toBeTrue();
    expect(tree.request.body).toEqual({ treeJson: V1, treeWriteId: jasmine.any(String) });
    expect(review.request.keepalive).toBeTrue();
    expect(review.request.body).toEqual(jasmine.objectContaining({ addSeconds: 42, secondsToken: jasmine.any(String) }));
    clearTimeout(p.c.saveTimer);
  });

  it('ein während des ersten Speicherns geleerter Baum wird am Server gelöscht und zählt nicht als bearbeitet', () => {
    const p = page();
    p.open(pos());
    p.draw(treeOf('e4'));
    p.c.flushSave();
    const [save] = open('PUT');
    p.draw(createTree(START));
    p.c.flushSave();
    expect(http.match(r => r.method === 'DELETE')).withContext('erst nach der Antwort').toEqual([]);

    save.flush({ bookPuzzleId: POS, updatedAt: '2026-12-01T11:00:00Z' });
    expect(p.c.positions[0].hasTree).toBeFalse();
    const deletes = http.match(r => r.method === 'DELETE' && r.url.startsWith(URL));
    expect(deletes.length).toBe(1);
    deletes[0].flush(null);
    expect([p.c.positions[0].hasTree, p.c.hadStoredTree, p.c.saving]).toEqual([false, false, false]);

    p.draw(treeOf('d4'));
    p.c.flushSave();
    open('PUT')[0].flush({ bookPuzzleId: POS, updatedAt: '2026-12-01T12:00:00Z' });
    expect(p.c.positions[0].hasTree).toBeTrue();
  });

  it('überholt eine noch laufende Speicherung; die Zeit behält ihre Marke', () => {
    const p = page();
    p.open(pos());
    p.draw(treeOf('e4'));
    p.c.flushSave();
    p.c.queueReview(POS, { secondsDelta: 10, secondsToken: 'marke-1' });
    p.draw(treeOf('e4', 'd4'));
    p.measure(5);
    p.c.onPageHide();

    const trees = open('PUT');
    const reviews = open('PATCH');
    expect(trees.length).toBe(1);
    expect([trees[0].request.keepalive, trees[0].request.body.treeJson]).toEqual([true, V2]);
    expect(reviews.length).toBe(1);
    expect(reviews[0].request.keepalive).toBeTrue();
    expect(reviews[0].request.body).toEqual(jasmine.objectContaining({ addSeconds: 15, secondsToken: 'marke-1' }));
  });

  it('ein Baum über der Grenze von keepalive liegt als Gerätekopie bereit und wird beim nächsten Besuch gespeichert', () => {
    const first = page();
    first.open(pos());
    first.draw(bigTree());
    first.measure(7);
    first.c.onPageHide();
    expect(open('PATCH')[0].request.keepalive).withContext('die kleine Meldung passt trotzdem').toBeTrue();
    expect(open('PUT').some(r => r.request.keepalive)).toBeFalse();

    const next = page();
    next.open(pos());
    expect(next.c.tree).toEqual(deserializeTree(serializeTree(bigTree()), START));
    const [again] = http.match(r => r.method === 'PUT' && r.url === URL).slice(-1);
    again.flush({ bookPuzzleId: POS, updatedAt: '2026-12-01T11:00:00Z' });
    expect(copies().filter(k => k.startsWith('rct_calc_unload_'))).toEqual([]);
  });

  it('eine Gerätekopie ersetzt keinen Stand, der seither anderswo gespeichert wurde, und gehört nur ihrem Konto', () => {
    const first = page();
    first.open(pos());
    first.draw(treeOf('e4'));
    first.measure(9);
    first.c.onPageHide();
    http.match(() => true);

    const other = visit(pos(), 6);
    expect(serializeTree(other.c.tree)).toBe(serializeTree(createTree(START)));
    expect([...open('PUT'), ...open('PATCH')]).toEqual([]);

    const next = page();
    next.open(pos(V2, 'anderswo'));
    expect(serializeTree(next.c.tree)).toBe(V2);
    expect(open('PUT')).toEqual([]);
  });

  it('kam die Kopie an, bleibt ein seither anderswo geleerter Baum leer', () => {
    const first = page();
    first.open(pos());
    first.draw(treeOf('e4'));
    first.c.onPageHide();
    http.match(() => true);          // angekommen, aber die Antwort sieht niemand mehr

    const next = visit(pos(null, 'anderswo-geleert'));
    expect(serializeTree(next.c.tree)).toBe(serializeTree(createTree(START)));
    expect(open('PUT')).toEqual([]);
    expect(copies()).toEqual([]);
  });

  it('kam die Kopie an, bleibt ein seither anderswo zurückgenommener Zug zurückgenommen', () => {
    const first = page();
    first.open(pos(V1, 'w1'));
    first.draw(treeOf('e4', 'd4'));
    first.c.onPageHide();
    http.match(() => true);

    const next = visit(pos(V1, 'anderswo'));   // derselbe Inhalt wie vor der Kopie
    expect(serializeTree(next.c.tree)).toBe(V1);
    expect(open('PUT')).toEqual([]);
    expect(copies()).toEqual([]);
  });

  it('kam nichts an, reicht der nächste Besuch Zeit, Festlegung und Bewertung nach — mit derselben Marke', () => {
    const first = page();
    first.open(pos(null, null, 'r1'));
    first.c.setReview({ grade: 3 });
    first.measure(42);
    first.c.onPageHide();
    const [lost] = open('PATCH');
    expect(lost.request.body).toEqual(jasmine.objectContaining({ grade: 3, addSeconds: 42 }));

    const next = visit(pos(null, null, 'r1'));
    const [again] = open('PATCH');
    expect(again.request.body).toEqual(jasmine.objectContaining({ grade: 3, addSeconds: 42, secondsToken: lost.request.body.secondsToken }));
    expect(again.request.body.knownReviewWriteIds[0]).toBe('r1');
    expect(again.request.body.knownReviewWriteIds).not.toContain(again.request.body.reviewWriteId);
    again.flush(saved({ grade: 3, secondsSpent: 42, reviewWriteId: again.request.body.reviewWriteId }));
    expect([next.c.review.grade, next.c.review.secondsSpent]).toEqual([3, 42]);
    expect(copies()).toEqual([]);
  });

  it('was schon beim Speichern scheiterte, liegt bereit; die Bestätigung räumt es weg', () => {
    const p = page();
    p.open(pos());
    p.c.queueReview(POS, { secondsDelta: 10, secondsToken: 'marke-1' });
    open('PATCH')[0].error(new ProgressEvent('error'));
    expect(copies().length).toBe(1);

    p.c.queueReview(POS, { grade: 2 });
    const [again] = open('PATCH');
    expect(again.request.body).toEqual(jasmine.objectContaining({ addSeconds: 10, secondsToken: 'marke-1', grade: 2 }));
    again.flush(saved({ grade: 2, secondsSpent: 10, reviewWriteId: again.request.body.reviewWriteId }));
    expect(copies()).toEqual([]);
  });

  it('eine Kopie ohne Antwort bleibt liegen, und die eines zweiten Tabs ersetzt sie nicht', () => {
    for (const seconds of [5, 7]) {
      const p = page();
      p.open(pos());
      p.measure(seconds);
      p.c.onPageHide();
      http.match(() => true);
    }
    expect(copies().length).toBe(2);

    visit(pos());
    open('PATCH')[0].error(new ProgressEvent('error'));
    open('PATCH')[0].flush(saved({ secondsSpent: 5 }));
    expect(copies().length).toBe(1);
  });

  it('nach der Rückkehr aus dem Hintergrund läuft die Uhr weiter', () => {
    const p = page();
    p.open(pos());
    p.c.timerRunning = true;
    p.measure(3);
    p.c.onPageHide();
    expect(p.c.watchPositionId).toBeNull();
    p.c.onPageShow({ persisted: true } as PageTransitionEvent);
    expect(p.c.watchPositionId).toBe(POS);
  });
});
