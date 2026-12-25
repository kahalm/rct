using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rct.Api.Data;
using Rct.Api.DTOs;
using Rct.Api.Models;

namespace Rct.Api.Services;

/// <summary>
/// Kalkulations-Modus: der Nutzer bekommt reine Stellungen eines Buchs (FEN + optionaler
/// Kommentar) und legt zu jeder seinen EIGENEN Analysebaum an (<see cref="CalculationTree"/>).
/// Eine Lösung gibt es hier nicht — deshalb verlässt <see cref="BookPuzzle.Moves"/> in diesem
/// Pfad den Server nie vollständig: ausgeliefert wird höchstens der Vorlauf bis zum
/// Trainingsstart (<c>StartPly</c>), damit das Frontend die Aufgabenstellung nachstellen kann.
///
/// <para><b>Zugriff</b>: jeder AUTHENTIFIZIERTE Nutzer darf das Kalkulationsbuch lesen. Die
/// EINZIGE Prüfung ist, dass das Buch existiert UND als Kalkulationsbuch markiert ist
/// (<see cref="Book.IsCalculation"/>); sonst <see cref="KeyNotFoundException"/> → 404. Kein
/// CourseAccess-/Gruppen-/IsPublic-Gating (RCT kennt weder Kurse noch Gruppen), und keine
/// anonyme/öffentliche Lese-Öffnung — der Modus ist ausschließlich eingeloggt.</para>
/// </summary>
public class CalculationService
{
    /// <summary>Obergrenze für einen gespeicherten Baum (Zeichen). Großzügig — ein sehr ausführlich
    /// kommentierter Baum mit hunderten Zügen bleibt deutlich darunter; schützt vor Müll-Uploads.</summary>
    public const int MaxTreeJsonLength = 262_144;

    /// <summary>Deckel für EINE Zeit-Übertragung (Sekunden). Der Client schickt Deltas seit dem
    /// letzten Speichern; ein hängender/schlafender Client soll die Summe nicht sprengen.</summary>
    public const int MaxSecondsPerFlush = 3_600;

    /// <summary>Absolute Obergrenze der aufsummierten Rechenzeit EINER Stellung (~277 h). Verhindert,
    /// dass sich viele einzeln erlaubte Deltas zu einer absurden Kapitelsumme addieren.</summary>
    public const int MaxSecondsSpent = 1_000_000;

    /// <summary>Feldlängen der Festlegung (siehe <c>CalculationTree.ChosenSan/ChosenUci</c>) — länger
    /// ist kein Zug, sondern Müll und wird als 400 abgewiesen statt still abgeschnitten.</summary>
    public const int MaxChosenSanLength = 20;
    public const int MaxChosenUciLength = 10;

    /// <summary>Länge der Idempotenz-Marke eines Zeit-Deltas (<c>CalculationTree.SecondsToken</c>).
    /// Der Inhalt ist für den Server opak — nur die Länge wird geprüft.</summary>
    public const int MaxSecondsTokenLength = 64;

    /// <summary>So viele frühere Zeit-Marken bleiben je Stellung bekannt (<see cref="CalculationTree.SecondsTokenLog"/>).</summary>
    internal const int MaxSecondsTokenLog = 50;

    /// <summary>Länge der Kennung eines Schreibvorgangs (<see cref="CalculationTree.TreeWriteId"/>, <see cref="CalculationTree.ReviewWriteId"/>).</summary>
    public const int MaxWriteIdLength = 64;

    /// <summary>Höchstzahl der Stände, die eine nachgereichte Gerätekopie nennen darf (<see cref="PatchCalcMetaDto.KnownReviewWriteIds"/>).</summary>
    public const int MaxKnownWriteIds = 50;

    /// <summary>Review-Video der kapitel-losen Trial-Stellungen. Die Adresse geht nur an Admins,
    /// alle anderen bekommen die lokale Datei (siehe <see cref="VideoService"/>).</summary>
    public const string TrialVideoUrl = "https://www.youtube.com/watch?v=EgDwm7AOLTg";

    private readonly AppDbContext _db;
    private readonly RookHubAccessService _rookHub;
    private readonly TimeProvider _clock;

    public CalculationService(AppDbContext db, RookHubAccessService rookHub, TimeProvider? clock = null)
    {
        _db = db;
        _rookHub = rookHub;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Zugriffsregel des Kalkulations-Modus: ein Buch ist zugänglich, wenn es EXISTIERT und ein
    /// Kalkulationsbuch ist (<see cref="Book.IsCalculation"/>). Alles andere ist „nicht gefunden"
    /// (<see cref="KeyNotFoundException"/> → 404) — auch ein vorhandenes Nicht-Kalkulationsbuch,
    /// damit über diesen Pfad keine Lösung (<c>Moves</c>) herausgeht.
    /// </summary>
    private async Task EnsureBookAccessAsync(int bookId, CancellationToken ct = default)
    {
        var isCalculation = await _db.Books
            .Where(b => b.Id == bookId)
            .Select(b => (bool?)b.IsCalculation)
            .FirstOrDefaultAsync(ct);
        if (isCalculation != true)
            throw new KeyNotFoundException("Book not found.");
    }

    /// <summary>Kurs-Freischaltung + Tester-Status des Users. Kapitel-Stellungen sind nur mit
    /// Freischaltung sichtbar/beschreibbar (und ggf. erst ab ihrem Freischalt-Termin,
    /// <see cref="ChapterRelease"/>); die kapitel-losen Trial-Stellungen sieht jeder.</summary>
    private async Task<(bool HasCourse, bool IsTester)> GetCourseAccessAsync(int userId, CancellationToken ct)
    {
        var row = await _db.AppUsers.Where(u => u.Id == userId)
            .Select(u => new { u.CourseAccess, u.IsTester, u.RookHubUserId }).FirstOrDefaultAsync(ct);
        // Tester haben IMMER Kurszugang (User-Entscheid) — das Tester-Flag allein genuegt.
        var isTester = row?.IsTester ?? false;
        if (row is { CourseAccess: true } || isTester) return (true, isTester);
        // Sonst aus dem RookHub-Recht ABGELEITET — nie nach CourseAccess geschrieben, sonst liesse es sich
        // von einer Freischaltung von Hand nicht mehr unterscheiden.
        return (row?.RookHubUserId is { } rookHubId && await _rookHub.IsAllowedAsync(rookHubId), false);
    }

    /// <summary>Terminlogik eines Release-Eintrags: Allgemeinheit ab ReleaseAt, Tester schon ab
    /// TesterReleaseAt; ein fehlender Eintrag (null) heisst „sofort frei".</summary>
    private static bool IsChapterReleased(ChapterRelease? release, bool isTester, DateTime now)
        => release == null
           // Eintrag ganz ohne Termine (z. B. nur VideoUrl gesetzt) = sofort frei.
           || (release.ReleaseAt == null && release.TesterReleaseAt == null)
           || (release.ReleaseAt != null && release.ReleaseAt <= now)
           || (isTester && release.TesterReleaseAt != null && release.TesterReleaseAt <= now);

    /// <summary>Wirft 404 (nichts leaken), wenn die Position ein Kapitel traegt und der User es
    /// (noch) nicht sehen darf — fehlende Freischaltung ODER Termin in der Zukunft. Deckt auch
    /// geratene IDs ab (IDOR).</summary>
    private async Task EnsureChapterAccessAsync(int userId, bool isAdmin, int bookId, string? chapter, CancellationToken ct)
    {
        if (chapter == null || isAdmin) return;
        var (hasCourse, isTester) = await GetCourseAccessAsync(userId, ct);
        if (!hasCourse)
            throw new KeyNotFoundException("Position not found.");
        var release = await _db.ChapterReleases
            .FirstOrDefaultAsync(r => r.BookId == bookId && r.Chapter == chapter, ct);
        if (!IsChapterReleased(release, isTester, DateTime.UtcNow))
            throw new KeyNotFoundException("Position not found.");
    }

    /// <summary>Kopf + leichte Stellungsliste eines Buchs (ohne FEN/Kommentar/Züge) inkl. Markierung,
    /// zu welchen Stellungen der Nutzer schon einen Baum gespeichert hat, der drei Trainings-Werte
    /// je Stellung (Festlegung/Zeit/Bewertungsstufe) und der SERVERSEITIG gerechneten Kapitelsummen
    /// (Punkte IMMER mit ihrem Maximum). Reihenfolge wie im Kurs (Round → Id).</summary>
    public async Task<CalcBookDto> GetBookAsync(int userId, int bookId, bool isAdmin, CancellationToken ct = default)
    {
        await EnsureBookAccessAsync(bookId, ct);

        var book = await _db.Books.Where(b => b.Id == bookId)
            .Select(b => new { b.Id, b.DisplayName, b.IsCalculation })
            .FirstAsync(ct);

        // Ohne Kurs-Freischaltung nur die kapitel-losen Trial-Stellungen (Kapitel = der Kurs);
        // terminierte Kapitel erst ab ihrem Freischalt-Termin (Tester frueher, Admins immer).
        var (hasCourse, isTester) = isAdmin ? (true, true) : await GetCourseAccessAsync(userId, ct);
        var now = DateTime.UtcNow;
        var positions = await _db.BookPuzzles
            .Where(bp => bp.BookId == bookId
                && (bp.Chapter == null
                    || (hasCourse && (isAdmin || !_db.ChapterReleases.Any(r =>
                        r.BookId == bookId && r.Chapter == bp.Chapter
                        && !(r.ReleaseAt == null && r.TesterReleaseAt == null)
                        && !(r.ReleaseAt != null && r.ReleaseAt <= now)
                        && !(isTester && r.TesterReleaseAt != null && r.TesterReleaseAt <= now))))))
            .OrderBy(bp => bp.Round.Length).ThenBy(bp => bp.Round).ThenBy(bp => bp.Id)
            .Select(bp => new CalcPositionListItemDto
            {
                Id = bp.Id,
                Round = bp.Round,
                Title = bp.Title,
                Chapter = bp.Chapter,
            })
            .ToListAsync(ct);

        // Kapitel-Reihenfolge = RELEASE-Chronologie (User-Entscheid), nicht Round-Nummern:
        // Trial (ohne Kapitel) zuerst; dann Kapitel OHNE Termin in Anlage-Reihenfolge (der
        // aeltere Bestand); dann terminierte aufsteigend nach ReleaseAt (?? TesterReleaseAt).
        // Stabile Sortierung: INNERHALB eines Kapitels bleibt die Round-Ordnung von oben.
        var releaseRows = await _db.ChapterReleases.Where(r => r.BookId == bookId)
            .Select(r => new { r.Chapter, r.ReleaseAt, r.TesterReleaseAt })
            .ToListAsync(ct);
        var releaseDate = releaseRows.ToDictionary(r => r.Chapter, r => r.ReleaseAt ?? r.TesterReleaseAt);
        var rankByChapter = positions.Where(p => p.Chapter != null)
            .GroupBy(p => p.Chapter!)
            .ToDictionary(g => g.Key, g =>
            {
                var date = releaseDate.TryGetValue(g.Key, out var d) ? d : null;
                return date == null
                    ? (Tier: 1, Date: DateTime.MinValue, MinId: g.Min(p => p.Id))
                    : (Tier: 2, Date: date.Value, MinId: g.Min(p => p.Id));
            });
        (int Tier, DateTime Date, int MinId) RankOf(string? chapter)
            => chapter == null ? (0, DateTime.MinValue, 0) : rankByChapter[chapter];
        positions = positions
            .OrderBy(p => RankOf(p.Chapter).Tier)
            .ThenBy(p => RankOf(p.Chapter).Date)
            .ThenBy(p => RankOf(p.Chapter).MinId)
            .ToList();

        // Nur die Kennzahlen laden, NICHT das (bis zu 256 KB große) TreeJson — für die Liste zählt
        // bloß, OB ein Baum da ist.
        var rows = await _db.CalculationTrees
            .Where(t => t.UserId == userId && t.BookId == bookId)
            .Select(t => new
            {
                t.BookPuzzleId,
                HasTree = t.TreeJson != "",
                t.ChosenSan,
                t.ChosenUci,
                t.SecondsSpent,
                t.Grade,
            })
            .ToListAsync(ct);
        var byPuzzle = rows.ToDictionary(r => r.BookPuzzleId);

        foreach (var p in positions)
        {
            if (!byPuzzle.TryGetValue(p.Id, out var r)) continue;
            p.HasTree = r.HasTree;
            p.ChosenSan = r.ChosenSan;
            p.ChosenUci = r.ChosenUci;
            p.SecondsSpent = r.SecondsSpent;
            p.Grade = r.Grade;
            p.Points = r.Grade is int g ? CalculationGrades.PointsFor(g) : null;
        }

        var chapters = SummarizeChapters(positions);

        // Review-Videos je Kapitel — nur fuer Kapitel, die der User ueberhaupt sieht (die
        // Summaries stammen aus den bereits GEFILTERTEN Positionen; unsichtbare Kapitel
        // leaken so nichts). Die YouTube-Adresse selbst bekommen nur Admins.
        var videos = await _db.ChapterReleases
            .Where(r => r.BookId == bookId && r.VideoUrl != null)
            .Select(r => new { r.Chapter, r.VideoUrl })
            .ToListAsync(ct);
        foreach (var v in videos)
        {
            var sum = chapters.FirstOrDefault(c => c.Chapter == v.Chapter);
            if (sum == null) continue;
            sum.HasVideo = true;
            if (isAdmin) sum.VideoUrl = v.VideoUrl;
        }
        if (chapters.FirstOrDefault(c => c.Chapter == null) is { } trial)
        {
            trial.HasVideo = true;
            if (isAdmin) trial.VideoUrl = TrialVideoUrl;
        }

        return new CalcBookDto
        {
            BookId = book.Id,
            DisplayName = book.DisplayName,
            IsCalculation = book.IsCalculation,
            CourseAccess = hasCourse,
            // Letztes Kapitel der Release-Reihenfolge = juengster Termin (bzw. zuletzt
            // angelegtes terminloses) — konsistent zur angezeigten Kapitelfolge.
            NewestChapter = positions.Where(p => p.Chapter != null)
                .Select(p => p.Chapter).LastOrDefault(),
            GuidelinesSeen = await _db.AppUsers.Where(u => u.Id == userId)
                .Select(u => u.GuidelinesSeen).FirstOrDefaultAsync(ct),
            Positions = positions,
            Chapters = chapters,
            Points = chapters.Sum(c => c.Points),
            MaxPoints = chapters.Sum(c => c.MaxPoints),
            SecondsSum = chapters.Sum(c => c.SecondsSum),
        };
    }

    /// <summary>
    /// Kapitelsummen über die VOLLSTÄNDIGE Stellungsliste — bewusst auf dem Server, damit eine im
    /// Frontend gefilterte/gekürzte Anzeige die Summen nicht verfälscht. Reihenfolge = erstes
    /// Auftreten des Kapitels in der Liste; leerer/whitespace-Kapitelname zählt als „ohne Kapitel"
    /// (<c>null</c>).
    /// </summary>
    private static List<CalcChapterSummaryDto> SummarizeChapters(List<CalcPositionListItemDto> positions)
    {
        var order = new List<string?>();
        var byChapter = new Dictionary<string, CalcChapterSummaryDto>(StringComparer.Ordinal);
        const string NoChapterKey = "\0";       // eigener Schlüssel für „ohne Kapitel"

        foreach (var p in positions)
        {
            var chapter = string.IsNullOrWhiteSpace(p.Chapter) ? null : p.Chapter;
            var key = chapter ?? NoChapterKey;
            if (!byChapter.TryGetValue(key, out var sum))
            {
                sum = new CalcChapterSummaryDto { Chapter = chapter };
                byChapter[key] = sum;
                order.Add(chapter);
            }
            sum.PositionCount++;
            if (p.HasTree) sum.TreeCount++;
            if (!string.IsNullOrEmpty(p.ChosenSan)) sum.ChosenCount++;
            if (p.Grade is int grade) { sum.RatedCount++; sum.Points += CalculationGrades.PointsFor(grade); }
            sum.SecondsSum += p.SecondsSpent;
        }

        // Das Maximum hängt an ALLEN Stellungen des Kapitels, nicht an den bewerteten: „14 / 24"
        // soll sagen, wie viel im Kapitel überhaupt zu holen ist.
        foreach (var sum in byChapter.Values) sum.MaxPoints = CalculationGrades.MaxPointsFor(sum.PositionCount);

        return order.Select(c => byChapter[c ?? NoChapterKey]).ToList();
    }

    /// <summary>Eine Stellung inkl. eigenem Baum. Liefert NIE die Lösungszüge — nur den Vorlauf bis
    /// zum Trainingsstart (<c>StartPly</c>), sonst gar keine Züge.</summary>
    public async Task<CalcPositionDto> GetPositionAsync(int userId, int bookPuzzleId, bool isAdmin,
        CancellationToken ct = default)
    {
        var puzzle = await _db.BookPuzzles.FirstOrDefaultAsync(bp => bp.Id == bookPuzzleId, ct)
            ?? throw new KeyNotFoundException("Position not found.");
        var bookId = puzzle.BookId;
        await EnsureBookAccessAsync(bookId, ct);
        await EnsureChapterAccessAsync(userId, isAdmin, bookId, puzzle.Chapter, ct);

        var tree = await _db.CalculationTrees
            .FirstOrDefaultAsync(t => t.UserId == userId && t.BookPuzzleId == bookPuzzleId, ct);

        return new CalcPositionDto
        {
            Id = puzzle.Id,
            BookId = bookId,
            Round = puzzle.Round,
            Title = puzzle.Title,
            Chapter = puzzle.Chapter,
            Fen = puzzle.Fen,
            SetupMoves = SetupMoves(puzzle),
            Comment = puzzle.Comment,
            // Leeres TreeJson = Zeile existiert nur wegen Zeit/Festlegung/Bewertung ⇒ „kein Baum".
            TreeJson = string.IsNullOrEmpty(tree?.TreeJson) ? null : tree!.TreeJson,
            TreeUpdatedAt = string.IsNullOrEmpty(tree?.TreeJson) ? null : tree!.UpdatedAt,
            TreeWriteId = tree?.TreeWriteId,
            ReviewWriteId = tree?.ReviewWriteId,
            ChosenSan = tree?.ChosenSan,
            ChosenUci = tree?.ChosenUci,
            SecondsSpent = tree?.SecondsSpent ?? 0,
            Grade = tree?.Grade,
            Points = tree?.Grade is int grade ? CalculationGrades.PointsFor(grade) : null,
        };
    }

    /// <summary>YouTube-Adresse des Review-Videos zum Kapitel dieser Stellung (Trial = festes
    /// Video); <c>null</c> = kein Video. Zugriff wie bei <see cref="GetPositionAsync"/>. NUR intern
    /// verwenden — die Adresse darf nicht an Nicht-Admins hinaus.</summary>
    /// <exception cref="KeyNotFoundException">Unbekannt oder für den User nicht sichtbar.</exception>
    public async Task<string?> GetReviewVideoUrlAsync(int userId, int bookPuzzleId, bool isAdmin,
        CancellationToken ct = default)
    {
        var puzzle = await _db.BookPuzzles.Where(bp => bp.Id == bookPuzzleId)
            .Select(bp => new { bp.BookId, bp.Chapter }).FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Position not found.");
        await EnsureBookAccessAsync(puzzle.BookId, ct);
        await EnsureChapterAccessAsync(userId, isAdmin, puzzle.BookId, puzzle.Chapter, ct);
        if (string.IsNullOrWhiteSpace(puzzle.Chapter)) return TrialVideoUrl;
        return await _db.ChapterReleases
            .Where(r => r.BookId == puzzle.BookId && r.Chapter == puzzle.Chapter)
            .Select(r => r.VideoUrl).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Züge von der Header-FEN bis zur Aufgabenstellung. Bei <c>StartPly &gt;= 0</c> (Trainingsstart
    /// mitten in der Partie) sind das die Halbzüge <c>0..StartPly</c> — also ausdrücklich NUR der
    /// Vorlauf, nie der ab <c>StartPly+1</c> beginnende Lösungsweg. Sonst leer.
    /// </summary>
    internal static string SetupMoves(BookPuzzle puzzle) => SetupMoves(puzzle.Moves, puzzle.StartPly);

    /// <inheritdoc cref="SetupMoves(BookPuzzle)"/>
    /// <remarks>Überladung für Projektionen, die nur die beiden Felder laden (statt die ganze Zeile).</remarks>
    internal static string SetupMoves(string? moves, int startPly)
    {
        if (startPly < 0 || string.IsNullOrWhiteSpace(moves)) return string.Empty;
        var parts = moves.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Take(Math.Min(startPly + 1, parts.Length)));
    }

    /// <summary>Speichert (Upsert) den Analysebaum des Users zu einer Stellung; die drei
    /// Trainings-Werte dürfen im selben Aufruf mitkommen (siehe <see cref="ICalcMetaInput"/>).</summary>
    /// <exception cref="ArgumentException">Baum ist kein gültiges JSON oder zu groß, oder die
    /// Festlegung ist keine plausible Zugangabe (→ 400).</exception>
    public async Task<CalcPositionStateDto> SaveTreeAsync(int userId, int bookPuzzleId, SaveCalcTreeDto dto,
        bool isAdmin, CancellationToken ct = default)
    {
        var json = dto.TreeJson ?? string.Empty;
        if (json.Length > MaxTreeJsonLength)
            throw new ArgumentException($"Tree too large (max {MaxTreeJsonLength} characters).");
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("Tree must not be empty.");
        try { using var _ = JsonDocument.Parse(json); }
        catch (JsonException) { throw new ArgumentException("Tree is not valid JSON."); }
        ValidateMeta(dto);
        var writeId = WriteId(dto.TreeWriteId);

        var bookId = await EnsurePositionAccessAsync(userId, bookPuzzleId, isAdmin, ct);
        return await InUserTransactionAsync(userId, async () =>
        {
            var (tree, _) = await UpsertAsync(userId, bookId, bookPuzzleId, ct);
            tree.TreeJson = json;
            tree.TreeWriteId = writeId;
            tree.UpdatedAt = DateTime.UtcNow;
            await ApplyAndBookAsync(tree, dto, ct);
            await _db.SaveChangesAsync(ct);
            return State(tree);
        }, ct);
    }

    /// <summary>
    /// Ändert NUR die drei Trainings-Werte einer Stellung (Festlegung, Rechenzeit, Bewertungsstufe), ohne
    /// den Baum erneut zu übertragen — man kann sich festlegen oder sich bewerten, ohne am Baum
    /// etwas zu ändern, und Zeit fällt auch an, bevor der erste Zug im Baum steht. Legt die Zeile
    /// bei Bedarf mit LEEREM Baum an (zählt dann nirgends als „bearbeitet").
    /// </summary>
    /// <exception cref="ArgumentException">Unplausible Zugangabe (→ 400).</exception>
    public async Task<CalcPositionStateDto> PatchMetaAsync(int userId, int bookPuzzleId, PatchCalcMetaDto dto,
        bool isAdmin, CancellationToken ct = default)
    {
        ValidateMeta(dto);
        if (dto.KnownReviewWriteIds is { Count: > MaxKnownWriteIds })
            throw new ArgumentException($"Too many known write ids (max {MaxKnownWriteIds}).");
        // Ohne bestehende Zeile wird nur dann eine angelegt, wenn der Aufruf wirklich etwas ändert
        // (ein leerer PATCH soll keine Karteileichen erzeugen).
        var bookId = await EnsurePositionAccessAsync(userId, bookPuzzleId, isAdmin, ct);
        return await InUserTransactionAsync(userId, async () =>
        {
            var (tree, existed) = await UpsertAsync(userId, bookId, bookPuzzleId, ct);
            var changed = await ApplyAndBookAsync(tree, dto, ct, reviewToo: IsNextReviewWrite(tree, dto));
            if (!existed && !changed)
            {
                _db.CalculationTrees.Remove(tree);       // frisch angelegt, aber nichts drin: verwerfen
                return State(tree);
            }
            if (changed) tree.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return State(tree);
        }, ct);
    }

    /// <summary>
    /// Führt eine Schreibung in EINER Transaktion aus, je Konto nacheinander (Sperre auf der Kontozeile). Ohne die Sperre
    /// läse eine Wiederholung, die schon ankommt, während die erste Anfrage noch speichert, die Idempotenz-Marke im alten
    /// Stand, und zwei Stellungen zugleich überschrieben sich die Tagessumme.
    /// <para>Zugriffsprüfungen gehören DAVOR: sie können RookHub fragen, und dessen Antwort schreibt über eine andere
    /// Verbindung in dieselbe Kontozeile — hier drin wartete das auf sich selbst.</para>
    /// </summary>
    private Task<T> InUserTransactionAsync<T>(int userId, Func<Task<T>> work, CancellationToken ct) =>
        _db.InTransactionAsync(work, ct, lockUserId: userId);

    /// <summary>Wendet die Trainings-Werte an und bucht die dabei WIRKLICH neu angerechneten Sekunden auf den heutigen UTC-Tag
    /// (<see cref="TrainingDay"/>) — UTC, weil RookHub seine Trainingstage so schneidet.</summary>
    private async Task<bool> ApplyAndBookAsync(CalculationTree tree, ICalcMetaInput dto, CancellationToken ct, bool reviewToo = true)
    {
        var before = tree.SecondsSpent;
        var changed = ApplyMeta(tree, dto, reviewToo);
        var added = tree.SecondsSpent - before;
        if (added <= 0) return changed;

        var now = _clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var day = await _db.TrainingDays.FirstOrDefaultAsync(d => d.UserId == tree.UserId && d.Day == today, ct);
        if (day == null) _db.TrainingDays.Add(day = new TrainingDay { UserId = tree.UserId, Day = today });
        day.Seconds = Math.Min(day.Seconds + added, TrainingDay.MaxSeconds);
        return changed;
    }

    /// <summary>Darf der User diese Stellung bearbeiten? Sonst 404. Rückgabe: das Buch der Stellung.</summary>
    private async Task<int> EnsurePositionAccessAsync(int userId, int bookPuzzleId, bool isAdmin, CancellationToken ct)
    {
        var puzzle = await _db.BookPuzzles.FirstOrDefaultAsync(bp => bp.Id == bookPuzzleId, ct)
            ?? throw new KeyNotFoundException("Position not found.");
        var bookId = puzzle.BookId;
        await EnsureBookAccessAsync(bookId, ct);
        await EnsureChapterAccessAsync(userId, isAdmin, bookId, puzzle.Chapter, ct);
        return bookId;
    }

    /// <summary>Holt die Zeile des Users zu einer Stellung oder legt sie an.
    /// Rückgabe: die Zeile + ob sie schon existierte.</summary>
    private async Task<(CalculationTree Tree, bool Existed)> UpsertAsync(int userId, int bookId, int bookPuzzleId, CancellationToken ct)
    {
        var tree = await _db.CalculationTrees
            .FirstOrDefaultAsync(t => t.UserId == userId && t.BookPuzzleId == bookPuzzleId, ct);
        if (tree != null)
        {
            // Altzeilen aus einer Zeit vor gesetztem BookId heilen (defensiv, kostet nichts).
            tree.BookId = bookId;
            return (tree, true);
        }

        var now = DateTime.UtcNow;
        tree = new CalculationTree
        {
            UserId = userId,
            BookId = bookId,
            BookPuzzleId = bookPuzzleId,
            TreeJson = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.CalculationTrees.Add(tree);
        return (tree, false);
    }

    /// <summary>Prüft Bewertungsstufe + Festlegung. Beides wird bei Unsinn als 400 abgewiesen statt
    /// still zurechtgebogen: eine unbekannte Stufe ist ein Client-Fehler und ausdrücklich nicht
    /// „nicht gelöst" (Stufe 0), abgeschnittenes SAN wäre ein falscher Zug in den Daten.</summary>
    private static void ValidateMeta(ICalcMetaInput dto)
    {
        if (!dto.ClearGrade && dto.Grade is int grade && !CalculationGrades.IsValid(grade))
            throw new ArgumentException(
                $"Unknown grade {grade} (expected {CalculationGrades.Min}..{CalculationGrades.Max}).");
        if (dto.ChosenSan is { Length: > MaxChosenSanLength })
            throw new ArgumentException($"Chosen move (SAN) too long (max {MaxChosenSanLength} characters).");
        if (dto.ChosenUci is { Length: > MaxChosenUciLength })
            throw new ArgumentException($"Chosen move (UCI) too long (max {MaxChosenUciLength} characters).");
        if (dto.SecondsToken is { Length: > MaxSecondsTokenLength })
            throw new ArgumentException($"Seconds token too long (max {MaxSecondsTokenLength} characters).");
        WriteId(dto.ReviewWriteId);
    }

    /// <summary>Kennung eines Schreibvorgangs: die des Clients, sonst eine neue.</summary>
    private static string WriteId(string? fromClient)
    {
        if (fromClient is { Length: > MaxWriteIdLength })
            throw new ArgumentException($"Write id too long (max {MaxWriteIdLength} characters).");
        return string.IsNullOrWhiteSpace(fromClient) ? Guid.NewGuid().ToString("N") : fromClient;
    }

    /// <summary>Darf dieser Patch Festlegung/Bewertung setzen? Eine nachgereichte Gerätekopie nur, solange die Zeile auf einem
    /// Stand VOR ihr steht (<see cref="PatchCalcMetaDto.KnownReviewWriteIds"/>).</summary>
    internal static bool IsNextReviewWrite(CalculationTree tree, PatchCalcMetaDto dto) =>
        dto.KnownReviewWriteIds is not { } known || known.Contains(tree.ReviewWriteId);

    /// <summary>
    /// Überträgt die drei Trainings-Werte auf die Zeile. Weggelassene Felder bleiben unverändert.
    /// <list type="bullet">
    /// <item>Zeit wird AUFADDIERT (Delta), je Übertragung auf <see cref="MaxSecondsPerFlush"/> und
    /// in Summe auf <see cref="MaxSecondsSpent"/> gedeckelt; Negatives zählt als 0. Trägt der Patch
    /// eine Idempotenz-Marke (<c>SecondsToken</c>), zählt nur, was unter dieser Marke noch NICHT
    /// verbucht war — ein Retry addiert die Zeit also kein zweites Mal (siehe
    /// <see cref="ApplySeconds"/>).</item>
    /// <item>Die Bewertungsstufe wird gesetzt, wie sie kommt (vorher validiert, siehe
    /// <see cref="ValidateMeta"/>); <c>ClearGrade</c> setzt zurück auf <c>null</c> („noch nicht
    /// bewertet" ≠ Stufe 0 „nicht gelöst").</item>
    /// <item>Die Festlegung wird GESETZT: ein anderer Zug verschiebt sie, derselbe ist ein No-op;
    /// das Zurücknehmen macht der Client per <c>ClearChoice</c>.</item>
    /// </list>
    /// </summary>
    /// <returns><c>true</c>, wenn sich tatsächlich etwas geändert hat.</returns>
    internal static bool ApplyMeta(CalculationTree tree, ICalcMetaInput dto, bool reviewToo = true)
    {
        var changed = ApplySeconds(tree, dto);
        if (!reviewToo) return changed;

        if (dto.ClearGrade)
        {
            if (tree.Grade != null) { tree.Grade = null; changed = true; }
        }
        else if (dto.Grade is int grade)
        {
            if (tree.Grade != grade) { tree.Grade = grade; changed = true; }
        }

        if (dto.ClearChoice)
        {
            if (tree.ChosenSan != null || tree.ChosenUci != null)
            {
                tree.ChosenSan = null;
                tree.ChosenUci = null;
                changed = true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(dto.ChosenSan))
        {
            // SETZEN, nicht toggeln: genau EINE Festlegung je Stellung ⇒ ein anderes SAN verschiebt
            // sie, dasselbe SAN ist ein No-op. Das Zurücknehmen macht der Client selbst (er kennt
            // den Zustand) und schickt dafür ClearChoice.
            //
            // FRÜHER togglete der Server bei gleichem SAN auf null — das war NICHT idempotent: kam
            // die Anfrage an und ging nur die ANTWORT verloren, löschte der (identische) Retry die
            // gerade gesetzte Festlegung wieder. Anders als die Zeit (SecondsToken) hat die Wahl
            // keine Marke; ihre Idempotenz kommt allein daraus, dass SET wiederholbar ist.
            var san = dto.ChosenSan.Trim();
            var uci = string.IsNullOrWhiteSpace(dto.ChosenUci) ? null : dto.ChosenUci.Trim();
            if (!string.Equals(tree.ChosenSan, san, StringComparison.Ordinal)
                || !string.Equals(tree.ChosenUci, uci, StringComparison.Ordinal))
            {
                tree.ChosenSan = san;
                tree.ChosenUci = uci;
                changed = true;
            }
        }

        // Auch ohne sichtbare Änderung merken: wer den Stand bestätigt hat, ist der letzte Schreiber.
        if (dto.ClearGrade || dto.Grade != null || dto.ClearChoice || !string.IsNullOrWhiteSpace(dto.ChosenSan))
        {
            tree.ReviewWriteId = WriteId(dto.ReviewWriteId);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Trägt den ZEIT-Anteil eines Patches nach — der einzige Teil, der ADDIERT statt SETZT und
    /// deshalb als einziger wiederholungsfest gemacht werden muss.
    /// <para><b>Warum überhaupt:</b> „at least once". Kam die Anfrage beim Server an und ging nur die
    /// ANTWORT verloren (Timeout, Verbindungsabbruch, 502 vom Proxy), wiederholt der Client sie —
    /// ohne Marke würde die Zeit ein zweites Mal addiert und wäre still und dauerhaft zu groß.</para>
    /// <para><b>Wie:</b> Der Client vergibt je gemessenem Delta eine eindeutige Marke und schickt sie
    /// mit; die Zeile merkt sich die zuletzt verbuchte Marke samt der darunter angerechneten
    /// Sekunden und davor die letzten <see cref="MaxSecondsTokenLog"/> weiteren. Kommt dieselbe Marke wieder, zählt nur, was darunter noch nicht angerechnet war
    /// (identischer Retry ⇒ 0; ein beim Wiedereinreihen um neue Messungen GEWACHSENER Patch behält
    /// seine Marke ⇒ es zählt die Differenz). Marke fehlt = Alt-Verhalten, wird addiert.</para>
    /// </summary>
    /// <returns><c>true</c>, wenn Sekunden tatsächlich dazugekommen sind.</returns>
    private static bool ApplySeconds(CalculationTree tree, ICalcMetaInput dto)
    {
        if (dto.AddSeconds is not int add) return false;

        var token = string.IsNullOrWhiteSpace(dto.SecondsToken) ? null : dto.SecondsToken.Trim();
        var requested = Math.Max(0, add);
        var isLast = token != null && string.Equals(tree.SecondsToken, token, StringComparison.Ordinal);
        var log = token == null || isLast ? [] : ReadTokenLog(tree);
        var logged = token == null ? -1 : log.FindIndex(e => string.Equals(e.Token, token, StringComparison.Ordinal));
        var already = isLast ? tree.SecondsTokenApplied : logged >= 0 ? log[logged].Applied : 0;
        var delta = Math.Clamp(requested - already, 0, MaxSecondsPerFlush);

        var changed = false;
        if (delta > 0)
        {
            var total = (int)Math.Min((long)tree.SecondsSpent + delta, MaxSecondsSpent);
            if (total != tree.SecondsSpent) { tree.SecondsSpent = total; changed = true; }
        }
        // Die Marke NUR merken, wenn wirklich Zeit im Spiel war: sonst würde ein wirkungsloser
        // Patch (0 s) eine Karteileiche anlegen.
        //
        // Gemerkt wird, was TATSÄCHLICH angerechnet wurde (already + delta), NICHT das angeforderte
        // `requested`. Nur so bleibt ein über MaxSecondsPerFlush hinausgewachsener Patch über
        // mehrere Retries hinweg NACHHOLBAR: sonst setzte ein einziger Über-Cap-Send
        // SecondsTokenApplied = requested, und der Rest (requested − cap) wäre für immer
        // unterschlagen, weil der nächste Retry `already == requested` sähe. Im Normalfall
        // (requested ≤ cap) ist already + delta == requested — unverändert.
        var applied = already + delta;
        if (token == null || requested == 0 || ((isLast || logged >= 0) && already == applied)) return changed;
        if (logged >= 0)
        {
            log[logged] = new(token, applied);     // ältere Marke, inzwischen gewachsen: sie bleibt an ihrem Platz
            tree.SecondsTokenLog = JsonSerializer.Serialize(log);
            return true;
        }
        if (!isLast && tree.SecondsToken is { } previous)
        {
            log.Add(new(previous, tree.SecondsTokenApplied));
            if (log.Count > MaxSecondsTokenLog) log.RemoveRange(0, log.Count - MaxSecondsTokenLog);
            tree.SecondsTokenLog = JsonSerializer.Serialize(log);
        }
        tree.SecondsToken = token;
        tree.SecondsTokenApplied = applied;
        return true;
    }

    /// <summary>Eine frühere Zeit-Marke und was unter ihr verbucht ist (<see cref="CalculationTree.SecondsTokenLog"/>).</summary>
    internal sealed record SecondsTokenEntry(string Token, int Applied);

    private static List<SecondsTokenEntry> ReadTokenLog(CalculationTree tree) =>
        string.IsNullOrEmpty(tree.SecondsTokenLog) ? [] : JsonSerializer.Deserialize<List<SecondsTokenEntry>>(tree.SecondsTokenLog) ?? [];

    private static CalcPositionStateDto State(CalculationTree tree) => new()
    {
        BookPuzzleId = tree.BookPuzzleId,
        UpdatedAt = tree.UpdatedAt,
        ReviewWriteId = tree.ReviewWriteId,
        HasTree = !string.IsNullOrEmpty(tree.TreeJson),
        ChosenSan = tree.ChosenSan,
        ChosenUci = tree.ChosenUci,
        SecondsSpent = tree.SecondsSpent,
        Grade = tree.Grade,
        Points = tree.Grade is int grade ? CalculationGrades.PointsFor(grade) : null,
    };

    /// <summary>Kapitel-Authoring (nur Admin, Controller prüft): hängt geparste FEN-Stellungen als
    /// neues/erweitertes Kapitel an ein Kalkulationsbuch. Rounds laufen JE KAPITEL ab der nächsten
    /// freien Nummer weiter; Titel werden fortlaufend vergeben. Gibt die Zahl der angelegten
    /// Stellungen zurück. Buch muss existieren und ein Kalkulationsbuch sein (sonst 404).</summary>
    public async Task<int> AddChapterPositionsAsync(int bookId, string chapter,
        IReadOnlyList<FenListParser.ParsedFen> positions,
        DateTime? releaseAt = null, DateTime? testerReleaseAt = null, string? videoUrl = null,
        CancellationToken ct = default)
    {
        var isCalc = await _db.Books.Where(b => b.Id == bookId).Select(b => (bool?)b.IsCalculation).FirstOrDefaultAsync(ct);
        if (isCalc != true) throw new KeyNotFoundException("Book not found.");

        var name = chapter.Trim();
        if (name.Length is 0 or > 200) throw new ArgumentException("Chapter name must be 1-200 characters.");

        // Nächste freie Round-Nummer INNERHALB des Kapitels (Rounds sind Strings; numerisch parsen).
        var existingRounds = await _db.BookPuzzles
            .Where(bp => bp.BookId == bookId && bp.Chapter == name)
            .Select(bp => bp.Round).ToListAsync(ct);
        var next = existingRounds.Select(r => int.TryParse(r, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;

        foreach (var p in positions)
        {
            _db.BookPuzzles.Add(new BookPuzzle
            {
                BookId = bookId,
                Round = next.ToString(),
                Fen = p.Fen,
                Moves = string.Empty,
                StartPly = 0,
                Title = $"Position {next}",
                Chapter = name,
                Comment = p.Comment,
            });
            next++;
        }
        // Termine/Video: nur anfassen, wenn beim Anlegen etwas mitgegeben wurde —
        // ein Nachschub ohne Angaben laesst bestehende Metadaten unveraendert.
        if (releaseAt != null || testerReleaseAt != null || !string.IsNullOrWhiteSpace(videoUrl))
            await UpsertChapterReleaseAsync(bookId, name, releaseAt, testerReleaseAt, videoUrl, ct);

        await _db.SaveChangesAsync(ct);
        return positions.Count;
    }

    /// <summary>Kapitel-Uebersicht fuers Admin-Authoring (Name, Umfang, Termine).</summary>
    public async Task<List<ChapterInfoDto>> GetChaptersAsync(int bookId, CancellationToken ct = default)
    {
        await EnsureBookAccessAsync(bookId, ct);
        var counts = await _db.BookPuzzles
            .Where(bp => bp.BookId == bookId && bp.Chapter != null)
            .GroupBy(bp => bp.Chapter!)
            .Select(g => new { Chapter = g.Key, Count = g.Count(), MinId = g.Min(bp => bp.Id) })
            .ToListAsync(ct);
        var releases = await _db.ChapterReleases.Where(r => r.BookId == bookId).ToListAsync(ct);
        var byChapter = releases.ToDictionary(r => r.Chapter);
        // Gleiche Ordnung wie im Trainer: terminlose nach Anlage, dann ReleaseAt aufsteigend.
        return counts
            .OrderBy(c => byChapter.TryGetValue(c.Chapter, out var rel)
                && (rel.ReleaseAt ?? rel.TesterReleaseAt) != null ? 2 : 1)
            .ThenBy(c => byChapter.TryGetValue(c.Chapter, out var rel)
                ? (rel.ReleaseAt ?? rel.TesterReleaseAt ?? DateTime.MinValue) : DateTime.MinValue)
            .ThenBy(c => c.MinId)
            .Select(c => new ChapterInfoDto
            {
                Chapter = c.Chapter,
                Positions = c.Count,
                ReleaseAt = byChapter.TryGetValue(c.Chapter, out var r) ? r.ReleaseAt : null,
                TesterReleaseAt = byChapter.TryGetValue(c.Chapter, out var r2) ? r2.TesterReleaseAt : null,
                VideoUrl = byChapter.TryGetValue(c.Chapter, out var r3) ? r3.VideoUrl : null,
            })
            .ToList();
    }

    /// <summary>Die Stellungen EINES Kapitels (NUR Admin-Authoring): FEN + Kommentar + Zahl der
    /// daran haengenden Analysen — Grundlage fuers Bearbeiten (Memo-Text im Frontend).</summary>
    /// <exception cref="KeyNotFoundException">Buch oder Kapitel unbekannt.</exception>
    public async Task<List<ChapterPositionDto>> GetChapterPositionsAsync(int bookId, string chapter,
        CancellationToken ct = default)
    {
        await EnsureBookAccessAsync(bookId, ct);
        var name = (chapter ?? string.Empty).Trim();
        var rows = await _db.BookPuzzles
            .Where(bp => bp.BookId == bookId && bp.Chapter == name)
            .OrderBy(bp => bp.Round.Length).ThenBy(bp => bp.Round).ThenBy(bp => bp.Id)
            .Select(bp => new ChapterPositionDto
            {
                Id = bp.Id,
                Round = bp.Round,
                Fen = bp.Fen,
                Comment = bp.Comment,
                // Eine Zeile, deren Baum verworfen wurde und die sonst nichts trägt, ist keine Analyse.
                Trees = _db.CalculationTrees.Count(t => t.BookPuzzleId == bp.Id
                    && (t.TreeJson != "" || t.SecondsSpent > 0 || t.Grade != null || t.ChosenSan != null)),
            })
            .ToListAsync(ct);
        if (rows.Count == 0) throw new KeyNotFoundException("Chapter not found.");
        return rows;
    }

    /// <summary>
    /// Ersetzt den Inhalt eines Kapitels durch die uebergebene Liste (Admin-Bearbeiten) und setzt
    /// Name/Termine/Video. Eine Stellung mit UNVERAENDERTER FEN behaelt ihre Id — und damit alle
    /// Analysen, Festlegungen und Zeiten, die daran haengen; nur wirklich verschwundene Stellungen
    /// werden samt ihrer Analysen geloescht (FK ist Restrict, die Baeume muessen zuerst weg).
    /// Rounds/Titel werden in Listenreihenfolge neu vergeben. Alles in einer Transaktion: scheitert das Speichern,
    /// bleiben auch die Analysen.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Buch/Kapitel unbekannt.</exception>
    /// <exception cref="ArgumentException">Leerer Name oder leere Liste.</exception>
    /// <exception cref="InvalidOperationException">Umbenennen auf ein bestehendes Kapitel.</exception>
    public async Task<(int Kept, int Added, int Removed)> ReplaceChapterAsync(int bookId,
        string originalChapter, string chapter, IReadOnlyList<FenListParser.ParsedFen> positions,
        DateTime? releaseAt, DateTime? testerReleaseAt, string? videoUrl, CancellationToken ct = default)
    {
        var isCalc = await _db.Books.Where(b => b.Id == bookId).Select(b => (bool?)b.IsCalculation).FirstOrDefaultAsync(ct);
        if (isCalc != true) throw new KeyNotFoundException("Book not found.");

        var oldName = (originalChapter ?? string.Empty).Trim();
        var name = (chapter ?? string.Empty).Trim();
        if (name.Length is 0 or > 200) throw new ArgumentException("Chapter name must be 1-200 characters.");
        // Ein leeres Kapitel waere ein Loeschen mit der falschen Geste — dafuer gibt es keinen Weg.
        if (positions.Count == 0) throw new ArgumentException("A chapter needs at least one position.");

        return await _db.InTransactionAsync(
            () => ReplaceChapterCoreAsync(bookId, oldName, name, positions, releaseAt, testerReleaseAt, videoUrl, ct), ct);
    }

    private async Task<(int Kept, int Added, int Removed)> ReplaceChapterCoreAsync(int bookId,
        string oldName, string name, IReadOnlyList<FenListParser.ParsedFen> positions,
        DateTime? releaseAt, DateTime? testerReleaseAt, string? videoUrl, CancellationToken ct)
    {
        var existing = await _db.BookPuzzles
            .Where(bp => bp.BookId == bookId && bp.Chapter == oldName)
            .OrderBy(bp => bp.Id).ToListAsync(ct);
        if (existing.Count == 0) throw new KeyNotFoundException("Chapter not found.");
        if (!string.Equals(name, oldName, StringComparison.Ordinal)
            && await _db.BookPuzzles.AnyAsync(bp => bp.BookId == bookId && bp.Chapter == name, ct))
            throw new InvalidOperationException("A chapter with that name already exists.");

        // FEN -> noch freie Alt-Zeilen (Duplikate der gleichen Stellung der Reihe nach vergeben).
        var freeByFen = existing.GroupBy(bp => bp.Fen, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new Queue<BookPuzzle>(g), StringComparer.Ordinal);
        var kept = new HashSet<int>();
        var round = 1;
        var added = 0;
        foreach (var p in positions)
        {
            BookPuzzle? row = null;
            if (freeByFen.TryGetValue(p.Fen, out var queue) && queue.Count > 0) row = queue.Dequeue();
            if (row == null)
            {
                row = new BookPuzzle { BookId = bookId, Fen = p.Fen, Moves = string.Empty, StartPly = 0 };
                _db.BookPuzzles.Add(row);
                added++;
            }
            else kept.Add(row.Id);
            row.Chapter = name;
            row.Round = round.ToString();
            row.Title = $"Position {round}";
            row.Comment = p.Comment;
            round++;
        }

        var obsolete = existing.Where(bp => !kept.Contains(bp.Id)).ToList();
        if (obsolete.Count > 0)
        {
            var ids = obsolete.Select(bp => bp.Id).ToList();
            // Baeume sind NICHT getrackt -> ExecuteDelete ist hier sicher (und laedt kein LONGTEXT);
            // die Stellungen selbst gehen ueber den ChangeTracker, damit SaveChanges die
            // Reihenfolge gegen den Restrict-FK einhaelt.
            await _db.CalculationTrees.Where(t => ids.Contains(t.BookPuzzleId)).ExecuteDeleteAsync(ct);
            _db.BookPuzzles.RemoveRange(obsolete);
        }

        // Metadaten: bestehenden Eintrag MITZIEHEN (Umbenennung), sonst legte der Upsert auf den
        // neuen Namen einen zweiten an und der alte blieb als Waise stehen.
        var wantsMeta = releaseAt != null || testerReleaseAt != null || !string.IsNullOrWhiteSpace(videoUrl);
        var release = await _db.ChapterReleases
            .FirstOrDefaultAsync(r => r.BookId == bookId && r.Chapter == oldName, ct);
        if (release == null && wantsMeta)
        {
            release = new ChapterRelease { BookId = bookId, Chapter = name };
            _db.ChapterReleases.Add(release);
        }
        if (release != null)
        {
            if (!wantsMeta) _db.ChapterReleases.Remove(release);   // alles leer = sofort frei
            else
            {
                release.Chapter = name;
                release.ReleaseAt = releaseAt;
                release.TesterReleaseAt = testerReleaseAt;
                release.VideoUrl = string.IsNullOrWhiteSpace(videoUrl) ? null : videoUrl.Trim();
            }
        }

        await _db.SaveChangesAsync(ct);
        return (kept.Count, added, obsolete.Count);
    }

    /// <summary>Freischalt-Termine eines Kapitels setzen; beide null loescht den Eintrag
    /// (Kapitel sofort fuer alle Freigeschalteten sichtbar). 404 bei unbekanntem Kapitel.</summary>
    public async Task SetChapterReleaseAsync(int bookId, string chapter,
        DateTime? releaseAt, DateTime? testerReleaseAt, string? videoUrl, CancellationToken ct = default)
    {
        await EnsureBookAccessAsync(bookId, ct);
        if (!await _db.BookPuzzles.AnyAsync(bp => bp.BookId == bookId && bp.Chapter == chapter, ct))
            throw new KeyNotFoundException("Chapter not found.");

        if (releaseAt == null && testerReleaseAt == null && string.IsNullOrWhiteSpace(videoUrl))
        {
            await _db.ChapterReleases
                .Where(r => r.BookId == bookId && r.Chapter == chapter).ExecuteDeleteAsync(ct);
            return;
        }
        await UpsertChapterReleaseAsync(bookId, chapter, releaseAt, testerReleaseAt, videoUrl, ct);
        await _db.SaveChangesAsync(ct);
    }

    private async Task UpsertChapterReleaseAsync(int bookId, string chapter,
        DateTime? releaseAt, DateTime? testerReleaseAt, string? videoUrl, CancellationToken ct)
    {
        var release = await _db.ChapterReleases
            .FirstOrDefaultAsync(r => r.BookId == bookId && r.Chapter == chapter, ct);
        if (release == null)
        {
            release = new ChapterRelease { BookId = bookId, Chapter = chapter };
            _db.ChapterReleases.Add(release);
        }
        release.ReleaseAt = releaseAt;
        release.TesterReleaseAt = testerReleaseAt;
        release.VideoUrl = string.IsNullOrWhiteSpace(videoUrl) ? null : videoUrl.Trim();
    }

    /// <summary>
    /// Löscht den eigenen Baum zu einer Stellung. Idempotent (kein Baum → einfach nichts).
    /// <para>Die Zeile bleibt mit LEEREM Baum stehen: „Baum verwerfen" heißt Analyse neu anfangen, nicht die schon
    /// investierte Zeit und die eigene Bewertung stillschweigend wegwerfen. Und an ihrer <c>TreeWriteId</c> erkennt ein
    /// anderes Gerät mit einer älteren Kopie, dass der Server weiter ist.</para>
    /// </summary>
    /// <exception cref="ArgumentException">Kennung zu lang (→ 400).</exception>
    public async Task DeleteTreeAsync(int userId, int bookPuzzleId, bool isAdmin, CancellationToken ct = default,
        string? treeWriteId = null)
    {
        var writeId = WriteId(treeWriteId);
        var bookId = await _db.CalculationTrees.Where(t => t.UserId == userId && t.BookPuzzleId == bookPuzzleId)
            .Select(t => (int?)t.BookId).FirstOrDefaultAsync(ct);
        if (bookId == null) return;
        await EnsureBookAccessAsync(bookId.Value, ct);

        await InUserTransactionAsync(userId, async () =>
        {
            var tree = await _db.CalculationTrees
                .FirstOrDefaultAsync(t => t.UserId == userId && t.BookPuzzleId == bookPuzzleId, ct);
            if (tree == null) return false;
            if (tree.TreeJson.Length > 0) tree.UpdatedAt = DateTime.UtcNow;
            tree.TreeJson = string.Empty;
            tree.TreeWriteId = writeId;
            await _db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }
}
