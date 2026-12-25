using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rct.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddRookHubUsername : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Idempotent (MariaDB-DDL ist nicht transaktional): ein abgebrochener Start darf den nächsten nicht sperren.
            // Bestehende Verbindungen behalten NULL (Name noch unbekannt) bis zur nächsten Anmeldung über RookHub.
            migrationBuilder.Sql(@"ALTER TABLE `AppUsers`
    ADD COLUMN IF NOT EXISTS `RookHubUsername` varchar(100) CHARACTER SET utf8mb4 NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE `AppUsers` DROP COLUMN IF EXISTS `RookHubUsername`;");
        }
    }
}
