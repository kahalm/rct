using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rct.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddTrainingDays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rechenzeit je Konto und UTC-Tag. Idempotent: MariaDB-DDL ist nicht transaktional, ein abgebrochener Start darf den
            // nächsten nicht sperren. Bewusst ohne Nachbuchen der alten Gesamtsummen (sie haben keinen Tag).
            migrationBuilder.Sql(@"CREATE TABLE IF NOT EXISTS `TrainingDays` (
    `Id` int NOT NULL AUTO_INCREMENT,
    `UserId` int NOT NULL,
    `Day` date NOT NULL,
    `Seconds` int NOT NULL,
    `SyncedSeconds` int NOT NULL,
    `SyncedRookHubUserId` int NULL,
    CONSTRAINT `PK_TrainingDays` PRIMARY KEY (`Id`),
    CONSTRAINT `FK_TrainingDays_AppUsers_UserId` FOREIGN KEY (`UserId`) REFERENCES `AppUsers` (`Id`) ON DELETE CASCADE
) CHARACTER SET=utf8mb4;");
            migrationBuilder.Sql("CREATE UNIQUE INDEX IF NOT EXISTS `IX_TrainingDays_UserId_Day` ON `TrainingDays` (`UserId`, `Day`);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TrainingDays");
        }
    }
}
