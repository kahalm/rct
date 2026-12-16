namespace Rct.Api.Models;

/// <summary>
/// Aktive Rechenzeit eines Kontos an EINEM UTC-Tag, über alle Stellungen. Entsteht in derselben Transaktion wie die Buchung auf
/// <see cref="CalculationTree.SecondsSpent"/> (<c>CalculationService</c>); ältere Gesamtsummen haben keine Tage und fehlen hier.
/// Verbundene Konten melden diese Tage an RookHub (<c>RookHubTrainingSync</c>).
/// </summary>
public class TrainingDay
{
    public const int MaxSeconds = 24 * 3600;

    public int Id { get; set; }

    public int UserId { get; set; }
    public AppUser? User { get; set; }

    public DateOnly Day { get; set; }
    public int Seconds { get; set; }

    /// <summary>Zuletzt von RookHub bestätigte Summe. Kleiner als <see cref="Seconds"/> = noch zu melden.</summary>
    public int SyncedSeconds { get; set; }

    /// <summary>RookHub-Konto, dem dieser Tag gemeldet wurde. Ein einmal gemeldeter Tag geht nie an ein ANDERES Konto, auch wenn
    /// dieses RCT-Konto später neu verbunden wird — er zählte sonst bei beiden.</summary>
    public int? SyncedRookHubUserId { get; set; }
}
