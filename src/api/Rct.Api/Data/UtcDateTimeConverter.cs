using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Rct.Api.Data;

/// <summary>
/// Zeitstempel in der Datenbank sind UTC. MariaDB speichert <c>DATETIME</c> ohne Zone; dieser Konverter kennzeichnet jeden
/// gelesenen Wert als UTC (am Wert selbst ändert sich nichts), damit die API ihn mit „Z" ausgibt. Beim Schreiben wird eine
/// Zeit mit anderer Zone nach UTC umgerechnet, ohne Angabe gilt UTC.
/// <para>Gilt für jede <see cref="DateTime"/>- und <see cref="Nullable{DateTime}"/>-Spalte des Modells
/// (<see cref="AppDbContext"/>.ConfigureConventions). Der Spaltentyp bleibt gleich — keine Migration.</para>
/// </summary>
public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
